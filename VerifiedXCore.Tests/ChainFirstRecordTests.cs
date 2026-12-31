using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A membership chain that begins with the first record of all (seq 0), pinned and shipped with the release as on a new chain. A node
    /// stores a later record only on the one it holds, so every node has to hold that first record once the block that starts the chain is
    /// in, whatever it held before: the seeds sign it together before that block, and one of them, or both, may not have it by then.
    /// Blocks go through BlockValidatorService.ValidateBlock, records through what announces, pulls and block validation call.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ChainFirstRecordTests : MembershipChainTestBase
    {
        private const string NoRecordStep = "BlockValidatorService.ValidateBlock()-noRecord";

        private readonly (long, long, long, long, string) _prior = (Globals.ReportV3RemainderRulesHeight, Globals.MembershipChainStartRequiredHeight, Globals.MembershipRunFormHeight,
            Globals.VreeActivationHeight, Globals.MembershipAnchorRecordJson);
        private readonly List<V> _seeds = Enumerable.Range(0, CasterMembershipStore.GenesisMinSeedSignatures).Select(_ => NewKey()).ToList();
        private CasterMembershipRecord _first = null!;

        public override void Dispose()
        {
            AgreedState(false);
            foreach (var seed in _seeds) Globals.BootstrapCasterAddresses.Remove(seed.Address);
            (Globals.ReportV3RemainderRulesHeight, Globals.MembershipChainStartRequiredHeight, Globals.MembershipRunFormHeight, Globals.VreeActivationHeight, Globals.MembershipAnchorRecordJson) = _prior;
            base.Dispose();
        }

        private List<V> Committee => Casters.Take(4).ToList();

        /// <summary>A first record of these casters, each at an address of its own.</summary>
        private static CasterMembershipRecord FirstRecord(long effective, IEnumerable<V> members)
        {
            var r = Record(0, effective, CasterMembershipStore.GenesisPrevHash, members, "Genesis");
            for (var i = 0; i < r.Casters.Count; i++) r.Casters[i].PeerIP = $"10.9.1.{i + 1}";
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            return r;
        }

        /// <summary>The seeds' first record or reset, signed by keys of the test's own that may sign as seeds.</summary>
        private CasterMembershipRecord BySeeds(CasterMembershipRecord r)
        {
            foreach (var seed in _seeds) if (!Globals.BootstrapCasterAddresses.Contains(seed.Address)) Globals.BootstrapCasterAddresses.Add(seed.Address);
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            return Signed(r, _seeds);
        }

        /// <summary>What another chain, or an earlier try of this one, may have left: a first record of the seeds' and two that follow it, one of them an election.</summary>
        private List<CasterMembershipRecord> AnothersHistory(long from)
        {
            var others = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();
            var genesis = BySeeds(CasterMembershipStore.BuildGenesisRecord(from));
            var promotion = Record(1, from + 100, genesis.RecordHash, others.Take(4), "Promotion", others[3].Address);
            return new List<CasterMembershipRecord> { genesis, promotion, Record(2, from + 200, promotion.RecordHash, others, VreeElection.EmergencyElectionChangeType) };
        }

        /// <summary>The node before the block that starts the chain, holding what <paramref name="held"/> says.</summary>
        private async Task BeforeTheFirstBlock(string held, bool shipped = true, long? effective = null, List<V>? members = null)
        {
            await Start();
            _first = FirstRecord(effective ?? 32, members ?? Committee);
            Globals.MembershipChainHeight = Globals.MembershipChainStartRequiredHeight = Globals.ReportV3RemainderRulesHeight = Globals.MembershipRunFormHeight = Tip + 1;
            Globals.VreeActivationHeight = 1;
            Globals.MembershipAnchorRecordHash = _first.RecordHash;
            Globals.MembershipAnchorRecordJson = shipped ? JsonConvert.SerializeObject(_first) : "";
            MembershipChain.ResetForTests();
            typeof(CasterMembershipStore).GetField("_armed", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, false); // a process that has just started
            foreach (var r in held switch
            {
                "the chain's, signed" => new List<CasterMembershipRecord> { Signed(JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(_first))!, Committee) },
                "one from another height" => new List<CasterMembershipRecord> { BySeeds(CasterMembershipStore.BuildGenesisRecord(33)) },
                "another chain's history" => AnothersHistory(7_000_000),
                "an earlier try's history" => AnothersHistory(40),
                _ => new List<CasterMembershipRecord>(),
            }) Hold(r);
            CasterMembershipStore.GetCurrent(); // as at the node's start: certificates are asked for from what it holds
        }

        private Task<bool> TakeTheFirstBlock(bool download = false) =>
            BlockValidatorService.ValidateBlock(Relayed(NextBlock(Committee, new List<CasterMembershipRecord> { MembershipRecordForm.Unsigned(_first) })), false, blockDownloads: download);

        private static List<string> Held() => CasterMembershipStore.GetSince(-1).Select(r => r.RecordHash).ToList();

        private void HoldsTheChainsFirstRecordAlone()
        {
            Assert.Equal(new[] { _first.RecordHash }, Held());
            Assert.Equal(_first.EffectiveFromHeight, Globals.CertEnforceHeight);
        }

        /// <summary>The chain stands still for as long as the seeds wait, and their reset of the committee is made as Services.BootstrapResetService makes it.</summary>
        private CasterMembershipRecord StallAndReset(bool signed = true)
        {
            Globals.LastBlock.Timestamp -= 2 * CasterMembershipStore.BootstrapResetMinStallSeconds;
            var head = CasterMembershipStore.HeadToExtend() ?? _first;
            var reset = new CasterMembershipRecord
            {
                RecordSeq = head.RecordSeq + 1, EffectiveFromHeight = Math.Max(head.EffectiveFromHeight + 1, Tip + 1), PrevRecordHash = head.RecordHash,
                ChangeType = CasterMembershipStore.BootstrapResetChangeType, ChangedAddress = "", Casters = CasterMembershipStore.BuildGenesisRecord(1).Casters,
            };
            reset = BySeeds(reset);
            if (!signed) reset.Signatures = new List<RecordSignature>();
            return reset;
        }

        private void TheCommitteeCanBeReplaced()
        {
            var reset = StallAndReset();
            Assert.Equal(_first.RecordHash, reset.PrevRecordHash);
            Assert.True(CasterMembershipStore.TryAppend(reset, out var refused), refused);
            var next = new VfxBlock { Height = Tip + 1, PrevHash = Globals.LastBlock.Hash, Transactions = new List<VfxTx>() };
            VreeElection.AttachRecord(next); // as the caster that certifies the block
            Assert.Equal(reset.RecordHash, next.MembershipRecord?.RecordHash);
            Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(next));
        }

        private static void AgreedState(bool agreed) =>
            typeof(BootstrapCoordinationService).GetField("_state", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, agreed ? BootstrapCoordinationService.BootstrapState.Agreed : BootstrapCoordinationService.BootstrapState.Normal);

        /// <summary>Whatever a node held, and whether it validates or not, it holds the chain's first record once the block that starts the chain is in, and a reset of the committee follows it.</summary>
        [Theory]
        [InlineData("nothing", true)]
        [InlineData("nothing", false)]
        [InlineData("the chain's, signed", true)]
        [InlineData("the chain's, signed", false)]
        [InlineData("one from another height", true)]
        [InlineData("one from another height", false)]
        [InlineData("another chain's history", true)]
        [InlineData("another chain's history", false)]
        [InlineData("an earlier try's history", true)]
        [InlineData("an earlier try's history", false)]
        public async Task AfterTheFirstBlock_EveryNodeHoldsTheChainsFirstRecord_AndTheCommitteeCanBeReplaced(string held, bool validates)
        {
            await BeforeTheFirstBlock(held);
            if (validates) Globals.ValidatorAddress = Committee[0].Address;

            Assert.True(await TakeTheFirstBlock());

            HoldsTheChainsFirstRecordAlone();
            if (held != "the chain's, signed") // else nothing changed, and the casters are left as they are known
                Assert.Equal(_first.Casters.Select(c => c.Address), Globals.BlockCasters.Select(c => c.ValidatorAddress!).OrderBy(a => a, StringComparer.Ordinal));
            TheCommitteeCanBeReplaced();
        }

        /// <summary>A node catching up takes the first record from the downloaded block, and leaves its caster list alone until it is at the tip.</summary>
        [Fact]
        public async Task ANodeCatchingUp_TakesTheFirstRecordFromTheDownloadedBlock()
        {
            await BeforeTheFirstBlock("nothing");
            Globals.IsChainSynced = false;
            Assert.True(await TakeTheFirstBlock(download: true));
            HoldsTheChainsFirstRecordAlone();
        }

        /// <summary>
        /// The seeds do not have the first record when the chain starts: the one that agreed first made the block while the other still waited,
        /// so it never had the second signature. When the committee is lost later, one proposes a reset and the other signs it.
        /// </summary>
        [Fact]
        public async Task ASeedThatNeverSignedTheFirstRecord_SignsAResetOfTheCommitteeLater()
        {
            await BeforeTheFirstBlock("nothing");
            var second = _seeds[1];
            Globals.BootstrapCasterAddresses.Add(second.Address);
            Globals.ValidatorAddress = second.Address;
            AccountData.GetAccounts().InsertSafe(new Account { Address = second.Address, PublicKey = second.Pub, PrivateKey = second.Key.secret.ToString("x"), IsValidating = true });
            // It is not in the agreement yet: the other seed's request for a signature on the first record gets none.
            Assert.Null(CasterMembershipService.HandleSignRequest(new MembershipSignRequest { Candidate = _first, ProposerAddress = _seeds[0].Address }));

            Assert.True(await TakeTheFirstBlock());

            var reset = StallAndReset(signed: false);
            AgreedState(true);
            var signature = CasterMembershipService.HandleSignRequest(new MembershipSignRequest { Candidate = reset, ProposerAddress = _seeds[0].Address });
            Assert.Equal(second.Address, signature?.SignerAddress);
            reset.Signatures = Signed(reset, _seeds.Take(1)).Signatures.Append(signature!).ToList();
            Assert.True(CasterMembershipStore.TryAppend(reset, out var refused), refused);
        }

        /// <summary>A validator that held no record takes the block that carries the committee's replacement (block validation puts it into the store first).</summary>
        [Fact]
        public async Task AValidatorThatHeldNone_TakesTheRecordALaterBlockCarries()
        {
            await BeforeTheFirstBlock("nothing");
            Globals.ValidatorAddress = Committee[0].Address;
            Assert.True(await TakeTheFirstBlock());

            var next = new VfxBlock { Height = Tip + 1, PrevHash = Globals.LastBlock.Hash, Transactions = new List<VfxTx>(), MembershipRecord = StallAndReset() };
            Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(next));
            Assert.True(CasterMembershipStore.AdoptCarried(next.MembershipRecord!, out var refused), refused);
            Assert.Equal(new[] { _first.RecordHash, next.MembershipRecord!.RecordHash }, Held());
        }

        /// <summary>
        /// At the tip, a node without a record waits while its peers report one, since nothing else would ask the next block for a certificate.
        /// The block that starts the chain with the record the release ships brings the record and needs its committee's certificate: it is
        /// taken. Where the release ships none, the node waits as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASyncedNodeWithoutARecord_DoesNotWaitForOne_AtTheBlockThatBringsIt(bool shipped)
        {
            await BeforeTheFirstBlock("nothing", shipped);
            CasterDiscoveryService.SetObservedPeerHeadsForTests(0, 0, 0);
            var tip = Tip;
            var since = DateTime.UtcNow;
            Assert.Equal(shipped, await TakeTheFirstBlock());
            Assert.Equal(shipped ? tip + 1 : tip, Tip);
            Assert.Equal(!shipped, StepsSince(since).Contains(NoRecordStep));
            if (shipped) HoldsTheChainsFirstRecordAlone();
        }

        /// <summary>That block without its committee's certificate is still refused by such a node.</summary>
        [Fact]
        public async Task ASyncedNodeWithoutARecord_StillRefusesAFirstBlockTheCommitteeDidNotCertify()
        {
            await BeforeTheFirstBlock("nothing");
            CasterDiscoveryService.SetObservedPeerHeadsForTests(0, 0, 0);
            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { MembershipRecordForm.Unsigned(_first) })), false));
            Assert.Equal(CertStep, StepsSince(since).Last());
            Assert.Empty(Held());
        }

        /// <summary>
        /// The records go while no block comes: the operator clears them during a stall, or an earlier build took the blocks and left the node
        /// without. The loop every node runs gives it the chain's again, and the committee can be replaced.
        /// </summary>
        [Theory]
        [InlineData("cleared")]
        [InlineData("another chain's")]
        public async Task WithoutANextBlock_TheChainsRecordsAreTakenAgain(string how)
        {
            await BeforeTheFirstBlock("the chain's, signed");
            Assert.True(await TakeTheFirstBlock());
            Assert.True(CasterMembershipStore.ClearAllForOperatorReset() > 0);
            if (how != "cleared") foreach (var r in AnothersHistory(7_000_000)) Hold(r);

            ValidatorMembershipPull.TakeChainRecords();

            HoldsTheChainsFirstRecordAlone();
            Assert.Equal(4, Globals.BlockCasters.Count);
            TheCommitteeCanBeReplaced();
            var after = Held();
            ValidatorMembershipPull.TakeChainRecords(); // the first record is there: nothing above it is touched
            Assert.Equal(2, after.Count);
            Assert.Equal(after, Held());
        }

        /// <summary>The same for a record a later block brought: without it a node cannot store the reset that ends the stall, nor take it from a block.</summary>
        [Fact]
        public async Task WithoutANextBlock_ALaterRecordThatIsMissing_IsTakenAgain()
        {
            await BeforeTheFirstBlock("the chain's, signed");
            Assert.True(await TakeTheFirstBlock());
            var promotion = Next(_first, Casters, "Promotion", Casters[4].Address, Tip + 1);
            Assert.True(CasterMembershipStore.TryAppend(promotion, out var refused), refused);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Committee, new List<CasterMembershipRecord> { promotion })), false));
            Assert.Equal(new[] { _first.RecordHash, promotion.RecordHash }, Held());
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(1L); // its write failed
            CasterMembershipStore.InvalidateCache();

            ValidatorMembershipPull.TakeChainRecords();

            Assert.Equal(new[] { _first.RecordHash, promotion.RecordHash }, Held());
            var reset = StallAndReset();
            Assert.Equal(2, reset.RecordSeq);
            Assert.True(CasterMembershipStore.TryAppend(reset, out refused), refused);
        }

        /// <summary>
        /// A chain that begins with the shipped record asks for a certificate from its first block on, also for the blocks before that record's
        /// height. A caster completes a copy that came without one from the signatures it has, there as later, and takes the block.
        /// </summary>
        [Fact]
        public async Task ABlockBeforeTheFirstRecordsHeight_IsCompletedWithTheSignaturesInHand()
        {
            await BeforeTheFirstBlock("nothing", effective: 1_000);
            var start = Globals.MembershipChainHeight;
            Assert.True(await TakeTheFirstBlock());
            Assert.Equal(start, Globals.CertEnforceHeight);

            var block = NextBlock(null, null);
            Assert.True(block.Height < _first.EffectiveFromHeight);
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false)); // nobody signed it
            Certify(block, Committee);
            foreach (var a in block.ConsensusCertificate!.Attestations) Assert.True(ConsensusAttestationStore.TryAdd(block.Height, a.CasterAddress, block.Hash, a, out var not), not);
            block.ConsensusCertificate = null;
            var copy = Relayed(block);
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(); // no peer is asked
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(copy);
            Assert.True(await BlockValidatorService.ValidateBlock(copy, false));
        }

        /// <summary>
        /// The block that starts the chain is certified by the committee of the record it carries, where its signatures are collected as where it is
        /// judged: with one of three seeds down, the two others' are enough. (Counted over the casters this node sees, never fewer than five, it took three.)
        /// </summary>
        [Fact]
        public async Task TheFirstBlock_IsCompletedWithTheSignaturesOfTwoOfThreeSeeds()
        {
            var seeds = Casters.Take(3).ToList();
            await BeforeTheFirstBlock("nothing", effective: 1_000, members: seeds);
            Hold(_first);
            Assert.Equal(_first.RecordHash, CasterMembershipStore.GetCurrent()?.RecordHash); // as at the node's start
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(seeds.Select(s => new Peers { ValidatorAddress = s.Address, PeerIP = "" })); // no peer is asked
            var block = NextBlock(seeds.Take(2), new List<CasterMembershipRecord> { MembershipRecordForm.Unsigned(_first) });
            foreach (var a in block.ConsensusCertificate!.Attestations) Assert.True(ConsensusAttestationStore.TryAdd(block.Height, a.CasterAddress, block.Hash, a, out var not), not);
            block.ConsensusCertificate = null;
            var copy = Relayed(block);
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(copy);
            Assert.Equal(2, copy.ConsensusCertificate?.Attestations.Count);
            Assert.True(await BlockValidatorService.ValidateBlock(copy, false));
        }

        /// <summary>
        /// Records name no chain. What the committee of an earlier try signed fits this chain where both begin with the same first record, so a chain
        /// that is started again pins one from another height (CustomTestNetHeightsTests.NoFirstCommittee).
        /// </summary>
        [Theory]
        [InlineData(32, true)]
        [InlineData(33, false)]
        public async Task WhatAnEarlierTrySigned_FitsOnlyTheSameFirstRecord(long effective, bool fits)
        {
            await BeforeTheFirstBlock("nothing", effective: effective);
            var earlier = Next(FirstRecord(32, Committee), Casters, "Promotion", Casters[4].Address, Tip + 20);
            Assert.True(await TakeTheFirstBlock());
            Assert.Equal(fits, CasterMembershipStore.TryAppend(earlier, out _));
            Assert.Equal(fits ? 2 : 1, Held().Count);
        }

        /// <summary>
        /// Before the first block a node that holds another chain's records takes the shipped first record in their place, so that a seed casts
        /// that block with the others. One that holds none is left so: the seeds sign theirs then. Where the release ships none, nothing changes.
        /// </summary>
        [Theory]
        [InlineData("another chain's history", true, true)]
        [InlineData("an earlier try's history", true, true)]
        [InlineData("another chain's history", false, false)]
        [InlineData("nothing", true, false)]
        public async Task BeforeTheFirstBlock_AnotherChainsRecordsGiveWay(string held, bool shipped, bool replaced)
        {
            await BeforeTheFirstBlock(held, shipped);
            Globals.IsChainSynced = false; // a node that starts
            var before = Held();

            ValidatorMembershipPull.TakeChainRecords();

            if (!replaced) { Assert.Equal(before, Held()); return; }
            HoldsTheChainsFirstRecordAlone();
            Assert.Equal(_first.Casters.Select(c => c.Address), Globals.BlockCasters.Select(c => c.ValidatorAddress!).OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// Peers of another chain, whose first record the same seeds signed and which begins later: a node of this chain takes none of theirs, announced
        /// or pulled, and takes this chain's from a peer whose copy has no signatures, as one that took it from the block passes it on.
        /// </summary>
        [Fact]
        public async Task PeersOfAnotherChain_DoNotGiveThisNodeTheirRecords()
        {
            await BeforeTheFirstBlock("nothing");
            var theirs = AnothersHistory(7_000_000);
            Assert.False(CasterMembershipStore.TryAppend(theirs[0], out var refused));
            Assert.Equal("genesis is not the first record of this chain", refused);
            var ours = MembershipRecordForm.Unsigned(_first);
            Assert.Empty(ours.Signatures);
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(new[] { new Peers { PeerIP = "10.7.7.1", ValidatorAddress = "a" }, new Peers { PeerIP = "10.7.7.2", ValidatorAddress = "b" } });
            CasterDiscoveryService.FetchMembershipResponse = (ip, _) => Task.FromResult<MembershipRecordResponse?>(ip switch
            {
                "10.7.7.1" => new MembershipRecordResponse { HeadSeq = 0, Records = new List<CasterMembershipRecord> { theirs[0] } },
                "10.7.7.2" => new MembershipRecordResponse { HeadSeq = 0, Records = new List<CasterMembershipRecord> { ours } },
                _ => null,
            });
            ValidatorMembershipPull.ResetForTests();

            Assert.True(await ValidatorMembershipPull.PullIfDueAsync());

            HoldsTheChainsFirstRecordAlone();
        }

        /// <summary>Only the pinned record needs no signatures: one that says it has the pinned hash and does not is refused, and so is any other without them.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AFirstRecordThatIsNotThePinnedOne_NeedsItsSignaturesOrIsRefused(bool shipped)
        {
            await BeforeTheFirstBlock("nothing", shipped);
            var changed = FirstRecord(32, Casters.Skip(1));
            changed.RecordHash = _first.RecordHash;
            Assert.False(CasterMembershipStore.TryAppend(changed, out var hash));
            Assert.Equal("genesis recordHash mismatch", hash);
            var unsigned = CasterMembershipStore.BuildGenesisRecord(33);
            Assert.False(CasterMembershipStore.TryAppend(unsigned, out var why));
            Assert.Equal(shipped ? "genesis is not the first record of this chain" : "genesis signatures 0/2 from seed allowlist", why);
            Assert.Equal(!shipped, CasterMembershipStore.TryAppend(BySeeds(CasterMembershipStore.BuildGenesisRecord(33)), out _)); // where no first record is shipped, the seeds' word decides
        }

        /// <summary>Records that cannot all be written leave what was held as it was: never a node with none, or with part of a history.</summary>
        [Fact]
        public async Task ATakeOverThatFailsHalfWay_LeavesWhatWasHeld_AndIsMadeAgain()
        {
            await BeforeTheFirstBlock("another chain's history");
            var before = Held();
            Assert.Equal(3, before.Count);
            Assert.ThrowsAny<Exception>(() => CasterMembershipStore.FollowChain(new List<CasterMembershipRecord> { _first, null! }, Tip + 1));
            Assert.Equal(before, Held());
            Assert.True(await TakeTheFirstBlock());
            HoldsTheChainsFirstRecordAlone();
        }

        /// <summary>A chain that begins with a later record (seq 3 here) cannot be taken over by a node that does not hold that one: nothing changes there.</summary>
        [Theory]
        [InlineData("nothing")]
        [InlineData("another chain's history")]
        public async Task AChainThatBeginsWithALaterRecord_LeavesANodeWithoutItAsItWas(string held)
        {
            await BeforeTheFirstBlock(held);
            _first = Record(3, 50, "prev", Committee, "Promotion", Committee[3].Address);
            Globals.MembershipAnchorRecordHash = _first.RecordHash;
            Globals.MembershipAnchorRecordJson = JsonConvert.SerializeObject(_first);
            MembershipChain.ResetForTests();
            var before = Held();

            ValidatorMembershipPull.TakeChainRecords();
            Assert.Equal(before, Held());
            Assert.True(await TakeTheFirstBlock());
            Assert.Equal(before, Held());
            ValidatorMembershipPull.TakeChainRecords();
            Assert.Equal(before, Held());
        }
    }
}
