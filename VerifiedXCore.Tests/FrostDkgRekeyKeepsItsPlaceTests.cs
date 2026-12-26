using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The turn to lead a due key's re-key passes on every six minutes, and one validator that fails at the last step costs an attempt of
    /// nearly as long. A re-key that had to get past many of them lost its place to the leaders after it: at 512 validators, which have
    /// seven places each, none with more than fifty such validators completed, though its floor could spare a hundred. A re-key begun in
    /// turn has its place kept between its attempts, and the ones that have run longest keep theirs whoever's turn it is.
    /// </summary>
    [Collection("FrostDkgRetry")]
    public class FrostDkgRekeyKeepsItsPlaceTests : IDisposable
    {
        private const int TurnSeconds = 360;                                       // BtcVaultKeyService.TurnBlocks
        private readonly Func<TimeSpan, Task> _priorWait = FrostMPCService.WaitBetweenAttempts;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly LiteDB.LiteDatabase _priorStore = VerifiedXCore.Data.DbContext.DB_BtcAttest;
        private readonly LiteDB.LiteDatabase _store = new(new System.IO.MemoryStream());

        public FrostDkgRekeyKeepsItsPlaceTests() { (Globals.FrostFFIAvailable, VerifiedXCore.Data.DbContext.DB_BtcAttest) = (true, _store); Clear(); }

        public void Dispose()
        {
            Clear();
            (FrostMPCService.WaitBetweenAttempts, FrostMPCService.AttemptRunnerForTests, FrostMPCService.PlacesHeldForTests, Globals.FrostFFIAvailable) = (_priorWait, null, null, _priorLibrary);
            (FrostSessionStorage.CeremonyValidatorsForTests, FrostSessionStorage.DueKeysForTests, FrostSessionStorage.RekeyTurnHolderForTests) = (null, null, null);
            VerifiedXCore.Data.DbContext.DB_BtcAttest = _priorStore;
            _store.Dispose();
        }

        private static void Clear()
        {
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
            FrostSessionStorage.DKGSessions.Clear();
            FrostSessionStorage.ForgetDkgStarts();
        }

        private static List<VBTCValidator> Validators(int n) =>
            Enumerable.Range(0, n).Select(i => new VBTCValidator { ValidatorAddress = $"xS{i:D3}", IPAddress = "127.0.0.1" }).ToList();

        /// <summary>
        /// The re-keys of due vaults as one honest validator sees them, in its real room, by a clock of its own. Each vault's turn goes from leader to
        /// leader, and each of those begins its re-key in its turn and runs its attempts back to back from then on, up to five and a half minutes each,
        /// for as long as this validator takes its starts.
        /// </summary>
        private sealed class Room
        {
            private sealed class Other { public string Leader = "", Vault = ""; public DKGSession? Session; public long Since, Lasts, RefusedFor; public int Fails; }

            private const int Slow = 330;
            private readonly Random _random;
            private readonly List<string> _all;
            private readonly int _vaults;
            private readonly double _floor;
            private readonly List<Other> _others = new();
            private readonly long _due = 1_000_000;
            private long _began = -1;
            private int _ids;
            public long Now = 1_000_000;
            public readonly string Me;
            public int Failing, PlacesLost, Refused, MostAtOnce, HonestThatRefuse;
            /// <summary>The first leaders of so many vaults hold on: a start each nine minutes, given up at once, and never a key.</summary>
            public int HoldOn;
            /// <summary>With it, the other leaders' re-keys complete once so many of their attempts failed slowly, and their vaults are due no more. Null: they never do.</summary>
            public int? OthersFail;
            /// <summary>When each vault had its new key.</summary>
            public readonly Dictionary<string, long> Done = new();

            /// <param name="vaults">How many vaults are due; the first is the one the re-key under test is for.</param>
            /// <param name="myTurn">Which of its turns this leader's is, none if it is below 0. The leaders before it never complete their own re-keys.</param>
            public Room(int validators, int failing, double floor, int vaults, int myTurn, int seed)
            {
                (_random, Failing, _floor, _vaults, Me) = (new Random(seed), failing, floor, vaults, $"v0-L{myTurn}");
                _all = Validators(validators).Select(v => v.ValidatorAddress).ToList();
                FrostSessionStorage.CeremonyValidatorsForTests = () => validators;
                FrostSessionStorage.DueKeysForTests = () => vaults;
                FrostSessionStorage.RekeyTurnHolderForTests = vault => Done.ContainsKey(vault) ? null : $"{vault}-L{Turn}";
                FrostMPCService.WaitBetweenAttempts = time => { Pass((long)time.TotalSeconds); return Task.CompletedTask; };
                FrostMPCService.AttemptRunnerForTests = Run;
                Pass(myTurn * TurnSeconds);
            }

            private long Turn => (Now - _due) / TurnSeconds;
            private int Rekeys => FrostSessionStorage.DkgPlaceHolders().Count(s => FrostSessionStorage.DkgIsUnderWay(s, Now));

            /// <summary>A start as the validator's route takes it (FrostStartup).</summary>
            private DKGSession? Start(string leader, string vault)
            {
                if (Done.ContainsKey(vault)) return null;
                var (id, holds) = ("s" + ++_ids, $"{vault}-L{Turn}" == leader);
                var own = FrostSessionStorage.KeptPlaceFor(leader, true, vault, Now) ?? FrostSessionStorage.EarlierRekeyAttempt(vault, leader, true, Now, Now, id, Now);
                var why = FrostSessionStorage.DkgStartRefusal(FrostSessionStorage.DkgPlaceHolders().Where(s => !ReferenceEquals(s, own)), Now, id, Now, leader, "ip", vault, true, countRoom: own == null);
                DKGSession? take = null;
                if (why == FrostSessionStorage.RekeyRoomFullReason && holds)
                    why = FrostSessionStorage.DkgStartRefusal(FrostSessionStorage.DkgPlaceHolders(), Now, id, Now, leader, "ip", vault, true, countRoom: false)
                        ?? ((take = FrostSessionStorage.RekeyPlaceToTake(FrostSessionStorage.DkgPlaceHolders(), Now, leader, vault)) == null ? "full" : null);
                if (why != null) return null;
                var session = new DKGSession
                {
                    SessionId = id, SmartContractUID = "uid" + id, LeaderAddress = leader, RekeyOf = vault, TurnSince = holds ? Turn * 30 : null, RekeyFloor = _floor, LeaderSigned = true, StartTimestamp = Now, LastProgressTimestamp = Now,
                    LeaderSignedTime = Now, StartNamesTime = Now, RequiredThreshold = 67, ParticipantAddresses = _all, SourceIp = "ip",
                };
                var kept = FrostSessionStorage.KeepDkgStart(session, s => FrostSessionStorage.SettleDkgPlace(take, s, Now, out _), Now, out _) == FrostSessionStorage.DkgKeep.Kept;
                Assert.InRange(Rekeys, 0, FrostSessionStorage.DkgPlaces(rekey: true));
                return kept ? session : null;
            }

            private void Steps(DKGSession s, long age)
            {
                if (age >= 100) FrostSessionStorage.MarkDkgStage(s, 1, Now);
                if (age >= 215) FrostSessionStorage.MarkDkgStage(s, 2, Now);
            }

            private long Lasts() => (long)(Slow * (0.8 + 0.2 * _random.NextDouble()));

            private static void GiveUp(DKGSession s) { FrostSessionStorage.AbortDkg(s); FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _); }

            private void Completes(Other other)
            {
                Done.Add(other.Vault, Now);
                foreach (var over in _others.Where(o => o.Vault == other.Vault && o.Session is { IsAborted: false })) GiveUp(over.Session!);
                foreach (var told in _others.Where(o => o.Vault == other.Vault && o.Session != null)) FrostSessionStorage.GiveBackDkgPlace(told.Session!.SessionId, told.Leader, told.Leader);
                _others.RemoveAll(o => o.Vault == other.Vault);
            }

            public void Pass(long seconds, DKGSession? mine = null, long since = 0)
            {
                for (var end = Now + seconds; Now < end;)
                {
                    Now += 10;
                    if (mine != null) Steps(mine, Now - since);
                    foreach (var other in _others.OrderBy(_ => _random.Next()).ToList())
                    {
                        if (Done.ContainsKey(other.Vault)) continue;
                        if (int.Parse(other.Vault[1..]) < HoldOn && other.Leader.EndsWith("-L0", StringComparison.Ordinal))
                        {
                            if (other.Since > 0 && Now - other.Since < 540) continue;
                            if (Start(other.Leader, other.Vault) is { } holdsOn) GiveUp(holdsOn);
                            other.Since = Now;
                            continue;
                        }
                        if (other.Session is { IsAborted: false } runs && Now - other.Since < (other.Fails == OthersFail ? 60 : other.Lasts)) { Steps(runs, Now - other.Since); continue; }
                        if (other.Session is { IsAborted: false } over)
                        {
                            if (other.Fails++ == OthersFail) { Completes(other); continue; }
                            GiveUp(over);
                        }
                        (other.Session, other.Since, other.Lasts) = (Start(other.Leader, other.Vault), Now, Lasts());
                        // A coordinator goes on asking for two minutes in all.
                        if (other.Session != null) other.RefusedFor = 0;
                        else if ((other.RefusedFor += 10) > 120) _others.Remove(other);
                    }
                    for (; _began < Turn; _began++)
                        for (var v = 0; v < _vaults; v++)
                            if ($"v{v}-L{_began + 1}" is var leader && leader != Me && !Done.ContainsKey("v" + v))
                                _others.Add(new Other { Leader = leader, Vault = "v" + v });
                    MostAtOnce = Math.Max(MostAtOnce, _others.Count(o => o.Session != null));
                }
            }

            private Task<FrostMPCService.DkgAttempt> Run(string uid, string id, List<VBTCValidator> participants, PreSignedLeaderAuth? auth, bool wholeSet)
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                var failing = _all.TakeLast(Failing).ToHashSet();
                var refuse = here.Where(a => !failing.Contains(a) && _random.Next(1000) == 0).ToList();
                HonestThatRefuse += refuse.Count;
                var session = Start(Me, "v0");
                if (session == null) { Refused++; refuse = here.Where(a => !failing.Contains(a)).ToList(); }
                if (refuse.Count > 0)
                {
                    foreach (var address in refuse) { attempt.Failed[address] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(address); }
                    Pass(10);
                    if (session != null) GiveUp(session);
                    return Task.FromResult(attempt);
                }
                attempt.Began = true;
                var (since, slow) = (Now, here.FirstOrDefault(failing.Contains));
                var lasts = slow == null ? 60 : Lasts();
                while (Now - since < lasts && !session!.IsAborted) Pass(10, session, since);
                if (session!.IsAborted)
                {
                    PlacesLost++;
                    foreach (var address in here.Where(a => !failing.Contains(a))) { attempt.Failed[address] = "did not provide shares (HTTP 404)"; attempt.Busy.Add(address); attempt.LostPlace.Add(address); }
                    return Task.FromResult(attempt);
                }
                GiveUp(session);
                if (slow != null) attempt.Failed[slow] = "did not finish the key ceremony";
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            }
        }

        /// <summary>
        /// As many validators as the floor can spare fail one after another, each at the last step, one honest one in a thousand has no room for a
        /// start, and the turn passes on to a hundred other leaders meanwhile: the re-key completes. Also where more vaults are due than there
        /// are places, so that each turn holder that comes wants one, and where the leaders before this one hold on to places and never complete.
        /// </summary>
        [Theory]
        [InlineData(350, 0.80, 1, 0)]
        [InlineData(512, 0.80, 1, 0)]
        [InlineData(350, 0.67, 1, 0)]
        [InlineData(512, 0.67, 1, 0)]
        [InlineData(350, 0.80, 20, 0)]
        [InlineData(512, 0.80, 10, 0)]
        [InlineData(350, 0.80, 1, 7)]
        [InlineData(512, 0.80, 1, 2)]
        [InlineData(512, 0.80, 1, 3)]
        public async Task ARekeyWithAsManyFailingSlowlyAsItCanSpare_Completes_WhileTheTurnPassesOn(int validators, double share, int vaults, int leadersBefore)
        {
            var needed = FrostDkgAttestation.RequiredParticipants(validators, share);
            for (var seed = 1; seed <= 3; seed++)
            {
                Clear();
                var room = new Room(validators, validators - needed, share, vaults, leadersBefore, seed);
                var began = room.Now;
                var run = await FrostMPCService.CoordinateDKGCeremony("key", room.Me, Validators(validators), 67, participantShortfall: k => k >= needed ? null : $"Only {k} of the {needed} needed", rekeyOf: "v0");
                Assert.True(run.Result != null, $"seed {seed}, after {(room.Now - began) / 3600.0:0.0} hours, {run.Attempts} attempts, place lost {room.PlacesLost} times, start refused {room.Refused} times, {room.MostAtOnce} others at once: {run.Error}");
                Assert.Equal(needed, run.Result!.ParticipantAddresses.Count);
                Assert.True(room.Now - began > 5 * 3600 && room.HonestThatRefuse > 0 && room.MostAtOnce >= FrostSessionStorage.DkgPlaces(rekey: true) - 1, "the case is not the one it says it is");
            }
        }

        /// <summary>
        /// The first leaders of some vaults hold on to their places and never make a key, as many as there are places that stay. The re-keys that take
        /// longer than their leader's turn, for two validators that fail slowly, are kept waiting for minutes, not for as long as the longest re-key may take.
        /// </summary>
        [Theory]
        [InlineData(512, 4, 3)]
        [InlineData(512, 6, 3)]
        [InlineData(350, 10, 8)]
        public void LeadersThatHoldOn_KeepNoVaultsReKeyOut_ForHours(int validators, int vaults, int holdOn)
        {
            for (var seed = 1; seed <= 3; seed++)
            {
                Clear();
                var room = new Room(validators, 0, FrostDkgAttestation.PublicParticipationShare, vaults, myTurn: -1, seed) { HoldOn = holdOn, OthersFail = 2 };
                var began = room.Now;
                while (room.Done.Count < vaults && room.Now - began < 6 * 3600) room.Pass(60);
                Assert.True(room.Done.Count == vaults && room.Now - began <= 2 * 3600, $"seed {seed}: {room.Done.Count} of {vaults} vaults have their new key after {(room.Now - began) / 3600.0:0.0} hours");
            }
        }

        private long _now = 1_000_000;

        /// <summary>A start that this validator, which has seven places, takes; <paramref name="turnSince"/> when its leader holds the vault's turn.</summary>
        private DKGSession Begins(string leader, string vault, long? turnSince = null, DKGSession? inPlaceOf = null, double floor = FrostDkgAttestation.RekeyParticipationShare)
        {
            FrostSessionStorage.CeremonyValidatorsForTests = () => 512;
            FrostSessionStorage.DueKeysForTests = () => 1;
            var id = Guid.NewGuid().ToString();
            var session = new DKGSession
            {
                SessionId = id, SmartContractUID = "uid" + id, LeaderAddress = leader, RekeyOf = vault, TurnSince = turnSince, RekeyFloor = floor, LeaderSigned = true, StartTimestamp = _now, LastProgressTimestamp = _now,
                LeaderSignedTime = _now, StartNamesTime = _now, RequiredThreshold = 67, ParticipantAddresses = new() { "xS0", "xS1", "xS2" },
            };
            Assert.Equal(FrostSessionStorage.DkgKeep.Kept, FrostSessionStorage.KeepDkgStart(session, s => FrostSessionStorage.SettleDkgPlace(inPlaceOf, s, _now, out _), _now, out _));
            return session;
        }

        /// <summary>
        /// A leader with a place that waits for its next attempt and a re-key under way has the two it may have. It gains no third by a re-key that went
        /// no further and goes on, or by the signed start that comes after an unsigned copy, as by no signed start of its own. In the place that waits
        /// for that vault it goes on.
        /// </summary>
        [Theory]
        [InlineData("signed straight away", "v2", false)]
        [InlineData("signed after an unsigned copy", "v2", false)]
        [InlineData("signed after an unsigned copy", "v0", true)]
        [InlineData("goes on after a pause", "v2", false)]
        [InlineData("goes on after a pause", "v0", true)]
        public void ALeaderWithAPlaceThatWaits_HasNoThird(string how, string vault, bool goesOn)
        {
            FrostSessionStorage.RekeyTurnHolderForTests = vault => vault + "-inTurn";
            int Holds() => FrostSessionStorage.DkgPlaceHolders().Count(s => FrostSessionStorage.DkgIsUnderWay(s, _now) && (s is KeptDkgPlace kept ? kept.KeptFor == "leader" : s.LeaderSigned && s.LeaderAddress == "leader"));
            DKGSession? paused = null;
            if (how == "goes on after a pause")
            {
                paused = Begins("leader", vault, vault == "v0" ? 30 : null);
                FrostSessionStorage.MarkDkgStage(paused, 1, _now);
                _now += FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 1;
            }
            if (paused?.RekeyOf != "v0") FrostSessionStorage.AbortDkg(Begins("leader", "v0", 30));     // failed: its place waits
            Begins("leader", "v1");
            Assert.Equal(2, Holds());
            if (paused != null)
            {
                var refused = FrostSessionStorage.MakeRoomForDkgState(paused, 0, _now, out var room);
                room?.Dispose();
                Assert.True((refused == null) == goesOn, refused ?? "goes on");
            }
            else
            {
                var refused = FrostSessionStorage.DkgStartRefusal(FrostSessionStorage.DkgPlaceHolders(), _now, "x", _now, "leader", "ip", vault, how == "signed straight away");
                Assert.True((refused != null) == (how == "signed straight away"), refused ?? "taken");
                if (refused != null) return;
                var copy = new DKGSession
                {
                    SessionId = "x", SmartContractUID = "uidx", LeaderAddress = "leader", RekeyOf = vault, StartTimestamp = _now, LastProgressTimestamp = _now, LeaderSignedTime = _now, StartNamesTime = _now,
                    RequiredThreshold = 67, ParticipantAddresses = new() { "xS0", "xS1", "xS2" },
                };
                Assert.Equal(FrostSessionStorage.DkgKeep.Kept, FrostSessionStorage.KeepDkgStart(copy, s => FrostSessionStorage.SettleDkgPlace(null, s, _now, out _), _now, out _));
                Assert.Equal((goesOn, goesOn), (FrostSessionStorage.MakeLeaderSigned(copy, "leader", _now), copy.LeaderSigned));
            }
            Assert.Equal(2, Holds());
        }

        private DKGSession? GivesItsPlace(string? to = "xNew") => FrostSessionStorage.RekeyPlaceToTake(FrostSessionStorage.DkgPlaceHolders(), _now, to, "v0");

        private KeptDkgPlace? Kept(string leader, string vault = "v0") => FrostSessionStorage.KeptPlaceFor(leader, true, vault, _now);

        /// <summary>
        /// Who gives a place to the leader in turn, of a room of seven: one that began out of turn, whatever step it is at, a place it left before one it
        /// runs in; then the re-keys begun in turn, from the one whose turn began last, those that are not their vault's first before those that are.
        /// Three stay. Which of them runs an attempt just then makes no difference.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ThePlaceGivenUp_IsTheLatestTurns_AndThreeStay(bool betweenAttempts)
        {
            FrostSessionStorage.RekeyTurnHolderForTests = vault => vault + "-inTurn";
            var began = new[] { ("a0", "v0", 0L), ("a1", "v0", 30L), ("b0", "v1", 45L), ("a2", "v0", 60L), ("c0", "v2", 75L), ("b1", "v1", 76L) }
                .Select(s => (Leader: s.Item1, Session: Begins(s.Item1, s.Item2, s.Item3))).ToDictionary(s => s.Leader, s => s.Session);
            var never = Begins("never", "v0");
            FrostSessionStorage.MarkDkgStage(never, 2, _now);
            if (betweenAttempts) foreach (var s in began.Values) FrostSessionStorage.AbortDkg(s);
            DKGSession Of(string leader) => betweenAttempts ? Kept(leader, began[leader].RekeyOf!)! : began[leader];

            // Four leaders in turn, each of a vault of its own, take four places, and a fifth finds none.
            foreach (var (leader, i) in new[] { "never", "a2", "b1", "a1" }.Select((l, i) => (l, i)))
            {
                var place = leader == "never" ? never : Of(leader);
                Assert.Same(place, GivesItsPlace());
                Begins($"w{i}-inTurn", "w" + i, 90, inPlaceOf: place);
                Assert.True(place.IsAborted);
                Assert.Null(Kept(leader, leader == "never" ? "v0" : began[leader].RekeyOf!)); // for good
            }
            Assert.Null(GivesItsPlace());
            Assert.All(new[] { "a0", "b0", "c0" }, leader => Assert.False(Of(leader).IsAborted));

            // Their vault's key is due no more: nothing is kept for them.
            FrostSessionStorage.RekeyTurnHolderForTests = _ => null;
            Assert.NotNull(GivesItsPlace());
        }

        /// <summary>
        /// Of the three places that stay in a room of seven, one is given for as long as the longest re-key may take by its floor, one for a sixth of that and one for
        /// a sixth of that again. A re-key past the time of its own gives its place up as any later one does, and the next in line has what is left.
        /// </summary>
        [Theory]
        [InlineData(FrostDkgAttestation.PublicParticipationShare, 21_960)]
        [InlineData(FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, 40_320)]
        public void ThePlacesThatStay_AreGivenForHours_ForAnHourOrTwo_AndForMinutes(double floor, long longest)
        {
            FrostSessionStorage.RekeyTurnHolderForTests = vault => vault + "-inTurn";
            var (began, leaders) = (_now, new List<string> { "a", "b", "c", "d" });
            for (var i = 0; i < leaders.Count; i++) FrostSessionStorage.AbortDkg(Begins(leaders[i], "v" + i, i, floor: floor));
            // Who gives a place up, the last in line first, until only those that stay are left.
            List<string> Stay()
            {
                var (places, gave) = (FrostSessionStorage.DkgPlaceHolders().Where(p => FrostSessionStorage.DkgIsUnderWay(p, _now)).ToList(), new HashSet<DKGSession>());
                while (FrostSessionStorage.RekeyPlaceToTake(places.Where(p => !gave.Contains(p)), _now, "xNew", "v0") is { } gives) gave.Add(gives);
                return places.Except(gave).Cast<KeptDkgPlace>().Select(p => p.KeptFor).ToList();
            }
            void After(long seconds)
            {
                while (_now < began + seconds)
                {
                    _now = Math.Min(_now + 500, began + seconds);
                    for (var i = 0; i < leaders.Count; i++) FrostSessionStorage.AbortDkg(Begins(leaders[i], "v" + i, floor: floor));
                }
            }
            Assert.Equal(new[] { "a", "b", "c" }, Stay());
            After(longest / 36);
            Assert.Equal(new[] { "a", "b", "c" }, Stay());
            After(longest / 36 + 1);
            Assert.Equal(new[] { "a", "b" }, Stay());
            leaders.Add("e");
            FrostSessionStorage.AbortDkg(Begins("e", "v4", 5, floor: floor));
            Assert.Equal(new[] { "a", "b", "e" }, Stay());
            After(longest / 6);
            Assert.Equal(new[] { "a", "b" }, Stay());
            After(longest / 6 + 1);
            Assert.Equal(new[] { "a", "e" }, Stay());                               // e has an hour of its own from b's end on
            After(longest);
            Assert.Equal(new[] { "a" }, Stay());
            Assert.NotNull(Kept("a"));
            _now++;
            Assert.Null(Kept("a"));
        }

        /// <summary>The place that waits for a re-key's next start counts among the two its leader may have here: with it and one other, there is no third.</summary>
        [Fact]
        public void APlaceThatWaits_IsOneOfItsLeadersTwo()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = _ => "xTurn";
            string? Refusal(string leader, string vault, DKGSession? own = null) =>
                FrostSessionStorage.DkgStartRefusal(FrostSessionStorage.DkgPlaceHolders().Where(s => !ReferenceEquals(s, own)), _now, "new", _now, leader, "ip", vault, true);
            FrostSessionStorage.AbortDkg(Begins("leader", "v0", 0));
            Assert.Null(Refusal("leader", "v1"));
            Begins("leader", "v1");
            Assert.StartsWith("Too many open DKG sessions for this leader (cap 2)", Refusal("leader", "v2"));
            Assert.Null(Refusal("leader", "v0", own: Kept("leader")));                // the one it waits for
            Assert.Null(Refusal("other", "v2"));
            // Two starts at once each found room: the second is not kept.
            var third = new DKGSession { SessionId = "third", SmartContractUID = "uid3", LeaderAddress = "leader", RekeyOf = "v2", LeaderSigned = true, StartTimestamp = _now, LastProgressTimestamp = _now, ParticipantAddresses = new() };
            Assert.Equal(FrostSessionStorage.DkgKeep.LeaderPlacesFull, FrostSessionStorage.KeepDkgStart(third, _ => true, _now, out _));
            Begins("leader", "v0");
        }

        /// <summary>
        /// Where a place waits for one of its re-keys, a leader's next attempt at another, whose last one was not told to be given up, takes that one's place:
        /// beside it, it would be the leader's third.
        /// </summary>
        [Fact]
        public void BesideAPlaceThatWaits_TheNextAttemptTakesTheLastOnesPlace()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = _ => "xTurn";
            FrostSessionStorage.AbortDkg(Begins("leader", "v0", 0));
            var last = Begins("leader", "v1");
            _now += 60;
            Assert.Same(last, FrostSessionStorage.EarlierRekeyAttempt("v1", "leader", true, _now, _now, "new", _now));
            Begins("leader", "v1");
            Assert.True(last.IsAborted);
            Assert.NotNull(Kept("leader"));
        }

        /// <summary>The place a leader left behind is given before that of a ceremony that runs, both begun out of turn or of no vault that is due.</summary>
        [Fact]
        public void APlaceNobodyRunsIn_IsGivenUpFirst()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = vault => vault == "v0" ? "inTurn" : null;
            var left = Begins("left", "v1", 0);
            Begins("runs", "v0");
            FrostSessionStorage.AbortDkg(left);
            Assert.Same(Kept("left", "v1"), GivesItsPlace());
        }

        /// <summary>A start out of turn gets no place kept; one in turn does, for the starts of its leader at the same vault, signed in full, alone.</summary>
        [Fact]
        public void APlaceIsKept_ForAReKeyBegunInTurn_Alone()
        {
            FrostSessionStorage.AbortDkg(Begins("out", "v0"));
            Assert.Null(Kept("out"));
            var began = Begins("in", "v0", 30);
            Assert.Null(Kept("in"));                                               // its ceremony has it
            FrostSessionStorage.AbortDkg(began);
            Assert.NotNull(Kept("in"));
            Assert.Null(Kept("in", "v1"));
            Assert.Null(Kept("out"));
            Assert.Null(FrostSessionStorage.KeptPlaceFor("in", true, null, _now));   // nor for a creation of its
            Assert.Null(FrostSessionStorage.KeptPlaceFor("in", false, "v0", _now));
        }

        /// <summary>A leader has one place kept, that of the vault it led in turn last: what it had for the vault before is as any begun out of turn.</summary>
        [Fact]
        public void ALeaderHasOnePlaceKept_ForTheVaultItLedInTurnLast()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = _ => "xTurn";
            var first = Begins("leader", "v0", 0);
            Assert.Null(GivesItsPlace());
            var second = Begins("leader", "v1", 30);
            Assert.Same(first, GivesItsPlace());
            FrostSessionStorage.AbortDkg(first);
            FrostSessionStorage.AbortDkg(second);
            Assert.Null(Kept("leader"));
            Assert.NotNull(Kept("leader", "v1"));
            Assert.Single(FrostSessionStorage.DkgPlaceHolders());
        }

        /// <summary>
        /// With all other places led in turn, the leader that holds the most gives one up, and not the one that its re-key begun in turn keeps: that
        /// of another it began out of turn, here for a key whose turn it holds by now.
        /// </summary>
        [Fact]
        public void TheLeaderThatHoldsMost_GivesUpAnotherThanTheOneItKeeps()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = vault => vault == "v0" ? "xTurn" : "leader";
            var other = Begins("leader", "v1");
            FrostSessionStorage.MarkDkgStage(other, 2, _now);
            Begins("leader", "v0", 0);
            Assert.Same(other, GivesItsPlace());
        }

        /// <summary>
        /// The word that an attempt is given up may be lost, and its session runs on here for two minutes. The next start has the place kept all the same,
        /// though its leader's turn is over, and it is the one begun first that may be asked for its place.
        /// </summary>
        [Fact]
        public void AStartWhoseLastAttemptStillRuns_HasThePlaceKept()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = _ => "xTurn";
            var earlier = Begins("leader", "v0", 0);
            _now += 60;
            var next = Begins("leader", "v0");
            Assert.Same(earlier, GivesItsPlace());
            FrostSessionStorage.AbortDkg(earlier);
            Assert.Null(GivesItsPlace());
            FrostSessionStorage.AbortDkg(next);
            Assert.NotNull(Kept("leader"));
        }

        /// <summary>
        /// The place is kept for ten minutes after each start, and for as long as a re-key takes that gets past every validator its lowest floor can
        /// spare, however many starts that is: from the last one in turn. A leader that never completes holds it no longer.
        /// </summary>
        [Fact]
        public void APlaceIsKept_ForAsLongAsAReKeyMayTake()
        {
            var spare = 512 - FrostDkgAttestation.RequiredParticipants(512, FrostDkgAttestation.RekeyParticipationShare);
            FrostSessionStorage.AbortDkg(Begins("leader", "v0", 0));
            var began = _now;
            var starts = 0;
            for (; Kept("leader") != null && starts < 2000; starts++)
            {
                FrostSessionStorage.AbortDkg(Begins("leader", "v0"));
                _now += 100;
            }
            Assert.InRange(_now - began, spare * 330, spare * 360 + 3600 + 100);
            Assert.True(starts > FrostMPCService.MaxCreationAttempts(512), $"{starts}");
            FrostSessionStorage.AbortDkg(Begins("leader", "v0"));
            Assert.Null(Kept("leader"));

            FrostSessionStorage.AbortDkg(Begins("leader", "v0", 30));                  // in turn again
            _now += FrostSessionStorage.DKG_PLACE_KEPT_SECONDS;
            Assert.NotNull(Kept("leader"));
            _now++;
            Assert.Null(Kept("leader"));
        }

        /// <summary>This validator restarts while the re-key runs: the place is kept on, for that re-key alone, and ranks as it did.</summary>
        [Fact]
        public void APlaceKeptForAReKey_IsKeptAfterARestart()
        {
            var prior = VerifiedXCore.Data.DbContext.DB_vBTC;
            using var store = new LiteDB.LiteDatabase(new System.IO.MemoryStream());
            VerifiedXCore.Data.DbContext.DB_vBTC = store;
            try
            {
                FrostSessionStorage.RekeyTurnHolderForTests = _ => "xTurn";
                Begins("leader", "v0", 30, floor: 0.80);
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                Assert.Null(Kept("leader"));
                FrostSessionStorage.RestoreKeptDkgPlaces(_now + 30);
                Assert.Equal(("v0", 30L, _now, 0.80), (Kept("leader")!.RekeyOf, Kept("leader")!.TurnSince, Kept("leader")!.PaidAt, Kept("leader")!.RekeyFloor));
                Assert.Null(FrostSessionStorage.KeptPlaceFor("leader", true, null, _now));
                Assert.Null(GivesItsPlace());
            }
            finally { VerifiedXCore.Data.DbContext.DB_vBTC = prior; }
        }
    }
}
