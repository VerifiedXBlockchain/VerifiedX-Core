using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator takes a few key ceremonies at once from one network, and a server that creates vaults for many owners is one network.
    /// The creations it begins beyond that wait their turn, and one refused because its network has others under way there asks again
    /// once there may be a place, instead of ending. Driven through the controller's routes, the coordinator, and the start route.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>
        /// Every attempt's start and end sent as the coordinator sends them, to this node's own FROST server, which stands for each of the
        /// validators. The rounds between take a while for the ceremonies that begin first, longer than a refused start is asked again for, and
        /// a moment for those after them; then every participant has finished.
        /// </summary>
        private sealed class CeremoniesHere : IDisposable
        {
            private readonly HttpClient _prior = FrostMPCService.SigningHttpForTests;
            public readonly List<V> Owners = new();
            public TimeSpan FirstRoundsTake = TimeSpan.FromSeconds(12);
            public int Refused, MostAtOnce, Ran;
            public string? LastRefusal;

            public CeremoniesHere(TestServer server)
            {
                FrostSessionStorage.DKGSessions.Clear();
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(async request =>
                {
                    var (status, body) = await SendFrom(server, StartedFrom, request.Method.Method, request.RequestUri!.AbsolutePath, body: request.Content == null ? null : await request.Content.ReadAsStringAsync());
                    if (request.RequestUri.AbsolutePath == "/frost/dkg/start" && status != HttpStatusCode.OK) (_, LastRefusal) = (System.Threading.Interlocked.Increment(ref Refused), body);
                    return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                })) { Timeout = TimeSpan.FromSeconds(30) };
                FrostMPCService.AttemptRunnerForTests = async (uid, session, participants, auth, wholeSet) =>
                {
                    var leader = Owners.Single(o => FrostDkgAttestation.UidBoundTo(uid, o.Address)).Address;
                    var attempt = new FrostMPCService.DkgAttempt();
                    await FrostMPCService.BroadcastDKGStart(session, uid, leader, participants, 51, auth, attempt.Failed, null, attempt.Busy, attempt);
                    if (attempt.Failed.Count > 0)
                    {
                        attempt.Error = $"{attempt.Failed.Count} of {participants.Count} validators did not join the key ceremony.";
                        await FrostMPCService.AbortDkgAttempt(session, leader, participants, auth);
                        return attempt;
                    }
                    lock (Owners) MostAtOnce = Math.Max(MostAtOnce, FrostSessionStorage.DKGSessions.Values.Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime())));
                    await Task.Delay(System.Threading.Interlocked.Increment(ref Ran) <= FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE ? FirstRoundsTake : TimeSpan.FromMilliseconds(300));
                    FrostSessionStorage.HeldDkg(session)!.IsCompleted = true;
                    attempt.Result = new FrostDKGResult { TaprootAddress = "bc1p" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                    return attempt;
                };
            }

            /// <summary>Owners whose keys this node holds, or not, each with what a creation's leader must have.</summary>
            public void Add(int owners, bool keysHere)
            {
                for (var i = 0; i < owners; i++)
                {
                    var owner = FundedKey();
                    if (keysHere) AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x"), Balance = 2_000M });
                    Owners.Add(owner);
                }
            }

            public void Dispose()
            {
                FrostMPCService.AttemptRunnerForTests = null;
                FrostMPCService.SigningHttpForTests = _prior;
                FrostSessionStorage.DKGSessions.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>A web wallet's creation, prepared here, signed by its owner and executed.</summary>
        private static async Task<JObject> CreateFromAWebWallet(V owner, bool delegated = true)
        {
            var controller = new VBTCController();
            var prepared = JObject.Parse(await controller.PrepareMPCCeremonyRaw(new PrepareMPCCeremonyRawPayload { OwnerAddress = owner.Address }));
            Assert.True((bool)prepared["Success"]!, prepared.ToString());
            string Sign(JToken? message) => SignedBy(owner, (string)message!);
            return JObject.Parse(await controller.ExecuteMPCCeremonyRaw(new ExecuteMPCCeremonyRawPayload
            {
                OwnerAddress = owner.Address, CeremonyId = (string)prepared["CeremonyId"]!, SessionId = (string)prepared["SessionId"]!,
                StartTimestamp = (long)prepared["StartTimestamp"]!, StartSignature = Sign(prepared["StartMessage"]),
                ShareDistributionTimestamp = (long)prepared["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign(prepared["ShareDistributionMessage"]),
                DelegationSignature = delegated ? Sign(prepared["DelegationMessage"]) : null,
                RetrySessions = prepared["RetrySessions"]!.Select(r => new RawCeremonySession
                {
                    SessionId = (string)r["SessionId"]!, StartTimestamp = (long)r["StartTimestamp"]!, StartSignature = Sign(r["StartMessage"]),
                    ShareDistributionTimestamp = (long)r["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign(r["ShareDistributionMessage"]),
                    ContractUid = (string?)r["ContractUid"], DelegationSignature = delegated ? Sign(r["DelegationMessage"]) : null,
                }).ToList(),
            }));
        }

        private static async Task<JObject> EndOf(string ceremonyId, int withinSeconds = 60)
        {
            for (var until = DateTime.UtcNow.AddSeconds(withinSeconds); DateTime.UtcNow < until; await Task.Delay(20))
            {
                var status = JObject.Parse(await new VBTCController().GetCeremonyStatus(ceremonyId));
                if ((string?)status["Status"] is "Failed" or "Completed" or "TimedOut") return status;
            }
            throw new TimeoutException("the ceremony did not end");
        }

        /// <summary>
        /// A server begins twenty creations at once, for owners whose keys it holds or for web wallets: every one completes, and no
        /// validator ever has more of them than it takes from one network.
        /// </summary>
        [Theory]
        [InlineData("its own keys")]
        [InlineData("web wallets")]
        public async Task TwentyCreationsBegunAtOnce_AllComplete(string owners)
        {
            using var reachable = new FrostDkgCreationRoomTests.Reachable();
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            using var here = new CeremoniesHere(server);
            here.Add(20, keysHere: owners == "its own keys");

            var begun = await Task.WhenAll(here.Owners.Select(o => Task.Run(async () =>
                owners == "web wallets" ? await CreateFromAWebWallet(o) : JObject.Parse(await new VBTCController().InitiateMPCCeremony(o.Address)))));
            Assert.All(begun, b => Assert.True((bool)b["Success"]!, b.ToString()));
            var ended = await Task.WhenAll(begun.Select(b => EndOf((string)b["CeremonyId"]!)));

            Assert.True(ended.All(e => (string)e["Status"]! == "Completed"),
                $"{ended.Count(e => (string)e["Status"]! == "Completed")} of 20 completed, {here.Refused} starts refused; {(string?)ended.FirstOrDefault(e => (string)e["Status"]! != "Completed")?["ErrorMessage"]}");
            Assert.Equal((0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE), (here.Refused, here.MostAtOnce));
        }

        /// <summary>Waits that pass at once, as do those before a refused start is sent again, and what each is to do: called with the seconds waited so far.</summary>
        private sealed class Waits : IDisposable
        {
            private readonly (Func<TimeSpan, Task>, TimeSpan) _prior = (FrostMPCService.WaitBetweenAttempts, FrostMPCService.AskedAgainAfter);
            public double Seconds;
            public Waits(Action<double>? each = null, double speed = 0)
            {
                FrostMPCService.AskedAgainAfter = speed > 0 ? FrostMPCService.AskedAgainAfter / speed : TimeSpan.Zero;
                FrostMPCService.WaitBetweenAttempts = async time =>
                {
                    Seconds += time.TotalSeconds;
                    each?.Invoke(Seconds);
                    if (speed > 0) await Task.Delay(time / speed);
                };
            }
            public void Dispose() => (FrostMPCService.WaitBetweenAttempts, FrostMPCService.AskedAgainAfter) = _prior;
        }

        private static FrostCoordinatorKey CoordinatorKeyFor(string uid)
        {
            var key = FrostCoordinatorKeys.NewFor(uid)!;
            Assert.True(FrostCoordinatorKeys.Claim(uid, key));
            return key;
        }

        /// <summary>What a web wallet's owner signs for a creation: six sessions, or, with a coordinator key, as many as this node runs.</summary>
        private static List<PreSignedLeaderAuth> SignedBeforehand(V owner, string uid, FrostCoordinatorKey? coordinator)
        {
            var at = TimeUtil.GetTime();
            return Enumerable.Range(0, coordinator == null ? FrostMPCService.MaxPreSignedDkgAttempts : FrostMPCService.MaxDelegatedDkgAttempts).Select(i =>
            {
                var (id, itsUid) = (coordinator == null ? Guid.NewGuid().ToString() : FrostDkgLeaderAuth.NewSessionId(owner.Address), i == 0 ? uid : FrostDkgAttestation.NewContractUid(owner.Address));
                return new PreSignedLeaderAuth
                {
                    SessionId = id, StartTimestamp = at, StartSignature = SignedBy(owner, $"{id}.{owner.Address}.{at}"), ContractUid = coordinator == null ? null : itsUid, Coordinator = coordinator,
                    DelegationSignature = coordinator == null ? null : SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(Services.ConsensusMessageFormatter.NetworkName, itsUid, coordinator.Address)),
                };
            }).ToList();
        }

        private List<VBTCValidator> AllFour() => Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();

        private static string? AllOfFour(int n) => n >= 4 ? null : $"Only {n} validator(s) are reachable";

        /// <summary>
        /// Two servers in one network each run as many creations as they may, so that every validator refuses half of them: each asks again
        /// as places come free, and all complete, whoever leads them. (A fiftieth of the time it takes.)
        /// </summary>
        [Theory]
        [InlineData("its own key")]
        [InlineData("a web wallet's, delegated")]
        [InlineData("a web wallet's, signed alone")]
        public async Task CreationsOfTwoServersInOneNetwork_AllComplete(string start)
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            using var gate = Gate(atTheHeight: !start.EndsWith("alone"));
            using var here = new CeremoniesHere(server) { FirstRoundsTake = TimeSpan.FromMilliseconds(500) };
            using var waits = new Waits(speed: 50);
            here.Add(2 * FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, keysHere: start == "its own key");

            var ended = await Task.WhenAll(here.Owners.Select(o => Task.Run(() =>
            {
                var uid = FrostDkgAttestation.NewContractUid(o.Address);
                return FrostMPCService.CoordinateDKGCeremony(uid, o.Address, AllFour(), 51, participantShortfall: AllOfFour, payPriorityFee: () => throw new InvalidOperationException("no fee is to be paid"),
                    preSignedAuths: start == "its own key" ? null : SignedBeforehand(o, uid, start.EndsWith("alone") ? null : CoordinatorKeyFor(uid)));
            })));

            Assert.True(ended.All(e => e.Result != null), $"{ended.Count(e => e.Result != null)} completed, {here.Refused} starts refused ({here.LastRefusal}); {ended.FirstOrDefault(e => e.Result == null)?.Error}");
            Assert.True(here.Refused > 0);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, here.MostAtOnce);
        }

        /// <summary>
        /// Every place of this network is held at the validators by ceremonies begun elsewhere in it, and one of them ends a while later: the
        /// creation waits for that and completes, and pays no fee. None ends: it gives up after a quarter of an hour and says what it needs.
        /// Cancelled as it waits, it ends then.
        /// </summary>
        [Theory]
        [InlineData("its own key", 200)]
        [InlineData("a web wallet's, signed alone", 100)]
        [InlineData("its own key", null)]
        [InlineData("a web wallet's, signed alone", null)]
        [InlineData("its own key", -30)]
        public async Task PlacesOfItsNetworkHeldByOthers_AreWaitedFor(string start, int? endsAfter)
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            using var gate = Gate(atTheHeight: !start.EndsWith("alone"));
            using var here = new CeremoniesHere(server) { FirstRoundsTake = TimeSpan.Zero };
            var others = Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE).Select(_ => UnderWayFrom(StartedFrom)).ToList();
            var wanted = true;
            using var waits = new Waits(seconds =>
            {
                foreach (var held in others) held.LastProgressTimestamp = TimeUtil.GetTime();
                if (endsAfter > 0 && seconds >= endsAfter) others[0].IsCompleted = true;
                if (endsAfter < 0 && seconds >= -endsAfter) wanted = false;
            });
            here.Add(1, keysHere: start == "its own key");
            var (owner, uid) = (here.Owners[0], FrostDkgAttestation.NewContractUid(here.Owners[0].Address));

            var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, stillWanted: () => wanted,
                payPriorityFee: () => throw new InvalidOperationException("no fee is to be paid"), preSignedAuths: start == "its own key" ? null : SignedBeforehand(owner, uid, null));

            if (endsAfter > 0)
            {
                Assert.True(run.Result != null, $"{run.Error} ({here.LastRefusal})");
                Assert.InRange(waits.Seconds, endsAfter.Value, endsAfter.Value + 150);
            }
            else if (endsAfter == null)
            {
                Assert.Null(run.Result);
                Assert.Contains("4 validator(s) it needs have as many key ceremonies of this leader, or from its network, under way as they take: begin again once some of those have ended.", run.Error);
                if (start == "its own key") Assert.InRange(waits.Seconds, FrostMPCService.WaitForPlacesSeconds - 20, FrostMPCService.WaitForPlacesSeconds + 20);
                else Assert.Equal(FrostMPCService.MaxPreSignedDkgAttempts, run.Attempts);
            }
            else
            {
                Assert.Equal("The ceremony was cancelled.", run.Error);
                Assert.InRange(waits.Seconds, -endsAfter.Value, -endsAfter.Value + 1);
            }
        }

        /// <summary>
        /// Some validators ask for the priority fee, and at others this network has as many ceremonies as it may; the floor needs both. No fee
        /// is paid before those others took the start: were it refused there again, the fee would be paid for nothing. Once they did, the fee
        /// is paid and the creation completes; and if they never do, nothing is paid. With a floor that can spare none, or some, and with many
        /// attempts, or the few that a web wallet's owner signed.
        /// </summary>
        [Theory]
        [InlineData(4, 4, 64, 1, true)]
        [InlineData(4, 4, 64, 10, true)]
        [InlineData(4, 4, 64, 500, false)]
        [InlineData(10, 7, 64, 10, true)]
        [InlineData(10, 7, 64, 500, false)]
        [InlineData(4, 4, 6, 2, true)]
        [InlineData(4, 4, 6, 500, false)]
        [InlineData(10, 7, 6, 1, true)]
        [InlineData(10, 7, 6, 3, true)]
        [InlineData(10, 7, 6, 500, false)]
        public async Task WhileItsNetworkHasAsManyAsItMay_NoFeeIsPaid(int validators, int needed, int attempts, int takenAfterWaits, bool completes)
        {
            var (paid, starts, startsAfterTheFee, tookIt) = (0, 0, 0, false);
            using var waits = new Waits();
            var all = Enumerable.Range(0, validators).Select(i => new VBTCValidator { ValidatorAddress = $"xM{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var each = validators - needed + 1;
            var (atTheirMost, full) = (all.Take(each).ToList(), all.Skip(each).Take(each).ToList());
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                starts++;
                if (paid > 0) startsAfterTheFee++;
                tookIt = starts - 2 >= takenAfterWaits;                            // they sat out once, were asked again, and are waited for from then on
                var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                foreach (var v in participants.Where(p => (!tookIt && atTheirMost.Contains(p)) || (paid == 0 && full.Contains(p))))
                {
                    attempt.Failed[v.ValidatorAddress] = full.Contains(v) ? FrostMPCService.PriorityFeeNeededFailure : "refused the DKG start (HTTP 429)";
                    attempt.Busy.Add(v.ValidatorAddress);
                    if (atTheirMost.Contains(v)) attempt.AtItsMost.Add(v.ValidatorAddress);
                }
                if (attempt.Failed.Count == 0)
                    (attempt.Error, attempt.Result) = (null, new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() });
                return Task.FromResult(attempt);
            };
            try
            {
                var owner = Signers[3];
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= needed ? null : $"Only {n} validator(s) are reachable;",
                    payPriorityFee: () => { Assert.True(tookIt, "paid while its network has as many there as it may"); paid++; return Task.FromResult(true); },
                    preSignedAuths: attempts < FrostMPCService.MaxDkgAttempts ? SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(attempts).ToList() : null);
                Assert.True((run.Result != null) == completes, $"{run.Error} after {run.Attempts}");
                Assert.Equal((completes ? 1 : 0, completes ? 1 : 0), (paid, startsAfterTheFee));
                if (!completes) Assert.Contains($"{each} validator(s) it needs have as many key ceremonies of this leader, or from its network", run.Error);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>All turns of the public creations, or of the S3C pool's, taken.</summary>
        private static async Task<List<IDisposable>> EveryTurn(bool isS3C = false)
        {
            var turns = new List<IDisposable>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++)
                turns.Add(await FrostMPCService.TurnToCreate(isS3C, TimeSpan.Zero, () => true, () => { }) ?? throw new InvalidOperationException($"only {i} turns are free"));
            Assert.Null(await FrostMPCService.TurnToCreate(isS3C, TimeSpan.Zero, () => true, () => { }));
            return turns;
        }

        /// <summary>
        /// A creation that waits its turn, by either route: it has looked for no validator yet, it is no stalled ceremony however long it
        /// waits, and it runs once a turn comes. Cancelled, it leaves the queue, its owner may begin again, and no turn is lost.
        /// </summary>
        [Theory]
        [InlineData("its own keys")]
        [InlineData("web wallets")]
        public async Task ACreationThatWaitsItsTurn_RunsWhenItComes_AndLeavesWhenCancelled(string owners)
        {
            using var reachable = new FrostDkgCreationRoomTests.Reachable();
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            using var here = new CeremoniesHere(server) { FirstRoundsTake = TimeSpan.Zero };
            here.Add(2, keysHere: owners == "its own keys");
            async Task<string> Begin(V owner)
            {
                var begun = owners == "web wallets" ? await CreateFromAWebWallet(owner) : JObject.Parse(await new VBTCController().InitiateMPCCeremony(owner.Address));
                Assert.True((bool)begun["Success"]!, begun.ToString());
                return (string)begun["CeremonyId"]!;
            }
            var priorLook = FrostMPCService.TurnLookedAtEvery;
            FrostMPCService.TurnLookedAtEvery = TimeSpan.FromMilliseconds(20);
            var turns = await EveryTurn();
            try
            {
                var (first, second) = (await Begin(here.Owners[0]), await Begin(here.Owners[1]));
                var waiting = VBTCController.HeldCeremony(second)!;
                waiting.LastProgressTimestamp = 1;
                await Task.Delay(300);
                Assert.Equal((CeremonyStatus.Initiated, 0, 0), (waiting.Status, waiting.ProgressPercentage, here.Ran));
                Assert.InRange(waiting.LastProgressTimestamp!.Value, TimeUtil.GetTime() - 5, TimeUtil.GetTime());

                Assert.True((bool)JObject.Parse(await new VBTCController().CancelCeremony(first, here.Owners[0].Address))["Success"]!);
                var again = await Begin(here.Owners[0]);
                await Task.Delay(200);
                turns[0].Dispose();
                turns[0].Dispose();                                                // given back once, however often
                Assert.Equal("Completed", (string?)(await EndOf(second))["Status"]);
                Assert.Equal("Completed", (string?)(await EndOf(again))["Status"]);
                Assert.Equal((2, 1), (here.Ran, here.MostAtOnce));                 // the cancelled one never ran
            }
            finally
            {
                turns.ForEach(t => t.Dispose());
                FrostMPCService.TurnLookedAtEvery = priorLook;
            }
            await Task.Delay(100);
            (await EveryTurn()).ForEach(t => t.Dispose());                         // all are back, and no more than there were
        }

        /// <summary>
        /// The signatures of a web wallet's owner are good for half an hour. A creation whose turn has not come by shortly before that ends, and
        /// says so. The turns of an S3C pool, whose validators are others, are its own.
        /// </summary>
        [Fact]
        public async Task ATurnThatDoesNotComeInTime_EndsTheCreation()
        {
            using var reachable = new FrostDkgCreationRoomTests.Reachable();
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            using var here = new CeremoniesHere(server);
            here.Add(1, keysHere: false);
            var (owner, turns) = (here.Owners[0], await EveryTurn());
            try
            {
                (await EveryTurn(isS3C: true)).ForEach(t => t.Dispose());
                var (id, session, at) = (FrostDkgAttestation.NewContractUid(owner.Address), FrostDkgLeaderAuth.NewSessionId(owner.Address), TimeUtil.GetTime() - FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 300);
                var begun = JObject.Parse(await new VBTCController().ExecuteMPCCeremonyRaw(new ExecuteMPCCeremonyRawPayload
                {
                    OwnerAddress = owner.Address, CeremonyId = id, SessionId = session, StartTimestamp = at, StartSignature = SignedBy(owner, $"{session}.{owner.Address}.{at}"),
                    ShareDistributionTimestamp = at, ShareDistributionSignature = SignedBy(owner, $"{session}.{owner.Address}.{at}"),
                }));
                Assert.True((bool)begun["Success"]!, begun.ToString());
                var ended = await EndOf(id);
                Assert.Equal("Failed", (string?)ended["Status"]);
                Assert.Contains("this one's turn did not come while its owner's signatures were good. Prepare and sign it again.", (string?)ended["ErrorMessage"]);
                Assert.Equal(0, here.Ran);
            }
            finally { turns.ForEach(t => t.Dispose()); }
        }

        /// <summary>Whatever creates a vault's key takes a turn first; a re-key, which validators do not count by network, names the vault it re-keys.</summary>
        [Fact]
        public void EveryCreation_TakesItsTurn()
        {
            var core = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(ThisFile()))!, "VerifiedXCore");
            var creations = 0;
            foreach (var file in System.IO.Directory.EnumerateFiles(core, "*.cs", System.IO.SearchOption.AllDirectories).Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}")))
            {
                var text = System.IO.File.ReadAllText(file);
                for (var (from, at) = (0, 0); (at = text.IndexOf("CoordinateDKGCeremony(", from, StringComparison.Ordinal)) >= 0; from = at + 1)
                {
                    if (!text[..at].EndsWith("FrostMPCService.", StringComparison.Ordinal)) continue;      // its declaration
                    if (text[at..text.IndexOf(");", at, StringComparison.Ordinal)].Contains("rekeyOf:")) continue;
                    creations++;
                    var method = text[text.LastIndexOf("\n        }", at, StringComparison.Ordinal)..at];
                    Assert.True(method.Contains("using var turn = await ItsTurn(", StringComparison.Ordinal), $"{file} creates a key without taking a turn: {text[at..Math.Min(at + 120, text.Length)]}");
                }
            }
            Assert.Equal(3, creations);
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }
}
