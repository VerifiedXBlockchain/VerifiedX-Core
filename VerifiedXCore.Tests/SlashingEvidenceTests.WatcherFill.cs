using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The watcher's bounded stores and its send slot are not held by evidence the check refuses: pairs of a signer slashed
    /// (or, for an attestation, exited before it signed) are neither kept nor sent, and are kept until their window passes,
    /// taking no room: a new pair in a full store takes the place of one; a tick tries further due pairs when the check
    /// refuses one for now, pairs never refused first; a full election store takes room from the elector holding the most; a block's attestors'
    /// certificate entries are read before anyone else's, each caster's first that verifies.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private List<EvidenceWatcher.WatchedPair> PairsOf(V signer) => EvidenceWatcher.HeldPairs().Where(p => p.Signer == signer.Address).ToList();

        /// <summary>Two conflicting texts of <paramref name="by"/> at <paramref name="h"/>, shown to the watcher through the attestation store.</summary>
        private void Conflict(V by, long h, int block)
        {
            ConsensusAttestationStore.TryAdd(h, by.Address, Hash(block), Att(by, Text(h, block, 1_000)), out _);
            ConsensusAttestationStore.TryAdd(h, by.Address, Hash(block + 1), Att(by, Text(h, block + 1, 1_001)), out _);
        }

        /// <summary>
        /// A signer's pairs kept before it is slashed: the next tick sends another signer's newer pair and spends no try on
        /// them; a new conflict of the slashed signer is not kept. Its pairs stay, past any reorg depth (a deeper recovery may
        /// undo the slash), but take no room: in a full store, after a restart too, a new pair takes the place of the oldest of them.
        /// </summary>
        [Fact]
        public async Task PairsOfASlashedSigner_NeitherHoldTheSendSlot_NorAreKept_AndGiveWayOnlyInAFullStore()
        {
            await StartTheChain(5);
            await Advance(8);
            EvidenceWatcher.ForgetForTests();
            UseWatcherAccount(Signers[1]);
            var (honest, slashed) = (_members[0], _members[4]);
            for (var i = 0; i < 3; i++)
                Conflict(slashed, Tip - 6 + i, 50 + 2 * i);
            Assert.Equal(3, PairsOf(slashed).Count);

            // Slashed by evidence of an offence at the burn gate.
            SetBalance(slashed, 7_500M);
            Globals.SlashBurnHeight = Tip;
            Assert.True(await Take(Next(Offence(Signers[0], slashed, Tip))));
            Assert.True(SlashingEvidence.AlreadySlashed(slashed.Address, Tip + 1));

            // After the slash a new conflict of its is not kept.
            Conflict(slashed, Tip - 1, 70);
            Assert.Equal(3, PairsOf(slashed).Count);

            // The other signer's newer offence is sent on the first tick; none of the slashed signer's pairs was tried.
            Conflict(honest, Tip - 1, 80);
            var sent = await EvidenceWatcher.TickAsync(DateTime.UtcNow);
            Assert.NotNull(sent);
            Assert.Equal(sent, Assert.Single(PairsOf(honest)).LastTransactionHash);
            Assert.All(PairsOf(slashed), p => Assert.True(p.Submissions == 0 && string.IsNullOrEmpty(p.LastRefusal)));

            // Kept past any reorg depth, until their window passes.
            await Advance(ForkChoiceUtility.MAX_REORG_DEPTH + 2);
            await EvidenceWatcher.TickAsync(DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(3, PairsOf(slashed).Count);

            // A full store, after a restart and before any tick: a new pair takes the place of the slashed signer's oldest.
            var oldest = PairsOf(slashed).OrderBy(p => p.MessageHeight).First().Key;
            EvidenceWatcher.MaxPairsForTests = EvidenceWatcher.HeldPairs().Count;
            try
            {
                EvidenceWatcher.ForgetForTests();
                DbContext.CloseDB();
                DbContext.Initialize();
                Conflict(honest, Tip - 1, 90);
                Assert.Equal(2, PairsOf(honest).Count);
                Assert.Equal(2, PairsOf(slashed).Count);
                Assert.DoesNotContain(PairsOf(slashed), p => p.Key == oldest);
            }
            finally { EvidenceWatcher.MaxPairsForTests = null; }
        }

        /// <summary>
        /// From the burn height an attestation signed above its signer's recorded exit is no offence: the watcher keeps no
        /// pair of it. Texts signed below the exit still make one.
        /// </summary>
        [Fact]
        public async Task AnExitedSignersTextsAboveItsExit_MakeNoPair_ThoseBelowItDo()
        {
            await StartTheChain(3);
            await Advance(6);
            EvidenceWatcher.ForgetForTests();
            var k = _members[1];
            Globals.SlashBurnHeight = 1;
            var exit = Tip - 3;
            Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = 1, ExitHeight = exit });

            Conflict(k, exit + 2, 10);
            Assert.Empty(PairsOf(k));
            Conflict(k, exit, 20);
            Assert.Equal(Key(k, exit), Assert.Single(PairsOf(k)).Key);
        }

        /// <summary>
        /// Older pairs the check refuses for now do not keep a valid one back: the tick tries the next due pair, up to its
        /// limit, and pairs never refused go before those refused before. Here they are refused as production refuses them
        /// most often: another node found the same offences first, and its evidence of each is waiting in the pool.
        /// </summary>
        [Fact]
        public async Task PairsRefusedForNow_DoNotKeepAValidPairBack()
        {
            await StartTheChain(3);
            await Advance(16);
            EvidenceWatcher.ForgetForTests();
            UseWatcherAccount(Signers[1]);
            var (gone, honest) = (_members[1], _members[0]);
            var junk = EvidenceWatcher.MaxTriedPerTick + 1;
            for (var i = 0; i < junk; i++)
                Conflict(gone, Tip - 14 + i, 100 + 2 * i);
            Assert.Equal(junk, PairsOf(gone).Count);
            var others = new[] { Signers[0], Signers[2], Signers[3] };
            var pool = TransactionData.GetPool();
            foreach (var (pair, i) in PairsOf(gone).Select((p, i) => (p, i)))
            {
                var relayed = Sent(others[i % others.Length], JObject.Parse(pair.Evidence));
                var (verified, why) = await TransactionValidatorService.VerifyTX(relayed);
                Assert.True(verified, why);
                pool.InsertSafe(relayed);
            }

            // One tick tries its limit of them, every one refused for now and kept.
            var start = DateTime.UtcNow;
            Assert.Null(await EvidenceWatcher.TickAsync(start));
            Assert.Equal(EvidenceWatcher.MaxTriedPerTick, PairsOf(gone).Count(p => p.LastRefusal?.Contains("already waiting") == true));

            // A newer valid pair behind the last of them is sent on the next tick.
            Conflict(honest, Tip - 2, 200);
            var first = await EvidenceWatcher.TickAsync(start.AddMinutes(1));
            Assert.NotNull(first);
            Assert.Equal(first, Assert.Single(PairsOf(honest)).LastTransactionHash);
            Assert.True(PairsOf(gone).All(p => !string.IsNullOrEmpty(p.LastRefusal)));
            TransactionData.GetPool().DeleteManySafe(x => x.Hash == first);

            // All of them due again, more than a tick tries, every one older: the pair never refused goes first.
            var second = await EvidenceWatcher.TickAsync(start.AddHours(2));
            Assert.NotNull(second);
            Assert.Equal(second, Assert.Single(PairsOf(honest)).LastTransactionHash);
        }

        /// <summary>
        /// One elector's records for 40 rungs of a stall's epoch (the tip stood two hours there, so all are open) fill the store;
        /// past that its records are not kept (it never pushes out its own). Another elector's text is kept, of a lower rung or a
        /// higher one, taking the place of one of the filler's, and its second text pairs.
        /// </summary>
        [Fact]
        public async Task OneElectorsRecordsForManyRungs_KeepNoOtherElectorsTextOut()
        {
            const int cap = 32;
            EvidenceWatcher.MaxElectionTextsForTests = cap;
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(2)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 4;
                ElectionsFrom(start + 10);
                Globals.VreeActivationHeight = 1;
                var effective = stall + 1;
                var (filler, culprit) = (Signers[2], Signers[1]);
                var (epoch, prev) = Electorate(effective);
                for (var rung = 0; rung < cap + 8; rung++)
                    VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, rung, effective), filler));
                Assert.Equal(cap, EvidenceWatcher.ElectionTextsHeldForTests());

                VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 1, effective), culprit));
                VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 1, effective + 1), culprit));
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, Epoch1, 1), pair.Key);
                var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], Newtonsoft.Json.Linq.JObject.Parse(pair.Evidence)));
                Assert.True(ok, why);

                // A rung above every one the filler kept is kept too, and pairs.
                var other = Signers[3];
                VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, cap + 20, effective), other));
                VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, cap + 20, effective + 1), other));
                Assert.Equal(2, EvidenceWatcher.HeldPairs().Count);
                Assert.Equal(cap, EvidenceWatcher.ElectionTextsHeldForTests());
                Assert.Equal(cap - 2, ElectionTextsOf(filler));
            }
            finally
            {
                EvidenceWatcher.MaxElectionTextsForTests = null;
                Globals.VreeActivationHeight = priorVree;
            }
        }

        /// <summary>
        /// The same over several epochs, each a stall at its own block (each block dated two hours after its parent): one
        /// elector's records for 40 rungs in every epoch fill the store, and past that are not kept (it never pushes out its
        /// own), so the first epoch's are what it holds. No other elector's text is kept out in any epoch, and each second text pairs.
        /// </summary>
        [Fact]
        public async Task OneElectorsRecordsForManyRungsInManyEpochs_KeepNoOtherElectorsTextOut()
        {
            const int cap = 32, epochs = 4;
            EvidenceWatcher.MaxElectionTextsForTests = cap;
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Enumerable.Repeat(StoodSeconds, epochs + 1)).Concat(Ordinary(1)));
                EvidenceWatcher.ForgetForTests();
                var firstStall = Tip - 2 - epochs;
                ElectionsFrom(start + 10);
                Globals.VreeActivationHeight = 1;
                var (filler, culprit, other) = (Signers[2], Signers[1], Signers[3]);
                var elections = Enumerable.Range(0, epochs).Select(i =>
                {
                    var effective = firstStall + 1 + i;
                    var hash = Hash(700 + i);
                    var epoch = VreeElection.EpochOnChainUncached(Election(effective, hash, 0, "xC1", "xC2", "xC3"));
                    Assert.NotNull(epoch);
                    Assert.Null(VreeElection.NeverOpenedRefusal(Election(effective, hash, cap + 8, "xC1", "xC2", "xC3")));
                    return (Effective: effective, Hash: hash, Epoch: epoch!, Prev: MembershipChain.ChainBefore(effective)!.Last());
                }).ToList();

                foreach (var e in elections)
                    for (var rung = 0; rung < cap + 8; rung++)
                        VreeElection.ContentRefusal(e.Epoch, e.Prev, SignedBy(e.Epoch.Build(e.Prev, rung, e.Effective), filler));
                var kept = ElectionTexts(filler);
                Assert.Equal(cap, kept.Count);
                Assert.All(kept, x => Assert.Equal(elections.First().Effective, x.EffectiveFromHeight));

                // The culprit's two texts for rung 1, in the first epoch and in the last: each pairs, and the check takes it.
                foreach (var e in new[] { elections.First(), elections.Last() })
                {
                    VreeElection.ContentRefusal(e.Epoch, e.Prev, SignedBy(e.Epoch.Build(e.Prev, 1, e.Effective), culprit));
                    VreeElection.ContentRefusal(e.Epoch, e.Prev, SignedBy(e.Epoch.Build(e.Prev, 1, e.Effective + 1), culprit));
                    var key = SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, e.Hash, 1);
                    var pair = Assert.Single(EvidenceWatcher.HeldPairs(), p => p.Key == key);
                    var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], JObject.Parse(pair.Evidence)));
                    Assert.True(ok, why);
                }
                Assert.Equal(2, EvidenceWatcher.HeldPairs().Count);

                // Another elector's text of a rung above every one kept, in an epoch the filler holds nothing of, pairs.
                var middle = elections[1];
                VreeElection.ContentRefusal(middle.Epoch, middle.Prev, SignedBy(middle.Epoch.Build(middle.Prev, cap, middle.Effective), other));
                VreeElection.ContentRefusal(middle.Epoch, middle.Prev, SignedBy(middle.Epoch.Build(middle.Prev, cap, middle.Effective + 1), other));
                Assert.Equal(3, EvidenceWatcher.HeldPairs().Count);
                Assert.Equal(cap, EvidenceWatcher.ElectionTextsHeldForTests());
            }
            finally
            {
                EvidenceWatcher.MaxElectionTextsForTests = null;
                Globals.VreeActivationHeight = priorVree;
            }
        }

        /// <summary>
        /// A block whose certificate carries entries of other addresses, and an unsigned and a forged one under a member's
        /// address, ahead of its members' entries: a member's text that conflicts with the one the store holds still makes the
        /// pair, and the forged text is not kept.
        /// </summary>
        [Fact]
        public async Task EntriesOfOthersAheadOfTheMembers_DoNotHideAMembersConflictingText()
        {
            await StartTheChain(3);
            await Advance(2);
            EvidenceWatcher.ForgetForTests();
            var j = _members[0];
            var h = Tip + 1;
            Assert.True(ConsensusAttestationStore.TryAdd(h, j.Address, Hash(9), Att(j, Text(h, 9, 1_000)), out _));

            var block = Next();
            var junk = Enumerable.Range(0, ConsensusAttestationStore.MaxPerHeight)
                .Select(i => Signers[i % Signers.Count])
                .Select((v, i) => new CasterAttestation { CasterAddress = i < Signers.Count ? v.Address : $"xNotAMember{i}", Text = Text(h, 300 + i, 1_000), Signature = "junk", Timestamp = TimeUtil.GetTime() });
            // And an unsigned and a forged entry under the member's own address ahead of its real one.
            var unsigned = new CasterAttestation { CasterAddress = j.Address, Text = Text(h, 400, 1_000), Signature = "", Timestamp = TimeUtil.GetTime() };
            var forged = new CasterAttestation
            {
                CasterAddress = j.Address, Text = Text(h, 401, 1_000), Timestamp = TimeUtil.GetTime(),
                Signature = SignatureService.CreateSignature(Text(h, 402, 1_000), j.Key, j.Pub),   // j's signature over another text
            };
            block.ConsensusCertificate!.Attestations = junk.Append(unsigned).Append(forged).Concat(block.ConsensusCertificate.Attestations).ToList();
            Assert.True(await Take(block));
            Assert.Equal(Key(j, h), Assert.Single(PairsOf(j)).Key);
            Assert.Equal(2, KeptTexts(h, j.Address));   // the store's text and the certificate's real one
            foreach (var kept in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(h)! })
            {
                var votes = kept.ConsensusCertificate!.Attestations;
                Assert.True(votes.Count < block.ConsensusCertificate.Attestations.Count);
                Assert.Equal(votes.Count, votes.Select(a => a.CasterAddress).Distinct().Count());
            }
        }
    }
}
