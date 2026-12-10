using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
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
    /// TM-S3: from EvidenceRecordHeight any account sends, with no fee, two conflicting signatures by one validator key: two
    /// V2 attestation texts at one height over different blocks that are not a released re-sign (rule D spec 4.1), or two V2
    /// election texts for one epoch and rung. Every node checks it from the two messages and chain data: the membership chain
    /// (the committee before the height, or the one its block seated; the electors of the election), the bond held at the
    /// message height, the chain and epoch the texts name, and the evidence table. One row per offence, at most sixteen per
    /// signer; a second evidence for an offence is a no-op in its block and refused in any later one. Driven through VerifyTX
    /// at admission and at a block's height, block validation and application (ValidateBlock, UpdateTreis), block building
    /// (ProcessTxPool), the raw route and the local route, for committees of three to five.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SlashingEvidenceTests : MembershipChainTestBase
    {
        private readonly (long Evidence, long V2, long VrfSeed) _prior = (Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height, Globals.VrfSeedHeight);
        private readonly Func<long, List<VBTCValidator>> _priorActiveAt = VrfSeed.ActiveAt;
        private readonly Func<string, long, bool> _priorEligible = VreeElection.ElectorEligible;
        private const string Genesis = "9a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9";
        private static readonly string Parent = new('a', 64);
        private static readonly string Other = new('3', 64);
        private static readonly string Epoch1 = new('e', 64);
        private CasterMembershipRecord _anchor = null!;
        private List<V> _members = new();

        public SlashingEvidenceTests()
        {
            Globals.EvidenceRecordHeight = H1;
            ConsensusMessageFormatter.UseGenesisForTests(Genesis);
            VreeElection.ClearCachesForTests();
        }

        public override void Dispose()
        {
            (Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height, Globals.VrfSeedHeight) = _prior;
            VrfSeed.ActiveAt = _priorActiveAt;
            VreeElection.ElectorEligible = _priorEligible;
            VreeElection.ClearCachesForTests();
            ConsensusMessageFormatter.ForgetGenesisForTests();
            base.Dispose();
        }

        /// <summary>
        /// The membership chain starts from a record of <paramref name="size"/> casters at block H1 + 1; every height above it is
        /// judged by it and signed in the V2 form. The casters and the signers hold bonds from block 1.
        /// </summary>
        private async Task StartTheChain(int size)
        {
            await Start();
            _members = Casters.Take(size).ToList();
            _anchor = Record(3, 50, "prev", _members, "Promotion", _members.Last().Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            Globals.SlashableMessageV2Height = Tip + 1;
            foreach (var v in Casters.Concat(Signers))
                Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1 });
        }

        private static void Bond(ValidatorBondRow row) =>
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(row);

        private static async Task<bool> Take(VfxBlock block) => await BlockValidatorService.ValidateBlock(Relayed(block), false);

        /// <summary>The next block with <paramref name="txs"/>, after its parent's time and certified by every member in the V2 text.</summary>
        private VfxBlock Next(params Transaction[] txs)
        {
            var block = NextBlock(null, null, txs);
            if (block.Timestamp <= Globals.LastBlock.Timestamp)
            {
                block.Timestamp = Globals.LastBlock.Timestamp + 1;
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            }
            var text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(block.Height), block.Height, block.Hash, block.Validator,
                block.PrevHash, block.Timestamp, Committee, new List<GaveUpEntry>(), AttestationV2.None));
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = _members.Select(m => new CasterAttestation
                {
                    CasterAddress = m.Address, Timestamp = TimeUtil.GetTime(), Text = text, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub),
                }).ToList(),
            };
            return block;
        }

        private async Task Advance(int blocks)
        {
            for (var i = 0; i < blocks; i++)
            {
                var since = DateTime.UtcNow.AddSeconds(-1);
                Assert.True(await Take(Next()), string.Join(", ", StepsSince(since)));
            }
        }

        // ── Messages ────────────────────────────────────────────────────────────────────────────────

        private static string Hash(int i) => i.ToString("x64");

        private string Committee => _anchor.RecordHash.ToLowerInvariant();

        /// <summary>A V2 attestation text at <paramref name="h"/> over block <paramref name="block"/>, naming <paramref name="gaveUp"/> as given up.</summary>
        private string Text(long h, int block, long time, string? committee = null, string? prev = null, string? chain = null, (int Block, int Time)[]? gaveUp = null) =>
            AttestationV2.Build(new AttestationV2Fields(chain ?? ConsensusMessageFormatter.ChainIdAt(h), h, Hash(block), Producer.Address, prev ?? Parent, time,
                committee ?? Committee, (gaveUp ?? Array.Empty<(int Block, int Time)>()).Select(g => new GaveUpEntry(Hash(g.Block), g.Time)).OrderBy(e => e.Hash, StringComparer.Ordinal).ToList(), AttestationV2.None));

        private static JObject SignedText(V by, string text, string? signedOver = null) => new()
        {
            ["Text"] = text, ["Signature"] = SignatureService.CreateSignature(signedOver ?? text, by.Key, by.Pub),
        };

        private static JObject Pair(V by, string a, string b) => new()
        {
            ["Kind"] = SlashingEvidence.AttestationKind, ["Signer"] = by.Address, ["A"] = SignedText(by, a), ["B"] = SignedText(by, b),
        };

        /// <summary>The evidence sent by <paramref name="from"/>, signed by it, as a wallet or the raw route sends it.</summary>
        private static Transaction Sent(V from, JObject evidence)
        {
            var tx = SlashingEvidence.BuildTransaction(from.Address, evidence);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>As <see cref="Sent"/>, with the sender's <paramref name="nonce"/>-th transaction (several in one block).</summary>
        private static Transaction SentAt(V from, JObject evidence, long nonce)
        {
            var tx = SlashingEvidence.BuildTransaction(from.Address, evidence);
            tx.Nonce = nonce;
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>Block validation's refusal of <paramref name="evidence"/> in the next block, or null when it takes it.</summary>
        private async Task<string?> Refusal(JObject evidence, long? at = null)
        {
            var (ok, why) = await Verify(Sent(Signers[0], evidence), at ?? Tip + 1);
            return ok ? null : why;
        }

        private static string Key(V culprit, long h) => SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.AttestationKind, h);

        // ── Attestations ────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task TwoAttestationsAtOneHeight_AreRecordedOncePerOffence_NoOpInTheirBlock_RefusedInALaterOne(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            var h = Tip - 1;
            var first = Sent(Signers[0], Pair(culprit, Text(h, 1, 1_000), Text(h, 2, 1_001)));
            Assert.Equal(0M, first.Fee);
            // Admission (the height it would be mined at) and the pool take it without a fee.
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(first);
            Assert.True(admitted, admittedWhy);
            Assert.True(MempoolEvictionUtility.ValidateMinimumFee(first).isValid);

            // A second evidence of the same offence (the culprit at h, other blocks) passes alone, and in the same block
            // changes nothing: the block is valid and the first is recorded.
            var second = Sent(Signers[2], Pair(culprit, Text(h, 3, 1_002), Text(h, 4, 1_003)));
            Assert.True((await Verify(second, Tip + 1)).Ok);
            Assert.True(await Take(Next(first, second)));
            var row = Assert.Single(SlashingEvidence.RowsFor(culprit.Address));
            Assert.Equal(Key(culprit, h), row.Key);
            Assert.Equal(first.Hash, row.TransactionHash);
            Assert.Equal(SlashingEvidence.AttestationKind, row.Kind);
            Assert.Equal(h, row.MessageHeight);
            Assert.Equal(Signers[0].Address, row.SubmittedBy);
            Assert.False(row.Burned);

            // In any later block the same offence is refused, at admission and in a block, and a block carrying it is refused.
            var third = Sent(Signers[3], Pair(culprit, Text(h, 5, 1_004), Text(h, 6, 1_005)));
            Assert.Contains("already recorded", (await TransactionValidatorService.VerifyTX(third)).Item2);
            Assert.False(await Take(Next(third)));

            // Another height is another offence. Nothing else changed: the bonds stand, and no sender paid anything.
            var other = Sent(Signers[3], Pair(culprit, Text(h - 1, 1, 1_000), Text(h - 1, 2, 1_001)));
            Assert.True(await Take(Next(other)));
            Assert.Equal(new[] { Key(culprit, h), Key(culprit, h - 1) }, SlashingEvidence.RowsFor(culprit.Address).Select(r => r.Key));
            Assert.Equal(0, ValidatorBond.Row(culprit.Address)!.ExitHeight);
            Assert.Equal(5_000M, StateData.GetSpecificAccountStateTrei(Signers[0].Address)!.Balance);
            Assert.Equal(5_000M, StateData.GetSpecificAccountStateTrei(Signers[3].Address)!.Balance);

            // The read route shows each offence.
            var read = JObject.Parse((string)((OkObjectResult)new ValidatorController().GetEvidence(culprit.Address).Result!).Value!);
            Assert.Equal(2, ((JArray)read["Evidence"]!).Count);
            Assert.Equal(first.Hash, read["Evidence"]![0]!["TransactionHash"]!.Value<string>());
        }

        /// <summary>Rule D spec 4.1: one case per row of its table, for committees of three to five.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task ThePairIsSlashableUnlessOneNamesTheOtherAtItsTime_WithOneParentAndOneCommittee(int size)
        {
            await StartTheChain(size);
            await Advance(2);
            var k = _members[0];
            var h = Tip;
            const string Released = "released re-sign";

            // Neither names the other.
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001))));
            // The later names the earlier at the earlier's time: exempt, whichever block hash sorts first.
            Assert.Contains(Released, await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) }))));
            Assert.Contains(Released, await Refusal(Pair(k, Text(h, 1, 2_000, gaveUp: new[] { (2, 1_500) }), Text(h, 2, 1_500))));
            // Named at another time than the named text's own.
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001, gaveUp: new[] { (1, 999) }))));
            // Out of order: the earlier names the later (no time it can write is the later's), or the two times are equal.
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000, gaveUp: new[] { (2, 999) }), Text(h, 2, 1_001))));
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_000, gaveUp: new[] { (1, 999) }))));
            // Mutual naming: one valid and one not.
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000, gaveUp: new[] { (2, 999) }), Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) }))));
            // Named and ordered, under another committee field or another parent.
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001, committee: Other, gaveUp: new[] { (1, 1_000) }))));
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001, prev: Other, gaveUp: new[] { (1, 1_000) }))));

            // Same block, different text: not evidence.
            Assert.Contains("same block", await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 1, 1_001))));
            // The pair is sent in one order: A's block hash below B's.
            Assert.Contains("canonical order", await Refusal(Pair(k, Text(h, 2, 1_001), Text(h, 1, 1_000))));

            // Malformed entries: the text does not parse, so it is never evidence.
            var good = Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000), (3, 999) });
            string Entries(string text, string list) => string.Join("|", text.Split('|').Select((f, i) => i == 8 ? list : f));
            foreach (var malformed in new[]
            {
                Entries(good, $"{Hash(3)}@999,{Hash(1)}@1000"),          // unsorted
                Entries(good, $"{Hash(1)}@1000,{Hash(1)}@1000"),         // repeated
                Entries(good, $"{Hash(2)}@1000"),                        // its own block
                Entries(good, $"{Hash(1)}@1001"),                        // at its own time
                Entries(good, string.Join(",", Enumerable.Range(4, 5).Select(i => $"{Hash(i)}@1")) ),   // five
                Entries(good, $"{Hash(1)}@01000"),                       // a second spelling of an integer
            })
                Assert.Contains("not a V2 attestation text", await Refusal(Pair(k, Text(h, 1, 1_000), malformed)));
        }

        [Fact]
        public async Task EvidenceIsRefused_OutsideTheChainsJudgement_TheWindow_TheBond_AndTheGate()
        {
            await StartTheChain(3);
            await Advance(3);
            var k = _members[0];
            var h = Tip - 1;
            JObject Good(long at = 0, string? chain = null) => Pair(k, Text(at == 0 ? h : at, 1, 1_000, chain: chain), Text(at == 0 ? h : at, 2, 1_001, chain: chain));
            Assert.Null(await Refusal(Good()));

            // Where the membership chain does not judge the height, or neither text names a committee of it with the signer on it.
            Globals.SlashableMessageV2Height = Globals.MembershipChainHeight;
            Assert.Contains("does not judge", await Refusal(Good(at: Globals.MembershipChainHeight)));
            Globals.SlashableMessageV2Height = Globals.MembershipChainHeight + 1;
            Assert.Contains("Neither attestation", await Refusal(Pair(k, Text(h, 1, 1_000, committee: Other), Text(h, 2, 1_001, committee: Other))));
            Assert.Contains("Neither attestation", await Refusal(Pair(k, Text(h, 1, 1_000, committee: AttestationV2.None), Text(h, 2, 1_001, committee: AttestationV2.None, gaveUp: new[] { (1, 1_000) }))));
            var outsider = Casters[4];
            Assert.Contains("Neither attestation", await Refusal(Pair(outsider, Text(h, 1, 1_000), Text(h, 2, 1_001))));
            // One acceptable text is enough.
            Assert.Null(await Refusal(Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001, committee: Other))));

            // Another chain, or another epoch of this one; two heights; below the V2 height.
            var chain = ConsensusMessageFormatter.ChainIdAt(h);
            Assert.Contains("another chain", await Refusal(Good(chain: chain[..chain.LastIndexOf(':')] + ":1")));
            Assert.Contains("another chain", await Refusal(Good(chain: "testnet" + chain[chain.IndexOf(':')..])));
            Assert.Contains("one height", await Refusal(Pair(k, Text(h, 1, 1_000), Text(h - 1, 2, 1_001))));
            Globals.SlashableMessageV2Height = h + 1;
            Assert.Contains("never taken", await Refusal(Good()));
            Globals.SlashableMessageV2Height = Globals.MembershipChainHeight + 1;

            // The window: at or below the carrying block, and at most WindowBlocks below it.
            Assert.Contains("above this block", await Refusal(Good(), at: h - 1));
            Assert.Null(await Refusal(Good(), at: h));
            Assert.Null(await Refusal(Good(), at: h + SlashingEvidence.WindowBlocks));
            Assert.Contains("too old", await Refusal(Good(), at: h + SlashingEvidence.WindowBlocks + 1));

            // Signatures: each text signed by the signer, over its own bytes.
            var otherKey = Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001));
            otherKey["B"] = SignedText(Casters[1], Text(h, 2, 1_001));
            Assert.Contains("not signed by", await Refusal(otherKey));
            var otherBytes = Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001));
            otherBytes["B"] = SignedText(k, Text(h, 2, 1_001), signedOver: Text(h, 2, 1_002));
            Assert.Contains("not signed by", await Refusal(otherBytes));
            var unread = Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001));
            unread["A"]!["Text"] = "VFX_ATTEST_V2|" + h;
            Assert.Contains("not a V2 attestation text", await Refusal(unread));

            // The bond, held at the message height: none, one started after it, one released; a span an earlier exit closed counts.
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(k.Address);
            Assert.Contains("held no validator bond", await Refusal(Good()));
            Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = h + 1 });
            Assert.Contains("held no validator bond", await Refusal(Good()));
            Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = 1, Released = true });
            Assert.Contains("held no validator bond", await Refusal(Good()));
            Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = h + 1, ClosedSpans = new() { new BondSpan { FundedSinceHeight = 1, ExitHeight = h - 1 } } });
            Assert.Null(await Refusal(Good()));
            Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = 1 });

            // The transaction: no fee, no amount, a known kind.
            var feePaying = SlashingEvidence.BuildTransaction(Signers[0].Address, Good());
            feePaying.Fee = 0.00002M;
            feePaying.Build();
            feePaying.Signature = SignatureService.CreateSignature(feePaying.Hash, Signers[0].Key, Signers[0].Pub);
            Assert.Contains("pays no fee", (await Verify(feePaying, Tip + 1)).Why);
            Assert.Contains("kind", await Refusal(new JObject { ["Kind"] = "Rumour", ["Signer"] = k.Address }));

            // Sixteen offences recorded against a signer: no more while nothing burns.
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection);
            for (var i = 0; i < SlashingEvidence.MaxRowsPerSigner; i++)
                rows.Insert(new ValidatorEvidenceRow { Key = SlashingEvidence.OffenceKey(k.Address, SlashingEvidence.AttestationKind, 1_000 + i), Address = k.Address, Kind = SlashingEvidence.AttestationKind });
            Assert.Contains("16 offences", await Refusal(Good()));
            rows.DeleteAll();

            // The gate: before the evidence height the type is refused, with or without a fee, and a block carrying it too.
            Globals.EvidenceRecordHeight = Tip + 2;
            // Before it evidence pays a fee like any transaction (the fee rules run before the evidence check), and a
            // fee-paying one meets the gate.
            Assert.Contains("Fee cannot be less than or equal to zero", await Refusal(Good()));
            Assert.Contains("evidence height", (await Verify(feePaying, Tip + 1)).Why);
            var evidence = Sent(Signers[0], Good());
            Assert.False(await Take(Next(evidence)));
            Assert.Empty(SlashingEvidence.AllRows());
            Globals.EvidenceRecordHeight = Tip + 1;
            Assert.True(await Take(Next(evidence)));
            Assert.Single(SlashingEvidence.AllRows());
        }

        /// <summary>
        /// Rule D spec 5: a text's committee field is held to G_h, the chain's committee before h, or E_h, the one this chain's
        /// block at h seated. A G_h member that signed twice under G_h is still accountable after the block at h seated another
        /// committee, a member of E_h only is accountable under E_h, and a key in both that signed under each is accountable.
        /// </summary>
        [Fact]
        public async Task TheCommitteeIsTheOneBeforeTheHeight_OrTheOneItsBlockSeated()
        {
            await StartTheChain(3);
            await Advance(3);
            var h = Tip - 1;
            // The block at h seated C2, C3 and C4 (a carried record, in force from that block).
            var seated = Record(_anchor.RecordSeq + 1, h, _anchor.RecordHash, new[] { Casters[2], Casters[3], Casters[4] }, CasterMembershipStore.BootstrapResetChangeType);
            DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(new MembershipChain.ChainRow
            {
                Id = h, BlockHash = BlockchainData.GetBlockByHeight(h)!.Hash, IsRun = false, Records = new List<CasterMembershipRecord> { seated },
            });
            MembershipChain.ResetForTests();
            Assert.Equal(seated.RecordHash, MembershipChain.ChainAt(h)![^1].RecordHash);
            var e = seated.RecordHash.ToLowerInvariant();

            Assert.Null(await Refusal(Pair(Casters[0], Text(h, 1, 1_000), Text(h, 2, 1_001))));
            Assert.Null(await Refusal(Pair(Casters[4], Text(h, 1, 1_000, committee: e), Text(h, 2, 1_001, committee: e))));
            Assert.Contains("Neither attestation", await Refusal(Pair(Casters[4], Text(h, 1, 1_000), Text(h, 2, 1_001))));
            Assert.Contains("Neither attestation", await Refusal(Pair(Casters[0], Text(h, 1, 1_000, committee: e), Text(h, 2, 1_001, committee: e))));
            // C2 sits in both: a block under each, even named and ordered, is two committees, so no exemption.
            Assert.Null(await Refusal(Pair(Casters[2], Text(h, 1, 1_000), Text(h, 2, 1_001, committee: e, gaveUp: new[] { (1, 1_000) }))));
            // An unknown record is no committee.
            Assert.Contains("Neither attestation", await Refusal(Pair(Casters[2], Text(h, 1, 1_000, committee: Other), Text(h, 2, 1_001, committee: Other))));
        }

        /// <summary>
        /// The producer judges evidence against its parent while building: evidence admitted before its offence was recorded is
        /// dropped from the next block and from the pool once another block records it, and two for one offence in one block
        /// make one row and a valid block.
        /// </summary>
        [Fact]
        public async Task EvidenceAdmittedBeforeItsOffenceWasRecorded_IsDroppedWhenTheNextBlockIsBuilt()
        {
            await StartTheChain(3);
            await Advance(3);
            var k = _members[1];
            var h = Tip - 1;
            var pool = TransactionData.GetPool();
            async Task Admit(Transaction tx)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, why);
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx); // as the node does on receipt
                Assert.Equal(TransactionRating.A, tx.TransactionRating);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var poolWhy), poolWhy);
            }

            var pending = Sent(Signers[0], Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001)));
            await Admit(pending);
            Assert.Contains(pending.Hash, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));

            // Another producer's block records the same offence first.
            Assert.True(await Take(Next(Sent(Signers[2], Pair(k, Text(h, 3, 1_002), Text(h, 4, 1_003))))));
            Assert.Single(SlashingEvidence.RowsFor(k.Address));
            Assert.DoesNotContain(pending.Hash, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));
            Assert.Null(pool.FindOne(x => x.Hash == pending.Hash));

            // Two pending for one offence: both go into the block, which is valid, and the second records nothing.
            var a = Sent(Signers[0], Pair(k, Text(h - 1, 1, 1_000), Text(h - 1, 2, 1_001)));
            var b = Sent(Signers[3], Pair(k, Text(h - 1, 3, 1_002), Text(h - 1, 4, 1_003)));
            await Admit(a);
            await Admit(b);
            var chosen = await TransactionData.ProcessTxPool();
            Assert.Contains(a.Hash, chosen.Select(t => t.Hash));
            Assert.Contains(b.Hash, chosen.Select(t => t.Hash));
            Assert.True(await Take(Next(chosen.ToArray())));
            Assert.Equal(2, SlashingEvidence.RowsFor(k.Address).Count);
            Assert.Contains(SlashingEvidence.Row(Key(k, h - 1))!.TransactionHash, new[] { a.Hash, b.Hash });
        }

        /// <summary>
        /// At h = H (the carrying block's own height) only G_h judges: the committee the carrying block seats is not known to
        /// the block that carries the evidence, so a signer only on it is named from H + 1. A G_h member is named at H.
        /// </summary>
        [Fact]
        public async Task AtTheCarryingHeight_TheCommitteeBeforeItJudges_AndTheOneItsBlockSeatedFromTheNext()
        {
            await StartTheChain(3);
            await Advance(3);
            var h = Tip - 1;
            var seated = Record(_anchor.RecordSeq + 1, h, _anchor.RecordHash, new[] { Casters[2], Casters[3], Casters[4] }, CasterMembershipStore.BootstrapResetChangeType);
            DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(new MembershipChain.ChainRow
            {
                Id = h, BlockHash = BlockchainData.GetBlockByHeight(h)!.Hash, IsRun = false, Records = new List<CasterMembershipRecord> { seated },
            });
            MembershipChain.ResetForTests();
            var e = seated.RecordHash.ToLowerInvariant();

            // G_h: at H and above.
            Assert.Null(await Refusal(Pair(Casters[0], Text(h, 1, 1_000), Text(h, 2, 1_001)), at: h));
            Assert.Null(await Refusal(Pair(Casters[0], Text(h, 1, 1_000), Text(h, 2, 1_001)), at: h + 1));
            // E_h only: not at H, from H + 1.
            Assert.Contains("Neither attestation", await Refusal(Pair(Casters[4], Text(h, 1, 1_000, committee: e), Text(h, 2, 1_001, committee: e)), at: h));
            Assert.Null(await Refusal(Pair(Casters[4], Text(h, 1, 1_000, committee: e), Text(h, 2, 1_001, committee: e)), at: h + 1));
        }

        /// <summary>
        /// An honest caster that re-signs twice at one height writes three texts, each later one naming every earlier block at
        /// that block's time: no two of them are evidence. A third text that names the second at another time is.
        /// </summary>
        [Fact]
        public async Task AnHonestChainOfThreeReSigns_HasNoSlashablePair()
        {
            await StartTheChain(3);
            await Advance(2);
            var k = _members[0];
            var h = Tip;
            var first = Text(h, 1, 1_000);
            var second = Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) });
            var third = Text(h, 3, 1_002, gaveUp: new[] { (1, 1_000), (2, 1_001) });
            foreach (var (a, b) in new[] { (first, second), (first, third), (second, third) })
                Assert.Contains("released re-sign", await Refusal(Pair(k, a, b)));

            var misdated = Text(h, 3, 1_002, gaveUp: new[] { (1, 1_000), (2, 999) });
            Assert.Contains("released re-sign", await Refusal(Pair(k, first, misdated)));
            Assert.Null(await Refusal(Pair(k, second, misdated)));
        }

        /// <summary>
        /// Seventeen offences by one signer in one block: each is judged against the state before the block and the block is
        /// valid; sixteen are recorded and the seventeenth changes nothing. In the next block an eighteenth is refused.
        /// </summary>
        [Fact]
        public async Task SeventeenOffencesInOneBlock_RecordSixteen()
        {
            await StartTheChain(3);
            await Advance(20);
            var k = _members[0];
            var heights = Enumerable.Range(0, SlashingEvidence.MaxRowsPerSigner + 1).Select(i => Tip - i).ToList();
            var txs = heights.Select((h, i) => SentAt(Signers[0], Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001)), i)).ToArray();
            Assert.True((await Verify(txs[0], Tip + 1)).Ok);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.True(await Take(Next(txs)), string.Join(", ", StepsSince(since)));
            var rows = SlashingEvidence.RowsFor(k.Address);
            Assert.Equal(SlashingEvidence.MaxRowsPerSigner, rows.Count);
            Assert.Equal(heights.Take(SlashingEvidence.MaxRowsPerSigner).Select(h => Key(k, h)).OrderBy(x => x, StringComparer.Ordinal),
                rows.Select(r => r.Key).OrderBy(x => x, StringComparer.Ordinal));
            var h18 = Tip - SlashingEvidence.MaxRowsPerSigner - 2;
            Assert.Contains("16 offences", await Refusal(Pair(k, Text(h18, 1, 1_000), Text(h18, 2, 1_001))));
        }

        /// <summary>
        /// A refused evidence costs no read of the membership chain or an election: a transaction signed by another key than
        /// its sender's, one from an address with no account, and one whose message is not signed by the signer it names
        /// are all refused before the chain is read; a good one reads it.
        /// </summary>
        [Fact]
        public async Task ARefusedEvidence_ReadsNoMembershipOrElection_BeforeTheSignaturesHold()
        {
            await StartTheChain(3);
            await Advance(12);
            var k = _members[0];
            var h = Tip - 1;
            var reads = 0;
            SlashingEvidence.BeforeChainReadForTests = () => reads++;
            try
            {
                var good = Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001));

                var forged = Sent(Signers[0], good);
                forged.Signature = SignatureService.CreateSignature(forged.Hash, Signers[1].Key, Signers[1].Pub);
                Assert.False((await Verify(forged, Tip + 1)).Ok);
                var nobody = NewKey();
                Assert.Contains("new account", (await Verify(Sent(nobody, good), Tip + 1)).Why);
                var unsigned = Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001));
                unsigned["B"] = SignedText(Casters[1], Text(h, 2, 1_001));
                Assert.Contains("not signed by", await Refusal(unsigned));
                Assert.Equal(0, reads);

                // Elections: a record not signed by the signer reads no epoch.
                var stall = Tip - 2;
                ElectionsFrom(stall);
                var ra = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC3");
                var rb = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC4");
                var badRecord = TwoRecords(Signers[1], ra, rb);
                badRecord["B"] = SignedRecord(Signers[2], rb);
                Assert.Contains("not signed by", await Refusal(badRecord));
                Assert.Equal(0, reads);

                Assert.Null(await Refusal(good));
                Assert.Equal(1, reads);
            }
            finally
            {
                SlashingEvidence.BeforeChainReadForTests = null;
            }
        }

        /// <summary>
        /// G_h and E_h as the evidence check reads them (through fewer cached keys) are the membership chain's at every height,
        /// across a carried record and a run, for windows that reach below every change and that start just under h.
        /// </summary>
        [Fact]
        public async Task TheCommitteesTheCheckReads_AreTheMembershipChainsAtEveryHeight()
        {
            await StartTheChain(3);
            await Advance(8);
            var carriedAt = Tip - 5;
            var runAt = Tip - 2;
            var seated = Record(_anchor.RecordSeq + 1, carriedAt, _anchor.RecordHash, new[] { Casters[2], Casters[3], Casters[4] }, CasterMembershipStore.BootstrapResetChangeType);
            var promoted = Record(seated.RecordSeq + 1, runAt, seated.RecordHash, new[] { Casters[1], Casters[3], Casters[4] }, "Promotion", Casters[1].Address);
            var rows = DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain");
            rows.Upsert(new MembershipChain.ChainRow { Id = carriedAt, BlockHash = BlockchainData.GetBlockByHeight(carriedAt)!.Hash, IsRun = false, Records = new() { seated } });
            rows.Upsert(new MembershipChain.ChainRow { Id = runAt, BlockHash = BlockchainData.GetBlockByHeight(runAt)!.Hash, IsRun = true, Records = new() { promoted } });
            MembershipChain.ResetForTests();

            var priorWindow = Globals.SigningRecordBlocks;
            try
            {
                foreach (var window in new[] { priorWindow, 3L, 1L })
                {
                    Globals.SigningRecordBlocks = window;
                    for (var height = Globals.MembershipChainHeight; height <= Tip + 1; height++)
                        for (var h = Math.Max(Globals.MembershipChainHeight - 1, height - window); h <= height; h++)
                        {
                            var before = MembershipChain.ChainBefore(h);
                            var governing = before == null || before.Count == 0 ? null : before[^1];
                            var seatedHere = governing != null && h < height && MembershipChain.ChainAt(h) is { Count: > 0 } at
                                && !string.Equals(at[^1].RecordHash, governing.RecordHash, StringComparison.OrdinalIgnoreCase) ? at[^1] : null;
                            var (g, e) = SlashingEvidence.CommitteesAt(h, height);
                            Assert.True(governing?.RecordHash == g?.RecordHash, $"G at h {h}, height {height}, window {window}");
                            Assert.True(seatedHere?.RecordHash == e?.RecordHash, $"E at h {h}, height {height}, window {window}");
                        }
                }
            }
            finally
            {
                Globals.SigningRecordBlocks = priorWindow;
            }
            // The heights the carried record and the run change it at are read: G_h moves at each.
            Assert.Equal(_anchor.RecordHash, SlashingEvidence.CommitteesAt(carriedAt, Tip + 1).Governing!.RecordHash);
            Assert.Equal(seated.RecordHash, SlashingEvidence.CommitteesAt(carriedAt, Tip + 1).Seated!.RecordHash);
            Assert.Equal(seated.RecordHash, SlashingEvidence.CommitteesAt(runAt, Tip + 1).Governing!.RecordHash);
            Assert.Equal(promoted.RecordHash, SlashingEvidence.CommitteesAt(runAt + 1, Tip + 1).Governing!.RecordHash);
        }

        /// <summary>
        /// A block carries the signer's registration after its exit wait, then evidence of an offence it signed under the old
        /// bond. Block validation judges the evidence against the state before the block (the old bond, in its row), and the
        /// apply after the registration (the old bond, as a span the registration closed): the same answer, so it is recorded.
        /// The old bond was never seen funded: the span is kept from the block that started it.
        /// </summary>
        [Fact]
        public async Task ARegistrationBeforeTheEvidenceInOneBlock_LeavesTheOffenceRecorded()
        {
            await StartTheChain(3);
            await Advance(4);
            var k = _members[0];
            var h = Tip - 2;
            const int exitWait = ValidatorBond.ExitWaitBlocks;
            var priorBondHeight = Globals.ValidatorBondHeight;
            var priorWindow = Globals.SigningRecordBlocks;
            try
            {
                // Bonded at block 1, never seen funded, exited at h - 1: the stake is held until h - 1 + the wait.
                Bond(new ValidatorBondRow { Address = k.Address, BondedAtHeight = 1, ExitHeight = h - 1 });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 5_000M, Nonce = 0 });
                Globals.SigningRecordBlocks = exitWait + 10;
                var carrying = h - 1 + exitWait;   // the first block after the wait: the registration starts a new bond
                var evidence = Sent(Signers[0], Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001)));
                Assert.True((await Verify(evidence, carrying)).Ok);

                var register = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = k.Address, ToAddress = k.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = k.Address, IPAddress = "8.8.8.8", FrostPublicKey = k.Pub, IsS3C = false }),
                };
                register.Build();
                register.Signature = SignatureService.CreateSignature(register.Hash, k.Key, k.Pub);
                // The bonds' rules run from this block (the seeding of the others changes nothing here).
                Globals.ValidatorBondHeight = carrying;
                await Apply(carrying, register, evidence);

                var bond = ValidatorBond.Row(k.Address)!;
                Assert.Equal(carrying, bond.BondedAtHeight);
                var span = Assert.Single(bond.ClosedSpans);
                Assert.Equal((1L, h - 1, 0L), (span.BondedAtHeight, span.ExitHeight, span.FundedSinceHeight));
                Assert.Equal(Key(k, h), Assert.Single(SlashingEvidence.RowsFor(k.Address)).Key);
            }
            finally
            {
                Globals.ValidatorBondHeight = priorBondHeight;
                Globals.SigningRecordBlocks = priorWindow;
            }
        }

        // ── Election records ────────────────────────────────────────────────────────────────────────

        private static CasterMembershipRecord Election(long effective, string epoch, int rung, params string[] casters) => new()
        {
            RecordSeq = 7, EffectiveFromHeight = effective, PrevRecordHash = new string('c', 64), ChangeType = VreeElection.EmergencyElectionChangeType,
            EpochHash = epoch, Rung = rung, SchemeVersion = 1, LapseHeight = effective + VreeElection.TermBlocks,
            Casters = casters.Select(c => new CasterInfo { Address = c, PeerIP = "10.0.0.1", PublicKey = "04" }).ToList(),
        };

        private static JObject SignedRecord(V by, CasterMembershipRecord r) => new()
        {
            ["Record"] = JObject.FromObject(r), ["Signature"] = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(r), by.Key, by.Pub),
        };

        private static JObject TwoRecords(V by, CasterMembershipRecord a, CasterMembershipRecord b) => new()
        {
            ["Kind"] = SlashingEvidence.ElectionKind, ["Signer"] = by.Address, ["A"] = SignedRecord(by, a), ["B"] = SignedRecord(by, b),
        };

        /// <summary>
        /// Elections stall at <paramref name="stall"/> on this chain: every validator active from block 1, aged, and the epoch
        /// anchored at block 10. The committee in force (the anchor's) is not among the electors.
        /// </summary>
        private void ElectionsFrom(long stall)
        {
            Globals.VrfSeedHeight = stall;
            Assert.NotNull(VrfSeed.SeedMaterialAt(VrfSeed.AnchorHeight(stall)));
            VrfSeed.ActiveAt = _ => Signers.Concat(Casters).Select(v => new VBTCValidator { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", RegistrationBlockHeight = 1, IsActive = true }).ToList();
            VreeElection.ElectorEligible = (_, _) => true;
            VreeElection.ClearCachesForTests();
        }

        /// <summary>
        /// Two V2 election texts for one epoch and rung by an elector of this chain's election: recorded once per epoch and
        /// rung, its bond judged at the election's bond height. A sitting committee member is no elector. The text holds no IP
        /// or key, so a copy differing only there is the same record; any field the chain acts on makes another.
        /// </summary>
        [Fact]
        public async Task TwoElectionTextsForOneRung_FromAnElectorOfThisChainsElection_AreRecordedOncePerRung()
        {
            await StartTheChain(3);
            await Advance(12);
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var effective = stall + 1;
            var culprit = Signers[1];
            CasterMembershipRecord Rec(int rung, params string[] casters) => Election(effective, Epoch1, rung, casters);
            var a = Rec(0, "xC1", "xC2", "xC3");
            var b = Rec(0, "xC1", "xC2", "xC4");

            Assert.Null(await Refusal(TwoRecords(culprit, a, b)));
            // A member of the committee the election replaces is no elector of it, and an address that is no validator neither.
            Assert.Contains("not an elector", await Refusal(TwoRecords(Casters[0], a, b)));
            // An address that never held a bond is refused before the election is read.
            Assert.Contains("held no validator bond", await Refusal(TwoRecords(Producer, a, b)));
            // The bond is judged at the election's bond height (the stall).
            Bond(new ValidatorBondRow { Address = Signers[2].Address, BondedAtHeight = stall + 1 });
            Assert.Contains($"held no validator bond at block {stall}", await Refusal(TwoRecords(Signers[2], a, b)));
            // A record taking effect above the carrying block is not taken.
            Assert.Contains("above this block", await Refusal(TwoRecords(culprit, a, b), at: effective - 1));

            // The same casters at other IPs and keys, in another order: one text, so one signature, not two.
            var moved = Rec(0, "xC3", "xC2", "xC1");
            foreach (var c in moved.Casters) { c.PeerIP = "10.9.9.9"; c.PublicKey = "04ff"; }
            Assert.Equal(CasterMembershipStore.CanonicalPayload(a), CasterMembershipStore.CanonicalPayload(moved));
            Assert.Contains("same record", await Refusal(TwoRecords(culprit, a, moved)));
            // The same casters under another signed field (a later lapse): two texts for one rung.
            var later = Rec(0, "xC1", "xC2", "xC3");
            later.LapseHeight += 1;
            Assert.Null(await Refusal(TwoRecords(culprit, a, later)));
            Assert.Contains("one epoch and rung", await Refusal(TwoRecords(culprit, a, Rec(1, "xC1", "xC2", "xC4"))));
            var notElection = Rec(0, "xC1", "xC2", "xC5");
            notElection.ChangeType = "Rotation";
            Assert.Contains("two election records", await Refusal(TwoRecords(culprit, a, notElection)));
            var holdA = Election(effective, "", 0, "xC1", "xC2", "xC3");
            holdA.ChangeType = VreeElection.MaintenanceHoldChangeType;
            var holdB = Election(effective, "", 0, "xC1", "xC2", "xC3");
            holdB.ChangeType = VreeElection.MaintenanceHoldChangeType;
            holdB.RecordSeq = 8;
            Assert.Contains("two election records", await Refusal(TwoRecords(culprit, holdA, holdB)));
            // A signature over the record's pre-V2 payload is not one over its V2 text, and a record outside the grammar is unread.
            var oldForm = TwoRecords(culprit, a, b);
            var oldPayload = ConsensusMessageFormatter.FormatCasterMembershipV1(b.RecordSeq, b.EffectiveFromHeight, b.PrevRecordHash, b.ChangeType, b.ChangedAddress,
                b.Casters.OrderBy(c => c.Address, StringComparer.Ordinal).Select(c => (c.Address, c.PeerIP, c.PublicKey))) + VreeElection.PayloadSuffix(b);
            oldForm["B"]!["Signature"] = SignatureService.CreateSignature(oldPayload, culprit.Key, culprit.Pub);
            Assert.Contains("not signed by", await Refusal(oldForm));
            var unreadable = Rec(0, "xC1", "xC2", "xC4");
            unreadable.PrevRecordHash = "prev-record";
            var unreadableEvidence = TwoRecords(culprit, a, b);
            unreadableEvidence["B"]!["Record"] = JObject.FromObject(unreadable);
            Assert.Contains("cannot be read", await Refusal(unreadableEvidence));
            Globals.SlashableMessageV2Height = effective + 1;
            Assert.Contains("never taken", await Refusal(TwoRecords(culprit, a, b)));
            Globals.SlashableMessageV2Height = Globals.MembershipChainHeight + 1;

            // Recorded once per epoch and rung; the height recorded is the record's, however the sender spelled its fields.
            var evidence = TwoRecords(culprit, a, b);
            foreach (var side in new[] { "A", "B" })
            {
                var r = (JObject)evidence[side]!["Record"]!;
                r["effectiveFromHeight"] = r["EffectiveFromHeight"];
                r.Remove("EffectiveFromHeight");
            }
            await Apply(Tip + 1, Sent(Signers[0], evidence));
            var row = Assert.Single(SlashingEvidence.RowsFor(culprit.Address));
            Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, Epoch1, 0), row.Key);
            Assert.Equal(SlashingEvidence.ElectionKind, row.Kind);
            Assert.Equal(effective, row.MessageHeight);
            Assert.Contains("already recorded", await Refusal(TwoRecords(culprit, a, later)));
            Assert.Null(await Refusal(TwoRecords(culprit, Rec(1, "xC1", "xC2", "xC3"), Rec(1, "xC1", "xC2", "xC4"))));
        }

        /// <summary>
        /// Evidence about a past election reads its epoch off the live election's caches: the epoch a live election built is
        /// still served from its cache after the evidence check built another.
        /// </summary>
        [Fact]
        public async Task ElectionEvidence_LeavesTheLiveElectionsCachedEpoch()
        {
            await StartTheChain(3);
            await Advance(12);
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var scans = 0;
            var active = VrfSeed.ActiveAt;
            VrfSeed.ActiveAt = height => { scans++; return active(height); };
            var committee = _members.Select(m => m.Address).ToHashSet(StringComparer.Ordinal);

            Assert.NotNull(VreeElection.EpochForStall(Tip, Globals.LastBlock.Hash, committee));
            var live = scans;
            Assert.NotNull(VreeElection.EpochForStall(Tip, Globals.LastBlock.Hash, committee));
            Assert.Equal(live, scans);   // served from the cache

            var a = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC3");
            var b = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC4");
            Assert.Null(await Refusal(TwoRecords(Signers[1], a, b)));
            Assert.True(scans > live);   // the evidence's election was read

            var afterEvidence = scans;
            Assert.NotNull(VreeElection.EpochForStall(Tip, Globals.LastBlock.Hash, committee));
            Assert.Equal(afterEvidence, scans);   // the live epoch is still cached
        }

        // ── Routes ──────────────────────────────────────────────────────────────────────────────────

        /// <summary>The raw route (a pre-signed transaction) and the local route (this node's wallet signs) hold the same rules.</summary>
        [Fact]
        public async Task TheRawAndLocalPaths_HoldTheSameRules()
        {
            await StartTheChain(3);
            await Advance(2);
            var k = _members[2];
            var h = Tip;

            async Task<JObject> Raw(Transaction tx)
            {
                var envelope = JObject.Parse(JsonConvert.SerializeObject(tx));
                envelope["Data"] = "__DATA__";
                var text = envelope.ToString(Formatting.None).Replace("\"__DATA__\"", tx.Data);
                var body = System.Text.Json.JsonSerializer.Deserialize<object>(text, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                return JObject.Parse(await new TXV1Controller().SendRawTransaction(body));
            }
            var refusedRaw = await Raw(Sent(Signers[0], Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) }))));
            Assert.Equal("Fail", refusedRaw["Result"]!.Value<string>());
            var good = Sent(Signers[0], Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001)));
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(good);
            Assert.True(admitted, admittedWhy);
            var acceptedRaw = await Raw(good);
            Assert.True("Success" == acceptedRaw["Result"]!.Value<string>(), acceptedRaw.ToString());

            AccountData.GetAccounts().InsertSafe(new Account { Address = Signers[2].Address, PublicKey = Signers[2].Pub, PrivateKey = Signers[2].Key.secret.ToString("x") });
            async Task<JObject> Local(JObject evidence) =>
                JObject.Parse((string)((ObjectResult)(await new ValidatorController().SubmitEvidence(new JObject { ["FromAddress"] = Signers[2].Address, ["Evidence"] = evidence })).Result!).Value!);
            var refusedLocal = await Local(Pair(_members[0], Text(h, 1, 1_000), Text(h, 1, 1_001)));
            Assert.False(refusedLocal["Success"]!.Value<bool>());
            Assert.Contains("same block", refusedLocal["Message"]!.Value<string>());
            // The local route puts the pair in the order a block takes (A's block hash below B's) for its caller.
            var acceptedLocal = await Local(Pair(_members[0], Text(h, 2, 1_001), Text(h, 1, 1_000)));
            Assert.True(acceptedLocal["Success"]!.Value<bool>(), acceptedLocal.ToString());
            var sent = TransactionData.GetPool().FindOne(x => x.Hash == acceptedLocal["Hash"]!.Value<string>());
            Assert.NotNull(sent);
            Assert.Equal(Text(h, 1, 1_000), JObject.Parse(sent!.Data!)["A"]!["Text"]!.Value<string>());
        }
    }
}
