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
        /// A key holder's word of where it is costs a signature check, and anyone may name a recorded holder. Words that do
        /// not verify are counted with their sender's network alone (FrostSignatureChecks), never in a budget every sender
        /// shares: forged words from three networks are each refused unchecked past their own count, and a holder that moved,
        /// saying so from a network of its own, is checked and kept at once, with no minute to wait. Only the holder's words
        /// that verify use its own count of words. At the address held for it the holder keeps its own budget as before.
        /// </summary>
        [Fact]
        public async Task ForgedHolderWords_AreCountedByTheirNetwork_AndAHolderThatMovedIsCheckedThroughThem()
        {
            await Start();
            await CreateVault(H1 + 1, keyHolders: Signers);
            var holder = Signers[3];
            var at = TimeUtil.GetTime();
            var now = 1_000_000L;
            var priorNow = BtcReportSignatureBudget.NowMs;
            var priorChecksNow = FrostSignatureChecks.NowMs;
            BtcReportSignatureBudget.Clear();
            FrostSignatureChecks.Clear();
            BtcReportSignatureBudget.NowMs = () => now;
            FrostSignatureChecks.NowMs = () => now;
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            try
            {
                // The holder's word from where it is: held.
                var kept = await Announce(server, AnnounceQuery(holder, MovedTo, at - 10), MovedTo);
                Assert.True(kept.Code == HttpStatusCode.OK, kept.Body.ToString());

                // Forged words from three networks: each refused unchecked past its own count.
                for (var source = 0; source < 3; source++)
                {
                    var from = $"52.{source + 2}.0.1";
                    for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                        Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, Spread(from, i), at, signedBy: Signers[0]), Spread(from, i))).Code);
                    Assert.Equal(HttpStatusCode.TooManyRequests, (await Announce(server, AnnounceQuery(holder, from, at, signedBy: Signers[0]), from)).Code);
                }
                Assert.Equal(MovedTo, KeptFor(holder));

                // The holder, at the address held for it, is checked and kept as ever.
                var again = await Announce(server, AnnounceQuery(holder, MovedTo, at), MovedTo);
                Assert.True(again.Code == HttpStatusCode.OK, again.Body.ToString());

                // The holder moves, and says so from a network none of the forgeries came from: checked and kept, in the same minute.
                var moved = await Announce(server, AnnounceQuery(holder, "52.9.0.1", at + 1), "52.9.0.1");
                Assert.True(moved.Code == HttpStatusCode.OK, moved.Body.ToString());
                Assert.Equal("52.9.0.1", KeptFor(holder));
            }
            finally
            {
                BtcReportSignatureBudget.NowMs = priorNow;
                FrostSignatureChecks.NowMs = priorChecksNow;
                BtcReportSignatureBudget.Clear();
                FrostSignatureChecks.Clear();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }
    }
}
