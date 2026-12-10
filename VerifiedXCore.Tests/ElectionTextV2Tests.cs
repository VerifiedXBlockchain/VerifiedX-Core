using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The V2 election text (slashing design 2): the bytes an elector signs for an election or rotation record in force from
    /// Globals.SlashableMessageV2Height, and the record hash over them. Every field the chain acts on and nothing else: the
    /// casters by address, never their IPs or keys. Golden vectors pin the exact bytes for a second implementation (the
    /// drill signer). Below the height, and for every other record at any height, the payload is the one signed today.
    /// Sequential: it sets the node's genesis, network and V2 height.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ElectionTextV2Tests : IDisposable
    {
        private const string Genesis = "8b2c7e0f4a1d9e3b5c6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d";
        private const string Prev = "2222222222222222222222222222222222222222222222222222222222222222";
        private const string Epoch = "1111111111111111111111111111111111111111111111111111111111111111";
        private const string A1 = "xA1mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
        private const string A2 = "xB2mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
        private const string A3 = "xC3mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
        private const string A4 = "xD4mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
        private const string A5 = "xE5mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
        private const string R1 = "xF6mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
        private const string R2 = "xG7mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";

        private readonly long _priorGate = Globals.SlashableMessageV2Height;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly bool _priorCustom = Globals.IsCustomTestNet;
        private readonly IReadOnlyList<ChainEpochs.Entry> _priorEpochs = Globals.ChainEpochList;

        public ElectionTextV2Tests()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ChainEpochList = Array.Empty<ChainEpochs.Entry>();
            ConsensusMessageFormatter.UseGenesisForTests(Genesis);
        }

        public void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorGate;
            Globals.IsTestNet = _priorTestNet;
            Globals.IsCustomTestNet = _priorCustom;
            Globals.ChainEpochList = _priorEpochs;
            ConsensusMessageFormatter.ForgetGenesisForTests();
        }

        /// <summary>Rung 0 of an emergency election, its casters given out of order with IPs and keys.</summary>
        private static CasterMembershipRecord Election(long effective = 7_600_001) => new()
        {
            RecordSeq = 4, EffectiveFromHeight = effective, PrevRecordHash = Prev, ChangeType = VreeElection.EmergencyElectionChangeType,
            ChangedAddress = "", EpochHash = Epoch, Rung = 0, SchemeVersion = 1, LapseHeight = effective + VreeElection.TermBlocks,
            Casters = new[] { A3, A1, A2 }.Select((a, i) => new CasterInfo { Address = a, PeerIP = $"10.0.0.{i + 1}", PublicKey = "04" + new string('a', i + 1) }).ToList(),
        };

        private static string Sha(string text)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        // ── Golden vectors ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Golden_EmergencyElection_Rung0_Scheme1_Mainnet()
        {
            Assert.Equal(
                "VFX_ELECT_V2|mainnet:" + Genesis + ":0|4|7600001|" + Prev + "|EmergencyElection|" + Epoch + "|0|1|7605001|0||" + A1 + "," + A2 + "," + A3,
                ElectionTextV2.Build("mainnet:" + Genesis + ":0", Election()));
        }

        [Fact]
        public void Golden_Rotation_Rung2_Scheme2_ReplacedInRankOrder_OnACustomTestnetEpoch()
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = 9, EffectiveFromHeight = 61_245, PrevRecordHash = Prev, ChangeType = VreeElection.ScheduledRotationChangeType,
                EpochHash = Epoch, Rung = 2, SchemeVersion = 2, LapseHeight = 0, Replaced = new List<string> { R2, R1 },
                Casters = new[] { A5, A4, A3, A2, A1 }.Select(a => new CasterInfo { Address = a, PeerIP = "10.1.1.1", PublicKey = "04bb" }).ToList(),
            };
            Assert.Equal(
                "VFX_ELECT_V2|testnet-marigold:" + Genesis + ":3|9|61245|" + Prev + "|ScheduledRotation|" + Epoch + "|2|2|0|0|" + R2 + "," + R1 + "|"
                + string.Join(",", A1, A2, A3, A4, A5),
                ElectionTextV2.Build("testnet-marigold:" + Genesis + ":3", r));
        }

        /// <summary>The first golden text written out in full, and its record hash, for a second implementation to match byte for byte.</summary>
        [Fact]
        public void Golden_Literal_AndItsRecordHash()
        {
            const string text = "VFX_ELECT_V2|mainnet:8b2c7e0f4a1d9e3b5c6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d:0|4|7600001|2222222222222222222222222222222222222222222222222222222222222222|EmergencyElection|1111111111111111111111111111111111111111111111111111111111111111|0|1|7605001|0||xA1mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW,xB2mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW,xC3mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW";
            Globals.SlashableMessageV2Height = 7_600_001;
            var r = Election();
            Assert.Equal(text, CasterMembershipStore.CanonicalPayload(r));
            Assert.Equal("3713ee5b3883629a3faf34d319a788d92f2e9cea16ae354cbbc2c72dc258cd55", CasterMembershipStore.ComputeRecordHash(r));
            Assert.Equal(Sha(text), CasterMembershipStore.ComputeRecordHash(r));
        }

        // ── What the text holds ────────────────────────────────────────────────────────────────────

        [Fact]
        public void TheTextNamesTheChainEpochAtTheRecordsOwnEffectiveHeight()
        {
            Globals.SlashableMessageV2Height = 1;
            Globals.ChainEpochList = ChainEpochs.Parse("7600000:5");
            Assert.StartsWith("VFX_ELECT_V2|mainnet:" + Genesis + ":0|", ElectionTextV2.Build(Election(7_599_999)));
            Assert.StartsWith("VFX_ELECT_V2|mainnet:" + Genesis + ":5|", ElectionTextV2.Build(Election(7_600_000)));
        }

        [Fact]
        public void TwoCopiesWithOtherIpsKeysAndCasterOrder_AreOneText_AndOneRecordHash()
        {
            Globals.SlashableMessageV2Height = 1;
            var a = Election();
            var b = Election();
            b.Casters.Reverse();
            foreach (var c in b.Casters) { c.PeerIP = "192.168.9.9"; c.PublicKey = "04ffee"; }
            Assert.Equal(CasterMembershipStore.CanonicalPayload(a), CasterMembershipStore.CanonicalPayload(b));
            Assert.Equal(CasterMembershipStore.ComputeRecordHash(a), CasterMembershipStore.ComputeRecordHash(b));
            Assert.NotEqual(CasterMembershipStore.ComputeCasterEntriesHash(a), CasterMembershipStore.ComputeCasterEntriesHash(b));
            Assert.DoesNotContain("10.0.0.1", CasterMembershipStore.CanonicalPayload(a));
            Assert.DoesNotContain("04a", CasterMembershipStore.CanonicalPayload(a));

            // Below the height the IPs and keys are signed, as they always were.
            Globals.SlashableMessageV2Height = a.EffectiveFromHeight + 1;
            Assert.NotEqual(CasterMembershipStore.ComputeRecordHash(a), CasterMembershipStore.ComputeRecordHash(b));
        }

        /// <summary>Every field the chain acts on is in the text: a change to any one is another text.</summary>
        [Fact]
        public void EveryFieldTheChainActsOn_ChangesTheText()
        {
            Globals.SlashableMessageV2Height = 1;
            var text = CasterMembershipStore.CanonicalPayload(Election());
            var changes = new List<Action<CasterMembershipRecord>>
            {
                r => r.RecordSeq++,
                r => r.EffectiveFromHeight++,
                r => r.PrevRecordHash = new string('3', 64),
                r => r.ChangeType = VreeElection.ScheduledRotationChangeType,
                r => r.EpochHash = new string('4', 64),
                r => r.Rung = 1,
                r => r.SchemeVersion = 2,
                r => r.LapseHeight++,
                r => r.HoldSeconds = 60,
                r => r.Replaced = new List<string> { R1 },
                r => r.Casters[0].Address = A4,
            };
            foreach (var change in changes)
            {
                var r = Election();
                change(r);
                Assert.NotEqual(text, CasterMembershipStore.CanonicalPayload(r));
            }
        }

        // ── The grammar ────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void ARecordOutsideTheGrammar_IsNotBuilt_AndIsRefusedBeforeAnythingHashesIt()
        {
            Globals.SlashableMessageV2Height = 1;
            var outside = new List<(string Why, Action<CasterMembershipRecord> Change)>
            {
                ("upper-case epoch hash", r => r.EpochHash = new string('A', 64)),
                ("short previous hash", r => r.PrevRecordHash = "abc"),
                ("sequence 0", r => r.RecordSeq = 0),
                ("negative rung", r => r.Rung = -1),
                ("scheme 0", r => r.SchemeVersion = 0),
                ("negative lapse", r => r.LapseHeight = -1),
                ("a changed address", r => r.ChangedAddress = A4),
                ("no casters", r => r.Casters.Clear()),
                ("a caster twice", r => r.Casters.Add(new CasterInfo { Address = A1, PeerIP = "10.0.0.9", PublicKey = "04" })),
                ("a comma in an address", r => r.Casters[0].Address = "xA1,xB2"),
                ("a space in an address", r => r.Casters[0].Address = "xA1 "),
                ("a replaced member outside the alphabet", r => r.Replaced = new List<string> { "x-1" }),
                ("an address of 65 characters", r => r.Casters[0].Address = new string('x', 65)),
            };
            foreach (var (why, change) in outside)
            {
                var r = Election();
                change(r);
                Assert.True(ElectionTextV2.RecordRefusal(r) != null, why);
                Assert.Throws<ArgumentException>(() => ElectionTextV2.Build(r));
                Assert.Contains("outside the V2 election text", CasterMembershipStore.FieldHoldingTheSeparator(r));
            }
            Assert.Throws<ArgumentException>(() => ElectionTextV2.Build("mainnet:" + Genesis, Election())); // a chain without its epoch
            Assert.Null(ElectionTextV2.RecordRefusal(Election()));

            // Below the height the same record is the V1 payload, built as it always was.
            Globals.SlashableMessageV2Height = long.MaxValue;
            var old = Election();
            old.EpochHash = new string('A', 64);
            Assert.Null(CasterMembershipStore.FieldHoldingTheSeparator(old));
            Assert.Contains("|VREE-V1|mainnet|" + new string('a', 64) + "|", CasterMembershipStore.CanonicalPayload(old));
        }

        // ── Its scope: election and rotation records from the height ───────────────────────────────

        [Fact]
        public void BelowTheHeight_AndForEveryOtherRecord_ThePayloadIsTheOneSignedToday()
        {
            const string v1Election = "VFX_MEMBERSHIP_V1|4|7600001|2222222222222222222222222222222222222222222222222222222222222222|EmergencyElection|"
                + "|xA1mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW|10.0.0.2|04aa|xB2mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW|10.0.0.3|04aaa|xC3mpa8DxDLdC9SQPcAFBc2vqwyPsoFtrW|10.0.0.1|04a"
                + "|VREE-V1|mainnet|1111111111111111111111111111111111111111111111111111111111111111|0|1|7605001|0";
            Globals.SlashableMessageV2Height = long.MaxValue; // as on every network today
            Assert.False(ElectionTextV2.AppliesTo(Election()));
            Assert.Equal(v1Election, CasterMembershipStore.CanonicalPayload(Election()));
            Globals.SlashableMessageV2Height = 7_600_002;     // one block above the record: still below
            Assert.Equal(v1Election, CasterMembershipStore.CanonicalPayload(Election()));
            Assert.Equal(Sha(v1Election), CasterMembershipStore.ComputeRecordHash(Election()));
            Globals.SlashableMessageV2Height = 7_600_001;     // at the record's own effective height
            Assert.True(ElectionTextV2.AppliesTo(Election()));
            Assert.StartsWith(ElectionTextV2.Tag + "|", CasterMembershipStore.CanonicalPayload(Election()));

            // Every other record keeps its payload at the height: a hold, a promotion, a seed reset.
            foreach (var type in new[] { VreeElection.MaintenanceHoldChangeType, "Promotion", "Demotion", "Departure", CasterMembershipStore.BootstrapResetChangeType })
            {
                var r = Election();
                r.ChangeType = type;
                Assert.False(ElectionTextV2.AppliesTo(r), type);
                Assert.StartsWith("VFX_MEMBERSHIP_V1|", CasterMembershipStore.CanonicalPayload(r));
                Assert.Contains("|10.0.0.1|04a", CasterMembershipStore.CanonicalPayload(r));
            }
        }
    }
}
