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
        internal const string COLLECTION_NAME = "rsrv_attestation_signed";
        internal const string BLOCK_COLLECTION_NAME = "rsrv_attestation_signed_block";
        internal const string PRUNED_COLLECTION_NAME = "rsrv_attestation_pruned";

        /// <summary>Heights below <see cref="Height"/> were pruned from the record (Id = 1): what it held there is unknown.</summary>
        public class PrunedBelow
        {
            public int Id { get; set; } = 1;
            public long Height { get; set; }
        }

        /// <summary>The block this node signed at a height (Id = height).</summary>
        public class SignedHeight
        {
            public long Id { get; set; }
            public string Hash { get; set; } = "";
            /// <summary>The signed block's time; 0 for a claim stored before it was kept (then read from the kept block).</summary>
            public long Timestamp { get; set; }
            /// <summary>Set when the block was proven never to gather a certificate: a block made after it may be signed.</summary>
            public bool Released { get; set; }
            /// <summary>
            /// From <see cref="Globals.SlashableMessageV2Height"/>: every block signed at the height, oldest first, at most
            /// <see cref="AttestationV2.MaxGaveUp"/> + 1, each with the exact text signed (<see cref="SignFor"/>). The fields
            /// above are the last claim's. Null below that height, and then not written at all.
            /// </summary>
            public List<Claim>? Claims { get; set; }
        }

        /// <summary>One block signed at a V2 height, with the bytes signed: they are what every route serves, never rebuilt.</summary>
        public class Claim
        {
            public string Hash { get; set; } = "";
            public long Time { get; set; }
            public string PrevHash { get; set; } = "";
            /// <summary>The committee field signed (<see cref="MembershipChain.TryCommitteeField"/>).</summary>
            public string Committee { get; set; } = "";
            public string Text { get; set; } = "";
            /// <summary>Null until signed: the claim is written before the signature exists.</summary>
            public string? Signature { get; set; }
            /// <summary>The validator address that signed this claim: a signature is served only to the key that made it.</summary>
            public string? Signer { get; set; }
            public bool Released { get; set; }
            /// <summary>
            /// The witnesses this claim's text carries, fixed when it was signed: those that released the earlier claims at the
            /// height (null: none). Served with the text, unchanged for as long as the claim is kept.
            /// </summary>
            public List<AttestationWitness>? Proof { get; set; }
            /// <summary>
            /// Other members' signed texts that proved this block can never be certified (<see cref="ReleaseProof.CheckEntry"/>),
            /// kept when it was released.
            /// </summary>
            public List<AttestationWitness>? ReleaseWitnesses { get; set; }

            internal Claim Copy() => new()
            {
                Hash = Hash, Time = Time, PrevHash = PrevHash, Committee = Committee, Text = Text, Signature = Signature, Signer = Signer, Released = Released,
                Proof = CopyOf(Proof), ReleaseWitnesses = CopyOf(ReleaseWitnesses),
            };

            internal static List<AttestationWitness>? CopyOf(List<AttestationWitness>? list) =>
                list?.Select(w => new AttestationWitness { CasterAddress = w.CasterAddress, Text = w.Text, Signature = w.Signature }).ToList();
        }

        /// <summary>A V2 attestation as this node signed it: the exact text, the signature over it, and the witnesses it carries (null: none).</summary>
        public sealed record SignedAttestation(string Text, string Signature, List<AttestationWitness>? Proof);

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
            /// <summary>The height claims were pruned below (0: none), or null when the store is unavailable.</summary>
            long? LoadPrunedBelow();
            /// <summary>Writes the pruned-below height, on disk before any claim below it is deleted.</summary>
            bool SavePrunedBelow(long height);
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
                    else if (col.FindById(row.Id) is { } held)
                    {
                        // A row this node wrote whose flush failed is still in the database but not in memory: the same claim
                        // is flushed now, not inserted again (which would fail on the key and leave the height unsignable).
                        if (!string.Equals(held.Hash, row.Hash, StringComparison.Ordinal)
                            || !string.Equals(held.Claims?.LastOrDefault()?.Text, row.Claims?.LastOrDefault()?.Text, StringComparison.Ordinal))
                            return false;
                    }
                    else col.Insert(row.Id, row);
                    // On disk before anything is signed over it: a claim lost in a crash would let the height be signed again.
                    return SigningRecord.Durable();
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

            // Every text is kept as it was signed. This database's own mapper trims them, and a block with a space at the end of
            // one was no longer its own hash when this caster offered it again.
            private static readonly LiteDB.BsonMapper AsGiven = MapperOfBlocks();

            private static LiteDB.BsonMapper MapperOfBlocks()
            {
                var mapper = DbContext.CreateDbMapper();
                mapper.EmptyStringToNull = false;
                return mapper;
            }

            public void SaveBlock(Block block)
            {
                try { DbContext.DB_Config?.GetCollection(BLOCK_COLLECTION_NAME).Upsert(AsGiven.ToDocument(new SignedBlock { Id = block.Height, Block = block })); } catch { }
            }

            public Block? LoadBlock(long height)
            {
                try { return DbContext.DB_Config?.GetCollection(BLOCK_COLLECTION_NAME).FindById(height) is { } row ? AsGiven.ToObject<SignedBlock>(row).Block : null; }
                catch { return null; }
            }

            public void DeleteBlocksBelow(long height)
            {
                try { BlockCol()?.DeleteMany(x => x.Id < height); } catch { }
            }

            private static LiteDB.ILiteCollection<PrunedBelow>? PrunedCol() => DbContext.DB_Config?.GetCollection<PrunedBelow>(PRUNED_COLLECTION_NAME);

            public long? LoadPrunedBelow()
            {
                try { return PrunedCol() is { } col ? col.FindById(1)?.Height ?? 0 : null; }
                catch { return null; }
            }

            public bool SavePrunedBelow(long height)
            {
                try
                {
                    var col = PrunedCol();
                    if (col == null) return false;
                    col.Upsert(new PrunedBelow { Id = 1, Height = height });
                    return SigningRecord.Durable();
                }
                catch { return false; }
            }
        }

        /// <summary>Test store: survives <see cref="ForgetMemoryForTests"/> the way the database survives a restart.</summary>
        internal sealed class MemoryStore : IStore
        {
            private readonly Dictionary<long, SignedHeight> _rows = new();
            internal readonly Dictionary<long, Block> Blocks = new();
            public bool Available = true;
            /// <summary>Claim writes that succeed before the store stops taking them (null: no limit), as a stop part-way would.</summary>
            public int? WritesLeft;
            public List<SignedHeight>? Load() => Available ? _rows.Values.Select(Copy).ToList() : null;
            public bool Save(SignedHeight row, bool replace)
            {
                if (!Available || (!replace && _rows.ContainsKey(row.Id))) return false;
                if (WritesLeft is { } left)
                {
                    if (left <= 0) return false;
                    WritesLeft = left - 1;
                }
                _rows[row.Id] = Copy(row);
                return true;
            }
            private static SignedHeight Copy(SignedHeight r) => new() { Id = r.Id, Hash = r.Hash, Timestamp = r.Timestamp, Released = r.Released, Claims = r.Claims?.Select(c => c.Copy()).ToList() };
            public void DeleteBelow(long height) { foreach (var h in _rows.Keys.Where(k => k < height).ToList()) _rows.Remove(h); }
            public void Clear() { _rows.Clear(); Blocks.Clear(); }
            public void SaveBlock(Block block) { if (Available) Blocks[block.Height] = block; }
            public Block? LoadBlock(long height) => Available && Blocks.TryGetValue(height, out var b) ? b : null;
            public void DeleteBlocksBelow(long height) { foreach (var h in Blocks.Keys.Where(k => k < height).ToList()) Blocks.Remove(h); }
            internal long Pruned;
            public long? LoadPrunedBelow() => Available ? Pruned : null;
            public bool SavePrunedBelow(long height) { if (!Available) return false; Pruned = height; return true; }
        }

        private static readonly object Mut = new();
        private static IStore _store = new LiteDbStore();
        private static Dictionary<long, SignedHeight>? _signed;
        /// <summary>Heights this process claimed itself; a claim not among them was read back from before a restart.</summary>
        private static readonly HashSet<long> _claimedThisProcess = new();
        /// <summary>The block bodies found in the store since it was last written, by height: not read again under the lock to see whether they are there.</summary>
        private static Dictionary<long, string> _bodiesKept = new();

        /// <summary>Whether the store keeps <paramref name="block"/> as the body of its height.</summary>
        private static bool KeepsBodyUnsafe(Block block)
        {
            if (_bodiesKept.TryGetValue(block.Height, out var kept) && kept == block.Hash) return true;
            if (_store.LoadBlock(block.Height)?.Hash != block.Hash) return false;
            _bodiesKept[block.Height] = block.Hash;
            return true;
        }

        private static void SaveBodyUnsafe(Block block)
        {
            _bodiesKept = new(); // until it is read back
            _store.SaveBlock(block);
        }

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
            // A V2 height is claimed and signed only by SignFor, which keeps the bytes it signed.
            if (ConsensusMessageFormatter.NamesTheChainAt(height)) return false;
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
            if (ConsensusMessageFormatter.NamesTheChainAt(block.Height)) return false;   // SignFor only, as above
            // The block's time is kept only when the block is its hash, its time bound by it: it orders what this caster may sign later.
            var timestamp = TimeIsBound(block) ? block.Timestamp : 0;
            lock (Mut)
            {
                if (!ClaimUnsafe(block.Height, block.Hash, timestamp)) return false;
                if (!KeepsBodyUnsafe(block))
                {
                    SaveBodyUnsafe(block);
                    _store.DeleteBlocksBelow(block.Height - RetainBlockHeights);
                }
            }
            return true;
        }

        /// <summary>
        /// The only way this node signs a block attestation from <see cref="Globals.SlashableMessageV2Height"/>: the V2 text
        /// (<see cref="AttestationV2"/>) and the signature over it, or null with the reason refused. The claim row keeps the
        /// exact text, written before the signature exists, and the signature once made, so every route serves the same
        /// bytes for one block, across restarts. A block whose hash has a claim is never given a new text.
        ///
        /// The same block as the last claim returns what was stored (signing the stored text when a stop came between the
        /// claim and its signature). Another block is signed only when its time is bound by its hash, and, when the height
        /// holds a claim, only when that claim was released, the block is later than it, has the same parent and the same
        /// committee (never '-'), at most <see cref="AttestationV2.MaxGaveUp"/> blocks were given up there, and the node is
        /// not in bootstrap. Its text then names every block given up at the height, at its time. Field 10 is '-' below
        /// <see cref="Globals.EvidenceRecordHeight"/>, and from it this node's slashing digest as of the block's parent
        /// (<see cref="SlashDigest.ForBlock"/>); a block whose parent this node does not hold, or holds with its state not yet
        /// applied through it, is not signed. A node outvoted on the digest signs nothing (<see cref="SigningRecord.Refusal"/>).
        /// </summary>
        public static SignedAttestation? SignFor(Block block, out string refusal)
        {
            refusal = "";
            if (block == null || string.IsNullOrEmpty(block.Hash)) { refusal = "no block"; return null; }
            if (!ConsensusMessageFormatter.NamesTheChainAt(block.Height)) { refusal = "the height is signed in the V1 form"; return null; }
            var acc = AccountData.GetLocalValidator();
            if (acc?.GetPrivKey == null) { refusal = "this node holds no validator key"; return null; }
            lock (Mut)
            {
                var signed = SignForUnsafe(block, acc, out refusal);
                if (signed == null)
                    CasterLogUtility.Log($"ATTEST-GUARD: h={block.Height} not signing {block.Hash[..Math.Min(16, block.Hash.Length)]}: {refusal}.", "CERT");
                return signed;
            }
        }

        private static SignedAttestation? SignForUnsafe(Block block, Account acc, out string refusal)
        {
            var height = block.Height;
            var signed = Loaded();
            if (signed == null) { refusal = "the signed-height store could not be read"; return null; }
            signed.TryGetValue(height, out var row);
            var claims = row?.Claims;
            // A claim without its text (written by a build that kept none) can be neither served nor given up from here.
            if (row != null && (claims == null || claims.Count == 0)) { refusal = $"the claim on {row.Hash[..Math.Min(16, row.Hash.Length)]} holds no signed text"; return null; }

            // Claims signed under an earlier chain epoch do not bind this one: a signature naming another epoch is never
            // evidence against one naming this epoch, and the epoch is raised exactly where a rollback kept the record.
            var chainNow = ConsensusMessageFormatter.ChainIdAt(height);
            if (claims != null && !(AttestationV2.TryParse(claims[^1].Text, out var lastFields) && lastFields!.Chain == chainNow))
            {
                CasterLogUtility.Log($"ATTEST-GUARD: h={height} {claims.Count} claim(s) from another chain epoch set aside; the height is signed afresh in {chainNow}.", "CERT");
                row = null;
                claims = null;
            }

            // Bytes already signed are served as they are: re-serving them makes no new signature, so nothing holds them back
            // (a node restarted under its floor still helps finish the block it signed).
            // Claims made by another validator key (the operator switched keys on this data folder): neither served under this
            // key's address nor built on. The height is signed again once it leaves the record's window.
            if (claims != null && claims.Any(c => c.Signer != null && !string.Equals(c.Signer, acc.Address, StringComparison.Ordinal)))
            {
                refusal = "the claims at this height were made by another validator key";
                return null;
            }

            if (claims != null && claims[^1].Hash == block.Hash && !string.IsNullOrEmpty(claims[^1].Signature))
            {
                if (!KeepsBodyUnsafe(block) && TimeIsBound(block)) SaveBodyUnsafe(block);
                return SignStoredUnsafe(row!, acc, out refusal);
            }
            // Everything below makes a new signature.
            if (SigningRecord.Refusal(height) is { } notNow) { refusal = notNow; return null; }
            if (RouteRefusal(block) is { } offTip) { refusal = offTip; return null; }
            if (VreeService.StandDownReason(height) is { } standDown) { refusal = standDown; return null; }
            if (MembershipChain.ActivationSigningRefusal(block) is { } activation) { refusal = activation; return null; }

            if (claims != null && claims[^1].Hash == block.Hash)
                return SignStoredUnsafe(row!, acc, out refusal);
            if (claims != null && claims.Any(c => c.Hash == block.Hash)) { refusal = "this block was given up here"; return null; }
            if (!TimeIsBound(block)) { refusal = "the block's time is not bound by its hash"; return null; }
            if (!MembershipChain.TryCommitteeField(block, out var committee)) { refusal = "the block's committee cannot be judged yet"; return null; }

            var gaveUp = new List<GaveUpEntry>();
            List<AttestationWitness>? proof = null;
            if (claims != null)
            {
                var last = claims[^1];
                if (!last.Released) { refusal = $"already signed {last.Hash[..Math.Min(16, last.Hash.Length)]} here"; return null; }
                if (block.Timestamp <= last.Time) { refusal = "the block is not later than the one given up"; return null; }
                if (block.PrevHash != last.PrevHash) { refusal = "the block has another parent than the one given up"; return null; }
                if (committee == AttestationV2.None || committee != last.Committee) { refusal = "the block is not judged by the committee of the one given up"; return null; }
                if (claims.Count > AttestationV2.MaxGaveUp) { refusal = $"{AttestationV2.MaxGaveUp} blocks were already given up here"; return null; }
                if (Globals.IsBootstrapMode) { refusal = "a node in bootstrap signs no second block at a height"; return null; }
                gaveUp = claims.Select(c => new GaveUpEntry(c.Hash, c.Time)).OrderBy(e => e.Hash, StringComparer.Ordinal).ToList();
                proof = claims.Where(c => c.ReleaseWitnesses != null).SelectMany(c => c.ReleaseWitnesses!)
                    .GroupBy(w => (w.CasterAddress, w.Text)).Select(g => g.First()).ToList();
                if (proof.Count == 0) proof = null;
            }

            // Field 10: '-' below the evidence height; from it this node's slashing digest as of the block's parent, which it
            // must hold, with its state applied through it (not while the parent's own state is being applied, nor while a
            // rebuild, restore or rollback has the table below it: its entries may be part-written or taken back).
            string? digest;
            try { digest = SlashDigest.ForBlock(block); }
            catch (Exception ex) { refusal = $"the slashing digest could not be read: {ex.Message}"; return null; }
            if (digest == null) { refusal = "this node does not hold the block's parent: its slashing digest is not known here"; return null; }
            if (digest == SlashDigest.Unsettled) { refusal = $"this node's state is applied through block {StateData.StateAppliedThrough}, not the block's parent: its slashing digest is not settled"; return null; }

            string text;
            AttestationV2Fields fields;
            try
            {
                fields = new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(height), height, block.Hash, block.Validator,
                    block.PrevHash, block.Timestamp, committee, gaveUp, digest);
                text = AttestationV2.Build(fields);
            }
            catch (ArgumentException ex) { refusal = ex.Message; return null; }
            if (claims != null && ReleaseProofRefusal(block, fields, acc.Address, proof) is { } unproven) { refusal = unproven; return null; }

            // The claim, with the text, is on disk before the signature exists.
            var claim = new Claim { Hash = block.Hash, Time = block.Timestamp, PrevHash = block.PrevHash, Committee = committee, Text = text, Proof = proof, Signer = acc.Address };
            var next = new SignedHeight
            {
                Id = height, Hash = block.Hash, Timestamp = block.Timestamp,
                Claims = (claims ?? new List<Claim>()).Select(c => c.Copy()).Append(claim).ToList(),
            };
            if (!_store.Save(next, replace: signed.ContainsKey(height))) { refusal = "the signed-height store could not be written"; return null; }
            signed[height] = next;
            _claimedThisProcess.Add(height);
            if (!KeepsBodyUnsafe(block))
            {
                SaveBodyUnsafe(block);
                _store.DeleteBlocksBelow(height - RetainBlockHeights);
            }
            if (claims != null)
                CasterLogUtility.Log($"ATTEST-GUARD: h={height} signing {block.Hash[..Math.Min(16, block.Hash.Length)]} (time {block.Timestamp}) after giving up {claims.Count} block(s) here, proven never to be certified.", "CERT");
            else if (signed.Count > RetainHeights * 2)
                Prune(signed, height);
            return SignStoredUnsafe(next, acc, out refusal);
        }

        /// <summary>
        /// A new V2 attestation is made only for this node's committed tip (the publisher, after local acceptance) or a block
        /// extending it (the judge): the restart floor bounds what a restored disk signed by the tip it syncs to, and a
        /// signature at any other height would be outside that bound. Null when the block is one of the two.
        /// </summary>
        private static string? RouteRefusal(Block block)
        {
            var tip = Globals.LastBlock;
            if (tip == null) return "this node has no tip";
            if (block.Height == tip.Height && string.Equals(block.Hash, tip.Hash, StringComparison.Ordinal)) return null;
            if (block.Height == tip.Height + 1 && string.Equals(block.PrevHash, tip.Hash, StringComparison.Ordinal)) return null;
            return $"the block is neither this node's tip {tip.Height} nor on it";
        }

        /// <summary>The last claim's stored text and signature; the text is signed now, and the signature stored, when it has none.</summary>
        private static SignedAttestation? SignStoredUnsafe(SignedHeight row, Account acc, out string refusal)
        {
            refusal = "";
            var last = row.Claims![^1];
            if (!string.IsNullOrEmpty(last.Signature))
                return new SignedAttestation(last.Text, last.Signature, Claim.CopyOf(last.Proof));

            var sig = SignatureService.CreateSignature(last.Text, acc.GetPrivKey, acc.PublicKey);
            if (string.IsNullOrEmpty(sig) || sig == "ERROR") { refusal = "the stored text could not be signed"; return null; }
            var withSig = new SignedHeight
            {
                Id = row.Id, Hash = row.Hash, Timestamp = row.Timestamp, Released = row.Released,
                Claims = row.Claims.Select(c => c.Copy()).ToList(),
            };
            withSig.Claims[^1].Signature = sig;
            // A signature not stored is not given out: the next call signs the same stored text again.
            if (!_store.Save(withSig, replace: true)) { refusal = "the signed-height store could not be written"; return null; }
            Loaded()![row.Id] = withSig;
            return new SignedAttestation(last.Text, sig, Claim.CopyOf(last.Proof));
        }

        /// <summary>
        /// Why the text <paramref name="fields"/> of a later block at a height, with the witnesses <paramref name="proof"/> it
        /// would carry, is not signed, or null. From <see cref="Globals.ReleaseProofHeight"/> it is signed only when its
        /// certificate would count it (<see cref="ReleaseProof.Check"/>, judged by the block's own committee as its validation
        /// reads it), so a caster never signs a re-sign that cannot count. Below that height a named, ordered re-sign counts as
        /// it is (the fallback).
        /// </summary>
        private static string? ReleaseProofRefusal(Block block, AttestationV2Fields fields, string signer, List<AttestationWitness>? proof)
        {
            try
            {
                ReleaseProof.Judges? judges;
                using (ConsensusCertificateVerifier.JudgingFromV2(block))
                    judges = ReleaseProof.JudgesAt(block, fields.Committee);
                return ReleaseProof.Check(fields, signer, proof, judges) ? null : "the release proof kept does not prove that every block given up here can never be certified";
            }
            catch (Exception ex) { return $"the release proof could not be checked: {ex.GetType().Name}"; }
        }

        /// <summary>
        /// Gives up the claim on <paramref name="hash"/> at the height, so a block made after it may be signed there. Called
        /// only with proof that the block can never be certified (<see cref="HeldClaimResolver.DeadClaims"/>; from the V2 height,
        /// <paramref name="witnesses"/> that pass <see cref="ReleaseProof.CheckEntry"/>). False when
        /// that is not the claim, its time is not known, or the store cannot be written: the claim then stays.
        /// At a V2 height the claim keeps <paramref name="witnesses"/>, the signed texts that proved it, and the last block a
        /// caster may sign at a height (its <see cref="AttestationV2.MaxGaveUp"/> + 1st) is never given up.
        /// </summary>
        public static bool Release(long height, string hash, IReadOnlyList<AttestationWitness>? witnesses = null)
        {
            lock (Mut)
            {
                var signed = Loaded();
                if (signed == null || !signed.TryGetValue(height, out var claimed) || !string.Equals(claimed.Hash, hash, StringComparison.Ordinal)) return false;
                if (claimed.Released)
                {
                    // Released before its witnesses were in hand: they are kept when they come, until a later block is signed.
                    var last = claimed.Claims?[^1];
                    if (last == null || !(witnesses?.Count > 0) || last.ReleaseWitnesses?.Count > 0) return true;
                    var withWitnesses = new SignedHeight { Id = height, Hash = claimed.Hash, Timestamp = claimed.Timestamp, Released = true, Claims = claimed.Claims!.Select(c => c.Copy()).ToList() };
                    withWitnesses.Claims[^1].ReleaseWitnesses = witnesses.Select(w => new AttestationWitness { CasterAddress = w.CasterAddress, Text = w.Text, Signature = w.Signature }).ToList();
                    if (_store.Save(withWitnesses, replace: true)) signed[height] = withWitnesses;
                    return true;
                }
                if (claimed.Claims?.Count > AttestationV2.MaxGaveUp) return false;
                var time = ClaimedTimeUnsafe(height, claimed);
                if (time <= 0) return false;
                var released = new SignedHeight { Id = height, Hash = claimed.Hash, Timestamp = time, Released = true };
                if (claimed.Claims != null)
                {
                    released.Claims = claimed.Claims.Select(c => c.Copy()).ToList();
                    released.Claims[^1].Released = true;
                    if (witnesses?.Count > 0)
                        released.Claims[^1].ReleaseWitnesses = witnesses.Select(w => new AttestationWitness { CasterAddress = w.CasterAddress, Text = w.Text, Signature = w.Signature }).ToList();
                }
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
            // Read after the lock is given back: anyone may ask (GetSignedBlock), and this node signs under it.
            string? hash;
            Dictionary<long, string> kept;
            lock (Mut) (hash, kept) = (SignedAt(height), _bodiesKept);
            if (hash == null) return null;
            var block = _store.LoadBlock(height);
            if (block == null || block.Height != height || block.Hash != hash) return null;
            lock (Mut) kept[height] = hash; // (nobody's any more when the store was written meanwhile)
            return block;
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

        /// <summary>
        /// Whether the record holds <paramref name="text"/> as one of its claims at <paramref name="height"/> (released or not)
        /// made by <paramref name="signer"/> (a claim kept without its signer counts as this key's), for the own-key alarm
        /// (<see cref="OwnKeyAlarm"/>). Null when it cannot say: the store cannot be read, or the height is below where the
        /// record was pruned, so a claim it held there is gone.
        /// </summary>
        public static bool? HoldsText(long height, string text, string signer)
        {
            lock (Mut)
            {
                var signed = Loaded();
                // Its own text first, from memory: anyone can send this node one it made, as often as they like.
                if (signed?.TryGetValue(height, out var row) == true
                    && row.Claims?.Any(c => string.Equals(c.Text, text, StringComparison.Ordinal)
                                         && (c.Signer == null || string.Equals(c.Signer, signer, StringComparison.Ordinal))) == true)
                    return true;
                if (signed == null || _store.LoadPrunedBelow() is not { } prunedBelow || height < prunedBelow) return null;
                return false;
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

        /// <summary>
        /// Drops the claims more than <see cref="RetainHeights"/> below <paramref name="current"/>. Where it pruned is on disk
        /// first, so the own-key alarm can tell a claim pruned from one never made (<see cref="HoldsText"/>); when that cannot
        /// be written nothing is dropped this time.
        /// </summary>
        private static void Prune(Dictionary<long, SignedHeight> signed, long current)
        {
            var cutoff = current - RetainHeights;
            var prunedBelow = _store.LoadPrunedBelow();
            if (prunedBelow == null || (cutoff > prunedBelow && !_store.SavePrunedBelow(cutoff)))
            {
                ErrorLogUtility.LogError($"The attestation guard could not record pruning below {cutoff}; its claims are kept for now.", "AttestationGuard.Prune()");
                return;
            }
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
                _claimedThisProcess.Clear(); _bodiesKept = new();
                return store;
            }
        }

        /// <summary>Test hook: <paramref name="store"/> as this node's, read afresh, as one of several casters a test runs in turn.</summary>
        internal static void UseStoreForTests(MemoryStore store)
        {
            lock (Mut) { _store = store; _signed = null; _claimedThisProcess.Clear(); _bodiesKept = new(); }
        }

        /// <summary>Test hook: the node's own database store, as production has it, and no cached claims.</summary>
        internal static void UseDatabaseStoreForTests()
        {
            lock (Mut) { _store = new LiteDbStore(); _signed = null; _claimedThisProcess.Clear(); _bodiesKept = new(); }
            SigningRecord.UseMemoryForTests(false);
        }

        /// <summary>Test hook: what a restart does — the cache is gone, the store is not.</summary>
        internal static void ForgetMemoryForTests()
        {
            lock (Mut) { _signed = null; _claimedThisProcess.Clear(); _bodiesKept = new(); }
        }
    }
}
