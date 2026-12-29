using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// After a restart a validator makes its pins again from what it recorded signing, for vaults the chain does not
    /// watch only: a watched vault's coins are held in consensus state, and no pin is made for it when it is signed for
    /// either. Whether a pin may be reclaimed is worked out once at a time for each pin, however many ask at once, and
    /// the answer is kept for the next askers. Through FrostStartup.RestorePinsFromEvidence, which startup runs, and
    /// FrostStartup.IsPinReclaimableAsync, which the pins route runs for every pin it lists.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostPinRestoreAndReclaimTests : BtcAttestTestBase
    {
        private const string Unwatched = "vault:the-chain-does-not-watch";
        private readonly Func<string, Task<BitcoinTransactionService.TxSightings>> _priorLookup = FrostStartup.ReclaimTxLookup;

        public FrostPinRestoreAndReclaimTests() : base(realMainnetRules: false) => FrostWithdrawalSigningTracker.ResetForTests();

        public override void Dispose()
        {
            FrostStartup.ReclaimTxLookup = _priorLookup;
            FrostWithdrawalSigningTracker.ResetForTests();
            base.Dispose();
        }

        private static readonly List<string> Coins = new() { new string('a', 64) + ":0", new string('a', 64) + ":1" };

        [Fact]
        public async Task ARestart_MakesPinsAgainForAVaultTheChainDoesNotWatch_AndNoneForOneItWatches()
        {
            await Start();
            var watched = await CreateVault(H1 + 1, keyHolders: Signers);
            Assert.True(FrostSignedWithdrawalEvidence.Record(watched.Uid, "request-on-the-watched-vault", new string('b', 64), Coins));
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, "request-on-the-other-vault", new string('c', 64), Coins));

            Assert.Equal(1, FrostStartup.RestorePinsFromEvidence());

            Assert.Empty(FrostWithdrawalSigningTracker.GetContractPins(watched.Uid));
            var pin = Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(Unwatched));
            Assert.Equal("request-on-the-other-vault", pin.WithdrawalRequestHash);
            Assert.Equal(new string('c', 64), pin.BtcTxId);
            Assert.Equal(Coins, pin.Outpoints);
        }

        /// <summary>
        /// Every bridge exit and sweep ever signed used to be made a pin again at
        /// each restart (only a completed withdrawal row was skipped), and a pin the reconciler proved released came back
        /// too. Now a completed exit, a sweep and a released pin are not made again; an open or failed exit still is.
        /// </summary>
        [Fact]
        public async Task ARestart_MakesNoPinForACompletedExit_ASweep_OrAPinAlreadyReleased()
        {
            await Start();
            var exits = VBTCBridgeBtcExitState.GetCollection();
            VBTCBridgeBtcExitState Exit(string burn, bool complete, bool failed) => new()
            {
                BaseBurnTxHash = burn, SmartContractUID = Unwatched, Amount = 0.001M, AmountSats = 100_000, BtcDestination = "tb1qrdch62tavgpq7jc6zx096mltyfuxkl4rptxuqx",
                IsComplete = complete, BtcTxHash = failed ? VBTCBridgeBtcExitState.FailedMarkerPrefix + "expired" : complete ? new string('e', 64) : null,
            };
            var paid = new string('1', 64);
            var open = new string('2', 64);
            var failedBurn = new string('3', 64);
            exits.Insert(Exit(paid, complete: true, failed: false));
            exits.Insert(Exit(open, complete: false, failed: false));
            exits.Insert(Exit(failedBurn, complete: true, failed: true));
            string Ref(string burn) => $"btcexit_{burn[..16]}_{Unwatched[..8]}";

            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, Ref(paid), new string('b', 64), Coins));
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, Ref(open), new string('c', 64), Coins));
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, Ref(failedBurn), new string('d', 64), Coins));
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, "sweep:" + Unwatched + ":1", new string('f', 64), Coins));
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, "request-released", new string('9', 64), Coins));
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, "request-still-open", new string('8', 64), Coins));
            // The reconciler proved request-released's transaction can never confirm (only that transaction's record).
            Assert.Equal(1, FrostSignedWithdrawalEvidence.NotePinReleased(Unwatched, "request-released", new string('9', 64)));
            Assert.Equal(0, FrostSignedWithdrawalEvidence.NotePinReleased(Unwatched, "request-still-open", new string('7', 64)));

            Assert.Equal(3, FrostStartup.RestorePinsFromEvidence());
            Assert.Equal(new[] { Ref(open), Ref(failedBurn), "request-still-open" },
                FrostWithdrawalSigningTracker.GetContractPins(Unwatched).Select(p => p.WithdrawalRequestHash).OrderBy(r => r, StringComparer.Ordinal));
            // The records themselves are kept: they still answer for the signing.
            Assert.NotNull(FrostSignedWithdrawalEvidence.Get(Unwatched, "request-released"));
            Assert.NotNull(FrostSignedWithdrawalEvidence.Get(Unwatched, Ref(paid)));
        }

        /// <summary>An open withdrawal signed an hour ago: past the grace, so whether its transaction is known decides.</summary>
        private static FrostWithdrawalSigningTracker.ContractPinInfo OldPin(string request)
        {
            Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
            {
                RequestorAddress = "xHolder", OriginalUniqueId = request, SmartContractUID = Unwatched, Amount = 0.001M,
                BTCDestination = "tb1qrdch62tavgpq7jc6zx096mltyfuxkl4rptxuqx", FeeRate = 10, TransactionHash = request,
                Status = VBTCWithdrawalStatus.Requested, IsCompleted = false, RequestBlockHeight = H1, Timestamp = TimeUtil.GetTime() - 4000,
            }));
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(Unwatched, request, new string('d', 64), Coins, TimeUtil.GetTime() - 3600));
            return Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(Unwatched), p => p.WithdrawalRequestHash == request);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ReleasingAnObservedPinWaitsForDiskAndLeavesAReplacementAlone(bool replace, bool keepMap)
        {
            await Start();
            var pin = OldPin("request-" + Guid.NewGuid().ToString("N"));
            var request = pin.WithdrawalRequestHash;
            Assert.True(FrostSignedWithdrawalEvidence.Record(Unwatched, request, pin.BtcTxId, pin.Outpoints));
            var resume = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_vBTC);
            var release = Task.Run(() => FrostWithdrawalSigningTracker.ReleaseObservedPin(pin, "confirmed"));
            try
            {
                Assert.True(SpinWait.SpinUntil(() => FrostSignedWithdrawalEvidence.Get(Unwatched, request)?.PinReleasedAt > 0, TimeSpan.FromSeconds(10)));
                Assert.Equal(pin.BtcTxId, Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(Unwatched)).BtcTxId);
                if (replace)
                {
                    // A second request keeps the same dictionary alive while this entry is replaced.
                    if (keepMap) Assert.True(FrostWithdrawalSigningTracker.RestorePin(Unwatched, "other", new string('f', 64), Coins, TimeUtil.GetTime()));
                    FrostWithdrawalSigningTracker.ClearContractPin(Unwatched, request, "replaced");
                    Assert.True(FrostWithdrawalSigningTracker.RestorePin(Unwatched, request, new string('e', 64), Coins, TimeUtil.GetTime()));
                }
            }
            finally { resume(); await release.WaitAsync(TimeSpan.FromSeconds(10)); }
            var left = FrostWithdrawalSigningTracker.GetContractPins(Unwatched);
            if (keepMap) Assert.Equal(1, left.RemoveAll(p => p.WithdrawalRequestHash == "other"));
            if (replace) Assert.Equal(new string('e', 64), Assert.Single(left).BtcTxId);
            else Assert.Empty(left);
        }

        [Fact]
        public async Task AnUnavailableStoreLeavesTheObservedPinInPlace()
        {
            await Start();
            var pin = OldPin("request-" + Guid.NewGuid().ToString("N"));
            var db = DbContext.DB_vBTC;
            try
            {
                DbContext.DB_vBTC = null!;
                Assert.Throws<System.IO.IOException>(() => FrostWithdrawalSigningTracker.ReleaseObservedPin(pin, "confirmed"));
            }
            finally { DbContext.DB_vBTC = db; }
            Assert.Equal(pin.BtcTxId, Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(Unwatched)).BtcTxId);
        }

        [Fact]
        public async Task ManyRequestsForOnePinAtOnce_AskTheElectrumServersOnce_AndTheNextOnesAreAnsweredFromThatAnswer()
        {
            await Start();
            var pin = OldPin("request-" + Guid.NewGuid().ToString("N"));
            var lookups = 0;
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            FrostStartup.ReclaimTxLookup = async txid =>
            {
                Interlocked.Increment(ref lookups);
                await release.Task;                                    // every request arrives while the first lookup is out
                return new BitcoinTransactionService.TxSightings(0, 0, 0, "no server knows it");
            };

            var asking = Enumerable.Range(0, 25).Select(_ => Task.Run(() => FrostStartup.IsPinReclaimableAsync(pin))).ToList();
            for (var waited = 0; waited < 100 && Volatile.Read(ref lookups) == 0; waited++) await Task.Delay(20);
            await Task.Delay(200);
            release.SetResult(true);
            var answers = await Task.WhenAll(asking);

            Assert.Equal(1, lookups);
            Assert.All(answers, a => Assert.True(a.Reclaimable, a.Reason));

            // Within the minute the answer is kept, a later request asks nobody.
            Assert.True((await FrostStartup.IsPinReclaimableAsync(pin)).Reclaimable);
            Assert.Equal(1, lookups);
        }

        [Fact]
        public async Task APinWhoseTransactionBitcoinKnows_IsNotReclaimable_AndEachPinIsLookedUpForItself()
        {
            await Start();
            var first = OldPin("request-" + Guid.NewGuid().ToString("N"));
            var second = OldPin("request-" + Guid.NewGuid().ToString("N"));
            var lookups = 0;
            FrostStartup.ReclaimTxLookup = txid =>
            {
                Interlocked.Increment(ref lookups);
                return Task.FromResult(new BitcoinTransactionService.TxSightings(2, 0, 0, "in a mempool at two hosts"));
            };

            Assert.False((await FrostStartup.IsPinReclaimableAsync(first)).Reclaimable);
            Assert.False((await FrostStartup.IsPinReclaimableAsync(second)).Reclaimable);

            Assert.Equal(2, lookups);
        }
    }
}
