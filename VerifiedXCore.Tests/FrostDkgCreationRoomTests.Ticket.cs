using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A full creation room ranked its places by what each leader held, never spent, so the same funds kept an owner out
    /// of every validator's room for free. Places now rank first by the fees a leader's address paid in the last 50 blocks
    /// for each place it holds (fees are burned), then by what it holds; and a ceremony that has its shares is never given up.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        [Fact]
        public void TheRanking_PutsWhatALeaderSpentAboveWhatItHolds()
        {
            var now = TimeUtil.GetTime();
            var sessions = new List<DKGSession>();
            DKGSession Open(string leader, int stage = 0)
            {
                var s = new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = leader, StartTimestamp = now, LastProgressTimestamp = now, Stage = stage };
                sessions.Add(s);
                return s;
            }
            var balances = new Dictionary<string, decimal> { ["xRich"] = 1_000M, ["xOwner"] = 0.04M, ["xBurner"] = 0.04M };
            var tickets = new Dictionary<string, decimal>();
            decimal Of(string a) => balances.TryGetValue(a, out var b) ? b : 0M;
            decimal Spent(string a) => tickets.TryGetValue(a, out var t) ? t : 0M;
            var rich = Enumerable.Range(0, 4).Select(_ => Open("xRich")).ToList(); // 250 held for each place, nothing spent

            // Holding funds is not enough to keep an owner out any more: one fee spent ranks above any balance.
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));
            tickets["xOwner"] = 0.01M;
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), rich);

            // Leaders that both spent rank by what they spent for each place; equal spends fall back to what they hold.
            var burner = Open("xBurner"); Open("xBurner");
            tickets["xBurner"] = 0.03M;                                             // 0.015 for each of two places
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), rich); // the rich hold nothing spent: lowest
            tickets["xRich"] = 1M;                                                  // 0.25 a place
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));          // 0.01 under xBurner's 0.015
            tickets["xOwner"] = 0.02M;
            Assert.Same(burner.LeaderAddress, FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent)!.LeaderAddress);
        }

        [Fact]
        public void ACeremonyThatHasItsSharesHere_IsNeverGivenUp()
        {
            var now = TimeUtil.GetTime();
            var sharesIn = new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = "xPoor", StartTimestamp = now, LastProgressTimestamp = now, Stage = FrostSessionStorage.DkgStage.SharesIn };
            var round2 = new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = "xMid", StartTimestamp = now, LastProgressTimestamp = now, Stage = FrostSessionStorage.DkgStage.Round2 };
            decimal Of(string a) => a == "xPoor" ? 0.01M : a == "xMid" ? 0.5M : 1M;

            Assert.Same(round2, FrostSessionStorage.DkgPlaceToTake(new[] { sharesIn, round2 }, now, "xNew", Of, _ => 0M));
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(new[] { sharesIn }, now, "xNew", Of, _ => 0M));
        }

        /// <summary>
        /// A chosen ceremony that received its shares after it was chosen is not given up: the next lowest is, and a ceremony
        /// marked as having its shares is never evicted, whichever comes first.
        /// </summary>
        [Fact]
        public void AChosenCeremonyThatGetsItsSharesMeanwhile_KeepsThem_AndTheNextLowestGivesItsPlace()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 0.04M);
                Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24");
            }
            var owner = NewKey();
            Holds(owner.Address, 1M);
            var chosen = FrostSessionStorage.DkgPlaceToTake(FrostSessionStorage.DKGSessions.Values, now, owner.Address)!;
            var kept = Place(owner.Address, "10.9.0.0/24");
            chosen.ReceivedSharesJson.TryAdd("xDealer", "share");
            FrostSessionStorage.MarkDkgStage(chosen, FrostSessionStorage.DkgStage.SharesIn); // its shares came after it was chosen

            Assert.True(FrostSessionStorage.SettleDkgPlace(chosen, kept, now, out var gaveUp));
            Assert.NotNull(gaveUp);
            Assert.NotSame(chosen, gaveUp);
            Assert.False(chosen.IsAborted);
            Assert.Equal("share", chosen.ReceivedSharesJson["xDealer"]);
            Assert.False(FrostSessionStorage.EvictDkg(chosen));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
        }

        private DKGSession FullRoomAndItsLowest(out DKGSession kept)
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 0.04M);
                Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24");
            }
            var owner = NewKey();
            Holds(owner.Address, 1M);
            var chosen = FrostSessionStorage.DkgPlaceToTake(FrostSessionStorage.DKGSessions.Values, now, owner.Address)!;
            kept = Place(owner.Address, "10.9.0.0/24");
            return chosen;
        }

        /// <summary>
        /// Between taking a ceremony's last share and marking its step, the share handlers hold no lock: an eviction then
        /// still finds it holding a share from every other participant, and gives up the next lowest instead.
        /// </summary>
        [Fact]
        public void AnEvictionAfterTheLastShareIsTaken_ButBeforeItsStepIsMarked_LeavesItsSharesAlone()
        {
            var chosen = FullRoomAndItsLowest(out var kept);
            foreach (var dealer in chosen.ParticipantAddresses.Skip(1))
                Assert.True(FrostSessionStorage.TakeDkgShare(chosen, dealer, "share-of-" + dealer)); // as both share handlers take them
            Assert.True(chosen.Stage < FrostSessionStorage.DkgStage.SharesIn);                       // not marked yet

            Assert.True(FrostSessionStorage.SettleDkgPlace(chosen, kept, TimeUtil.GetTime(), out var gaveUp));
            Assert.NotNull(gaveUp);
            Assert.NotSame(chosen, gaveUp);
            Assert.False(chosen.IsAborted);
            Assert.Equal(chosen.ParticipantAddresses.Count - 1, chosen.ReceivedSharesJson.Count);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
        }

        /// <summary>
        /// A creation holding a share from every other participant, not yet marked, is not chosen to give its place: several
        /// such (share handlers paused between taking the last share and marking the step) never leave a newcomer refused
        /// while a lower-ranked creation could give its place.
        /// </summary>
        [Fact]
        public void CreationsHoldingEveryShare_AreNotChosen_AndTheNextThatCanGiveItsPlaceDoes()
        {
            var lowest = FullRoomAndItsLowest(out var kept);
            var now = TimeUtil.GetTime();
            var holding = new List<DKGSession>();
            var candidate = lowest;
            for (var i = 0; i < 3 && candidate != null; i++)
            {
                foreach (var dealer in candidate.ParticipantAddresses.Skip(1)) FrostSessionStorage.TakeDkgShare(candidate, dealer, "share");
                holding.Add(candidate);
                candidate = FrostSessionStorage.DkgPlaceToTake(FrostSessionStorage.DKGSessions.Values.Where(s => !ReferenceEquals(s, kept)), now, kept.LeaderAddress);
                Assert.DoesNotContain(candidate, holding);                                         // never one that holds its shares
            }

            // Chosen before their shares came, they refuse; the search goes on to one that gives its place.
            Assert.True(FrostSessionStorage.SettleDkgPlace(lowest, kept, now, out var gaveUp));
            Assert.NotNull(gaveUp);
            Assert.DoesNotContain(gaveUp, holding);
            Assert.All(holding, h => Assert.False(h.IsAborted));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
        }

        /// <summary>A session naming no other participant holds no shares: it gives its place like any other.</summary>
        [Fact]
        public void ASessionWithNoOtherParticipant_DoesNotHoldItsShares()
        {
            Assert.False(FrostSessionStorage.HoldsItsShares(new DKGSession { ParticipantAddresses = new List<string> { "xOnly" } }));
            Assert.False(FrostSessionStorage.HoldsItsShares(new DKGSession()));
        }

        /// <summary>A ceremony given up takes no share after it: what it held was cleared, and it will not finish.</summary>
        [Fact]
        public void ACeremonyGivenUp_TakesNoShareAfterIt()
        {
            var chosen = FullRoomAndItsLowest(out _);
            Assert.True(FrostSessionStorage.EvictDkg(chosen));
            Assert.False(FrostSessionStorage.TakeDkgShare(chosen, chosen.ParticipantAddresses[1], "late share"));
            Assert.Empty(chosen.ReceivedSharesJson);
        }

        /// <summary>
        /// The race itself, through the calls production makes: the last shares taken by the share handlers while an
        /// eviction settles the room. Either the eviction came first (the ceremony is given up and takes none of them) or the
        /// shares did (the ceremony keeps every one, and the next lowest gives its place); never a ceremony given up after
        /// it had its shares.
        /// </summary>
        [Fact]
        public async Task SharesTakenWhileAnEvictionSettlesTheRoom_AreNeverThrownAway()
        {
            for (var round = 0; round < 50; round++)
            {
                var chosen = FullRoomAndItsLowest(out var kept);
                var dealers = chosen.ParticipantAddresses.Skip(1).ToList();
                foreach (var dealer in dealers.Skip(1)) FrostSessionStorage.TakeDkgShare(chosen, dealer, "share-of-" + dealer);
                using var go = new System.Threading.ManualResetEventSlim(false);
                var take = Task.Run(() => { go.Wait(); return FrostSessionStorage.TakeDkgShare(chosen, dealers[0], "last share"); });
                var settle = Task.Run(() => { go.Wait(); return FrostSessionStorage.SettleDkgPlace(chosen, kept, TimeUtil.GetTime(), out _); });
                go.Set();
                var took = await take;
                Assert.True(await settle);

                if (chosen.IsAborted)
                {
                    Assert.False(took);
                    Assert.Empty(chosen.ReceivedSharesJson);
                }
                else
                {
                    Assert.True(took);
                    Assert.Equal(dealers.Count, chosen.ReceivedSharesJson.Count);
                }
                Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
            }
        }

        /// <summary>Through /frost/dkg/start: a room full of keys holding far more lets in an owner that spent a fee.</summary>
        [Fact]
        public async Task AFullRoomOfRichKeys_GivesAPlaceToAnOwnerThatSpentAFee()
        {
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();
            var fillers = new List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xRich" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 1_000M);
                fillers.Add(Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24"));
            }
            var owner = NewKey();
            Holds(owner.Address, FrostSessionStorage.MinDkgLeaderBalance);
            try
            {
                FrostSessionStorage.TicketFeesForTests = _ => 0M;
                var (status, body) = await Post(client, StartBy(owner));
                Assert.Equal(HttpStatusCode.TooManyRequests, status);              // holding a fee only: kept out, as before
                Assert.All(fillers, f => Assert.False(f.IsAborted));

                FrostSessionStorage.TicketFeesForTests = a => a == owner.Address ? 0.001M : 0M;
                (status, body) = await Post(client, StartBy(owner));
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.Single(fillers, f => f.IsAborted);
                Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
            }
            finally { FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>
        /// Below the signed-start height, a web wallet's creation delegated to its coordinator key is signed in full, so in a
        /// full room of keys holding far more it takes a place by the fee its owner spent, as an owner's own node does. Signed
        /// by its owner alone it is kept out, as before.
        /// </summary>
        [Fact]
        public async Task BelowTheSignedStartHeight_AWebWalletsDelegatedStart_TakesAPlaceInAFullRoomByItsOwnersFee()
        {
            var client = await Participant();
            Assert.False(FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1));
            FrostSessionStorage.DKGSessions.Clear();
            var fillers = new List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xRich" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 1_000M);
                fillers.Add(Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24"));
            }
            var owner = NewKey();
            Holds(owner.Address, FrostSessionStorage.MinDkgLeaderBalance);
            FrostDKGStartRequest WebWalletStart(bool delegated)
            {
                var timestamp = TimeUtil.GetTime();
                var sessionId = Guid.NewGuid().ToString();
                var uid = "vault-" + Guid.NewGuid().ToString("N");
                var start = new FrostDKGStartRequest
                {
                    SessionId = sessionId, SmartContractUID = uid, LeaderAddress = owner.Address, Timestamp = timestamp,
                    LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{sessionId}.{owner.Address}.{timestamp}", owner.Key, owner.Pub),
                    ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
                };
                if (!delegated) return start;
                var coordinator = VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.NewFor(uid)!;
                start.Network = VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName;
                start.CoordinatorAddress = coordinator.Address;
                start.DelegationSignature = VerifiedXCore.Services.SignatureService.CreateSignature(
                    FrostDkgLeaderAuth.DelegationMessage(start.Network, uid, coordinator.Address), owner.Key, owner.Pub);
                start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return start;
            }
            try
            {
                FrostSessionStorage.TicketFeesForTests = a => a == owner.Address ? 0.001M : 0M;
                var (status, body) = await Post(client, WebWalletStart(delegated: false));
                Assert.Equal(HttpStatusCode.TooManyRequests, status);              // by its owner alone: kept out, as before
                Assert.All(fillers, f => Assert.False(f.IsAborted));

                (status, body) = await Post(client, WebWalletStart(delegated: true));
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.Single(fillers, f => f.IsAborted);
                Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
            }
            finally { FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>What a leader spent is read from the blocks: the fees its address paid in the last 50, and no others.</summary>
        [Fact]
        public void ALeadersTicket_IsTheFeesItPaidInTheLast50Blocks()
        {
            var payer = NewKey();
            var blocks = BlockchainData.GetBlocks();
            var priorTip = Globals.LastBlock;
            const long tip = 900_000;
            try
            {
                Transaction Paid(decimal fee) => new() { FromAddress = payer.Address, ToAddress = payer.Address, Amount = 1M, Fee = fee, Hash = Guid.NewGuid().ToString("N"), TransactionType = TransactionType.TX };
                Transaction Other(decimal fee) => new() { FromAddress = "xSomebodyElse", ToAddress = payer.Address, Amount = 1M, Fee = fee, Hash = Guid.NewGuid().ToString("N"), TransactionType = TransactionType.TX };
                blocks.InsertSafe(new Block { Height = tip - FrostSessionStorage.DkgTicketBlocks, Hash = "t0", Transactions = new List<Transaction> { Paid(5M) } }); // one block too old
                blocks.InsertSafe(new Block { Height = tip - 10, Hash = "t1", Transactions = new List<Transaction> { Paid(0.25M), Other(7M) } });
                blocks.InsertSafe(new Block { Height = tip, Hash = "t2", Transactions = new List<Transaction> { Paid(0.5M) } });
                Globals.LastBlock = new Block { Height = tip };
                FrostSessionStorage.ForgetTicketFees();

                Assert.Equal(0.75M, FrostSessionStorage.LeaderTicketNow(payer.Address));
                Assert.Equal(0M, FrostSessionStorage.LeaderTicketNow(NewKey().Address));

                Globals.LastBlock = new Block { Height = tip + FrostSessionStorage.DkgTicketBlocks };     // fifty blocks on: spent long ago
                Assert.Equal(0M, FrostSessionStorage.LeaderTicketNow(payer.Address));
            }
            finally
            {
                blocks.DeleteMany(b => b.Hash == "t0" || b.Hash == "t1" || b.Hash == "t2");
                Globals.LastBlock = priorTip;
                FrostSessionStorage.ForgetTicketFees();
            }
        }
    }
}
