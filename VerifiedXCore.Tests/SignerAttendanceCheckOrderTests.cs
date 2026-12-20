using System;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A heartbeat's report endorsement is judged on itself (its epoch, its hash, its signature) before the epoch's signer-set
    /// row is read: that row grows with the set and its endorsements, and every heartbeat read it, then read it again to
    /// write. A heartbeat that fails on its own is now refused without the row, and one taken reads it once.
    /// </summary>
    public class SignerAttendanceCheckOrderTests
    {
        private static (EllipticCurve.PrivateKey Key, string Pub, string Address) NewKey()
        {
            var k = new EllipticCurve.PrivateKey("secp256k1");
            var p = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
            return (k, p, VerifiedXCore.Data.AccountData.GetHumanAddress(p));
        }

        [Fact]
        public void AnEndorsementNotSignedByItsSender_IsRefusedOnItsSignature_BeforeAnySignerSetIsRead()
        {
            var sender = NewKey();
            var other = NewKey();
            var reportHash = new string('a', 64);
            const long height = 1_000_000;
            var endorsement = new BtcSignerAttendance.Endorsement
            {
                Epoch = BtcAttestRules.EpochOf(height), ReportHash = reportHash,
                // Another key's signature over the report: in its one spelling, but not the sender's.
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BtcReport.SigningMessage(reportHash), other.Key, other.Pub),
            };

            var refusal = BtcSignerAttendance.Refusal(sender.Address, endorsement, height, null, out var set);

            Assert.Equal("the signature is not the endorser's over that report", refusal);
            Assert.Null(set);
        }
    }
}
