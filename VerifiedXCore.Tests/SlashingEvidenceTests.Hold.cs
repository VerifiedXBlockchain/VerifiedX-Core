using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight a member's roles end at its bond's exit height (slashing design 7.2): from the block after it its
    /// attestations count for nothing while the quorum stays the record's, the release proof reads it as uncountable, no
    /// membership record seats it until it bonds again, and an attestation it signed above that height is no offence; one
    /// signed at or below it is, and burns the stake the hold still keeps. Below the gate an exit changes none of it. Driven
    /// through ValidateBlock, VerifyTX and CasterMembershipStore.ValidateSuccessor, for committees of three to five.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static void ExitedAt(V v, long exitHeight) =>
            Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = exitHeight });

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task AnExitedMembersAttestations_CountForNothingFromTheGate_TheBlockAfterItsExit_AndTheQuorumStays(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            var others = _members.Take(size - 1).ToList();
            var need = ConsensusQuorum.Required(size);
            var withCulprit = new[] { culprit }.Concat(others.Take(need - 1)).ToList();
            ExitedAt(culprit, Tip);                 // recorded by the tip's block
            Globals.SlashBurnHeight = Tip + 2;

            // Below the gate an exited member counts as before.
            Assert.True(await Take(NextBy(withCulprit, null)));
            // From the gate it counts for nothing, and the quorum stays the record's.
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(withCulprit, null)));
            Assert.Contains(CertStep, StepsSince(since));
            Assert.True(await Take(NextBy(others.Take(need), null)));

            // A member whose exit is recorded by the next block is still a member of this one.
            var leaving = others[0];
            ExitedAt(leaving, Tip + 1);
            var probe = NextBy(others, null);
            using (ConsensusCertificateVerifier.JudgingFromV2(probe))
            {
                var attestors = ConsensusCertificateVerifier.AttestorSetFor(probe);
                Assert.DoesNotContain(culprit.Address, attestors);
                Assert.Equal(others.Select(o => o.Address).OrderBy(a => a, StringComparer.Ordinal), attestors.OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(need, ConsensusCertificateVerifier.RequiredAttestationsFor(probe));
                var judges = ReleaseProof.JudgesFor(probe, Committee)!;
                Assert.Equal(size, judges.Record.Count);
                Assert.Equal(1, judges.Uncountable);
                Assert.DoesNotContain(culprit.Address, judges.Countable);
                Assert.Equal(need, judges.Required);
            }

            // Below the gate the same state is judged as before: every member counts.
            Globals.SlashBurnHeight = long.MaxValue;
            using (ConsensusCertificateVerifier.JudgingFromV2(probe))
            {
                Assert.Contains(culprit.Address, ConsensusCertificateVerifier.AttestorSetFor(probe));
                Assert.Equal(0, ReleaseProof.JudgesFor(probe, Committee)!.Uncountable);
            }
        }

        /// <summary>An exit as the validator's exit route sends it.</summary>
        private static Transaction ExitTx(V v)
        {
            var tx = new Transaction
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M,
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce, TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = v.Address }),
            };
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        /// <summary>
        /// The exit mined for real: admitted by VerifyTX, carried by a block that ValidateBlock judges and applies (UpdateTreis
        /// writes the bond's exit height, the mined height where the seats are off), whose own certificate still counts the
        /// leaver. From the next block its attestation counts for nothing while the quorum stays the record's.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task AnExitMinedThroughTheBlock_EndsTheLeaversCountFromTheNextBlocksCertificate(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var priorBondHeight = Globals.ValidatorBondHeight;
            try
            {
                // The bonds' rules run here (the seeding already done, so no block seeds them again).
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = "#seeded", BondedAtHeight = 1, FundedSinceHeight = 1 });
                Globals.ValidatorBondHeight = 1;
                Globals.SlashBurnHeight = Tip + 1;
                var leaver = _members[^1];
                var others = _members.Take(size - 1).ToList();
                var need = ConsensusQuorum.Required(size);
                var withLeaver = new[] { leaver }.Concat(others.Take(need - 1)).ToList();

                var exit = ExitTx(leaver);
                var (admitted, why) = await TransactionValidatorService.VerifyTX(exit);
                Assert.True(admitted, why);
                Assert.True(await Take(NextBy(withLeaver, null, exit)));     // its own block still counts it
                var exitedAt = Tip;
                Assert.Equal(exitedAt, ValidatorBond.Row(leaver.Address)!.ExitHeight);
                Assert.Equal(exitedAt + ValidatorBond.ExitRoleDelayBlocks, ValidatorBond.Row(leaver.Address)!.ExitHeight);
                Assert.Equal(exitedAt + ValidatorBond.HoldBlocks, ValidatorBond.UnlockHeight(ValidatorBond.Row(leaver.Address)!));

                var since = DateTime.UtcNow.AddSeconds(-1);
                Assert.False(await Take(NextBy(withLeaver, null)));
                Assert.Contains(CertStep, StepsSince(since));
                Assert.True(await Take(NextBy(others.Take(need), null)));
                Assert.Contains(leaver.Address, CasterSeatService.Departed(CasterMembershipStore.GetForHeight(Tip + 1)!));
            }
            finally { Globals.ValidatorBondHeight = priorBondHeight; }
        }

        /// <summary>
        /// Where the seats are off, from the gate a heartbeat in the exit's wait is refused at admission and in a block: a mined
        /// exit ends the leaver's roles for good. From the next block its attestation counts for nothing, the seat proposer
        /// reads it departed, the bridge leaves it out of the counting committee and an election out of its signers. Evidence of
        /// an offence below its exit still burns the stake the hold keeps. Below the gate the heartbeat is admitted, as before.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task AHeartbeatInTheExitWait_IsRefusedFromTheGate_SoTheLeaverStaysDepartedAndItsStakeBurns(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var priorBondHeight = Globals.ValidatorBondHeight;
            try
            {
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = "#seeded", BondedAtHeight = 1, FundedSinceHeight = 1 });
                Globals.ValidatorBondHeight = 1;
                var gate = Tip;                     // the block before the exit's: an act there burns
                Globals.SlashBurnHeight = gate;
                var leaver = _members[^1];
                var others = _members.Take(size - 1).ToList();
                var need = ConsensusQuorum.Required(size);
                var withLeaver = new[] { leaver }.Concat(others.Take(need - 1)).ToList();
                SetBalance(leaver, 6_000M);

                var exit = ExitTx(leaver);
                var (admitted, why) = await TransactionValidatorService.VerifyTX(exit);
                Assert.True(admitted, why);
                Assert.True(await Take(NextBy(withLeaver, null, exit)));
                var exitedAt = Tip;

                // Below the gate the heartbeat is admitted, as before.
                Globals.SlashBurnHeight = long.MaxValue;
                var (belowOk, belowWhy) = await TransactionValidatorService.VerifyTX(Heartbeat(leaver));
                Assert.True(belowOk, belowWhy);
                Globals.SlashBurnHeight = gate;

                // From the gate it is refused at admission, and no block carries it.
                var heartbeat = Heartbeat(leaver);
                var (heartbeatOk, heartbeatWhy) = await TransactionValidatorService.VerifyTX(heartbeat);
                Assert.False(heartbeatOk);
                Assert.Contains($"exited at block {exitedAt}: an exit cannot be withdrawn", heartbeatWhy);
                Assert.False(await Take(NextBy(others.Take(need), null, heartbeat)));
                Assert.Equal(exitedAt, ValidatorBond.Row(leaver.Address)!.ExitHeight);

                // The next block still reads it departed.
                Assert.False(await Take(NextBy(withLeaver, null)));
                Assert.True(await Take(NextBy(others.Take(need), null)));
                var at = Tip + 1;
                Assert.Contains(leaver.Address, CasterSeatService.Departed(CasterMembershipStore.GetForHeight(at)!));
                Assert.Contains(leaver.Address, BridgeCasterConsensus.GetCommitteeForHeight(at));
                Assert.DoesNotContain(leaver.Address, BridgeCasterConsensus.CountingCommitteeForHeight(at));
                var epoch = new VreeElection.ElectionEpoch
                {
                    Electors = _members.ToDictionary(m => m.Address, m => new VBTCValidator { ValidatorAddress = m.Address }, StringComparer.Ordinal),
                };
                var signers = VreeElection.SignersCounted(epoch, at);
                Assert.DoesNotContain(leaver.Address, signers);
                Assert.Equal(size - 1, signers.Count);

                // An offence below its exit still burns the stake the hold keeps.
                var burn = Sent(Signers[0], Pair(leaver, Text(exitedAt - 1, 1, 1_000), Text(exitedAt - 1, 2, 1_001)));
                var (burnOk, burnWhy) = await TransactionValidatorService.VerifyTX(burn);
                Assert.True(burnOk, burnWhy);
                Assert.True(await Take(NextBy(others.Take(need), null, burn)));
                Assert.Equal(5_000M, SlashingEvidence.Row(Key(leaver, exitedAt - 1))!.Burned);
                Assert.Equal(1_000M, Balance(leaver));
                Assert.Equal(Tip, ValidatorBond.Row(leaver.Address)!.SlashedAtHeight);
            }
            finally { Globals.ValidatorBondHeight = priorBondHeight; }
        }

        /// <summary>
        /// Exits and slashes together: one slashed and one exited of five leave three of three; a third gone leaves nothing that
        /// can certify, a release needs no witness, and the election's survey finds the committee unreachable while all answer.
        /// </summary>
        [Fact]
        public async Task OneSlashedAndTwoExitedOfFive_NothingCertifies_AndTheSurveyFindsTheCommitteeUnreachable()
        {
            await StartTheChain(5);
            await Advance(3);
            var (c0, c1, c2, c3, c4) = (_members[0], _members[1], _members[2], _members[3], _members[4]);
            Globals.SlashBurnHeight = Tip;
            Assert.True(await Take(NextBy(new[] { c0, c1, c2 }, null, Offence(Signers[0], c4, Tip))));
            ExitedAt(c3, Tip);
            Assert.False(await Take(NextBy(new[] { c0, c1, c3 }, null)));
            Assert.True(await Take(NextBy(new[] { c0, c1, c2 }, null)));
            ExitedAt(c2, Tip);
            Assert.False(await Take(NextBy(_members, null)));

            var probe = NextBy(_members, null);
            using (ConsensusCertificateVerifier.JudgingFromV2(probe))
            {
                var judges = ReleaseProof.JudgesFor(probe, Committee)!;
                Assert.Equal(3, judges.Uncountable);
                Assert.True(ReleaseProof.CheckEntry(ConsensusMessageFormatter.ChainIdAt(probe.Height), probe.Height, c0.Address,
                    new GaveUpEntry(Hash(9), 1_000), Array.Empty<AttestationWitness>(), judges));
            }
            var record = CasterMembershipStore.GetForHeight(Tip + 1)!;
            var known = record.Casters.Select((c, i) => new NetworkStallSurvey.Node { Ip = $"10.1.0.{i + 1}", Address = c.Address, IsCommittee = true }).ToList();
            var replies = known.Select(k => new NetworkStallSurvey.Reply { Ip = k.Ip, Height = Tip, TipHash = Globals.LastBlock.Hash, Casting = true }).ToList();
            Assert.True(VreeService.CommitteeUnreachableAt(record, known, replies, Tip));
        }

        /// <summary>
        /// No record seats an address whose exit was recorded before it takes effect; once the address has bonded again (after
        /// its hold), a record seats it like any other. Judged in the block that carries the run.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task NoRecordSeatsAnExitedAddress_UntilItBondsAgain(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            var others = _members.Take(size - 1).ToList();
            var need = size / 2 + 1;
            Globals.SlashBurnHeight = Tip;
            var exitAt = Tip;
            ExitedAt(culprit, exitAt);

            var demotion = Record(_anchor.RecordSeq + 1, Tip + 1, _anchor.RecordHash, others, "Demotion", culprit.Address);
            Signed(demotion, others.Take(need));
            Assert.True(await Take(NextBy(others, new List<CasterMembershipRecord> { demotion })));

            var promotion = Record(demotion.RecordSeq + 1, Tip + 1, demotion.RecordHash, _members, "Promotion", culprit.Address);
            Signed(promotion, others.Take(others.Count / 2 + 1));
            Assert.False(CasterMembershipStore.ValidateSuccessor(demotion, promotion, out var why, atHeight: Tip));
            Assert.Contains($"exited before block {Tip + 1}", why);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(others, new List<CasterMembershipRecord> { promotion })));
            Assert.Contains(RunStep, StepsSince(since));

            // Below the gate the exit is not read.
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.True(CasterMembershipStore.ValidateSuccessor(demotion, promotion, out var belowWhy, atHeight: Tip), belowWhy);
            Globals.SlashBurnHeight = exitAt;

            // Bonded again by the block before the record: seated like any other.
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = Tip,
                ClosedSpans = new() { new BondSpan { BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = exitAt } } });
            Assert.True(CasterMembershipStore.ValidateSuccessor(demotion, promotion, out var againWhy, atHeight: Tip), againWhy);
        }

        /// <summary>
        /// From the gate an attestation signed above the signer's exit height is no offence (nothing it signs there counts); one
        /// signed at it is, and the hold keeps the stake for the burn. Below the gate an act after the exit counted, and is evidence.
        /// </summary>
        [Fact]
        public async Task AnAttestationAboveTheSignersExitHeight_IsNoOffence_AndOneAtItBurnsTheStake()
        {
            await StartTheChain(3);
            await Advance(4);
            var culprit = _members[^1];
            SetBalance(culprit, 6_000M);
            var exitAt = Tip - 2;
            ExitedAt(culprit, exitAt);
            Newtonsoft.Json.Linq.JObject Offending(long h) => Pair(culprit, Text(h, 1, 1_000), Text(h, 2, 1_001));

            // Below the gate: taken (recorded only).
            Assert.Null(await Refusal(Offending(exitAt + 1)));
            Globals.SlashBurnHeight = exitAt + 2;
            Assert.Null(await Refusal(Offending(exitAt + 1)));                    // an act below the gate counted

            // From the gate, read at the message's height.
            Globals.SlashBurnHeight = exitAt;
            Assert.Contains($"exited at block {exitAt}", await Refusal(Offending(exitAt + 1)));
            Assert.Contains($"exited at block {exitAt}", await Refusal(Offending(Tip)));
            var burn = Sent(Signers[0], Offending(exitAt));
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(burn);
            Assert.True(admitted, admittedWhy);
            Assert.True(await Take(Next(burn)));
            Assert.Equal(5_000M, SlashingEvidence.Row(Key(culprit, exitAt))!.Burned);
            Assert.Equal(1_000M, Balance(culprit));
            Assert.Equal(Tip, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
        }
    }
}
