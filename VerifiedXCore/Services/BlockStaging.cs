using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// VX-19: the only way a block enters <see cref="BlockDownloadService.BlockDict"/> (the staging map ValidateBlocks
    /// drains contiguously from tip+1).
    ///
    /// Before: the general hub (and the gossip client) staged ANY block above the tip whose ChainRefId matched — no
    /// header, hash, size or duplicate check — and ValidateBlocks only ever evicts heights below the tip, so blocks at
    /// non-contiguous future heights were held forever. The queue cost was the wire Size (a negative value credited the
    /// budget).
    ///
    /// Now:
    ///  - Unsolicited blocks (gossip pushes) go through <see cref="TryStageGossip"/>: only the next height (tip+1) is
    ///    staged, after a hash recompute, a local size check, a version check, a validator-signature check and a
    ///    known-producer check (<see cref="PassesGossipPreChecks"/>). Anything else is not stored; the caller may start
    ///    the normal downloader instead, which fetches from peers and validates in order.
    ///  - Solicited blocks (the downloader, a GetBlock reply, our own agreed block, a caster's correction) go through
    ///    <see cref="Stage"/>: deduplicated, no gossip caps.
    ///  - Every insert is de-duplicated by hash; list mutation is locked; gossip staging is capped in total entries,
    ///    bytes (locally measured) and per source; entries at non-contiguous heights older than 10 minutes are evicted.
    /// </summary>
    public static class BlockStaging
    {
        public const int MaxStagedBlocks = 2_000;
        public const int MaxStagedPerSource = 50;
        public const long MaxStagedBytes = 100L * 1024 * 1024;
        public const long StaleSeconds = 600;

        private static readonly object _lock = new();
        // hash -> (added unix time, locally measured size, source, whether this copy keeps its place: StaysStaged)
        private static readonly ConcurrentDictionary<string, (long AddedAt, long Size, string Source, bool Stays)> _meta = new(StringComparer.Ordinal);

        /// <summary>
        /// Locally measured serialized size — never the wire Size field. The bytes are counted as they are written and
        /// never kept, and counting stops once the block is larger than any block may be: the figure is then just past
        /// that limit, not the full size, so measuring costs no more than the largest valid block does. A caller that
        /// compares with another limit passes it as <paramref name="limit"/>.
        /// </summary>
        public static long LocalSize(Block? block, long? limit = null)
        {
            if (block == null) return 0;
            var counter = new ByteCounter(limit ?? (Globals.MaxBlockSizeBytes > 0 ? Globals.MaxBlockSizeBytes : 10_485_760));
            try
            {
                using var json = new JsonTextWriter(counter) { CloseOutput = false };
                JsonSerializer.CreateDefault().Serialize(json, block);
                json.Flush();
                return counter.Finish();
            }
            catch { return counter.Count > counter.Limit ? counter.Count : long.MaxValue; }
        }

        /// <summary>Counts the UTF-8 bytes of what is written to it and keeps none of them.</summary>
        private sealed class ByteCounter : TextWriter
        {
            public sealed class PastLimit : Exception { }

            private bool _pendingHigh; // a high surrogate whose other half may come with the next write
            public long Limit { get; }
            public long Count { get; private set; }

            public ByteCounter(long limit) : base(System.Globalization.CultureInfo.InvariantCulture) { Limit = limit; }

            public override Encoding Encoding => Encoding.UTF8;

            public override void Write(char value) => Write(stackalloc char[] { value });
            public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));
            public override void Write(string? value) => Write(value.AsSpan());

            public override void Write(ReadOnlySpan<char> chars)
            {
                long bytes = 0;
                foreach (var c in chars)
                {
                    if (_pendingHigh)
                    {
                        _pendingHigh = false;
                        if (char.IsLowSurrogate(c)) { bytes += 4; continue; }
                        bytes += 3; // unpaired: written as the replacement character
                    }
                    if (c < 0x80) bytes += 1;
                    else if (c < 0x800) bytes += 2;
                    else if (char.IsHighSurrogate(c)) _pendingHigh = true;
                    else bytes += 3;
                }
                Count += bytes;
                if (Count > Limit) throw new PastLimit();
            }

            /// <summary>The total, counting a surrogate left unpaired at the end as an encoder writes it.</summary>
            public long Finish()
            {
                if (_pendingHigh) { _pendingHigh = false; Count += 3; }
                return Count;
            }
        }

        /// <summary>
        /// Queue cost for a received block: about the memory the decoded block holds while it waits, two bytes a
        /// character of its text and a fixed amount for each text and object, at least 1 KB. It is counted from the
        /// block's fields and writes nothing out: it runs for every block a peer sends, before any check of the block.
        /// </summary>
        public static int QueueCost(Block? block)
        {
            if (block == null) return 1024;
            long cost = 1024 + Held(block.ChainRefId) + Held(block.Hash) + Held(block.PrevHash) + Held(block.MerkleRoot)
                + Held(block.StateRoot) + Held(block.Validator) + Held(block.ValidatorSignature) + Held(block.ValidatorAnswer)
                + Held(block.AdjudicatorSignature) + Held(block.VrfProof) + Held(block.VrfMix) + Held(block.MembershipRecord);
            if (block.Transactions != null)
                foreach (var tx in block.Transactions)
                    cost += HeldObjectBytes + (tx == null ? 0 : Held(tx.Hash) + Held(tx.ToAddress) + Held(tx.FromAddress) + Held(tx.Data) + Held(tx.Signature));
            // Every entry holds its place in the list, an empty one too: each costs at least what an object does.
            if (block.MembershipRun != null)
                foreach (var record in block.MembershipRun)
                    cost += record == null ? HeldObjectBytes : Held(record);
            if (block.ConsensusCertificate is { } certificate)
            {
                cost += HeldObjectBytes + Held(certificate.BlockHash) + Held(certificate.WinnerAddress) + Held(certificate.PrevHash);
                if (certificate.Attestations != null)
                    foreach (var a in certificate.Attestations)
                        cost += HeldObjectBytes + (a == null ? 0 : Held(a.CasterAddress) + Held(a.Signature) + Held(a.Text) + Held(a.Proof));
            }
            return (int)Math.Min(int.MaxValue, cost);
        }

        /// <summary>What an object of a decoded block takes beside its text: its own fields, and its place in a list.</summary>
        internal const int HeldObjectBytes = 160;

        /// <summary>What a decoded text takes: two bytes a character, and the text's own header.</summary>
        private static long Held(string? text) => text == null ? 0 : 32 + 2L * text.Length;

        private static long Held(List<AttestationWitness>? witnesses)
        {
            long cost = 0;
            if (witnesses != null)
                foreach (var w in witnesses)
                    cost += HeldObjectBytes + (w == null ? 0 : Held(w.CasterAddress) + Held(w.Text) + Held(w.Signature));
            return cost;
        }

        private static long Held(CasterMembershipRecord? record)
        {
            if (record == null) return 0;
            long cost = HeldObjectBytes + Held(record.PrevRecordHash) + Held(record.RecordHash) + Held(record.ChangeType)
                + Held(record.ChangedAddress) + Held(record.EpochHash);
            if (record.Casters != null)
                foreach (var c in record.Casters)
                    cost += HeldObjectBytes + (c == null ? 0 : Held(c.Address) + Held(c.PeerIP) + Held(c.PublicKey));
            if (record.Signatures != null)
                foreach (var s in record.Signatures)
                    cost += HeldObjectBytes + (s == null ? 0 : Held(s.SignerAddress) + Held(s.Signature));
            if (record.Replaced != null)
                foreach (var replaced in record.Replaced)
                    cost += 8 + Held(replaced);
            return cost;
        }

        /// <summary>
        /// Checks for an unsolicited block before it is staged. Consensus rules that ValidateBlock also enforces
        /// (header hash, validator signature, version), plus local limits. Deliberately NOT the parent-hash check: a node
        /// on a minority fork must still stage the network's next block so ValidateBlock's PREVHASH-MISMATCH recovery runs.
        /// </summary>
        public static bool PassesGossipPreChecks(Block? block, out string reason)
        {
            reason = "";
            if (block == null) { reason = "null block"; return false; }
            if (block.ChainRefId != BlockchainData.ChainRef) { reason = "wrong chain"; return false; }
            if (GenesisRules.Refusal(block) is { } why) { reason = why; return false; }
            if (block.Size < 0) { reason = "negative size"; return false; }
            if (StaysStaged(block, out _)) { reason = "already staged"; return false; } // many peers push the same block
            TrimCertificate(block);   // measured as it would be kept
            var size = LocalSize(block);
            var maxSize = Globals.MaxBlockSizeBytes > 0 ? Globals.MaxBlockSizeBytes : 10_485_760; // unset → config default (10 MB)
            if (size > maxSize) { reason = $"size {size} exceeds {maxSize}"; return false; }
            if (block.Height != Globals.LastBlock.Height + 1) { reason = $"not the next height (tip {Globals.LastBlock.Height}, block {block.Height})"; return false; }
            if (block.Version != BlockVersionUtility.GetBlockVersion(block.Height)) { reason = "wrong version"; return false; }
            string recomputed;
            try { recomputed = block.GetBlockHash(); } catch { reason = "malformed header"; return false; }
            if (string.IsNullOrEmpty(block.Hash) || !string.Equals(block.Hash, recomputed, StringComparison.Ordinal)) { reason = "hash does not match header"; return false; }
            bool sigOk;
            try { sigOk = SignatureService.VerifySignature(block.Validator, block.Hash, block.ValidatorSignature); } catch { sigOk = false; }
            if (!sigOk) { reason = "bad validator signature"; return false; }
            if (!IsKnownProducer(block.Validator)) { reason = "producer not a known validator or caster"; return false; }
            if (!IsWhole(block)) { reason = "merkle root does not match its transactions"; return false; }
            return true;
        }

        /// <summary>
        /// Whether a block's root is that of its transactions (<see cref="Block.HasItsRoot"/>), as validation asks. Blocks are staged by their hash,
        /// which covers the root and not the transactions. One whose transactions cannot be read is not whole.
        /// </summary>
        private static bool IsWhole(Block block)
        {
            try { return block.HasItsRoot(); }
            catch { return false; }
        }

        /// <summary>
        /// The producer must be in this node's validator registry or caster set. A node with no registry at all (a plain
        /// wallet node that never learned one) cannot apply this filter; it relies on the signature check and on full
        /// validation, which still runs before anything is committed.
        /// </summary>
        private static bool IsKnownProducer(string? address)
        {
            if (string.IsNullOrEmpty(address)) return false;
            if (Globals.NetworkValidators.ContainsKey(address)) return true;
            if (Globals.BlockCasters.ToList().Any(c => c.ValidatorAddress == address)) return true;
            return Globals.NetworkValidators.IsEmpty && Globals.BlockCasters.IsEmpty;
        }

        /// <summary>
        /// The most entries a staged block's certificate keeps: well above any committee (at most five casters, or the
        /// seeds), far below what fills a block store document.
        /// </summary>
        public const int MaxCertificateEntries = 64;

        /// <summary>The longest caster address an entry may name (an address is 34 characters).</summary>
        public const int MaxAttestationAddressChars = 64;

        /// <summary>The longest signature an entry may carry (a signature and its public key are about 190 characters).</summary>
        public const int MaxAttestationSignatureChars = 512;

        /// <summary>Direct validation judges the received list first. If trimming changes it, or it still
        /// holds more entries than are taken unread (<see cref="Signers"/>),
        /// keep the entries that counted, even when an older rule counted a later entry
        /// for the same address or the committee's entries followed the storage limit.
        /// Entries no more than the committee has members are cut only when the ones left still certify the block.
        /// An entry with witnesses keeps those its release proof is made of (<see cref="KeepProvingWitnesses"/>).</summary>
        internal static void TrimStoredCertificate(Block block)
        {
            var certificate = block.ConsensusCertificate;
            if (certificate?.Attestations is not { Count: > 0 } original) return;
            TrimCertificate(block);
            if (!ConsensusCertificateVerifier.Required(block)) return;
            var verified = new Dictionary<(string, string, string), bool>(); // no witness's signature is checked twice for one block
            KeepCountedEntries(block, certificate, original, verified);
            KeepProvingWitnesses(block, certificate, verified);
        }

        private static void KeepCountedEntries(Block block, ConsensusCertificate certificate, List<CasterAttestation> original,
            Dictionary<(string, string, string), bool> verified)
        {
            var whole = ReferenceEquals(original, certificate.Attestations);
            var (needed, most) = Signers(block);
            if (whole && original.Count <= needed) return;

            var counted = VreeService.CountedEntries(block, original, MaxCertificateEntries, verified);
            if (counted.Count == 0 || whole && original.Count <= most && counted.Count < needed) return;
            // A vote already verified at an earlier height may need the node's shorter
            // spelling to fit on disk. Keep all other signatures exactly as received.
            if (!SignatureSpelling.StrictAt(block.Height))
            {
                for (var i = 0; i < counted.Count; i++)
                {
                    var entry = counted[i];
                    if (entry.Signature.Length <= MaxAttestationSignatureChars) continue;
                    // The original entry is still needed by the local watcher.
                    counted[i] = new CasterAttestation
                    {
                        CasterAddress = entry.CasterAddress, Signature = SignatureSpelling.NodeForm(entry.Signature),
                        Timestamp = entry.Timestamp, Text = entry.Text, Proof = entry.Proof
                    };
                }
            }
            certificate.Attestations = counted;
            TrimCertificate(block);
        }

        /// <summary>
        /// Neither the block's hash nor a vote's signature covers the witnesses beside the vote, so whoever passes a block on, or the
        /// vote's own signer, can add some that prove nothing. The verifier passes over them; the stored copy keeps, for each block a vote
        /// names as given up, only one proving witness of each other member (<see cref="ReleaseProof.Proving"/>). A vote whose judges cannot be read
        /// here, or whose witnesses do not prove what it names, is left as it is. The entries received are not changed.
        /// </summary>
        private static void KeepProvingWitnesses(Block block, ConsensusCertificate certificate, Dictionary<(string, string, string), bool> verified)
        {
            var entries = certificate.Attestations;
            if (!entries.Any(a => a.Proof is { Count: > 0 })) return;
            using var judging = ConsensusCertificateVerifier.JudgingFromV2(block);
            if (AttestationV2.ExpectedFor(block) is not { } expected || ReleaseProof.JudgesAt(block, expected.Committee) is not { } judges) return;
            var kept = entries.Select(a =>
            {
                if (a.Proof is not { Count: > 0 } || !AttestationV2.TryParse(a.Text, out var text) || !AttestationV2.Names(text!, expected)) return a;
                var proving = ReleaseProof.Proving(text!, a.CasterAddress, a.Proof, judges, verified);
                return proving == null || proving.Count == a.Proof.Count ? a : new CasterAttestation
                {
                    CasterAddress = a.CasterAddress, Signature = a.Signature, Timestamp = a.Timestamp, Text = a.Text, Proof = proving.Count > 0 ? proving : null
                };
            }).ToList();
            if (!kept.SequenceEqual(entries)) certificate.Attestations = kept;
        }

        /// <summary>
        /// How many entries this block's certificate needs, and the most its committee can have signed. Where the membership chain gives
        /// the committee, it is the same on every node, and an entry beside the needed ones is read before it is stored: it need not be a
        /// member's, and one naming a given-up block can carry some 30,000 characters of witnesses.
        /// Elsewhere this node's own records give it, and a node still catching up can hold older ones than the block's signers: an honest
        /// certificate of a larger committee than it knows is stored as it came, so only what no committee reaches is too many.
        /// </summary>
        private static (int Needed, int Most) Signers(Block block) => MembershipChain.ActiveAt(block.Height)
            ? (ConsensusCertificateVerifier.RequiredAttestationsFor(block), ConsensusCertificateVerifier.AttestorSetFor(block).Count)
            : (VreeService.MaxProbeAttestations, VreeService.MaxProbeAttestations);

        /// <summary>
        /// Cuts a block's certificate down to entries that could count: named and signed, no longer than an address and a
        /// signature can be, one per address, at most <see cref="MaxCertificateEntries"/>. The certificate is not covered by the block's hash, so whoever passes a block
        /// on can add to it; a copy with a few hundred thousand empty entries still verified, and was too large to store.
        /// An honest certificate (one attestation per committee member) is left as it is. Each kept entry carries only what a
        /// rule at the block's height reads (<see cref="ConsensusCertificateVerifier.KeepReadFields(CasterAttestation, long)"/>):
        /// below Globals.SlashableMessageV2Height no text and no witnesses, before the block is sized or kept.
        /// </summary>
        public static void TrimCertificate(Block? block)
        {
            var entries = block?.ConsensusCertificate?.Attestations;
            if (entries == null) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<CasterAttestation>(Math.Min(entries.Count, MaxCertificateEntries));
            foreach (var a in entries)
            {
                if (kept.Count >= MaxCertificateEntries) break;
                if (a == null || string.IsNullOrEmpty(a.CasterAddress) || string.IsNullOrEmpty(a.Signature)
                    || a.CasterAddress.Length > MaxAttestationAddressChars || a.Signature.Length > MaxAttestationSignatureChars
                    || !seen.Add(a.CasterAddress)) continue;
                ConsensusCertificateVerifier.KeepReadFields(a, block!.Height);
                kept.Add(a);
            }
            if (kept.Count != entries.Count)
                block!.ConsensusCertificate!.Attestations = kept;
        }

        /// <summary>Stages an unsolicited block that passed <see cref="PassesGossipPreChecks"/>, within the gossip caps.</summary>
        public static bool TryStageGossip(Block block, string sourceIp)
        {
            if (GenesisRules.Refusal(block) != null) return false;
            TrimCertificate(block);
            var size = LocalSize(block);
            var gives = CopyGivingWayTo(block);
            lock (_lock)
            {
                EvictStaleLocked();
                if (StagedLocked(block) is { } staged && staged != gives) return false;
                var (count, bytes, fromSource) = TotalsLocked(sourceIp);
                if (count >= MaxStagedBlocks || bytes + size > MaxStagedBytes || fromSource >= MaxStagedPerSource)
                    return false;
                AddLocked(block, sourceIp, size);
                return true;
            }
        }

        /// <summary>Stages a block this node asked for (or produced), when it is whole. De-duplicated; no gossip caps.</summary>
        public static bool Stage(Block block, string sourceIp)
        {
            if (block == null || string.IsNullOrEmpty(block.Hash) || GenesisRules.Refusal(block) != null || !IsWhole(block)) return false;
            TrimCertificate(block);
            var gives = CopyGivingWayTo(block);
            lock (_lock)
            {
                EvictStaleLocked();
                if (StagedLocked(block) is { } staged && staged != gives) return false;
                AddLocked(block, sourceIp, LocalSize(block));
                return true;
            }
        }

        /// <summary>
        /// The staged copy of <paramref name="block"/> that gives its place to it, or null. The block's hash covers neither its producer's signature nor
        /// its certificate, nor every field of the membership records it carries: of two copies, one where these hold takes the place of one where they don't.
        /// </summary>
        private static Block? CopyGivingWayTo(Block block) =>
            !StaysStaged(block, out var staged) && staged != null && Holds(block, out _) ? staged : null;

        /// <summary>
        /// Whether a copy of the block is staged and keeps its place whatever other copy comes: the one a caster's round agreed on
        /// (<see cref="StageAgreed"/>), or one that <see cref="Holds"/>. That is checked once it is settled, and not under the lock: it checks signatures.
        /// </summary>
        private static bool StaysStaged(Block block, out Block? staged)
        {
            staged = null;
            if (string.IsNullOrEmpty(block.Hash)) return false;
            lock (_lock)
            {
                staged = StagedLocked(block);
                if (staged == null) return false;
                if (_meta.TryGetValue(block.Hash, out var kept) && kept.Stays) return true;
            }
            if (!Holds(staged, out var settled)) return false;
            if (settled) lock (_lock)
                if (StagedLocked(block) == staged && _meta.TryGetValue(block.Hash, out var kept)) _meta[block.Hash] = kept with { Stays = true };
            return true;
        }

        /// <summary>
        /// Whether the producer's signature and the certificate of the block hold, under the election it carries where it is the first block of one,
        /// as validation asks for it: a node need not hold that election yet. And whether the run of membership records it carries does. Both are read
        /// as validation reads them where this node can judge the block's records (<see cref="MembershipChain.CanJudge"/>). Where it cannot yet, a run
        /// is not asked about, and the answer is not <paramref name="settled"/> where it can be another then: it is asked again.
        /// </summary>
        private static bool Holds(Block block, out bool settled)
        {
            settled = true;
            try
            {
                var judged = MembershipChain.CanJudge(block);
                // From the V2 height a certificate names the committee it is made under, so only a run is left to ask about.
                settled = judged || block.Height < Globals.MembershipChainHeight
                    || ConsensusMessageFormatter.NamesTheChainAt(block.Height) && block.MembershipRun is not { Count: > 0 };
                using var judging = judged ? MembershipChain.Judging(block) : null;
                return SignatureService.VerifySignature(block.Validator, block.Hash, block.ValidatorSignature)
                    && ConsensusCertificateVerifier.HasValidCertificate(block.ForCertificateCheck())
                    && (!judged || MembershipChain.RunRefusal(block) == null);
            }
            catch { return false; }
        }

        /// <summary>
        /// Stages the block a caster's round agreed on as the one copy at its height. Whatever else is staged there goes,
        /// another copy with the same hash too: a block's hash covers neither its transactions' signatures nor its
        /// certificate, so a copy that came another way can differ from the one the round agreed on and certified.
        /// </summary>
        public static void StageAgreed(Block block, string sourceIp)
        {
            if (block == null || string.IsNullOrEmpty(block.Hash)) return;
            TrimCertificate(block);
            var size = LocalSize(block);
            lock (_lock)
            {
                if (BlockDownloadService.BlockDict.TryRemove(block.Height, out var others))
                    foreach (var (other, _) in others)
                        if (other?.Hash != null) _meta.TryRemove(other.Hash, out _);
                AddLocked(block, sourceIp, size, stays: true);
            }
        }

        /// <summary>The bytes staged now, each block by its length as measured when it was staged (not its own Size).</summary>
        public static long StagedBytes()
        {
            lock (_lock) return TotalsLocked("").Bytes;
        }

        /// <summary>Whether this block (by height and hash) is staged.</summary>
        public static bool IsStaged(Block block)
        {
            lock (_lock) return IsStagedLocked(block);
        }

        private static bool IsStagedLocked(Block block) => StagedLocked(block) != null;

        private static Block? StagedLocked(Block block) =>
            BlockDownloadService.BlockDict.TryGetValue(block.Height, out var list) ? list.Find(b => b.block?.Hash == block.Hash).block : null;

        /// <summary>Stages the block as the one copy with its hash. The list is made anew: validation may be reading the one it took.</summary>
        private static void AddLocked(Block block, string sourceIp, long size, bool stays = false)
        {
            BlockDownloadService.BlockDict.AddOrUpdate(
                block.Height,
                _ => new List<(Block, string)> { (block, sourceIp) },
                (_, existing) => existing.Where(b => b.block?.Hash != block.Hash).Append((block, sourceIp)).ToList());
            _meta[block.Hash] = (TimeUtil.GetTime(), size, sourceIp ?? "", stays);
        }

        private static (int Count, long Bytes, int FromSource) TotalsLocked(string sourceIp)
        {
            int count = 0, fromSource = 0;
            long bytes = 0;
            foreach (var list in BlockDownloadService.BlockDict.Values)
            {
                foreach (var (b, ip) in list.ToList())
                {
                    count++;
                    if (ip == sourceIp) fromSource++;
                    bytes += b?.Hash != null && _meta.TryGetValue(b.Hash, out var m) ? m.Size : Math.Max(0, b?.Size ?? 0);
                }
            }
            return (count, bytes, fromSource);
        }

        /// <summary>Removes entries at non-contiguous heights (not tip+1) staged more than 10 minutes ago.</summary>
        private static void EvictStaleLocked()
        {
            var now = TimeUtil.GetTime();
            var next = Globals.LastBlock.Height + 1;
            foreach (var kv in BlockDownloadService.BlockDict.ToList())
            {
                if (kv.Key == next) continue;
                var list = kv.Value;
                var stale = list.Where(b => b.block?.Hash != null && _meta.TryGetValue(b.block.Hash, out var m) && now - m.AddedAt > StaleSeconds).ToList();
                if (stale.Count == 0) continue;
                var kept = list.Except(stale).ToList();
                if (kept.Count == 0) BlockDownloadService.BlockDict.TryRemove(kv);
                else BlockDownloadService.BlockDict.TryUpdate(kv.Key, kept, list);
                foreach (var s in stale) _meta.TryRemove(s.block.Hash, out _);
            }
            // forget metadata for blocks no longer staged
            if (_meta.Count > MaxStagedBlocks * 4)
            {
                var live = new HashSet<string>(BlockDownloadService.BlockDict.Values.SelectMany(l => l.ToList()).Where(b => b.block?.Hash != null).Select(b => b.block.Hash), StringComparer.Ordinal);
                foreach (var h in _meta.Keys.Where(h => !live.Contains(h)).ToList()) _meta.TryRemove(h, out _);
            }
        }

        /// <summary>Removes every staged candidate at the height except the block with <paramref name="keepHash"/>.</summary>
        public static void KeepOnly(long height, string keepHash)
        {
            if (string.IsNullOrEmpty(keepHash)) return;
            lock (_lock)
            {
                if (!BlockDownloadService.BlockDict.TryGetValue(height, out var list)) return;
                var dropped = list.Where(b => b.block?.Hash != keepHash).ToList();
                if (dropped.Count == 0) return;
                var kept = list.Except(dropped).ToList();
                if (kept.Count == 0) BlockDownloadService.BlockDict.TryRemove(new KeyValuePair<long, List<(Block block, string IPAddress)>>(height, list));
                else BlockDownloadService.BlockDict.TryUpdate(height, kept, list);
                foreach (var d in dropped) if (d.block?.Hash != null) _meta.TryRemove(d.block.Hash, out _);
            }
        }

        /// <summary>Test hook: run stale eviction now.</summary>
        internal static void EvictStaleNow() { lock (_lock) EvictStaleLocked(); }

        /// <summary>Test hook: age a staged entry.</summary>
        internal static void Backdate(string hash, long seconds)
        {
            if (_meta.TryGetValue(hash, out var m)) _meta[hash] = m with { AddedAt = m.AddedAt - seconds };
        }
    }
}
