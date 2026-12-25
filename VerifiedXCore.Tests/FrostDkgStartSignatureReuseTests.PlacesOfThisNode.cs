using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The places at the validators that this node's own creations hold (FrostMPCService.Place), which a web wallet's creation waits for
    /// before one of its owner's few signed starts is sent; and what becomes of validators that are asked again after a wait.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static FrostMPCService.DkgAttempt Completed(string uid, IEnumerable<VBTCValidator> participants) =>
            new() { Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() } };

        /// <summary>One attempt after another as <paramref name="attempt"/> says (its number, its participants), from now until the result is disposed of.</summary>
        private sealed class EachAttempt : IDisposable
        {
            public readonly List<List<string>> Asked = new();
            public EachAttempt(Func<int, List<VBTCValidator>, FrostMPCService.DkgAttempt?> attempt)
            {
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
                {
                    Asked.Add(participants.Select(p => p.ValidatorAddress).ToList());
                    return Task.FromResult(attempt(Asked.Count, participants) ?? Completed(uid, participants));
                };
            }
            public void Dispose()
            {
                FrostMPCService.AttemptRunnerForTests = null;
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        private static FrostMPCService.DkgAttempt Refused(string address, bool networkFull)
        {
            var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
            attempt.Failed[address] = "refused the DKG start (HTTP 429)";
            attempt.Busy.Add(address);
            if (networkFull) attempt.AtItsMost.Add(address);
            return attempt;
        }

        private static async Task<List<FrostMPCService.Place>> PlacesOf(int count, string? owner = null, bool isS3C = false)
        {
            var places = new List<FrostMPCService.Place>();
            for (var i = 0; i < count; i++) places.Add(await FrostMPCService.PlaceFor(owner ?? $"another{i}", isS3C, null));
            return places;
        }

        /// <summary>How many more places a creation of this node finds.</summary>
        private static async Task<int> PlacesFree()
        {
            var taken = new List<FrostMPCService.Place>();
            for (var full = false; !full; )
            {
                var place = await FrostMPCService.PlaceFor($"free{taken.Count}", false, () => { full = true; return Task.FromResult(false); });
                taken.Add(place);
            }
            taken.ForEach(p => p.Dispose());
            return taken.Count - 1;
        }

        /// <summary>
        /// A web wallet's creation sends no start while this node's creations hold as many places as the validators take from one network, or
        /// its owner's as many as they take of one leader. It waits for neither others' places of an S3C pool, nor when it holds too little to
        /// lead (it ends at its start, and is counted nowhere); and one led with its owner's key here is asked again, so it goes on.
        /// </summary>
        [Theory]
        [InlineData("eight of others", 30)]
        [InlineData("seven of others", 0)]
        [InlineData("seven of its owner's", 30)]
        [InlineData("eight of an S3C pool", 0)]
        [InlineData("eight of others, its owner's key here", 0)]
        [InlineData("eight of others, its owner holds too little", 0)]
        public async Task AWebWalletsCreation_WaitsForAPlaceOfThisNodes(string held, int waitsFor)
        {
            var owner = held.EndsWith("too little") ? NewKey() : FundedKey();
            var places = await PlacesOf(held.StartsWith("eight") ? FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE : FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER,
                held.EndsWith("its owner's") ? owner.Address : null, held.EndsWith("pool"));
            using var waits = new Waits(seconds => { if (seconds >= waitsFor) places[0].Dispose(); });
            var free = -1;
            try
            {
                using var attempts = new EachAttempt((_, _) => { free = PlacesFree().Result; return null; });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, payPriorityFee: () => Task.FromResult(false),
                    preSignedAuths: held.EndsWith("key here") ? null : SignedBeforehand(owner, uid, null));
                Assert.True(run.Result != null, run.Error);
                Assert.InRange(waits.Seconds, waitsFor, waitsFor == 0 ? 0 : waitsFor + 5);
                // What is left of the eight as it runs. One that holds too little takes none.
                Assert.Equal(held.EndsWith("pool") ? 7 : held.EndsWith("its owner's") ? 1 : 0, free);
            }
            finally { places.ForEach(p => p.Dispose()); }
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, await PlacesFree());
        }

        /// <summary>A web wallet's creation that is cancelled as it waits for a place sends no start, and takes no place.</summary>
        [Fact]
        public async Task CancelledAsItWaitsForAPlaceOfThisNodes_ItRunsNoAttempt()
        {
            var places = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE);
            var wanted = true;
            using var waits = new Waits(seconds => { if (seconds >= 10) wanted = false; });
            try
            {
                using var attempts = new EachAttempt((_, _) => null);
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, stillWanted: () => wanted, preSignedAuths: SignedBeforehand(owner, uid, null));
                Assert.Equal((0, "The ceremony was cancelled."), (attempts.Asked.Count, run.Error));
                Assert.InRange(waits.Seconds, 10, 11);
            }
            finally { places.ForEach(p => p.Dispose()); }
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, await PlacesFree());
        }

        /// <summary>
        /// A re-key led by an owner who signed its start elsewhere (an S3C vault's move) is not counted by its network: it waits for no
        /// creation's place, and takes none, nor leaves one when it fails.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARekeySignedElsewhere_NeitherWaitsForACreationsPlaceNorTakesOne(bool delegated)
        {
            using var waits = new Waits();
            FrostMPCService.PlaceLeftFor = TimeSpan.FromMinutes(2);
            var places = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            var free = -1;
            using var full = await FrostMPCService.PlaceFor("the eighth", false, null);
            try
            {
                using var attempts = new EachAttempt((_, participants) =>
                {
                    full.Dispose();
                    free = PlacesFree().Result;
                    var attempt = new FrostMPCService.DkgAttempt { Error = "round 1", SomeTookTheStart = true };
                    attempt.Failed[participants[0].ValidatorAddress] = "did not provide a Round 1 commitment";
                    return attempt;
                });
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid();
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, rekeyOf: "vault",
                    preSignedAuths: SignedBeforehand(owner, uid, delegated ? CoordinatorKeyFor(uid) : null).Take(1).ToList());
                Assert.Null(run.Result);
                Assert.Equal((1, 0.0, 1, 1), (attempts.Asked.Count, waits.Seconds, free, await PlacesFree()));
            }
            finally { places.ForEach(p => p.Dispose()); }
        }

        /// <summary>
        /// A failed attempt leaves its place taken only where some validator took its start and nobody here can give it up: its owner signed it
        /// alone. The next attempt, beside seven others of this node, waits for that; and any other does not.
        /// </summary>
        [Theory]
        [InlineData(false, true, true)]
        [InlineData(false, false, false)]
        [InlineData(true, true, false)]
        public async Task AFailedAttempt_LeavesItsPlace_WhereNobodyCanGiveItUp(bool delegated, bool begun, bool waitsForIt)
        {
            var places = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            var ended = System.Diagnostics.Stopwatch.StartNew();
            using var waits = new Waits();
            FrostMPCService.PlaceLeftFor = TimeSpan.FromMilliseconds(400);
            FrostMPCService.WaitBetweenAttempts = time => { waits.Seconds += time.TotalSeconds; return Task.Delay(1); };
            try
            {
                using var attempts = new EachAttempt((n, participants) =>
                {
                    if (n > 1) return null;
                    // Every one of them took the start or none did, and each of them failed.
                    var attempt = new FrostMPCService.DkgAttempt { Error = "start", SomeTookTheStart = begun };
                    foreach (var p in participants) { attempt.Failed[p.ValidatorAddress] = "it had no room left for the ceremony"; attempt.Busy.Add(p.ValidatorAddress); }
                    ended.Restart();
                    return attempt;
                });
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour,
                    preSignedAuths: SignedBeforehand(owner, uid, delegated ? CoordinatorKeyFor(uid) : null).Take(3).ToList());
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((2, waitsForIt), (attempts.Asked.Count, waits.Seconds > 0));
                if (waitsForIt) Assert.True(ended.ElapsedMilliseconds >= 380, $"{ended.ElapsedMilliseconds} ms");
            }
            finally { places.ForEach(p => p.Dispose()); }
        }

        /// <summary>Whether some validator took a start, as the coordinator sends it: none that refused it, or could not be reached.</summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(1, true)]
        [InlineData(4, true)]
        public async Task AStart_IsTakenWhereSomeValidatorTookIt(int taken, bool begun)
        {
            var prior = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(request => Task.FromResult(new HttpResponseMessage(
                int.Parse(request.RequestUri!.Host.Split('.')[2]) < taken ? HttpStatusCode.OK : HttpStatusCode.Conflict) { Content = new StringContent("{}", Encoding.UTF8, "application/json") })));
            try
            {
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var (attempt, auth) = (new FrostMPCService.DkgAttempt(), SignedBeforehand(owner, uid, null)[0]);
                await FrostMPCService.BroadcastDKGStart(auth.SessionId, uid, owner.Address, AllFour(), 51, auth, attempt.Failed, null, attempt.Busy, attempt);
                Assert.Equal((4 - taken, begun), (attempt.Failed.Count, attempt.SomeTookTheStart));
            }
            finally { FrostMPCService.SigningHttpForTests = prior; }
        }

        /// <summary>
        /// A start that was sent to a validator and never answered may have been taken there, and holds a place then. One that found no
        /// connection was not, nor one last answered "too many". That answer is about its own try: an earlier one that was not answered may have
        /// been taken, as a validator looks at its room before it looks whether it holds the start.
        /// </summary>
        [Theory]
        [InlineData("cut off, then too many", true)]
        [InlineData("too many, then cut off, then too many", true)]
        [InlineData("cut off, then refused", true)]
        [InlineData("too many", false)]
        [InlineData("no answer", true)]
        [InlineData("cut off", true)]
        [InlineData("refused", false)]
        [InlineData("unreachable", false)]
        [InlineData("too many, then refused", false)]
        [InlineData("too many, then no answer", true)]
        public async Task AStart_WhoseAnswerIsLost_MayHaveBeenTaken(string how, bool mayBe)
        {
            using var waits = new Waits();
            var prior = FrostMPCService.SigningHttpForTests;
            var tries = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            using var client = new HttpClient(new SocketsHttpHandler
            {
                ConnectCallback = async (to, cancel) =>
                {
                    var each = how.Split(", then ");
                    var now = each[Math.Min(each.Length, tries.AddOrUpdate(to.DnsEndPoint.Host, 1, (_, n) => n + 1)) - 1];
                    if (now == "unreachable") await Task.Delay(-1, cancel);
                    if (now == "refused") throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
                    return new Connection(now == "no answer" ? null : now == "cut off" ? "" : "HTTP/1.1 429 Too Many Requests\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                }
            }) { Timeout = TimeSpan.FromSeconds(how.EndsWith("no answer") || how == "unreachable" ? 2 : 30) };
            FrostMPCService.SigningHttpForTests = client;
            try
            {
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var (attempt, auth) = (new FrostMPCService.DkgAttempt(), SignedBeforehand(owner, uid, null)[0]);
                await FrostMPCService.BroadcastDKGStart(auth.SessionId, uid, owner.Address, AllFour(), 51, auth, attempt.Failed, null, attempt.Busy, attempt);
                Assert.Equal(Enumerable.Repeat(how.EndsWith("too many") ? "refused the DKG start (HTTP 429)" : "did not answer the DKG start", 4), attempt.Failed.Values);
                Assert.Equal(mayBe, attempt.SomeTookTheStart);
            }
            finally { FrostMPCService.SigningHttpForTests = prior; }
        }

        /// <summary>A connection that takes a request and then gives <paramref name="answer"/> and ends; with none, it stays silent.</summary>
        private sealed class Connection : System.IO.Stream
        {
            private readonly System.IO.MemoryStream? _answer;
            private readonly System.Threading.CancellationTokenSource _closed = new();
            public Connection(string? answer) => _answer = answer == null ? null : new(Encoding.ASCII.GetBytes(answer));
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancel = default)
            {
                if (_answer != null) return _answer.Read(buffer.Span);
                try { await Task.Delay(-1, _closed.Token); } catch (OperationCanceledException) { }
                throw new System.IO.IOException("closed");
            }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, System.Threading.CancellationToken cancel = default) => default;
            public override Task FlushAsync(System.Threading.CancellationToken cancel) => Task.CompletedTask;
            protected override void Dispose(bool disposing) { _closed.Cancel(); base.Dispose(disposing); }
            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        /// <summary>
        /// A validator that was waited for, and is busy for another reason when it is asked again (too many signatures to check, say), is asked
        /// once more at once, and after a while if it is busy then too. With many attempts or the few that an owner signed.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(2, false)]
        [InlineData(2, true)]
        public async Task OneThatWasWaitedFor_AndIsThenBusy_IsAskedAgain(int timesBusy, bool fewStarts)
        {
            using var waits = new Waits();
            var busy = 0;
            var full = fewStarts ? 1 : 2;                                          // with many attempts it is asked again before it is waited for
            using var attempts = new EachAttempt((n, participants) =>
                n <= full ? Refused(participants[0].ValidatorAddress, networkFull: true) : busy++ < timesBusy ? Refused(participants[0].ValidatorAddress, networkFull: false) : null);
            var owner = FundedKey();
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, payPriorityFee: () => Task.FromResult(false),
                preSignedAuths: fewStarts ? SignedBeforehand(owner, uid, null) : null);
            Assert.True(run.Result != null, run.Error);
            Assert.Equal(full + timesBusy + 1, attempts.Asked.Count);
        }

        /// <summary>
        /// A validator that was waited for takes the start and gives its place away to a leader that paid: the fee is paid then, before one of
        /// the attempts is spent on asking it without. Busy once more after that, it is asked again, as any is that may not see the fee yet.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneThatWasWaitedFor_AndGivesThePlaceAway_IsPaidFor(bool fewStarts)
        {
            using var waits = new Waits();
            var (paid, busyAfterTheFee, full) = (0, 0, fewStarts ? 1 : 2);
            using var attempts = new EachAttempt((n, participants) =>
            {
                var needed = participants[0].ValidatorAddress;
                if (n <= full) return Refused(needed, networkFull: true);
                if (paid > 0 && busyAfterTheFee++ > 0) return null;
                var attempt = Refused(needed, networkFull: false);
                if (n == full + 1) attempt.LostPlace.Add(needed);
                return attempt;
            });
            var owner = FundedKey();
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, payPriorityFee: () => { paid++; return Task.FromResult(true); },
                preSignedAuths: fewStarts ? SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(FrostMPCService.MaxPreSignedDkgAttempts).ToList() : null);
            Assert.True(run.Result != null, run.Error);
            Assert.Equal((1, full + 3), (paid, attempts.Asked.Count));
        }

        /// <summary>
        /// A web wallet's creation that has too few validators left ends then. It does not wait for a place first: its failed start left one
        /// taken, beside seven of this node's others, and for as long as it waited its owner could not begin again.
        /// </summary>
        [Fact]
        public async Task ShortOfValidators_ACreationEndsWithoutWaitingForAPlace()
        {
            var places = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            using var waits = new Waits();
            FrostMPCService.PlaceLeftFor = TimeSpan.FromMilliseconds(400);
            FrostMPCService.WaitBetweenAttempts = time => { waits.Seconds += time.TotalSeconds; return Task.Delay(1); };
            try
            {
                using var attempts = new EachAttempt((_, participants) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "round 1", SomeTookTheStart = true };
                    attempt.Failed[participants[0].ValidatorAddress] = "did not provide a Round 1 commitment";
                    return attempt;
                });
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, preSignedAuths: SignedBeforehand(owner, uid, null));
                Assert.Contains("Only 3 validator(s) are reachable", run.Error);
                Assert.Equal((1, 0.0), (attempts.Asked.Count, waits.Seconds));
                Assert.Equal(0, await PlacesFree());                               // its own is taken still: the next creation waits for that
            }
            finally { places.ForEach(p => p.Dispose()); }
            await Task.Delay(450);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, await PlacesFree());
        }

        /// <summary>
        /// Short only of a validator that has as many of its network's as it takes, a web wallet's creation goes on. Its six starts last for as long
        /// as it may wait (<paramref name="hasRoomAt"/>, of 900 seconds), and it never waits without sending one after it: neither for that
        /// validator nor for a place of this node's, of which its failed starts leave one taken (<paramref name="placeLeftFor"/>) beside the others.
        /// </summary>
        [Theory]
        [InlineData(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1, FrostSessionStorage.DKG_UNPROGRESSED_SECONDS, 800)]
        [InlineData(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1, 10_000, 800)]
        [InlineData(0, FrostSessionStorage.DKG_UNPROGRESSED_SECONDS, 899)]
        public async Task ShortOnlyOfOneAtItsMost_ACreationAsksItAgainForAsLongAsItMayWait(int placesOfOthers, int placeLeftFor, int hasRoomAt)
        {
            var others = await PlacesOf(placesOfOthers);
            using var waits = new Waits();
            FrostMPCService.PlaceLeftFor = TimeSpan.Zero;                          // the place left is taken here, for as long by the seconds waited
            var left = new List<(FrostMPCService.Place Place, double Until)>();
            FrostMPCService.WaitBetweenAttempts = time =>
            {
                waits.Seconds += time.TotalSeconds;
                left.Where(l => waits.Seconds >= l.Until).ToList().ForEach(l => l.Place.Dispose());
                return Task.CompletedTask;
            };
            try
            {
                using var attempts = new EachAttempt((_, participants) =>
                {
                    if (waits.Seconds >= hasRoomAt) return null;
                    var refused = Refused(participants[0].ValidatorAddress, networkFull: true);
                    refused.SomeTookTheStart = true;                                          // the other three took it
                    left.Add((FrostMPCService.PlaceFor("its own", false, null).Result, waits.Seconds + placeLeftFor));
                    return refused;
                });
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour, preSignedAuths: SignedBeforehand(owner, uid, null));
                Assert.True(run.Result != null, $"after {waits.Seconds:0} s and {attempts.Asked.Count} starts: {run.Error}");
            }
            finally { left.ForEach(l => l.Place.Dispose()); others.ForEach(p => p.Dispose()); }
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, await PlacesFree());
        }

        /// <summary>
        /// As a web wallet's creation waits for a place of this node's, more validators come to be needed: its start goes to as many as are needed
        /// then, one that sat out among them, and no fee is paid for a key of too few.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task MoreComeToBeNeeded_AsACreationWaitsForAPlace(bool delegated, bool asksForTheFee)
        {
            var others = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            FrostMPCService.Place? eighth = null;
            using var waits = new Waits(seconds => { if (seconds >= 20) eighth?.Dispose(); });
            var needed = asksForTheFee ? 5 : 4;
            int Needed() => waits.Seconds >= 10 ? needed + 1 : needed;
            var all = Enumerable.Range(0, needed + 1).Select(i => new VBTCValidator { ValidatorAddress = $"xF{i}", IPAddress = "127.0.0.1" }).ToList();
            try
            {
                using var attempts = new EachAttempt((n, _) =>
                {
                    if (n > 1) return null;
                    eighth = FrostMPCService.PlaceFor("another's", false, null).Result;
                    var refused = Refused("xF0", networkFull: false);              // it sits out, as the others are enough
                    if (asksForTheFee) refused.Failed["xF0"] = FrostMPCService.PriorityFeeNeededFailure;
                    return refused;
                });
                if (asksForTheFee) FrostMPCService.RecentDkgFailures["xF5"] = (Utilities.TimeUtil.GetTime() + 3600, "lately");
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= Needed() ? null : $"Only {n} of {Needed()}",
                    payPriorityFee: () => Task.FromResult(true), preSignedAuths: SignedBeforehand(owner, uid, delegated ? CoordinatorKeyFor(uid) : null));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((2, needed + 1), (attempts.Asked.Count, attempts.Asked.Last().Count));
            }
            finally { eighth?.Dispose(); FrostMPCService.RecentDkgFailures.Clear(); others.ForEach(p => p.Dispose()); }
        }

        /// <summary>
        /// As a web wallet's creation waits for a place of this node's, fewer validators come to be needed: it goes on with those that need no fee,
        /// and none is paid.
        /// </summary>
        [Fact]
        public async Task FewerComeToBeNeeded_AsACreationWaitsForAPlace_AndNoFeeIsPaid()
        {
            var others = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            FrostMPCService.Place? eighth = null;
            var paid = 0;
            using var waits = new Waits(seconds => { if (seconds >= 20) eighth?.Dispose(); });
            int Needed() => waits.Seconds >= 10 ? 4 : 5;
            var all = Enumerable.Range(0, 5).Select(i => new VBTCValidator { ValidatorAddress = $"xF{i}", IPAddress = "127.0.0.1" }).ToList();
            try
            {
                using var attempts = new EachAttempt((n, _) =>
                {
                    if (n > 1) return null;
                    eighth = FrostMPCService.PlaceFor("another's", false, null).Result;
                    var refused = Refused("xF0", networkFull: false);
                    refused.Failed["xF0"] = FrostMPCService.PriorityFeeNeededFailure;
                    return refused;
                });
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= Needed() ? null : $"Only {n} of {Needed()}",
                    payPriorityFee: () => { paid++; return Task.FromResult(true); }, preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((0, 2), (paid, attempts.Asked.Count));
                Assert.Equal(new[] { "xF1", "xF2", "xF3", "xF4" }, run.Result!.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal));
            }
            finally { eighth?.Dispose(); others.ForEach(p => p.Dispose()); }
        }

        /// <summary>
        /// Six validators, five needed, six signed starts. xL0 is full throughout, and xL1 at its network's most for the first two after the fee. They are asked in
        /// turns, and xL1 has room beside the start that xL0 refuses: it holds a place since, and is the one that the last start goes to.
        /// </summary>
        [Fact]
        public async Task OneThatHoldsAPlace_IsAskedBeforeOneThatHasJustRefused()
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits();
            var all = Enumerable.Range(0, 6).Select(i => new VBTCValidator { ValidatorAddress = $"xL{i}", IPAddress = "127.0.0.1" }).ToList();
            var held = new List<string>();
            FrostMPCService.PlacesHeldForTests = at => held = at.Select(v => v.ValidatorAddress).ToList();
            try
            {
                using var attempts = new EachAttempt((n, participants) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    attempt.KeepPlaces.UnionWith(here);
                    if (n >= 5 && held.Contains("xL1")) { attempt.TookPlace.Add("xL1"); attempt.HadRoom.Add("xL1"); }
                    foreach (var address in here)
                    {
                        var full = address == "xL0" || (address == "xL1" && room.Paid > 0M && n <= 4);
                        if (full) attempt.Failed[address] = "refused the DKG start (HTTP 429)";
                        else if (room.Paid == 0M) attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure;
                        if (full && address == "xL1") attempt.AtItsMost.Add(address);
                    }
                    attempt.Busy.UnionWith(attempt.Failed.Keys);
                    return attempt.Failed.Count == 0 ? null : attempt;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= 5 ? null : $"Only {n} of 5",
                    payPriorityFee: () => { room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(6).ToList());
                Assert.True(run.Result != null, $"{run.Error} {string.Join(" | ", attempts.Asked.Select(a => string.Join(",", a.Select(x => x[2..]))))}");
                Assert.Equal(new[] { "xL1", "xL2", "xL3", "xL4", "xL5" }, run.Result!.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal));
            }
            finally { FrostMPCService.PlacesHeldForTests = null; }
        }

        /// <summary>
        /// The priority fee counts for some blocks only. A creation that must wait for a place of this node's waits before it pays the fee, and
        /// its start follows the fee at once.
        /// </summary>
        [Fact]
        public async Task TheFeeIsPaid_OnlyOnceThereIsAPlaceOfThisNodes()
        {
            var others = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            FrostMPCService.Place? eighth = null;
            using var waits = new Waits(seconds => { if (seconds >= 60) eighth?.Dispose(); });
            var (paidAt, startedAt) = (new List<double>(), 0.0);
            try
            {
                using var attempts = new EachAttempt((n, participants) =>
                {
                    startedAt = waits.Seconds;
                    if (n > 1) return null;
                    eighth = FrostMPCService.PlaceFor("another's", false, null).Result;
                    var asks = Refused(participants[0].ValidatorAddress, networkFull: false);
                    asks.Failed[participants[0].ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                    return asks;
                });
                var owner = FundedKey();
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, AllFour(), 51, participantShortfall: AllOfFour,
                    payPriorityFee: () => { paidAt.Add(waits.Seconds); return Task.FromResult(true); }, preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)));
                Assert.True(run.Result != null, run.Error);
                Assert.True(waits.Seconds >= 60);
                Assert.Equal(startedAt, Assert.Single(paidAt));
            }
            finally { eighth?.Dispose(); others.ForEach(p => p.Dispose()); }
        }

        /// <summary>
        /// Of the validators waited for, an owner's few starts are spent on no more than the floor needs, and on those refused last first: the
        /// others were refused for want of a place a while ago, and may be again. As it waits, the creation takes no place of this node's.
        /// </summary>
        [Fact]
        public async Task OfThoseWaitedFor_TheFewStartsAskThoseRefusedLast()
        {
            var free = int.MaxValue;
            using var waits = new Waits(_ => free = Math.Min(free, PlacesFree().Result));
            var all = Enumerable.Range(0, 5).Select(i => new VBTCValidator { ValidatorAddress = $"xW{i}", IPAddress = "127.0.0.1" }).ToList();
            using var attempts = new EachAttempt((n, _) => n <= 2 ? Refused(all[n - 1].ValidatorAddress, networkFull: true) : null);
            var owner = FundedKey();
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: AllOfFour, preSignedAuths: SignedBeforehand(owner, uid, null).Take(4).ToList());
            Assert.True(run.Result != null, run.Error);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE, free);
            Assert.Equal(new[] { "xW1", "xW2", "xW3", "xW4" }, attempts.Asked[2].OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// In the largest ceremonies nearly every attempt is needed for the validators that may fail one after another, those that are waited for
        /// among them. The waits for places are spaced so that these attempts are there still when the places come free, late as that is.
        /// </summary>
        [Fact]
        public async Task HoweverLateItsPlacesComeFree_AnAttemptIsLeftForEachValidatorThatMayFail()
        {
            using var waits = new Waits();
            var needed = FrostDkgAttestation.RequiredParticipants(512, FrostDkgAttestation.PublicParticipationShare);
            var all = Enumerable.Range(0, 512).Select(i => new VBTCValidator { ValidatorAddress = $"xN{i:D3}", IPAddress = "127.0.0.1" }).ToList();
            var spare = all.Count - needed;
            var failed = 0;
            using var attempts = new EachAttempt((_, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                if (waits.Seconds < 700)
                    foreach (var full in all.Take(spare + 1).Select(v => v.ValidatorAddress)) { attempt.Failed[full] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(full); attempt.AtItsMost.Add(full); }
                else if (failed < spare) attempt.Failed[all[^++failed].ValidatorAddress] = "did not finish the key ceremony";
                else return null;
                return attempt;
            });
            var owner = FundedKey();
            var run = await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, all, 51,
                participantShortfall: n => n >= needed ? null : $"Only {n} of {needed}", payPriorityFee: () => Task.FromResult(false));
            Assert.True(run.Result != null, run.Error);
            Assert.Equal((spare, needed), (failed, run.Result!.ParticipantAddresses.Count));
        }

        /// <summary>
        /// The priority fee is paid, and then a validator says that this network has as many ceremonies there as it may. The creation waits as
        /// long as the fee counts at the validators, and no longer: they would ask for it again. Less than the price of a place wins none.
        /// Nor does the last of a web wallet's few starts wait to the end of the time then: the fee counts for some blocks only.
        /// </summary>
        [Theory]
        [InlineData(true, false, 1)]
        [InlineData(false, false, 0)]
        [InlineData(false, false, 0.9999)]
        [InlineData(true, true, 1)]
        public async Task AfterTheFeeIsPaid_ACreationWaitsOnlyWhileItCounts(bool counts, bool fewStarts, double countsFor)
        {
            using var waits = new Waits();
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var (paid, all) = (0, AllFour());
            using var attempts = new EachAttempt((n, _) =>
            {
                if (paid > 0) return waits.Seconds > 0 ? null : Refused(all[1].ValidatorAddress, networkFull: true);
                var asks = Refused(all[0].ValidatorAddress, networkFull: false);
                asks.Failed[all[0].ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                return asks;
            });
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: AllOfFour,
                payPriorityFee: () => { paid++; room.Paid = (decimal)countsFor * FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                preSignedAuths: fewStarts ? SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(3).ToList() : null);
            Assert.Equal((1, counts, counts), (paid, run.Result != null, waits.Seconds > 0));
            Assert.InRange(waits.Seconds, 0, 1.25 * FrostSessionStorage.DKG_UNPROGRESSED_SECONDS);
            if (!counts) Assert.Contains("begin again once some of those have ended", run.Error);
        }

        /// <summary>
        /// Once its fee is paid a creation keeps a validator that says its network has as many ceremonies there as it may, and asks it again
        /// after a wait each time, not at once until no attempt is left. When the fee counts no more it asks without waiting: a place may
        /// have come free by then.
        /// </summary>
        [Theory]
        [InlineData(300, 10_000)]
        [InlineData(10_000, 200)]
        public async Task OnceTheFeeIsPaid_OneAtItsMost_IsAskedAgainAfterAWait_AndWithoutOneInTheEnd(int hasRoomAfter, int countsFor)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits(seconds => { if (seconds >= countsFor) room.Paid = 0M; });
            var (paid, afterTheFee, all) = (0, 0, AllFour());
            using var attempts = new EachAttempt((n, _) =>
            {
                if (paid > 0) return waits.Seconds >= hasRoomAfter || (waits.Seconds >= countsFor && ++afterTheFee > 3) ? null : Refused(all[1].ValidatorAddress, networkFull: true);
                var asks = Refused(all[0].ValidatorAddress, networkFull: false);
                asks.Failed[all[0].ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                return asks;
            });
            var run = await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, all, 51, participantShortfall: AllOfFour,
                payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); });
            Assert.True(run.Result != null, run.Error);
            Assert.Equal(1, paid);
            Assert.InRange(waits.Seconds, Math.Min(hasRoomAfter, countsFor), FrostMPCService.WaitForPlacesSeconds);
            // The one that asks for the fee, one asked again at once, one after each wait of thirty seconds or more, and those without a wait in the end.
            Assert.InRange(attempts.Asked.Count, 4, 3 + (int)(waits.Seconds / 30) + 1 + afterTheFee);
        }

        /// <summary>
        /// While a creation whose fee is paid runs, a place is held for it at a validator that was at its network's most. One that has a place
        /// for it by then is not waited for: it is asked at once when it is needed. One that has none is, but not once the
        /// fee counts no more: it is asked at once then too. Nor is the network's limit named for the first when no start is left.
        /// </summary>
        [Theory]
        [InlineData(true, 6, true)]
        [InlineData(false, 6, true)]
        [InlineData(false, 6, false)]
        [InlineData(true, 3, true)]
        [InlineData(false, 3, true)]
        public async Task OneAtItsMost_ThatHasAPlaceBesideAnAttempt_IsNotWaitedFor(bool hasAPlace, int starts, bool feeCountsOn)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits();
            var all = Enumerable.Range(0, 6).Select(i => new VBTCValidator { ValidatorAddress = $"xH{i}", IPAddress = "127.0.0.1" }).ToList();
            var held = new List<string>();
            FrostMPCService.PlacesHeldForTests = at => held.Add(string.Join(",", at.Select(v => v.ValidatorAddress)));
            try
            {
                using var attempts = new EachAttempt((n, _) =>
                {
                    if (n == 2) return Refused("xH1", networkFull: true);
                    if (n > 3) return null;
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    if (n == 1)
                        foreach (var asks in new[] { "xH0", "xH1", "xH2" }) { attempt.Failed[asks] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(asks); }
                    else
                    {
                        attempt.Began = true;
                        foreach (var fails in new[] { "xH4", "xH5" }) attempt.Failed[fails] = "did not finish the key ceremony";
                        if (hasAPlace) attempt.TookPlace.Add("xH1");
                        if (!feeCountsOn) room.Paid = 0M;
                    }
                    return attempt;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: AllOfFour,
                    payPriorityFee: () => { room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(starts).ToList());
                Assert.True((run.Result != null) == (starts > 3), run.Error);
                if (starts == 3)
                {
                    Assert.Equal(!hasAPlace, run.Error!.Contains("begin again once some of those have ended"));
                    return;
                }
                Assert.Equal(new[] { "", "", "xH1", "" }, held);
                Assert.Equal(new[] { "xH0", "xH1", "xH2", "xH3" }, attempts.Asked.Last().OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(hasAPlace || !feeCountsOn, waits.Seconds == 0);
            }
            finally { FrostMPCService.PlacesHeldForTests = null; }
        }

        /// <summary>
        /// A wait begun while the fee counts ends with the block in which it counts no more: the next start is sent while validators
        /// count it still. That is looked up once a block. Smaller fees of the owner's may count on: they win no place. A wait whose fee counts on goes
        /// to its end, and so does one before any is paid.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        [InlineData(false, 0.00002)]
        [InlineData(false, 0.9999)]
        [InlineData(null)]
        public async Task AWaitOnceTheFeeIsPaid_EndsWithTheBlockInWhichItCountsNoMore(bool? countsOn, double otherFees = 0)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address);
            var (paid, reads, readsBefore, readsWrong) = (0M, 0, -1, 0);
            FrostSessionStorage.TicketFeesForTests = _ => { reads++; return paid; };
            var tip = Globals.LastBlock;
            using var waits = new Waits(seconds =>
            {
                if (readsBefore < 0) readsBefore = reads;
                if (reads - readsBefore != (countsOn == null ? 0 : ((int)Math.Ceiling(seconds) - 1) / 10)) readsWrong++;
                if (seconds % 10 != 0) return;
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = Globals.LastBlock.Height + 1 };
                if (seconds == 20 && countsOn == false) paid = (decimal)otherFees;
            });
            var all = Enumerable.Range(0, 6).Select(i => new VBTCValidator { ValidatorAddress = $"xW{i}", IPAddress = "127.0.0.1" }).ToList();
            try
            {
                using var attempts = new EachAttempt((n, _) =>
                {
                    if (countsOn == null) n++;                                // none asks for a fee
                    if (n == 2) return Refused("xW1", networkFull: true);
                    if (n > 3) return null;
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed", Began = n == 3 };
                    foreach (var address in n == 1 ? new[] { "xW0", "xW1", "xW2" } : new[] { "xW4", "xW5" })
                        attempt.Failed[address] = n == 1 ? FrostMPCService.PriorityFeeNeededFailure : "did not finish the key ceremony";
                    if (n == 1) attempt.Busy.UnionWith(attempt.Failed.Keys);
                    return attempt;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: AllOfFour,
                    payPriorityFee: () => { paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(6).ToList());
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((countsOn == null ? 3 : 4, 0), (attempts.Asked.Count, readsWrong));
                if (countsOn == false) Assert.Equal(20, waits.Seconds);
                else Assert.InRange(waits.Seconds, 30, 150);
            }
            finally { Globals.LastBlock = tip; }
        }

        /// <summary>
        /// Two kinds of validators refuse once the fee is paid: one is at its network's most, others stay full. Whichever has a place first is
        /// asked in time. Asked alone, those that stayed full used up every attempt there was; and they are not left out for the other, above all not
        /// where that one would not be enough.
        /// </summary>
        [Theory]
        [InlineData(20, 1, false)]
        [InlineData(60, 1, false)]
        [InlineData(300, 1, false)]
        [InlineData(100, 1, true)]
        [InlineData(100, 3, true)]
        [InlineData(20, 1, true, 6)]
        [InlineData(60, 1, true, 6)]
        [InlineData(100, 1, true, 6)]
        public async Task OneAtItsMost_AndThoseThatStayFull_AreAskedInTurns(int hasRoomAt, int stayFull, bool fullOnesHaveRoom, int starts = 0)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits();
            var all = Enumerable.Range(0, 9 + stayFull).Select(i => new VBTCValidator { ValidatorAddress = $"xT{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var needed = all.Count - (stayFull + 1) / 2;                           // the one at its most is as good as one that stays full, not as three
            var (paid, over) = (0, 0.0);
            using var attempts = new EachAttempt((n, participants) =>
            {
                var hasRoom = over >= hasRoomAt;
                var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                foreach (var address in participants.Select(p => p.ValidatorAddress))
                {
                    var (one, full) = (address == "xT00", string.CompareOrdinal(address, $"xT{stayFull:D2}") <= 0 && address != "xT00");
                    if (one && !(hasRoom && !fullOnesHaveRoom)) { attempt.Failed[address] = "refused the DKG start (HTTP 429)"; attempt.AtItsMost.Add(address); }
                    else if (paid == 0) attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure;
                    else if (full && !(hasRoom && fullOnesHaveRoom)) attempt.Failed[address] = "refused the DKG start (HTTP 429)";
                }
                attempt.Busy.UnionWith(attempt.Failed.Keys);
                over = waits.Seconds + 9 * n;                                      // a refused attempt is over in seconds
                return attempt.Failed.Count == 0 ? null : attempt;
            });
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51,
                participantShortfall: n => n >= needed ? null : $"Only {n} of {needed}", payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                preSignedAuths: starts == 0 ? null : SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(starts).ToList());
            Assert.True(run.Result != null, $"{run.Error} {string.Join(" | ", attempts.Asked.Select(a => string.Join(",", a.Select(x => x[2..]))))} waited {waits.Seconds:0}");
            Assert.Equal((1, fullOnesHaveRoom), (paid, !run.Result!.ParticipantAddresses.Contains("xT00")));
            Assert.InRange(over, hasRoomAt, hasRoomAt + 200);                      // well before the fee counts no more
        }

        /// <summary>
        /// Validators that are dropped for want of a place come back when the fee is paid, and sit the next attempt out as the floor holds without
        /// them. When one of them is needed after that, it is asked at once, though another is at its network's most: it may have room. Where few
        /// starts are signed, only as it had room beside the attempt before (<paramref name="hadRoom"/>): asked for a place then, it took the start.
        /// </summary>
        [Theory]
        [InlineData(64, false)]
        [InlineData(8, false)]
        [InlineData(6, true)]
        public async Task OneThatSatTheLastAttemptOut_IsAskedBeforeAnyWait(int starts, bool hadRoom)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits();
            var all = Enumerable.Range(0, 8).Select(i => new VBTCValidator { ValidatorAddress = $"xS{i}", IPAddress = "127.0.0.1" }).ToList();
            var (paid, held) = (0, false);
            FrostMPCService.PlacesHeldForTests = at => held = hadRoom && at.Any(v => v.ValidatorAddress == "xS0");
            try
            {
                using var attempts = new EachAttempt((n, participants) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                    if (held) { attempt.TookPlace.Add("xS0"); attempt.HadRoom.Add("xS0"); }
                    foreach (var address in participants.Select(p => p.ValidatorAddress))
                    {
                        if (address == "xS1" || (address == "xS0" && hadRoom && paid == 0)) attempt.AtItsMost.Add(address);
                        if (attempt.AtItsMost.Contains(address) || (address == "xS0" && paid == 0)) attempt.Failed[address] = "refused the DKG start (HTTP 429)";
                        else if (paid == 0) attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure;
                        attempt.Busy.UnionWith(attempt.Failed.Keys);
                    }
                    if (attempt.Failed.Count == 0 && participants.Any(p => p.ValidatorAddress == "xS2")) { attempt.Began = true; attempt.Failed["xS2"] = "did not finish the key ceremony"; }
                    return attempt.Failed.Count == 0 ? null : attempt;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= 6 ? null : $"Only {n} of 6",
                    payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    preSignedAuths: starts == 64 ? null : SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(starts).ToList());
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((1, 0.0), (paid, waits.Seconds));
                Assert.Equal(new[] { "xS0", "xS3", "xS4", "xS5", "xS6", "xS7" }, run.Result!.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal));
            }
            finally { FrostMPCService.PlacesHeldForTests = null; }
        }

        /// <summary>
        /// Eight validators, seven needed, six signed starts. xS0 is busy until the fee is paid, and has room for a minute then; xS2 is at its
        /// network's most from then on. xS0 took a start beside the first attempt after the fee: it is asked at once, though it is of a version
        /// that does not say that it keeps places (<paramref name="older"/>).
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneThatHadRoomBesideTheLastAttempt_IsAskedAtOnce_WhetherOrNotItKeepsPlaces(bool older)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits();
            var all = Enumerable.Range(0, 8).Select(i => new VBTCValidator { ValidatorAddress = $"xS{i}", IPAddress = "127.0.0.1" }).ToList();
            var (paid, held) = (0, false);
            FrostMPCService.PlacesHeldForTests = at => held = at.Any(v => v.ValidatorAddress == "xS0");
            try
            {
                using var attempts = new EachAttempt((n, participants) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                    if (held) attempt.HadRoom.Add("xS0");
                    if (held && !older) attempt.TookPlace.Add("xS0");
                    foreach (var address in participants.Select(p => p.ValidatorAddress))
                    {
                        if (address == "xS2" && paid > 0) { attempt.Failed[address] = "refused the DKG start (HTTP 429)"; attempt.AtItsMost.Add(address); }
                        else if (address == "xS0" && (paid == 0 || waits.Seconds > 0)) attempt.Failed[address] = "refused the DKG start (HTTP 503)";
                        else if (paid == 0) attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure;
                    }
                    attempt.Busy.UnionWith(attempt.Failed.Keys);
                    return attempt.Failed.Count == 0 ? null : attempt;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= 7 ? null : $"Only {n} of 7",
                    payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(6).ToList());
                Assert.True(run.Result != null, $"waited {waits.Seconds:0} s; asked: {string.Join(" | ", attempts.Asked.Select(a => string.Join(",", a.Select(x => x[2..]))))}; {run.Error}");
                Assert.Equal((1, 0.0), (paid, waits.Seconds));
            }
            finally { FrostMPCService.PlacesHeldForTests = null; }
        }

        /// <summary>
        /// Eight validators, seven needed, every place taken. xS0 names more than the fee: it is dropped before that is paid, and has no room after
        /// it. xS2 is at its network's most in the first start after the fee, and has room from then on. The few starts an owner signed are not
        /// spent on asking xS0 again: it was asked for a place beside that start, and gave none.
        /// </summary>
        [Theory]
        [InlineData(6)]
        [InlineData(64)]
        public async Task StartsSignedBeforehand_AreNotSpentOnOneThatIsOutbid(int starts)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            using var waits = new Waits();
            var all = Enumerable.Range(0, 8).Select(i => new VBTCValidator { ValidatorAddress = $"xS{i}", IPAddress = "127.0.0.1" }).ToList();
            var (paid, paidAt, held) = (0, 0, new List<string>());
            FrostMPCService.PlacesHeldForTests = at => held = at.Select(v => v.ValidatorAddress).ToList();
            try
            {
                using var attempts = new EachAttempt((n, participants) =>
                {
                    if (paid > 0 && paidAt == 0) paidAt = n;
                    var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                    var hasRoom = paid > 0 && (n > paidAt || waits.Seconds > 0);
                    if (hasRoom && held.Contains("xS2")) { attempt.TookPlace.Add("xS2"); attempt.HadRoom.Add("xS2"); }
                    foreach (var address in participants.Select(p => p.ValidatorAddress))
                    {
                        attempt.KeepPlaces.Add(address);
                        if (address == "xS2" && paid > 0 && !hasRoom) { attempt.Failed[address] = "refused the DKG start (HTTP 429)"; attempt.AtItsMost.Add(address); }
                        else if (paid == 0 || address == "xS0") { attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure; attempt.FeeThatWins[address] = address == "xS0" ? 1.01M : 1M; }
                        else attempt.TookPlace.Add(address);
                        if (attempt.Failed.ContainsKey(address)) attempt.Busy.Add(address);
                    }
                    return attempt.Failed.Count == 0 ? null : attempt;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: n => n >= 7 ? null : $"Only {n} of 7",
                    payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)).Take(starts).ToList());
                Assert.True(run.Result != null, $"paid {paid}, waited {waits.Seconds:0} s; asked: {string.Join(" | ", attempts.Asked.Select(a => string.Join(",", a.Select(x => x[2..]))))}; {run.Error}");
            }
            finally { FrostMPCService.PlacesHeldForTests = null; }
        }

        /// <summary>
        /// A validator that is dropped for want of a place, comes back after a wait and then fails the ceremony by its own output is dropped for
        /// that: it does not come back with those that only had no room, as the fee is paid.
        /// </summary>
        [Fact]
        public async Task OneThatHadNoRoom_AndThenFailed_DoesNotComeBackWithTheFee()
        {
            using var waits = new Waits();
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var all = Enumerable.Range(0, 5).Select(i => new VBTCValidator { ValidatorAddress = $"xD{i}", IPAddress = "127.0.0.1" }).ToList();
            var (paid, failed) = (0, 0);
            using var attempts = new EachAttempt((n, participants) =>
            {
                var here = participants.Select(p => p.ValidatorAddress).ToHashSet();
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                if (waits.Seconds == 0)
                    foreach (var full in here.Where(a => a is "xD0" or "xD1")) { attempt.Failed[full] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(full); attempt.AtItsMost.Add(full); }
                else if (here.Contains("xD0")) { failed++; attempt.Began = true; attempt.Failed["xD0"] = "gave a share that does not match its commitment"; attempt.Proven.Add("xD0"); }
                else if (paid == 0) { attempt.Failed["xD2"] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add("xD2"); }
                else { attempt.Began = true; attempt.Failed["xD3"] = "did not finish the key ceremony"; }
                return attempt;
            });
            var run = await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, all, 51, participantShortfall: AllOfFour,
                payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); });
            FrostMPCService.RecentDkgFailures.Clear();
            Assert.Equal((null, 1, 1), (run.Result, paid, failed));
            Assert.StartsWith("gave a share", run.Excluded["xD0"]);
        }

        /// <summary>
        /// What the owner paid is read from the blocks it still counts in, some megabytes. Every validator may say that this network has as many
        /// there as it may: that is looked up a few times an attempt, not once for each of them.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(512)]
        public async Task WhatCountsOfTheFee_IsNotReadForEachValidator(int validators)
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address);
            using var waits = new Waits();
            var (reads, before, most, paid) = (0, 0, 0, 0);
            FrostSessionStorage.TicketFeesForTests = _ => { reads++; return paid * FrostSessionStorage.DkgPriorityFeePerPlace; };
            var all = Enumerable.Range(0, validators).Select(i => new VBTCValidator { ValidatorAddress = $"xR{i:D3}", IPAddress = "127.0.0.1" }).ToList();
            using var attempts = new EachAttempt((n, participants) =>
            {
                if (n > 1) most = Math.Max(most, reads - before);
                before = reads;
                if (n == 5) return null;
                var attempt = new FrostMPCService.DkgAttempt { Error = "start" };
                foreach (var address in participants.Select(p => p.ValidatorAddress))
                {
                    attempt.Failed[address] = paid == 0 ? FrostMPCService.PriorityFeeNeededFailure : "refused the DKG start (HTTP 429)";
                    attempt.Busy.Add(address);
                    if (paid > 0) attempt.AtItsMost.Add(address);
                }
                return attempt;
            });
            var run = await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, all, 51,
                participantShortfall: n => n >= validators * 9 / 10 ? null : "too few", payPriorityFee: () => { paid++; return Task.FromResult(true); });
            Assert.True(run.Result != null, run.Error);
            Assert.InRange(most, 1, 9);
        }

        /// <summary>Validators keep the places of a creation whose fee is paid: its next start waits for none of this node's, as the fee counts for some blocks only.</summary>
        [Fact]
        public async Task OnceItsFeeIsPaid_ACreationWaitsForNoPlaceOfThisNodes()
        {
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var others = await PlacesOf(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1);
            using var waits = new Waits();
            var all = AllFour();
            try
            {
                using var attempts = new EachAttempt((n, _) =>
                {
                    if (n > 2) return null;
                    if (n == 2) others.Add(FrostMPCService.PlaceFor("another's", false, null).Result);
                    var refused = Refused(all[n].ValidatorAddress, networkFull: false);
                    if (n == 1) refused.Failed[all[n].ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                    return refused;
                });
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, all, 51, participantShortfall: AllOfFour,
                    payPriorityFee: () => { room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); }, preSignedAuths: SignedBeforehand(owner, uid, CoordinatorKeyFor(uid)));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((3, 0.0), (attempts.Asked.Count, waits.Seconds));
            }
            finally { others.ForEach(p => p.Dispose()); }
        }

        /// <summary>Which of the refusals that validators of this version and of the last give a start for too many ceremonies is about its network.</summary>
        [Theory]
        [InlineData("Too many key ceremonies under way from this network (cap 8). Try again shortly.", true)]
        [InlineData("Too many open DKG sessions for this leader or its network. Finish or abandon them first.", true)]
        [InlineData("Too many open DKG sessions for this leader (cap 7). Finish or abandon them first.", false)]
        [InlineData("Too many open DKG sessions. Try again later.", false)]
        public void ARefusalAboutItsNetwork_IsKnownByItsWords(string refusal, bool network) =>
            Assert.Equal(network, FrostSessionStorage.ItsNetworkHasAsManyAsItMay("{\"Success\":false,\"Message\":\"" + refusal + "\"}"));
    }
}
