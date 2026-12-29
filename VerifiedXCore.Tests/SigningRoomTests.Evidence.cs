using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A share leaves a validator only with the durable record of what it signed written. Without the record a restart,
    /// the in-memory expiry or a rollback of the request's block leaves the validator nothing that refuses a second
    /// transaction for the payment. Through <c>/frost/sign/start</c> and Round 2 of a watched vault's withdrawal.
    /// </summary>
    public partial class SigningRoomTests
    {
        [Fact]
        public async Task ASharesRecordThatCannotBeWritten_KeepsTheShareHere()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));

            (HttpStatusCode Code, string Body) answer;
            try
            {
                // The record is written right before the share would leave; the store fails at that moment.
                FrostSignedWithdrawalEvidence.WriteFailsForTests = true;
                answer = await Round2(start, Signers[0]);
            }
            finally { FrostSignedWithdrawalEvidence.WriteFailsForTests = false; }

            Assert.True(answer.Code == HttpStatusCode.ServiceUnavailable, $"{(int)answer.Code} {answer.Body}");
            Assert.Contains("could not record the signing", answer.Body);
            Assert.DoesNotContain("SignatureShare", answer.Body);
            Assert.Empty(FrostSessionStorage.SigningSessions[start.SessionId].Round2Shares);
        }

        [Fact]
        public async Task ASharesRecordWritten_LetsTheShareLeave()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));
            await ShareGiven(start, Signers[0]);
            Assert.NotEmpty(FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, vault.Request.Hash, throwIfUnreadable: true));
        }

        [Fact]
        public void SigningRecordsThatCannotBeRead_AreNotReadAsNone_WhereAShareIsAtStake()
        {
            var store = DbContext.DB_vBTC;
            try
            {
                DbContext.DB_vBTC = null!;
                Assert.Empty(FrostSignedWithdrawalEvidence.ForPayment("a-vault", "a-payment"));
                Assert.Throws<System.IO.IOException>(() => FrostSignedWithdrawalEvidence.ForPayment("a-vault", "a-payment", throwIfUnreadable: true));
            }
            finally { DbContext.DB_vBTC = store; }
        }

        [Fact]
        public async Task RoundTwoWaitsForTheEvidenceWriteBeforeReleasingTheShare()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));
            await NodeShutdownTests.WaitForCommit(DbContext.DB_vBTC, async () =>
            {
                await ShareGiven(start, Signers[0]);
                return true;
            });
            Assert.NotEmpty(FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, vault.Request.Hash, throwIfUnreadable: true));
        }
    }
}
