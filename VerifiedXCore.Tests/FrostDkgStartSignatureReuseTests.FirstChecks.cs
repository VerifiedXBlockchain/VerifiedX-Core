using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The start and backup routes' first check past a used network count, and how long what it remembers is kept: an
    /// address's part of its network's count is dropped once its minute ends, and the parts kept at once are bounded; a
    /// second check from an address while its first is being made waits for it; a network's ceremonies hold at most its
    /// places, which free after two minutes without a step. Driven through the FROST routes on a test server.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private FrostSigningStartRequest JunkSigningStart(V signer)
        {
            var t = TimeUtil.GetTime();
            var id = Guid.NewGuid().ToString();
            return new FrostSigningStartRequest
            {
                SessionId = id, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N") + ":1", LeaderAddress = Leader.Address, Timestamp = t,
                LeaderSignature = SignedBy(signer, $"{id}.{Leader.Address}.{t}"),
                SignerAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, MessageHash = new string('a', 64),
            };
        }

        /// <summary>
        /// Bad reads from twenty addresses of one network keep twenty address parts; once their minute has ended, the next
        /// check this node makes (any route, any network) drops them, so nothing is left after the traffic stops. A network
        /// holds no more address parts than its own count and no more first-check records than its first checks.
        /// </summary>
        [Fact]
        public async Task AddressParts_AreDroppedOnceTheirMinuteEnds_AndAreBoundedPerNetwork()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            Action<IHeaderDictionary> Junk(long at) => h =>
            {
                h[FrostReadAuth.CallerHeader] = Leader.Address; h[FrostReadAuth.TimestampHeader] = at.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, at));
                h["Sec-Fetch-Site"] = "cross-site";
            };
            var t = TimeUtil.GetTime();
            for (var a = 1; a <= 20; a++)
                await SendFrom(server, $"2001:db8:88:88::{a:x}", "GET", $"/frost/dkg/result/{id}", Junk(t - a));
            Assert.Equal(20, FrostSignatureChecks.AllAddressPartsForTests());
            checks.Now += 60_000;
            await SendFrom(server, "198.18.90.1", "GET", $"/frost/dkg/result/{id}", Junk(t - 30));
            Assert.Equal(1, FrostSignatureChecks.AllAddressPartsForTests());

            // Bad starts from 300 addresses of one /64, each until refused: the network keeps its own count's address parts
            // and at most 256 first-check records, and once their minute ends the next check drops them all.
            var group = "net:" + RemoteIp.Group(IPAddress.Parse("2001:db8:89:89::1"));
            for (var a = 1; a <= 300; a++)
                for (var i = 0; i <= FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                {
                    var junk = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                    junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                    var (status, _) = await SendFrom(server, $"2001:db8:89:89::{a:x}", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(junk));
                    if (status == HttpStatusCode.TooManyRequests) break;
                }
            Assert.True(FrostSignatureChecks.AddressPartsForTests(group) <= FrostSignatureChecks.FailuresPerSourceAMinute);
            Assert.Equal(FrostSignatureChecks.FirstChecksPerNetworkAMinute, FrostSignatureChecks.FirstCheckRecordsForTests(group));
            checks.Now += 60_000;
            await SendFrom(server, "198.18.90.2", "GET", $"/frost/dkg/result/{id}", Junk(t - 31));
            Assert.Equal(0, FrostSignatureChecks.AddressPartsForTests(group));
            Assert.Equal(0, FrostSignatureChecks.FirstCheckRecordsForTests(group));
        }

        /// <summary>
        /// Two checks from one address on a start route while its network's count is used, the first still being made: the
        /// second waits for it. If the first verifies, the second is checked as the address's first check; if it fails, the
        /// second is refused unchecked, as the address has had its one. (Driven through FrostSignatureChecks itself: a route
        /// makes its check in one call, so the first cannot be held in flight through it.)
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASecondStartCheckFromOneAddress_WaitsForItsFirst(bool firstVerifies)
        {
            await Start();
            using var checks = new CountedChecks();
            const string group = "net:198.51.100.0/24";
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.NotNull(FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source(group, Shared: false, group, Nth("198.51.100.21", i))));
            var source = new FrostSignatureChecks.Source(group, Shared: false, group, "198.51.100.20");
            var first = FrostSignatureChecks.TakeForStartRouteForTests(source);
            Assert.NotNull(first);
            var message = "a start's text";
            var second = Task.Run(() => (Checked: FrostSignatureChecks.CheckedOnce(source, Leader.Address, message, SignedBy(Leader, message), null, 300, out var busy), Busy: busy));
            await Task.Delay(150);
            Assert.False(second.IsCompleted);
            if (firstVerifies) FrostSignatureChecks.Release(first!.Value);
            else FrostSignatureChecks.SettleForTests(first!.Value);
            var (ok, wasBusy) = await second;
            Assert.Equal(firstVerifies, ok);
            Assert.Equal(!firstVerifies, wasBusy);
        }

        /// <summary>
        /// Four starts from one address at once, while its network's count has room: three are being checked, so they hold
        /// the address's three places, and the fourth waits for them rather than being refused. When one of the three
        /// verifies, the fourth is checked; when all three fail, the fourth is refused unchecked, so the address still has
        /// at most three failed checks a minute.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FourStartsInFlightFromOneAddress_TheFourthWaitsForTheThree(bool oneVerifies)
        {
            await Start();
            using var checks = new CountedChecks();
            const string group = "net:198.51.100.0/24";
            var source = new FrostSignatureChecks.Source(group, Shared: false, group, "198.51.100.20");
            var inFlight = Enumerable.Range(0, FrostSignatureChecks.FailuresPerAddressAMinute).Select(_ => FrostSignatureChecks.TakeForStartRouteForTests(source)).ToList();
            Assert.All(inFlight, check => Assert.NotNull(check));
            var message = "a start's text";
            var fourth = Task.Run(() => (Checked: FrostSignatureChecks.CheckedOnce(source, Leader.Address, message, SignedBy(Leader, message), null, 300, out var busy), Busy: busy));
            await Task.Delay(150);
            Assert.False(fourth.IsCompleted);
            if (oneVerifies) FrostSignatureChecks.Release(inFlight[0]!.Value);
            else foreach (var check in inFlight) FrostSignatureChecks.SettleForTests(check!.Value);
            var (ok, wasBusy) = await fourth;
            Assert.Equal(oneVerifies, ok);
            Assert.Equal(!oneVerifies, wasBusy);
            if (oneVerifies) foreach (var check in inFlight.Skip(1)) FrostSignatureChecks.SettleForTests(check!.Value);
            // The three that failed (or the two, beside the one that verified and the fourth's): never more than three.
            Assert.Equal(oneVerifies ? 2 : 3, FrostSignatureChecks.FailedByAddressForTests(group, "198.51.100.20"));
        }

        /// <summary>
        /// One /24 holds at most its eight places for key ceremonies under way here (two owners' delegated starts, each within
        /// its owner's seven): a ninth delegated start from it, by a third owner, is
        /// refused, and once the eight have gone two minutes without a step their places are free and the next start is
        /// taken. This is what bounds a network's ceremonies started within the leader's window.
        /// </summary>
        [Fact]
        public async Task ANetworksPlaces_AreEight_AndFreeAfterTwoMinutesWithoutAStep()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var held = new System.Collections.Generic.List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++)
            {
                var (start, _) = WebWalletStart(Signers[2 + i % 2]); // two owners, each within its own seven
                await SendStart(server, $"198.51.100.{100 + i}", start);
                held.Add(FrostSessionStorage.DKGSessions[start.SessionId]);
            }
            var (ninth, _) = WebWalletStart(Signers[1]);
            var (status, body) = await SendFrom(server, "198.51.100.150", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(ninth));
            Assert.True(status == HttpStatusCode.TooManyRequests, $"{status} {body}");
            Assert.Contains("from this network", body);
            var now = TimeUtil.GetTime();
            foreach (var s in held) { s.StartTimestamp = now - FrostSessionStorage.DKG_UNPROGRESSED_SECONDS - 1; s.LastProgressTimestamp = s.StartTimestamp; }
            var (tenth, _) = WebWalletStart(Signers[1]);
            await SendStart(server, "198.51.100.151", tenth);
        }

        /// <summary>
        /// A neighbour holding every other address of the coordinator's /24 (255 of them), each sending bad starts until it is
        /// refused: the coordinator's first, never-seen delegated start is still checked and taken.
        /// </summary>
        [Fact]
        public async Task ANeighbourHoldingEveryOtherAddressOfTheCoordinators24_DoesNotRefuseItsFirstStart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            FrostDKGStartRequest Junk()
            {
                var junk = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                return junk;
            }
            for (var a = 0; a < 256; a++)
            {
                var address = $"198.51.100.{a}";
                if (address == StartedFrom) continue;
                for (var i = 0; i <= FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                {
                    var (status, _) = await SendFrom(server, address, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()));
                    if (status == HttpStatusCode.TooManyRequests) break;
                }
            }
            var (start, _) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
        }

        /// <summary>
        /// The signing start, backup store and recovery routes: a neighbour uses its network's count from ten addresses with
        /// bad signatures, and an honest request from another address of that network is still checked (its first check),
        /// not refused unchecked.
        /// </summary>
        [Theory]
        [InlineData("/frost/sign/start")]
        [InlineData("/frost/backup/store")]
        [InlineData("/frost/backup/recover")]
        public async Task TheSigningAndBackupRoutes_CheckAnAddresssFirstRequest_PastAUsedNetworkCount(string route)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            FrostPeerKeyBackup.ForgetStoreRequests();
            object Junk() => route switch
            {
                "/frost/sign/start" => JunkSigningStart(Unfunded),
                "/frost/backup/store" => StoreBody(Leader, Unfunded),
                _ => RecoverBody(Leader, Unfunded),
            };
            object Honest() => route switch
            {
                "/frost/sign/start" => JunkSigningStart(Leader),
                "/frost/backup/store" => StoreBody(Leader, Leader),
                _ => RecoverBody(Leader, Leader),
            };
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.130.1", i), "POST", route, body: JsonConvert.SerializeObject(Junk()))).Status);
            var (status, body) = await SendFrom(server, "203.0.130.200", "POST", route, body: JsonConvert.SerializeObject(Honest()));
            Assert.True(status != HttpStatusCode.TooManyRequests, $"{status} {body}");
            Assert.DoesNotContain(FrostSignatureChecks.Busy, body);
        }

        /// <summary>
        /// As designed: with its network's count used, an address has one first check a minute on the start routes. A
        /// coordinator whose address sends one bad start in that minute has its good start refused unchecked until the minute
        /// ends, and taken after it.
        /// </summary>
        [Fact]
        public async Task ACoordinatorWithOneFailedCheck_WaitsForTheMinute_WhileItsNetworksCountIsUsed()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            FrostDKGStartRequest Junk()
            {
                var junk = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                return junk;
            }
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await SendFrom(server, Nth("198.51.100.21", i), "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()));
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()))).Status);
            var (start, _) = WebWalletStart();
            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(status == HttpStatusCode.TooManyRequests, $"{status} {body}");
            checks.Now += 60_000;
            await SendStart(server, StartedFrom, start);
        }

        /// <summary>
        /// Eight hundred networks each use their whole count and their 256 first checks on the start routes (more address
        /// records than a bound over all networks would allow), and the coordinator's /24 has its count used by a neighbour.
        /// Nothing other networks do takes the coordinator's first check: its first, never-seen delegated start is taken. In
        /// the coordinator's network an address that failed its first check is still refused unchecked for the minute.
        /// </summary>
        [Fact]
        public async Task EightHundredNetworksUsingTheirFirstChecks_DoNotTakeTheCoordinatorsFirstStart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            for (var n = 0; n < 800; n++)
            {
                for (var a = 0; a < 286; a++)
                {
                    var address = $"2001:db8:{n:x}:7::{a + 1:x}";
                    var group = "net:" + RemoteIp.Group(IPAddress.Parse(address));
                    var source = new FrostSignatureChecks.Source(group, Shared: false, group, address);
                    for (var i = 0; i < FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                        if (FrostSignatureChecks.TakeForStartRouteForTests(source) is { } place) FrostSignatureChecks.SettleForTests(place);
                }
            }
            FrostDKGStartRequest Junk()
            {
                var junk = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                return junk;
            }
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await SendFrom(server, Nth("198.51.100.21", i), "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()));
            var (start, _) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
            // The per-address limit in the coordinator's network: a neighbour address's first check fails, and its next is refused.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "198.51.100.90", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "198.51.100.90", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()))).Status);
        }
    }
}
