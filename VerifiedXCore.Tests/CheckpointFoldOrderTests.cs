using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The order folds take a height's rows in: accounts, the collections whose rows blocks add, those written again in place, and
    /// contracts last. A contract written again in every block has one row, so left behind it costs the checkpoint one key; ledger
    /// rows are new each time, so left behind they add up. Blocks applied by the node's own UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointFoldOrderTests : CheckpointBlockApplyHarness
    {
        private readonly (long Recover, long Overflow) _priorRules = (Globals.ReserveRecoverRulesHeight, Globals.RecoveryOverflowStaysHeight);

        public CheckpointFoldOrderTests(ITestOutputHelper output) : base(output) =>
            (Globals.ReserveRecoverRulesHeight, Globals.RecoveryOverflowStaysHeight) = (500, 500);

        public override void Dispose()
        {
            base.Dispose();
            (Globals.ReserveRecoverRulesHeight, Globals.RecoveryOverflowStaysHeight) = _priorRules;
        }

        /// <summary>Every kept collection's place. One added to the commitment is given its place here and in FoldRank.</summary>
        [Fact]
        public void TheKeptCollections_AccountsFirst_ThenAddedRows_ThenRowsWrittenAgainInPlace_ContractsLast() =>
            Assert.Equal(new[]
            {
                "astate",
                "btchdr", "btcpay", "btcscript", "btcsigners", "burnatt", "fnckpt", "valevid", "valseatset", "vledger",
                "btccoin", "btctotal", "btcwd", "valbond", "valseat",
                "scstate",
            }, CheckpointAccumulator.KeptSources.Select(s => s.Tag));

        /// <summary>
        /// 500 accounts, 3,000 ledger rows and 1,500 contracts written at one height, and a budget of 4,000 of them: the first fold
        /// takes every account and ledger row and 500 contracts, the second goes on from where it stopped among the contracts.
        /// More rows than one read transaction serves.
        /// </summary>
        [Fact]
        public async Task AHeightLargerThanTheBudget_ItsLedgerRowsAreFoldedFirst_TheContractsBehindThem()
        {
            CheckpointAccumulator.FoldBudget = 4_000 * CheckpointAccumulator.RowUnit;
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            At(Gate + 2, () =>
            {
                StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 500).Select(i => new AccountStateTrei { Key = Address($"account {i}"), Balance = 1M, StateRoot = "root" }).ToList());
                SmartContractStateTrei.GetSCST().InsertBulkSafe(Contracts(Address("owner"), 1_500));
                VaultLedgerStore.Entries().InsertBulk(Enumerable.Range(0, 3_000).Select(i => new VaultLedgerEntry
                {
                    Id = VaultLedgerStore.EntryId(Uid("vault"), Address($"holder {i}")), ContractUid = Uid("vault"), Address = Address($"holder {i}"), Balance = 1M, LastModifiedHeight = Gate + 2,
                }));
            });
            int Folded(string tag) => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection).Find(Query.EQ("Tag", tag)).Count(e => e.ContainsKey("Folded"));
            await Apply(Gate + 3);
            Assert.Equal((500, 3_000, 500), (Folded("astate"), Folded("vledger"), Folded("scstate")));
            await Apply(Gate + 4);
            Assert.Equal((500, 3_000, 1_500), (Folded("astate"), Folded("vledger"), Folded("scstate")));
            for (var h = Gate + 5; h <= Gate + Epoch; h++) await Apply(h);
            Assert.Equal(0, (await ApplyCheckpoint(Gate + Epoch)).Listed);
        }

        /// <summary>A fold only takes work off the checkpoint: one that cannot be read on this node is left to it, and the blocks until then are applied in full.</summary>
        [Fact]
        public async Task AFoldTheStoreCannotRead_LeavesTheApplyWhole()
        {
            void Written(long height) => At(height, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Address($"at {height}"), Balance = 1M, StateRoot = "root" }));
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            Written(Gate + 2);
            var folds = CheckpointAccumulator.FoldsForTests;
            await Apply(Gate + 3);
            Assert.Equal(folds + 1, CheckpointAccumulator.FoldsForTests);
            Written(Gate + 3);
            StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_BTC_ATTEST, CheckpointAccumulator.FoldsCollection,
                DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.FoldsCollection).FindAll().Last()["_id"]);
            var failed = StateData.BlockStartFailedAtHeight;
            await Apply(Gate + 4);
            Assert.Equal(folds + 1, CheckpointAccumulator.FoldsForTests); // none was made
            Assert.Equal(failed, StateData.BlockStartFailedAtHeight);
        }

        /// <summary>
        /// Two reserve accounts that are each other's recovery account: one Recover() a block sends all their contracts to the
        /// other, beside transfers over 25 vaults (35,000 contracts and 370 transfers a block, at 1/48, for 24 blocks). The folds
        /// take each block's ledger rows, and the checkpoint has at most a key for each contract.
        /// </summary>
        [Fact]
        public async Task ContractsRecoveredThereAndBackInEveryBlock_BesideTransfers_LeaveTheCheckpointAKeyEachAtMost()
        {
            const int scale = 48, contracts = 35_000 / scale, transfers = 370 / scale, blocks = 24;
            CheckpointAccumulator.FoldBudget /= scale;
            var (a, b) = (NewReserve(), NewReserve());
            At(Seed, () =>
            {
                foreach (var (r, other) in new[] { (a, b), (b, a) })
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = r.Address, Balance = 1_000M, StateRoot = "root", RecoveryAccount = other.Address });
                SmartContractStateTrei.GetSCST().InsertBulkSafe(Contracts(a.Address, contracts));
            });
            var vaults = Enumerable.Range(0, 25).Select(v => Uid($"vault {v}")).ToList();
            var holders = Enumerable.Range(0, transfers * blocks).Select(i => Address($"holder {i}")).ToList();
            SeedAccounts(holders);
            SeedVaults(vaults, holders);
            for (var h = Gate + 1; h < Gate + Epoch - blocks; h++) await Apply(h);
            var built = CheckpointAccumulator.BuiltWholeForTests;
            var folded = CheckpointAccumulator.KeysFoldedForTests;
            for (var i = 0; i < blocks; i++)
            {
                var h = Gate + Epoch - blocks + i;
                var (from, to) = i % 2 == 0 ? (a, b) : (b, a);
                var txs = new List<Transaction> { Recover(from, to, i / 2) };
                txs.AddRange(Enumerable.Range(i * transfers, transfers).Select(k => MultiTransfer(holders[k], Address($"payee {k}"), vaults, 0)));
                await Apply(h, txs);
                Assert.Equal(contracts, SmartContractStateTrei.GetSCST().Count(x => x.OwnerAddress == to.Address && x.LastModifiedHeight == h));
            }
            await Apply(Gate + Epoch);
            Assert.Equal(blocks * transfers * 25 * 2, VaultLedgerStore.Entries().Count(x => x.LastModifiedHeight > Gate));
            var last = await ApplyCheckpoint(Gate + Epoch);
            Print("contracts there and back", last);
            Assert.True(CheckpointAccumulator.KeysFoldedForTests > folded);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            Assert.InRange(last.Listed, 0, contracts + vaults.Count);
        }

        /// <summary>
        /// A large contract waits, then a small row arrives under the same id. One fold covers both.
        /// After 2,500 other contracts, the pending entry advances without folding its key again.
        /// The commitment must still match a whole build.
        /// </summary>
        [Fact]
        public async Task AKeySeenInTheBlockAndPending_IsFoldedOnceAndItsEntryAdvances()
        {
            CheckpointAccumulator.LargeRowWork = 2 * CheckpointAccumulator.RowUnit;
            CheckpointAccumulator.FoldBudget = 16;                                                   // one small row: nothing to spare
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            var scs = SmartContractStateTrei.GetSCST();
            SmartContractStateTrei Twice(string owner, int chars) => new() { SmartContractUID = Uid("twice"), OwnerAddress = Address(owner), MinterAddress = Address("minter"), ContractData = new string('c', chars) };
            At(Gate + 2, () => scs.InsertSafe(Twice("large", 200_000)));
            await Apply(Gate + 3);
            var later = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection);
            Assert.Equal(1, Assert.Single(later.FindAll())["State"].AsInt32);                        // Pending
            At(Gate + 3, () => { scs.InsertSafe(Twice("small", 100)); scs.InsertBulkSafe(Contracts(Address("owner"), 2_500)); });
            CheckpointAccumulator.FoldBudget = 10_000 * CheckpointAccumulator.RowUnit;
            var (folded, spare) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.LaterFoldedForTests);
            var visits = CheckpointAccumulator.RowsFoldReadForTests;
            await Apply(Gate + 4);
            Assert.Equal(2, CheckpointAccumulator.LaterFoldedForTests - spare);                     // the small row and its queued sibling
            Assert.Equal(2_502, CheckpointAccumulator.RowsFoldReadForTests - visits);                // each row read once
            Assert.Equal(2_501, CheckpointAccumulator.KeysFoldedForTests - folded);                  // the shared key and each other contract once
            Assert.Equal(2, Assert.Single(later.FindAll())["State"].AsInt32);                        // Folded: the entry written in that start
            for (var h = Gate + 5; h <= Gate + Epoch; h++) await Apply(h);
            await ApplyCheckpoint(Gate + Epoch);
        }

        /// <summary>
        /// A start that folds 6,000 rows does not keep a store's log from being moved into its file. That takes the store's lock
        /// alone: other threads that ask for the contracts' and the accounts' while the start folds contracts have it before the
        /// start ends, though it reads no more accounts. And after a start, one that stopped part way too, every lock is free.
        /// </summary>
        [Fact]
        public async Task AStart_LetsAStoresLogBeMovedWhileItReads_AndLeavesNothingOpen()
        {
            void NothingOpen()
            {
                foreach (var db in CheckpointAccumulator.KeptSources.Select(s => s.Db()!).Distinct())
                {
                    Assert.True(db.BeginTrans());                                                    // none left on this thread
                    db.Rollback();
                    Assert.True(Task.Run(() => HeldAlone(db)).Result, "something was left open in a store");
                }
            }
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            At(Gate + 2, () => SmartContractStateTrei.GetSCST().InsertBulkSafe(Contracts(Address("owner"), 6_000)));
            NothingOpen();

            var steps = 0;
            CheckpointAccumulator.FoldStepForTests = () => { if (++steps == 3_000) throw new InvalidOperationException("stopped"); };
            try { CheckpointAccumulator.FoldTo(Gate + 2); }
            finally { CheckpointAccumulator.FoldStepForTests = null; }
            Assert.Equal(3_000, steps);
            NothingOpen();

            At(Gate + 2, () =>                                                                       // one more to fold in both stores
            {
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Address("one more"), Balance = 1M });
                SmartContractStateTrei.GetSCST().InsertBulkSafe(new[] { new SmartContractStateTrei { SmartContractUID = Uid("one more"), OwnerAddress = Address("owner"), MinterAddress = Address("minter"), ContractData = "c" } });
            });
            Task<bool[]>? moved = null;
            var (step, movedAt) = (0, 0);
            CheckpointAccumulator.FoldStepForTests = () =>
            {
                step++;
                if (step == 100)
                {
                    var both = new[] { DbContext.DB_SmartContractStateTrei, DbContext.DB_AccountStateTrei }.Select(db => Task.Run(() => HeldAlone(db))).ToArray();
                    Assert.Equal(-1, Task.WaitAny(both, 300));                                       // they wait for the reads under way
                    moved = Task.WhenAll(both);
                }
                else if (movedAt == 0 && moved is { IsCompleted: true }) movedAt = step;
            };
            try { await Apply(Gate + 3); }
            finally { CheckpointAccumulator.FoldStepForTests = null; }
            Out.WriteLine($"asked for at key 100, through by key {movedAt:N0} of {step:N0}");
            Assert.Equal(6_002, step);
            Assert.InRange(movedAt, 101, 4_000);
            Assert.All(await moved!, Assert.True);
            NothingOpen();
            for (var h = Gate + 4; h <= Gate + Epoch; h++) await Apply(h);
            await ApplyCheckpoint(Gate + Epoch);
        }

        /// <summary>Takes the lock LiteDB moves a store's log under, which every read and commit holds with others while it lasts, and gives it back. The log itself is not moved: LiteDB can fail at that while it still writes the last commit.</summary>
        private static bool HeldAlone(LiteDatabase db)
        {
            object Inside(object of, string name) => of.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(of)!;
            var engine = Inside(db, "_engine");
            if (engine is StoreRoom) engine = Inside(engine, "_store");
            var held = (System.Threading.ReaderWriterLockSlim)Inside(Inside(engine, "_locker"), "_transaction");
            if (!held.TryEnterWriteLock(TimeSpan.FromSeconds(20))) return false;
            held.ExitWriteLock();
            return true;
        }

        /// <summary>A store whose read cannot be ended does not keep the others' open: each is ended, and the first failure is the one thrown.</summary>
        [Fact]
        public void EveryStoresRead_IsEnded_ThoughOneFailsTo()
        {
            var ended = new List<string>();
            ILiteDatabase Store(string name, bool fails)
            {
                var store = System.Reflection.DispatchProxy.Create<ILiteDatabase, StoreThatEnds>();
                ((StoreThatEnds)(object)store).Rollback = () => { ended.Add(name); if (fails) throw new InvalidOperationException(name); };
                return store;
            }
            var stores = new[] { Store("first", false), Store("second", true), Store("third", true), Store("fourth", false) };
            var reads = new CheckpointAccumulator.ReadTransactions();
            foreach (var store in stores) reads.Next(store);
            Assert.Equal("second", Assert.Throws<InvalidOperationException>(reads.End).Message);
            Assert.Equal(new[] { "first", "second", "third", "fourth" }, ended);
            foreach (var store in stores) reads.Next(store);
            reads.Dispose();                                                                         // on the way out of a failure: that one goes on
            Assert.Equal(8, ended.Count);
        }

        /// <summary>A store with nothing but transactions.</summary>
        public class StoreThatEnds : System.Reflection.DispatchProxy
        {
            internal Action Rollback = () => { };
            protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
            {
                if (method!.Name == nameof(ILiteDatabase.Rollback)) Rollback();
                return method.Name is nameof(ILiteDatabase.Rollback) or nameof(ILiteDatabase.BeginTrans) ? true : throw new NotSupportedException(method.Name);
            }
        }

        private static List<SmartContractStateTrei> Contracts(string owner, int count) => Enumerable.Range(0, count).Select(i => new SmartContractStateTrei
        {
            SmartContractUID = Uid($"nft {i}"), OwnerAddress = owner, MinterAddress = Address("minter"), ContractData = VbtcTestContracts.PlainNftContractData,
        }).ToList();

        private sealed record Reserve(PrivateKey Key, string Pub, string Address);

        private static Reserve NewReserve()
        {
            while (true)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                if (ReserveAccount.GetHumanAddress(pub) is { } address && address.StartsWith("xRBX", StringComparison.Ordinal)) return new Reserve(key, pub, address);
            }
        }

        private static Transaction Recover(Reserve from, Reserve to, long nonce)
        {
            var time = TimeUtil.GetTime();
            var tx = new Transaction
            {
                FromAddress = from.Address, ToAddress = "Reserve_Base", Amount = 0M, Fee = 0.00002M, Nonce = nonce, Timestamp = time, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "Recover()", RecoveryAddress = to.Address, SignatureTime = time,
                    RecoverySigScript = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(time, to.Address, from.Address, null), to.Key, to.Pub),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }
    }
}
