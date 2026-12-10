using System.Security.Cryptography;
using System.Text;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// One term's seed: the Bitcoin height whose block seeds the draw of the committee for the term starting at
    /// <see cref="TermStartHeight"/>, fixed one change point before the term, and the seed itself, fixed
    /// <see cref="Globals.CommitteeSeedDeadlineBlocks"/> before the term once that block is attested deep enough.
    /// </summary>
    public sealed class CommitteeSeedRow
    {
        /// <summary>The VFX block the term starts at: a seat change point.</summary>
        [BsonId(false)] public long TermStartHeight { get; set; }
        /// <summary>The change point that fixed the Bitcoin height (one change point before the term).</summary>
        public long CommittedAtHeight { get; set; }
        /// <summary>The Bitcoin height whose attested block's hash seeds the draw; 0 when nothing was attested to fix it from.</summary>
        public long BitcoinHeight { get; set; }
        /// <summary>The seed, lowercase hex; empty until fixed at the deadline, and for good when the block was not ready by it.</summary>
        public string Seed { get; set; } = "";
        /// <summary>The VFX block that looked for the seed at the deadline; 0 before it.</summary>
        public long SeedFixedAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// One VRF epoch's emergency-election seed: the Bitcoin height fixed at the anchor of the epoch before, and the seed
    /// fixed at this epoch's anchor once that block is attested deep enough.
    /// </summary>
    public sealed class EmergencySeedRow
    {
        /// <summary>The VRF epoch (Utilities.VrfSeed.Epoch) whose stalls the seed elects for.</summary>
        [BsonId(false)] public long Epoch { get; set; }
        public long CommittedAtHeight { get; set; }
        public long BitcoinHeight { get; set; }
        public string Seed { get; set; } = "";
        public long SeedFixedAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// The seed a term's committee is drawn with (<see cref="Globals.DrawnCommitteeHeight"/>). The emergency election's and
    /// the rotation's seed was a VFX block's VRF mix, and the committee chooses which block at a height is certified, so it
    /// could choose among seeds. This seed is the hash of a Bitcoin block fixed before it was mined:
    /// <list type="bullet">
    /// <item>At each seat change point C from the gate, the term starting at the next change point gets the Bitcoin height
    /// A + L: A is the newest attested Bitcoin height in state and L is <see cref="Globals.CommitteeSeedLagBitcoinBlocks"/>,
    /// plus <see cref="Globals.CommitteeSeedLagBlocksPerStep"/> for every <see cref="Globals.CommitteeSeedLagStepSeconds"/>
    /// that A's header time is behind C's block time. Bitcoin reports held back so the attested tip trails the real one only
    /// move the seed's block further out, so it is not a block already mined when its height is fixed.</item>
    /// <item><see cref="Globals.CommitteeSeedDeadlineBlocks"/> before the term, the seed is fixed: SHA256 of the chain's name,
    /// the term and the hash of the attested block at that height, if that block and <see cref="BtcAttestRules.Depth"/> more
    /// are attested and active by then; otherwise the term has no seed, no rotation can be made for it, and the committee
    /// lapses into the emergency election. Fixed once, so a later Bitcoin reorganisation changes nothing.</item>
    /// </list>
    /// Bitcoin headers are attested by the report signers, not the committee: the committee can delay a seed by censoring
    /// reports but cannot choose it, and a Bitcoin miner can re-roll it only by discarding a block. The rows are chain state,
    /// stamped by height, copied by snapshots and rebuilt by replay.
    /// </summary>
    public static class CommitteeSeed
    {
        public const string Collection = "committee_seeds";
        public const string EmergencyCollection = "committee_emergency_seeds";
        private const string SeedDomain = "VFX_COMMITTEE_SEED_V1";
        private const string EmergencyDomain = "VFX_EMERGENCY_SEED_V1";

        private static ILiteCollection<CommitteeSeedRow> Rows(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<CommitteeSeedRow>(Collection);
        private static ILiteCollection<EmergencySeedRow> EmergencyRows(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<EmergencySeedRow>(EmergencyCollection);

        public static bool Active(long height) => height >= Globals.DrawnCommitteeHeight;

        public static void EnsureIndexes(LiteDatabase db)
        {
            db.GetCollection<CommitteeSeedRow>(Collection).EnsureIndex(x => x.LastModifiedHeight);
            db.GetCollection<EmergencySeedRow>(EmergencyCollection).EnsureIndex(x => x.LastModifiedHeight);
        }

        /// <summary>Whether a row of these tables was written by a block above <paramref name="vfxHeight"/> (the rollback guard).</summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) =>
            Rows(db).Exists(x => x.LastModifiedHeight > vfxHeight) || EmergencyRows(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        public static CommitteeSeedRow? Row(long termStartHeight, LiteDatabase? db = null) => Rows(db).FindById(termStartHeight);

        /// <summary>Pure: the Bitcoin blocks between the attested tip and the seed's block, for an attested tip this many seconds behind.</summary>
        public static long LagBlocks(long tipBehindSeconds) =>
            Globals.CommitteeSeedLagBitcoinBlocks
            + Globals.CommitteeSeedLagBlocksPerStep * (Math.Max(0, tipBehindSeconds) / Globals.CommitteeSeedLagStepSeconds);

        /// <summary>
        /// Before a block's transactions, after the seats' step: at a change point from the gate, fixes the Bitcoin height that
        /// seeds the next term's draw; at a term's deadline, fixes its seed.
        /// </summary>
        public static void OnBlockStart(Block block, LiteDatabase? db = null)
        {
            if (block == null || !Active(block.Height)) return;
            // No catch: these rows are consensus state. A failure fails the block's application.
            if (ValidatorSeats.IsChangePoint(block.Height))
                Commit(block, db);
            var termStart = block.Height + Globals.CommitteeSeedDeadlineBlocks;
            if (ValidatorSeats.IsChangePoint(termStart))
                FixSeed(termStart, block.Height, db);
            if (IsVrfAnchor(block.Height))
                AtVrfAnchor(block, db);
        }

        // ── The emergency election's seed ─────────────────────────────────────────────────────────

        /// <summary>Whether <paramref name="height"/> is the anchor block of a VRF epoch (Utilities.VrfSeed.AnchorHeight).</summary>
        private static bool IsVrfAnchor(long height)
        {
            var start = height + Globals.VrfAnchorLagBlocks;
            return VerifiedXCore.Utilities.VrfSeed.Active(start) && (start - Globals.VrfSeedHeight) % Globals.VrfEpochBlocks == 0;
        }

        /// <summary>
        /// At the anchor of VRF epoch e: fixes the seed of epoch e from the Bitcoin height committed at the anchor before (a
        /// day earlier, so the block is long attested), and commits the Bitcoin height for epoch e + 1.
        /// </summary>
        private static void AtVrfAnchor(Block block, LiteDatabase? db)
        {
            var epoch = VerifiedXCore.Utilities.VrfSeed.Epoch(block.Height + Globals.VrfAnchorLagBlocks);
            var row = EmergencyRows(db).FindById(epoch);
            if (row != null && row.SeedFixedAtHeight == 0)
            {
                row.Seed = ReadyHash(row.BitcoinHeight, db) is { } hash ? EmergencySeedOf(epoch, hash) : "";
                row.SeedFixedAtHeight = block.Height;
                row.LastModifiedHeight = StateWriteContext.StampHeight;
                EmergencyRows(db).Upsert(row);
            }
            if (EmergencyRows(db).FindById(epoch + 1) == null)
                EmergencyRows(db).Upsert(new EmergencySeedRow
                {
                    Epoch = epoch + 1, CommittedAtHeight = block.Height, BitcoinHeight = CommittedBitcoinHeight(block, db),
                    LastModifiedHeight = StateWriteContext.StampHeight,
                });
        }

        /// <summary>
        /// The seed an emergency election for a stall at <paramref name="stallHeight"/> draws with, from the draw's gate: the
        /// hash of a Bitcoin block fixed a VRF epoch before, which no committee at the stall can steer, where one was attested
        /// in time; null otherwise (the election then draws with the VFX anchor's material, as below the gate).
        /// </summary>
        public static string? EmergencyFor(long stallHeight, LiteDatabase? db = null)
        {
            if (!Active(stallHeight) || !VerifiedXCore.Utilities.VrfSeed.Active(stallHeight)) return null;
            var seed = EmergencyRows(db).FindById(VerifiedXCore.Utilities.VrfSeed.Epoch(stallHeight))?.Seed;
            return string.IsNullOrEmpty(seed) ? null : seed;
        }

        public static EmergencySeedRow? EmergencyRow(long epoch, LiteDatabase? db = null) => EmergencyRows(db).FindById(epoch);

        /// <summary>Pure: an emergency seed from a VRF epoch and its Bitcoin block's hash, under this chain's name.</summary>
        public static string EmergencySeedOf(long epoch, string bitcoinBlockHash)
        {
            var text = $"{EmergencyDomain}|{ConsensusMessageFormatter.ChainId}|{epoch}|{bitcoinBlockHash.ToLowerInvariant()}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        private static void Commit(Block block, LiteDatabase? db)
        {
            var termStart = block.Height + Globals.SeatChangePointBlocks;
            if (Rows(db).FindById(termStart) != null) return;
            Rows(db).Upsert(new CommitteeSeedRow
            {
                TermStartHeight = termStart,
                CommittedAtHeight = block.Height,
                BitcoinHeight = CommittedBitcoinHeight(block, db),
                LastModifiedHeight = StateWriteContext.StampHeight,
            });
        }

        /// <summary>The Bitcoin height a block commits a seed to: the attested tip plus the lag; 0 with nothing attested.</summary>
        private static long CommittedBitcoinHeight(Block block, LiteDatabase? db)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta != null && meta.TipHeight > 0 && BtcAttestStore.HeaderAt(meta.TipHeight, db) is { } tip)
                return meta.TipHeight + LagBlocks(block.Timestamp - tip.Time);
            return 0;
        }

        private static void FixSeed(long termStart, long height, LiteDatabase? db)
        {
            var row = Rows(db).FindById(termStart);
            if (row == null || row.SeedFixedAtHeight != 0) return;
            row.Seed = ReadySeed(row, db) ?? "";
            row.SeedFixedAtHeight = height;
            row.LastModifiedHeight = StateWriteContext.StampHeight;
            Rows(db).Upsert(row);
        }

        /// <summary>The seed from the attested headers now, or null when its block and the depth above it are not all attested and active.</summary>
        private static string? ReadySeed(CommitteeSeedRow row, LiteDatabase? db) =>
            ReadyHash(row.BitcoinHeight, db) is { } hash ? SeedOf(row.TermStartHeight, hash) : null;

        /// <summary>The hash of the attested block at a Bitcoin height, once it and the depth above it are attested and active; null otherwise.</summary>
        private static string? ReadyHash(long bitcoinHeight, LiteDatabase? db)
        {
            if (bitcoinHeight <= 0) return null;
            var block = BtcAttestStore.HeaderAt(bitcoinHeight, db);
            if (block == null) return null;
            for (var h = bitcoinHeight + 1; h <= bitcoinHeight + BtcAttestRules.Depth; h++)
                if (BtcAttestStore.HeaderAt(h, db) == null) return null;
            return block.Hash;
        }

        /// <summary>The seed of the term starting at <paramref name="termStartHeight"/>, from state; null when the term has none (yet).</summary>
        public static string? For(long termStartHeight, LiteDatabase? db = null)
        {
            var seed = Row(termStartHeight, db)?.Seed;
            return string.IsNullOrEmpty(seed) ? null : seed;
        }

        /// <summary>Pure: the seed from a term and its Bitcoin block's hash, under this chain's name at the term's start.</summary>
        public static string SeedOf(long termStartHeight, string bitcoinBlockHash)
        {
            var text = $"{SeedDomain}|{ConsensusMessageFormatter.ChainIdAt(termStartHeight)}|{termStartHeight}|{bitcoinBlockHash.ToLowerInvariant()}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }
    }
}
