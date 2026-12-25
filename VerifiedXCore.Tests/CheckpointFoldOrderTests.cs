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
            Assert.InRange(last.Listed, 0, contracts + vaults.Count);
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
