using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight, recorded evidence of an attestation offence at or above that height burns min(balance, the
    /// stake) from the signer, with nothing credited, and slashes its bond for good (ElectionSlashBurnHeight for election
    /// offences). The slashed address holds no bond, registers and sends heartbeats no more, and evidence against it is
    /// refused. From the block after the slash its attestations count for nothing while the quorum stays the record's, and the
    /// release proof reads it as uncountable; no membership record seats it and its signature counts toward no record's
    /// majority. A burn's writes land whole or not at all, a rollback across it restores the balance and clears the slash,
    /// and blocks below the gate are judged as before. Driven through VerifyTX, ValidateBlock and UpdateTreis and
    /// BlockRollbackUtility, for committees of three to five.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static void SetBalance(V v, decimal balance)
        {
            var account = StateData.GetSpecificAccountStateTrei(v.Address)!;
            account.Balance = balance;
            Assert.True(StateData.GetAccountStateTrei().UpdateSafe(account));
        }

        private static decimal Balance(V v) => StateData.GetSpecificAccountStateTrei(v.Address)!.Balance;

        /// <summary>
        /// The next block with <paramref name="txs"/> and <paramref name="run"/>, certified by <paramref name="by"/> in the V2
        /// text naming the committee its verifier reads for it.
        /// </summary>
        private VfxBlock NextBy(IEnumerable<V> by, List<CasterMembershipRecord>? run, params Transaction[] txs)
        {
            var block = NextBlock(null, run, txs);
            if (block.Timestamp <= Globals.LastBlock.Timestamp)
            {
                block.Timestamp = Globals.LastBlock.Timestamp + 1;
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            }
            var committee = ConsensusCertificateVerifier.TargetFor(block).Expected?.Committee ?? Committee;
            var text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(block.Height), block.Height, block.Hash, block.Validator,
                block.PrevHash, block.Timestamp, committee, new List<GaveUpEntry>(), SlashDigest.ForBlock(block)!));
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = by.Select(m => new CasterAttestation
                {
                    CasterAddress = m.Address, Timestamp = TimeUtil.GetTime(), Text = text, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub),
                }).ToList(),
            };
            return block;
        }

        /// <summary>Evidence against <paramref name="culprit"/> at <paramref name="h"/>, sent by <paramref name="from"/>.</summary>
        private Transaction Offence(V from, V culprit, long h) => Sent(from, Pair(culprit, Text(h, 1, 1_000), Text(h, 2, 1_001)));

        /// <summary>A heartbeat as the validator's heartbeat service builds it.</summary>
        private static Transaction Heartbeat(V v)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M,
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce, TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                Data = JsonConvert.SerializeObject(new
                {
                    ValidatorAddress = v.Address, IPAddress = "52.1.2.3", FrostPublicKey = v.Pub, BaseAddress = (string?)null,
                    ReactivationBlockHeight = Globals.LastBlock.Height, PreviousIPAddress = "", IsS3C = false,
                    Signature = SignatureService.CreateSignature(v.Address, v.Key, v.Pub),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task FromTheBurnHeight_AnOffenceBurnsTheStakeAndEjects_AndAnActBelowItIsOnlyRecorded(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 7_500M);
            var gate = Tip;
            Globals.SlashBurnHeight = gate;

            // An act below the gate, carried above it, is only recorded: nothing burned, the bond as it was.
            Assert.True(await Take(Next(Offence(Signers[0], culprit, gate - 1))));
            Assert.Equal(0M, SlashingEvidence.Row(Key(culprit, gate - 1))!.Burned);
            Assert.Null(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
            Assert.Equal(7_500M, Balance(culprit));
            Assert.True(ValidatorBond.Holds(ValidatorBond.Row(culprit.Address), Tip + 1));
            Assert.False(SlashingEvidence.AlreadySlashed(culprit.Address, Tip + 1));
            var (beforeOk, beforeWhy) = await TransactionValidatorService.VerifyTX(Heartbeat(culprit));
            Assert.DoesNotContain("slashed", beforeWhy ?? "");

            // An act at the gate: the stake is burned, nothing credited, and the bond is slashed at the carrying block.
            var burn = Offence(Signers[1], culprit, gate);
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(burn);
            Assert.True(admitted, admittedWhy);
            Assert.True(await Take(Next(burn)));
            var row = SlashingEvidence.Row(Key(culprit, gate))!;
            Assert.Equal(5_000M, row.Burned);
            Assert.Equal(Tip, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
            Assert.Equal(2_500M, Balance(culprit));
            Assert.Equal(5_000M, StateData.GetSpecificAccountStateTrei(Signers[1].Address)!.Balance);   // the sender is paid nothing
            Assert.True(SlashingEvidence.AlreadySlashed(culprit.Address, Tip + 1));

            // The bond holds nothing now: what is left is the address's to send.
            Assert.False(ValidatorBond.Holds(ValidatorBond.Row(culprit.Address), Tip + 1));
            Assert.True(ValidatorBond.Holds(ValidatorBond.Row(culprit.Address), Tip));          // as the slash block was judged

            // Evidence against a slashed address is refused, at admission and in a block, for any offence.
            var again = Offence(Signers[2], culprit, gate - 2);
            Assert.Contains("already slashed", (await TransactionValidatorService.VerifyTX(again)).Item2);
            Assert.False(await Take(Next(again)));

            // It never registers or sends a heartbeat again.
            Assert.Contains("slashed", ValidatorBond.SlashedRefusal(culprit.Address, Tip + 1));
            var (afterOk, afterWhy) = await TransactionValidatorService.VerifyTX(Heartbeat(culprit));
            Assert.False(afterOk);
            Assert.Contains("slashed", afterWhy);
            Assert.Null(ValidatorBond.SlashedRefusal(_members[0].Address, Tip + 1));
        }

        /// <summary>
        /// The rows a burn writes are the ones ValidatorBond.FundedBefore reads: a burned validator holds the validator balance
        /// as its block's parent left it (what a re-key or vault creation in that block is judged against at validation and at
        /// apply), and from the next block it does not. Below the gate the balance is read as it is.
        /// </summary>
        [Fact]
        public async Task ABurnedValidator_IsFundedAsItsBlocksParentLeftIt()
        {
            await StartTheChain(4);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 7_500M);
            var gate = Tip;
            Globals.SlashBurnHeight = gate;
            var asValidator = new[] { new VerifiedXCore.Bitcoin.Models.VBTCValidator { ValidatorAddress = culprit.Address } };
            Assert.Single(ValidatorBond.FundedBefore(asValidator, Tip + 1));

            Assert.True(await Take(Next(Offence(Signers[1], culprit, gate))));
            Assert.Equal(5_000M, SlashingEvidence.BurnedInBlock(culprit.Address, Tip));
            Assert.Equal(2_500M, Balance(culprit));
            Assert.Empty(VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.FundedOnly(asValidator));
            Assert.Single(ValidatorBond.FundedBefore(asValidator, Tip));                 // the burn's own block, as its parent left it
            Assert.Empty(ValidatorBond.FundedBefore(asValidator, Tip + 1));              // the next block
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Empty(ValidatorBond.FundedBefore(asValidator, Tip));                  // below the gate: the balance now
        }

        /// <summary>The gate is read from each offence's own message height and kind: an election offence burns only from its own gate.</summary>
        [Fact]
        public void WhetherAnOffenceBurns_IsReadFromItsMessageHeightAndKind()
        {
            Globals.SlashBurnHeight = 1_000;
            Globals.ElectionSlashBurnHeight = 2_000;
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.AttestationKind, 999));
            Assert.True(SlashingEvidence.Burns(SlashingEvidence.AttestationKind, 1_000));
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.ElectionKind, 1_000));
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.ElectionKind, 1_999));
            Assert.True(SlashingEvidence.Burns(SlashingEvidence.ElectionKind, 2_000));
            Assert.False(SlashingEvidence.Burns("Other", 5_000));
            Globals.SlashBurnHeight = long.MaxValue;
            Globals.ElectionSlashBurnHeight = long.MaxValue;
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.AttestationKind, long.MaxValue - 1));
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.ElectionKind, long.MaxValue - 1));
        }

        /// <summary>Sixteen recorded offences never shield a burn: the cap bounds only rows that burn nothing.</summary>
        [Fact]
        public async Task TheCap_NeverShieldsABurn()
        {
            await StartTheChain(3);
            await Advance(18);
            var culprit = _members[^1];
            SetBalance(culprit, 5_000M);
            var gate = Tip;
            Globals.SlashBurnHeight = gate;
            var recorded = Enumerable.Range(1, SlashingEvidence.MaxRowsPerSigner)
                .Select(i => SentAt(Signers[0], Pair(culprit, Text(gate - i, 1, 1_000), Text(gate - i, 2, 1_001)), i - 1)).ToArray();
            Assert.True(await Take(Next(recorded)));
            Assert.Equal(SlashingEvidence.MaxRowsPerSigner, SlashingEvidence.RowsFor(culprit.Address).Count);
            Assert.All(SlashingEvidence.RowsFor(culprit.Address), r => Assert.Equal(0M, r.Burned));

            Assert.True(await Take(Next(Offence(Signers[1], culprit, gate))));
            Assert.Equal(5_000M, SlashingEvidence.Row(Key(culprit, gate))!.Burned);
            Assert.Equal(0M, Balance(culprit));
            Assert.NotNull(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
        }

        /// <summary>Two burning offences by one signer in one block burn once: the second is a no-op, and the block is valid.</summary>
        [Fact]
        public async Task TwoBurningOffencesInOneBlock_BurnOnce()
        {
            await StartTheChain(4);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 12_000M);
            Globals.SlashBurnHeight = Tip - 1;
            var first = Offence(Signers[0], culprit, Tip - 1);
            var second = Offence(Signers[1], culprit, Tip);
            Assert.True(await Take(Next(first, second)));
            Assert.Equal(5_000M, SlashingEvidence.Row(Key(culprit, Tip - 2))!.Burned);
            Assert.Null(SlashingEvidence.Row(Key(culprit, Tip - 1)));
            Assert.Equal(7_000M, Balance(culprit));
            Assert.Equal(Tip, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
        }

        /// <summary>
        /// A bond that no longer held its stake at the carrying block is ejected with nothing burned. The hold leaves no such
        /// bond for an act that counted (an act after the exit is no offence, and one at or before it is carried inside the
        /// hold), so the row here is one the chain never writes: a span that held at the act, and no bond at the carrying block.
        /// </summary>
        [Fact]
        public async Task ABondPastItsExitWait_IsEjectedWithNothingBurned()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 6_000M);
            Globals.SlashBurnHeight = Tip;
            var h = Tip;
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, Released = true,
                ClosedSpans = new() { new BondSpan { BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = h } } });
            Assert.True(ValidatorBond.HeldAt(ValidatorBond.Row(culprit.Address), h));
            Assert.False(ValidatorBond.Holds(ValidatorBond.Row(culprit.Address), h + 1));
            Assert.True(await Take(Next(Offence(Signers[0], culprit, h))));
            Assert.Equal(0M, SlashingEvidence.Row(Key(culprit, h))!.Burned);
            Assert.Equal(6_000M, Balance(culprit));
            Assert.Equal(Tip, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
        }

        /// <summary>
        /// The burn's writes land whole or not at all: a debit that fails, or a slash write that fails, leaves no row, no slash
        /// and the balance untouched, and flags the node; the block applied again burns once.
        /// </summary>
        [Fact]
        public async Task AFailedDebitOrSlashWrite_LeavesNothing_AndFlagsTheNode()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 5_000M);
            Globals.SlashBurnHeight = Tip;
            var evidence = Offence(Signers[0], culprit, Tip);
            try
            {
                SlashingEvidence.BurnDebitForTests = _ => false;
                Assert.False(await StateData.UpdateTreis(Next(evidence)));
                Assert.True(StateData.LastApplyHadNodeLocalFault);
                Assert.Empty(SlashingEvidence.AllRows());
                Assert.Null(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
                Assert.Equal(5_000M, Balance(culprit));
                Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
                Assert.Empty(SlashingEvidence.AllRows());

                SlashingEvidence.BurnDebitForTests = null;
                SlashingEvidence.AfterEachWriteForTests = i => { if (i == 1) throw new IOException("injected slash write"); };
                Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
                Assert.Empty(SlashingEvidence.AllRows());
                Assert.Null(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
                Assert.Equal(5_000M, Balance(culprit));
            }
            finally
            {
                SlashingEvidence.BurnDebitForTests = null;
                SlashingEvidence.AfterEachWriteForTests = null;
            }

            Assert.Equal(SlashingEvidence.ApplyOutcome.Recorded, SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
            Assert.Equal(SlashingEvidence.ApplyOutcome.NoOp, SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
            Assert.Equal(0M, Balance(culprit));
            Assert.Equal(5_000M, Assert.Single(SlashingEvidence.AllRows()).Burned);
        }

        /// <summary>
        /// A rollback across a burn is not done in place: it goes to a snapshot restore, which puts the burned amount back and
        /// clears the slash with the row. The block taken again burns the same.
        /// </summary>
        [Fact]
        public async Task ARollbackAcrossABurn_CreditsItBackAndClearsTheSlash_AndTheReplayBurnsTheSame()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 8_000M);
            Globals.SlashBurnHeight = Tip;
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);

            var carrying = Next(Offence(Signers[0], culprit, Tip));
            Assert.True(await Take(carrying));
            var burnedAt = Tip;
            Assert.Equal(3_000M, Balance(culprit));
            var recorded = Image();
            Assert.NotNull(SlashingEvidence.WhyNotUndoableAbove(slot));
            Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(new[] { carrying }, slot));

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(slot, Tip);
            Assert.Equal(8_000M, Balance(culprit));
            Assert.Null(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
            Assert.Empty(SlashingEvidence.AllRows());
            Assert.True(ValidatorBond.Holds(ValidatorBond.Row(culprit.Address), Tip + 1));

            Assert.True(await Take(carrying));
            Assert.Equal(recorded, Image());
            Assert.Equal(3_000M, Balance(culprit));
            Assert.Equal(burnedAt, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
        }

        /// <summary>
        /// From the block after its slash a member's attestations count for nothing and the quorum stays the record's: with one
        /// of five slashed a block needs three of the other four. The block that carries the burn is judged before it, so the
        /// member's attestation counts there. The release proof's judges leave out exactly the slashed member.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task ASlashedMembersAttestations_CountForNothingFromTheNextBlock_AndTheQuorumStays(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            var others = _members.Take(size - 1).ToList();
            var need = ConsensusQuorum.Required(size);
            Globals.SlashBurnHeight = Tip;
            var withCulprit = new[] { culprit }.Concat(others.Take(need - 1)).ToList();

            Assert.True(await Take(NextBy(withCulprit, null, Offence(Signers[0], culprit, Tip))));
            Assert.NotNull(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);

            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(withCulprit, null)));
            Assert.Contains(CertStep, StepsSince(since));
            Assert.True(await Take(NextBy(others.Take(need), null)));

            var probe = NextBy(others, null);
            using (ConsensusCertificateVerifier.JudgingFromV2(probe))
            {
                Assert.DoesNotContain(culprit.Address, ConsensusCertificateVerifier.AttestorSetFor(probe));
                Assert.Equal(others.Select(o => o.Address).OrderBy(a => a, StringComparer.Ordinal), ConsensusCertificateVerifier.AttestorSetFor(probe).OrderBy(a => a, StringComparer.Ordinal));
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

        /// <summary>
        /// Two of five slashed leave three of three; the third slashed leaves nothing that can certify. A release is then
        /// always proven (the slashed members are against every given-up block), and the election's survey finds the
        /// committee unreachable while all five still answer and cast.
        /// </summary>
        [Fact]
        public async Task ThreeOfFiveSlashed_NothingCertifies_AReleaseNeedsNoWitness_AndTheSurveyFindsTheCommitteeUnreachable()
        {
            await StartTheChain(5);
            await Advance(4);
            Globals.SlashBurnHeight = Tip - 2;
            var gate = Tip - 2;
            var (c0, c1, c2, c3, c4) = (_members[0], _members[1], _members[2], _members[3], _members[4]);

            Assert.True(await Take(NextBy(new[] { c0, c1, c2 }, null, Offence(Signers[0], c4, gate))));
            Assert.True(await Take(NextBy(new[] { c0, c1, c2 }, null, Offence(Signers[1], c3, gate))));
            Assert.False(await Take(NextBy(new[] { c0, c1, c3 }, null)));                   // c3's counts no more
            Assert.True(await Take(NextBy(new[] { c0, c1, c2 }, null, Offence(Signers[2], c2, gate))));
            Assert.False(await Take(NextBy(_members, null)));                               // two of five can certify nothing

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
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.False(VreeService.CommitteeUnreachableAt(record, known, replies, Tip));   // below the gate: as before
        }

        /// <summary>
        /// A slashed member's signature counts toward no membership record's majority, which stays that of the whole previous
        /// set, and no record seats a slashed address: judged in the block that carries the run.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task ASlashedMember_SignsForNoRecord_AndNoRecordSeatsIt(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            var others = _members.Take(size - 1).ToList();
            var need = size / 2 + 1;
            Globals.SlashBurnHeight = Tip;
            Assert.True(await Take(NextBy(_members, null, Offence(Signers[0], culprit, Tip))));

            var demotion = Record(_anchor.RecordSeq + 1, Tip + 1, _anchor.RecordHash, others, "Demotion", culprit.Address);
            Signed(demotion, new[] { culprit }.Concat(others.Take(need - 1)));
            Assert.False(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var why, atHeight: Tip));
            Assert.Contains($"signatures {need - 1}/{need}", why);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(others, new List<CasterMembershipRecord> { demotion })));
            Assert.Contains(RunStep, StepsSince(since));

            Signed(demotion, others.Take(need));
            Assert.True(await Take(NextBy(others, new List<CasterMembershipRecord> { demotion })));

            // Seated again by a record its new set signs: refused.
            var promotion = Record(demotion.RecordSeq + 1, Tip + 1, demotion.RecordHash, _members, "Promotion", culprit.Address);
            Signed(promotion, others.Take(others.Count / 2 + 1));
            Assert.False(CasterMembershipStore.ValidateSuccessor(demotion, promotion, out var seatWhy, atHeight: Tip));
            Assert.Contains("slashed before block", seatWhy);
            Assert.False(await Take(NextBy(others, new List<CasterMembershipRecord> { promotion })));

            // Below the gate the same record would be taken.
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.True(CasterMembershipStore.ValidateSuccessor(demotion, promotion, out var belowWhy, atHeight: Tip), belowWhy);
        }

        /// <summary>
        /// A record a block carries after its effective height is judged at that block, not at its effective height: a
        /// promotion effective at E whose newcomer is slashed by the block at E is refused by the block at E + 1 that carries
        /// it (it would govern from there), and taken in the block at E or by a node judging it on its own. A signer slashed
        /// at E likewise counts at E and not at E + 1, while the majority stays the whole previous set's.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        public async Task ARecordCarriedLate_IsJudgedAtTheBlockThatCarriesIt_NotAtItsEffectiveHeight(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            Globals.SlashBurnHeight = Tip;
            var newcomer = Casters[size];
            var need = size / 2 + 1;
            var effective = Tip + 1;
            var promotion = Record(_anchor.RecordSeq + 1, effective, _anchor.RecordHash, _members.Append(newcomer), "Promotion", newcomer.Address);
            Signed(promotion, _members.Take(need));
            Assert.True(await Take(Next()));
            Assert.Equal(effective, Tip);
            Bond(new ValidatorBondRow { Address = newcomer.Address, BondedAtHeight = 1, SlashedAtHeight = effective });   // slashed by the block at E

            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, promotion, out var alone), alone);                          // at E
            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, promotion, out var atE, atHeight: effective - 1), atE);    // carried at E
            Assert.False(CasterMembershipStore.ValidateSuccessor(_anchor, promotion, out var late, atHeight: effective));           // carried at E + 1
            Assert.Contains($"slashed before block {effective + 1}", late);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(_members, new List<CasterMembershipRecord> { promotion })));
            Assert.Contains(RunStep, StepsSince(since));

            // A signer slashed at E: its signature counts when the record is carried at E, and not at E + 1.
            var demotion = Record(_anchor.RecordSeq + 1, effective, _anchor.RecordHash, _members.Take(size - 1), "Demotion", _members[^1].Address);
            Signed(demotion, _members.Take(need));
            Bond(new ValidatorBondRow { Address = _members[0].Address, BondedAtHeight = 1, SlashedAtHeight = effective });
            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var signedAtE, atHeight: effective - 1), signedAtE);
            Assert.False(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var signedLate, atHeight: effective));
            Assert.Contains($"signatures {need - 1}/{need}", signedLate);

            // Below the gate both are taken late.
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, promotion, out var below, atHeight: effective), below);
            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var belowSigned, atHeight: effective), belowSigned);
        }
    }
}
