using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Wave 3: persistence + validation for the caster membership record chain.
    /// Records live in DB_Config (collection rsrv_caster_membership); full history is kept
    /// (one small doc per rotation). A cached head serves the hot quorum paths.
    ///
    /// RECORD ERA (Wave 6): everything here is inert until a genesis record exists — minted by
    /// the seeds at the coordinated restart's bootstrap agreement (boundary = agreed height + 1)
    /// or adopted from peers, validated by ≥2 hardcoded-seed signatures. Before that,
    /// GetCommitteeForHeight returns null and all quorum sites use the legacy BlockCasters view.
    /// </summary>
    public static class CasterMembershipStore
    {
        private const string COLLECTION_NAME = "rsrv_caster_membership";
        internal const string SIGNED_MARKER_COLLECTION = "rsrv_membership_signed";
        internal const string SIGNED_ELECTION_COLLECTION = "rsrv_vree_signed";
        private const string RESET_MARKER_COLLECTION = "rsrv_membership_reset";

        /// <summary>Where this node's operator last reset the membership store.</summary>
        public class ResetMarker
        {
            public int Id { get; set; } = 1;
            /// <summary>The tip at the reset. Kept for diagnostics; no rule reads it.</summary>
            public long ResetAtHeight { get; set; }
            /// <summary>
            /// The effective height of the genesis this node held when it was reset (the highest over all its resets): that
            /// era and every older one stay ended. 0 when no reset ever cleared a genesis.
            /// </summary>
            public long ClearedGenesisFromHeight { get; set; }
            /// <summary>
            /// True for a marker written since resets record the era they end. False for an older marker, which holds only
            /// the tip: it cannot say which era it ended (<see cref="LegacyResetHeight"/>).
            /// </summary>
            public bool RecordsClearedEra { get; set; }
        }

        /// <summary>How many peers must hold a genesis below <see cref="LegacyResetHeight"/> before it is adopted.</summary>
        public const int LegacyResetGenesisMinHolders = 2;

        /// <summary>
        /// The tip of a reset made before resets recorded the era they end, or 0. Such a marker cannot tell the era it ended
        /// from the network's current one when both take effect below it, so a genesis there is adopted only from at least
        /// <see cref="LegacyResetGenesisMinHolders"/> peers (as the newest valid era they offer): one peer cannot hand the
        /// node back the era its reset ended, and a node reset after the current genesis was minted still recovers.
        /// </summary>
        public static long LegacyResetHeight()
        {
            var marker = ResetCollection()?.FindById(1);
            return marker != null && !marker.RecordsClearedEra ? marker.ResetAtHeight : 0;
        }

        private static LiteDB.ILiteCollection<ResetMarker>? ResetCollection() => DbContext.DB_Config?.GetCollection<ResetMarker>(RESET_MARKER_COLLECTION);

        /// <summary>The tip at this node's last operator reset, or 0 when it never had one.</summary>
        public static long LastOperatorResetHeight() => ResetCollection()?.FindById(1)?.ResetAtHeight ?? 0;

        /// <summary>The effective height of the newest genesis an operator reset on this node cleared, or 0.</summary>
        public static long ClearedGenesisFromHeight() => ResetCollection()?.FindById(1)?.ClearedGenesisFromHeight ?? 0;
        public const string GenesisPrevHash = "GENESIS";

        private static readonly object Mut = new object();

        /// <summary>
        /// The newest record. Read and set under <see cref="Mut"/>; whatever changes a stored record sets it after its last write, and
        /// forgets it before the first (<see cref="BeginsToWrite"/>), so each change of them is counted here (<see cref="_changes"/>).
        /// </summary>
        private static CasterMembershipRecord? _cachedHead
        {
            get => _head;
            set { Volatile.Write(ref _headToRead, null); _head = value; Interlocked.Increment(ref _changes); }
        }
        private static CasterMembershipRecord? _head;
        /// <summary><see cref="_cachedHead"/> for whoever does not hold the lock; null from its change until the lock was given back.</summary>
        private static CasterMembershipRecord? _headToRead;
        private static long _changes;
        /// <summary>Goes before the first write of a change: from here on the head is read again, however the change ends.</summary>
        private static void BeginsToWrite() => _cachedHead = null;

        /// <summary>
        /// What changes the records asks this as an exception ends it, with the lock still held. If it had begun to write, some of it may
        /// be done, and all that was made of the records since is made again; a record refused before is no change. False: the exception goes on.
        /// </summary>
        private static bool CountsAsAChange() { if (_cachedHead == null) _cachedHead = null; return false; }

        /// <summary>Equal while the stored records are the same ones: what was made of them holds as long.</summary>
        internal static (LiteDB.LiteDatabase? Db, long Change) AsStored => (DbContext.DB_Config, Interlocked.Read(ref _changes));

        /// <summary>Marker preventing a caster from signing two different records at the same seq (equivocation).</summary>
        public class SignedSeqMarker
        {
            public long Id { get; set; }            // = RecordSeq
            public string RecordHash { get; set; } = "";
            /// <summary>ROTATION-LIVENESS (Sep 2026): identity of the caster SET signed at this seq
            /// (see <see cref="ComputeCasterSetHash(CasterMembershipRecord)"/>). Empty on markers
            /// written before the fix.</summary>
            public string SetHash { get; set; } = "";
            /// <summary>Unix seconds the mark was written (diagnostic).</summary>
            public long SignedAt { get; set; }
            /// <summary>The latest EffectiveFromHeight among the candidates signed at this seq. The mark is released
            /// only once that height is behind the tip (<see cref="IsStaleAbortedMark(SignedSeqMarker, long, long, long, long, long)"/>).
            /// 0 on marks written before it was recorded: those keep the old wall-clock expiry (<see cref="LegacyMarkExpirySeconds"/>).</summary>
            public long EffectiveFromHeight { get; set; }
        }

        /// <summary>
        /// Blocks past a signed candidate's EffectiveFromHeight before its mark is released. A live append refuses a
        /// candidate whose effective height has passed (<see cref="EffectiveHeightHasPassed"/>), so once every node near
        /// the tip is past it the signed candidate can no longer land, and a different set may be signed at the seq.
        /// The margin covers nodes whose tip trails ours, and it is the membership chain's carry window: a block carries a
        /// record at most that many blocks past its effective height (MembershipChain.CarryWindowBlocks), so a record
        /// whose signers have released their marks can never land on the chain.
        /// </summary>
        public const int SignedMarkReleaseMarginBlocks = MembershipChain.CarryWindowBlocks;

        /// <summary>The expiry of a mark written before marks recorded an effective height (a one-time migration).</summary>
        public const long LegacyMarkExpirySeconds = 600;

        /// <summary>BOOTSTRAP-RESET (Sep 2026): ChangeType of a record that supersedes a stale committee
        /// with the hardcoded seed set. Signed by a seed majority instead of the previous set, and
        /// accepted by a node ONLY while its own tip is at least <see cref="BootstrapResetMinStallSeconds"/>
        /// old — so a node on a moving chain can never adopt one. See BootstrapResetService.</summary>
        public const string BootstrapResetChangeType = "BootstrapReset";
        /// <summary>SEAT-HEAL (Oct 2026): 30 → 10 minutes. Absent members are now removed after a 5-minute grace period
        /// while a quorum is live; this backstop only covers the case where too few are live to sign a removal.</summary>
        public const long BootstrapResetMinStallSeconds = 600;

        /// <summary>
        /// ROTATION-LIVENESS (Sep 2026): rotation records are built per proposer, and the record
        /// hash covers EffectiveFromHeight (proposer's tip + margin) plus each member's PeerIP /
        /// PublicKey as that proposer knows them. Two casters proposing the SAME change seconds
        /// apart therefore produced different hashes, each locked itself to its own hash at that
        /// seq, nobody reached 3-of-5, and — because every retry is a new height — the committee
        /// deadlocked at seq 3 on mainnet for eleven hours (3922 "already signed a DIFFERENT
        /// record" aborts on one caster). Quantizing the effective height to a block window makes
        /// proposers that see the same tip window produce the same height.
        /// </summary>
        public const int RotationHeightWindow = 10;

        /// <summary>Margin so a new record propagates before it starts governing rounds.</summary>
        public const int RotationEffectiveMargin = 2;

        /// <summary>Pure (tested): the effective height for a rotation proposed at <paramref name="tipHeight"/>
        /// on top of a head effective at <paramref name="headEffectiveFromHeight"/>.</summary>
        public static long ComputeRotationEffectiveHeight(long headEffectiveFromHeight, long tipHeight)
        {
            var minimum = tipHeight + RotationEffectiveMargin;
            var quantized = ((minimum + RotationHeightWindow - 1) / RotationHeightWindow) * RotationHeightWindow;
            return Math.Max(headEffectiveFromHeight + 1, quantized);
        }

        /// <summary>How many blocks a proposer's tip may lead ours and still have its record's effective height signed here.</summary>
        public const int MaxProposerTipLead = RotationHeightWindow;

        /// <summary>
        /// Whether a successor's EffectiveFromHeight is one an honest proposer near our tip builds (rotations and bootstrap
        /// resets both take it from the tip). Only a lower bound was checked, so one signed record far in the future
        /// blocked every later rotation: each successor must be later still. Signer-side only: what a node appends does not
        /// depend on its tip.
        /// </summary>
        public static bool EffectiveHeightWithinReach(long candidateEffective, long headEffective, long tip)
            => candidateEffective <= ComputeRotationEffectiveHeight(headEffective, tip + MaxProposerTipLead);

        /// <summary>Identity of a record's caster SET: sorted addresses only — independent of
        /// EffectiveFromHeight, PeerIP, PublicKey and signatures.</summary>
        public static string ComputeCasterSetHash(CasterMembershipRecord r)
            => ComputeCasterSetHash(r.Casters?.Select(c => c.Address));

        public static string ComputeCasterSetHash(IEnumerable<string?>? addresses)
        {
            var joined = string.Join("|",
                (addresses ?? Enumerable.Empty<string?>())
                    .Where(a => !string.IsNullOrEmpty(a))
                    .Select(a => a!)
                    .OrderBy(a => a, StringComparer.Ordinal));
            using var sha256 = SHA256.Create();
            return Convert.ToHexString(sha256.ComputeHash(Encoding.UTF8.GetBytes("CASTER-SET-V1|" + joined))).ToLowerInvariant();
        }

        /// <summary>
        /// Identity of a record's caster ENTRIES: address, IP and key, in address order. From the V2 height an election
        /// record's hash covers its casters' addresses only (<see cref="ElectionTextV2"/>), so wherever two copies under one
        /// record hash must be the same record, this is compared as well. Below the height the hash covers the entries, and
        /// comparing this too changes nothing. Read only after <see cref="FieldHoldingTheSeparator"/>, so the join is exact.
        /// </summary>
        public static string ComputeCasterEntriesHash(CasterMembershipRecord r)
        {
            var joined = string.Join("|", (r.Casters ?? new List<CasterInfo>())
                .OrderBy(c => c?.Address, StringComparer.Ordinal)
                .Select(c => $"{c?.Address}|{c?.PeerIP}|{c?.PublicKey}"));
            using var sha256 = SHA256.Create();
            return Convert.ToHexString(sha256.ComputeHash(Encoding.UTF8.GetBytes("CASTER-ENTRIES-V1|" + joined))).ToLowerInvariant();
        }

        /// <summary>
        /// Identity of one COPY of a record: every field as the copy carries it, each value written apart from the next, and none, empty and
        /// missing apart. A record's hash leaves its signatures out, and joins or skips others, so copies under one record hash can be
        /// judged differently.
        /// </summary>
        public static string ComputeCopyHash(CasterMembershipRecord r) =>
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(JsonConvert.SerializeObject(r, WholeCopy)))).ToLowerInvariant();
        private static readonly JsonSerializerSettings WholeCopy = new() { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii };

        /// <summary>What this node signed for one rung of one election (Id = epoch hash | rung).</summary>
        public class ElectionSignMark
        {
            public string Id { get; set; } = "";
            public string RecordHash { get; set; } = "";
        }

        /// <summary>
        /// A validator signs one record per rung of an election: false when another record was signed for it, the store
        /// cannot say, or the node's signing record holds it back (<see cref="SigningRecord.ElectionRefusal"/>: from
        /// Globals.SlashableMessageV2Height, read at the record's <paramref name="effectiveHeight"/>, also the restart floor
        /// against the election's <paramref name="firstSignableTip"/> and a <paramref name="tipHeight"/> that is not this
        /// node's tip). The mark is on disk before the record is signed.
        /// </summary>
        public static bool TryMarkElectionSigned(string epochHash, int rung, string recordHash, long tipHeight, long effectiveHeight, long firstSignableTip)
        {
            lock (Mut)
            {
                var col = DbContext.DB_Config?.GetCollection<ElectionSignMark>(SIGNED_ELECTION_COLLECTION);
                if (col == null) return false;
                var id = ElectionMarkId(epochHash, rung, effectiveHeight);
                var existing = col.FindById(id);
                // The same record again: signed only once the mark is known to be on disk (an earlier flush may have failed).
                if (existing != null) return string.Equals(existing.RecordHash, recordHash, StringComparison.OrdinalIgnoreCase) && SigningRecord.Durable();
                if (SigningRecord.ElectionRefusal(tipHeight, effectiveHeight, firstSignableTip) is { } refusal)
                {
                    CasterLogUtility.Log($"VREE: not signing rung {rung}: {refusal}.", "VREE");
                    return false;
                }
                col.Insert(id, new ElectionSignMark { Id = id, RecordHash = recordHash });
                return SigningRecord.Durable();
            }
        }

        /// <summary>
        /// The key of a rung's election mark: by the epoch block and the rung, and by the chain's epoch at the record's height
        /// (<paramref name="effectiveHeight"/>): after a release raised it, an election re-run on the same epoch block is another
        /// chain's, and the mark from before held its rung back. Epoch 0 keeps the key marks already on disk have, so an
        /// upgraded node still finds the rungs it signed. The one key every writer and reader of the marks uses.
        /// </summary>
        internal static string ElectionMarkId(string epochHash, int rung, long effectiveHeight)
        {
            var chainEpoch = ChainEpochs.EpochAt(Globals.ChainEpochList, effectiveHeight);
            return chainEpoch == 0 ? $"{epochHash}|{rung}" : $"e{chainEpoch}|{epochHash}|{rung}";
        }

        /// <summary>The record hash this node marked as signed for one rung of one election (its record taking effect at <paramref name="effectiveHeight"/>), or null.</summary>
        public static string? ElectionMarkFor(string epochHash, int rung, long effectiveHeight)
        {
            lock (Mut)
            {
                try { return DbContext.DB_Config?.GetCollection<ElectionSignMark>(SIGNED_ELECTION_COLLECTION).FindById(ElectionMarkId(epochHash, rung, effectiveHeight))?.RecordHash; }
                catch { return null; }
            }
        }

        /// <summary>
        /// The record hash this node marked as signed for one rung of one election (<paramref name="recordHash"/>, null when
        /// none); false when the store cannot be read, so a caller that must tell "none" from "unknown" can.
        /// </summary>
        public static bool TryReadElectionMark(string epochHash, int rung, long effectiveHeight, out string? recordHash)
        {
            recordHash = null;
            lock (Mut)
            {
                try
                {
                    var col = DbContext.DB_Config?.GetCollection<ElectionSignMark>(SIGNED_ELECTION_COLLECTION);
                    if (col == null) return false;
                    recordHash = col.FindById(ElectionMarkId(epochHash, rung, effectiveHeight))?.RecordHash;
                    return true;
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"The election mark for {epochHash} rung {rung} could not be read: {ex.Message}", "CasterMembershipStore.TryReadElectionMark()");
                    return false;
                }
            }
        }

        internal enum SignedMarkDecision { Insert, Idempotent, SameSetRefresh, LegacyUpgrade, Refuse }

        /// <summary>
        /// Pure (tested) equivocation decision. The guard protects against signing two DIFFERENT
        /// caster sets at one seq (a real committee fork). Re-signing the same set with a different
        /// hash (another proposer's height/IP view of the same change) is allowed. A marker written
        /// before this fix has no SetHash and cannot be compared; it is upgraded to the first new
        /// request's identity — those markers are exactly the deadlock artifact, and any record
        /// they belong to that DID complete elsewhere would have advanced our head already.
        /// </summary>
        internal static SignedMarkDecision EvaluateSignedMarker(SignedSeqMarker? existing, string recordHash, string setHash)
        {
            if (existing == null)
                return SignedMarkDecision.Insert;
            if (string.Equals(existing.RecordHash, recordHash, StringComparison.OrdinalIgnoreCase))
                return SignedMarkDecision.Idempotent;
            if (string.IsNullOrEmpty(existing.SetHash))
                return SignedMarkDecision.LegacyUpgrade;
            if (string.Equals(existing.SetHash, setHash, StringComparison.OrdinalIgnoreCase))
                return SignedMarkDecision.SameSetRefresh;
            return SignedMarkDecision.Refuse;
        }

        /// <summary>
        /// Pure (tested): a "sibling" is a majority-signed record at the SAME seq as our head with the
        /// same predecessor and the same caster set but a different hash (another proposer's view of
        /// the same change). Nodes converge on the lexicographically LOWER hash so the chain stays
        /// unique for the next rotation's PrevRecordHash check.
        /// </summary>
        internal static bool IsCanonicalSibling(CasterMembershipRecord head, CasterMembershipRecord candidate)
        {
            if (head == null || candidate == null) return false;
            if (candidate.RecordSeq != head.RecordSeq || candidate.RecordSeq <= 0) return false;
            if (!string.Equals(candidate.PrevRecordHash, head.PrevRecordHash, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(candidate.RecordHash) || string.Equals(candidate.RecordHash, head.RecordHash, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(ComputeCasterSetHash(candidate), ComputeCasterSetHash(head), StringComparison.OrdinalIgnoreCase)) return false;
            // The same change, and every entry kept: a lower-hash sibling with the same addresses replaced the head whole,
            // so it could put in another PeerIP or PublicKey for a member. Only the promoted member's PeerIP may differ:
            // each proposer reads it from its own view of the candidate, and honest siblings must still converge. A
            // Demotion and a Departure of one member are one change (an outdated member stopped as it was demoted).
            static string Kind(string? change) => change is "Demotion" or "Departure" ? "Removal" : change ?? "";
            if (!string.Equals(Kind(candidate.ChangeType), Kind(head.ChangeType), StringComparison.Ordinal)
                || !string.Equals(candidate.ChangedAddress, head.ChangedAddress, StringComparison.Ordinal)) return false;
            foreach (var c in candidate.Casters ?? new List<CasterInfo>())
            {
                var h = head.Casters?.FirstOrDefault(x => string.Equals(x.Address, c.Address, StringComparison.Ordinal));
                if (h == null || !string.Equals(c.PublicKey, h.PublicKey, StringComparison.Ordinal)) return false;
                var promoted = string.Equals(candidate.ChangeType, "Promotion", StringComparison.Ordinal)
                    && string.Equals(c.Address, candidate.ChangedAddress, StringComparison.Ordinal);
                if (!promoted && !string.Equals(c.PeerIP, h.PeerIP, StringComparison.Ordinal)) return false;
            }
            return string.CompareOrdinal(candidate.RecordHash.ToLowerInvariant(), head.RecordHash.ToLowerInvariant()) < 0;
        }

        /// <summary>Wave 6: minimum hardcoded-seed signatures a genesis record must carry.</summary>
        public const int GenesisMinSeedSignatures = 2;

        /// <summary>
        /// Wave 6: forward margin (in blocks) between the bootstrap AgreedHeight and the genesis
        /// EffectiveFromHeight. Genesis minting is a retry loop that runs while block production
        /// has already resumed; a boundary of AgreedHeight+1 would arm cert enforcement
        /// RETROACTIVELY over cert-less blocks committed during minting, which any node adopting
        /// the record later can never validate (attestations are in-memory only). The margin
        /// keeps the boundary ahead of production for the whole minting window (~45s at ~12s
        /// blocks) so enforcement only ever begins on blocks produced under the installed record.
        /// </summary>
        public const int GenesisBoundaryMargin = 32;

        /// <summary>
        /// Minimum caster-set size any non-genesis record may carry. A committee below 2 can
        /// never legally rotate again (rotations need a majority of the previous set) and
        /// deadlocks the network on restart — a coordinated shutdown's departure cascade must
        /// bottom out here, never at a committee-of-one. Matches GenesisMinSeedSignatures.
        /// </summary>
        public const int MinCommitteeSize = 2;

        private static bool _armed = false;

        /// <summary>
        /// Wave 6: the record era is active once a (seed-signed) genesis record exists in the
        /// store — created automatically by the seeds at the coordinated restart's bootstrap
        /// agreement, or adopted from peers. No manual height, no config.
        /// </summary>
        public static bool RecordEraActive => GetCurrent() != null;

        /// <summary>
        /// Wave 6: arms cert enforcement from the stored genesis record (idempotent). The genesis
        /// EffectiveFromHeight is the boundary between historical cert-free blocks and new-rules
        /// blocks. Called on genesis install/adopt and on first store read after boot.
        /// A chain that begins with this very record asks for certificates from its first block on (ConsensusCertificateVerifier.Required),
        /// so its casters attach, complete and wait for them from there too.
        /// </summary>
        private static void TryArmFromGenesis()
        {
            if (_armed) return;
            var col = Collection();
            var genesis = col?.FindById(0L);
            if (genesis == null) return;
            Globals.CertEnforceHeight = Math.Min(genesis.EffectiveFromHeight, MembershipChain.StartingWith(genesis) ?? long.MaxValue);
            _armed = true;
            CasterLogUtility.Log(
                $"MEMBERSHIP: ARMED from genesis record — record era + cert enforcement active from height {Globals.CertEnforceHeight}.",
                "MEMBERSHIP");
        }

        private static LiteDB.ILiteCollection<CasterMembershipRecord>? Collection()
        {
            var db = DbContext.DB_Config;
            return db?.GetCollection<CasterMembershipRecord>(COLLECTION_NAME);
        }

        private static LiteDB.ILiteCollection<SignedSeqMarker>? MarkerCollection()
        {
            var db = DbContext.DB_Config;
            return db?.GetCollection<SignedSeqMarker>(SIGNED_MARKER_COLLECTION);
        }

        // ── Canonical payload / hashing ──────────────────────────────────

        public static string CanonicalPayload(CasterMembershipRecord r)
        {
            // From the V2 height an election or rotation record is signed, and hashed, as the V2 election text: its casters by
            // address only. Every other record, and every record below the height, keeps the payload it always had.
            if (ElectionTextV2.AppliesTo(r)) return ElectionTextV2.Build(r);
            var sorted = r.Casters.OrderBy(c => c.Address, StringComparer.Ordinal)
                .Select(c => (c.Address, c.PeerIP, c.PublicKey));
            var payload = ConsensusMessageFormatter.FormatCasterMembershipV1(
                r.RecordSeq, r.EffectiveFromHeight, r.PrevRecordHash, r.ChangeType, r.ChangedAddress, sorted);
            return VreeElection.IsVreeRecord(r) ? payload + VreeElection.PayloadSuffix(r) : payload;
        }

        public static string ComputeRecordHash(CasterMembershipRecord r)
        {
            using var sha256 = SHA256.Create();
            var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(CanonicalPayload(r)));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        // ── Genesis ──────────────────────────────────────────────────────

        /// <summary>
        /// Wave 6: builds the UNSIGNED genesis record (seq 0) for the given boundary height from
        /// the hardcoded seed list. Deterministic given the height, so every agreeing seed
        /// constructs the identical record (same RecordHash) and their signatures merge.
        /// Validity requires ≥GenesisMinSeedSignatures hardcoded-seed signatures — collected by
        /// the seeds at bootstrap agreement, never self-asserted.
        /// </summary>
        public static CasterMembershipRecord BuildGenesisRecord(long effectiveFromHeight)
        {
            var seeds = SeedNodeService.GetBootstrapSeedPeers()
                .Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                .Select(p => new CasterInfo
                {
                    Address = p.ValidatorAddress!,
                    PeerIP = (p.PeerIP ?? "").Replace("::ffff:", ""),
                    PublicKey = p.ValidatorPublicKey ?? ""
                })
                .OrderBy(c => c.Address, StringComparer.Ordinal)
                .ToList();

            var genesis = new CasterMembershipRecord
            {
                RecordSeq = 0,
                EffectiveFromHeight = effectiveFromHeight,
                Casters = seeds,
                PrevRecordHash = GenesisPrevHash,
                ChangeType = "Genesis",
                ChangedAddress = "",
                Signatures = new List<RecordSignature>()
            };
            genesis.RecordHash = ComputeRecordHash(genesis);
            return genesis;
        }

        /// <summary>
        /// Operator disaster-recovery reset (localhost-only ClearMembershipRecord endpoint):
        /// wipes the record chain + signed-seq markers and returns the node to the LEGACY era —
        /// cached head cleared, cert enforcement disarmed (CertEnforceHeight back to MaxValue).
        /// Use when the stored chain no longer reflects the live network (e.g. seeds restarted
        /// holding a genesis record while casters rotated via the legacy path) and the record
        /// era will be re-minted at a future coordinated restart. Returns records removed.
        /// </summary>
        public static int ClearAllForOperatorReset()
        {
            lock (Mut) try
            {
                int removed = 0;
                var col = Collection();
                var clearedGenesis = col?.FindById(0L);
                BeginsToWrite();
                if (col != null)
                    removed = col.DeleteAll();
                MarkerCollection()?.DeleteAll();
                // The genesis cleared here stays validly signed forever: its height is remembered, so neither it nor an older
                // era can re-arm the node (TryAppend refuses a genesis at or below it). A newer era, minted at a later
                // restart, is still adopted. This used to remember the TIP, which refused every genesis below it: a node
                // reset after the seeds minted the current genesis could never adopt it (mainnet, 24 October 2026).
                // Over an older marker, a reset that clears no genesis learns nothing new: the older marker stays as it is.
                if (clearedGenesis != null || LegacyResetHeight() == 0)
                {
                    var cleared = Math.Max(ClearedGenesisFromHeight(), clearedGenesis?.EffectiveFromHeight ?? 0);
                    ResetCollection()?.Upsert(new ResetMarker
                    {
                        Id = 1, ResetAtHeight = Globals.LastBlock?.Height ?? 0, ClearedGenesisFromHeight = cleared, RecordsClearedEra = true,
                    });
                }
                _cachedHead = null;
                _armed = false;
                Globals.CertEnforceHeight = long.MaxValue;
                CasterLogUtility.Log(
                    $"MEMBERSHIP: OPERATOR RESET — cleared {removed} record(s) + signed-seq markers; record era inactive, cert enforcement disarmed.",
                    "MEMBERSHIP");
                return removed;
            }
            catch when (CountsAsAChange()) { throw; }
        }

        // ── Reads ────────────────────────────────────────────────────────

        /// <summary>
        /// This node's newest record. Every signature asks for it, and the lock is held while the signatures of a record anyone
        /// may announce are checked: so it is read without the lock, except while a change of the records is under way, which is
        /// seen whole.
        /// </summary>
        public static CasterMembershipRecord? GetCurrent()
        {
            if (Volatile.Read(ref _headToRead) is { } head) return head;
            var inAChange = Monitor.IsEntered(Mut);
            lock (Mut)
            {
                if (_cachedHead == null)
                {
                    var col = Collection();
                    if (col == null) return null;
                    var newest = AsRead(col.Query().OrderByDescending(x => x.RecordSeq).FirstOrDefault());
                    if (newest != null)
                        TryArmFromGenesis(); // Wave 6: first load after boot re-arms cert enforcement (where it fails, the next to ask does)
                    _cachedHead = newest;
                }
                if (!inAChange) Volatile.Write(ref _headToRead, _cachedHead);
                return _cachedHead;
            }
        }

        /// <summary>Records with seq &gt; sinceSeq, ordered ascending (for peer catch-up).</summary>
        public static List<CasterMembershipRecord> GetSince(long sinceSeq) => GetSince(sinceSeq, null);

        /// <param name="untidy">Takes the sequences of the records whose stored copy holds more than it is stored with now (<see cref="HoldsMore"/>).</param>
        private static List<CasterMembershipRecord> GetSince(long sinceSeq, List<long>? untidy)
        {
            var col = Collection();
            if (col == null) return new List<CasterMembershipRecord>();
            var records = col.Query().Where(x => x.RecordSeq > sinceSeq).OrderBy(x => x.RecordSeq).ToList();
            for (var i = 0; i < records.Count; i++)
            {
                if (untidy != null && HoldsMore(records[i], i > 0 ? records[i - 1] : null)) untidy.Add(records[i].RecordSeq);
                records[i] = AsRead(records[i])!;
            }
            return records;
        }

        /// <summary>A stored record as it is used: one an earlier build stored may hold texts nothing signs, which are read past (MembershipRecordForm.Cut).</summary>
        private static CasterMembershipRecord? AsRead(CasterMembershipRecord? r) => r == null ? null : MembershipRecordForm.Cut(r);

        /// <summary>
        /// Whether a stored record holds texts nothing signs, or more signatures than there are members to sign it (<paramref name="prev"/>'s,
        /// or the seeds). No signature is checked to ask.
        /// </summary>
        private static bool HoldsMore(CasterMembershipRecord held, CasterMembershipRecord? prev) => !ReferenceEquals(AsRead(held), held)
            || MembershipRecordForm.SignersOf(held, prev?.RecordSeq == held.RecordSeq - 1 ? prev : null) is { Count: > 0 } signers && held.Signatures?.Count > signers.Count;

        /// <summary>
        /// The one way a record goes into the store: as MembershipRecordForm.Stored keeps it, judged against the record stored
        /// before it, an election this chain has passed with the signatures its own block has, if they ratify it. Returns the copy that is stored. Under the store's lock, after <see cref="BeginsToWrite"/>.
        /// </summary>
        private static CasterMembershipRecord Put(LiteDB.ILiteCollection<CasterMembershipRecord> col, CasterMembershipRecord r)
        {
            if (VreeElection.IsElectionRecord(r)) r = VreeElection.AsOnOwnBlock(r, seq => col.FindById(seq));
            var stored = MembershipRecordForm.Stored(r, MembershipRecordForm.SignersOf(r, r.RecordSeq > 0 ? col.FindById(r.RecordSeq - 1) : null));
            col.Upsert(stored.RecordSeq, stored);
            return stored;
        }

        /// <summary>
        /// Stores again, as <see cref="Put"/> does, the records an earlier build stored with texts nothing signs. Which ones is known
        /// from the records in memory, so with none this reads nothing. Called at each block and each record that comes in, without the
        /// store's lock. They are read without those texts either way, so a write that fails stops neither: it is tried again with the next.
        /// </summary>
        private static void TidyUp()
        {
            if (Kept()?.Untidy is not { Count: > 0 } untidy) return;
            lock (Mut) try
            {
                if (Collection() is not { } col) return;
                foreach (var seq in untidy)
                    if (col.FindById(seq) is { } held && HoldsMore(held, col.FindById(seq - 1)))
                    {
                        BeginsToWrite();
                        Put(col, held);
                    }
                _cachedHead = null;
            }
            catch (Exception ex) when (CountsAsAChange() || !StateData.IsStoreFull(ex))
            {
                ErrorLogUtility.LogError($"Stored membership records could not be put right yet: {ex.Message}", "CasterMembershipStore.TidyUp()");
            }
        }

        /// <summary>
        /// The stored records, oldest first and by their sequence, as they stood at <paramref name="At"/> (<see cref="AsStored"/>). <paramref name="InOrder"/> is null where they could not all be read.
        /// <paramref name="Untidy"/>: the sequences whose stored copy holds more than it is stored with now (<see cref="HoldsMore"/>).
        /// </summary>
        private sealed record AllRecords((LiteDB.LiteDatabase? Db, long Change) At, List<CasterMembershipRecord>? InOrder, Dictionary<long, CasterMembershipRecord> BySeq, List<long> Untidy)
        {
            private readonly long _readAt = Environment.TickCount64;
            public bool StandAt((LiteDB.LiteDatabase? Db, long Change) at) => At.Equals(at) && (InOrder != null || Environment.TickCount64 - _readAt < TriedAgainAfterMs);
        }
        private static AllRecords? _kept;
        private static readonly object KeptRead = new();
        /// <summary>Records that could not all be read are tried again after this long, or once they change.</summary>
        internal static int TriedAgainAfterMs = 60_000;

        /// <summary>
        /// The stored records from memory, or null where the store itself has to be asked. Anyone may name the height a tip or a block is
        /// judged at, and who may certify there is looked up in the records, one after the other back to the start of the committee's term.
        /// So they are read once for each change of them, not for each question.
        /// The store is asked from the start of a change until the newest record is known again (whoever makes the change sees it), while
        /// another thread reads them (who signs waits for no request), and as long as one of them cannot be read (the others still can).
        /// A record is given as it is kept: nobody may alter it.
        /// </summary>
        private static AllRecords? Kept()
        {
            if (Volatile.Read(ref _headToRead) == null) return null;
            var at = AsStored;
            var kept = Volatile.Read(ref _kept);
            if (kept?.StandAt(at) != true)
            {
                if (!Monitor.TryEnter(KeptRead)) return null;
                try
                {
                    kept = _kept;
                    if (kept?.StandAt(at) != true)
                    {
                        kept = ReadAll(at);
                        if (Volatile.Read(ref _headToRead) == null || !at.Equals(AsStored)) return null; // they changed meanwhile
                        Volatile.Write(ref _kept, kept);
                    }
                }
                finally { Monitor.Exit(KeptRead); }
            }
            return kept.InOrder == null ? null : kept;
        }

        private static AllRecords ReadAll((LiteDB.LiteDatabase? Db, long Change) at)
        {
            var bySeq = new Dictionary<long, CasterMembershipRecord>();
            var untidy = new List<long>();
            try
            {
                using var own = NodeStateFaultException.ReadingOwnRecord();
                var records = GetSince(long.MinValue, untidy);
                foreach (var record in records) bySeq[record.RecordSeq] = record;
                return new AllRecords(at, records, bySeq, untidy);
            }
            catch (Exception ex) when (!StateData.IsStoreFull(ex)) // (there is room again in a moment)
            {
                ErrorLogUtility.LogError($"Not every membership record could be read, so each is looked up in the store: {ex.Message}", "CasterMembershipStore.ReadAll()");
                return new AllRecords(at, null, bySeq, untidy);
            }
        }

        /// <summary>All stored records as one answer to a peer, as they were after <paramref name="Change"/> changes, and where in it the record of each sequence begins.</summary>
        private sealed record History(LiteDB.LiteDatabase Db, long Change, byte[] Text, List<(long Seq, int At)> Starts);
        private static History? _history;
        private static readonly object HistoryRead = new();

        /// <summary>
        /// The records with seq &gt; <paramref name="sinceSeq"/> as the UTF-8 text of a <see cref="MembershipRecordResponse"/>, in
        /// parts to be sent one after the other. Anyone may ask, and as often as they like: the records are read and written out
        /// once for each change of them, by one asker while the others wait for it, and every answer is sent from that one copy.
        /// </summary>
        public static ReadOnlyMemory<byte>[] AnswerSince(long sinceSeq)
        {
            var end = Encoding.UTF8.GetBytes("]}");
            var none = JsonConvert.SerializeObject(new MembershipRecordResponse());
            if (DbContext.DB_Config is not { } db) return new ReadOnlyMemory<byte>[] { Encoding.UTF8.GetBytes(none) };
            bool Current(History? h) => h != null && ReferenceEquals(h.Db, db) && h.Change == Interlocked.Read(ref _changes);
            var history = Volatile.Read(ref _history);
            if (!Current(history))
                lock (HistoryRead)
                    if (!Current(history = _history))
                    {
                        var change = Interlocked.Read(ref _changes); // counted before the read: a change made meanwhile has it read again
                        // One with a text longer than a peer reads stays out: with it in, the whole answer is refused. A peer that holds it
                        // from an earlier build takes those after it.
                        var stored = GetSince(long.MinValue);
                        var records = stored.Where(r => MembershipRecordForm.UnreadableText(r) == null).ToList();
                        var opening = stored.Count == 0 ? none : JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = stored[^1].RecordSeq });
                        using var text = new MemoryStream();
                        text.Write(Encoding.UTF8.GetBytes(opening[..^end.Length]));
                        var starts = new List<(long, int)>(records.Count);
                        foreach (var record in records)
                        {
                            if (starts.Count > 0) text.WriteByte((byte)',');
                            starts.Add((record.RecordSeq, (int)text.Length));
                            text.Write(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(record)));
                        }
                        text.Write(end);
                        Volatile.Write(ref _history, history = new History(db, change, text.ToArray(), starts));
                    }
            var (all, begins) = (history!.Text.AsMemory(), history.Starts);
            var first = begins.FindIndex(r => r.Seq > sinceSeq);
            if (first == 0 || begins.Count == 0) return new ReadOnlyMemory<byte>[] { all };
            return new ReadOnlyMemory<byte>[] { all[..begins[0].At], first < 0 ? end : all[begins[first].At..] };
        }

        /// <summary>
        /// The record governing <paramref name="height"/>: max EffectiveFromHeight &lt;= height.
        /// Null when the record era is inactive or the height predates the genesis boundary
        /// (legacy fallback — historical blocks stay valid without committees/certs).
        /// </summary>
        /// <summary>
        /// The record an election or a seed reset made now extends. From the membership chain's start: the chain's record in
        /// force for the next block (MembershipChain.ChainBefore), which is what a block carrying the election or reset is
        /// judged against (VreeElection.JudgeCarried). A promotion, demotion, departure or hold this node holds and no block
        /// carries yet (a block carries one only from its effective height) is not built on: an election made over it is
        /// refused on every node. Before the start, the newest record this node holds.
        /// </summary>
        public static CasterMembershipRecord? HeadToExtend()
        {
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            return MembershipChain.ChainBefore(next) is { Count: > 0 } chain ? chain[^1] : GetCurrent();
        }

        /// <summary>The records by sequence number as <see cref="HeadToExtend"/> reads them: the chain's from its start, else this node's.</summary>
        public static Func<long, CasterMembershipRecord?> BySeqToExtend()
        {
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            return MembershipChain.ChainBefore(next) is { Count: > 0 } chain ? seq => MembershipChain.BySeq(chain, seq) : GetBySeq;
        }

        /// <summary>
        /// What an election or a seed reset made now would take the place of: the election or reset this node holds on the
        /// chain's record (<see cref="HeadToExtend"/>). No block carries it yet, however many records its members signed over it
        /// since. Without one, and before the membership chain's start, the record under the head's holds.
        /// </summary>
        internal static CasterMembershipRecord? HeldElection()
        {
            var head = GetCurrent();
            if (head != null && MembershipChain.ChainBefore((Globals.LastBlock?.Height ?? -1) + 1) is { Count: > 0 } chain
                && GetBySeq(chain[^1].RecordSeq + 1) is { } next && MembershipChain.IsCarriedType(next.ChangeType)
                && string.Equals(next.PrevRecordHash, chain[^1].RecordHash, StringComparison.OrdinalIgnoreCase)) return next;
            return VreeElection.UnderHolds(head, GetBySeq);
        }

        /// <summary>
        /// From the membership chain's start: puts an election, or a seed reset that seats this node, on the chain's record
        /// (<see cref="HeadToExtend"/>) in place of the run records (promotions, demotions, departures, holds) this node
        /// holds from its sequence up, none of which a block carries. A committee that stalled after signing a record no block has carried yet is replaced by an election made on
        /// the chain's record; its members must hold that election to make its first block, and every elector must know of it to
        /// find them down when they never do (VreeElection.NeverBegan). Called under the store's lock.
        /// </summary>
        private static bool ReplacesUncarried(CasterMembershipRecord candidate, out string reason)
        {
            reason = "";
            if (!VreeElection.IsElectionRecord(candidate) && candidate.ChangeType != BootstrapResetChangeType) return false;
            var self = Globals.ValidatorAddress;
            if (candidate.Casters == null) return false;
            // An election has the signatures of two thirds of the electors. A reset has a few seeds', and lifts no hold on a node it does not seat.
            if (candidate.ChangeType == BootstrapResetChangeType && (string.IsNullOrEmpty(self) || !candidate.Casters.Any(c => c.Address == self))) return false;
            var tip = Globals.LastBlock?.Height ?? -1;
            if (MembershipChain.ChainBefore(tip + 1) is not { Count: > 0 } chain) return false;
            var onChain = chain[^1];
            if (candidate.RecordSeq != onChain.RecordSeq + 1 || !string.Equals(candidate.PrevRecordHash, onChain.RecordHash, StringComparison.OrdinalIgnoreCase)) return false;
            if (EffectiveHeightHasPassed(candidate.EffectiveFromHeight, tip)) return false;
            var col = Collection();
            if (col == null) return false;
            var held = RecordsFrom(candidate.RecordSeq);
            if (held.Count == 0 || held.Any(r => string.Equals(r.RecordHash, candidate.RecordHash, StringComparison.OrdinalIgnoreCase))) return false;
            // Only records a block carries in a run (promotions, demotions, departures, holds) are put aside here. An election or
            // reset held at or above the sequence is a sibling the existing rules choose between (a later rung over an earlier
            // one): a late announce of an earlier rung must not put back a committee a later rung replaced.
            if (held.Any(r => !MembershipChain.IsRunType(r.ChangeType))) return false;
            if (!ValidateSuccessor(onChain, candidate, out reason)) return false;
            BeginsToWrite();
            foreach (var r in held.Where(r => r.RecordSeq != candidate.RecordSeq)) col.Delete(r.RecordSeq);
            _cachedHead = Put(col, candidate);
            VreeElection.NoteRatified(candidate);
            VreeElection.NoteTaken(candidate, TipAgeSeconds());
            CasterLogUtility.Log($"MEMBERSHIP: {candidate.ChangeType} seq={candidate.RecordSeq} on the chain's record replaces {held.Count} record(s) no block carried, from seq {candidate.RecordSeq}.", "MEMBERSHIP");
            reason = "replaced records no block carries";
            return true;
        }

        public static CasterMembershipRecord? GetForHeight(long height)
        {
            // From the membership chain's start the chain says which record governs a height, the same on every node
            // that holds its blocks (MembershipChain); the records this node holds decide only below it. A block being
            // judged is judged by the chain's record and the election or reset it carries itself, never by one this node
            // happens to hold: two nodes, one holding a rotation and one not, would give the same block two verdicts.
            if (MembershipChain.RecordFor(height) is { } onChain)
            {
                if (!MembershipChain.IsJudging) return StartingAtNextBlock(height, onChain) ?? onChain;
                // From the V2 height a block is judged at its own height by the record before it on its parent's chain (rule D
                // spec 2.2), as its committee field is: never by an election or reset another block this node stored at that
                // height carried, which a node without that block does not read.
                if (MembershipChain.JudgedHeight == height && ConsensusMessageFormatter.NamesTheChainAt(height)
                    && MembershipChain.ChainBefore(height) is { Count: > 0 } before)
                    onChain = before[^1];
                return MembershipChain.CarriedByJudgedBlock(height, onChain) ?? onChain;
            }
            // The block that starts the chain by carrying the shipped anchor is judged by the anchor's committee, not by a record
            // this node holds (MembershipChain.AnchorStartedBy).
            if (MembershipChain.JudgedHeight == height && MembershipChain.AnchorStartedBy(MembershipChain.JudgedBlock) is { } anchor)
                return anchor;
            return HeldForHeight(height);
        }

        /// <summary>The record this node holds that governs <paramref name="height"/> by its own records alone: max EffectiveFromHeight &lt;= height.</summary>
        public static CasterMembershipRecord? HeldForHeight(long height)
        {
            var head = GetCurrent();
            if (head == null) return null;
            if (head.EffectiveFromHeight <= height) return head;
            if (Kept() is { } kept) return kept.InOrder!.LastOrDefault(r => r.EffectiveFromHeight <= height);
            var col = Collection();
            if (col == null) return null;
            return AsRead(col.Query().Where(x => x.EffectiveFromHeight <= height)
                .OrderByDescending(x => x.RecordSeq).FirstOrDefault());
        }

        /// <summary>
        /// Outside block judging (a caster's own round, the record it attaches to the block it certifies, the pool it works
        /// with): an election or a seed reset this node holds that takes effect at the next block and extends the chain's
        /// record. It governs that block only if the block carries it (MembershipChain.CarriedByJudgedBlock).
        /// </summary>
        private static CasterMembershipRecord? StartingAtNextBlock(long height, CasterMembershipRecord onChain)
        {
            if (height != (Globals.LastBlock?.Height ?? -1) + 1) return null;
            var held = GetBySeq(onChain.RecordSeq + 1);
            if (held == null || held.EffectiveFromHeight != height || !MembershipChain.IsCarriedType(held.ChangeType)) return null;
            return string.Equals(held.PrevRecordHash, onChain.RecordHash, StringComparison.OrdinalIgnoreCase) ? held : null;
        }

        /// <summary>The record at a sequence number, or null.</summary>
        public static CasterMembershipRecord? GetBySeq(long seq) =>
            seq < 0 ? null : Kept() is { } kept ? kept.BySeq.GetValueOrDefault(seq) : AsRead(Collection()?.FindById(seq));

        /// <summary>The record whose members hold the seats now: the head, unless this node holds a rotation not in force yet, whatever its members signed over it.</summary>
        public static CasterMembershipRecord? GetSeatRecord()
        {
            var head = GetCurrent();
            var rotation = HeldElection();
            if (!VreeElection.RotationPending(rotation, Globals.LastBlock?.Height ?? -1, GetBySeq)) return head;
            return GetBySeq(rotation!.RecordSeq - 1) ?? head;
        }

        /// <summary>Committee addresses for a height, or null in the legacy era.</summary>
        public static HashSet<string>? GetCommitteeForHeight(long height)
        {
            var rec = GetForHeight(height);
            if (rec == null) return null;
            return rec.Casters.Where(c => !string.IsNullOrEmpty(c.Address))
                .Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
        }

        // ── Validation + append ──────────────────────────────────────────

        /// <summary>
        /// Validates that <paramref name="candidate"/> correctly extends <paramref name="prev"/>:
        /// seq/prevHash chain, advancing effective height, correct RecordHash, and majority
        /// signatures from prev's caster set (skipped for genesis, which is deterministic). From
        /// Globals.SlashBurnHeight it seats no address slashed, exited or holding no bond before the height it is judged at, and
        /// a signer so departed counts for nothing toward the majority, which stays that of the whole previous set: read from the bond rows
        /// (<see cref="JudgedAt"/>: the carrying block's, for a record a block carries).
        /// Pure otherwise — used by TryAppend, the signing endpoint, and chain verification.
        /// </summary>
        /// <param name="termEnded">The election record that ends the candidate's committee's term is in hand, validated as
        /// the candidate's own successor (membership sync carried both): the term limit's handover window no longer
        /// applies to the candidate (VreeElection.TermRefusal).</param>
        /// <param name="bySeq">The record at a sequence number; the store's unless a run of records not stored yet is being
        /// judged (<see cref="ValidRunFromHead"/>).</param>
        /// <param name="atHeight">Judging a record a block carries (MembershipChain): the height of the block before it, in
        /// place of this node's tip.</param>
        public static bool ValidateSuccessor(CasterMembershipRecord? prev, CasterMembershipRecord candidate, out string reason, bool termEnded = false, Func<long, CasterMembershipRecord?>? bySeq = null, long? atHeight = null)
        {
            reason = "";
            if (candidate == null) { reason = "null candidate"; return false; }
            // An empty entry signs nothing: a record that holds one is refused as a record, where reading its signer was
            // an error that ended whatever was checking the record, the records of other peers with it.
            if (candidate.Signatures != null && candidate.Signatures.Contains(null!)) { reason = "a signature entry is empty"; return false; }
            if (FieldHoldingTheSeparator(candidate) is { } field) { reason = $"{field} holds the payload separator '|'"; return false; }

            if (candidate.RecordSeq == 0)
            {
                // Wave 6: genesis is created by the seeds at bootstrap agreement (its boundary
                // height comes from the agreement, so it is not locally recomputable). Validity =
                // structure + caster set == hardcoded seeds + ≥GenesisMinSeedSignatures valid
                // signatures from the hardcoded seed allowlist (the same trust root as bootstrap).
                if (candidate.PrevRecordHash != GenesisPrevHash)
                { reason = "genesis prevHash"; return false; }
                if (candidate.EffectiveFromHeight <= 0)
                { reason = "genesis effective height"; return false; }
                if (ComputeRecordHash(candidate) != candidate.RecordHash)
                { reason = "genesis recordHash mismatch"; return false; }

                // The release pins the hash of the record its chain begins with. That record is trusted by the pin, not by its
                // signatures: the block that carries it leaves them out, so a node that took it from there passes it on without any.
                // Where the chain begins with the seeds' first record, every other first record is of another chain.
                if (string.Equals(candidate.RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (MembershipChain.ShippedAnchor() is { RecordSeq: 0 })
                { reason = "genesis is not the first record of this chain"; return false; }

                var expectedSeeds = SeedNodeService.GetBootstrapSeedPeers()
                    .Select(p => p.ValidatorAddress)
                    .Where(a => !string.IsNullOrEmpty(a))
                    .ToHashSet(StringComparer.Ordinal);
                var candidateSet = (candidate.Casters ?? new List<CasterInfo>())
                    .Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
                if (!expectedSeeds.SetEquals(candidateSet))
                { reason = "genesis caster set is not the hardcoded seed list"; return false; }

                var gPayload = CanonicalPayload(candidate);
                var seedSigners = new HashSet<string>(StringComparer.Ordinal);
                if (RepeatedSignerRefusal(candidate) is { } repeatedSeed) { reason = repeatedSeed; return false; }
                var triedSeeds = new HashSet<(string, string)>(); // an entry repeated, or a signer already counted, changes nothing: not verified again
                foreach (var sig in candidate.Signatures ?? new List<RecordSignature>())
                {
                    if (string.IsNullOrEmpty(sig.SignerAddress) || string.IsNullOrEmpty(sig.Signature)) continue;
                    if (!Globals.BootstrapCasterAddresses.Contains(sig.SignerAddress)) continue;
                    if (seedSigners.Contains(sig.SignerAddress) || !triedSeeds.Add((sig.SignerAddress, sig.Signature))) continue;
                    if (!SignatureService.VerifySignature(sig.SignerAddress, gPayload, sig.Signature)) continue;
                    seedSigners.Add(sig.SignerAddress);
                }
                if (seedSigners.Count < GenesisMinSeedSignatures)
                { reason = $"genesis signatures {seedSigners.Count}/{GenesisMinSeedSignatures} from seed allowlist"; return false; }

                return true;
            }

            if (prev == null) { reason = "no previous record"; return false; }
            if (candidate.RecordSeq != prev.RecordSeq + 1) { reason = $"seq {candidate.RecordSeq} != {prev.RecordSeq + 1}"; return false; }
            if (!string.Equals(candidate.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase))
            { reason = "prevRecordHash mismatch"; return false; }
            var judgedAt = JudgedAt(candidate, atHeight);
            if (SeatsDepartedRefusal(prev, candidate, judgedAt) is { } seatsDeparted) { reason = seatsDeparted; return false; }
            // An election replaces a committee that is dead now, even if a rotation it had signed was still to take effect.
            if (VreeElection.IsElectionRecord(candidate))
                return VreeElection.ValidateElection(prev, candidate, out reason, bySeq);
            if (candidate.EffectiveFromHeight <= prev.EffectiveFromHeight)
            { reason = "effective height not advancing"; return false; }
            if (candidate.Casters == null || candidate.Casters.Count < MinCommitteeSize)
            { reason = $"caster set below minimum {MinCommitteeSize}"; return false; }
            // COMMITTEE-CAP (Sep 2026, testnet 975,533): the live pool holds at most MaxCasters, so a
            // committee larger than that has a quorum that can NEVER be met from a full pool — seq 15
            // wrote 6 members against a 5-slot pool, quorum 4, and one restart later only 3 were live.
            // A record like that is an unrecoverable state by construction; refuse it at write time.
            if (candidate.Casters.Count > CasterDiscoveryService.MaxCasters)
            { reason = $"caster set {candidate.Casters.Count} exceeds pool cap {CasterDiscoveryService.MaxCasters}"; return false; }
            if (ComputeRecordHash(candidate) != candidate.RecordHash)
            { reason = "recordHash mismatch"; return false; }

            // BOOTSTRAP-RESET: a seed-majority-signed supersession — different signer rule, and
            // only acceptable while OUR tip is provably stale (see ValidateBootstrapReset).
            if (string.Equals(candidate.ChangeType, BootstrapResetChangeType, StringComparison.Ordinal))
                return ValidateBootstrapReset(candidate, TipAgeSeconds(), out reason, judgedAt);

            if (VreeElection.IsHoldRecord(candidate) && VreeElection.HoldShapeRefusal(prev, candidate) is { } notAHold)
            { reason = notAHold; return false; }
            if (VreeElection.TermRefusal(prev, candidate, atHeight ?? Globals.LastBlock?.Height ?? -1, bySeq ?? GetBySeq, termEnded) is { } termOver)
            { reason = termOver; return false; }
            if (VreeElection.DrawRefusal(prev, candidate, bySeq ?? GetBySeq) is { } notTheDraw)
            { reason = notTheDraw; return false; }

            var prevSet = prev.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            // The majority is of the whole previous set; from the burn height a member slashed, exited or holding no bond before
            // the height the record is judged at signs for nothing (as a certificate ignores it and keeps its count).
            var need = prevSet.Count / 2 + 1;
            var departedSigners = ValidatorBond.DepartedAmong(prevSet, judgedAt);
            var payload = CanonicalPayload(candidate);
            var validSigners = new HashSet<string>(StringComparer.Ordinal);
            if (RepeatedSignerRefusal(candidate) is { } repeated) { reason = repeated; return false; }
            var triedSigners = new HashSet<(string, string)>(); // an entry repeated, or a signer already counted, changes nothing: not verified again
            foreach (var sig in candidate.Signatures ?? new List<RecordSignature>())
            {
                if (string.IsNullOrEmpty(sig.SignerAddress) || string.IsNullOrEmpty(sig.Signature)) continue;
                if (!prevSet.Contains(sig.SignerAddress) || departedSigners.Contains(sig.SignerAddress)) continue;
                if (validSigners.Contains(sig.SignerAddress) || !triedSigners.Add((sig.SignerAddress, sig.Signature))) continue;
                if (!SignatureService.VerifySignature(sig.SignerAddress, payload, sig.Signature)) continue;
                validSigners.Add(sig.SignerAddress);
            }
            if (validSigners.Count < need)
            { reason = $"signatures {validSigners.Count}/{need} from previous set"; return false; }

            return true;
        }

        /// <summary>
        /// The height a record's seats and signatures are judged at for slashes and exits: a record a block carries (the
        /// block's parent at <paramref name="atHeight"/>) is judged at that block, the first whose committee it can govern, never
        /// at its effective height alone, which is only the earliest a block may carry it (a run may be carried up to
        /// MembershipChain.CarryWindowBlocks later). A record no block carries here (gossip, the signing endpoint, the store's
        /// own chain) is judged at its effective height, so a slash or exit made later never changes how it was judged.
        /// </summary>
        internal static long JudgedAt(CasterMembershipRecord candidate, long? atHeight) =>
            atHeight is long parent ? Math.Max(candidate.EffectiveFromHeight, parent + 1) : candidate.EffectiveFromHeight;

        /// <summary>
        /// Why <paramref name="candidate"/> seats an address slashed, or whose bond's exit was recorded, by a block below
        /// <paramref name="judgedAt"/> (see <see cref="JudgedAt"/>), or null: from Globals.SlashBurnHeight no record puts such
        /// an address on a committee, its roles having ended (one it does not remove is already there, and is removed by a
        /// demotion). Read from the bond rows as of the parent of that block on any tip (ValidatorBond.ExitAsOf), so the block
        /// that carries it and a node checking that block later agree; an address that registered again after its exit wait is
        /// seated like any other. Nor does a record newly seat an address no bond held a stake for there: evidence could not
        /// burn it. Elections and seed resets included: from the burn height every seed must hold a bond for a reset to seat it.
        /// </summary>
        internal static string? SeatsDepartedRefusal(CasterMembershipRecord prev, CasterMembershipRecord candidate, long judgedAt)
        {
            var before = (prev.Casters ?? new List<CasterInfo>()).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var seated = (candidate.Casters ?? new List<CasterInfo>()).Select(c => c.Address).Where(a => !string.IsNullOrEmpty(a) && !before.Contains(a)).ToList();
            var slashed = ValidatorBond.SlashedAmong(seated, judgedAt);
            if (slashed.Count > 0) return $"seats {string.Join(", ", slashed.OrderBy(a => a, StringComparer.Ordinal))}, slashed before block {judgedAt}";
            var departed = ValidatorBond.DepartedAmong(seated, judgedAt);
            if (departed.Count == 0) return null;
            var unbonded = departed.Where(a => ValidatorBond.UnbondedBefore(ValidatorBond.Row(a), judgedAt) && !ValidatorBond.ExitedBefore(ValidatorBond.Row(a), judgedAt)).ToHashSet(StringComparer.Ordinal);
            var exited = departed.Where(a => !unbonded.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
            return exited.Count > 0 ? $"seats {string.Join(", ", exited)}, exited before block {judgedAt}"
                : $"seats {string.Join(", ", unbonded.OrderBy(a => a, StringComparer.Ordinal))}, which held no validator bond before block {judgedAt}";
        }

        /// <summary>The most entries one signer may have on a record. A proposer puts each signer on once.</summary>
        public const int MaxEntriesPerSigner = 2;

        /// <summary>
        /// Why a record's signatures are not read at all: it lists a signer more than <see cref="MaxEntriesPerSigner"/>
        /// times. Signatures are checked under the lock every read of the committee waits for, and anyone can post a
        /// record or serve one in catch-up: one listing a member thousands of times, each entry a different invalid
        /// signature, cost a verify per entry. With the cap a record costs at most two verifies per signer. A signer still
        /// counts when one of its entries is valid.
        /// </summary>
        internal static string? RepeatedSignerRefusal(CasterMembershipRecord candidate)
        {
            var entries = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sig in candidate.Signatures ?? new List<RecordSignature>())
            {
                var signer = sig?.SignerAddress ?? "";
                entries[signer] = entries.TryGetValue(signer, out var n) ? n + 1 : 1;
                if (entries[signer] > MaxEntriesPerSigner) return $"the record lists signer {signer} more than {MaxEntriesPerSigner} times";
            }
            return null;
        }

        /// <summary>
        /// The signed payload joins a record's fields with '|' (FormatCasterMembershipV1). A field that holds '|' made two
        /// records with different fields - a longer ChangedAddress and one member fewer, say - the same bytes, so the
        /// signatures on one were valid on the other. No honest field holds it (addresses, IPs, hex keys and hashes, a
        /// change name), so a record with one is refused: with none, the payload reads back as exactly one record. An
        /// election record from the V2 height is refused here too when a field is outside the V2 election text's grammar.
        /// </summary>
        internal static string? FieldHoldingTheSeparator(CasterMembershipRecord r)
        {
            static bool Has(string? s) => s != null && s.Contains('|');
            if (Has(r.PrevRecordHash)) return "PrevRecordHash";
            if (Has(r.ChangeType)) return "ChangeType";
            if (Has(r.ChangedAddress)) return "ChangedAddress";
            if (Has(r.EpochHash)) return "EpochHash";
            foreach (var c in r.Casters ?? new List<CasterInfo>())
                if (c == null || Has(c.Address) || Has(c.PeerIP) || Has(c.PublicKey)) return "a caster entry";
            // The replaced members are joined with ',' inside their field, so neither may appear in one.
            foreach (var a in r.Replaced ?? new List<string>())
                if (a == null || Has(a) || a.Contains(',')) return "a replaced member";
            // From the V2 height an election record is signed as the V2 election text, whose every field has a closed grammar.
            // One outside it is refused here, before anything hashes it: the text is never built from it (ElectionTextV2.Build throws).
            if (ElectionTextV2.AppliesTo(r) && ElectionTextV2.RecordRefusal(r) is { } outside) return $"a field outside the V2 election text ({outside})";
            return null;
        }

        /// <summary>Seconds since our tip's timestamp; long.MaxValue with no tip (cold start counts as stale).</summary>
        public static long TipAgeSeconds()
        {
            var tip = Globals.LastBlock;
            if (tip == null || tip.Height < 0) return long.MaxValue;
            return Math.Max(0, TimeUtil.GetTime() - tip.Timestamp);
        }

        /// <summary>
        /// BOOTSTRAP-RESET (Sep 2026, testnet 975,533): validity of a record that replaces a committee
        /// whose quorum can no longer be met with the hardcoded seed set. Pure given the tip age.
        ///  • caster set must be exactly the hardcoded seeds (same trust root as genesis);
        ///  • ≥ <see cref="GenesisMinSeedSignatures"/> valid signatures from the seed allowlist — the
        ///    previous set's majority is, by definition, the thing that cannot be reached;
        ///  • <paramref name="tipAgeSeconds"/> ≥ <see cref="BootstrapResetMinStallSeconds"/>: every node
        ///    judges this from its OWN tip, so a node whose chain is moving rejects the reset. That is
        ///    the property that keeps a reset from ever being adopted by a producing partition.
        /// The proposer-side survey (NetworkStallSurvey) decides whether to ATTEMPT one; this decides
        /// whether to ACCEPT one.
        /// </summary>
        /// <param name="judgedAt">The height slashes are read at (<see cref="JudgedAt"/>; the record's effective height when
        /// null): from Globals.SlashBurnHeight a seed slashed, exited or holding no bond as of it signs for nothing, as a
        /// departed signer of any record, while two seed signatures are still needed. Whether the reset seats a departed seed is the caller's (<see cref="SeatsDepartedRefusal"/>), with the record before it.</param>
        public static bool ValidateBootstrapReset(CasterMembershipRecord candidate, long tipAgeSeconds, out string reason, long? judgedAt = null)
        {
            reason = "";
            // An empty entry signs nothing: the record is refused as a record, as a successor that holds one is.
            if (candidate?.Signatures != null && candidate.Signatures.Contains(null!)) { reason = "a signature entry is empty"; return false; }
            if (tipAgeSeconds < BootstrapResetMinStallSeconds)
            { reason = $"bootstrap reset refused — our tip is only {tipAgeSeconds}s old (need ≥{BootstrapResetMinStallSeconds}s); chain is not stalled here"; return false; }

            var expectedSeeds = SeedNodeService.GetBootstrapSeedPeers()
                .Select(p => p.ValidatorAddress)
                .Where(a => !string.IsNullOrEmpty(a))
                .ToHashSet(StringComparer.Ordinal);
            var candidateSet = (candidate.Casters ?? new List<CasterInfo>())
                .Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            if (expectedSeeds.Count == 0 || !expectedSeeds.SetEquals(candidateSet))
            { reason = "bootstrap reset caster set is not the hardcoded seed list"; return false; }
            if (candidate.Casters!.Count != candidateSet.Count)
            { reason = "bootstrap reset lists a seed twice"; return false; }
            // Each seed's entry as hardcoded (BootstrapResetService.ProposeAsync builds it so): the set alone let a reset
            // rewrite a seed's PeerIP or PublicKey, and its co-signers check no entry either.
            foreach (var seed in SeedNodeService.GetBootstrapSeedPeers().Where(p => !string.IsNullOrEmpty(p.ValidatorAddress)))
            {
                var entry = candidate.Casters!.First(c => string.Equals(c.Address, seed.ValidatorAddress, StringComparison.Ordinal));
                if (!string.Equals(entry.PeerIP, (seed.PeerIP ?? "").Replace("::ffff:", ""), StringComparison.Ordinal)
                    || !string.Equals(entry.PublicKey, seed.ValidatorPublicKey ?? "", StringComparison.Ordinal))
                { reason = $"bootstrap reset changes seed {seed.ValidatorAddress}'s entry from the hardcoded one"; return false; }
            }

            var payload = CanonicalPayload(candidate);
            var seedSigners = new HashSet<string>(StringComparer.Ordinal);
            if (RepeatedSignerRefusal(candidate) is { } repeated) { reason = repeated; return false; }
            var departedSeeds = ValidatorBond.DepartedAmong(candidate.Signatures?.Select(sig => sig?.SignerAddress ?? ""), judgedAt ?? candidate.EffectiveFromHeight);
            var triedSigners = new HashSet<(string, string)>(); // an entry repeated, or a signer already counted, changes nothing: not verified again
            foreach (var sig in candidate.Signatures ?? new List<RecordSignature>())
            {
                if (string.IsNullOrEmpty(sig.SignerAddress) || string.IsNullOrEmpty(sig.Signature)) continue;
                if (!Globals.BootstrapCasterAddresses.Contains(sig.SignerAddress) || departedSeeds.Contains(sig.SignerAddress)) continue;
                if (seedSigners.Contains(sig.SignerAddress) || !triedSigners.Add((sig.SignerAddress, sig.Signature))) continue;
                if (!SignatureService.VerifySignature(sig.SignerAddress, payload, sig.Signature)) continue;
                seedSigners.Add(sig.SignerAddress);
            }
            if (seedSigners.Count < GenesisMinSeedSignatures)
            { reason = $"bootstrap reset signatures {seedSigners.Count}/{GenesisMinSeedSignatures} from seeds"; return false; }

            return true;
        }

        /// <summary>
        /// Whether a record's effective height is at or below <paramref name="tip"/>. A record announced live after that
        /// is refused: it would govern blocks already produced, and it may be a signed candidate withheld until its
        /// signers had released their marks and signed another set at the seq.
        /// </summary>
        public static bool EffectiveHeightHasPassed(long effectiveFromHeight, long tip) => tip >= 0 && effectiveFromHeight <= tip;

        /// <summary>
        /// Appends a validated successor of the local head. Returns false (with reason) otherwise. A live append
        /// (announce, the proposer's own) refuses a rotation whose effective height has passed, and a text longer than any proposer
        /// writes (MembershipRecordForm.LongText); a record fetched by membership sync (<paramref name="fromSync"/>) is applied as
        /// the peers that hold it applied it, so a lagging node catches up. One refused live comes with the next pull if the peers took it.
        /// </summary>
        /// <param name="genesisHolders">For a genesis: how many peers hold a valid copy of it (membership sync counts them;
        /// a single announce or this node's own genesis is one). Read only against an older reset marker.</param>
        /// <param name="termEnded">Membership sync carried, with the candidate, the election record that ends its committee's
        /// term, validated as the candidate's successor (see <see cref="ValidateSuccessor"/>).</param>
        public static bool TryAppend(CasterMembershipRecord candidate, out string reason, bool fromSync = false, int genesisHolders = 1, bool termEnded = false)
        {
            if ((fromSync ? MembershipRecordForm.UnreadableText(candidate) : MembershipRecordForm.LongText(candidate)) is { } tooLong) { reason = tooLong; return false; }
            candidate = MembershipRecordForm.Cut(candidate);
            TidyUp();
            lock (Mut) try
            {
                var head = GetCurrent();
                if (head != null && candidate.RecordSeq <= head.RecordSeq)
                {
                    // From the membership chain's start an election or reset on the chain's record goes in over records no block carries.
                    if (ReplacesUncarried(candidate, out var uncarriedReason)) { reason = uncarriedReason; return true; }
                    // ROTATION-LIVENESS: adopt a canonical sibling of our head (same seq, same
                    // predecessor, same caster set, lower hash) when it carries a valid majority.
                    // Membership is unchanged; only the hash chain converges. Not two rungs of an election with the same members:
                    // those go by the rung (below), and with both orders a member went from one to the other for ever.
                    if (!VreeElection.IsElectionRecord(candidate) && IsCanonicalSibling(head, candidate))
                    {
                        var prevOfHead = Collection()?.FindById(head.RecordSeq - 1);
                        var siblingReason = "no predecessor record";
                        if (prevOfHead != null && ValidateSuccessor(prevOfHead, candidate, out siblingReason))
                        {
                            var scol = Collection();
                            if (scol == null) { reason = "db unavailable"; return false; }
                            BeginsToWrite();
                            _cachedHead = Put(scol, candidate);
                            CasterLogUtility.Log(
                                $"MEMBERSHIP: adopted canonical sibling at seq={candidate.RecordSeq} ({candidate.RecordHash[..Math.Min(16, candidate.RecordHash.Length)]}… replaces {head.RecordHash[..Math.Min(16, head.RecordHash.Length)]}…, same caster set).",
                                "MEMBERSHIP");
                            reason = "sibling adopted";
                            return true;
                        }
                        CasterLogUtility.Log($"MEMBERSHIP: sibling at seq={candidate.RecordSeq} NOT adopted — {siblingReason}.", "MEMBERSHIP");
                    }

                    // From MembershipUncarriedReplaceHeight the sibling rules below judge the election under what its members signed
                    // over it: a rung that never started is still the record a later rung or the seeds' reset replaces at its
                    // sequence. What was signed over it goes with it (ReplaceSibling). Below the height, the head itself.
                    var sibling = head;
                    if ((Globals.LastBlock?.Height ?? -1) + 1 >= Globals.MembershipUncarriedReplaceHeight && HeldElection() is { } held)
                        sibling = held;

                    // Rungs of one election are siblings. A rung seen here starts the signers' hold. It replaces a head that has
                    // not started only if the head is the seed reset of the same stall and leaves it its place (MayTakeResetsPlace), or the rung
                    // names this node and the head does not: its members must all install it to reach their quorum, and one
                    // member's announce is how the others hear of it, and a member of both rungs takes the higher: nobody signs
                    // it until the lower has had its hold. A member also of a rotation that has not taken over yet takes the
                    // election, which is for this very tip. Everyone else waits for its first block (AdoptCarried).
                    if (VreeElection.IsElectionRecord(candidate) && candidate.RecordSeq == sibling.RecordSeq
                        && !string.Equals(candidate.RecordHash, sibling.RecordHash, StringComparison.OrdinalIgnoreCase)
                        && !EffectiveHeightHasPassed(candidate.EffectiveFromHeight, Globals.LastBlock?.Height ?? -1)
                        && GetBySeq(candidate.RecordSeq - 1) is { } siblingPrev && ValidateSuccessor(siblingPrev, candidate, out var electionReason))
                    {
                        VreeElection.NoteRatified(candidate);
                        var self = Globals.ValidatorAddress;
                        var namesThisNode = !string.IsNullOrEmpty(self) && candidate.Casters.Any(c => c.Address == self)
                            && (!sibling.Casters.Any(c => c.Address == self) || (VreeElection.IsElectionRecord(sibling) && candidate.Rung > sibling.Rung)
                                || (sibling.ChangeType == VreeElection.ScheduledRotationChangeType && candidate.ChangeType == VreeElection.EmergencyElectionChangeType));
                        var takesItsPlace = sibling.ChangeType == BootstrapResetChangeType ? VreeElection.MayTakeResetsPlace(candidate, sibling, TipAgeSeconds()) : namesThisNode;
                        if (takesItsPlace && !EffectiveHeightHasPassed(sibling.EffectiveFromHeight, Globals.LastBlock?.Height ?? -1))
                        {
                            ReplaceSibling(candidate);
                            CasterLogUtility.Log($"MEMBERSHIP: election seq={candidate.RecordSeq} rung {candidate.Rung} replaces {sibling.ChangeType} of the same stall.", "MEMBERSHIP");
                            reason = "replaced a record that had not started";
                            return true;
                        }
                    }

                    // A seed reset of a stall whose ratified rung never started, once no other rung can follow it.
                    if (VreeElection.ResetMayReplace(sibling, candidate, Globals.LastBlock?.Height ?? -1, TipAgeSeconds())
                        && GetBySeq(candidate.RecordSeq - 1) is { } resetPrev && ValidateSuccessor(resetPrev, candidate, out _))
                    {
                        ReplaceSibling(candidate);
                        VreeElection.NoteTaken(candidate, TipAgeSeconds());
                        CasterLogUtility.Log($"MEMBERSHIP: seed reset seq={candidate.RecordSeq} replaces {sibling.ChangeType} rung {sibling.Rung}, which never started.", "MEMBERSHIP");
                        reason = "replaced a rung that never started";
                        return true;
                    }

                    // Wave 6 FIRST-GENESIS-WINS: a DIFFERENT genesis than ours is loud evidence of
                    // a competing restart era — never silently swallowed.
                    if (candidate.RecordSeq == 0)
                    {
                        var ourGenesis = Collection()?.FindById(0L);
                        if (ourGenesis != null && !string.Equals(ourGenesis.RecordHash, candidate.RecordHash, StringComparison.OrdinalIgnoreCase))
                            CasterLogUtility.Log(
                                $"MEMBERSHIP: REJECTED competing GENESIS (theirs={candidate.RecordHash[..Math.Min(16, candidate.RecordHash.Length)]}… ours={ourGenesis.RecordHash[..Math.Min(16, ourGenesis.RecordHash.Length)]}…). First genesis wins — operator attention required if this repeats.",
                                "MEMBERSHIP");
                    }
                    reason = $"stale seq {candidate.RecordSeq} (head {head.RecordSeq})"; return false;
                }
                if (candidate.RecordSeq == 0 && candidate.EffectiveFromHeight <= ClearedGenesisFromHeight())
                {
                    reason = $"genesis effective at {candidate.EffectiveFromHeight} belongs to an era this node's operator reset ended (cleared genesis effective at {ClearedGenesisFromHeight()})";
                    CasterLogUtility.Log($"MEMBERSHIP: REJECTED pre-reset GENESIS — {reason}.", "MEMBERSHIP");
                    return false;
                }
                if (candidate.RecordSeq == 0 && candidate.EffectiveFromHeight < LegacyResetHeight() && genesisHolders < LegacyResetGenesisMinHolders)
                {
                    reason = $"genesis effective at {candidate.EffectiveFromHeight} is below this node's operator reset at {LegacyResetHeight()}, made before resets recorded the era they end; it is adopted only from {LegacyResetGenesisMinHolders} or more peers that hold it ({genesisHolders} here)";
                    CasterLogUtility.Log($"MEMBERSHIP: REJECTED pre-reset GENESIS — {reason}.", "MEMBERSHIP");
                    return false;
                }
                var tip = Globals.LastBlock?.Height ?? -1;
                if (!fromSync && candidate.RecordSeq > 0 && EffectiveHeightHasPassed(candidate.EffectiveFromHeight, tip) && !MembershipChain.MayStillCarry(candidate, tip + 1))
                {
                    reason = $"effective height {candidate.EffectiveFromHeight} has passed (tip {tip})";
                    return false;
                }
                if (!ValidateSuccessor(head, candidate, out reason, termEnded))
                    return false;
                var col = Collection();
                if (col == null) { reason = "db unavailable"; return false; }
                BeginsToWrite();
                var stored = Put(col, candidate);
                if (candidate.RecordSeq == 0)
                    TryArmFromGenesis(); // Wave 6: installing genesis arms cert enforcement (where it fails, the next look at the records does)
                _cachedHead = stored;
                if (VreeElection.IsElectionRecord(candidate)) VreeElection.NoteRatified(candidate);
                VreeElection.NoteTaken(candidate, TipAgeSeconds());
                CasterLogUtility.Log(
                    $"MEMBERSHIP: appended record seq={candidate.RecordSeq} ({candidate.ChangeType} {candidate.ChangedAddress}) effective={candidate.EffectiveFromHeight} casters=[{string.Join(",", candidate.Casters.Select(c => c.Address))}]",
                    "MEMBERSHIP");
                return true;
            }
            catch when (CountsAsAChange()) { throw; }
        }

        /// <summary>
        /// Puts <paramref name="candidate"/> in place of the sibling at its sequence, and drops the records above it: they were
        /// signed over the record it replaces (none is held above a sibling below MembershipUncarriedReplaceHeight). Under the
        /// store's lock.
        /// </summary>
        private static void ReplaceSibling(CasterMembershipRecord candidate)
        {
            var col = Collection()!;
            BeginsToWrite();
            foreach (var above in col.Query().Where(x => x.RecordSeq > candidate.RecordSeq).ToList()) col.Delete(above.RecordSeq);
            _cachedHead = Put(col, candidate);
        }

        /// <summary>
        /// A rung's member ratified its own rung while the head is a sibling (a lower rung that died before its first block):
        /// it installs its own so it can cast. Fully validated, and only until the sibling's first block is committed.
        /// </summary>
        public static bool ReplaceHeadWithOwnRung(CasterMembershipRecord candidate, out string reason)
        {
            lock (Mut) try
            {
                var head = GetCurrent();
                reason = "not a sibling of the head";
                if (head != null && VreeElection.IsElectionRecord(candidate) && candidate.RecordSeq <= head.RecordSeq && ReplacesUncarried(candidate, out reason)) return true;
                if (head == null || !VreeElection.IsElectionRecord(candidate) || candidate.RecordSeq != head.RecordSeq) return false;
                var tip = Globals.LastBlock?.Height ?? -1;
                if (EffectiveHeightHasPassed(head.EffectiveFromHeight, tip)) { reason = "the head is in force"; return false; }
                var prev = GetBySeq(candidate.RecordSeq - 1);
                if (prev == null || !ValidateSuccessor(prev, candidate, out reason)) return false;
                BeginsToWrite();
                _cachedHead = Put(Collection()!, candidate);
                VreeElection.NoteRatified(candidate);
                return true;
            }
            catch when (CountsAsAChange()) { throw; }
        }

        /// <summary>
        /// Takes the record a block carries, already judged valid (VreeElection.JudgeCarried) and with the block's certificate
        /// verified under it: as the next record, or in place of a sibling that has not started. The first block of a
        /// committee decides which of its siblings counts. This is the only way a node with a stale view or a late start gets
        /// a record it could not bind to its own tip by gossip.
        /// </summary>
        public static bool AdoptCarried(CasterMembershipRecord carried, out string reason)
        {
            lock (Mut) try
            {
                reason = "";
                var head = GetCurrent();
                if (head == null) { reason = "no record here"; return false; }
                if (carried.RecordSeq > head.RecordSeq + 1) { reason = $"seq {carried.RecordSeq} is above head {head.RecordSeq} + 1"; return false; }
                var col = Collection();
                if (col == null) { reason = "db unavailable"; return false; }
                CasterMembershipRecord stored;
                if (carried.RecordSeq == head.RecordSeq + 1)
                {
                    if (!string.Equals(carried.PrevRecordHash, head.RecordHash, StringComparison.OrdinalIgnoreCase)) { reason = "does not extend the head"; return false; }
                    BeginsToWrite();
                    stored = Put(col, carried);
                }
                else
                {
                    var same = col.FindById(carried.RecordSeq);
                    if (same != null && string.Equals(same.RecordHash, carried.RecordHash, StringComparison.OrdinalIgnoreCase)) return true;
                    var prev = carried.RecordSeq > 0 ? col.FindById(carried.RecordSeq - 1) : null;
                    if (prev == null || !string.Equals(carried.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase)) { reason = $"not a sibling of this chain's record at seq {carried.RecordSeq}"; return false; }
                    // The block is this node's next, judged valid and certified under the record, so every record from the sibling's
                    // seq up governed only blocks this node no longer has: the branch it left (a partition that demoted the
                    // members it could not reach, then lost to the elected one). They go with those blocks; one that governed a
                    // block this node still holds would be a real conflict, and the block is refused as before.
                    var replaced = col.Query().Where(x => x.RecordSeq >= carried.RecordSeq).ToList();
                    if (replaced.Any(r => GovernsHeldBlocks(r, carried)))
                    { reason = $"a record at or above seq {carried.RecordSeq} governs blocks below {carried.EffectiveFromHeight}"; return false; }
                    BeginsToWrite();
                    foreach (var r in replaced.Where(r => r.RecordSeq != carried.RecordSeq)) col.Delete(r.RecordSeq);
                    stored = Put(col, carried);
                    if (replaced.Count > 1)
                        CasterLogUtility.Log($"MEMBERSHIP: records seq {carried.RecordSeq + 1}..{replaced.Max(r => r.RecordSeq)} belonged to a branch this node left; dropped.", "MEMBERSHIP");
                }
                _cachedHead = stored;
                VreeElection.NoteRatified(carried);
                CasterLogUtility.Log($"MEMBERSHIP: adopted {carried.ChangeType} seq={carried.RecordSeq} rung {carried.Rung} from the block at {carried.EffectiveFromHeight}.", "MEMBERSHIP");
                return true;
            }
            catch when (CountsAsAChange()) { throw; }
        }

        /// <summary>
        /// Whether a record this node holds, from a carried record's sequence up, governed blocks this node still holds, so the
        /// carried record cannot take its place. From <see cref="Globals.MembershipUncarriedReplaceHeight"/>, where the membership
        /// chain judges the carried record's block, only a record the chain carries governs a block: a promotion, demotion,
        /// departure or hold no block carried governs nothing, however early it was to take effect (it may wait up to
        /// MembershipChain.CarryWindowBlocks to be carried, and never was). The chain's own records all sit below the carried
        /// record, which extends the chain's last. Elsewhere, by its effective height, as before.
        /// </summary>
        private static bool GovernsHeldBlocks(CasterMembershipRecord held, CasterMembershipRecord carried)
        {
            if (carried.EffectiveFromHeight >= Globals.MembershipUncarriedReplaceHeight
                && MembershipChain.ChainBefore(carried.EffectiveFromHeight) is { Count: > 0 } chain)
                return chain.Any(r => r.RecordSeq == held.RecordSeq && string.Equals(r.RecordHash, held.RecordHash, StringComparison.OrdinalIgnoreCase));
            return held.EffectiveFromHeight < carried.EffectiveFromHeight;
        }

        /// <summary>
        /// Verifies and appends an ordered chain of records (catch-up). Returns how many were applied.
        /// </summary>
        public static int TryAppendChain(List<CasterMembershipRecord> records) => TryAppendChain(records, out _);

        /// <summary>
        /// As <see cref="TryAppendChain(List{CasterMembershipRecord})"/>, and names the first record above our head that was
        /// refused, with the reason (null when none was). A record at or below our head is not a refusal: we have it.
        /// </summary>
        /// <param name="genesisHolders">How many peers hold a valid copy of the chain's genesis (see <see cref="TryAppend"/>).</param>
        public static int TryAppendChain(List<CasterMembershipRecord> records, out string? firstRefusal, int genesisHolders = 1)
        {
            firstRefusal = null;
            var applied = 0;
            var ordered = records.Where(x => x != null).OrderBy(x => x.RecordSeq).ToList();
            lock (Mut)
            {
                // A committee's mid-term records are taken inside its term's handover window only together with the election
                // that ended the term, ratified on top of them (VreeElection.TermRefusal). The whole run from this node's head
                // through that election is judged before any of it goes in, however many records the node missed.
                var startSeq = GetCurrent()?.RecordSeq ?? -1;
                var run = ordered.Any(x => x.RecordSeq > startSeq && VreeElection.IsElectionRecord(x)) ? ValidRunFromHead(ordered) : new List<CasterMembershipRecord>();
                var endedBelow = run.Where(VreeElection.IsElectionRecord).Select(x => x.RecordSeq).DefaultIfEmpty(-1).Max();
                foreach (var r in ordered)
                {
                    var headSeq = GetCurrent()?.RecordSeq ?? -1;
                    var termEnded = r.RecordSeq < endedBelow && !VreeElection.IsElectionRecord(r) && run.Any(x => ReferenceEquals(x, r));
                    // Wave 6: genesis is appended like any record — validated by seed signatures.
                    if (TryAppend(r, out var why, fromSync: true, genesisHolders: genesisHolders, termEnded: termEnded))
                        applied++;
                    else if (firstRefusal == null && r.RecordSeq > headSeq)
                        firstRefusal = $"seq {r.RecordSeq}: {why}";
                }
            }
            return applied;
        }

        /// <summary>
        /// The records of <paramref name="records"/> that extend this node's head one after another, each judged as the
        /// successor of the one before, with nothing written: the run stands in for the store above the head. It answers
        /// whether the chain is signed, not whether to take it now, so the handover window is read as ended; an append
        /// applies the window itself. Empty when this node has no record, or the first record does not extend its head.
        /// </summary>
        internal static List<CasterMembershipRecord> ValidRunFromHead(IEnumerable<CasterMembershipRecord> records)
        {
            var run = new List<CasterMembershipRecord>();
            var head = GetCurrent();
            if (head == null || records == null) return run;
            var above = new Dictionary<long, CasterMembershipRecord>();
            foreach (var r in records)
                if (r != null && r.RecordSeq > head.RecordSeq && !above.ContainsKey(r.RecordSeq)) above[r.RecordSeq] = r;
            CasterMembershipRecord? BySeq(long seq) => seq > head.RecordSeq ? run.FirstOrDefault(x => x.RecordSeq == seq) : GetBySeq(seq);
            var prev = head;
            for (var seq = head.RecordSeq + 1; above.TryGetValue(seq, out var next); seq++)
            {
                if (!ValidateSuccessor(prev, next, out _, termEnded: true, bySeq: BySeq)) break;
                run.Add(next);
                prev = next;
            }
            return run;
        }

        // ── Double-sign protection ───────────────────────────────────────

        /// <summary>
        /// Atomically records that this node signed <paramref name="recordHash"/> (caster set
        /// <paramref name="setHash"/>) at <paramref name="seq"/>. Returns false for a conflicting
        /// record or if the signing record could not be persisted. Re-signing the same
        /// record, or the same set under another proposer's hash, is allowed — see
        /// <see cref="EvaluateSignedMarker"/> for the rationale and the legacy-marker migration.
        /// </summary>
        /// <param name="prevRecordHash">The predecessor the candidate extends, for a seed reset: from
        /// <see cref="Globals.MembershipUncarriedReplaceHeight"/> a mark on a record no block carried is released for a reset
        /// that extends the chain's record while the chain is stalled (<see cref="IsUncarriedMark"/>).</param>
        public static bool TryMarkSigned(long seq, string recordHash, string setHash, long effectiveFromHeight, string? prevRecordHash = null) =>
            SigningRefusal(seq, recordHash, setHash, effectiveFromHeight, prevRecordHash) == null;

        internal static string? SigningRefusal(long seq, string recordHash, string setHash, long effectiveFromHeight, string? prevRecordHash = null)
        {
            const string notStored = "could not persist the signing record";
            try
            {
                lock (Mut)
                {
                    var col = MarkerCollection();
                    if (col == null) return notStored;
                    var existing = col.FindById(seq);
                    switch (EvaluateSignedMarker(existing, recordHash, setHash))
                    {
                        case SignedMarkDecision.Insert:
                            col.Insert(seq, new SignedSeqMarker { Id = seq, RecordHash = recordHash, SetHash = setHash, SignedAt = NowUnix(), EffectiveFromHeight = effectiveFromHeight });
                            return SigningRecord.Durable() ? null : notStored;
                        case SignedMarkDecision.Idempotent:
                            return SigningRecord.Durable() ? null : notStored;
                        case SignedMarkDecision.SameSetRefresh:
                            existing!.RecordHash = recordHash;
                            existing.EffectiveFromHeight = Math.Max(existing.EffectiveFromHeight, effectiveFromHeight);
                            return col.Update(seq, existing) && SigningRecord.Durable() ? null : notStored;
                        case SignedMarkDecision.LegacyUpgrade:
                            CasterLogUtility.Log(
                                $"MEMBERSHIP: legacy signed-seq marker at seq {seq} ({existing!.RecordHash[..Math.Min(16, existing.RecordHash.Length)]}…) carries no set identity — upgraded to the current request's caster set (one-time migration).",
                                "MEMBERSHIP");
                            existing.RecordHash = recordHash;
                            existing.SetHash = setHash;
                            existing.EffectiveFromHeight = effectiveFromHeight;
                            return col.Update(seq, existing) && SigningRecord.Durable() ? null : notStored;
                        default:
                            // A mark for a DIFFERENT set at this seq refuses us, until nothing can append the
                            // candidate it marks (its effective height is behind the tip): then it is an aborted
                            // proposal, not an equivocation risk, and is released for the new set.
                            if (existing != null && (IsStaleAbortedMark(existing, seq) || IsUncarriedMark(seq, prevRecordHash)))
                            {
                                CasterLogUtility.Log(
                                    $"MEMBERSHIP: signed-seq marker at seq {seq} released — its rotation (effective {existing.EffectiveFromHeight}) never appended and is behind the tip; releasing for a new caster set.",
                                    "MEMBERSHIP");
                                existing.RecordHash = recordHash;
                                existing.SetHash = setHash;
                                existing.SignedAt = NowUnix();
                                existing.EffectiveFromHeight = effectiveFromHeight;
                                return col.Update(seq, existing) && SigningRecord.Durable() ? null : notStored;
                            }
                            return seq == 0 ? "already signed a different genesis record" : "already signed a different caster set";
                    }
                }
            }
            catch (Exception error) when (error is System.IO.IOException or LiteDB.LiteException)
            {
                return notStored;
            }
        }

        /// <summary>
        /// ROTATION-LIVENESS (Sep 2026): the proposer of an ABORTED rotation releases its own mark.
        /// Safe because only the proposer collects signatures for its candidate — once it gives up,
        /// that record can never be appended by anyone. Only removes a mark for the same set, and
        /// only while the head is still below <paramref name="seq"/> (nothing landed there).
        /// </summary>
        public static void ReleaseSignedMark(long seq, string setHash)
        {
            lock (Mut)
            {
                var col = MarkerCollection();
                if (col == null) return;
                var existing = col.FindById(seq);
                if (existing == null) return;
                if (!string.Equals(existing.SetHash, setHash, StringComparison.Ordinal)) return;
                var head = GetCurrent();
                if (head != null && head.RecordSeq >= seq) return;
                col.Delete(seq);
            }
        }

        private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>
        /// From <see cref="Globals.MembershipUncarriedReplaceHeight"/>, while the chain is stalled (its tip at least
        /// <see cref="BootstrapResetMinStallSeconds"/> old) and the membership chain judges the next block: whether a mark at
        /// <paramref name="seq"/> may be released for a candidate that extends the chain's record. The record this node signed
        /// there is one no block carried (the chain's last record is below it), held here as the head, so the rule for an
        /// aborted proposal (<see cref="IsStaleAbortedMark(SignedSeqMarker, long)"/>, the head below the sequence) never
        /// applies: a seed that signed a demotion the stalled committee never carried refused the seed reset that ends the
        /// stall. The tip cannot pass while the chain is stalled, so the same holds as for an aborted proposal.
        /// </summary>
        internal static bool IsUncarriedMark(long seq, string? prevRecordHash)
        {
            if (string.IsNullOrEmpty(prevRecordHash)) return false;
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            if (next < Globals.MembershipUncarriedReplaceHeight || TipAgeSeconds() < BootstrapResetMinStallSeconds) return false;
            if (MembershipChain.ChainBefore(next) is not { Count: > 0 } chain) return false;
            var onChain = chain[^1];
            return seq == onChain.RecordSeq + 1 && string.Equals(prevRecordHash, onChain.RecordHash, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether a mark can be released for a different set: see the pure overload.</summary>
        internal static bool IsStaleAbortedMark(SignedSeqMarker existing, long seq)
        {
            var head = GetCurrent();
            if (head != null && head.RecordSeq >= seq) return false;
            return IsStaleAbortedMark(existing, seq, headSeq: head?.RecordSeq ?? -1, tipHeight: Globals.LastBlock?.Height ?? -1, tipAgeSeconds: TipAgeSeconds(), nowUnix: NowUnix());
        }

        /// <summary>
        /// Pure decision: the mark's rotation never landed (head below seq) and no node near the tip can append it any
        /// more, because its effective height is <see cref="SignedMarkReleaseMarginBlocks"/> behind our tip. While the
        /// chain is stalled (tip at least <see cref="BootstrapResetMinStallSeconds"/> old) the tip cannot pass it, so the
        /// mark is released then too, or an aborted rotation would lock the seq against the removal or bootstrap reset
        /// that ends the stall. A mark written before marks recorded an effective height keeps the wall-clock expiry it
        /// was written under (one with no timestamp either never expires).
        /// </summary>
        internal static bool IsStaleAbortedMark(SignedSeqMarker existing, long seq, long headSeq, long tipHeight, long tipAgeSeconds, long nowUnix)
        {
            if (headSeq >= seq) return false;
            if (tipAgeSeconds >= BootstrapResetMinStallSeconds) return true;
            if (existing.EffectiveFromHeight <= 0)
                return existing.SignedAt > 0 && nowUnix - existing.SignedAt >= LegacyMarkExpirySeconds;
            return tipHeight >= existing.EffectiveFromHeight + SignedMarkReleaseMarginBlocks;
        }

        /// <summary>
        /// Pure: this node has no membership record while a majority (at least two) of the peers it last asked report
        /// one. Without a record certificate enforcement is not armed: the node takes the next block uncertified and
        /// fork choice falls through to lowest-hash-wins. Mainnet 7,562,232 (23 October 2026): 66 of one operator's 70
        /// validators had no record and switched to the uncertified block that way. When peers report none either (the
        /// legacy era, or seeds restarting a chain before they mint the genesis record), this is false.
        /// </summary>
        internal static bool MissingWhilePeersHaveOne(long? localSeq, IReadOnlyList<long> peerHeads)
            => localSeq == null && peerHeads.Count >= 2 && peerHeads.Count(h => h >= 0) * 2 > peerHeads.Count;

        /// <summary>This node, against the record heads its last membership pull observed.</summary>
        internal static bool MissingWhilePeersHaveOne()
            => MissingWhilePeersHaveOne(GetCurrent()?.RecordSeq, CasterDiscoveryService.LastObservedPeerHeads);

        /// <summary>
        /// After a block from the membership chain's start is written: this node's records are made to match the chain's
        /// (<paramref name="chain"/>, the records in force for <paramref name="nextHeight"/>), and the records it holds above
        /// the chain's that the chain can no longer carry go. Those are a promotion, demotion, departure or hold whose
        /// carry window has passed, or an election or seed reset the chain went on without at its height, and everything signed
        /// on top of it: left as the head, every later proposal would build on a record no block can carry, every later
        /// election would be refused as an old one, and the committee could never change again (the head is the chain's record
        /// once more). The marks this node keeps of what it signed are released for every sequence above the chain's record
        /// whose record can no longer be carried, so it can sign another set there.
        /// A chain that begins with the first record of all (seq 0) is taken over whole, by a node that holds none or another chain's
        /// too: a later record is stored only on the one before it, so such a node could store none of the chain's elections or resets.
        /// A node that does not hold the later record another chain begins with keeps what it holds. Returns whether the head changed.
        /// It is called after every block, so what is compared is what is kept of the records (<see cref="GetBySeq"/>); what a change
        /// replaces is read from the store.
        /// </summary>
        public static bool FollowChain(IReadOnlyList<CasterMembershipRecord> chain, long nextHeight)
        {
            if (chain == null || chain.Count == 0) return false;
            GetCurrent(); // before the lock: after a change the records are kept again only once the newest was asked for without it
            TidyUp();
            lock (Mut) try
            {
                var col = Collection();
                var before = GetCurrent();
                if (col == null || (before == null && chain[0].RecordSeq != 0)) return false;

                // The chain decides: from the first of its records this node holds otherwise, its own records give way.
                for (var i = 0; i < chain.Count; i++)
                {
                    var r = chain[i];
                    var held = GetBySeq(r.RecordSeq);
                    if (held != null && string.Equals(held.RecordHash, r.RecordHash, StringComparison.OrdinalIgnoreCase)) continue;
                    if (i == 0 && r.RecordSeq != 0) break; // the anchor itself is not held here, and the records before it are not on the chain
                    BeginsToWrite();
                    var began = DbContext.DB_Config.BeginTrans(); // cut off half way, the node would hold no record at all
                    try
                    {
                        foreach (var stale in col.Query().Where(x => x.RecordSeq >= r.RecordSeq).ToList()) col.Delete(stale.RecordSeq);
                        foreach (var c in chain.Skip(i)) Put(col, c);
                        if (began) DbContext.DB_Config.Commit();
                    }
                    catch
                    {
                        if (began) DbContext.DB_Config.Rollback();
                        throw;
                    }
                    _cachedHead = null;
                    if (i == 0) _armed = false; // certificates are asked for from this chain's first record on
                    CasterLogUtility.Log($"MEMBERSHIP: records from seq {r.RecordSeq} now follow the chain (head seq {chain[^1].RecordSeq}).", "MEMBERSHIP");
                    break;
                }

                // Called at every block: what is kept of the records stays, unless they change here.
                var head = chain[^1];
                var pending = RecordsFrom(head.RecordSeq + 1).OrderBy(x => x.RecordSeq).ToList();
                if (pending.Count > 0 && GetBySeq(head.RecordSeq) is { } atHead
                    && string.Equals(atHead.RecordHash, head.RecordHash, StringComparison.OrdinalIgnoreCase))
                {
                    var first = pending[0];
                    var offChain = !string.Equals(first.PrevRecordHash, head.RecordHash, StringComparison.OrdinalIgnoreCase);
                    if (MembershipChain.IsRunType(first.ChangeType) ? offChain || !MembershipChain.MayStillCarry(first, nextHeight)
                        : MembershipChain.IsCarriedType(first.ChangeType) && first.EffectiveFromHeight < nextHeight)
                    {
                        BeginsToWrite();
                        foreach (var p in pending) col.Delete(p.RecordSeq);
                        _cachedHead = null;
                        CasterLogUtility.Log(
                            $"MEMBERSHIP: {first.ChangeType} seq {first.RecordSeq} (effective {first.EffectiveFromHeight}) was not carried by the chain and can no longer be; "
                            + $"{pending.Count} held record(s) above the chain's seq {head.RecordSeq} dropped.", "MEMBERSHIP");
                    }
                }

                var marks = MarkerCollection();
                if (marks != null)
                    foreach (var mark in marks.Query().Where(x => x.Id > head.RecordSeq).ToList())
                        if (mark.EffectiveFromHeight > 0 && GetBySeq(mark.Id) == null
                            && !MembershipChain.MayStillCarry(new CasterMembershipRecord { EffectiveFromHeight = mark.EffectiveFromHeight }, nextHeight))
                        {
                            marks.Delete(mark.Id);
                            CasterLogUtility.Log($"MEMBERSHIP: signed-seq marker at seq {mark.Id} released: its record (effective {mark.EffectiveFromHeight}) can no longer be carried.", "MEMBERSHIP");
                        }

                var after = GetCurrent();
                return !string.Equals(before?.RecordHash, after?.RecordHash, StringComparison.OrdinalIgnoreCase);
            }
            catch when (CountsAsAChange()) { throw; }
        }

        /// <summary>
        /// Replaces this node's records from <paramref name="fromSeq"/> up with those of <paramref name="history"/>, a whole
        /// history already verified from its genesis record (MembershipHistorySwitch), only while the head is still the one
        /// it was chosen against (<paramref name="expectedHeadHash"/>) and the tip is still the block the node had stopped at
        /// (<paramref name="stoppedAtHeight"/>, <paramref name="stoppedAtHash"/>): a node that took a block meanwhile is
        /// moving under the records it holds. The records go in one transaction, so a crash leaves the old history or the
        /// new one, never part of each. A new genesis re-arms certificate enforcement from its height. The marks of what this
        /// node signed are left as they are: a caster never signs another set at a sequence number it signed on the history
        /// it leaves.
        /// </summary>
        public static bool ReplaceHistory(IReadOnlyList<CasterMembershipRecord> history, long fromSeq, string expectedHeadHash, long stoppedAtHeight, string? stoppedAtHash, out string reason)
        {
            lock (Mut)
            {
                var head = GetCurrent();
                if (head == null || !string.Equals(head.RecordHash, expectedHeadHash, StringComparison.OrdinalIgnoreCase))
                { reason = "its records changed while the peers' history was checked"; return false; }
                if ((Globals.LastBlock?.Height ?? -1) != stoppedAtHeight || !string.Equals(Globals.LastBlock?.Hash, stoppedAtHash, StringComparison.Ordinal))
                { reason = "it took a block while the peers' history was checked"; return false; }
                var db = DbContext.DB_Config;
                var col = Collection();
                if (db == null || col == null) { reason = "db unavailable"; return false; }
                BeginsToWrite(); // (its rows are seen from the commit on, which is before the new head is read)
                var began = db.BeginTrans();
                try
                {
                    foreach (var stale in col.Query().Where(x => x.RecordSeq >= fromSeq).ToList()) col.Delete(stale.RecordSeq);
                    foreach (var r in history.Where(r => r.RecordSeq >= fromSeq)) Put(col, r);
                    if (began) db.Commit();
                }
                catch (Exception ex)
                {
                    if (began) db.Rollback();
                    _cachedHead = null;
                    reason = $"its records could not be written ({ex.Message})";
                    return false;
                }
                _cachedHead = null;
                if (fromSeq == 0) _armed = false;
                GetCurrent(); // loads the new head, and arms from a new genesis
                var tip = Globals.LastBlock?.Height ?? -1;
                foreach (var r in history.Where(r => r.RecordSeq >= fromSeq && VreeElection.IsElectionRecord(r) && r.EffectiveFromHeight > tip))
                    VreeElection.NoteRatified(r); // as an append of it would: one not in force yet starts its signers' hold
                reason = "";
                return true;
            }
        }

        /// <summary>The stored records from this seq up, so a block refused after its carried record was adopted can put them back.</summary>
        public static List<CasterMembershipRecord> RecordsFrom(long seq) => Kept() is { } kept ? kept.InOrder!.Where(r => r.RecordSeq >= seq).ToList() :
            Collection()?.Query().Where(x => x.RecordSeq >= seq).ToList() ?? new List<CasterMembershipRecord>();

        /// <summary>
        /// Replaces the stored records from the adopted record's seq up with ones taken by <see cref="RecordsFrom"/>, only
        /// while that record is still the only one there. False when another writer (gossip, a pull) has changed them since:
        /// their record stands.
        /// </summary>
        public static bool RestoreRecordsFrom(CasterMembershipRecord adopted, List<CasterMembershipRecord> records)
        {
            lock (Mut) try
            {
                var col = Collection() ?? throw new InvalidOperationException("the record store is unavailable");
                var now = col.Query().Where(x => x.RecordSeq >= adopted.RecordSeq).ToList();
                if (now.Count != 1 || !string.Equals(now[0].RecordHash, adopted.RecordHash, StringComparison.OrdinalIgnoreCase))
                    return false;
                BeginsToWrite();
                col.Delete(adopted.RecordSeq);
                foreach (var r in records) Put(col, r);
                _cachedHead = null;
                return true;
            }
            catch when (CountsAsAChange()) { throw; }
        }

        /// <summary>Test/diagnostic support: clears the in-memory head cache (persisted data untouched).</summary>
        public static void InvalidateCache()
        {
            lock (Mut) { _cachedHead = null; }
        }
    }
}
