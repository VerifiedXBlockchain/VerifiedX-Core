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

        private static void WriteLedgerRows(long height, int count) => At(height, () =>
            VaultLedgerStore.Entries().InsertBulk(Enumerable.Range(0, count).Select(i =>
            {
                var (uid, holder) = (Vaults[i % Vaults.Count], Address($"row {height} {i / Vaults.Count}"));
                return new VaultLedgerEntry { Id = VaultLedgerStore.EntryId(uid, holder), ContractUid = uid, Address = holder, Balance = i % 50 < 25 ? 0M : 0.0001M, LastModifiedHeight = height };
            })));

        /// <summary>
        /// 17 token contracts with 500 vote topics each, paused or resumed again in each of 48 blocks, beside the 16,900 ledger
        /// rows of 338 transfers over 25 vaults in each block (the contracts' rows come first in a height).
        /// </summary>
        [Fact]
        public async Task LedgerRows_BesideLargeContractsWrittenInEveryBlock_AreFolded_AndTheCheckpointTakesTheContractsOnce()
        {
            const int tokens = 17, rows = 16_900, blocks = 48;
            SeedVaults(Vaults, new List<string>());
            var heavy = Enumerable.Range(0, tokens).Select(t => Uid($"token{t}")).ToList();
            foreach (var uid in heavy) SeedToken(uid, Address("token owner"), 500);
            Assert.True(WorkOfContract(heavy[0]) > CheckpointAccumulator.LargeRowWork);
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
        /// block, and more written once each block, beside the account rows of 1,756 plain transfers a block, for 48 blocks.
        /// </summary>
        [Fact]
        public async Task Payments_BesideLargeAccountsWrittenInEveryBlock_AreFolded_AndTheCheckpointTakesTheAccountsOnce()
        {
            const int light = 1_756, tokenCount = 1_000, blocks = 48;
            var tokenAccounts = Enumerable.Range(0, tokenCount).Select(t => TokenAccount.CreateTokenAccount(Uid($"tok{t}"), $"Token number {t}", $"TK{t}", 5M, 2, Seed)).ToList();
            AccountStateTrei Heavy(int i) => new AccountStateTrei { Id = 1_000_000 + i, Key = Address($"heavy {i}"), Balance = 1M, StateRoot = "root", TokenAccounts = tokenAccounts };
            var work = CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(Heavy(0)));
            Assert.True(work > CheckpointAccumulator.LargeRowWork);
            var reused = (int)Math.Ceiling(CheckpointAccumulator.FoldBudget * 3 / 4 / (double)work);       // paid again in every block
            var once = (int)Math.Ceiling(CheckpointAccumulator.FoldBudget / 4 / (double)work) + 8;          // more a block, each once
            var accounts = StateData.GetAccountStateTrei();
            At(Seed, () => accounts.InsertBulkSafe(Enumerable.Range(0, reused + once * blocks).Select(Heavy).ToList()));
            Print("first checkpoint, built whole", await Apply(Gate + 1));
            var taken = CheckpointAccumulator.LaterTakenInForTests;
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
                    accounts.InsertBulkSafe(Enumerable.Range(0, light * 2).Select(t => new AccountStateTrei { Id = 2_000_000 + n++, Key = Address($"light {h} {t}"), Balance = 0.01M, StateRoot = "root" }).ToList());
                });
            }
            var last = await Apply(Gate + Epoch + 1);
            Print("the checkpoint", last);
            Out.WriteLine($"{n:N0} light rows written; {last.Listed:N0} rows left to the checkpoint, {CheckpointAccumulator.LaterTakenInForTests - taken} large keys taken in ({reused + once * blocks:N0} large accounts written); {last.StartMs / 1000:N2} s");
            Assert.Equal(0, last.Listed);
            Assert.InRange(CheckpointAccumulator.LaterTakenInForTests - taken, 0, reused + once * blocks);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);                   // brought along by the folds, not built whole
            Assert.True(CheckpointAccumulator.FoldsForTests - folds >= blocks);
            CommitmentIsTheOneBuiltWhole(Gate + Epoch);
        }
    }
}
