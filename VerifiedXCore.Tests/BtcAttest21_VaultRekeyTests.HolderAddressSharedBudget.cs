using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// A key holder's word of where it is costs a signature check, and anyone may name a recorded holder: from many
        /// addresses, each its own source, the checks a minute were 60 for every address. Callers not at the address held for
        /// the holder now share one budget; the holder at that address keeps its own, whatever the others sent.
        /// </summary>
        [Fact]
        public async Task TheHoldersWordChecksFromManySources_ShareOneBudget_AndTheHolderAtItsHeldAddressKeepsItsOwn()
        {
            await Start();
            await CreateVault(H1 + 1, keyHolders: Signers);
            var holder = Signers[3];
            var at = TimeUtil.GetTime();
            var now = 1_000_000L;
            var priorNow = BtcReportSignatureBudget.NowMs;
            BtcReportSignatureBudget.Clear();
            BtcReportSignatureBudget.NowMs = () => now;
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            try
            {
                // The holder's word from where it is: held.
                var kept = await Announce(server, AnnounceQuery(holder, MovedTo, at - 10), MovedTo);
                Assert.True(kept.Code == HttpStatusCode.OK, kept.Body.ToString());

                // Forged words from three sources: between them, one shared minute of checks.
                var checkedForged = 0;
                for (var source = 0; source < 3; source++)
                {
                    var from = $"52.{source + 2}.0.1";
                    for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                        if ((await Announce(server, AnnounceQuery(holder, from, at, signedBy: Signers[0]), from)).Code == HttpStatusCode.Forbidden) checkedForged++;
                }
                Assert.Equal(BtcReportSignatureBudget.ChecksAMinuteFromOthers - 1, checkedForged);   // the holder's first word was one of them
                var refused = await Announce(server, AnnounceQuery(holder, "52.9.0.1", at), "52.9.0.1");
                Assert.Equal(HttpStatusCode.TooManyRequests, refused.Code);
                Assert.Equal(MovedTo, KeptFor(holder));

                // The holder, at the address held for it, is checked and kept as ever.
                var again = await Announce(server, AnnounceQuery(holder, MovedTo, at), MovedTo);
                Assert.True(again.Code == HttpStatusCode.OK, again.Body.ToString());

                // A minute on, a holder that moved is checked again.
                now += 60_000;
                var moved = await Announce(server, AnnounceQuery(holder, "52.9.0.1", at + 1), "52.9.0.1");
                Assert.True(moved.Code == HttpStatusCode.OK, moved.Body.ToString());
                Assert.Equal("52.9.0.1", KeptFor(holder));
            }
            finally
            {
                BtcReportSignatureBudget.NowMs = priorNow;
                BtcReportSignatureBudget.Clear();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }
    }
}
