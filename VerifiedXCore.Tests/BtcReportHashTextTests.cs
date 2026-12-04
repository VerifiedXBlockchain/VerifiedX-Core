using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A report's hash stands for exactly one text. UTF-8 with replacement wrote every lone UTF-16 surrogate as the same
    /// character, so two texts that differed only there shared a hash. The report's encoder now refuses such text, and
    /// the parser refuses a report that holds it; every other text hashes as before.
    /// </summary>
    public class BtcReportHashTextTests
    {
        private static BtcReport Report(string scope) => new()
        {
            Scope = scope,
            BlockHeight = 840_000,
            Headers = new List<string> { new string('a', 160) },
            SignerEpoch = 3,
            BlockHash = new string('b', 64),
            Signatures = new List<BtcReportSignature> { new() { ValidatorAddress = "xValidator", Signature = "sig.key" } },
        };

        private static string OldHash(BtcReport report)
        {
            var held = report.Signatures;
            report.Signatures = null;
            try
            {
                var text = JsonConvert.SerializeObject(report, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore, Formatting = Formatting.None });
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
            }
            finally { report.Signatures = held; }
        }

        [Fact]
        public void TwoTextsThatDifferOnlyInALoneSurrogate_DoNotShareAHash()
        {
            var high = Report("vault\uD800");
            var low = Report("vault\uDC00");
            Assert.Equal(OldHash(high), OldHash(low)); // what replacement did
            Assert.Throws<EncoderFallbackException>(() => high.Hash());
            Assert.Throws<EncoderFallbackException>(() => low.Hash());
        }

        [Fact]
        public void AReportHoldingALoneSurrogate_DoesNotParse()
        {
            foreach (var scope in new[] { "vault\uD800", "vault\uDC00x" })
            {
                var data = Report(scope).ToCanonicalJson();
                Assert.False(BtcReport.TryParse(data, out var report, out var why));
                Assert.Null(report);
                Assert.Contains("not valid text", why);
            }
            // In a signature too, which the hash does not cover.
            var signed = Report(BtcReport.ScopeAll);
            signed.Signatures![0].Signature = "sig\uD800.key";
            Assert.False(BtcReport.TryParse(signed.ToCanonicalJson(), out _, out var sigWhy));
            Assert.Contains("not valid text", sigWhy);
        }

        [Fact]
        public void EveryOtherText_HashesAsBefore()
        {
            // A surrogate pair is valid text: both encoders write the same four bytes.
            foreach (var scope in new[] { BtcReport.ScopeAll, "8f2d6c5e1a3b4f7e9d0c2b1a5e6f7d8c:1700000000", "vault😀", "é ü 中" })
            {
                var report = Report(scope);
                Assert.Equal(OldHash(report), report.Hash());
                Assert.True(BtcReport.TryParse(report.ToCanonicalJson(), out var parsed, out var why), why);
                Assert.Equal(report.Hash(), parsed!.Hash());
            }
        }
    }
}
