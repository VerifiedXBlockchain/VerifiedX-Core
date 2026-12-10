using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>A finality vote carried in a block. The id is "target epoch|voter": one per voter and target.</summary>
    public sealed class FinalityVoteRow
    {
        [BsonId] public string Id { get; set; } = "";
        public string Voter { get; set; } = "";
        public long SourceEpoch { get; set; }
        public string SourceHash { get; set; } = "";
        public long TargetEpoch { get; set; }
        public string TargetHash { get; set; } = "";
        public string Commitment { get; set; } = "";
        public string Text { get; set; } = "";
        public string Signature { get; set; } = "";
        /// <summary>The vote's commitment is this node's state at the target: it counts. Otherwise it is kept, not counted.</summary>
        public bool Counted { get; set; }
        public long IncludedAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A checkpoint a release pins (Globals.PinnedCheckpoints): the canonical chain has <paramref name="Hash"/> at
    /// <paramref name="Height"/>. It is the one path that can supersede a final checkpoint: a node holding another block
    /// there may roll back below its final checkpoint to take the pinned one, and votes with target epochs from
    /// <paramref name="FirstPardonedEpoch"/> to <paramref name="LastPardonedEpoch"/> are never finality evidence.
    /// </summary>
    public sealed record PinnedCheckpoint(long Height, string Hash, long FirstPardonedEpoch, long LastPardonedEpoch);

    /// <summary>
    /// A recent final checkpoint a release carries (Globals.CheckpointPins): the block of the real chain at
    /// <paramref name="Height"/>. A node catching up, rebuilding or restoring cannot tell a fabricated chain with its own
    /// seats from the real one by votes alone; a chain without this block is not this network's.
    /// </summary>
    public sealed record CheckpointPin(long Height, string Hash);

    /// <summary>A checkpoint of this chain that is justified (and perhaps final). The id is its epoch.</summary>
    public sealed class FinalityCheckpointRow
    {
        [BsonId(false)] public long Epoch { get; set; }
        public string Hash { get; set; } = "";
        public bool Justified { get; set; }
        /// <summary>The source epoch of the link that justified it; its own epoch for the first checkpoint.</summary>
        public long JustifiedBySource { get; set; }
        public long JustifiedAtHeight { get; set; }
        public bool Final { get; set; }
        public long FinalAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// Casper FFG over the seats (trust model item 10), from Globals.FinalityVoteHeight. A checkpoint is the block at every
    /// multiple of Globals.FinalityEpochBlocks. Seats vote links from a justified checkpoint (the source) to a later one
    /// (the target), signing the target's state commitment (FinalityVote, CheckpointCommitment); votes ride in sender-less
    /// FINALITY_VOTES transactions and are counted in chain state:
    /// <list type="bullet">
    /// <item>The voters of a link are the seats in force at the last final checkpoint at or below its source: the set
    /// changes for finality only through a final checkpoint. A vote counts only from a voter whose bond holds at the
    /// target's height (anything counted can be slashed), and only when its commitment is this node's state at the target;
    /// the count needed stays ceil(2N/3) of all N voters.</item>
    /// <item>A link with that many counted votes justifies its target; when the target is the checkpoint right after the
    /// source, the source is final. The first checkpoint from the gate is justified and final by definition.</item>
    /// <item>A node whose state differs from what two thirds of the voters committed to stops (NodeStateFaultException):
    /// one voter with a wrong commitment costs only its own vote, while a node that diverged cannot go on quietly.</item>
    /// </list>
    /// Recorded only until Globals.FinalityEnforceHeight; <see cref="IsFinal"/> and <see cref="LastFinal"/> are the only
    /// readers of the outcome.
    /// </summary>
    public static class Finality
    {
        public const string VotesCollection = "finality_votes";
        public const string CheckpointsCollection = "finality_checkpoints";

        private static ILiteCollection<FinalityVoteRow> Votes(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<FinalityVoteRow>(VotesCollection);
        private static ILiteCollection<FinalityCheckpointRow> Checkpoints(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<FinalityCheckpointRow>(CheckpointsCollection);

        public static bool Active(long height) => height >= Globals.FinalityVoteHeight;

        /// <summary>The first checkpoint's epoch from the gate.</summary>
        public static long FirstEpoch => Globals.FinalityEpochBlocks <= 0 || Globals.FinalityVoteHeight == long.MaxValue ? long.MaxValue
            : (Globals.FinalityVoteHeight + Globals.FinalityEpochBlocks - 1) / Globals.FinalityEpochBlocks;

        public static int Need(int voters) => Math.Max(1, (2 * voters + 2) / 3);

        public static void EnsureIndexes(LiteDatabase db)
        {
            var votes = db.GetCollection<FinalityVoteRow>(VotesCollection);
            votes.EnsureIndex(x => x.LastModifiedHeight);
            votes.EnsureIndex(x => x.TargetEpoch);
            db.GetCollection<FinalityCheckpointRow>(CheckpointsCollection).EnsureIndex(x => x.LastModifiedHeight);
        }

        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) =>
            Votes(db).Exists(x => x.LastModifiedHeight > vfxHeight) || Checkpoints(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        public static FinalityCheckpointRow? Checkpoint(long epoch, LiteDatabase? db = null) => Checkpoints(db).FindById(epoch);

        /// <summary>The newest justified checkpoint in state, or null.</summary>
        public static FinalityCheckpointRow? LastJustified(LiteDatabase? db = null) =>
            Checkpoints(db).Find(x => x.Justified).OrderByDescending(x => x.Epoch).FirstOrDefault();

        /// <summary>The newest final checkpoint in state, or null.</summary>
        public static FinalityCheckpointRow? LastFinal(LiteDatabase? db = null) =>
            Checkpoints(db).Find(x => x.Final).OrderByDescending(x => x.Epoch).FirstOrDefault();

        /// <summary>Whether the block at <paramref name="height"/> of this chain is at or below its last final checkpoint.</summary>
        public static bool IsFinal(long height, LiteDatabase? db = null) =>
            LastFinal(db) is { } f && height <= FinalityVote.HeightOf(f.Epoch);

        /// <summary>The voters of a link from <paramref name="sourceEpoch"/>: the seats in force at the last final checkpoint at or below it.</summary>
        /// <remarks>
        /// Less the seats suspended (for a finality outage, ValidatorSeats.Step from the enforce height, or for silence) and
        /// those out of P: when finality has stalled, the seats still voting must be able to finalize. This shrinks the set only on a chain whose blocks go
        /// on (a change point must be reached), and only one side of a split network has a committee quorum to make blocks
        /// or the electorate to elect one, so two sides cannot each shrink their voters and finalize apart.
        /// </remarks>
        public static List<string> VotersFor(long sourceEpoch, LiteDatabase? db = null)
        {
            var final = Checkpoints(db).Find(x => x.Final && x.Epoch <= sourceEpoch).OrderByDescending(x => x.Epoch).FirstOrDefault();
            if (final == null) return new List<string>();
            var members = ValidatorSeats.SetInForceAt(FinalityVote.HeightOf(final.Epoch), db)?.Members ?? new List<string>();
            // Less every member that is suspended (for a finality outage or for plain silence) or out (it left, or its bond
            // went): one that does not vote must not keep the count needed out of reach, and leaving never makes it a voter.
            return members.Where(a => ValidatorSeats.Row(a, db) is not { State: SeatState.Suspended or SeatState.Out }).ToList();
        }

        /// <summary>
        /// From the enforce height, the last final checkpoint's epoch when finality has stalled for
        /// Globals.FinalityOutageEpochs epochs at <paramref name="height"/>; null otherwise.
        /// </summary>
        public static long? OutageSince(long height, LiteDatabase? db = null)
        {
            if (height < Globals.FinalityEnforceHeight) return null;
            var final = LastFinal(db);
            if (final == null) return null;
            return FinalityVote.EpochOf(height) - final.Epoch >= Globals.FinalityOutageEpochs ? final.Epoch : null;
        }

        /// <summary>Whether a counted vote of <paramref name="voter"/> targets a checkpoint after <paramref name="epoch"/>.</summary>
        public static bool VotedSince(string voter, long epoch, LiteDatabase? db = null) =>
            Votes(db).Exists(x => x.Voter == voter && x.TargetEpoch > epoch && x.Counted);

        /// <summary>Whether a voter's vote for a target counts: it is a voter of the link and its bond holds at the target.</summary>
        internal static bool Countable(string voter, List<string> voters, long targetHeight, LiteDatabase? db) =>
            voters.BinarySearch(voter, StringComparer.Ordinal) >= 0 && ValidatorBond.Holds(ValidatorBond.Row(voter, db), targetHeight);

        // ── Nothing below final (Globals.FinalityEnforceHeight) ───────────────────────────────────

        /// <summary>
        /// Why this node may not roll its chain back to <paramref name="targetHeight"/> (keeping blocks up to it), or null.
        /// From the enforce gate nothing goes below the last final checkpoint, by any path (a reorg, a deep reorg, a
        /// snapshot restore, a self-heal): BlockRollbackUtility and SnapshotRestoreUtility ask this before they remove a
        /// block. The one exception is a release's pinned checkpoint naming another block than this node's at a height it
        /// holds: the node may go back below that height to take the pinned branch.
        /// </summary>
        public static string? RollbackRefusal(long targetHeight, LiteDatabase? db = null)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + 1 < Globals.FinalityEnforceHeight) return null;
            var final = LastFinal(db);
            if (final == null) return null;
            var finalHeight = FinalityVote.HeightOf(final.Epoch);
            if (targetHeight >= finalHeight) return null;
            if (PinOrders(targetHeight)) return null;
            return $"block {finalHeight} is final: nothing is rolled back below it (asked to keep blocks up to {targetHeight})";
        }

        /// <summary>Whether a pinned checkpoint above <paramref name="targetHeight"/> names another block than this node holds there.</summary>
        private static bool PinOrders(long targetHeight) =>
            Globals.PinnedCheckpoints.Any(p => p.Height > targetHeight
                && BlockchainData.GetBlockByHeight(p.Height)?.Hash is { } mine && !string.Equals(mine, p.Hash, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Why a block at <paramref name="height"/> with <paramref name="hash"/> is not this network's, or null: from the
        /// enforce height, a release's checkpoint pin names another block at that height. Block validation asks it of every
        /// block (live, downloaded or fetched in a fork recovery); block application asks it again, so a rebuild from stored
        /// blocks stops where they part from the pinned chain.
        /// </summary>
        public static string? CheckpointPinRefusal(long height, string? hash)
        {
            if (height < Globals.FinalityEnforceHeight) return null;
            var pin = Globals.CheckpointPins.FirstOrDefault(p => p.Height == height);
            return pin == null || string.Equals(pin.Hash, hash, StringComparison.OrdinalIgnoreCase) ? null
                : $"block {height} is pinned by this release as {pin.Hash}, not {hash}: this chain is not this network's";
        }

        /// <summary>
        /// Why this node may not yet act on Bitcoin or Base for a VerifiedX record in the block at <paramref name="vfxHeight"/>
        /// (sign a withdrawal's, an exit's or a sweep's payment, attest a lock's mint or a refund), or null. From the enforce
        /// height the block must be final: a record a later rollback could remove must not be paid where no rollback reaches.
        /// Every such act asks this one rule (a test lists them); a record with no known block (0) is judged by the others.
        /// </summary>
        public static string? BitcoinActRefusal(long vfxHeight, LiteDatabase? db = null)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (vfxHeight <= 0 || tip + 1 < Globals.FinalityEnforceHeight) return null;
            if (IsFinal(vfxHeight, db)) return null;
            var final = LastFinal(db);
            return $"block {vfxHeight} is not final yet (the last final checkpoint is {(final == null ? "none" : FinalityVote.HeightOf(final.Epoch).ToString())}); nothing is paid or attested for it before it is";
        }

        /// <summary>
        /// This node's proof that the committee is keeping finality votes out of blocks, or null. From the enforce height:
        /// no checkpoint has been justified for Globals.FinalityCensorshipEpochs epochs, and this node holds, from the newest
        /// justified source, enough countable votes for a newer checkpoint of this chain to justify it, every one committing
        /// to this node's own state there. Votes exist and agree, and no block carries them. An outage (too few votes) or a
        /// split state (votes for other states) is no proof. With it a validator stops acknowledging the committee, which
        /// then stands down, and the electors may replace it (VreeService, VreeElection rule 3).
        /// </summary>
        public static string? CommitteeCensorsVotes(long tipHeight, LiteDatabase? db = null)
        {
            if (tipHeight + 1 < Globals.FinalityEnforceHeight) return null;
            var source = LastJustified(db);
            if (source == null) return null;
            var current = FinalityVote.EpochOf(tipHeight);
            if (current - source.Epoch < Globals.FinalityCensorshipEpochs) return null;
            var voters = VotersFor(source.Epoch, db);
            var need = Need(voters.Count);
            for (var target = current; target > source.Epoch; target--)
            {
                var targetHeight = FinalityVote.HeightOf(target);
                var mine = CheckpointCommitment.At(targetHeight, db)?.Commitment;
                var block = BlockchainData.GetBlockByHeight(targetHeight);
                if (mine == null || block == null) continue;
                var held = FinalityVotePool.ForTarget(target).Count(r => r.Vote.SourceEpoch == source.Epoch
                    && string.Equals(r.Vote.SourceHash, source.Hash, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Vote.TargetHash, block.Hash, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Vote.TargetCommitment, mine, StringComparison.Ordinal)
                    && Countable(r.Vote.Voter, voters, targetHeight, db));
                if (held >= need)
                    return $"no checkpoint justified since epoch {source.Epoch}, and this node holds {held} of the {need} votes that justify epoch {target}, which no block carries";
            }
            return null;
        }

        /// <summary>The longest a node waits for a fresh block to be final: three checkpoints and the vote delay, with room.</summary>
        public static int WaitSeconds =>
            (int)Math.Min(int.MaxValue, (3 * Globals.FinalityEpochBlocks + Globals.FinalityVoteDelayBlocks) * Math.Max(1, Globals.BlockTime / 1000) + 300);

        /// <summary>Whether votes for <paramref name="targetEpoch"/> are pardoned by a pinned checkpoint (never finality evidence).</summary>
        public static bool Pardoned(long targetEpoch) =>
            Globals.PinnedCheckpoints.Any(p => targetEpoch >= p.FirstPardonedEpoch && targetEpoch <= p.LastPardonedEpoch);

        // ── Block start ───────────────────────────────────────────────────────────────────────────

        /// <summary>As the block after the first checkpoint from the gate starts: that checkpoint is justified and final.</summary>
        public static void OnBlockStart(Block block, LiteDatabase? db = null)
        {
            if (block == null) return;
            // A rebuild from stored blocks applies them without validating them again: the pinned block is checked here too.
            if (block.Height > 0 && CheckpointPinRefusal(block.Height - 1, block.PrevHash) is { } notPinned)
                throw new NodeStateFaultException($"{notPinned}; this node's stored chain must be replaced");
            if (FirstEpoch == long.MaxValue) return;
            var first = FinalityVote.HeightOf(FirstEpoch);
            if (block.Height != first + 1 || Checkpoints(db).FindById(FirstEpoch) != null) return;
            Checkpoints(db).Upsert(new FinalityCheckpointRow
            {
                Epoch = FirstEpoch, Hash = block.PrevHash ?? "", Justified = true, JustifiedBySource = FirstEpoch, JustifiedAtHeight = block.Height,
                Final = true, FinalAtHeight = block.Height, LastModifiedHeight = StateWriteContext.StampHeight,
            });
        }

        // ── The votes transaction ─────────────────────────────────────────────────────────────────

        /// <summary>The transaction's data: the votes, each its text and signature, by voter then target.</summary>
        public static string ToData(IEnumerable<FinalityVotePool.Received> votes) =>
            JsonConvert.SerializeObject(new
            {
                Votes = votes.OrderBy(v => v.Vote.TargetEpoch).ThenBy(v => v.Vote.Voter, StringComparer.Ordinal)
                    .Select(v => new { v.Vote.Text, v.Signature }).ToList(),
            });

        public sealed record Carried(FinalityVote Vote, string Signature);

        /// <summary>The votes a transaction's data carries, each field by its exact name; null when it is not that shape.</summary>
        public static List<Carried>? Parse(string? data, long height)
        {
            if (data == null || data.Length > Globals.FinalityTxMaxChars) return null;
            JObject o;
            try { o = ConsensusData.ParseObjectNoDates(data, height); }
            catch { return null; }
            if (o.Count != 1 || !o.TryGetValue("Votes", StringComparison.Ordinal, out var tok) || tok is not JArray arr) return null;
            if (arr.Count == 0 || arr.Count > Globals.FinalityVotesPerTx) return null;
            var list = new List<Carried>();
            foreach (var item in arr)
            {
                if (item is not JObject v || v.Count != 2) return null;
                if (!v.TryGetValue("Text", StringComparison.Ordinal, out var t) || t.Type != JTokenType.String) return null;
                if (!v.TryGetValue("Signature", StringComparison.Ordinal, out var s) || s.Type != JTokenType.String) return null;
                if (!FinalityVote.TryParse(t.Value<string>(), out var vote, out _)) return null;
                list.Add(new Carried(vote!, s.Value<string>()!));
            }
            return list;
        }

        /// <summary>
        /// Why a votes transaction mined at <paramref name="height"/> is refused, or null. The same answer on every node at a
        /// height: chain state as of the parent and this chain's blocks below it. Every vote must be countable but for its
        /// commitment (which only decides whether it counts here): a seat's validly signed vote for this chain, for a
        /// checkpoint of this chain at least Globals.FinalityVoteDelayBlocks below, inside the epochs kept, from a source
        /// justified in state, from a voter of the link whose bond holds at the target, and the first vote of that voter for
        /// that target. A transaction holds each voter and target once.
        /// </summary>
        public static string? Refusal(List<Carried>? votes, long height, LiteDatabase? db = null)
        {
            if (!Active(height)) return "finality votes are not taken at this height";
            if (votes == null) return "the data is not a list of finality votes";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var voters = new Dictionary<long, List<string>>();
            foreach (var c in votes)
            {
                var v = c.Vote;
                if (!seen.Add($"{v.TargetEpoch}|{v.Voter}")) return $"two votes of {v.Voter} for epoch {v.TargetEpoch}";
                if (VoteRefusal(c, height, db, voters) is { } why) return $"{v.Voter} for epoch {v.TargetEpoch}: {why}";
            }
            return null;
        }

        private static string? VoteRefusal(Carried c, long height, LiteDatabase? db, Dictionary<long, List<string>> votersCache)
        {
            var v = c.Vote;
            var targetHeight = FinalityVote.HeightOf(v.TargetEpoch);
            if (v.TargetEpoch <= FirstEpoch) return "the target is not a checkpoint after the first";
            if (targetHeight + Globals.FinalityVoteDelayBlocks > height) return "the target is too near this block";
            if (v.TargetEpoch < FinalityVote.EpochOf(height) - Globals.FinalityVoteKeepEpochs) return "the target is older than the epochs kept";
            if (!string.Equals(v.ChainId, ConsensusMessageFormatter.ChainIdAt(targetHeight), StringComparison.Ordinal)) return "the vote names another chain";
            var target = BlockchainData.GetBlockByHeight(targetHeight);
            if (target == null || !string.Equals(target.Hash, v.TargetHash, StringComparison.OrdinalIgnoreCase)) return "the target is not this chain's checkpoint";
            var source = Checkpoints(db).FindById(v.SourceEpoch);
            if (source == null || !source.Justified || !string.Equals(source.Hash, v.SourceHash, StringComparison.OrdinalIgnoreCase)) return "the source is not a justified checkpoint of this chain";
            if (!votersCache.TryGetValue(v.SourceEpoch, out var voters)) votersCache[v.SourceEpoch] = voters = VotersFor(v.SourceEpoch, db);
            if (!Countable(v.Voter, voters, targetHeight, db)) return "not a voter of the link with a bond held at the target";
            if (Votes(db).FindById($"{v.TargetEpoch}|{v.Voter}") != null) return "this voter's vote for this target is already carried";
            if (string.IsNullOrEmpty(c.Signature) || !SignatureService.VerifySignature(v.Voter, v.Text, c.Signature)) return "the signature is not the voter's";
            return null;
        }

        /// <summary>
        /// Applies a votes transaction (already judged by <see cref="Refusal"/>): each vote is kept, counted when its
        /// commitment is this node's, and each link it touches is counted again.
        /// </summary>
        public static void Apply(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx.TransactionType != TransactionType.FINALITY_VOTES || !Active(height)) return;
            var votes = Parse(tx.Data, height) ?? throw new InvalidOperationException("a finality votes transaction that does not parse was applied");
            var links = new HashSet<(long, long)>();
            foreach (var c in votes)
            {
                var v = c.Vote;
                var mine = CheckpointCommitment.At(FinalityVote.HeightOf(v.TargetEpoch), db)?.Commitment;
                Votes(db).Upsert(new FinalityVoteRow
                {
                    Id = $"{v.TargetEpoch}|{v.Voter}", Voter = v.Voter, SourceEpoch = v.SourceEpoch, SourceHash = v.SourceHash,
                    TargetEpoch = v.TargetEpoch, TargetHash = v.TargetHash, Commitment = v.TargetCommitment, Text = v.Text, Signature = c.Signature,
                    Counted = mine != null && string.Equals(mine, v.TargetCommitment, StringComparison.Ordinal),
                    IncludedAtHeight = height, LastModifiedHeight = StateWriteContext.StampHeight,
                });
                links.Add((v.SourceEpoch, v.TargetEpoch));
                // From the enforce height a vote carried is a sign of life for the seat that cast it.
                if (height >= Globals.FinalityEnforceHeight) ValidatorSeats.NoteSignOfLife(v.Voter, height, db);
            }
            foreach (var (source, target) in links.OrderBy(l => l.Item2).ThenBy(l => l.Item1))
                Count(source, target, height, db);
        }

        private static void Count(long source, long target, long height, LiteDatabase? db)
        {
            var voters = VotersFor(source, db);
            var need = Need(voters.Count);
            var targetHeight = FinalityVote.HeightOf(target);
            var onLink = Votes(db).Find(x => x.TargetEpoch == target && x.SourceEpoch == source).ToList()
                .Where(r => Countable(r.Voter, voters, targetHeight, db)).ToList();

            // Two thirds committed to a state this node does not have: it stops, loudly, rather than go on alone.
            var mine = CheckpointCommitment.At(targetHeight, db)?.Commitment ?? "";
            var other = onLink.Where(r => !r.Counted).GroupBy(r => r.Commitment).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (other != null && other.Count() >= need)
                throw new NodeStateFaultException($"{other.Count()} of {voters.Count} seats committed to state {other.Key} at checkpoint {targetHeight}, and this node's state there is {(mine.Length > 0 ? mine : "not committed")}: it has diverged and must be restored or rebuilt");

            if (onLink.Count(r => r.Counted) < need) return;
            var targetRow = Checkpoints(db).FindById(target);
            if (targetRow == null || !targetRow.Justified)
            {
                var hash = onLink.First(r => r.Counted).TargetHash;
                targetRow = targetRow ?? new FinalityCheckpointRow { Epoch = target };
                targetRow.Hash = hash;
                targetRow.Justified = true;
                targetRow.JustifiedBySource = source;
                targetRow.JustifiedAtHeight = height;
                targetRow.LastModifiedHeight = StateWriteContext.StampHeight;
                Checkpoints(db).Upsert(targetRow);
            }
            if (target == source + 1 && Checkpoints(db).FindById(source) is { Final: false } sourceRow)
            {
                sourceRow.Final = true;
                sourceRow.FinalAtHeight = height;
                sourceRow.LastModifiedHeight = StateWriteContext.StampHeight;
                Checkpoints(db).Upsert(sourceRow);
            }
        }

        /// <summary>The votes this node holds that a block at <paramref name="height"/> could carry now, in transactions of at most the votes a transaction holds.</summary>
        public static List<List<FinalityVotePool.Received>> Includable(long height, LiteDatabase? db = null)
        {
            var current = FinalityVote.EpochOf(height);
            var ready = new List<FinalityVotePool.Received>();
            var cache = new Dictionary<long, List<string>>();
            for (var epoch = current - Globals.FinalityVoteKeepEpochs; epoch <= current; epoch++)
                foreach (var r in FinalityVotePool.ForTarget(epoch))
                    if (VoteRefusal(new Carried(r.Vote, r.Signature), height, db, cache) == null) ready.Add(r);
            return ready.Select((r, i) => (r, i)).GroupBy(x => x.i / Globals.FinalityVotesPerTx).Select(g => g.Select(x => x.r).ToList()).ToList();
        }
    }
}
