using System.Buffers.Binary;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The seed a term's committee is drawn with (trust model item 11): a Bitcoin height fixed at the change point before
    /// the term, ahead of the newest attested Bitcoin block, and the seed fixed from that block's hash a set number of
    /// blocks before the term once it and the depth above it are attested. Blocks are applied with StateData.UpdateTreis,
    /// as a node applies them. A short clock: seats from block 600, a change point every 100 blocks, the draw from 700,
    /// a lag of 3 Bitcoin blocks, a deadline of 30 blocks, a Bitcoin depth of 2.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CommitteeSeedTests : IDisposable
    {
        private const long Seats = 600;
        private const long Gate = 700;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorBond = Globals.ValidatorBondHeight;
        private readonly long _priorRecord = Globals.BitcoinAttestationRecordHeight;
        private readonly long _priorSeats = Globals.SeatPopulationHeight;
        private readonly long _priorAnchor = Globals.SeatAnchorHeight;
        private readonly long _priorPoint = Globals.SeatChangePointBlocks;
        private readonly long _priorDrawn = Globals.DrawnCommitteeHeight;
        private readonly long _priorLag = Globals.CommitteeSeedLagBitcoinBlocks;
        private readonly long _priorDeadline = Globals.CommitteeSeedDeadlineBlocks;
        private readonly int? _priorDepth = BtcAttestRules.DepthOverride;

        public CommitteeSeedTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"cmseed_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorBondHeight = long.MaxValue;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            Globals.SeatPopulationHeight = Seats;
            Globals.SeatAnchorHeight = 0;
            Globals.SeatChangePointBlocks = 100;
            Globals.DrawnCommitteeHeight = Gate;
            Globals.CommitteeSeedLagBitcoinBlocks = 3;
            Globals.CommitteeSeedDeadlineBlocks = 30;
            BtcAttestRules.DepthOverride = 2;
            // The chain's name (in the seed) is read from its genesis block.
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<Transaction>() });
            Globals.LastBlock = new Block { Height = Seats - 1 };
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.ValidatorBondHeight = _priorBond;
            Globals.BitcoinAttestationRecordHeight = _priorRecord;
            Globals.SeatPopulationHeight = _priorSeats;
            Globals.SeatAnchorHeight = _priorAnchor;
            Globals.SeatChangePointBlocks = _priorPoint;
            Globals.DrawnCommitteeHeight = _priorDrawn;
            Globals.CommitteeSeedLagBitcoinBlocks = _priorLag;
            Globals.CommitteeSeedDeadlineBlocks = _priorDeadline;
            BtcAttestRules.DepthOverride = _priorDepth;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private const long Now = 1_800_000_000L;

        /// <summary>A Bitcoin header at a height with the given time (distinct per height and call).</summary>
        private static BtcHeader Header(long height, long time)
        {
            var bytes = new byte[BtcHeader.Size];
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), 0x20000000);
            Random.Shared.NextBytes(bytes.AsSpan(4, 64));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(68, 4), (uint)time);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(72, 4), 0x1d00ffff);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76, 4), (uint)height);
            Assert.True(BtcHeader.TryParse(Convert.ToHexString(bytes).ToLowerInvariant(), out var header));
            return header!;
        }

        /// <summary>Attests headers from..to (the last is the attested tip) as a Bitcoin report does.</summary>
        private static Dictionary<long, BtcHeader> Attest(long from, long to, long tipTime)
        {
            var made = new Dictionary<long, BtcHeader>();
            for (var h = from; h <= to; h++)
            {
                made[h] = Header(h, tipTime - (to - h) * 600);
                BtcAttestStore.SaveHeader(h, made[h], 1);
            }
            var meta = BtcAttestStore.GetMeta() ?? new AttestationMetaRow();
            meta.TipHeight = to;
            meta.TipHash = made[to].Hash;
            BtcAttestStore.SaveMeta(meta);
            return made;
        }

        private static async Task Apply(long height, long timestamp = Now)
        {
            var block = new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", StateRoot = "root" + height, Timestamp = timestamp, Transactions = new List<Transaction>() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        [Fact]
        public async Task TheBitcoinHeight_IsFixedAtEachChangePoint_FromTheGateOnly()
        {
            Attest(1_000, 1_010, Now);
            await Apply(600);
            Assert.Null(CommitteeSeed.Row(700));   // a change point below the gate fixes nothing
            await Apply(700);
            var row = CommitteeSeed.Row(800);
            Assert.NotNull(row);
            Assert.Equal(700, row!.CommittedAtHeight);
            Assert.Equal(1_010 + 3, row.BitcoinHeight);
            Assert.True(string.IsNullOrEmpty(row.Seed));
            Assert.Equal(700, row.LastModifiedHeight);
        }

        /// <summary>
        /// The block's timestamp, which its producer chooses (any time after its parent's), does not move the seed's block:
        /// a lag read from it would let the producer pick among Bitcoin blocks already mined.
        /// </summary>
        [Fact]
        public async Task TheBlocksTimestamp_DoesNotMoveTheSeedsBlock()
        {
            Attest(1_000, 1_010, Now - 50_000);
            await Apply(600);
            await Apply(700, timestamp: Now);
            Assert.Equal(1_010 + 3, CommitteeSeed.Row(800)!.BitcoinHeight);
        }

        [Fact]
        public async Task TheSeed_IsFixedAtTheDeadline_FromTheCommittedBlock_OnceItAndTheDepthAreAttested()
        {
            Attest(1_000, 1_010, Now);
            await Apply(600);
            await Apply(700);
            var later = Attest(1_011, 1_015, Now + 3_000); // 1,013 is the seed's block; 1,014 and 1,015 the depth
            await Apply(769);
            Assert.Null(CommitteeSeed.For(800)); // not before the deadline
            await Apply(770);
            Assert.Equal(CommitteeSeed.SeedOf(800, later[1_013].Hash), CommitteeSeed.For(800));
            Assert.Equal(770, CommitteeSeed.Row(800)!.SeedFixedAtHeight);

            // Fixed once: a Bitcoin reorganisation after the deadline changes nothing.
            var replaced = Header(1_013, Now + 3_100);
            BtcAttestStore.SaveHeader(1_013, replaced, 1);
            await Apply(790);
            Assert.Equal(CommitteeSeed.SeedOf(800, later[1_013].Hash), CommitteeSeed.For(800));
        }

        [Fact]
        public async Task ATermWhoseBlockIsNotAttestedDeepEnoughByTheDeadline_HasNoSeed_ForGood()
        {
            Attest(1_000, 1_010, Now);
            await Apply(600);
            await Apply(700);
            Attest(1_011, 1_014, Now + 3_000); // the seed's block and one above it: one short of the depth
            await Apply(770);
            Assert.Null(CommitteeSeed.For(800));
            Assert.Equal(770, CommitteeSeed.Row(800)!.SeedFixedAtHeight);
            Attest(1_015, 1_016, Now + 4_000); // the depth arrives late
            await Apply(790);
            Assert.Null(CommitteeSeed.For(800));
        }

        [Fact]
        public async Task ANetworkWithNoAttestedBitcoin_CommitsNoHeight_AndGetsNoSeed()
        {
            await Apply(600);
            await Apply(700);
            Assert.Equal(0, CommitteeSeed.Row(800)!.BitcoinHeight);
            await Apply(770);
            Assert.Null(CommitteeSeed.For(800));
        }

        [Fact]
        public async Task WithTheGateUnset_NothingIsWritten()
        {
            Globals.DrawnCommitteeHeight = long.MaxValue;
            Attest(1_000, 1_020, Now);
            await Apply(600);
            await Apply(700);
            await Apply(770);
            Assert.Null(CommitteeSeed.Row(800));
            Assert.Null(CommitteeSeed.For(800));
        }

        [Fact]
        public async Task TheRows_AreInTheRollbackGuard_TheStateWipe_AndTheSnapshotSet()
        {
            Attest(1_000, 1_010, Now);
            await Apply(600);
            Assert.False(CommitteeSeed.ChangedAbove(600));
            await Apply(700);
            Assert.True(CommitteeSeed.ChangedAbove(699));
            Assert.True(BtcAttestStore.ChangedAbove(699));
            Assert.Contains(CommitteeSeed.Collection, BtcAttestStore.AllCollections);
            Assert.Contains(CommitteeSeed.Collection, StateSnapshotService.SourceCollectionNames);
        }

        /// <summary>
        /// The emergency election's seed (VRF epochs of 8,640 blocks from block 1,000 here: anchors at 9,540 and 18,180): the
        /// Bitcoin height is committed at the anchor of the epoch before and the seed fixed at the epoch's own anchor.
        /// </summary>
        [Fact]
        public async Task TheEmergencySeed_IsCommittedAnEpochAhead_AndFixedAtTheEpochsAnchor()
        {
            var priorVrf = Globals.VrfSeedHeight;
            try
            {
                Globals.VrfSeedHeight = 1_000;
                Attest(1_000, 1_010, Now);
                await Apply(600);
                await Apply(9_540);
                var row = CommitteeSeed.EmergencyRow(2)!;
                Assert.Equal(1_013, row.BitcoinHeight);
                Assert.True(string.IsNullOrEmpty(row.Seed));
                Assert.Null(CommitteeSeed.EmergencyFor(18_300));

                var later = Attest(1_011, 1_015, Now + 3_000);
                await Apply(18_180);
                Assert.Equal(CommitteeSeed.EmergencySeedOf(2, later[1_013].Hash), CommitteeSeed.EmergencyFor(18_300));
                Assert.Equal(CommitteeSeed.EmergencySeedOf(2, later[1_013].Hash), CommitteeSeed.EmergencyFor(18_280 + 8_639));
                Assert.Null(CommitteeSeed.EmergencyFor(18_279)); // epoch 1 had no committed height
                Assert.NotNull(CommitteeSeed.EmergencyRow(3));    // and epoch 3's is committed
                Assert.True(CommitteeSeed.ChangedAbove(18_179));
                Assert.Contains(CommitteeSeed.EmergencyCollection, BtcAttestStore.AllCollections);
                Assert.Contains(CommitteeSeed.EmergencyCollection, StateSnapshotService.SourceCollectionNames);
            }
            finally { Globals.VrfSeedHeight = priorVrf; }
        }

        /// <summary>
        /// An epoch whose committed Bitcoin block is not attested deep enough by its anchor has no Bitcoin seed for good,
        /// even when the depth arrives later: its stalls draw with the anchor's material.
        /// </summary>
        [Fact]
        public async Task AnEmergencySeedWhoseBlockMissesTheAnchor_StaysEmpty_WhenTheBlockArrivesLater()
        {
            var priorVrf = Globals.VrfSeedHeight;
            try
            {
                Globals.VrfSeedHeight = 1_000;
                Attest(1_000, 1_010, Now);
                await Apply(600);
                await Apply(9_540);
                Attest(1_011, 1_014, Now + 3_000); // 1,013 committed; one short of the depth
                await Apply(18_180);
                Assert.Equal(18_180, CommitteeSeed.EmergencyRow(2)!.SeedFixedAtHeight);
                Assert.Null(CommitteeSeed.EmergencyFor(18_300));
                Attest(1_015, 1_016, Now + 4_000);
                await Apply(18_200);
                Assert.Null(CommitteeSeed.EmergencyFor(18_300));
            }
            finally { Globals.VrfSeedHeight = priorVrf; }
        }

        /// <summary>The emergency seed's Bitcoin height, like the term seed's, ignores the anchor block's timestamp.</summary>
        [Fact]
        public async Task TheEmergencySeedsBitcoinHeight_IgnoresTheAnchorBlocksTimestamp()
        {
            var priorVrf = Globals.VrfSeedHeight;
            try
            {
                Globals.VrfSeedHeight = 1_000;
                Attest(1_000, 1_010, Now - 50_000);
                await Apply(600);
                await Apply(9_540, timestamp: Now);
                Assert.Equal(1_013, CommitteeSeed.EmergencyRow(2)!.BitcoinHeight);
            }
            finally { Globals.VrfSeedHeight = priorVrf; }
        }

        [Fact]
        public void TheSeed_NamesTheChain_TheTerm_AndTheBlock()
        {
            var a = CommitteeSeed.SeedOf(800, new string('a', 64));
            Assert.Equal(64, a.Length);
            Assert.Equal(a, CommitteeSeed.SeedOf(800, new string('A', 64)));
            Assert.NotEqual(a, CommitteeSeed.SeedOf(900, new string('a', 64)));
            Assert.NotEqual(a, CommitteeSeed.SeedOf(800, new string('b', 64)));
        }
    }
}
