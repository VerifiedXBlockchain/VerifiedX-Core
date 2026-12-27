using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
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
    /// Finality offences as evidence: from FinalityVoteHeight any account sends, with no fee, two finality votes of one
    /// voter that are a double (two different texts for one target epoch) or a surround (one link strictly inside the
    /// other, in either order). Every node checks them from the two texts and chain state alone: each parses, names this
    /// chain at its target, targets a checkpoint above the gate's, inside the window from its own checkpoint and at or below
    /// the carrying block, outside every pinned range; the voter is one of each link's voters at its target and its bond
    /// held at both targets. One row per offence, digest entries like the other kinds, burned from FinalitySlashBurnHeight.
    /// Driven through VerifyTX at admission and at a block's height, ValidateBlock and UpdateTreis, ProcessTxPool, the raw and
    /// local routes, the watcher and BlockRollbackUtility, with link voter sets of three to 512 seats.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private (long Vote, long Burn, long Enforce, long Epoch, long SeatPop, long SeatEvery, int MaxSeats, long Window)? _priorFinality;
        private List<PinnedCheckpoint>? _priorPins;
        private V _voter = null!;

        /// <summary>Called by Dispose: the finality heights and stores this file changes, put back.</summary>
        private void RestoreFinalityGlobals()
        {
            if (_priorFinality is { } p)
            {
                (Globals.FinalityVoteHeight, Globals.FinalitySlashBurnHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks,
                    Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks) = (p.Vote, p.Burn, p.Enforce, p.Epoch, p.SeatPop, p.SeatEvery);
                ValidatorSeats.MaxSeats = p.MaxSeats;
                Globals.SigningRecordBlocks = p.Window;
            }
            if (_priorPins != null) Globals.PinnedCheckpoints = _priorPins;
            FinalityVotePool.ResetForTests();
            EvidenceWatcher.MaxFinalityVotesForTests = null;
        }

        /// <summary>The first checkpoint's epoch from the gate: final by definition, and the source of every vote here.</summary>
        private static long F => Finality.FirstEpoch;

        private static long At(long epoch) => FinalityVote.HeightOf(epoch);

        /// <summary>
        /// The chain of <see cref="StartTheChain"/>, then finality from the next even block with a checkpoint every two blocks;
        /// the seats are <paramref name="seats"/> addresses, the voter among them, stored at a change point below. The voter
        /// holds a bond from block 1 and 8,000 VFX. The chain is taken to the block after the first checkpoint, which makes it final.
        /// </summary>
        private async Task StartFinality(int seats)
        {
            await StartTheChain(3);
            _priorFinality = (Globals.FinalityVoteHeight, Globals.FinalitySlashBurnHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks,
                Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, ValidatorSeats.MaxSeats, Globals.SigningRecordBlocks);
            _priorPins = Globals.PinnedCheckpoints;
            Globals.PinnedCheckpoints = new List<PinnedCheckpoint>();
            Globals.FinalityEpochBlocks = 2;
            Globals.SeatPopulationHeight = Tip;
            Globals.SeatChangePointBlocks = 1_000_000;
            Globals.FinalityVoteHeight = Tip + 1 + (Tip + 1) % 2;
            FinalityVotePool.ResetForTests();
            EvidenceWatcher.ForgetForTests();

            _voter = NewKey();
            Bond(new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _voter.Address, Balance = 8_000M, Nonce = 0 });
            var members = Enumerable.Range(1, seats - 1).Select(i => $"xFinalitySeat{i:D4}").Append(_voter.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow { ChangePointHeight = Globals.SeatPopulationHeight, Members = members });
            // Seeded at their start, as the chain would have seeded them (a restore checks it).
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow { Address = ValidatorSeats.SeededMarkerForTests, EnteredAtHeight = Globals.SeatPopulationHeight });
            await AdvanceThrough(Globals.FinalityVoteHeight + 1);
            Assert.True(Finality.Checkpoint(F) is { Final: true });
        }

        private async Task AdvanceThrough(long height)
        {
            if (height > Tip) await Advance((int)(height - Tip));
        }

        /// <summary>A vote of <paramref name="by"/> for the link <paramref name="source"/> → <paramref name="target"/>; <paramref name="fork"/> names another target block and state.</summary>
        private static string FinalityText(V by, long source, long target, int fork = 0, string? chain = null) => new FinalityVote
        {
            ChainId = chain ?? ConsensusMessageFormatter.ChainIdAt(At(target)), SourceEpoch = source, SourceHash = Hash(9_000 + (int)source),
            TargetEpoch = target, TargetHash = Hash(10_000 + (int)target + fork * 100_000), TargetCommitment = Hash(20_000 + fork), Voter = by.Address,
        }.Text;

        private static JObject Votes(V by, string kind, string a, string b) => new()
        {
            ["Kind"] = kind, ["Signer"] = by.Address, ["A"] = SignedText(by, a), ["B"] = SignedText(by, b),
        };

        private static JObject DoubleVote(V by, long source, long target, int forkA = 0, int forkB = 1) =>
            Votes(by, SlashingEvidence.FinalityDoubleKind, FinalityText(by, source, target, forkA), FinalityText(by, source, target, forkB));

        private static JObject SurroundVote(V by, (long S, long T) first, (long S, long T) second) =>
            Votes(by, SlashingEvidence.FinalitySurroundKind, FinalityText(by, first.S, first.T), FinalityText(by, second.S, second.T));

        private static string DoubleKey(V by, long target) => SlashingEvidence.OffenceKey(by.Address, SlashingEvidence.FinalityDoubleKind, target);

        private static string SurroundKey(V by, long outer, long inner) => SlashingEvidence.OffenceKey(by.Address, SlashingEvidence.FinalitySurroundKind, outer, inner);

        private static void SeatRow(string address, SeatState state, long modifiedAt) =>
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow { Address = address, State = state, LastModifiedHeight = modifiedAt });

        // ── The offences ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A double vote is recorded once, from the block that carries its first evidence, with a digest entry of amount 0; a
        /// second evidence of it in the same block changes nothing, and in any later block is refused. For link voter sets of
        /// three to 512 seats and ValidatorSeats.MaxSeats (-1).
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(64)]
        [InlineData(512)]
        [InlineData(-1)]
        public async Task ADoubleVote_IsRecordedOnce_NoOpInItsBlock_RefusedInALaterOne(int seats)
        {
            await StartFinality(seats < 0 ? ValidatorSeats.MaxSeats : seats);
            await AdvanceThrough(At(F + 2));
            var first = Sent(Signers[0], DoubleVote(_voter, F, F + 1));
            Assert.Equal(0M, first.Fee);
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(first);
            Assert.True(admitted, admittedWhy);
            var second = Sent(Signers[2], DoubleVote(_voter, F, F + 1, forkA: 2, forkB: 3));
            Assert.True((await Verify(second, Tip + 1)).Ok);

            Assert.True(await Take(Next(first, second)));
            var row = Assert.Single(SlashingEvidence.RowsFor(_voter.Address));
            Assert.Equal((DoubleKey(_voter, F + 1), SlashingEvidence.FinalityDoubleKind, At(F + 1), first.Hash, 0M, Tip),
                (row.Key, row.Kind, row.MessageHeight, row.TransactionHash, row.Burned, row.RecordedAtHeight));
            var entry = Assert.Single(SlashDigest.AllEntries());
            Assert.Equal((SlashingEvidence.FinalityDoubleKind, _voter.Address, 0M, row.Key), (entry.Kind, entry.Address, entry.Amount, entry.Source));
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.Null(ValidatorBond.Row(_voter.Address)!.SlashedAtHeight);

            var third = Sent(Signers[3], DoubleVote(_voter, F, F + 1, forkA: 4, forkB: 5));
            Assert.Contains("already recorded", (await TransactionValidatorService.VerifyTX(third)).Item2);
            Assert.False(await Take(Next(third)));

            // Another target epoch is another offence; the read route shows both.
            Assert.True(await Take(Next(Sent(Signers[3], DoubleVote(_voter, F, F + 2)))));
            Assert.Equal(new[] { DoubleKey(_voter, F + 1), DoubleKey(_voter, F + 2) }, SlashingEvidence.RowsFor(_voter.Address).Select(r => r.Key));
            var read = JObject.Parse((string)((OkObjectResult)new ValidatorController().GetEvidence(_voter.Address).Result!).Value!);
            Assert.Equal(2, ((JArray)read["Evidence"]!).Count);
        }

        /// <summary>A surround is one offence, keyed outer then inner target, whichever order the transaction gives the two votes in.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(512)]
        public async Task ASurround_IsTakenInEitherOrder_AsOneOffence(int seats)
        {
            await StartFinality(seats);
            await AdvanceThrough(At(F + 4));
            var outerFirst = Sent(Signers[0], SurroundVote(_voter, (F, F + 4), (F + 1, F + 3)));
            var innerFirst = Sent(Signers[2], SurroundVote(_voter, (F + 1, F + 3), (F, F + 4)));
            Assert.True((await Verify(outerFirst, Tip + 1)).Ok);
            Assert.True((await Verify(innerFirst, Tip + 1)).Ok);
            Assert.Equal(SurroundKey(_voter, F + 4, F + 3), SlashingEvidence.PendingOf(outerFirst)!.Key);
            Assert.Equal(SurroundKey(_voter, F + 4, F + 3), SlashingEvidence.PendingOf(innerFirst)!.Key);

            // A surround is not a double, and a double is not a surround.
            var asDouble = Votes(_voter, SlashingEvidence.FinalityDoubleKind, FinalityText(_voter, F, F + 4), FinalityText(_voter, F + 1, F + 3));
            Assert.Contains("not a double vote", await Refusal(asDouble));
            var asSurround = Votes(_voter, SlashingEvidence.FinalitySurroundKind, FinalityText(_voter, F, F + 2), FinalityText(_voter, F, F + 2, fork: 1));
            Assert.Contains("not a surround vote", await Refusal(asSurround));

            Assert.True(await Take(Next(innerFirst, outerFirst)));
            var row = Assert.Single(SlashingEvidence.AllRows());
            Assert.Equal((SurroundKey(_voter, F + 4, F + 3), At(F + 3), innerFirst.Hash), (row.Key, row.MessageHeight, row.TransactionHash));
            Assert.Contains("already recorded", (await TransactionValidatorService.VerifyTX(Sent(Signers[3], SurroundVote(_voter, (F, F + 4), (F + 1, F + 3))))).Item2);
        }

        /// <summary>
        /// Never evidence, refused for good: two equal texts, overlapping links that are not a surround, a target at or below the
        /// gate's checkpoint, votes of two voters, a text that is no vote, and a vote another key signed.
        /// </summary>
        [Fact]
        public async Task EqualTexts_AnOverlapThatIsNoSurround_AndAVoteAtTheGate_AreNeverEvidence()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            // The reason as a block's check gives it; whether it holds for good as admission gives it.
            async Task<(string Why, bool ForGood)> Refused(JObject evidence)
            {
                var why = await Refusal(evidence);
                Assert.NotNull(why);
                var (ok, _, forGood) = await Admission(Sent(Signers[0], evidence));
                Assert.False(ok);
                return (why!, forGood);
            }
            var same = FinalityText(_voter, F, F + 1);
            Assert.Equal(("The two votes are the same vote.", true), await Refused(Votes(_voter, SlashingEvidence.FinalityDoubleKind, same, same)));
            // s1 < s2 < t1 < t2: the links cross, neither is inside the other.
            var crossing = await Refused(SurroundVote(_voter, (F, F + 3), (F + 1, F + 4)));
            Assert.Contains("not a surround vote", crossing.Why);
            Assert.True(crossing.ForGood);
            // Sharing a source or a target is no surround either.
            Assert.Contains("not a surround vote", (await Refused(SurroundVote(_voter, (F, F + 4), (F, F + 3)))).Why);
            Assert.Contains("not a surround vote", (await Refused(SurroundVote(_voter, (F, F + 4), (F + 1, F + 4)))).Why);
            // A target at or below the epoch of FinalityVoteHeight.
            var atGate = await Refused(SurroundVote(_voter, (F - 2, F + 1), (F - 1, F)));
            Assert.Contains("at or below the finality vote height", atGate.Why);
            Assert.True(atGate.ForGood);
            // Votes of two voters, or one named as the signer of the other's.
            var other = NewKey();
            Assert.Contains("not", (await Refused(Votes(_voter, SlashingEvidence.FinalityDoubleKind, FinalityText(_voter, F, F + 1), FinalityText(other, F, F + 1, fork: 1)))).Why);
            var unread = DoubleVote(_voter, F, F + 1);
            unread["A"]!["Text"] = "VFX_FINALITY_V1|x";
            Assert.Contains("not a finality vote text", (await Refused(unread)).Why);
            var forged = DoubleVote(_voter, F, F + 1);
            forged["B"] = SignedText(other, FinalityText(_voter, F, F + 1, fork: 1));
            Assert.Equal(($"A message in the evidence is not signed by {_voter.Address}.", true), await Refused(forged));
            Assert.Empty(SlashingEvidence.AllRows());
        }

        /// <summary>
        /// The window is measured from each target's checkpoint: both at or below the carrying block, and the lower at most
        /// WindowBlocks below it. A refusal for the window is not for good.
        /// </summary>
        [Fact]
        public async Task TheWindow_IsMeasuredFromEachTarget_AndBothTargetsAreAtOrBelowTheCarryingBlock()
        {
            await StartFinality(3);
            var t = F + 1;
            var dbl = DoubleVote(_voter, F, t);
            Assert.Contains("above this block's", await Refusal(dbl, at: At(t) - 1));
            Assert.Null(await Refusal(dbl, at: At(t)));
            Assert.Null(await Refusal(dbl, at: At(t) + SlashingEvidence.WindowBlocks));
            Assert.Contains("too old", await Refusal(dbl, at: At(t) + SlashingEvidence.WindowBlocks + 1));

            // A surround: the outer target must be at or below the block, the inner (lower) one inside the window.
            var surround = SurroundVote(_voter, (F, F + 4), (F + 1, F + 3));
            Assert.Contains("above this block's", await Refusal(surround, at: At(F + 4) - 1));
            Assert.Null(await Refusal(surround, at: At(F + 4)));
            Assert.Null(await Refusal(surround, at: At(F + 3) + SlashingEvidence.WindowBlocks));
            Assert.Contains("too old", await Refusal(surround, at: At(F + 3) + SlashingEvidence.WindowBlocks + 1));

            // At admission, a target above the next block is refused, not for good.
            Assert.True(At(F + 2) > Tip + 1);
            var early = await Admission(Sent(Signers[0], DoubleVote(_voter, F, F + 2)));
            Assert.False(early.Ok);
            Assert.False(early.ForGood);
        }

        /// <summary>
        /// Only a voter of each link whose bond held at both targets: a key outside the seats and a bond that held at neither
        /// target as the bond's record or counting reads it are no offence. A member suspended or out at the block judged is
        /// still a voter for evidence (counting leaves it out from the enforce height; evidence takes a superset). A
        /// checkpoint the carrying block finalizes itself is read as its parent left it.
        /// </summary>
        [Fact]
        public async Task AVoterOutsideTheLinksVoters_OrWithoutItsBondAtATarget_IsNoOffence()
        {
            await StartFinality(4);
            var outsider = NewKey();
            Bond(new ValidatorBondRow { Address = outsider.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            var outsiderRefusal = await Refusal(DoubleVote(outsider, F, F + 1), at: At(F + 2));
            Assert.Contains("is not one of the voters of the link", outsiderRefusal);
            var (_, _, forGood) = SlashingEvidence.JudgeEvidence(DoubleVote(outsider, F, F + 1), At(F + 2));
            Assert.False(forGood);

            // From the enforce height counting leaves a suspended or departed member out; evidence does not, whenever the row changed.
            var at = At(F + 2);
            Globals.FinalityEnforceHeight = At(F + 1);
            foreach (var (state, modifiedAt) in new[] { (SeatState.Suspended, Tip), (SeatState.Out, Tip), (SeatState.Suspended, at), (SeatState.Out, at + 1) })
            {
                SeatRow(_voter.Address, state, modifiedAt);
                Assert.DoesNotContain(_voter.Address, Finality.VotersFor(F, F + 1, null, at));
                Assert.Null(await Refusal(DoubleVote(_voter, F, F + 1), at: at));
                Assert.Null(await Refusal(DoubleVote(_voter, F, F + 1), at: at + 1));
            }
            Globals.FinalityEnforceHeight = long.MaxValue;
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Delete(_voter.Address);

            // Only a checkpoint made final by a block below the carrying one is read.
            var checkpoints = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
            var first = checkpoints.FindById(F)!;
            checkpoints.Upsert(new FinalityCheckpointRow { Epoch = F, Hash = first.Hash, Justified = true, Final = true, FinalAtHeight = at, LastModifiedHeight = first.LastModifiedHeight });
            Assert.Contains("is not one of the voters", await Refusal(DoubleVote(_voter, F, F + 1), at: at));
            Assert.Null(await Refusal(DoubleVote(_voter, F, F + 1), at: at + 1));
            checkpoints.Upsert(first);

            // The bond: released (it never held a stake), refused before any chain read; held at the lower target but freed
            // before the higher one, refused after it.
            var reads = 0;
            SlashingEvidence.BeforeChainReadForTests = () => reads++;
            Bond(new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = At(F + 1) + 1, FundedSinceHeight = At(F + 1) + 1, Released = true });
            Assert.Contains($"held no validator bond at block {At(F + 1)}", await Refusal(DoubleVote(_voter, F, F + 1), at: at));
            Assert.Equal(0, reads);
            var (inner, outer) = (F + 700, F + 1_400);
            Bond(new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = At(inner) + 1 - ValidatorBond.ExitWaitBlocks });
            Assert.True(ValidatorBond.HeldAt(ValidatorBond.Row(_voter.Address), At(inner)));
            Assert.False(ValidatorBond.HeldAt(ValidatorBond.Row(_voter.Address), At(outer)));
            Assert.Contains($"held no validator bond at block {At(outer)}", await Refusal(SurroundVote(_voter, (F, outer), (F + 1, inner)), at: At(outer)));
            Assert.Equal(1, reads);
            Bond(new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            Assert.Null(await Refusal(SurroundVote(_voter, (F, outer), (F + 1, inner)), at: At(outer)));
        }

        /// <summary>
        /// A vote that names another network or genesis is refused for good; another epoch of this chain, or a target a pinned
        /// checkpoint pardons, is refused but not for good (a node with another list of epochs or pins judges otherwise).
        /// </summary>
        [Fact]
        public async Task AnotherChainOrEpoch_AndAPinnedTarget_AreNoEvidence()
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 2));
            var chain = ConsensusMessageFormatter.ChainIdAt(At(F + 1));
            JObject With(string otherChain) =>
                Votes(_voter, SlashingEvidence.FinalityDoubleKind, FinalityText(_voter, F, F + 1), FinalityText(_voter, F, F + 1, fork: 1, chain: otherChain));
            var network = await Admission(Sent(Signers[0], With("testnet" + chain[chain.IndexOf(':')..])));
            Assert.Contains("another chain", network.Why);
            Assert.True(network.ForGood);
            var epoch = await Admission(Sent(Signers[0], With(chain[..chain.LastIndexOf(':')] + ":7")));
            Assert.Contains("another chain", epoch.Why);
            Assert.False(epoch.ForGood);

            Globals.PinnedCheckpoints = new List<PinnedCheckpoint> { new(At(F), Hash(1), F + 1, F + 1) };
            Assert.True(Finality.Pardoned(F + 1));
            var pinned = await Admission(Sent(Signers[0], DoubleVote(_voter, F, F + 1)));
            Assert.Contains("pardoned by a pinned checkpoint", pinned.Why);
            Assert.False(pinned.ForGood);
            Assert.False(await Take(Next(Sent(Signers[0], DoubleVote(_voter, F, F + 1)))));
            // A target outside the range is judged as before.
            Assert.Null(await Refusal(DoubleVote(_voter, F, F + 2)));
            Globals.PinnedCheckpoints = new List<PinnedCheckpoint>();
            Assert.Null(await Refusal(DoubleVote(_voter, F, F + 1)));
        }

        /// <summary>
        /// Below FinalityVoteHeight a finality kind is refused (not for good: a node a block ahead takes it), a block carrying it
        /// is refused, and the other kinds and the unknown ones are judged with the same answers as before.
        /// </summary>
        [Fact]
        public async Task BelowTheFinalityVoteHeight_NothingIsTaken_AndTheOtherKindsAreJudgedAsBefore()
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 2));
            var evidence = Sent(Signers[0], DoubleVote(_voter, F, F + 1));
            var gate = Globals.FinalityVoteHeight;
            Globals.FinalityVoteHeight = Tip + 2;
            var below = await Admission(evidence);
            Assert.Equal("Evidence of a finality vote is taken only from the finality vote height.", below.Why);
            Assert.False(below.ForGood);
            Assert.Equal("Evidence of a finality vote is taken only from the finality vote height.", (await Verify(evidence, Tip + 1)).Why);
            Assert.False(await Take(Next(evidence)));
            Assert.Empty(SlashingEvidence.AllRows());
            Assert.Null(SlashingEvidence.PendingOf(Sent(Signers[0], new JObject { ["Kind"] = "Rumour", ["Signer"] = _voter.Address })));
            Assert.Equal("The evidence's kind is Attestation or Election.", await Refusal(new JObject { ["Kind"] = "Rumour", ["Signer"] = _voter.Address }));
            Assert.Null(await Refusal(Pair(_members[0], Text(Tip - 1, 1, 1_000), Text(Tip - 1, 2, 1_001))));
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.FinalityDoubleKind, long.MaxValue - 1));

            Globals.FinalityVoteHeight = gate;
            Assert.Contains(SlashingEvidence.FinalitySurroundKind, await Refusal(new JObject { ["Kind"] = "Rumour", ["Signer"] = _voter.Address }));
            Assert.True(await Take(Next(evidence)));
            Assert.Single(SlashingEvidence.AllRows());
        }

        /// <summary>While nothing burns, sixteen recorded offences of any kinds cap a voter's rows; an offence that burns is never capped.</summary>
        [Fact]
        public async Task SixteenRecordedOffences_CapAVotersFinalityRows_WhileNothingBurns()
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 2));
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection);
            for (var i = 0; i < SlashingEvidence.MaxRowsPerSigner; i++)
                rows.Insert(new ValidatorEvidenceRow { Key = SlashingEvidence.OffenceKey(_voter.Address, SlashingEvidence.AttestationKind, 1_000 + i), Address = _voter.Address, Kind = SlashingEvidence.AttestationKind });
            Assert.Contains("16 offences", await Refusal(DoubleVote(_voter, F, F + 1)));
            Globals.SlashBurnHeight = At(F + 1);
            Globals.FinalitySlashBurnHeight = At(F + 1);
            Assert.Null(await Refusal(DoubleVote(_voter, F, F + 1)));
        }

        // ── Burn ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// From FinalitySlashBurnHeight (the lower target's checkpoint decides) an offence burns min(balance, the stake), slashes
        /// the bond for good and enters the digest with the amount burned; one below it is only recorded. Evidence against
        /// the slashed voter is refused from the next block.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(512)]
        public async Task FromTheFinalityBurnHeight_AnOffenceBurnsAndEjects_AndOneBelowItIsOnlyRecorded(int seats)
        {
            await StartFinality(seats);
            await AdvanceThrough(At(F + 3));
            Globals.SlashBurnHeight = At(F + 2);
            Globals.FinalitySlashBurnHeight = At(F + 2);
            Assert.False(SlashingEvidence.Burns(SlashingEvidence.FinalitySurroundKind, At(F + 2) - 1));
            Assert.True(SlashingEvidence.Burns(SlashingEvidence.FinalitySurroundKind, At(F + 2)));

            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(_voter, F, F + 1)))));
            Assert.Equal(0M, Assert.Single(SlashingEvidence.AllRows()).Burned);
            Assert.Equal(8_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);

            Assert.True(await Take(Next(Sent(Signers[2], DoubleVote(_voter, F, F + 2)))));
            var burned = SlashingEvidence.Row(DoubleKey(_voter, F + 2))!;
            Assert.Equal((5_000M, false), (burned.Burned, burned.DebitPending));
            Assert.Equal(3_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
            Assert.Equal(Tip, ValidatorBond.Row(_voter.Address)!.SlashedAtHeight);
            Assert.Equal(new[] { 0M, 5_000M }, SlashDigest.AllEntries().Select(e => e.Amount));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            Assert.Contains("already slashed", await Refusal(SurroundVote(_voter, (F, F + 3), (F + 1, F + 2))));
        }

        // ── Rollback ────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// At a record-only height the evidence block is undone by a restore and replay (with finality configured no block is
        /// undone one transaction at a time), and taken again records the same row and digest entry.
        /// </summary>
        [Fact]
        public async Task ARecordOnlyEvidenceBlock_IsUndoneByARestore_AndItsReplayRecordsTheSame()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 3));
            if ((Tip + 1) % 2 == 1) await Advance(1); // a block after a checkpoint writes its commitment: undone only by a restore
            var below = Tip;
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(below, Globals.LastBlock.Hash);   // the slot the rollback restores
            var carrying = Next(Sent(Signers[0], DoubleVote(_voter, F, F + 1)), Sent(Signers[2], SurroundVote(_voter, (F, F + 3), (F + 1, F + 2))));
            Assert.True(await Take(carrying));
            var recorded = Image();
            var digest = JsonConvert.SerializeObject(SlashDigest.AllEntries());
            Assert.Equal(2, SlashingEvidence.AllRows().Count);
            Assert.Contains("Finality is configured", BlockRollbackUtility.WhyNotIncremental(new[] { carrying }, below) ?? "");

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(below, Tip);
            Assert.Empty(SlashingEvidence.AllRows());
            Assert.Empty(SlashDigest.AllEntries());

            Assert.True(await Take(carrying));
            Assert.Equal(recorded, Image());
            Assert.Equal(digest, JsonConvert.SerializeObject(SlashDigest.AllEntries()));
        }

        /// <summary>
        /// At a burn height a rollback across the evidence block goes to a snapshot restore, which credits the burn back and
        /// clears the slash; the block taken again burns the same.
        /// </summary>
        [Fact]
        public async Task ARollbackAcrossAFinalityBurn_CreditsItBack_AndTheReplayBurnsTheSame()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 3));
            Globals.SlashBurnHeight = At(F + 1);
            Globals.FinalitySlashBurnHeight = At(F + 1);
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);

            var carrying = Next(Sent(Signers[0], DoubleVote(_voter, F, F + 1)));
            Assert.True(await Take(carrying));
            var burnedAt = Tip;
            Assert.Equal(3_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
            var recorded = Image();
            Assert.NotNull(SlashingEvidence.WhyNotUndoableAbove(slot));

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(slot, Tip);
            Assert.Equal(8_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
            Assert.Null(ValidatorBond.Row(_voter.Address)!.SlashedAtHeight);
            Assert.Empty(SlashingEvidence.AllRows());

            Assert.True(await Take(carrying));
            Assert.Equal(recorded, Image());
            Assert.Equal(3_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
            Assert.Equal(burnedAt, ValidatorBond.Row(_voter.Address)!.SlashedAtHeight);
        }

        // ── Admission, block building and the routes ─────────────────────────────────────────────────

        /// <summary>
        /// The mempool takes one evidence per offence and the block built here takes it in the priority lane; once another
        /// block records the offence, the producer's re-check against the parent drops it from the next block and the pool.
        /// </summary>
        [Fact]
        public async Task OneEvidencePerOffenceWaits_AndTheProducerDropsItOnceAnotherBlockRecordsIt()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            var pool = TransactionData.GetPool();
            async Task Admit(Transaction tx)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, why);
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var poolWhy), poolWhy);
            }
            var pending = Sent(Signers[0], SurroundVote(_voter, (F, F + 4), (F + 1, F + 3)));
            await Admit(pending);
            Assert.Equal(4, MempoolSizeUtility.PriorityLaneRank(pending));
            Assert.Contains(pending.Hash, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));

            // The same offence in the other order waits behind it: refused, never swapped in.
            var again = Sent(Signers[3], SurroundVote(_voter, (F + 1, F + 3), (F, F + 4)));
            var (verified, verifiedWhy) = await TransactionValidatorService.VerifyTX(again);
            Assert.False(verified);
            Assert.Contains("already waiting", verifiedWhy);

            Assert.True(await Take(Next(Sent(Signers[2], SurroundVote(_voter, (F + 1, F + 3), (F, F + 4))))));
            Assert.Single(SlashingEvidence.RowsFor(_voter.Address));
            Assert.DoesNotContain(pending.Hash, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));
            Assert.Null(pool.FindOne(x => x.Hash == pending.Hash));
        }

        /// <summary>The raw route (a pre-signed transaction) and the local route (this node's wallet signs) take finality evidence under the same rules.</summary>
        [Fact]
        public async Task TheRawAndLocalRoutes_TakeFinalityEvidence_UnderTheSameRules()
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 3));
            async Task<JObject> Raw(Transaction tx)
            {
                var envelope = JObject.Parse(JsonConvert.SerializeObject(tx));
                envelope["Data"] = "__DATA__";
                var text = envelope.ToString(Formatting.None).Replace("\"__DATA__\"", tx.Data);
                var body = System.Text.Json.JsonSerializer.Deserialize<object>(text, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                return JObject.Parse(await new TXV1Controller().SendRawTransaction(body));
            }
            var same = FinalityText(_voter, F, F + 1);
            Assert.Equal("Fail", (await Raw(Sent(Signers[0], Votes(_voter, SlashingEvidence.FinalityDoubleKind, same, same))))["Result"]!.Value<string>());
            var accepted = await Raw(Sent(Signers[0], DoubleVote(_voter, F, F + 1)));
            Assert.True("Success" == accepted["Result"]!.Value<string>(), accepted.ToString());

            AccountData.GetAccounts().InsertSafe(new Account { Address = Signers[2].Address, PublicKey = Signers[2].Pub, PrivateKey = Signers[2].Key.secret.ToString("x") });
            // Sent as the operator sends it: through the validator API's host, its binder included.
            async Task<JObject> Local(JObject evidence) =>
                (await ValidatorApiHost.PostAsync("/valapi/Validator/SubmitEvidence", new JObject { ["FromAddress"] = Signers[2].Address, ["Evidence"] = evidence }, asOperator: true)).Body;
            // Crossing links name no offence: the mempool refuses them before any signature is checked.
            var refused = await Local(SurroundVote(_voter, (F, F + 3), (F + 1, F + 4)));
            Assert.False(refused["Success"]!.Value<bool>());
            Assert.Contains("names no offence", refused["Message"]!.Value<string>());
            var local = await Local(SurroundVote(_voter, (F + 1, F + 2), (F, F + 3)));
            Assert.True(local["Success"]!.Value<bool>(), local.ToString());
            // Sent as given: both orders are one offence, so the local route does not reorder finality votes.
            var sent = TransactionData.GetPool().FindOne(x => x.Hash == local["Hash"]!.Value<string>())!;
            Assert.Equal(FinalityText(_voter, F + 1, F + 2), JObject.Parse(sent.Data!)["A"]!["Text"]!.Value<string>());
        }

        // ── The watcher ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The watcher keeps a vote seen in gossip or carried with its text (a carried one also as where it is), pairs a double
        /// or a surround the check would take, and sends it from this node's account; it keeps the first two distinct texts
        /// per voter and target (a third is still compared), and forgets what the window passed. A carried vote whose block
        /// is gone (not yet settled) still pairs from its own text.
        /// </summary>
        /// <summary>
        /// A release raised the chain's epoch below a target: a seat's vote for it from before and its re-vote after are never
        /// evidence together (the first names another epoch than its target's), so the watcher keeps no pair of them. Kept, the
        /// pair held the double vote's place, and a real double vote of the re-traversed epoch was passed over as held.
        /// </summary>
        [Fact]
        public async Task AfterTheChainsEpochIsRaised_AVoteAndItsReVote_AreNoPair_AndARealDoubleVoteIsKept()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            UseWatcherAccount(Signers[1]);
            FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);
            var prior = Globals.ChainEpochList;
            try
            {
                var before = FinalityText(_voter, F + 1, F + 3);                         // epoch 0
                EvidenceWatcher.SawFinalityVote(Parsed(before), Sig(before));
                Globals.ChainEpochList = ChainEpochs.Parse($"{At(F + 2)}:1");           // raised below the target
                var revote = FinalityText(_voter, F + 1, F + 3, fork: 1);               // the same target, the new epoch
                Assert.NotEqual(Parsed(before).ChainId, Parsed(revote).ChainId);
                EvidenceWatcher.SawFinalityVote(Parsed(revote), Sig(revote));
                Assert.Empty(EvidenceWatcher.HeldPairs());

                var doubled = FinalityText(_voter, F + 1, F + 3, fork: 2);              // a real double vote of the new epoch
                EvidenceWatcher.SawFinalityVote(Parsed(doubled), Sig(doubled));
                Assert.Contains(EvidenceWatcher.HeldPairs(), p => p.Key == DoubleKey(_voter, F + 3));
            }
            finally { Globals.ChainEpochList = prior; }
        }

        /// <summary>
        /// A double vote kept as a pair before a release raised the chain's epoch below its target is never evidence after the
        /// raise; kept, its votes took both places for that voter and target and its pair the offence's key, so a real double
        /// vote of the re-traversed epoch was neither kept nor paired. The stale votes give up their places and the stale pair
        /// its key, and the new double vote is kept.
        /// </summary>
        [Fact]
        public async Task APairKeptBeforeTheEpochWasRaised_GivesWayToARealDoubleVoteOfTheNewEpoch()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            UseWatcherAccount(Signers[1]);
            FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);
            void Saw(string text) => EvidenceWatcher.SawFinalityVote(Parsed(text), Sig(text));
            var prior = Globals.ChainEpochList;
            try
            {
                Saw(FinalityText(_voter, F + 1, F + 3, fork: 0));
                Saw(FinalityText(_voter, F + 1, F + 3, fork: 1));                        // a double vote of epoch 0: kept as a pair
                var stale = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(DoubleKey(_voter, F + 3), stale.Key);

                Globals.ChainEpochList = ChainEpochs.Parse($"{At(F + 2)}:1");           // a release raises the epoch below the target
                var newChain = ConsensusMessageFormatter.ChainIdAt(At(F + 3));
                Saw(FinalityText(_voter, F + 1, F + 3, fork: 2));
                Saw(FinalityText(_voter, F + 1, F + 3, fork: 3));                        // a real double vote of the new epoch
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(DoubleKey(_voter, F + 3), pair.Key);
                var evidence = JObject.Parse(pair.Evidence);
                Assert.All(new[] { "A", "B" }, side => Assert.Contains(newChain, evidence[side]!["Text"]!.Value<string>()!));
                // A vote naming the old epoch for that target is no longer even kept.
                var before = EvidenceWatcher.FinalityVotesHeldForTests();
                Saw(FinalityText(_voter, F + 1, F + 3, fork: 4, chain: Parsed(FinalityText(_voter, F, F + 1)).ChainId));   // the chain id below the raise
                Assert.Equal(before, EvidenceWatcher.FinalityVotesHeldForTests());
            }
            finally { Globals.ChainEpochList = prior; }
        }

        /// <summary>
        /// A pair kept before a release raised the chain's epoch below its target is dropped at the watcher's next tick, not
        /// sent: the check would refuse it only for now, so sent and written back it held its key against the new epoch's.
        /// </summary>
        [Fact]
        public async Task APairKeptBeforeTheEpochWasRaised_IsDroppedAtTheNextTick_NotSent()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            UseWatcherAccount(Signers[1]);
            FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);
            var prior = Globals.ChainEpochList;
            try
            {
                foreach (var fork in new[] { 0, 1 })
                {
                    var t = FinalityText(_voter, F + 1, F + 3, fork: fork);
                    EvidenceWatcher.SawFinalityVote(Parsed(t), Sig(t));
                }
                Assert.Single(EvidenceWatcher.HeldPairs());
                Globals.ChainEpochList = ChainEpochs.Parse($"{At(F + 2)}:1");
                Assert.Null(await EvidenceWatcher.TickAsync(DateTime.UtcNow));
                Assert.Empty(EvidenceWatcher.HeldPairs());
            }
            finally { Globals.ChainEpochList = prior; }
        }

        [Fact]
        public async Task TheWatcher_PairsGossipAndCarriedVotes_ReadsCarriedOnesBackFromTheirBlock_AndSendsThePair()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            UseWatcherAccount(Signers[1]);
            FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);

            // A carried vote (F+1 → F+3), kept with its text and as its block, transaction and place; a block stored where no block of this chain is yet.
            var carriedText = FinalityText(_voter, F + 1, F + 3);
            var votesTx = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES,
                Finality.ToData(new[] { new FinalityVotePool.Received(Parsed(FinalityText(Signers[0], F + 1, F + 3)), "x"), new FinalityVotePool.Received(Parsed(carriedText), Sig(carriedText)) }), TimeUtil.GetTime());
            var carrier = new VfxBlock { Height = Tip + 500, Hash = Hash(77), Transactions = new List<Transaction> { votesTx } };
            BlockchainData.GetBlocks().InsertSafe(carrier);
            EvidenceWatcher.SawBlock(carrier);
            Assert.Equal((2, 2), EvidenceWatcher.FinalityVotesHeldForTests());

            // Gossip: one that the carried vote surrounds is no pair the other way round; one that surrounds it is.
            var outerText = FinalityText(_voter, F, F + 4);
            EvidenceWatcher.SawFinalityVote(Parsed(outerText), Sig(outerText));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal((SurroundKey(_voter, F + 4, F + 3), SlashingEvidence.FinalitySurroundKind, At(F + 3), At(F + 4)), (pair.Key, pair.Kind, pair.MessageHeight, pair.DueFromHeight));
            Assert.Equal(carriedText, JObject.Parse(pair.Evidence)["A"]!["Text"]!.Value<string>());
            Assert.Equal((3, 3), EvidenceWatcher.FinalityVotesHeldForTests());
            // The block that carried it goes (as a rollback takes one): the vote keeps its own text.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == carrier.Height);

            // Two distinct texts per voter and target are kept; a third is compared (no new offence: the double is one key) and not kept.
            foreach (var fork in new[] { 1, 2 })
            {
                var t = FinalityText(_voter, F, F + 4, fork);
                EvidenceWatcher.SawFinalityVote(Parsed(t), Sig(t));
            }
            Assert.Equal((4, 4), EvidenceWatcher.FinalityVotesHeldForTests());
            Assert.Contains(EvidenceWatcher.HeldPairs(), p => p.Key == DoubleKey(_voter, F + 4));

            // The gossip text, once a block carries it, is kept as where it is, its text kept until that block is settled.
            var carriedLater = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES,
                Finality.ToData(new[] { new FinalityVotePool.Received(Parsed(outerText), Sig(outerText)) }), TimeUtil.GetTime() + 1);
            EvidenceWatcher.SawBlock(new VfxBlock { Height = Tip + 501, Hash = Hash(78), Transactions = new List<Transaction> { carriedLater } });
            Assert.Equal((4, 4), EvidenceWatcher.FinalityVotesHeldForTests());

            // Sent from this node's account, and recorded by the block that carries it.
            var sentHash = await EvidenceWatcher.TickAsync(DateTime.UtcNow);
            Assert.True(sentHash != null, string.Join("; ", EvidenceWatcher.HeldPairs().Select(p => p.LastRefusal)));
            var sentTx = TransactionData.GetPool().FindOne(x => x.Hash == sentHash)!;
            Assert.True(await Take(Next(sentTx)));
            Assert.NotEmpty(SlashingEvidence.RowsFor(_voter.Address));

            // A carried vote whose block no longer holds it pairs from its own text.
            var innerText = FinalityText(_voter, F + 2, F + 3, fork: 5);
            EvidenceWatcher.SawFinalityVote(Parsed(innerText), Sig(innerText));
            var double3 = Assert.Single(EvidenceWatcher.HeldPairs(), p => p.Key == DoubleKey(_voter, F + 3));
            Assert.Equal(carriedText, JObject.Parse(double3.Evidence)["A"]!["Text"]!.Value<string>());

            // The window passing forgets every vote whose target is below it.
            await Advance(3);
            Globals.SigningRecordBlocks = 2;
            await EvidenceWatcher.TickAsync(DateTime.UtcNow.AddHours(3));
            Assert.Equal((0, 0), EvidenceWatcher.FinalityVotesHeldForTests());
        }

        // ── Every counted vote is slashable (review of 10 December 2026) ────────────────────────────

        /// <summary>The members of P stored for the checkpoint of <paramref name="epoch"/> (the set in force at its height).</summary>
        private static void SetAtCheckpoint(long epoch, IEnumerable<string> members) =>
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(At(epoch) - 1),
                Members = members.OrderBy(a => a, StringComparer.Ordinal).ToList(),
            });

        private static void FinalAt(long epoch, long finalAtHeight) =>
            DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Upsert(new FinalityCheckpointRow
            {
                Epoch = epoch, Hash = Hash(9_000 + (int)epoch), Justified = true, JustifiedBySource = epoch - 1, Final = true, FinalAtHeight = finalAtHeight,
            });

        /// <summary>
        /// A seat that double-voted, then was suspended at a real change point for silence and then went out (a change point
        /// later), is still slashable through the window, with the enforce height active (counting leaves it out by then).
        /// An honest seat is never pairable: its own record refuses to sign a vote that would conflict with one it signed.
        /// </summary>
        [Fact]
        public async Task ASeatThatDoubleVotes_ThenGoesQuietAndOut_IsStillSlashableThroughTheWindow()
        {
            await StartFinality(4);
            var prior = (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks);
            try
            {
                // The voter is a seat with an old sign of life; the next change point a few blocks on suspends it, the one after puts it out.
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow
                {
                    Address = _voter.Address, State = SeatState.Seat, EnteredAtHeight = Globals.SeatPopulationHeight, BondFundedSinceHeight = 1, LastSignOfLifeHeight = 1,
                });
                var suspendAt = Tip + 4;
                Globals.SeatChangePointBlocks = suspendAt - Globals.SeatPopulationHeight;
                (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = (2, 1);
                Assert.True(ValidatorSeats.ChangePointAtOrBelow(At(F) - 1) == Globals.SeatPopulationHeight, "the first checkpoint reads the first set");
                var double1 = DoubleVote(_voter, F, F + 1);

                await AdvanceThrough(suspendAt);
                Assert.Equal((SeatState.Suspended, suspendAt), (ValidatorSeats.Row(_voter.Address)!.State, ValidatorSeats.Row(_voter.Address)!.SuspendedAtHeight));
                Globals.FinalityEnforceHeight = Tip + 1;
                Assert.DoesNotContain(_voter.Address, Finality.VotersFor(F, F + 1, null, Tip + 1));
                Assert.Null(await Refusal(double1));

                Globals.FinalityEnforceHeight = long.MaxValue;
                await AdvanceThrough(suspendAt + Globals.SeatChangePointBlocks);
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(_voter.Address)!.State);
                Globals.FinalityEnforceHeight = Tip + 1;
                Assert.DoesNotContain(_voter.Address, Finality.VotersFor(F, F + 1, null, Tip + 1));
                // To the last block of the window from the target, and not after it.
                var lastInWindow = At(F + 1) + SlashingEvidence.WindowBlocks;
                Assert.Null(SlashingEvidence.JudgeEvidence(double1, Tip + 1).Refusal);
                Assert.Null(SlashingEvidence.JudgeEvidence(double1, lastInWindow).Refusal);
                Assert.Contains("too old", SlashingEvidence.JudgeEvidence(double1, lastInWindow + 1).Refusal);
                Globals.FinalityEnforceHeight = long.MaxValue;
                Assert.True(await Take(Next(Sent(Signers[0], double1))));
                Assert.NotNull(SlashingEvidence.Row(DoubleKey(_voter, F + 1)));
            }
            finally { (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = prior; }

            // An honest seat signs one vote per target and never a surround: no pair of its votes exists to send.
            SigningRecord.UseMemoryForTests(true);
            SigningRecord.ResetForTests();
            FinalityVoteRecord.UseMemoryForTests(true);
            try
            {
                FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
                var honest = NewKey();
                Assert.NotNull(FinalityVoteRecord.TrySign(Parsed(FinalityText(honest, F + 1, F + 3)), honest.Key, honest.Pub).Signature);
                Assert.Contains("conflict", FinalityVoteRecord.TrySign(Parsed(FinalityText(honest, F + 1, F + 3, fork: 1)), honest.Key, honest.Pub).Refusal);
                Assert.Contains("conflict", FinalityVoteRecord.TrySign(Parsed(FinalityText(honest, F + 2, F + 3)), honest.Key, honest.Pub).Refusal);
                Assert.Contains("conflict", FinalityVoteRecord.TrySign(Parsed(FinalityText(honest, F, F + 4)), honest.Key, honest.Pub).Refusal);
                // A later link that neither doubles nor surrounds it is signed.
                Assert.NotNull(FinalityVoteRecord.TrySign(Parsed(FinalityText(honest, F + 3, F + 4)), honest.Key, honest.Pub).Signature);
            }
            finally
            {
                FinalityVoteRecord.UseMemoryForTests(false);
                SigningRecord.UseMemoryForTests(false);
            }
        }

        /// <summary>
        /// The voters evidence takes for a link are every member of P at the checkpoints counting can have read: from the last
        /// one final before the earliest block that can carry a vote of the link (its target plus the vote delay) up to the
        /// newest final at or below the source, as the carrying block's parent left them. Sets that differ between those
        /// checkpoints are all read; one final earlier than that, or made final by the carrying block itself, is not.
        /// </summary>
        [Fact]
        public async Task TheLinksVoters_ForEvidence_AreEveryCheckpointCountingCanHaveRead()
        {
            await StartFinality(3);
            Globals.SeatChangePointBlocks = Globals.FinalityEpochBlocks;
            var (veryEarly, early, middle, late) = (NewKey(), NewKey(), NewKey(), NewKey());
            foreach (var k in new[] { veryEarly, early, middle, late })
                Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            var (source, target) = (F + 3, F + 5);
            var earliestCarry = At(target) + Globals.FinalityVoteDelayBlocks;
            SetAtCheckpoint(F, new[] { veryEarly.Address });
            SetAtCheckpoint(F + 1, new[] { early.Address });
            SetAtCheckpoint(F + 2, new[] { middle.Address });
            SetAtCheckpoint(F + 3, new[] { late.Address });
            FinalAt(F + 1, At(F + 2));            // final before any block could carry a vote of the link: the first set counting reads
            FinalAt(F + 2, earliestCarry);        // final by the first block that could carry one
            FinalAt(F + 3, earliestCarry + 1);    // the source itself, final later

            string? Judged(V k, long at) => SlashingEvidence.JudgeEvidence(DoubleVote(k, source, target), at).Refusal;
            var after = earliestCarry + 2;
            Assert.Null(Judged(early, after));
            Assert.Null(Judged(middle, after));
            Assert.Null(Judged(late, after));
            Assert.Contains("is not one of the voters", Judged(veryEarly, after));
            // Judged by the block that made the source final: as its parent left the checkpoints, the source is not final yet.
            Assert.Contains("is not one of the voters", Judged(late, earliestCarry + 1));
            Assert.Null(Judged(early, earliestCarry + 1));
            Assert.True(SlashingEvidence.MayHaveCounted(middle.Address, source, target, earliestCarry + 1));
            Assert.False(SlashingEvidence.MayHaveCounted(middle.Address, source, target, earliestCarry));
        }

        /// <summary>
        /// The bond is taken as held at a target where its record says so (ValidatorBond.HeldAt) or where counting took it
        /// (ValidatorBond.Holds, what Finality.Countable reads): a bond started after the target, which counting took, is
        /// slashable. A released bond holds at neither, and a bond slashed as of the carrying block's parent is refused as before.
        /// </summary>
        [Fact]
        public async Task TheBond_IsHeldAsCountingTookIt_OrAsItsRecordSays()
        {
            await StartFinality(3);
            var evidence = DoubleVote(_voter, F, F + 1);
            var at = At(F + 2);
            var bondedLater = new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = At(F + 1) + 1, FundedSinceHeight = At(F + 1) + 1 };
            Bond(bondedLater);
            Assert.False(ValidatorBond.HeldAt(ValidatorBond.Row(_voter.Address), At(F + 1)));
            Assert.True(Finality.Countable(_voter.Address, Finality.VotersFor(F, F + 1, null, at), At(F + 1), null));
            Assert.Null(SlashingEvidence.JudgeEvidence(evidence, at).Refusal);
            Assert.Null(await Refusal(evidence, at: at));

            Bond(new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = At(F + 1) + 1, FundedSinceHeight = At(F + 1) + 1, Released = true });
            Assert.Contains("held no validator bond", SlashingEvidence.JudgeEvidence(evidence, at).Refusal);

            Globals.SlashBurnHeight = 1;
            Bond(new ValidatorBondRow { Address = _voter.Address, BondedAtHeight = At(F + 1) + 1, FundedSinceHeight = At(F + 1) + 1, SlashedAtHeight = at - 1 });
            Assert.True(ValidatorBond.Holds(ValidatorBond.Row(_voter.Address), At(F + 1)));
            Assert.Contains("is already slashed", SlashingEvidence.JudgeEvidence(evidence, at).Refusal);
        }

        /// <summary>
        /// A limit left as it is (for Aaron): a pinned checkpoint's pardon reads no height, so a pin a release adds also
        /// refuses evidence for its range judged at a height before the pin existed (a replay of an older block included).
        /// The pin list is empty on every network.
        /// </summary>
        [Fact]
        public async Task APinsPardon_IsReadAtEveryHeight_TodayIncludingBlocksBeforeIt()
        {
            await StartFinality(3);
            var evidence = DoubleVote(_voter, F, F + 1);
            var at = At(F + 2);
            Assert.Null(SlashingEvidence.JudgeEvidence(evidence, at).Refusal);
            Globals.PinnedCheckpoints = new List<PinnedCheckpoint> { new(At(F + 3), Hash(1), F + 1, F + 1) };
            var (refusal, _, forGood) = SlashingEvidence.JudgeEvidence(evidence, at);
            Assert.Contains("pardoned", refusal);
            Assert.False(forGood);
        }

        /// <summary>
        /// The watcher keeps a carried vote's text until its block is settled: vote B carried on fork B, a reorg to fork A at
        /// that height, and vote A (a double of B) carried there still make the pair. Once the block is final the text of a
        /// vote it still carries is let go (read back from the block from then on), while one it no longer carries keeps its
        /// text; a vote with no text whose block is gone is dropped when it is read back.
        /// </summary>
        [Fact]
        public async Task TheWatcher_KeepsACarriedVotesText_UntilItsBlockIsSettled_SoAReorgLosesNoPair()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);
            VfxBlock Carrying(int hash, string text, long time) => new()
            {
                Height = Tip + 500, Hash = Hash(hash),
                Transactions = new List<Transaction> { VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES,
                    Finality.ToData(new[] { new FinalityVotePool.Received(Parsed(text), Sig(text)) }), time) },
            };

            var voteB = FinalityText(_voter, F + 1, F + 3);
            var forkB = Carrying(81, voteB, TimeUtil.GetTime());
            BlockchainData.GetBlocks().InsertSafe(forkB);
            EvidenceWatcher.SawBlock(forkB);
            // The reorg: fork A replaces the block at that height and carries a double of B.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == forkB.Height);
            var voteA = FinalityText(_voter, F + 2, F + 3, fork: 1);
            var forkA = Carrying(82, voteA, TimeUtil.GetTime() + 1);
            BlockchainData.GetBlocks().InsertSafe(forkA);
            EvidenceWatcher.SawBlock(forkA);
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal(DoubleKey(_voter, F + 3), pair.Key);
            Assert.Equal(voteB, JObject.Parse(pair.Evidence)["A"]!["Text"]!.Value<string>());
            Assert.True(string.IsNullOrEmpty(pair.LastRefusal), pair.LastRefusal);
            Assert.Equal((2, 2), EvidenceWatcher.FinalityVotesHeldForTests());

            // Fork A's block is final: A's text is let go (fork A carries it); B, which no block carries now, keeps its text.
            var finalEpoch = FinalityVote.EpochOf(forkA.Height) + 1;
            FinalAt(finalEpoch, forkA.Height + 2);
            Assert.True(Finality.IsFinal(forkA.Height));
            await EvidenceWatcher.TickAsync(DateTime.UtcNow);
            Assert.Equal((2, 1), EvidenceWatcher.FinalityVotesHeldForTests());
            DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Delete(finalEpoch);

            // A is read back from its block: a vote surrounding A alone pairs with it.
            var outer = FinalityText(_voter, F + 1, F + 4);
            EvidenceWatcher.SawFinalityVote(Parsed(outer), Sig(outer));
            var surround = Assert.Single(EvidenceWatcher.HeldPairs(), p => p.Key == SurroundKey(_voter, F + 4, F + 3));
            Assert.Equal(voteA, JObject.Parse(surround.Evidence)["A"]!["Text"]!.Value<string>());
            Assert.Equal((3, 2), EvidenceWatcher.FinalityVotesHeldForTests());

            // Fork A's block goes after its text was let go: A is dropped when it is next read back, and pairs with nothing.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == forkA.Height);
            var wider = FinalityText(_voter, F + 1, F + 5);
            EvidenceWatcher.SawFinalityVote(Parsed(wider), Sig(wider));
            Assert.DoesNotContain(EvidenceWatcher.HeldPairs(), p => p.Key == SurroundKey(_voter, F + 5, F + 3));
            Assert.Equal((3, 3), EvidenceWatcher.FinalityVotesHeldForTests());
        }

        /// <summary>
        /// The watcher keeps a pair the check refuses for now (here: no bond row yet) with the refusal, judges it again at
        /// each send on the resubmit timer, and sends it once it passes; a pair refused for good (a signature that is not the
        /// voter's) is not kept.
        /// </summary>
        [Fact]
        public async Task TheWatcher_KeepsAPairRefusedForNow_AndSendsItOnceItPasses_ButNotOneRefusedForGood()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            UseWatcherAccount(Signers[1]);
            FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);

            // Refused for good: one of the two signatures is not the voter's.
            var (good, forged) = (FinalityText(_voter, F, F + 2), FinalityText(_voter, F, F + 2, fork: 1));
            EvidenceWatcher.SawFinalityVote(Parsed(good), Sig(good));
            EvidenceWatcher.SawFinalityVote(Parsed(forged), SignatureService.CreateSignature(forged, Signers[0].Key, Signers[0].Pub));
            Assert.Empty(EvidenceWatcher.HeldPairs());

            // Refused for now: the voter's bond row is not there yet.
            var bond = ValidatorBond.Row(_voter.Address)!;
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(_voter.Address);
            var (a, b) = (FinalityText(_voter, F, F + 3), FinalityText(_voter, F, F + 3, fork: 1));
            EvidenceWatcher.SawFinalityVote(Parsed(a), Sig(a));
            EvidenceWatcher.SawFinalityVote(Parsed(b), Sig(b));
            var kept = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal(DoubleKey(_voter, F + 3), kept.Key);
            Assert.Contains("held no validator bond", kept.LastRefusal);
            var now = DateTime.UtcNow;
            Assert.Null(await EvidenceWatcher.TickAsync(now));
            var refusedAgain = Assert.Single(EvidenceWatcher.HeldPairs()).LastRefusal;
            Assert.True(refusedAgain.Contains("no validator bond"), refusedAgain);
            // Judged again at the next send: the bond is back, and it goes.
            Bond(bond);
            Assert.Null(await EvidenceWatcher.TickAsync(now.AddSeconds(1)));
            var sent = await EvidenceWatcher.TickAsync(now + EvidenceWatcher.ResubmitInterval * 2);
            Assert.True(sent != null, string.Join("; ", EvidenceWatcher.HeldPairs().Select(p => p.LastRefusal)));
            Assert.True(await Take(Next(TransactionData.GetPool().FindOne(x => x.Hash == sent)!)));
            Assert.NotNull(SlashingEvidence.Row(DoubleKey(_voter, F + 3)));
        }

        /// <summary>
        /// A gossip vote for the epoch after the tip's, which the pool takes (and then answers as known), is kept by the
        /// watcher too: its double, seen before that checkpoint exists, is kept as a pair due from the higher target and sent
        /// once the chain reaches it.
        /// </summary>
        [Fact]
        public async Task TheWatcher_KeepsGossipVotesForTheNextEpoch_AsThePoolTakesThem()
        {
            await StartFinality(4);
            await AdvanceThrough(At(F + 4));
            UseWatcherAccount(Signers[1]);
            string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);
            var next = FinalityVote.EpochOf(Tip) + 1;
            var (a, b) = (FinalityText(_voter, F, next), FinalityText(_voter, F, next, fork: 1));
            Assert.Null(FinalityVotePool.Receive(a, Sig(a)));
            Assert.Equal((1, 1), EvidenceWatcher.FinalityVotesHeldForTests());
            Assert.Equal("known", FinalityVotePool.Receive(a, Sig(a)));
            Assert.Null(FinalityVotePool.Receive(b, Sig(b)));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal((DoubleKey(_voter, next), At(next)), (pair.Key, pair.DueFromHeight));
            Assert.Contains("above this block's", pair.LastRefusal);
            Assert.Null(await EvidenceWatcher.TickAsync(DateTime.UtcNow));

            await AdvanceThrough(At(next) - 1);
            var sent = await EvidenceWatcher.TickAsync(DateTime.UtcNow);
            Assert.True(sent != null, string.Join("; ", EvidenceWatcher.HeldPairs().Select(p => p.LastRefusal)));
            Assert.True(await Take(Next(TransactionData.GetPool().FindOne(x => x.Hash == sent)!)));
            Assert.NotNull(SlashingEvidence.Row(DoubleKey(_voter, next)));
        }

        /// <summary>
        /// The watcher's finality store counts its rows in memory, read from disk when the store is opened: at the cap a new
        /// vote is compared but not kept, after a restart too, and once the window passes older votes a new one is kept again.
        /// </summary>
        [Fact]
        public async Task TheWatchersFinalityCap_HoldsAfterARestart()
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 4));
            EvidenceWatcher.MaxFinalityVotesForTests = 3;
            FinalityVote Vote(int i, long target) => new()
            {
                ChainId = ConsensusMessageFormatter.ChainIdAt(At(target)), SourceEpoch = F, SourceHash = Hash(9_000), TargetEpoch = target,
                TargetHash = Hash(10_000 + (int)target), TargetCommitment = Hash(20_000), Voter = $"xCapVoter{i:D3}",
            };
            for (var i = 0; i < 4; i++) EvidenceWatcher.SawFinalityVote(Vote(i, F + 2), "x");
            Assert.Equal(3, EvidenceWatcher.FinalityVotesHeldForTests().Kept);

            EvidenceWatcher.ForgetForTests();                     // a restart: the count is read from disk again
            EvidenceWatcher.SawFinalityVote(Vote(4, F + 2), "x");
            Assert.Equal(3, EvidenceWatcher.FinalityVotesHeldForTests().Kept);

            // The window passes the kept votes: room again.
            Globals.SigningRecordBlocks = Tip + 1 - At(F + 3);
            await EvidenceWatcher.TickAsync(DateTime.UtcNow);
            Assert.Equal(0, EvidenceWatcher.FinalityVotesHeldForTests().Kept);
            EvidenceWatcher.SawFinalityVote(Vote(5, F + 4), "x");
            Assert.Equal(1, EvidenceWatcher.FinalityVotesHeldForTests().Kept);
        }

        /// <summary>The watcher's store is sized for 512 voters, two texts each, for every target epoch in the window: 295,936 rows on mainnet.</summary>
        [Fact]
        public void TheWatchersFinalityStore_IsSizedForTheMostVotersOverTheWindow()
        {
            var prior = (Globals.SigningRecordBlocks, Globals.FinalityEpochBlocks);
            try
            {
                (Globals.SigningRecordBlocks, Globals.FinalityEpochBlocks) = (Globals.SigningRecordStandardBlocks, Globals.FinalityEpochStandardBlocks);
                Assert.Equal(512, EvidenceWatcher.MaxFinalityVoters);
                Assert.Equal(289, EvidenceWatcher.FinalityWindowEpochs);
                Assert.Equal(295_936, EvidenceWatcher.MaxFinalityVotes);
            }
            finally { (Globals.SigningRecordBlocks, Globals.FinalityEpochBlocks) = prior; }
        }
    }
}
