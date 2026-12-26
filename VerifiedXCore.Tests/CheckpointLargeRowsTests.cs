using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Large rows written again in every block of an epoch beside the many small rows of the same blocks: the folds pass the large
    /// rows (CheckpointAccumulator.LargeRowWork, LaterCollection) and fold the small ones, so the checkpoint is left the large
    /// keys, once each, and the rows of its own block, whatever the number of blocks. Blocks applied by the node's own UpdateTreis;
    /// the rows written straight to the stores at each block's height, as its apply leaves them.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointLargeRowsTests : CheckpointBlockApplyHarness
    {
        public CheckpointLargeRowsTests(ITestOutputHelper output) : base(output) { }

        private static readonly List<string> Vaults = Enumerable.Range(0, 25).Select(v => Uid($"vault{v}")).ToList();

        /// <summary>The shapes at a scale: the rows a block writes and the budget divided by it (CHECKPOINT_SHAPES=full: at 1).</summary>
        private static int Scale(int small) => Environment.GetEnvironmentVariable("CHECKPOINT_SHAPES") == "full" ? 1 : small;

        private static void WriteLedgerRows(long height, int count) => At(height, () =>
            VaultLedgerStore.Entries().InsertBulk(Enumerable.Range(0, count).Select(i =>
            {
                var (uid, holder) = (Vaults[i % Vaults.Count], Address($"row {height} {i / Vaults.Count}"));
                return new VaultLedgerEntry { Id = VaultLedgerStore.EntryId(uid, holder), ContractUid = uid, Address = holder, Balance = i % 50 < 25 ? 0M : 0.0001M, LastModifiedHeight = height };
            })));

        /// <summary>
        /// Token contracts with 500 vote topics each, or just over the large-row line, paused or resumed again in each of 48 blocks,
        /// as many as three quarters of the budget's work when folded where they are met, beside the 16,900 ledger rows of 338
        /// transfers over 25 vaults in each block (the contracts' rows come first in a height). At a scale of 16.
        /// </summary>
        /// <param name="topics">500 (the most a token may have), or 175 (contracts just over the large-row line).</param>
        [Theory]
        [InlineData(500)]
        [InlineData(175)]
        public async Task LedgerRows_BesideLargeContractsWrittenInEveryBlock_AreFolded_AndTheCheckpointTakesTheContractsOnce(int topics)
        {
            var scale = Scale(16);
            CheckpointAccumulator.FoldBudget /= scale;
            int rows = 16_900 / scale, blocks = 48;
            SeedVaults(Vaults, new List<string>());
            SeedToken(Uid("token0"), Address("token owner"), topics);
            var work = WorkOfContract(Uid("token0"));
            Assert.True(work > CheckpointAccumulator.LargeRowWork);
            var tokens = (int)Math.Ceiling(CheckpointAccumulator.FoldBudget * 3 / 4 / (double)work);
            var heavy = Enumerable.Range(0, tokens).Select(t => Uid($"token{t}")).ToList();
            foreach (var uid in heavy.Skip(1)) SeedToken(uid, Address("token owner"), topics);
            Out.WriteLine($"{tokens} contracts of {topics} topics, {WorkOfContract(heavy[0]):N0} units each");
            Print("first checkpoint, built whole", await Apply(Gate + 1));
            var taken = CheckpointAccumulator.LaterTakenInForTests;
            var (built, folds) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.FoldsForTests);
            for (var h = Gate + 2; h <= Gate + Epoch; h++)
            {
                var a = await Apply(h);
                var i = h - (Gate + Epoch - blocks);
                if (i < 0 || i >= blocks) continue;
                if (i % 8 == 0) Print("a block's start", a);
                At(h, () =>
                {
                    foreach (var uid in heavy)
                    {
                        var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                        contract.TokenDetails.IsPaused = !contract.TokenDetails.IsPaused;
                        SmartContractStateTrei.UpdateSmartContract(contract);
                    }
                });
                WriteLedgerRows(h, rows);
            }
            var last = await Apply(Gate + Epoch + 1);
            Print("the checkpoint", last);
            Out.WriteLine($"{last.Listed:N0} rows left to the checkpoint, {CheckpointAccumulator.LaterTakenInForTests - taken} large keys taken in; {last.StartMs / 1000:N2} s");
            Assert.Equal(0, last.Listed);                                                     // the checkpoint's own block wrote none
            Assert.InRange(CheckpointAccumulator.LaterTakenInForTests - taken, 0, tokens);   // the contracts, once each at most
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);                   // brought along by the folds, not built whole
            Assert.True(CheckpointAccumulator.FoldsForTests - folds >= blocks);
            CommitmentIsTheOneBuiltWhole(Gate + Epoch);
        }

        /// <summary>
        /// Accounts that hold 1,000 tokens each, made before the small ones (so first in a height): a set paid again in every
        /// block, and more written once each block, beside the account rows of 1,756 plain transfers a block, for 48 blocks. At a
        /// scale of 16.
        /// </summary>
        /// <param name="tokenCount">1,000 (the most an account may hold, over the large-row line), or 321 (under it, over the line
        /// for rows written again).</param>
        [Theory]
        [InlineData(1_000)]
        [InlineData(321)]
        public async Task Payments_BesideLargeAccountsWrittenInEveryBlock_AreFolded_AndTheCheckpointTakesTheAccountsOnce(int tokenCount)
        {
            var scale = Scale(16);
            CheckpointAccumulator.FoldBudget /= scale;
            int light = 1_756 / scale, blocks = 48;
            var tokenAccounts = Enumerable.Range(0, tokenCount).Select(t => TokenAccount.CreateTokenAccount(Uid($"tok{t}"), $"Token number {t}", $"TK{t}", 5M, 2, Seed)).ToList();
            AccountStateTrei Heavy(int i) => new AccountStateTrei { Id = 1_000_000 + i, Key = Address($"heavy {i}"), Balance = 1M, StateRoot = "root", TokenAccounts = tokenAccounts };
            var work = CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(Heavy(0)));
            Out.WriteLine($"accounts of {tokenCount:N0} tokens, {work:N0} units each");
            var reused = (int)Math.Ceiling(CheckpointAccumulator.FoldBudget * 3 / 4 / (double)work);       // paid again in every block
            var once = (int)Math.Ceiling(CheckpointAccumulator.FoldBudget / 4 / (double)work) + 8;          // more a block, each once
            var accounts = StateData.GetAccountStateTrei();
            At(Seed, () => Assert.Equal(reused + once * blocks, accounts.InsertBulkSafe(Enumerable.Range(0, reused + once * blocks).Select(Heavy).ToList())));
            Print("first checkpoint, built whole", await Apply(Gate + 1));
            var taken = CheckpointAccumulator.LaterTakenInForTests;
            var keysFolded = CheckpointAccumulator.KeysFoldedForTests;
            var (built, folds) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.FoldsForTests);
            var n = 0;
            for (var h = Gate + 2; h <= Gate + Epoch; h++)
            {
                var a = await Apply(h);
                var i = (int)(h - (Gate + Epoch - blocks));
                if (i < 0 || i >= blocks) continue;
                if (i % 8 == 0) Print("a block's start", a);
                At(h, () =>
                {
                    foreach (var k in Enumerable.Range(0, reused).Concat(Enumerable.Range(reused + once * i, once)))
                    {
                        var account = Heavy(k);
                        account.Balance = 1M + h;
                        Assert.True(accounts.UpdateSafe(account));
                    }
                    Assert.Equal(light * 2, accounts.InsertBulkSafe(Enumerable.Range(0, light * 2).Select(t => new AccountStateTrei { Id = 2_000_000 + n++, Key = Address($"light {h} {t}"), Balance = 0.01M, StateRoot = "root" }).ToList()));
                });
            }
            var last = await Apply(Gate + Epoch + 1);
            Print("the checkpoint", last);
            Out.WriteLine($"{n:N0} light rows written, {CheckpointAccumulator.KeysFoldedForTests - keysFolded:N0} keys folded; {last.Listed:N0} rows left to the checkpoint, {CheckpointAccumulator.LaterTakenInForTests - taken} large keys taken in ({reused + once * blocks:N0} large accounts written); {last.StartMs / 1000:N2} s");
            Assert.Equal(0, last.Listed);
            Assert.Equal(n, accounts.Count(x => x.Id >= 2_000_000));                           // every light row stored
            Assert.True(CheckpointAccumulator.KeysFoldedForTests - keysFolded >= n, $"{CheckpointAccumulator.KeysFoldedForTests - keysFolded:N0} keys folded, fewer than the {n:N0} light rows");
            Assert.InRange(CheckpointAccumulator.LaterTakenInForTests - taken, 0, reused + once * blocks);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);                   // brought along by the folds, not built whole
            Assert.True(CheckpointAccumulator.FoldsForTests - folds >= blocks);
            CommitmentIsTheOneBuiltWhole(Gate + Epoch);
        }

        /// <summary>
        /// Cheap rows written twice in an epoch, every block full: ten sets of ledger rows, each made in one block and written
        /// again ten blocks later, over the epoch's last twenty blocks, each block writing as many rows as the budget holds and
        /// a little less (a budget of 200, 180 rows). A row of one unit written again is folded where it is met, as when it
        /// was first written, not passed for a unit and folded again later for another: so each block's fold keeps up, and
        /// nothing is left to the checkpoint. The checkpoint is the one built whole.
        /// </summary>
        [Fact]
        public async Task CheapRowsWrittenTwice_InFullBlocks_LeaveNothingToTheCheckpoint()
        {
            const int perBlock = 180, sets = 10;
            CheckpointAccumulator.FoldBudget = (200) * CheckpointAccumulator.RowUnit;
            var vault = Uid("vault0");
            VaultLedgerEntry Row(long i, long h) => new() { Id = VaultLedgerStore.EntryId(vault, "R" + i.ToString("D33")), ContractUid = vault, Address = "R" + i.ToString("D33"), Balance = 0.0001M * (h % 7 + 1), LastModifiedHeight = h };
            await Apply(Gate + 1);
            var (taken, built) = (CheckpointAccumulator.LaterTakenInForTests, CheckpointAccumulator.BuiltWholeForTests);
            var rows = VaultLedgerStore.Entries();
            var made = new HashSet<long>();
            for (var h = Gate + 2; h <= Gate + Epoch; h++)
            {
                await Apply(h);
                var i = (int)(h - (Gate + Epoch - 2 * sets));
                if (i < 0 || i >= 2 * sets) continue;
                var ids = Enumerable.Range(0, perBlock).Select(k => (long)(i % sets) * perBlock + k).ToList();
                At(h, () =>
                {
                    var fresh = ids.Where(made.Add).ToList();
                    if (fresh.Count > 0) rows.InsertBulk(fresh.Select(x => Row(x, h)));
                    var again = ids.Except(fresh).Select(x => Row(x, h)).ToList();
                    if (again.Count > 0) Assert.Equal(again.Count, rows.Update(again));
                });
            }
            var last = await Apply(Gate + Epoch + 1);
            Print("the checkpoint", last);
            Assert.Equal(0, last.Listed);
            Assert.Equal(0, CheckpointAccumulator.LaterTakenInForTests - taken);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            CommitmentIsTheOneBuiltWhole(Gate + Epoch);
        }

        /// <summary>
        /// 300 accounts of 1,000 tokens each paid in two blocks of an epoch, then 38 empty blocks: the spare budget of the empty
        /// blocks folds the Pending keys again, so nothing is left to the checkpoint.
        /// </summary>
        [Fact]
        public async Task LargeAccountsWrittenTwice_ThenIdleBlocks_LeaveNothingToTheCheckpoint()
        {
            var tokenAccounts = Enumerable.Range(0, 1_000).Select(t => TokenAccount.CreateTokenAccount(Uid($"tok{t}"), $"Token number {t}", $"TK{t}", 5M, 2, Seed)).ToList();
            AccountStateTrei Heavy(int i) => new AccountStateTrei { Id = 1_000_000 + i, Key = Address($"heavy {i}"), Balance = 1M, StateRoot = "root", TokenAccounts = tokenAccounts };
            var accounts = StateData.GetAccountStateTrei();
            At(Seed, () => accounts.InsertBulkSafe(Enumerable.Range(0, 300).Select(Heavy).ToList()));
            await Apply(Gate + 1);
            var (taken, built) = (CheckpointAccumulator.LaterTakenInForTests, CheckpointAccumulator.BuiltWholeForTests);
            for (var h = Gate + 2; h <= Gate + Epoch; h++)
            {
                await Apply(h);
                if (h == Gate + 2 || h == Gate + 10)
                    At(h, () => { for (var k = 0; k < 300; k++) { var a = Heavy(k); a.Balance = 1M + h; Assert.True(accounts.UpdateSafe(a)); } });
            }
            var last = await Apply(Gate + Epoch + 1);
            Print("the checkpoint", last);
            Assert.Equal(0, last.Listed);
            Assert.Equal(0, CheckpointAccumulator.LaterTakenInForTests - taken);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            CommitmentIsTheOneBuiltWhole(Gate + Epoch);
        }

        /// <summary>
        /// A large contract the folds passed is burnt, and the next contract made gets its row id again: after a restart (a store
        /// opened anew gives the highest id again), or as such a store would, without one. The next contract is hashed under its
        /// own key. Without restart the old entry is still pending. A startup rebuild clears it. Every checkpoint is the one
        /// built whole. Blocks applied by UpdateTreis, the rows written at their heights.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABurntLargeContractsRowId_GivenToTheNextContract_IsHashedUnderItsOwnKey(bool restart)
        {
            SmartContractStateTrei Contract(string uid, int kb) => new() { SmartContractUID = uid, OwnerAddress = Address("owner"), MinterAddress = Address("owner"), ContractData = new string('c', kb * 1024) };
            CheckpointAccumulator.FoldBudget = (2) * CheckpointAccumulator.RowUnit;                                                // no spare budget: the entry stays Pending to the checkpoint
            CheckpointAccumulator.LargeRowWork = CheckpointAccumulator.RowUnit;                  // so that the contract is large (text costs little)
            await Apply(Gate + 1);
            var h = Gate + 2;
            await Apply(h); At(h, () => SmartContractStateTrei.GetSCST().InsertSafe(Contract("uid-large", 80)));
            var burnt = SmartContractStateTrei.GetSmartContractState("uid-large")!.Id;
            var passed = CheckpointAccumulator.RowsPassedForTests;
            for (var i = 0; i < 3; i++)                                                        // written again: Pending, never folded with budget to spare
            {
                await Apply(++h);
                At(h, () => { var c = SmartContractStateTrei.GetSmartContractState("uid-large")!; c.OwnerAddress = Address($"owner {h}"); SmartContractStateTrei.UpdateSmartContract(c); });
            }
            Assert.True(CheckpointAccumulator.RowsPassedForTests > passed);                     // it was passed: an entry
            await Apply(++h);
            At(h, () => SmartContractStateTrei.DeleteSmartContract(SmartContractStateTrei.GetSmartContractState("uid-large")!));
            var pending = CheckpointAccumulator.LaterCollection;
            Assert.True(DbContext.DB_BtcAttest.GetCollection(pending).Count() > 0);
            if (restart)
            {
                DbContext.CloseDB();
                DbContext.Initialize();
                StateTreiStatusService.SetSynced(h);
                StateData.NoteStateAppliedThrough(h);
                var atStart = CheckpointAccumulator.BuiltAtStartForTests;
                CheckpointAccumulator.BuildAtStart();
                Assert.Equal(atStart + 1, CheckpointAccumulator.BuiltAtStartForTests);
                Assert.Equal(h, DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection).FindById(1)["Through"].AsInt64);
                Assert.Equal(0, DbContext.DB_BtcAttest.GetCollection(pending).Count());
                await Apply(++h);
            }
            At(h, () =>
            {
                var next = Contract("uid-next", 1);
                if (!restart) next.Id = burnt;                                                   // the id a store opened anew would give
                SmartContractStateTrei.GetSCST().InsertSafe(next);
            });
            Assert.Equal(burnt, SmartContractStateTrei.GetSmartContractState("uid-next")!.Id);
            var builds = CheckpointAccumulator.BuiltWholeForTests;
            while (h < Gate + Epoch) await Apply(++h);
            await ApplyCheckpoint(Gate + Epoch);
            Assert.Equal(builds, CheckpointAccumulator.BuiltWholeForTests);
            for (h = Gate + Epoch + 2; h <= Gate + 2 * Epoch; h++) await Apply(h);
            await ApplyCheckpoint(Gate + 2 * Epoch);
        }

        /// <summary>
        /// A block of small accounts, the budget's worth, beside 66 contracts of 15 vote topics written once and folded where they are met, all at
        /// one height: once what the folds hold ahead reaches the allowance, each part lists only what the allowance can still
        /// take, so the fold lists about the places of the rows it takes, not a part of 512 for each of its last rows. At a scale
        /// of 16.
        /// </summary>
        [Fact]
        public async Task SmallAccountsBesideMidSizeContracts_TheFoldListsAboutThePlacesItTakes()
        {
            var scale = Scale(16);
            CheckpointAccumulator.FoldBudget /= scale;
            var accounts = CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit;
            var uids = Enumerable.Range(0, 66).Select(t => Uid($"token{t}")).ToList();
            foreach (var uid in uids) SeedToken(uid, Address("token owner"), 15);
            // Written once, a contract is folded where it is met up to the large-row line (the written-again line is for rows written again).
            Assert.InRange(WorkOfContract(uids[0]), CheckpointAccumulator.RowUnit + 1, CheckpointAccumulator.LargeRowWork);
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            At(Gate + 2, () =>
            {
                StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, accounts).Select(i => new AccountStateTrei { Key = Address($"a{i}"), Balance = 0.01M, StateRoot = "root" }).ToList());
                foreach (var uid in uids)
                {
                    var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                    contract.TokenDetails.IsPaused = !contract.TokenDetails.IsPaused;
                    SmartContractStateTrei.UpdateSmartContract(contract);
                }
            });
            var (listed, chosen) = (CheckpointAccumulator.PlacesListedForTests, CheckpointAccumulator.RowsChosenFromForTests);
            var start = await Apply(Gate + 3);
            (listed, chosen) = (CheckpointAccumulator.PlacesListedForTests - listed, CheckpointAccumulator.RowsChosenFromForTests - chosen);
            Out.WriteLine($"{accounts:N0} accounts beside {uids.Count} contracts of {WorkOfContract(uids[0]):N0} units: {start.Folded:N0} keys folded, {chosen:N0} rows read to choose them, {listed:N0} places listed");
            Assert.InRange(start.Folded, accounts / 2, accounts + uids.Count - 1);                  // a real fold, and the budget reached
            Assert.InRange(chosen, start.Folded, start.Folded + uids.Count + 1_024);
            Assert.InRange(listed, chosen, 2 * chosen + 1_024);
            for (var h = Gate + 4; h <= Gate + Epoch; h++) await Apply(h);
            await ApplyCheckpoint(Gate + Epoch);
        }
    }
}
