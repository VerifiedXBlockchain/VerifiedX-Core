using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node whose membership records split from its peers' below its head never took theirs: every record they handed
    /// over was refused as not extending its head ("prevRecordHash mismatch"), so it kept the committee of its old history
    /// and refused the next block at the tip for good, until its operator deleted the record store (devnet, 28 November
    /// 2026). Now, once most peers that hold records have contradicted its own for five minutes, it fetches their whole
    /// history and takes it in place of its own when a majority of them hold it and it verifies from its genesis record.
    /// The marks of what it signed stay. Through CasterDiscoveryService.FetchAndAdoptMembershipAsync as both periodic
    /// pulls run it (observeHeads), over HTTP.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipHistorySwitchTests : IDisposable
    {
        private static readonly string[] Peers = { "10.7.0.1", "10.7.0.2", "10.7.0.3" };

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorCertHeight = Globals.CertEnforceHeight;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly IReadOnlyList<long> _priorHeads = CasterDiscoveryService.LastObservedPeerHeads;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly Func<DateTime> _priorClock = MembershipHistorySwitch.UtcNow;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _seedSigners = new();
        private DateTime _now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private readonly ConcurrentBag<long> _askedSince = new();
        /// <summary>Run as a peer is asked for its whole history.</summary>
        private Action? _onWholeHistory;

        public MembershipHistorySwitchTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"history_switch_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            Globals.LastBlock = new Block { Height = 5_000 };   // dated long ago: a seed reset may be taken
            Globals.BlockCasters = new ConcurrentBag<Peers>();
            MembershipHistorySwitch.ResetForTests();
            MembershipHistorySwitch.UtcNow = () => _now;
            for (var i = 0; i < CasterMembershipStore.GenesisMinSeedSignatures; i++)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var address = AccountData.GetHumanAddress(pub);
                _seedSigners.Add((key, pub, address));
                Globals.BootstrapCasterAddresses.Add(address);
            }
        }

        public void Dispose()
        {
            foreach (var s in _seedSigners) Globals.BootstrapCasterAddresses.Remove(s.Address);
            MembershipHistorySwitch.UtcNow = _priorClock;
            MembershipHistorySwitch.ResetForTests();
            Globals.BlockCasters = _priorCasters;
            Globals.SyncKnownCastersFromBlockCasters();
            Globals.HttpClientFactory = _priorFactory;
            CasterDiscoveryService.SetObservedPeerHeadsForTests(_priorHeads.ToArray()); // the pulls here observe heads; later tests read them
            Globals.LastBlock = _priorLastBlock;
            Globals.CertEnforceHeight = _priorCertHeight;
            CasterMembershipStore.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            CasterMembershipStore.InvalidateCache();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── Harness ──────────────────────────────────────────────────────────────────────────────

        private CasterMembershipRecord Signed(CasterMembershipRecord r)
        {
            var payload = CasterMembershipStore.CanonicalPayload(r);
            r.Signatures = _seedSigners.Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
            return r;
        }

        private CasterMembershipRecord Genesis(long height) => Signed(CasterMembershipStore.BuildGenesisRecord(height));

        /// <summary>A seed reset on top of <paramref name="prev"/>: the hard-coded seed set, signed by two seeds.</summary>
        private CasterMembershipRecord Reset(CasterMembershipRecord prev, long effective, bool signed = true)
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = prev.RecordSeq + 1, EffectiveFromHeight = effective, PrevRecordHash = prev.RecordHash,
                ChangeType = CasterMembershipStore.BootstrapResetChangeType, ChangedAddress = "",
                Casters = prev.Casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList(),
            };
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            if (!signed)
            {
                r.Signatures = _seedSigners.Select(s => new RecordSignature { SignerAddress = s.Address, Signature = "MA==.MA==" }).ToList();
                return r;
            }
            return Signed(r);
        }

        private List<CasterMembershipRecord> Chain(CasterMembershipRecord genesis, params long[] resets)
        {
            var chain = new List<CasterMembershipRecord> { genesis };
            foreach (var h in resets) chain.Add(Reset(chain[^1], h));
            return chain;
        }

        private static void Hold(IEnumerable<CasterMembershipRecord> records)
        {
            foreach (var r in records) Assert.True(CasterMembershipStore.TryAppend(r, out var why, fromSync: true), why);
        }

        private static List<string> HeldHashes() => CasterMembershipStore.GetSince(-1).Select(r => r.RecordHash).ToList();

        /// <summary>One periodic pull, at the test's clock, with each peer answering from its own history.</summary>
        private async Task PullAt(int secondsLater, Dictionary<string, List<CasterMembershipRecord>> histories)
        {
            _now = _now.AddSeconds(secondsLater);
            Globals.HttpClientFactory = new HistoryFactory(histories, _askedSince, () => _onWholeHistory?.Invoke());
            await CasterDiscoveryService.FetchAndAdoptMembershipAsync(histories.Keys.ToList(), reconcileWhenUnchanged: false, observeHeads: true);
            await MembershipHistorySwitch.LastCheck;
        }

        private static Dictionary<string, List<CasterMembershipRecord>> All(List<CasterMembershipRecord> history) => Peers.ToDictionary(p => p, _ => history);

        private int WholeHistoriesAsked => _askedSince.Count(s => s == -1);

        // ── Tests ────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// An election rung is signed once per epoch block for each epoch of the chain: after a release raises the chain's epoch,
        /// an election re-run on the same epoch block signs its rung again (the mark from before held it back, a rung lost),
        /// once. Below any raise the mark keeps the key marks on disk already have, so an upgraded node finds the rungs it signed.
        /// </summary>
        [Fact]
        public void AnElectionRung_IsSignedOncePerChainEpoch_AndMarksFromBeforeKeepTheirKey()
        {
            var prior = Globals.ChainEpochList;
            try
            {
                Assert.True(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "record-a", 1, 2, 1));
                Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "record-b", 1, 2, 1));   // signed already
                var marks = DbContext.DB_Config!.GetCollection("rsrv_vree_signed");
                Assert.NotNull(marks.FindById("an-epoch|0"));                                                    // the key on disk today

                Globals.ChainEpochList = ChainEpochs.Parse("2:1");                                               // raised at the record's height
                Assert.True(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "record-b", 1, 2, 1));
                Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "record-c", 1, 2, 1));   // once in the new epoch too
                Assert.NotNull(marks.FindById("e1|an-epoch|0"));
                // Every reader finds the mark the writer made: the own-key alarm (which raised a false alarm on the node's own
                // record of the new epoch, reading the key from before) and the refusal's reason.
                Assert.True(CasterMembershipStore.TryReadElectionMark("an-epoch", 0, 2, out var marked));
                Assert.Equal("record-b", marked);
                Assert.Equal("record-b", CasterMembershipStore.ElectionMarkFor("an-epoch", 0, 2));
                Assert.True(CasterMembershipStore.TryReadElectionMark("an-epoch", 0, 1, out var before));       // below the raise: epoch 0's
                Assert.Equal("record-a", before);
            }
            finally { Globals.ChainEpochList = prior; }
        }

        [Fact]
        public async Task ANodeOnAnOlderHistory_TakesItsPeers_OnceTheyHaveContradictedItForFiveMinutes_AndKeepsWhatItSigned()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200);
            var theirs = Chain(genesis, 1_150, 1_250, 1_350);
            Hold(ours);
            Assert.True(CasterMembershipStore.TryMarkSigned(3, "a-record-signed-on-the-old-history", "its-set", 1_300));
            Assert.True(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "a-rung", 1, 2, 1));

            await PullAt(0, All(theirs));
            Assert.Contains("prevRecordHash mismatch", CasterDiscoveryService.LastAdoptionRefusal);   // what the node logged for days
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());

            await PullAt(299, All(theirs));
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());                             // not before five minutes
            Assert.Equal(0, WholeHistoriesAsked);

            await PullAt(1, All(theirs));
            Assert.Equal(theirs.Select(r => r.RecordHash), HeldHashes());                           // theirs, from seq 1, its genesis kept
            Assert.Equal(Peers.Length, WholeHistoriesAsked);

            // What it signed stays: no second set at a seq it signed, no second record for a rung.
            var mark = DbContext.DB_Config!.GetCollection<CasterMembershipStore.SignedSeqMarker>("rsrv_membership_signed").FindById(3L);
            Assert.Equal("its-set", mark?.SetHash);
            Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "another-rung", 1, 2, 1));

            // And it now follows its peers: their next record is taken as ordinary sync takes it.
            var next = theirs.Concat(new[] { Reset(theirs[^1], 1_450) }).ToList();
            await PullAt(60, All(next));
            Assert.Equal(next.Select(r => r.RecordHash), HeldHashes());
        }

        /// <summary>The peers' history holds a record with a text longer than any proposer writes. It is taken with the rest, up to the length a peer reads.</summary>
        [Theory]
        [InlineData(300, true)]
        [InlineData(4_096, true)]
        [InlineData(4_097, false)]
        public async Task APeersHistory_WithALongTextInIt_IsTaken(int chars, bool taken)
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100);
            var theirs = Chain(genesis, 1_150);
            var longer = Reset(theirs[^1], 1_250);
            longer.ChangedAddress = new string('x', chars);
            longer.RecordHash = CasterMembershipStore.ComputeRecordHash(longer);
            theirs.Add(Signed(longer));
            theirs.Add(Reset(longer, 1_350));
            Hold(ours);

            Assert.Equal(taken ? 4 : null, MembershipHistorySwitch.VerifiedPrefix(theirs, 5_000, out var why)?.Count);
            if (!taken) Assert.Contains("holds a text of more than", why);

            await PullAt(0, All(theirs));
            await PullAt(300, All(theirs));
            Assert.Equal((taken ? theirs : ours).Select(r => r.RecordHash), HeldHashes());
        }

        [Fact]
        public async Task PeersThatAreOnlyBehind_OnTheSameHistory_ChangeNothing()
        {
            var ours = Chain(Genesis(1_000), 1_100, 1_200);
            Hold(ours);
            var behind = ours.Take(2).ToList();

            await PullAt(0, All(behind));
            await PullAt(300, All(behind));

            Assert.Equal(Peers.Length, WholeHistoriesAsked);                                        // the check ran
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());                             // and found their history the start of this node's
        }

        /// <summary>
        /// Most peers it asks are stuck on an old history themselves (they cannot take a newer record, and refuse the next
        /// block). They do not hand it to a node on the live one: not while its chain moves, and not once it has stopped,
        /// for their history is shorter than its own.
        /// </summary>
        [Fact]
        public async Task PeersStuckOnAnOldHistory_DoNotDragAHealthyNodeOntoIt()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200, 1_300);
            var stuck = Chain(genesis, 1_150);
            Hold(ours);

            // Its chain is moving, though its blocks are old ones it is downloading: progress is read by this node's clock.
            for (var i = 0; i < 4; i++)
            {
                Globals.LastBlock = new Block { Height = 5_000 + i, Hash = "downloaded-" + i };
                await PullAt(i == 0 ? 0 : 300, All(stuck));
            }
            Assert.Equal(0, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());

            await PullAt(300, All(stuck));                                                       // and stopped
            Assert.Equal(Peers.Length, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());
        }

        /// <summary>A history is taken only up to what verifies, and that part must reach past this node's head too.</summary>
        [Fact]
        public async Task AHistoryWhoseVerifiedPartIsNoLongerThanThisNodes_IsNotTaken()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200, 1_300);
            var theirs = Chain(genesis, 1_150, 1_250, 1_350);
            theirs.Add(Reset(theirs[^1], 9_000, signed: false));   // past the next block: cannot be judged yet, so it ends what verifies
            Hold(ours);

            await PullAt(0, All(theirs));
            await PullAt(300, All(theirs));

            Assert.Equal(Peers.Length, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());
        }

        /// <summary>A node that takes a block while its peers' history is fetched is moving under its own records: they stay.</summary>
        [Fact]
        public async Task ANodeThatTakesABlockDuringTheCheck_KeepsItsRecords()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200);
            var theirs = Chain(genesis, 1_150, 1_250, 1_350);
            Hold(ours);
            _onWholeHistory = () => Globals.LastBlock = new Block { Height = 5_001, Hash = "taken-meanwhile" };

            await PullAt(0, All(theirs));
            await PullAt(300, All(theirs));

            Assert.Equal(Peers.Length, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());
        }

        [Fact]
        public async Task AMinorityOnAnotherHistory_ChangesNothing()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200);
            var theirs = Chain(genesis, 1_150, 1_250, 1_350);
            Hold(ours);
            var split = new Dictionary<string, List<CasterMembershipRecord>> { [Peers[0]] = theirs, [Peers[1]] = ours, [Peers[2]] = ours };

            await PullAt(0, split);
            await PullAt(600, split);

            Assert.Equal(0, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());
        }

        [Fact]
        public async Task AHistoryThatDoesNotVerify_IsNotTaken()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200);
            var theirs = Chain(genesis, 1_150);
            theirs.Add(Reset(theirs[^1], 1_250, signed: false));   // the same hashes as a signed copy would have
            theirs.Add(Reset(theirs[^1], 1_350));
            Hold(ours);

            await PullAt(0, All(theirs));
            await PullAt(300, All(theirs));

            Assert.Equal(Peers.Length, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());
        }

        /// <summary>
        /// The peers' history ends with a lone election text for a block this node does not hold (one signature, fewer than any
        /// election ratifies with). The history check leaves it out before any of its signatures is verified, as the other
        /// routes that take records from peers do, and takes the history it ends.
        /// </summary>
        [Fact]
        public async Task ALoneElectionTextAtTheEndOfTheirHistory_IsLeftOut_AndTheHistoryIsTaken()
        {
            var priorVree = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try
            {
                var genesis = Genesis(1_000);
                var ours = Chain(genesis, 1_100, 1_200);
                var theirs = Chain(genesis, 1_150, 1_250, 1_350);
                var prev = theirs[^1];
                var lone = new CasterMembershipRecord
                {
                    RecordSeq = prev.RecordSeq + 1, EffectiveFromHeight = 1_400, PrevRecordHash = prev.RecordHash, ChangeType = VreeElection.EmergencyElectionChangeType,
                    ChangedAddress = "", EpochHash = new string('e', 64), Rung = 0, SchemeVersion = VreeElection.SchemeVersionV1,
                    Casters = prev.Casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList(),
                };
                lone.RecordHash = CasterMembershipStore.ComputeRecordHash(lone);
                var seed = _seedSigners[0];
                lone.Signatures = new List<RecordSignature> { new() { SignerAddress = seed.Address, Signature = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(lone), seed.Key, seed.Pub) } };
                Assert.NotNull(VreeElection.IncomingRefusal(lone));
                Hold(ours);

                var served = theirs.Append(lone).ToList();
                await PullAt(0, All(served));
                await PullAt(300, All(served));

                Assert.Equal(Peers.Length, WholeHistoriesAsked);
                Assert.Equal(theirs.Select(r => r.RecordHash), HeldHashes());
            }
            finally { Globals.VreeActivationHeight = priorVree; }
        }

        /// <summary>
        /// The history check's own fetch (the whole history, from seq -1) applies the peer routes' rule: a lone election text
        /// (three signatures, fewer than any election ratifies with) for a block this node does not hold is left out before any
        /// of its signatures is verified, wherever in the history it sits. Here it sits after the peers' last reset, with their
        /// history taken without it.
        /// </summary>
        [Fact]
        public async Task TheHistoryCheck_LeavesOutALoneElectionText_BeforeVerifyingAnyOfItsSignatures()
        {
            var priorVree = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            var verifiedFor = new ConcurrentBag<string>();
            try
            {
                var genesis = Genesis(1_000);
                var ours = Chain(genesis, 1_100, 1_200);
                var theirs = Chain(genesis, 1_150, 1_250, 1_350);
                var prev = theirs[^1];
                var lone = new CasterMembershipRecord
                {
                    RecordSeq = prev.RecordSeq + 1, EffectiveFromHeight = 1_400, PrevRecordHash = prev.RecordHash, ChangeType = VreeElection.EmergencyElectionChangeType,
                    ChangedAddress = "", EpochHash = new string('e', 64), Rung = 0, SchemeVersion = VreeElection.SchemeVersionV1,
                    Casters = prev.Casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList(),
                };
                lone.RecordHash = CasterMembershipStore.ComputeRecordHash(lone);
                var electors = Enumerable.Range(0, VreeElection.MinElectors - 1).Select(_ =>
                {
                    var key = new PrivateKey("secp256k1");
                    var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                    return (Key: key, Pub: pub, Address: AccountData.GetHumanAddress(pub));
                }).ToList();
                var payload = CasterMembershipStore.CanonicalPayload(lone);
                lone.Signatures = electors.Select(e => new RecordSignature { SignerAddress = e.Address, Signature = SignatureService.CreateSignature(payload, e.Key, e.Pub) }).ToList();
                Assert.NotNull(VreeElection.IncomingRefusal(lone));
                Hold(ours);

                SignatureService.BeforeVerifyOfForTests = a => verifiedFor.Add(a);
                var served = theirs.Append(lone).ToList();
                await PullAt(0, All(served));
                await PullAt(300, All(served));

                Assert.Equal(Peers.Length, WholeHistoriesAsked);
                Assert.Equal(theirs.Select(r => r.RecordHash), HeldHashes());
                Assert.DoesNotContain(verifiedFor, a => electors.Any(e => e.Address == a));
                Assert.Contains(verifiedFor, a => _seedSigners.Any(e => e.Address == a));   // the history itself was verified
            }
            finally { SignatureService.BeforeVerifyOfForTests = null; Globals.VreeActivationHeight = priorVree; }
        }

        [Fact]
        public async Task ACopyWithBadSignatures_DoesNotHideAGoodOne()
        {
            var genesis = Genesis(1_000);
            var ours = Chain(genesis, 1_100, 1_200);
            var good = Chain(genesis, 1_150, 1_250, 1_350);
            var bad = good.Take(3).Concat(new[] { Reset(good[2], 1_350, signed: false) }).ToList();
            Assert.Equal(good[^1].RecordHash, bad[^1].RecordHash);
            Hold(ours);
            var answers = new Dictionary<string, List<CasterMembershipRecord>> { [Peers[0]] = bad, [Peers[1]] = bad, [Peers[2]] = good };

            await PullAt(0, answers);
            await PullAt(300, answers);

            Assert.Equal(good.Select(r => r.RecordHash), HeldHashes());
        }

        [Fact]
        public async Task ANewerEra_IsTaken_AndCertificatesAreEnforcedFromItsGenesis()
        {
            var ours = Chain(Genesis(1_000), 1_100);
            var theirs = Chain(Genesis(2_000), 2_100);
            Hold(ours);

            await PullAt(0, All(theirs));
            await PullAt(300, All(theirs));

            Assert.Equal(theirs.Select(r => r.RecordHash), HeldHashes());
            Assert.Equal(2_000, Globals.CertEnforceHeight);
        }

        [Fact]
        public async Task AnOlderEra_IsNotTaken()
        {
            var ours = Chain(Genesis(2_000), 2_100);
            var theirs = Chain(Genesis(1_000), 1_100, 1_200);
            Hold(ours);
            var enforcedFrom = Globals.CertEnforceHeight;

            await PullAt(0, All(theirs));
            await PullAt(300, All(theirs));

            Assert.Equal(Peers.Length, WholeHistoriesAsked);
            Assert.Equal(ours.Select(r => r.RecordHash), HeldHashes());
            Assert.Equal(enforcedFrom, Globals.CertEnforceHeight);
        }

        /// <summary>Answers GetMembershipRecord/{since} with the records of the host's history after <c>since</c>; every other host or route answers "0".</summary>
        private sealed class HistoryFactory : IHttpClientFactory
        {
            private readonly Dictionary<string, List<CasterMembershipRecord>> _byHost;
            private readonly ConcurrentBag<long> _askedSince;
            private readonly Action _onWholeHistory;
            public HistoryFactory(Dictionary<string, List<CasterMembershipRecord>> byHost, ConcurrentBag<long> askedSince, Action onWholeHistory) { _byHost = byHost; _askedSince = askedSince; _onWholeHistory = onWholeHistory; }
            public HttpClient CreateClient(string name) => new(new Handler(_byHost, _askedSince, _onWholeHistory));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Dictionary<string, List<CasterMembershipRecord>> _byHost;
                private readonly ConcurrentBag<long> _askedSince;
                private readonly Action _onWholeHistory;
                public Handler(Dictionary<string, List<CasterMembershipRecord>> byHost, ConcurrentBag<long> askedSince, Action onWholeHistory) { _byHost = byHost; _askedSince = askedSince; _onWholeHistory = onWholeHistory; }

                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    var path = request.RequestUri!.AbsolutePath;
                    var body = "0";
                    const string route = "/GetMembershipRecord/";
                    if (path.Contains(route) && _byHost.TryGetValue(request.RequestUri.Host, out var history))
                    {
                        var since = long.Parse(path[(path.IndexOf(route, StringComparison.Ordinal) + route.Length)..]);
                        _askedSince.Add(since);
                        if (since == -1) _onWholeHistory();
                        body = JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = history[^1].RecordSeq, Records = history.Where(r => r.RecordSeq > since).ToList() });
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
                }
            }
        }
    }
}
