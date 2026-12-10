using VerifiedXCore.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// A caster signs at most one block per height. Its attestation is what makes a block's certificate valid, so signing
    /// two different blocks at one height (equivocation) lets two competing blocks both reach a quorum — the precondition
    /// for a committed fork. Both signing sites (the pre-commit certificate attach and the post-acceptance publisher)
    /// claim the height here first; a second, different hash at a claimed height is refused.
    ///
    /// The claim is written to disk before the signature exists, so a restart cannot make the caster forget what it
    /// signed (it used to live in memory only). When the store cannot be read or written the claim is refused: a caster
    /// that cannot tell what it signed does not sign.
    ///
    /// A claim is given up only on proof that its block can never be certified (<see cref="Release"/>), and the caster
    /// then signs only a block made after it: a block's time orders the blocks offered at one height, and a caster never
    /// signs one older than, or as old as, one it signed. So a member that signed a block made later than B, or another
    /// block as old as B, never signs B; once a quorum of members has, B cannot gather a certificate, and its holders may
    /// move on without two blocks at one height ever being certified (<see cref="HeldClaimResolver"/>).
    /// </summary>
    public static class AttestationGuard
    {
        /// <summary>Heights of claims kept below the newest: the signing record's window (<see cref="SigningRecord"/>).</summary>
        internal static long RetainHeights => Math.Max(200, Globals.SigningRecordBlocks);
        /// <summary>How many heights below the newest claim a signed block's body is kept: only one not yet committed is ever asked for.</summary>
        private const long RetainBlockHeights = 2;
        private const string COLLECTION_NAME = "rsrv_attestation_signed";
        private const string BLOCK_COLLECTION_NAME = "rsrv_attestation_signed_block";

        /// <summary>The block this node signed at a height (Id = height).</summary>
        public class SignedHeight
        {
            public long Id { get; set; }
            public string Hash { get; set; } = "";
            /// <summary>The signed block's time; 0 for a claim stored before it was kept (then read from the kept block).</summary>
            public long Timestamp { get; set; }
            /// <summary>Set when the block was proven never to gather a certificate: a block made after it may be signed.</summary>
            public bool Released { get; set; }
        }

        /// <summary>The block this node signed at a height (Id = height), kept so it can be offered again after a restart.</summary>
        public class SignedBlock
        {
            public long Id { get; set; }
            public Block? Block { get; set; }
        }

        internal interface IStore
        {
            /// <summary>Every stored claim, or null when the store is unavailable.</summary>
            List<SignedHeight>? Load();
            /// <summary>Writes a claim: a new one only where none is stored, or (<paramref name="replace"/>) over the stored one.</summary>
            bool Save(SignedHeight row, bool replace);
            void DeleteBelow(long height);
            void Clear();
            void SaveBlock(Block block);
            Block? LoadBlock(long height);
            void DeleteBlocksBelow(long height);
        }

        private sealed class LiteDbStore : IStore
        {
            private static LiteDB.ILiteCollection<SignedHeight>? Col() => DbContext.DB_Config?.GetCollection<SignedHeight>(COLLECTION_NAME);

            public List<SignedHeight>? Load()
            {
                try { return Col()?.FindAll().ToList(); }
                catch { return null; }
            }

            public bool Save(SignedHeight row, bool replace)
            {
                try
                {
                    var col = Col();
                    if (col == null) return false;
                    if (replace) col.Upsert(row);
                    else col.Insert(row.Id, row);
                    return true;
                }
                catch { return false; }
            }

            public void DeleteBelow(long height)
            {
                try { Col()?.DeleteMany(x => x.Id < height); } catch { }
            }

            public void Clear()
            {
                try { Col()?.DeleteAll(); BlockCol()?.DeleteAll(); } catch { }
            }

            private static LiteDB.ILiteCollection<SignedBlock>? BlockCol() => DbContext.DB_Config?.GetCollection<SignedBlock>(BLOCK_COLLECTION_NAME);

            public void SaveBlock(Block block)
            {
                try { BlockCol()?.Upsert(new SignedBlock { Id = block.Height, Block = block }); } catch { }
            }

            public Block? LoadBlock(long height)
            {
                try { return BlockCol()?.FindById(height)?.Block; }
                catch { return null; }
            }

            public void DeleteBlocksBelow(long height)
            {
                try { BlockCol()?.DeleteMany(x => x.Id < height); } catch { }
            }
        }

        /// <summary>Test store: survives <see cref="ForgetMemoryForTests"/> the way the database survives a restart.</summary>
        internal sealed class MemoryStore : IStore
        {
            private readonly Dictionary<long, SignedHeight> _rows = new();
            internal readonly Dictionary<long, Block> Blocks = new();
            public bool Available = true;
            public List<SignedHeight>? Load() => Available ? _rows.Values.Select(Copy).ToList() : null;
            public bool Save(SignedHeight row, bool replace)
            {
                if (!Available || (!replace && _rows.ContainsKey(row.Id))) return false;
                _rows[row.Id] = Copy(row);
                return true;
            }
            private static SignedHeight Copy(SignedHeight r) => new() { Id = r.Id, Hash = r.Hash, Timestamp = r.Timestamp, Released = r.Released };
            public void DeleteBelow(long height) { foreach (var h in _rows.Keys.Where(k => k < height).ToList()) _rows.Remove(h); }
            public void Clear() { _rows.Clear(); Blocks.Clear(); }
            public void SaveBlock(Block block) { if (Available) Blocks[block.Height] = block; }
            public Block? LoadBlock(long height) => Available && Blocks.TryGetValue(height, out var b) ? b : null;
            public void DeleteBlocksBelow(long height) { foreach (var h in Blocks.Keys.Where(k => k < height).ToList()) Blocks.Remove(h); }
        }

        private static readonly object Mut = new();
        private static IStore _store = new LiteDbStore();
        private static Dictionary<long, SignedHeight>? _signed;
        /// <summary>Heights this process claimed itself; a claim not among them was read back from before a restart.</summary>
        private static readonly HashSet<long> _claimedThisProcess = new();

        /// <summary>The stored claims, read once per process; null while the store is unavailable (retried on the next call).</summary>
        private static Dictionary<long, SignedHeight>? Loaded()
        {
            if (_signed != null) return _signed;
            var rows = _store.Load();
            if (rows == null) return null;
            _signed = rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
            return _signed;
        }

        /// <summary>True when this node may sign <paramref name="hash"/> at <paramref name="height"/>: nothing signed there yet, or the same hash.</summary>
        public static bool TryClaim(long height, string? hash)
        {
            if (string.IsNullOrEmpty(hash)) return false;
            lock (Mut)
                return ClaimUnsafe(height, hash, 0);
        }

        private static bool ClaimUnsafe(long height, string hash, long timestamp)
        {
            var signed = Loaded();
            if (signed == null) return false;
            if (signed.TryGetValue(height, out var claimed) && string.Equals(claimed.Hash, hash, StringComparison.Ordinal))
                return true;   // the same block again: nothing new is signed
            if (SigningRecord.Refusal(height) is { } refusal)
            {
                CasterLogUtility.Log($"ATTEST-GUARD: h={height} not signing {hash[..Math.Min(16, hash.Length)]}: {refusal}.", "CERT");
                return false;
            }
            if (claimed != null)
            {
                // Another block: only once the claimed one was proven never to be certified, and only one made after it.
                var claimedTime = ClaimedTimeUnsafe(height, claimed);
                if (!claimed.Released || claimedTime <= 0 || timestamp <= claimedTime) return false;
                var moved = new SignedHeight { Id = height, Hash = hash, Timestamp = timestamp };
                if (!_store.Save(moved, replace: true)) return false;
                signed[height] = moved;
                _claimedThisProcess.Add(height);
                CasterLogUtility.Log($"ATTEST-GUARD: h={height} signing {hash[..Math.Min(16, hash.Length)]} (time {timestamp}) after giving up {claimed.Hash[..Math.Min(16, claimed.Hash.Length)]} (time {claimedTime}), proven never to be certified.", "CERT");
                return true;
            }
            var row = new SignedHeight { Id = height, Hash = hash, Timestamp = timestamp };
            if (!_store.Save(row, replace: false)) return false;
            signed[height] = row;
            _claimedThisProcess.Add(height);
            if (signed.Count > RetainHeights * 2)
                Prune(signed, height);
            return true;
        }

        /// <summary>The claimed block's time: as stored with the claim, else from the kept block when it is the claimed one; 0 unknown.</summary>
        private static long ClaimedTimeUnsafe(long height, SignedHeight claimed)
        {
            if (claimed.Timestamp > 0) return claimed.Timestamp;
            var kept = _store.LoadBlock(height);
            return kept != null && kept.Height == height && kept.Hash == claimed.Hash && TimeIsBound(kept) ? kept.Timestamp : 0;
        }

        /// <summary>
        /// Whether <paramref name="block"/>'s time is the one its hash was made with. The hash joins the time and the
        /// transaction count with nothing between them, so a copy moving digits from one to the other hashes the same: the
        /// count must be the block's transactions, and the merkle root theirs, before the time can be read from the block.
        /// A block that cannot be read so (a peer's, with a missing transaction or a hash that is not hex) is not bound.
        /// </summary>
        public static bool TimeIsBound(Block? block)
        {
            try
            {
                return block?.Transactions != null && block.NumOfTx == block.Transactions.Count
                    && block.Transactions.All(t => t != null && !string.IsNullOrEmpty(t.Hash))
                    && string.Equals(block.MerkleRoot, block.MerkleRootOf(), StringComparison.Ordinal)
                    && string.Equals(block.GetBlockHash(), block.Hash, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        /// <summary>
        /// <see cref="TryClaim(long, string?)"/> for <paramref name="block"/>, keeping the block itself beside the claim. A
        /// claim outlives a restart and the round that made it; with the block kept, the block can be offered again and
        /// finished (<see cref="HeldClaimResolver"/>) instead of holding the height against every other block. A block
        /// other than the claimed one is taken only when the claim was released and the block was made after it.
        /// </summary>
        public static bool TryClaim(Block block)
        {
            if (block == null || string.IsNullOrEmpty(block.Hash)) return false;
            // The block's time is kept only when the block is its hash, its time bound by it: it orders what this caster may sign later.
            var timestamp = TimeIsBound(block) ? block.Timestamp : 0;
            lock (Mut)
            {
                if (!ClaimUnsafe(block.Height, block.Hash, timestamp)) return false;
                if (_store.LoadBlock(block.Height)?.Hash != block.Hash)
                {
                    _store.SaveBlock(block);
                    _store.DeleteBlocksBelow(block.Height - RetainBlockHeights);
                }
            }
            return true;
        }

        /// <summary>
        /// Gives up the claim on <paramref name="hash"/> at the height, so a block made after it may be signed there. Called
        /// only with proof that the block can never be certified (<see cref="HeldClaimResolver.DeadClaims"/>). False when
        /// that is not the claim, its time is not known, or the store cannot be written: the claim then stays.
        /// </summary>
        public static bool Release(long height, string hash)
        {
            lock (Mut)
            {
                var signed = Loaded();
                if (signed == null || !signed.TryGetValue(height, out var claimed) || !string.Equals(claimed.Hash, hash, StringComparison.Ordinal)) return false;
                if (claimed.Released) return true;
                var time = ClaimedTimeUnsafe(height, claimed);
                if (time <= 0) return false;
                var released = new SignedHeight { Id = height, Hash = claimed.Hash, Timestamp = time, Released = true };
                if (!_store.Save(released, replace: true)) return false;
                signed[height] = released;
                CasterLogUtility.Log($"ATTEST-GUARD: h={height} gave up {hash[..Math.Min(16, hash.Length)]}: a quorum signed blocks that rule it out.", "CERT");
                return true;
            }
        }

        /// <summary>Whether the claim at the height was given up (<see cref="Release"/>).</summary>
        public static bool ReleasedAt(long height)
        {
            lock (Mut)
            {
                var signed = Loaded();
                return signed != null && signed.TryGetValue(height, out var row) && row.Released;
            }
        }

        /// <summary>The block this node signed at the height, when it kept it and it is the claimed one; null otherwise.</summary>
        public static Block? SignedBlockAt(long height)
        {
            lock (Mut)
            {
                var signed = Loaded();
                if (signed == null || !signed.TryGetValue(height, out var row)) return null;
                var block = _store.LoadBlock(height);
                return block != null && block.Height == height && block.Hash == row.Hash ? block : null;
            }
        }

        /// <summary>Whether the claim at the height was read back from before this process started (none: false).</summary>
        public static bool ClaimedBeforeStart(long height)
        {
            lock (Mut)
            {
                var signed = Loaded();
                return signed != null && signed.ContainsKey(height) && !_claimedThisProcess.Contains(height);
            }
        }

        /// <summary>The hash this node signed at the height, if any.</summary>
        public static string? SignedAt(long height)
        {
            lock (Mut)
            {
                var signed = Loaded();
                return signed != null && signed.TryGetValue(height, out var row) ? row.Hash : null;
            }
        }

        private static void Prune(Dictionary<long, SignedHeight> signed, long current)
        {
            var cutoff = current - RetainHeights;
            foreach (var h in signed.Keys.Where(k => k < cutoff).ToList())
                signed.Remove(h);
            _store.DeleteBelow(cutoff);
        }

        /// <summary>
        /// Operator reset (localhost endpoint). The claims are kept: forgetting them would let this node sign a second
        /// block at a height it signed. Instead the node signs nothing slashable for the signing record's window from its
        /// tip (<see cref="SigningRecord.Silence"/>); a claim proven never to be certified is still given up by
        /// <see cref="Release"/>. Returns the claims kept and the height silenced through (-1 when it could not be set).
        /// </summary>
        public static (int ClaimsKept, long SilencedThrough) ClearForOperatorReset()
        {
            lock (Mut)
            {
                var count = Loaded()?.Count ?? 0;
                var tip = Math.Max(Globals.LastBlock?.Height ?? 0, count > 0 ? Loaded()!.Keys.Max() : 0);
                var through = SigningRecord.Silence(tip + Globals.SigningRecordBlocks, "the operator cleared the attestation guard");
                CasterLogUtility.Log($"ATTEST-GUARD: OPERATOR RESET — kept {count} signed-height claim(s); nothing slashable is signed through {through}.", "CERT");
                return (count, through);
            }
        }

        /// <summary>Test hook: a fresh in-memory store and no cached claims.</summary>
        internal static MemoryStore ResetForTests()
        {
            lock (Mut)
            {
                var store = new MemoryStore();
                _store = store;
                SigningRecord.UseMemoryForTests(true);
                _signed = null;
                _claimedThisProcess.Clear();
                return store;
            }
        }

        /// <summary>Test hook: the node's own database store, as production has it, and no cached claims.</summary>
        internal static void UseDatabaseStoreForTests()
        {
            lock (Mut) { _store = new LiteDbStore(); _signed = null; _claimedThisProcess.Clear(); }
            SigningRecord.UseMemoryForTests(false);
        }

        /// <summary>Test hook: what a restart does — the cache is gone, the store is not.</summary>
        internal static void ForgetMemoryForTests()
        {
            lock (Mut) { _signed = null; _claimedThisProcess.Clear(); }
        }
    }
}
