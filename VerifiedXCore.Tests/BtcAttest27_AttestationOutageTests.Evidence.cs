using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>The stalled-report outage rule from StalledReportEvidenceHeight.</summary>
    public partial class BtcAttest27_AttestationOutageTests
    {
        /// <summary>Runs <paramref name="body"/> with the rule in force from <paramref name="from"/>.</summary>
        private static async Task WithEvidenceRule(long from, Func<Task> body)
        {
            var prior = Globals.StalledReportEvidenceHeight;
            Globals.StalledReportEvidenceHeight = from;
            try { await body(); }
            finally { Globals.StalledReportEvidenceHeight = prior; }
        }

        /// <summary>
        /// From the rule a Merkle proof sibling has one spelling: a report whose sibling carries an uppercase letter is
        /// refused, stalled or with its quorum, and the same report as honest builders write it is taken. Below the rule the
        /// uppercase one is still taken (blocks already made replay as before).
        /// </summary>
        [Fact]
        public async Task FromTheRule_AProofSiblingSpelledInUppercase_IsRefused()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = Deposited(vault.Script);

            BtcReport Respelled()
            {
                var report = ReportOf(at);
                var ev = report.Events.First(e => e.Branch is { Count: > 0 });
                ev.Branch![0] = ev.Branch[0].ToUpperInvariant();
                return report;
            }

            await WithEvidenceRule(Tip + 1, async () =>
            {
                await Refused(Stalled(Respelled(), Honest), "lowercase hex");
                await Refused(Signed(Respelled(), _seats.Take(5)), "lowercase hex");
                var coinbase = ReportOf(at);
                coinbase.CoinbaseBranch![0] = coinbase.CoinbaseBranch[0].ToUpperInvariant();
                await Refused(Stalled(coinbase, Honest), "lowercase hex");
                Assert.True((await Verify(Stalled(ReportOf(at), Honest), Tip + 1)).Item1);
            });

            await WithEvidenceRule(long.MaxValue, async () => await Mine(Stalled(Respelled(), Honest)));
        }
    }
}
