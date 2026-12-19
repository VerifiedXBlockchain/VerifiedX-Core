using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
    /// (or, for an attestation, exited before it signed) are neither kept nor sent, and dropped once the slash is deeper than
    /// a reorg reaches; a tick tries further due pairs when the check refuses one for now, pairs never refused first; a full
    /// election store keeps the lowest rungs; a block's attestors' certificate entries are read before anyone else's.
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
        /// them; a new conflict of the slashed signer is not kept; once the slash is deeper than a reorg reaches its pairs are
        /// dropped, the other signer's kept.
        /// </summary>
        [Fact]
        public async Task PairsOfASlashedSigner_NeitherHoldTheSendSlot_NorAreKept_AndGoOnceTheSlashIsSettled()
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

            // Kept while a reorg could still undo the slash; dropped once it is deeper.
            var slashedAt = ValidatorBond.Row(slashed.Address)!.SlashedAtHeight!.Value;
            await Advance((int)(slashedAt + ForkChoiceUtility.MAX_REORG_DEPTH - 1 - Tip));
            await EvidenceWatcher.TickAsync(DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(3, PairsOf(slashed).Count);
            await Advance(1);
            await EvidenceWatcher.TickAsync(DateTime.UtcNow.AddMinutes(2));
            Assert.Empty(PairsOf(slashed));
            Assert.Single(PairsOf(honest));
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
        /// Older pairs the check refuses for now (here the signer's bond is gone) do not keep a valid one back: the tick tries
        /// the next due pair, up to its limit, and pairs never refused go before those refused before.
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
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(gone.Address);

            // One tick tries its limit of them, every one refused for now and kept.
            var start = DateTime.UtcNow;
            Assert.Null(await EvidenceWatcher.TickAsync(start));
            Assert.Equal(EvidenceWatcher.MaxTriedPerTick, PairsOf(gone).Count(p => p.LastRefusal?.Contains("no validator bond") == true));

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
        /// A full election store keeps the lowest rungs: one elector's records for many rungs keep out no other elector's text
        /// of a lower rung, whose second text still pairs; a text of a rung as high as the highest kept is not kept.
        /// </summary>
        [Fact]
        public async Task OneElectorsRecordsForManyRungs_KeepNoOtherElectorsLowerRungOut()
        {
            const int cap = 32;
            EvidenceWatcher.MaxElectionTextsForTests = cap;
            try
            {
                await StartTheChain(3);
                await Advance(12);
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 2;
                ElectionsFrom(stall);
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
                Assert.Equal(cap, EvidenceWatcher.ElectionTextsHeldForTests());

                // The highest rung kept is now cap - 2: a text of that rung or above is not kept.
                var other = Signers[3];
                VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, cap - 2, effective), other));
                VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, cap - 2, effective + 1), other));
                Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(cap, EvidenceWatcher.ElectionTextsHeldForTests());
            }
            finally
            {
                EvidenceWatcher.MaxElectionTextsForTests = null;
            }
        }

        /// <summary>
        /// A block whose certificate carries entries of other addresses, and an unsigned one under a member's address, ahead of
        /// its members' entries: a member's text that conflicts with the one the store holds still makes the pair.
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
            // And an unsigned entry under the member's own address, which the count passes over, ahead of its real one.
            var unsigned = new CasterAttestation { CasterAddress = j.Address, Text = Text(h, 400, 1_000), Signature = "", Timestamp = TimeUtil.GetTime() };
            block.ConsensusCertificate!.Attestations = junk.Append(unsigned).Concat(block.ConsensusCertificate.Attestations).ToList();
            Assert.True(await Take(block));
            Assert.Equal(Key(j, h), Assert.Single(PairsOf(j)).Key);
        }
    }
}
