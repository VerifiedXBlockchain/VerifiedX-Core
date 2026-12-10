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
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-S3: from EvidenceRecordHeight any account sends, with the normal fee, two conflicting signatures by one validator
    /// key: two attestations at one height of different blocks, or two election records for one epoch and rung. Every node
    /// checks it from the evidence and the bond row alone; the first against an address is recorded and nothing else
    /// changes. Driven through VerifyTX at the block's height, block application (UpdateTreis), the raw route and the local
    /// route.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SlashingEvidenceTests : BtcAttestTestBase
    {
        private readonly (long, long) _prior = (Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height);
        private const string Genesis = "9a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9";
        private static readonly string Epoch1 = new('e', 64);

        public SlashingEvidenceTests() : base(realMainnetRules: false)
        {
            Globals.EvidenceRecordHeight = H1;
            Globals.SlashableMessageV2Height = 0;
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 0, Hash = Genesis, Transactions = new List<Transaction>() });
            ConsensusMessageFormatter.ForgetGenesisForTests();
            foreach (var v in Signers)
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1 });
        }

        public override void Dispose()
        {
            (Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height) = _prior;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            base.Dispose();
        }

        private static JObject Attested(V by, long height, string hash, bool v1 = false) => new()
        {
            ["BlockHash"] = hash, ["Winner"] = "xWinner", ["PrevHash"] = "prev",
            ["Signature"] = SignatureService.CreateSignature(v1
                ? ConsensusMessageFormatter.FormatAttestationV1(height, hash, "xWinner", "prev")
                : ConsensusMessageFormatter.FormatAttestationV2(height, hash, "xWinner", "prev"), by.Key, by.Pub),
        };

        private static JObject TwoAttestations(V by, long height, string hashA = "aa", string hashB = "bb", bool v1 = false) => new()
        {
            ["Kind"] = SlashingEvidence.AttestationKind, ["Signer"] = by.Address, ["Height"] = height,
            ["A"] = Attested(by, height, hashA, v1), ["B"] = Attested(by, height, hashB, v1),
        };

        private static CasterMembershipRecord Record(string epoch, int rung, params string[] casters) => new()
        {
            RecordSeq = 7, EffectiveFromHeight = H1, PrevRecordHash = new string('c', 64), ChangeType = VreeElection.EmergencyElectionChangeType,
            EpochHash = epoch, Rung = rung, SchemeVersion = 1, LapseHeight = H1 + VreeElection.TermBlocks, Casters = casters.Select(c => new CasterInfo { Address = c, PeerIP = "10.0.0.1", PublicKey = "04" }).ToList(),
        };

        private static JObject Signed(V by, CasterMembershipRecord r) => new()
        {
            ["Record"] = JObject.FromObject(r), ["Signature"] = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(r), by.Key, by.Pub),
        };

        private static JObject TwoRecords(V by, CasterMembershipRecord a, CasterMembershipRecord b) => new()
        {
            ["Kind"] = SlashingEvidence.ElectionKind, ["Signer"] = by.Address, ["A"] = Signed(by, a), ["B"] = Signed(by, b),
        };

        /// <summary>The evidence sent by <paramref name="from"/>, signed by it, as a wallet or the raw route sends it.</summary>
        private static Transaction Sent(V from, JObject evidence)
        {
            var tx = SlashingEvidence.BuildTransaction(from.Address, evidence);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        [Fact]
        public async Task TwoAttestationsAtOneHeight_AreRecorded_AndOnlyTheFirstAgainstAnAddress()
        {
            await Start();
            var culprit = Signers[1];
            var evidence = Sent(Signers[0], TwoAttestations(culprit, H1 - 5));
            var (ok, why) = await Verify(evidence, H1 + 1);
            Assert.True(ok, why);

            // A second evidence against the same validator in the same block: each passed alone, the first is recorded.
            var again = Sent(Signers[2], TwoAttestations(culprit, H1 - 4, "cc", "dd"));
            Assert.True((await Verify(again, H1 + 1)).Ok);
            await Apply(H1 + 1, evidence, again);
            var row = SlashingEvidence.Row(culprit.Address)!;
            Assert.Equal(evidence.Hash, row.TransactionHash);
            Assert.Equal(SlashingEvidence.AttestationKind, row.Kind);
            Assert.Equal(H1 - 5, row.MessageHeight);
            Assert.Equal(Signers[0].Address, row.SubmittedBy);

            // From then on, refused; nothing else changed: the bond is as it was, and the sender paid the fee only.
            var third = Sent(Signers[3], TwoAttestations(culprit, H1 - 3, "ee", "ff"));
            Assert.Contains("already recorded", (await Verify(third, H1 + 2)).Why);
            Assert.Equal(0, ValidatorBond.Row(culprit.Address)!.ExitHeight);
            Assert.Equal(5_000M - evidence.Fee, StateData.GetSpecificAccountStateTrei(Signers[0].Address)!.Balance);

            // The read route shows it.
            var read = JObject.Parse((string)((OkObjectResult)new ValidatorController().GetEvidence(culprit.Address).Result!).Value!);
            Assert.Equal(evidence.Hash, read["Evidence"]![0]!["TransactionHash"]!.Value<string>());
        }

        [Fact]
        public async Task WhatIsNotEvidence_IsRefused()
        {
            await Start();
            var culprit = Signers[1];
            async Task<string> Why(JObject e, long at = H1 + 1) => (await Verify(Sent(Signers[0], e), at)).Why;

            Assert.Contains("same block", await Why(TwoAttestations(culprit, H1 - 5, "aa", "AA")));        // one block, two spellings
            Assert.Contains("form that names this chain", await Why(TwoAttestations(culprit, H1 - 5, v1: true)));  // an old-format message
            Assert.Contains("too old", await Why(TwoAttestations(culprit, H1 - 5), at: H1 - 5 + SlashingEvidence.WindowBlocks + 1));
            Assert.Contains("no validator bond", await Why(TwoAttestations(Unfunded, H1 - 5)));
            var forged = TwoAttestations(culprit, H1 - 5);
            forged["B"] = Attested(Signers[2], H1 - 5, "bb");                                              // B signed by another key
            Assert.Contains("not signed by", await Why(forged));
            Assert.Contains("kind", await Why(new JObject { ["Kind"] = "Rumour", ["Signer"] = culprit.Address }));

            // An old-format message below the height the form names the chain is never taken either.
            Globals.SlashableMessageV2Height = H1;
            Assert.Contains("never taken", await Why(TwoAttestations(culprit, H1 - 5)));
            Globals.SlashableMessageV2Height = 0;

            // Before the evidence height, the type is refused outright.
            Globals.EvidenceRecordHeight = H1 + 10;
            Assert.Contains("evidence height", await Why(TwoAttestations(culprit, H1 - 5)));
        }

        [Fact]
        public async Task TwoElectionRecordsForOneRung_AreEvidence_OtherRungsAndTheSameRecordAreNot()
        {
            await Start();
            var culprit = Signers[1];
            var a = Record(Epoch1, 0, "xC1", "xC2", "xC3");
            var b = Record(Epoch1, 0, "xC1", "xC2", "xC4");
            var (ok, why) = await Verify(Sent(Signers[0], TwoRecords(culprit, a, b)), H1 + 1);
            Assert.True(ok, why);

            Assert.Contains("one epoch and rung", (await Verify(Sent(Signers[0], TwoRecords(culprit, a, Record(Epoch1, 1, "xC1", "xC2", "xC4"))), H1 + 1)).Why);
            Assert.Contains("same record", (await Verify(Sent(Signers[0], TwoRecords(culprit, a, Record(Epoch1, 0, "xC1", "xC2", "xC3"))), H1 + 1)).Why);
            var notElection = Record(Epoch1, 0, "xC1", "xC2", "xC5");
            notElection.ChangeType = "Rotation";
            Assert.Contains("two election records", (await Verify(Sent(Signers[0], TwoRecords(culprit, a, notElection)), H1 + 1)).Why);

            // Two maintenance holds an honest validator signed (no epoch, every one at rung 0) are not one rung signed twice.
            var holdA = Record("", 0, "xC1", "xC2", "xC3");
            holdA.ChangeType = VreeElection.MaintenanceHoldChangeType;
            var holdB = Record("", 0, "xC1", "xC2", "xC3");
            holdB.ChangeType = VreeElection.MaintenanceHoldChangeType;
            holdB.RecordSeq = 8;
            Assert.Contains("two election records", (await Verify(Sent(Signers[0], TwoRecords(culprit, holdA, holdB)), H1 + 1)).Why);

            // A record's fields spelled in another case are read as the check reads them: the height recorded is the record's.
            var evidence = TwoRecords(culprit, a, b);
            foreach (var side in new[] { "A", "B" })
            {
                var r = (JObject)evidence[side]!["Record"]!;
                r["effectiveFromHeight"] = r["EffectiveFromHeight"];
                r.Remove("EffectiveFromHeight");
            }
            var (casedOk, casedWhy) = await Verify(Sent(Signers[0], evidence), H1 + 1);
            Assert.True(casedOk, casedWhy);
            await Apply(H1 + 1, Sent(Signers[0], evidence));
            var row = SlashingEvidence.Row(culprit.Address)!;
            Assert.Equal(SlashingEvidence.ElectionKind, row.Kind);
            Assert.Equal(H1, row.MessageHeight);
        }

        /// <summary>
        /// From the V2 height an election record is signed as the V2 election text, and the offence is two different texts for
        /// one epoch and rung: IPs and keys are not in the text, so a copy that differs only there is one record, while any
        /// field the chain acts on (a later lapse, another parent on another fork) makes another record.
        /// </summary>
        [Fact]
        public async Task TwoV2RecordsForOneRung_ConflictByTheirTexts_NeverByIpsOrKeys()
        {
            await Start();
            var culprit = Signers[1];
            async Task<(bool Ok, string Why)> Check(JObject evidence) => await Verify(Sent(Signers[0], evidence), H1 + 1);
            var a = Record(Epoch1, 0, "xC1", "xC2", "xC3");

            // The same casters at other IPs and keys, listed in another order: one text, so one signature, not two.
            var moved = Record(Epoch1, 0, "xC3", "xC2", "xC1");
            foreach (var c in moved.Casters) { c.PeerIP = "10.9.9.9"; c.PublicKey = "04ff"; }
            Assert.Equal(CasterMembershipStore.CanonicalPayload(a), CasterMembershipStore.CanonicalPayload(moved));
            Assert.Contains("same record", (await Check(TwoRecords(culprit, a, moved))).Why);

            // The same casters under another signed field (a later lapse, as one rung signed on two forks gives): two texts
            // for one rung, which an honest elector never signs, so the offence.
            var later = Record(Epoch1, 0, "xC1", "xC2", "xC3");
            later.LapseHeight += 1;
            Assert.NotEqual(CasterMembershipStore.CanonicalPayload(a), CasterMembershipStore.CanonicalPayload(later));
            var (laterOk, laterWhy) = await Check(TwoRecords(culprit, a, later));
            Assert.True(laterOk, laterWhy);

            // Another caster set for the rung is the offence, whatever IPs either carries.
            var other = Record(Epoch1, 0, "xC1", "xC2", "xC4");
            foreach (var c in other.Casters) c.PeerIP = "10.9.9.9";
            var (ok, why) = await Check(TwoRecords(culprit, a, other));
            Assert.True(ok, why);

            // A signature over the record's pre-V2 payload is not one over its V2 text.
            var oldForm = TwoRecords(culprit, a, other);
            var oldPayload = ConsensusMessageFormatter.FormatCasterMembershipV1(other.RecordSeq, other.EffectiveFromHeight, other.PrevRecordHash, other.ChangeType, other.ChangedAddress,
                other.Casters.OrderBy(c => c.Address, StringComparer.Ordinal).Select(c => (c.Address, c.PeerIP, c.PublicKey))) + VreeElection.PayloadSuffix(other);
            oldForm["B"]!["Signature"] = SignatureService.CreateSignature(oldPayload, culprit.Key, culprit.Pub);
            Assert.Contains("not signed by", (await Check(oldForm)).Why);

            // A record outside the text's grammar cannot be read.
            var unreadable = Record(Epoch1, 0, "xC1", "xC2", "xC4");
            unreadable.PrevRecordHash = "prev-record";
            var unreadableEvidence = TwoRecords(culprit, a, other);
            unreadableEvidence["B"]!["Record"] = JObject.FromObject(unreadable);
            Assert.Contains("cannot be read", (await Check(unreadableEvidence)).Why);

            // Below the height no election record is evidence.
            Globals.SlashableMessageV2Height = H1 + 1;
            Assert.Contains("never taken", (await Check(TwoRecords(culprit, a, other))).Why);
        }

        /// <summary>The raw route (a pre-signed transaction) and the local route (this node's wallet signs) hold the same rules.</summary>
        [Fact]
        public async Task TheRawAndLocalPaths_HoldTheSameRules()
        {
            await Start();
            var culprit = Signers[1];
            Globals.LastBlock = new VfxBlock { Height = H1, Hash = "b" + H1 };

            async Task<JObject> Raw(Transaction tx)
            {
                var envelope = JObject.Parse(JsonConvert.SerializeObject(tx));
                envelope["Data"] = "__DATA__";
                var text = envelope.ToString(Formatting.None).Replace("\"__DATA__\"", tx.Data);
                var body = System.Text.Json.JsonSerializer.Deserialize<object>(text, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                return JObject.Parse(await new TXV1Controller().SendRawTransaction(body));
            }
            var refusedRaw = await Raw(Sent(Signers[0], TwoAttestations(culprit, H1 - 5, v1: true)));
            Assert.Equal("Fail", refusedRaw["Result"]!.Value<string>());
            var good = Sent(Signers[0], TwoAttestations(culprit, H1 - 5));
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(good);
            Assert.True(admitted, admittedWhy);
            var acceptedRaw = await Raw(good);
            Assert.True("Success" == acceptedRaw["Result"]!.Value<string>(), acceptedRaw.ToString());

            AccountData.GetAccounts().InsertSafe(new Account { Address = Signers[2].Address, PublicKey = Signers[2].Pub, PrivateKey = Signers[2].Key.secret.ToString("x") });
            async Task<JObject> Local(JObject evidence) =>
                JObject.Parse((string)((ObjectResult)(await new ValidatorController().SubmitEvidence(new JObject { ["FromAddress"] = Signers[2].Address, ["Evidence"] = evidence })).Result!).Value!);
            var refusedLocal = await Local(TwoAttestations(Signers[3], H1 - 5, "aa", "aa"));
            Assert.False(refusedLocal["Success"]!.Value<bool>());
            Assert.Contains("same block", refusedLocal["Message"]!.Value<string>());
            var acceptedLocal = await Local(TwoAttestations(Signers[3], H1 - 5));
            Assert.True(acceptedLocal["Success"]!.Value<bool>(), acceptedLocal.ToString());
        }
    }
}
