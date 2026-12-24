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

        private static VaultWithdrawalRow Saved(string name, long height, VaultWithdrawalState state = VaultWithdrawalState.Waiting, bool exit = false)
        {
            var row = new VaultWithdrawalRow
            {
                Ref = exit ? $"exit:{name}@{height}|vault:1" : $"{name}|vault:1", SmartContractUID = "vault:1", RequestHash = name, Requester = "xWaiter", AmountSats = 1_000,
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
