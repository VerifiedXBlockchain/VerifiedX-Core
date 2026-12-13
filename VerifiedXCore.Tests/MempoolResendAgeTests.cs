using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Utilities;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The mempool's re-sends leave out what peers refuse for its age: an attestation transaction (reports, finality votes
    /// and the rest of the family) is admitted only within two minutes of its timestamp, so its two-minute re-sends were
    /// refused by every peer they reached. Other transactions are sent as before.
    /// </summary>
    public class MempoolResendAgeTests
    {
        private const long Now = 1_900_000_000L;

        private static Transaction Plain(string hash, long age) => new() { Hash = hash, Timestamp = Now - age, TransactionType = TransactionType.TX };

        private static Transaction Attestation(TransactionType type, long age) => BtcAttestTxValidator.Create(type, "data-" + type + "-" + age, Now - age);

        [Fact]
        public void AttestationTransactions_AreSentWhilePeersTakeThem_AndNotAfter()
        {
            var votesFresh = Attestation(TransactionType.FINALITY_VOTES, 30);
            var votesAtTheEdge = Attestation(TransactionType.FINALITY_VOTES, BtcAttestTxValidator.MaxAgeAtAdmissionSeconds);
            var votesOld = Attestation(TransactionType.FINALITY_VOTES, BtcAttestTxValidator.MaxAgeAtAdmissionSeconds + 1);
            var reportOld = Attestation(TransactionType.VBTC_V2_BTC_REPORT, 300);

            var (first, again) = MempoolBroadcastService.ToSend(new[] { votesFresh, votesAtTheEdge, votesOld, reportOld }, Now);

            Assert.Equal(new[] { votesFresh.Hash, votesAtTheEdge.Hash }, first.Select(t => t.Hash));
            Assert.Equal(new[] { votesAtTheEdge.Hash }, again.Select(t => t.Hash));
        }

        [Fact]
        public void OtherTransactions_AreSentAndSentAgain_AsBefore()
        {
            var young = Plain("young", 5);
            var waiting = Plain("waiting", 30);
            var old = Plain("old", 600);

            var (first, again) = MempoolBroadcastService.ToSend(new[] { young, waiting, old }, Now);

            Assert.Equal(new[] { "waiting", "old" }, first.Select(t => t.Hash));
            Assert.Equal(new[] { "old" }, again.Select(t => t.Hash));
        }

        [Fact]
        public async Task EachSend_JudgesTheAgeAgainAsItIsSent_AndCountsOnlyWhatItSends()
        {
            var prior = MempoolBroadcastService.Send;
            var sent = new System.Collections.Generic.List<string>();
            try
            {
                MempoolBroadcastService.ResetForTests();
                MempoolBroadcastService.Send = tx => { sent.Add(tx.Hash); return Task.CompletedTask; };
                var now = TimeUtil.GetTime();

                // Chosen while young, past its window by its turn in the pass: not sent, and not counted.
                var expired = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, "expired", now - BtcAttestTxValidator.MaxAgeAtAdmissionSeconds - 1);
                Assert.False(await MempoolBroadcastService.SendOnceAsync(expired, 3));

                var fresh = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, "fresh", now - 30);
                Assert.True(await MempoolBroadcastService.SendOnceAsync(fresh, 3));

                // An ordinary transaction is sent up to the pass's limit, whatever its age.
                var plain = new Transaction { Hash = "plain-resend", Timestamp = now - 600, TransactionType = TransactionType.TX };
                for (var i = 0; i < 3; i++)
                    Assert.True(await MempoolBroadcastService.SendOnceAsync(plain, 3));
                Assert.False(await MempoolBroadcastService.SendOnceAsync(plain, 3));
                Assert.True(await MempoolBroadcastService.SendOnceAsync(plain, 7));

                Assert.Equal(new[] { fresh.Hash, "plain-resend", "plain-resend", "plain-resend", "plain-resend" }, sent);
            }
            finally
            {
                MempoolBroadcastService.Send = prior;
                MempoolBroadcastService.ResetForTests();
            }
        }

        [Fact]
        public void TheAgeRule_IsTheAttestationFamilysOnly()
        {
            foreach (var type in System.Enum.GetValues<TransactionType>())
            {
                var tx = new Transaction { TransactionType = type, Timestamp = Now - 10_000 };
                Assert.Equal(BtcAttestTx.IsAttestationType(type), BtcAttestTxValidator.TooOldForPeers(tx, Now));
            }
        }
    }
}
