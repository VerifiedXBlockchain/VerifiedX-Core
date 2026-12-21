using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A burn exit's round, as a committee caster runs it: a confirmation counts only when the exit's admission would take
    /// its time; a proposal this node takes is passed on to the other casters; a proposer that not every caster held when
    /// it elected, or a handler whose exit never reached the chain, is passed over in the burn's later elections; and the
    /// stuck-exit check counts from the state a record is in, not from when its burn was first seen. Rounds run through
    /// RunConsensusRound, proposals and confirmations arrive through HandleBurnExitProposal and HandleBurnExitConfirmation,
    /// as the validator API routes deliver them, and the stuck check runs as the consensus loop runs it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BurnExitRoundTests : IDisposable
    {
        private sealed class Caster
        {
            public PrivateKey Key { get; }
            public string Pub { get; }
            public string Address { get; }
            public Caster(System.Numerics.BigInteger? secret = null)
            {
                Key = new PrivateKey("secp256k1", secret);
                Pub = "04" + Convert.ToHexString(Key.publicKey().toString()).ToLowerInvariant();
                Address = AccountData.GetHumanAddress(Pub);
            }
            public string Sign(string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, Key, Pub);
        }

        /// <summary>Takes every request to another node and answers it with 200.</summary>
        private sealed class PeerRequests : HttpMessageHandler
        {
            public readonly ConcurrentQueue<(string Url, string Body)> Sent = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                Sent.Enqueue((request.RequestUri!.ToString(), body));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
        }

        private const string Destination = "xDestinationAddressForTheUnlock000";
        private const long AmountSats = 100_000;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorIsTestNet = Globals.IsTestNet;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorIsBlockCaster = Globals.IsBlockCaster;
        private readonly string _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly ConcurrentBag<Peers> _priorBlockCasters = Globals.BlockCasters;
        private readonly long _priorVotesBoundHeight = Globals.BridgeVotesBoundToAttemptHeight;
        private readonly HttpMessageHandler? _priorPeerHandler = VerifiedXCore.Utilities.NodeHttp.PeerHandlerForTests;
        private readonly string _run = Guid.NewGuid().ToString("N");
        private readonly List<string> _burns = new();
        private readonly List<string> _members = new();
        private Caster _me = new();

        public BurnExitRoundTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"burn_exit_round_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            Globals.IsTestNet = false; // the keys made here have mainnet addresses, and the fallback committee is this network's seeds
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 960 };
            Globals.BlockCasters = new ConcurrentBag<Peers>();
            Globals.IsBlockCaster = true;
            BecomeMe(_me);
        }

        public void Dispose()
        {
            BaseBridgeService.BurnEventsForTests = null;
            foreach (var burn in _burns)
            {
                Records.TryRemove(burn, out _);
                Proposals.TryRemove(burn, out _);
                Confirmations.TryRemove(burn, out _);
            }
            foreach (var member in _members) Globals.BootstrapCasterAddresses.Remove(member);
            VerifiedXCore.Utilities.NodeHttp.PeerHandlerForTests = _priorPeerHandler;
            Globals.BridgeVotesBoundToAttemptHeight = _priorVotesBoundHeight;
            Globals.BlockCasters = _priorBlockCasters;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.IsBlockCaster = _priorIsBlockCaster;
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.IsTestNet = _priorIsTestNet;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static T StaticOf<T>(string field) =>
            (T)typeof(BurnExitConsensusService).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static ConcurrentDictionary<string, ProcessedBurnRecord> Records => StaticOf<ConcurrentDictionary<string, ProcessedBurnRecord>>("_processedBurns");
        private static ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitProposal>> Proposals =>
            StaticOf<ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitProposal>>>("_proposals");
        private static ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitConfirmation>> Confirmations =>
            StaticOf<ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitConfirmation>>>("_confirmations");

        private static Task Round(string burn) =>
            (Task)typeof(BurnExitConsensusService).GetMethod("RunConsensusRound", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { burn })!;

        private static Task StuckCheck() =>
            (Task)typeof(BurnExitConsensusService).GetMethod("CheckForStuckExits", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

        /// <summary>Makes the caster a member of the committee (the seed list this network falls back to).</summary>
        private Caster Join(Caster c)
        {
            if (Globals.BootstrapCasterAddresses.Add(c.Address)) _members.Add(c.Address);
            return c;
        }

        /// <summary>A pool unlock this node tracks, its fields as Base holds them; Base answers for it with the same burn.</summary>
        private ProcessedBurnRecord Track(int n, Action<ProcessedBurnRecord>? set = null)
        {
            var burn = $"0x{_run}{new string('0', 24)}{n:x8}";
            _burns.Add(burn);
            var record = new ProcessedBurnRecord
            {
                BaseBurnTxHash = burn, ExitType = BurnExitType.VfxPoolUnlock, Amount = AmountSats / 100_000_000M, VfxDestinationAddress = Destination,
                BurnerAddress = "0x00000000000000000000000000000000000000aa", DetectedAtBlock = 900, FieldsFromBase = true, FoundOnBase = true,
            };
            set?.Invoke(record);
            Records[burn] = record;
            return record;
        }

        private static void BaseHoldsTheBurns() =>
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => vfxExit
                ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = AmountSats, Destination = Destination, Burner = "0x00000000000000000000000000000000000000aa" }, "")
                : (false, null, "No matching burn event in receipt");

        private static BurnExitProposal Proposal(Caster c, string burn, long? at = null)
        {
            var timestamp = at ?? TimeUtil.GetTime();
            var hash = BridgeCasterConsensus.ComputeProposalHash(c.Address, burn, timestamp);
            return new BurnExitProposal
            {
                BaseBurnTxHash = burn, ProposerCasterAddress = c.Address, ProposerHash = hash, Timestamp = timestamp,
                Signature = c.Sign(BridgeCasterConsensus.BuildProposalMessage(burn, c.Address, hash, timestamp)),
            };
        }

        /// <summary>The caster's signed confirmation for the burn as this node holds it, electing <paramref name="handler"/>.</summary>
        private static BurnExitConfirmation Confirmation(Caster c, string burn, string handler, long? at = null)
        {
            var timestamp = at ?? TimeUtil.GetTime();
            return new BurnExitConfirmation
            {
                BaseBurnTxHash = burn, ConfirmingCasterAddress = c.Address, AgreedHandlerAddress = handler, Timestamp = timestamp,
                Signature = c.Sign(RoundVoteMessage(ProcessedBurnForTests(burn)!, timestamp, VBTCService.NextBlockHeight)),
                HandlerSignature = c.Sign(BridgeCasterConsensus.BuildConfirmationHandlerMessage(burn, c.Address, handler, timestamp)),
            };
        }

        private static string HashOf(Caster c, string burn) => BridgeCasterConsensus.ComputeProposalHash(c.Address, burn, TimeUtil.GetTime());

        /// <summary>This node validates as <paramref name="c"/>: its account holds the key, and it is of the committee.</summary>
        private void BecomeMe(Caster c)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = c.Address, PublicKey = c.Pub, PrivateKey = "0" + c.Key.secret.ToString("x") });
            Globals.ValidatorAddress = c.Address;
            _me = Join(c);
        }

        /// <summary>
        /// <paramref name="count"/> + 1 new casters ranked by their hash for the burn in the current election window: this
        /// node becomes the highest, and the others are returned lowest first.
        /// </summary>
        private List<Caster> MeAndLower(string burn, int count)
        {
            var ranked = Enumerable.Range(0, count + 1).Select(_ => new Caster()).OrderBy(c => HashOf(c, burn), StringComparer.OrdinalIgnoreCase).ToList();
            BecomeMe(ranked[^1]);
            return ranked.Take(count).ToList();
        }

        /// <summary>
        /// Waits until the current election window began at least <paramref name="since"/> seconds ago and has at least
        /// <paramref name="left"/> seconds to run, so the proposals one test makes all draw in it.
        /// </summary>
        private static async Task AwayFromAWindowEdge(long since = 0, long left = 45)
        {
            long Into() => TimeUtil.GetTime() % BridgeCasterConsensus.ELECTION_WINDOW_SECONDS;
            while (Into() < since || Into() > BridgeCasterConsensus.ELECTION_WINDOW_SECONDS - left)
                await Task.Delay(1_000);
        }

        /// <summary>Until this node's round has elected its handler.</summary>
        private static async Task UntilElected(ProcessedBurnRecord record)
        {
            for (var i = 0; i < 300 && record.HandlerCasterAddress.Length == 0; i++)
                await Task.Delay(100);
            Assert.NotEmpty(record.HandlerCasterAddress);
        }

        // ── Confirmations counted by the exit's own time rule ────────────────────────────────────────────────

        /// <summary>
        /// A committee caster's correct confirmation stamped minutes ahead was counted, and the exit it completed was then
        /// refused by admission's time rule, and the burn given up. From Globals.BridgeVotesBoundToAttemptHeight the round
        /// does not count it: short of the threshold without it, the round is tried again. Below the height it counts as before.
        /// </summary>
        [Fact]
        public async Task AConfirmationStampedFurtherAheadThanAdmissionTakes_IsNotCounted()
        {
            BaseHoldsTheBurns();
            var record = Track(1);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge();
            var handler = Join(MeAndLower(burn, 1)[0]);
            var early = Join(new Caster());
            var onTime = new List<Caster>();
            while (2 + onTime.Count + 1 < RequiredCasterSignatures) onTime.Add(Join(new Caster()));
            Assert.Equal(RequiredCasterSignatures, 2 + onTime.Count + 1); // with the early vote, exactly the threshold
            Globals.BridgeVotesBoundToAttemptHeight = VBTCService.NextBlockHeight;

            HandleBurnExitProposal(Proposal(handler, burn));
            foreach (var c in onTime.Append(handler))
                HandleBurnExitConfirmation(Confirmation(c, burn, handler.Address));
            var now = TimeUtil.GetTime();
            HandleBurnExitConfirmation(Confirmation(early, burn, handler.Address, now + 300)); // five minutes ahead, correctly signed
            await Round(burn);

            Assert.Equal(BurnExitStatus.Pending, record.Status); // short by the early vote, and tried again
            Assert.Empty(record.ConsensusVotes);
            Assert.True(record.NextAttemptAt > now);

            // What is counted is what the exit's admission takes; below the height nothing changes.
            var held = Confirmations[burn].Values.ToList();
            var (attempt, _) = BridgeCasterConsensus.AttemptFor(handler.Address, burn, VBTCService.NextBlockHeight, null, null);
            var counted = CountableConfirmations(record, held, handler.Address, now, ExitCommittee());
            Assert.Equal(RequiredCasterSignatures - 1, counted.Count);
            Assert.All(counted, c => Assert.InRange(c.Timestamp, attempt!.NotBefore, attempt.NotAfter));
            Assert.DoesNotContain(counted, c => c.ConfirmingCasterAddress == early.Address);
            Globals.BridgeVotesBoundToAttemptHeight = VBTCService.NextBlockHeight + 1;
            Assert.Equal(RequiredCasterSignatures, CountableConfirmations(record, held, handler.Address, now, ExitCommittee()).Count);
        }

        // ── Proposals passed on ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A proposal reached only the casters its proposer sent it to. A caster passes on a proposal it takes to the
        /// other casters, not back to its proposer; the same one again, an older one, or one only seconds newer than the
        /// one it holds from that proposer is not passed on; one a round newer is.
        /// </summary>
        [Fact]
        public async Task AProposalThisNodeTakes_IsPassedOnToTheOtherCasters()
        {
            var record = Track(2);
            var proposer = Join(new Caster()); var other = Join(new Caster());
            var requests = new PeerRequests();
            VerifiedXCore.Utilities.NodeHttp.PeerHandlerForTests = requests;
            Globals.BlockCasters = new ConcurrentBag<Peers>(new[]
            {
                new Peers { ValidatorAddress = other.Address, PeerIP = "10.85.4.2" },
                new Peers { ValidatorAddress = proposer.Address, PeerIP = "10.85.4.3" },
                new Peers { ValidatorAddress = _me.Address, PeerIP = "10.85.4.1" },
            });
            await AwayFromAWindowEdge(since: 15, left: 30);
            var now = TimeUtil.GetTime();
            var proposal = Proposal(proposer, record.BaseBurnTxHash, now - 10);

            HandleBurnExitProposal(proposal);
            for (var i = 0; i < 50 && requests.Sent.IsEmpty; i++) await Task.Delay(100);

            var sent = Assert.Single(requests.Sent);
            Assert.Equal($"http://10.85.4.2:{Globals.ValAPIPort}/valapi/Validator/BurnExitProposal", sent.Url);
            Assert.Contains(proposal.Signature, sent.Body);

            HandleBurnExitProposal(proposal);                                                       // the same again
            HandleBurnExitProposal(Proposal(proposer, record.BaseBurnTxHash, now - 15));            // an older one
            HandleBurnExitProposal(Proposal(proposer, record.BaseBurnTxHash, now - 5));             // seconds newer: held, not passed on
            await Task.Delay(500);
            Assert.Single(requests.Sent);
            Assert.Equal(now - 5, Proposals[record.BaseBurnTxHash][proposer.Address].Timestamp);

            HandleBurnExitProposal(Proposal(proposer, record.BaseBurnTxHash, now + 25));            // a round newer
            for (var i = 0; i < 50 && requests.Sent.Count < 2; i++) await Task.Delay(100);
            Assert.Equal(2, requests.Sent.Count);
            Assert.All(requests.Sent, r => Assert.StartsWith("http://10.85.4.2:", r.Url));

            // A node that casts no blocks takes part in no round, and passes nothing on.
            Globals.IsBlockCaster = false;
            HandleBurnExitProposal(Proposal(proposer, record.BaseBurnTxHash, now + 60));
            await Task.Delay(500);
            Assert.Equal(2, requests.Sent.Count);
        }

        // ── A proposer not seen by all ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The caster with the lowest hash showed its proposal to some casters only, late: they elected it, this node and
        /// the rest elected the next lowest, and neither side had the votes. From this round it is passed over in the burn's
        /// elections, though its proposal is held and lowest; the caster the others elected is not.
        /// </summary>
        [Fact]
        public async Task AProposerOnlySomeCastersSawInTime_IsPassedOverAfterTheSplitRound()
        {
            BaseHoldsTheBurns();
            var record = Track(3);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge();
            var lower = MeAndLower(burn, 2);
            var hidden = Join(lower[0]); var next = Join(lower[1]);
            var sideA = Join(new Caster()); var sideB = Join(new Caster());

            HandleBurnExitProposal(Proposal(next, burn));
            var round = Round(burn);
            await UntilElected(record);                                        // this node has elected, and not yet counted
            Assert.Equal(next.Address, record.HandlerCasterAddress);
            HandleBurnExitProposal(Proposal(hidden, burn));                    // passed on to this node by a caster that had it
            HandleBurnExitConfirmation(Confirmation(hidden, burn, hidden.Address));
            HandleBurnExitConfirmation(Confirmation(sideA, burn, hidden.Address));
            HandleBurnExitConfirmation(Confirmation(next, burn, next.Address));
            HandleBurnExitConfirmation(Confirmation(sideB, burn, next.Address));
            await round;

            Assert.Equal(BurnExitStatus.Pending, record.Status);  // short: neither side has the votes
            Assert.Equal(new[] { hidden.Address }, record.PassedOverHandlers.Keys);

            var held = Proposals[burn].Values.ToList();
            Assert.Contains(held, p => p.ProposerCasterAddress == hidden.Address);
            Assert.Equal(hidden.Address, BridgeCasterConsensus.SelectHandler(held.Select(p => (p.ProposerCasterAddress, p.ProposerHash)), ExitCommittee()));
            Assert.Equal(next.Address, ElectHandler(record, held, ExitCommittee()));

            // For a while: once PassOverBlocks have passed, it is electable again.
            Globals.LastBlock = new Block { Height = 960 + PassOverBlocks + 1 };
            Assert.Equal(hidden.Address, ElectHandler(record, held, ExitCommittee()));
        }

        /// <summary>
        /// A round short because casters were away, all of whose confirmations name one handler, passes nobody over; one
        /// caster naming another handler cannot have the handler the rest elected passed over, two can; and a burn whose
        /// proposers are all passed over still elects among them.
        /// </summary>
        [Fact]
        public void OnlyASplitElection_PassesAProposerOver()
        {
            var record = Track(4);
            var burn = record.BaseBurnTxHash;
            var now = TimeUtil.GetTime();
            var casters = Enumerable.Range(0, 5).Select(_ => Join(new Caster())).OrderBy(c => BridgeCasterConsensus.ComputeProposalHash(c.Address, burn, now), StringComparer.OrdinalIgnoreCase).ToList();
            var committee = new HashSet<string>(casters.Select(c => c.Address).Append(_me.Address), StringComparer.Ordinal);
            var proposals = casters.Select(c => Proposal(c, burn, now)).ToList();
            var elected = casters[0].Address;

            var agreed = casters.Take(3).Select(c => Confirmation(c, burn, elected, now)).ToList();
            Assert.Null(NotSeenByAll(record, agreed, proposals, now, committee));

            // One caster names another handler: nobody is passed over.
            var oneApart = agreed.Append(Confirmation(casters[3], burn, casters[4].Address, now)).ToList();
            Assert.Null(NotSeenByAll(record, oneApart, proposals, now, committee));

            // Two do: the one named with the lowest hash was not held by them.
            var twoApart = oneApart.Append(Confirmation(casters[4], burn, casters[4].Address, now)).ToList();
            Assert.Equal(elected, NotSeenByAll(record, twoApart, proposals, now, committee));

            // A handler named whose proposal this node does not hold: it cannot rank them, and concludes nothing.
            Assert.Null(NotSeenByAll(record, twoApart, proposals.Where(p => p.ProposerCasterAddress != casters[4].Address), now, committee));

            // Every proposer passed over: the election still has one.
            foreach (var c in casters) record.PassedOverHandlers[c.Address] = 960;
            Assert.Equal(elected, ElectHandler(record, proposals, committee));
        }

        /// <summary>
        /// Two casters whose rounds started either side of an election window's boundary hold the same proposals and
        /// confirmations: they pass over the same caster, the one whose signed proposal hash is lowest, as their elections
        /// rank it. Ranked by each caster's own window, they passed over different casters and kept the elections split.
        /// </summary>
        [Fact]
        public void CastersWhoseRoundsStartedEitherSideOfAWindowBoundary_PassOverTheSameCaster()
        {
            var record = Track(6);
            var burn = record.BaseBurnTxHash;
            const long boundary = 1_700_000_400; // a multiple of the election window
            Assert.Equal(0, boundary % BridgeCasterConsensus.ELECTION_WINDOW_SECONDS);
            string Hash(Caster c, long at) => BridgeCasterConsensus.ComputeProposalHash(c.Address, burn, at);
            bool Lower(Caster x, Caster y, long at) => string.Compare(Hash(x, at), Hash(y, at), StringComparison.OrdinalIgnoreCase) < 0;

            // Two handlers whose order is not the same in the windows either side of the boundary: fixed keys, a bounded search.
            var keys = Enumerable.Range(1, 40).Select(i => new Caster(new System.Numerics.BigInteger(1_000_003 + i))).ToList();
            var a = keys[0];
            var b = keys.Skip(1).First(k => Lower(a, k, boundary - 1) != Lower(a, k, boundary));
            var confirmers = keys.Skip(1).Where(k => k != b).Take(4).ToList();
            foreach (var c in keys) Join(c);
            var committee = new HashSet<string>(keys.Select(k => k.Address), StringComparer.Ordinal);

            // The proposals both casters hold, each signed in the window before the boundary; two confirmations for each handler.
            var proposals = new[] { Proposal(a, burn, boundary - 30), Proposal(b, burn, boundary - 30) };
            var held = new[]
            {
                Confirmation(confirmers[0], burn, a.Address, boundary), Confirmation(confirmers[1], burn, a.Address, boundary),
                Confirmation(confirmers[2], burn, b.Address, boundary), Confirmation(confirmers[3], burn, b.Address, boundary),
            };
            var signedLowest = Lower(a, b, boundary - 30) ? a.Address : b.Address;

            var before = NotSeenByAll(record, held, proposals, boundary - 5, committee);
            var after = NotSeenByAll(record, held, proposals, boundary + 5, committee);
            Assert.Equal(signedLowest, before);
            Assert.Equal(before, after);
        }

        // ── The stuck-exit timer ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A burn seen at block 900 whose rounds fell short until block 960 reaches consensus there with another caster as
        /// its handler. The stuck check at 961 leaves it to that handler; it was taken for stuck at once, its handler and
        /// votes dropped and a new round started. More than the threshold after consensus with no exit on chain, it is
        /// taken up again, and the handler that did not bring the exit on chain is passed over in its later elections.
        /// </summary>
        [Fact]
        public async Task ABurnThatTookLongToAgree_IsNotTakenForStuckRightAfterItsConsensus()
        {
            BaseHoldsTheBurns();
            var record = Track(5, r => r.FailedRounds = 5);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge();
            var handler = Join(MeAndLower(burn, 1)[0]);
            var voters = new List<Caster>();
            while (2 + voters.Count < RequiredCasterSignatures) voters.Add(Join(new Caster()));

            HandleBurnExitProposal(Proposal(handler, burn));
            foreach (var c in voters.Append(handler))
                HandleBurnExitConfirmation(Confirmation(c, burn, handler.Address));
            await Round(burn);

            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(handler.Address, record.HandlerCasterAddress);
            Assert.Equal(900, record.DetectedAtBlock);

            Globals.LastBlock = new Block { Height = 961 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(handler.Address, record.HandlerCasterAddress);
            Assert.Empty(record.PassedOverHandlers);

            // Fifty blocks after its consensus it still is left; past them, with no exit on chain, it is taken up again.
            Globals.LastBlock = new Block { Height = 960 + 50 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);

            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (false, null, "Could not read the receipt"); // the new round waits on Base
            Globals.LastBlock = new Block { Height = 960 + 51 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Pending, record.Status);
            Assert.Empty(record.HandlerCasterAddress);
            Assert.Empty(record.ConsensusVotes);
            Assert.Equal(new[] { handler.Address }, record.PassedOverHandlers.Keys);
        }

        // ── Burns this node's watch of Base finds ────────────────────────────────────────────────────────────

        /// <summary>
        /// A burn this node's own watch of Base found started its round at once, outside the sweep's limits: one holder's
        /// many burns each held a round at the same time, ahead of other holders' exits. Now the watch tracks the burn and
        /// sends its alert, and the burn is due for the sweep, which takes at most its share of one burner's burns.
        /// </summary>
        [Fact]
        public async Task ABurnTheWatchFinds_StartsNoRoundOfItsOwn_AndIsTakenByTheSweepWithinItsLimits()
        {
            BaseHoldsTheBurns();
            const string burner = "0x00000000000000000000000000000000000000aa";
            var burns = Enumerable.Range(0, MaxRoundsPerBurnerPerSweep + 2).Select(n => $"0x{_run}{new string('0', 24)}{0x0360 + n:x8}").ToList();
            _burns.AddRange(burns);

            foreach (var burn in burns)
                await HandleDetectedBurn(burn, BurnExitType.VfxPoolUnlock, "", "", AmountSats / 100_000_000M, burner, vfxDestinationAddress: Destination);

            var records = burns.Select(b => Records[b]).ToList();
            Assert.All(records, r => Assert.Equal(BurnExitStatus.Pending, r.Status));
            Assert.All(burns, b => Assert.False(Proposals.ContainsKey(b)));           // no round was held for any of them
            var due = DueForARound(records, TimeUtil.GetTime());
            Assert.Equal(burns.Count, due.Count);                                      // due at once, for the sweep
            Assert.Equal(MaxRoundsPerBurnerPerSweep, SweepOrder(due).Count);           // which takes one burner's share

            // The sweep's round for one of them runs as before.
            await AwayFromAWindowEdge();
            await Round(burns[0]);
            Assert.True(Proposals.ContainsKey(burns[0]));
            Assert.True(records[0].FoundOnBase);
        }

        /// <summary>
        /// A committee caster alerted a real burn before its Base block was final. This node's round on the alert read "not
        /// yet" and set the wait meant for an unreachable Base (five minutes); once its own watch found the final burn it
        /// marked the record found but kept that wait, and started nothing, the burn being tracked already. Now finding the
        /// burn on Base makes the pending record due at once. A record already found on Base keeps the wait its last round
        /// set when the watch reads the burn again.
        /// </summary>
        [Fact]
        public async Task ABurnAlertedBeforeItWasFinal_IsDueOnceTheWatchFindsIt()
        {
            var alerter = Join(new Caster());
            var burn = $"0x{_run}{new string('0', 24)}{0x0651:x8}";
            _burns.Add(burn);
            var ts = TimeUtil.GetTime();
            await HandleBurnAlert(new BurnAlert
            {
                BaseBurnTxHash = burn, ExitType = BurnExitType.VfxPoolUnlock, Amount = AmountSats / 100_000_000M, VfxDestinationAddress = Destination,
                BurnerAddress = "0x00000000000000000000000000000000000000aa", SenderCasterAddress = alerter.Address, Timestamp = ts,
                Signature = alerter.Sign(BridgeCasterConsensus.BuildAlertMessage(burn, "POOL_EXIT", AmountSats, Destination, alerter.Address, ts)),
            });
            var record = Records[burn];
            Assert.True(record.IsUnverifiedAlert);

            // The burn's block is not final on Base yet: the round waits.
            BaseBridgeService.BurnEventsForTests = (_, _) => (false, null, BaseBridgeService.NotYetOnBase + ": its block is not final");
            await Round(burn);
            var now = TimeUtil.GetTime();
            Assert.Equal(BurnExitStatus.Pending, record.Status);
            Assert.True(record.NextAttemptAt > now);
            Assert.Empty(DueForARound(new[] { record }, now));

            // The watch reads the final burn while a round is reading it and gets "not yet": due at once as well.
            var raced = Track(0x0653, r => { r.FoundOnBase = false; r.FieldsFromBase = false; r.AlertedBy = alerter.Address; });
            BaseBridgeService.BurnEventsForTests = (hash, _) =>
            {
                if (hash == raced.BaseBurnTxHash)
                    IsAlreadyProcessed(hash, BurnExitType.VfxPoolUnlock, AmountSats / 100_000_000M, raced.BurnerAddress, "", Destination);
                return (false, null, BaseBridgeService.NotYetOnBase + ": its block is not final");
            };
            await Round(raced.BaseBurnTxHash);
            Assert.Equal(BurnExitStatus.Pending, raced.Status);
            Assert.True(raced.FoundOnBase);
            Assert.Single(DueForARound(new[] { raced }, TimeUtil.GetTime()));

            // Final now, the watch reads it: due at once.
            Assert.True(IsAlreadyProcessed(burn, BurnExitType.VfxPoolUnlock, AmountSats / 100_000_000M, "0x00000000000000000000000000000000000000aa", "", Destination));
            Assert.True(record.FoundOnBase);
            Assert.Single(DueForARound(new[] { record }, now));

            // Found on Base already, a record's wait after a short round stands when the watch reads the burn again.
            var shortRound = Track(0x0652);
            shortRound.NextAttemptAt = now + 120;
            Assert.True(IsAlreadyProcessed(shortRound.BaseBurnTxHash, BurnExitType.VfxPoolUnlock, AmountSats / 100_000_000M, shortRound.BurnerAddress, "", Destination));
            Assert.Equal(now + 120, shortRound.NextAttemptAt);
        }

        // ── Confirmations passed on ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A caster's vote reached only the casters it sent it to: those could reach the threshold for a handler that, never
        /// given the vote, could not, and after 50 blocks they passed it over. A caster now passes on a confirmation it
        /// takes: to every other caster (not back to the one that made it) when it held none from that caster or one a round
        /// older; the same one again, an older one, or one seconds newer naming the same handler is not passed on; one
        /// seconds newer naming another committee caster goes to that handler alone, and one naming no committee caster
        /// nowhere. One stamped further from now than the proposal skew is not passed on, nor is anything by a node that
        /// casts no blocks.
        /// </summary>
        [Fact]
        public async Task AConfirmationThisNodeTakes_IsPassedOnToTheOtherCasters()
        {
            var record = Track(0x0645);
            var burn = record.BaseBurnTxHash;
            var voter = Join(new Caster()); var handler = Join(new Caster()); var another = Join(new Caster());
            var requests = new PeerRequests();
            VerifiedXCore.Utilities.NodeHttp.PeerHandlerForTests = requests;
            Globals.BlockCasters = new ConcurrentBag<Peers>(new[]
            {
                new Peers { ValidatorAddress = handler.Address, PeerIP = "10.85.5.2" },
                new Peers { ValidatorAddress = voter.Address, PeerIP = "10.85.5.3" },
                new Peers { ValidatorAddress = another.Address, PeerIP = "10.85.5.4" },
                new Peers { ValidatorAddress = _me.Address, PeerIP = "10.85.5.1" },
            });
            async Task UntilSent(int count)
            {
                for (var i = 0; i < 50 && requests.Sent.Count < count; i++) await Task.Delay(100);
                await Task.Delay(300);
                Assert.Equal(count, requests.Sent.Count);
            }
            List<string> To() => requests.Sent.Select(r => new Uri(r.Url).Host).ToList();
            var now = TimeUtil.GetTime();
            var vote = Confirmation(voter, burn, handler.Address, now - 10);

            HandleBurnExitConfirmation(vote);
            await UntilSent(2);
            Assert.Equal(new[] { "10.85.5.2", "10.85.5.4" }, To().OrderBy(h => h));
            Assert.All(requests.Sent, r => Assert.EndsWith($":{Globals.ValAPIPort}/valapi/Validator/BurnExitConfirmation", r.Url));
            Assert.All(requests.Sent, r => Assert.Contains(vote.HandlerSignature, r.Body));
            Assert.Same(vote, Confirmations[burn][voter.Address]);

            HandleBurnExitConfirmation(vote);                                                     // the same again
            HandleBurnExitConfirmation(Confirmation(voter, burn, handler.Address, now - 15));     // an older one
            HandleBurnExitConfirmation(Confirmation(voter, burn, handler.Address, now - 5));      // seconds newer, same handler
            await UntilSent(2);
            Assert.Equal(now - 5, Confirmations[burn][voter.Address].Timestamp);

            HandleBurnExitConfirmation(Confirmation(voter, burn, another.Address, now - 4));      // another handler: to it alone
            await UntilSent(3);
            Assert.Equal("10.85.5.4", To()[^1]);
            HandleBurnExitConfirmation(Confirmation(voter, burn, "xNotACommitteeCaster", now - 3)); // no committee caster
            await UntilSent(3);

            HandleBurnExitConfirmation(Confirmation(voter, burn, another.Address, now + 30));     // a round newer: to all
            await UntilSent(5);
            HandleBurnExitConfirmation(Confirmation(voter, burn, handler.Address, now + 30 + BridgeCasterConsensus.PROPOSAL_MAX_SKEW_SECONDS + 40)); // stamped far ahead
            await UntilSent(5);

            Globals.IsBlockCaster = false;
            HandleBurnExitConfirmation(Confirmation(voter, burn, handler.Address, now + 300));
            await UntilSent(5);
        }

        // ── A handler waiting for its turn ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// A handler with consensus waits for its turn to execute behind its other exits. It now sends the casters its
        /// confirmation of itself again while it waits, signed anew; the round's votes are kept as they were.
        /// </summary>
        [Fact]
        public async Task AHandlerWaitingForItsTurn_TellsTheCastersItStillHoldsIt()
        {
            BaseHoldsTheBurns();
            var record = Track(0x0646);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge();
            var ranked = Enumerable.Range(0, 2).Select(_ => new Caster()).OrderBy(c => HashOf(c, burn), StringComparer.OrdinalIgnoreCase).ToList();
            BecomeMe(ranked[0]);                                                       // this node has the lowest hash: the handler
            var voters = new List<Caster> { Join(ranked[1]) };
            while (1 + voters.Count < RequiredCasterSignatures) voters.Add(Join(new Caster()));
            var requests = new PeerRequests();
            VerifiedXCore.Utilities.NodeHttp.PeerHandlerForTests = requests;
            Globals.BlockCasters = new ConcurrentBag<Peers>(new[] { new Peers { ValidatorAddress = voters[0].Address, PeerIP = "10.85.6.2" } });
            foreach (var c in voters) HandleBurnExitConfirmation(Confirmation(c, burn, _me.Address));
            int OwnConfirmationsSent() => requests.Sent.Count(r => r.Url.EndsWith("/BurnExitConfirmation")
                && Newtonsoft.Json.Linq.JObject.Parse(r.Body)["ConfirmingCasterAddress"]?.ToString() == _me.Address
                && Newtonsoft.Json.Linq.JObject.Parse(r.Body)["AgreedHandlerAddress"]?.ToString() == _me.Address);

            var gate = StaticOf<SemaphoreSlim>("ExecutionGate");
            var priorInterval = QueuedHandlerNoticeInterval;
            await gate.WaitAsync();                                                    // another exit holds the turn
            var released = false;
            try
            {
                QueuedHandlerNoticeInterval = TimeSpan.FromSeconds(1);
                var round = Round(burn);
                for (var i = 0; i < 400 && record.Status != BurnExitStatus.ConsensusReached; i++) await Task.Delay(100);
                Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
                var votes = record.ConsensusVotes.Select(v => v.Signature).ToList();
                for (var i = 0; i < 100 && OwnConfirmationsSent() < 3; i++) await Task.Delay(100);
                Assert.True(OwnConfirmationsSent() >= 3, $"{OwnConfirmationsSent()} of its own confirmations sent");   // its vote, then notices
                Assert.Equal(votes, record.ConsensusVotes.Select(v => v.Signature).ToList());
                gate.Release();
                released = true;
                await round;
            }
            finally
            {
                if (!released) gate.Release();
                QueuedHandlerNoticeInterval = priorInterval;
            }
        }

        /// <summary>
        /// Another caster elected with consensus is waiting for its turn and says so: past the stuck threshold the check
        /// leaves the burn to it, where it passed the handler over and held a new round. Not without a recent notice from
        /// the handler, and not past <see cref="QueuedHandlerMostExtraBlocks"/> blocks beyond the threshold: then the
        /// handler is passed over as before.
        /// </summary>
        [Fact]
        public async Task AQueuedHandlerThatSaysSo_IsNotPassedOver_UntilItsNoticeIsOld_OrItHasWaitedTooLong()
        {
            BaseHoldsTheBurns();
            var record = Track(0x0647);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge();
            var handler = Join(MeAndLower(burn, 1)[0]);
            var voters = new List<Caster>();
            while (2 + voters.Count < RequiredCasterSignatures) voters.Add(Join(new Caster()));
            HandleBurnExitProposal(Proposal(handler, burn));
            foreach (var c in voters.Append(handler))
                HandleBurnExitConfirmation(Confirmation(c, burn, handler.Address));
            await Round(burn);
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(handler.Address, record.HandlerCasterAddress);
            var agreedAt = record.StateSinceBlock;

            // Past the threshold, with no word from the handler since the round: it would be passed over.
            var now = TimeUtil.GetTime();
            Assert.False(HandlerHoldsItsTurn(record, agreedAt + 51, now));
            // The handler says it is still waiting for its turn.
            HandleBurnExitConfirmation(Confirmation(handler, burn, handler.Address));
            Assert.True(HandlerHoldsItsTurn(record, agreedAt + 51, now));
            Globals.LastBlock = new Block { Height = agreedAt + 51 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(handler.Address, record.HandlerCasterAddress);
            Assert.Empty(record.PassedOverHandlers);

            // A notice older than it may be is no word from the handler.
            Assert.False(HandlerHoldsItsTurn(record, agreedAt + 51, now + QueuedHandlerNoticeFreshSeconds + 1));

            // Waited past the most a queue can last: passed over though it still says it waits.
            HandleBurnExitConfirmation(Confirmation(handler, burn, handler.Address, TimeUtil.GetTime() + 1));
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (false, null, "Could not read the receipt"); // the new round waits on Base
            Globals.LastBlock = new Block { Height = agreedAt + 50 + QueuedHandlerMostExtraBlocks + 1 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Pending, record.Status);
            Assert.Equal(new[] { handler.Address }, record.PassedOverHandlers.Keys);
        }

        // ── A handler that holds a round again ───────────────────────────────────────────────────────────────

        /// <summary>
        /// A rejoined round counts toward the rounds this caster runs at once, with the sweep's: with every slot taken it is
        /// not started beside them; the burn is left pending, due at once, for the sweep.
        /// </summary>
        [Fact]
        public async Task ARejoinWithEveryRoundSlotTaken_IsLeftToTheSweep()
        {
            BaseHoldsTheBurns();
            var record = Track(0x0560);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge(left: 60);
            var handler = Join(MeAndLower(burn, 1)[0]);
            var voters = new List<Caster>();
            while (2 + voters.Count < RequiredCasterSignatures) voters.Add(Join(new Caster()));
            HandleBurnExitProposal(Proposal(handler, burn));
            foreach (var c in voters.Append(handler))
                HandleBurnExitConfirmation(Confirmation(c, burn, handler.Address));
            await Round(burn);
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);

            var slots = StaticOf<SemaphoreSlim>("RoundSlots");
            var taken = 0;
            while (slots.Wait(0)) taken++;
            try
            {
                await Task.Delay(1_100);                                                 // the proposal is stamped after the consensus
                HandleBurnExitProposal(Proposal(handler, burn));
                await Task.Delay(500);
                Assert.Equal(BurnExitStatus.Pending, record.Status);                     // not started beside the full slots
                Assert.Contains(record, DueForARound(Records.Values, TimeUtil.GetTime()));
            }
            finally { if (taken > 0) slots.Release(taken); }
        }

        /// <summary>
        /// A handler whose transaction was not sent holds a round again; the casters that had agreed on it took part only once
        /// the stuck-exit check found the burn stuck, about 50 blocks later. Now a caster holding the burn as agreed takes part
        /// in the handler's new round as soon as its proposal arrives, and agrees again. Not for a proposal of another caster,
        /// nor one older than its consensus, nor more than three times for one handler; and the stuck-exit clock is the one
        /// from before, so a handler that keeps holding rounds and sends nothing is passed over when it would have been.
        /// </summary>
        [Fact]
        public async Task AHandlerHoldingARoundAgain_IsJoinedAtOnce_AndKeepsItsStuckClock()
        {
            BaseHoldsTheBurns();
            var record = Track(0x0559);
            var burn = record.BaseBurnTxHash;
            await AwayFromAWindowEdge(left: 120);
            var lower = MeAndLower(burn, 2);
            var (handler, other) = (Join(lower[0]), Join(lower[1]));
            var voters = new List<Caster>();
            while (2 + voters.Count < RequiredCasterSignatures) voters.Add(Join(new Caster()));
            HandleBurnExitProposal(Proposal(handler, burn));
            foreach (var c in voters.Append(handler))
                HandleBurnExitConfirmation(Confirmation(c, burn, handler.Address));
            await Round(burn);
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(handler.Address, record.HandlerCasterAddress);
            var agreedAt = record.StateSinceBlock;

            // Another caster's proposal, or the handler's from before the consensus, is no new round of the handler's.
            HandleBurnExitProposal(Proposal(other, burn, record.ConsensusReachedAt + 1));
            HandleBurnExitProposal(Proposal(handler, burn, record.ConsensusReachedAt - 1));
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);

            // Blocks later the handler holds a round again: this caster takes part at once and agrees on it again.
            Globals.LastBlock = new Block { Height = agreedAt + 10 };
            await Task.Delay(1_100);                                                     // its new proposal is stamped after the consensus
            foreach (var c in voters.Append(handler))
                HandleBurnExitConfirmation(Confirmation(c, burn, handler.Address));
            HandleBurnExitProposal(Proposal(handler, burn));
            Assert.NotEqual(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(1, record.Rejoins);
            for (var i = 0; i < 300 && record.Status != BurnExitStatus.ConsensusReached; i++)
                await Task.Delay(100);
            Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
            Assert.Equal(handler.Address, record.HandlerCasterAddress);
            Assert.Equal(agreedAt, StuckClockFrom(record));                              // the clock from before the rejoin

            // Rejoined again each time the handler holds a round, as often as it does, but no sooner than the spacing after the
            // last: a fourth, fifth and sixth refused send are still taken part in, with no wait for the stuck-exit check.
            var t = record.LastRejoinAt;
            for (var i = 2; i <= 6; i++)
            {
                var again = Proposal(handler, burn, record.ConsensusReachedAt + i);
                Assert.False(RejoinsItsHandlersRound(record, again, now: t + RejoinSpacingSeconds - 1));      // too soon after the last
                t += RejoinSpacingSeconds;
                Assert.True(RejoinsItsHandlersRound(record, again, now: t));
                Assert.Equal(i, record.Rejoins);
                (record.Status, record.HandlerCasterAddress, record.ConsensusReachedAt) = (BurnExitStatus.ConsensusReached, handler.Address, record.ConsensusReachedAt + i);
            }
            Assert.Equal(agreedAt, StuckClockFrom(record));                              // still the clock from before the first rejoin

            // Fifty blocks from the first consensus, with no exit on chain and no word from the handler that it waits for its
            // turn, the handler is passed over as it would have been.
            if (Confirmations.TryGetValue(burn, out var held)) held.TryRemove(handler.Address, out _);
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (false, null, "Could not read the receipt"); // the new round waits on Base
            Globals.LastBlock = new Block { Height = agreedAt + 51 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Pending, record.Status);
            Assert.Equal(new[] { handler.Address }, record.PassedOverHandlers.Keys);
        }
    }
}
