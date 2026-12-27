using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a block's start reads of the requests waiting past their window (BtcWithdrawals.PastTheirWindow): the rows and the
    /// order are those of reading them all, and what is left to the next blocks is not read.
    /// </summary>
    [Collection("DbContextSequential")]
    public class WaitingPastTheirWindowTests : IDisposable
    {
        private const long VfxHeight = 10_001;          // not one of the blocks that try every waiting row again
        private const long Before = VfxHeight - VBTCWithdrawalRequest.EXPIRY_BLOCKS;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly (long, long, int?) _priorRule = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.ClosedPerBlockForTests);

        public WaitingPastTheirWindowTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"past_window_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.IsTestNet = false;
            StateWriteContext.Clear();
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = VfxHeight - 1 };
            Globals.VaultPinBudgetHeight = 0;
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            StateWriteContext.Clear();
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.ClosedPerBlockForTests) = _priorRule;
            Globals.IsTestNet = _priorTestNet;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static VaultWithdrawalRow Saved(string name, long height, VaultWithdrawalState state = VaultWithdrawalState.Waiting, bool exit = false, string vault = "vault:1")
        {
            var row = new VaultWithdrawalRow
            {
                Ref = exit ? $"exit:{name}@{height}|{vault}" : $"{name}|{vault}", SmartContractUID = vault, RequestHash = name, Requester = "xWaiter", AmountSats = 1_000,
                DestinationScriptHex = "0014" + new string('a', 40), FeeRate = 5, RequestVfxHeight = height, State = state, IsBridgeExit = exit, WaitingReason = "no coins",
            };
            BtcAttestStore.SaveWithdrawal(row);
            return row;
        }

        private static List<string> Read(bool rule, int page, Func<bool>? closesMore = null)
        {
            Globals.CoinsInValueOrderHeight = rule ? 0 : long.MaxValue;
            return BtcWithdrawals.PastTheirWindow(VfxHeight, page, closesMore ?? (() => true), null).Select(r => r.Ref).ToList();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // a node whose index could not be made reads the same
        public void ReadInParts_TheyAreTheSameRowsInTheSameOrder(bool indexed)
        {
            var rnd = new Random(7);
            var heights = new[] { 0L, 1, 500, 501, 502, 503, 504, 505, Before - 2, Before - 1, Before, Before + 1, VfxHeight - 1 };
            var states = new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Waiting, VaultWithdrawalState.Waiting }.Concat(Enum.GetValues<VaultWithdrawalState>()).ToArray();
            for (var i = 0; i < 400; i++)
                Saved($"{rnd.Next():x8}{i:x4}", heights[rnd.Next(heights.Length)], states[rnd.Next(states.Length)], exit: rnd.Next(4) == 0);
            var rows = DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);
            if (!indexed) Assert.True(rows.DropIndex(BtcAttestStore.WaitingSinceIndexName));
            else Assert.Equal(BtcAttestStore.WaitingSinceIndexName, rows.Query().Where(DbQuery.Between(BtcAttestStore.WaitingSinceIndexExpression, 0L, 5L)).GetPlan()["index"]["name"].AsString);

            var whole = Read(rule: false, page: 1);
            Assert.True(whole.Count > 100 && whole.Any(r => r.StartsWith("exit:")) && whole.Any(r => !r.StartsWith("exit:")));
            foreach (var page in new[] { 1, 2, 7, 50, 1_000 })
                Assert.Equal(whole, Read(rule: true, page));

            // Once no more are closed: the page that was read, and every exit part.
            var looks = 0;
            var some = Read(rule: true, page: 7, closesMore: () => looks++ == 0);
            var requests = some.Where(r => !r.StartsWith("exit:")).ToList();
            Assert.InRange(requests.Count, 7, 7 + 60);
            Assert.Equal(whole.Where(r => !r.StartsWith("exit:")).Take(requests.Count), requests);
            Assert.Equal(whole.Where(r => r.StartsWith("exit:")), some.Where(r => r.StartsWith("exit:")));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void KeptRequests_CountAgainstTheVaultLimit_AndTheNextBlockReachesTheRestAtTheSameHeight(bool indexed)
        {
            var prior = (Globals.WithdrawalMatchBudgetHeight, BtcWithdrawals.WindowVaultLimitForTests);
            try
            {
                Globals.CoinsInValueOrderHeight = 0;
                Globals.WithdrawalMatchBudgetHeight = VfxHeight;
                BtcWithdrawals.WindowVaultLimitForTests = 2;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                var at = Before - 5;
                var first = Saved("a", at, vault: "a:1");
                var same = Saved("b", at, vault: first.SmartContractUID);
                var second = Saved("c", at, vault: "b:1");
                var third = Saved("d", at, vault: "c:1");
                var last = Saved("e", at + 1, vault: "d:1");
                foreach (var waiting in new[] { first, second })
                {
                    var uid = waiting.SmartContractUID;
                    var hex = new string(uid[0], 64);
                    var script = "5120" + hex;
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = script, SmartContractUID = uid, CreatedAtVfxHeight = 1 });
                    var pin = Saved("pin" + uid[0], at - 1, VaultWithdrawalState.Pinned, vault: uid);
                    var coin = BtcAttestStore.OutpointKey(hex, 0);
                    BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = coin, SmartContractUID = uid, ValueSats = 20_000,
                        PinnedToRef = pin.Ref, ScriptHex = script, Status = VaultCoinStatus.Pinned }, null);
                    pin.FeeRate = 1;
                    pin.Pins.Add(new VaultPin { Txid = hex, FeeRate = 1, Inputs = new List<string> { coin }, PinnedAtVfxHeight = VfxHeight - 1, DestinationSats = 900 });
                    BtcAttestStore.SaveWithdrawal(pin);
                }
                if (!indexed) Assert.True(DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).DropIndex(BtcAttestStore.WaitingSinceIndexName));
                var all = new[] { first, same, second, third, last };
                Assert.Equal(all.Select(w => w.Ref), BtcWithdrawals.PastTheirWindow(VfxHeight - 1, 2, () => true, null).Select(w => w.Ref));
                Assert.Null(BtcAttestStore.GetMeta()!.Window);
                var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                BtcWithdrawals.OnBlockStart(VfxHeight);
                Assert.Equal(lists, BtcAttestStore.ScriptRowsForVaultCallsForTests);
                Assert.All(all, w => Assert.Equal(VaultWithdrawalState.Waiting, BtcAttestStore.Withdrawal(w.Ref)!.State));
                Assert.Equal(second.Ref, BtcAttestStore.GetMeta()!.Window!.After);
                BtcWithdrawals.ForgetNodeMemoryForTests();
                var later = Saved("later", Before, vault: "later:1");
                BtcWithdrawals.OnBlockStart(VfxHeight + 1);
                Assert.Null(BtcAttestStore.GetMeta()!.Window);
                Assert.All(new[] { third, last }, w => Assert.Equal(VaultWithdrawalState.Expired, BtcAttestStore.Withdrawal(w.Ref)!.State));
                Assert.All(new[] { first, same, second, later }, w => Assert.Equal(VaultWithdrawalState.Waiting, BtcAttestStore.Withdrawal(w.Ref)!.State));
                BtcWithdrawals.OnBlockStart(VfxHeight + 2);
                Assert.Equal(second.Ref, BtcAttestStore.GetMeta()!.Window!.After);
                BtcWithdrawals.OnBlockStart(VfxHeight + 3);
                Assert.Equal(VaultWithdrawalState.Expired, BtcAttestStore.Withdrawal(later.Ref)!.State);
            }
            finally { (Globals.WithdrawalMatchBudgetHeight, BtcWithdrawals.WindowVaultLimitForTests) = prior; }
        }

        [Theory]
        [InlineData(10)]
        [InlineData(40)]
        public void AWindowPass_StopsReadingAtTheLastAllowedClosure_EvenAtAPageBoundary(int total)
        {
            var prior = Globals.WithdrawalMatchBudgetHeight;
            try
            {
                Globals.WithdrawalMatchBudgetHeight = VfxHeight;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                var expected = Enumerable.Range(0, total).Select(i => Saved($"r{i:D4}", Before - 50 + i).Ref).ToList();
                var counts = CountedAttestStore.Install();
                var taken = new List<string>();
                Globals.CoinsInValueOrderHeight = 0;
                foreach (var row in BtcWithdrawals.PastTheirWindow(VfxHeight, 10, () => taken.Count < 10, null))
                    taken.Add(row.Ref);
                Assert.Equal(expected.Take(10), taken);
                // Reading a tied final height adds one row. The existence check may return one document.
                Assert.InRange(counts.Documents(BtcAttestStore.Withdrawals), 10, 12);
                Assert.Equal(total == 10 ? null : taken[^1], BtcAttestStore.GetMeta()!.Window?.After);
                Assert.Equal(total == 10 ? expected : expected.Skip(10), Read(rule: true, page: 10));
            }
            finally { Globals.WithdrawalMatchBudgetHeight = prior; }
        }

        [Fact]
        public void AWindowPass_WithTheProductionLimit_ResumesAtVault1001()
        {
            var prior = Globals.WithdrawalMatchBudgetHeight;
            try
            {
                Globals.WithdrawalMatchBudgetHeight = VfxHeight;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                var expected = Enumerable.Range(0, 1_001).Select(i => Saved($"w{i:D4}", Before - 3 + i / 500, vault: $"vault{i}:1").Ref).ToList();
                Assert.Equal(expected.Take(1_000), Read(rule: true, page: 127));
                Assert.Equal(expected.Skip(1_000), Read(rule: true, page: 127));
                Assert.Equal(expected.Take(1_000), Read(rule: true, page: 127));
            }
            finally { Globals.WithdrawalMatchBudgetHeight = prior; }
        }

        [Fact]
        public void AWindowPass_StillReadsEveryExit_AndResumesAfterARemovedRow()
        {
            var prior = (Globals.WithdrawalMatchBudgetHeight, BtcWithdrawals.WindowRowLimitForTests);
            try
            {
                Globals.WithdrawalMatchBudgetHeight = 0;
                BtcWithdrawals.WindowRowLimitForTests = 2;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                var old = Saved("old", Before - 4, exit: true);
                var first = Saved("a", Before - 3);
                var second = Saved("b", Before - 3);
                var third = Saved("c", Before - 3);
                var young = Saved("young", Before - 1, exit: true);
                Assert.Equal(new[] { old.Ref, first.Ref, second.Ref, young.Ref }, Read(rule: true, page: 1));
                second.State = VaultWithdrawalState.Expired;
                BtcAttestStore.SaveWithdrawal(second);
                Assert.Equal(new[] { old.Ref, third.Ref, young.Ref }, Read(rule: true, page: 1));
                Assert.Null(BtcAttestStore.GetMeta()!.Window);
            }
            finally { (Globals.WithdrawalMatchBudgetHeight, BtcWithdrawals.WindowRowLimitForTests) = prior; }
        }

        [Fact]
        public void ABlocksStart_ReadsWhatItCloses_HoweverManyAreLeftToTheNext()
        {
            const int PerBlock = 10, EachHeight = 4;
            long ReadOf(int waiting, long at)
            {
                foreach (var old in BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting))
                    DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Delete(old.Ref);
                for (var i = 0; i < waiting; i++) Saved($"{at}-{i:d5}", 1_000 + i / EachHeight);
                Globals.CoinsInValueOrderHeight = 0;
                BtcWithdrawals.ClosedPerBlockForTests = PerBlock;
                var counts = CountedAttestStore.Install();
                BtcWithdrawals.OnBlockStart(at);
                var read = counts.Documents(BtcAttestStore.Withdrawals);
                var left = BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting).Select(r => r.RequestHash).OrderBy(h => h, StringComparer.Ordinal).ToList();
                Assert.Equal(Enumerable.Range(PerBlock, waiting - PerBlock).Select(i => $"{at}-{i:d5}"), left);          // the oldest are closed
                return read;
            }

            var few = ReadOf(40, VfxHeight);
            var many = ReadOf(400, VfxHeight + 1);
            Assert.Equal(few, many);
            Assert.InRange(many, PerBlock, 5 * PerBlock);
        }
    }
}
