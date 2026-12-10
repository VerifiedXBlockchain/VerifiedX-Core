using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The evidence watcher (TM-S3): from <see cref="Globals.EvidenceRecordHeight"/> every node looks at the signed texts it
    /// sees (attestations kept by <see cref="ConsensusAttestationStore"/> or polled from peers by a certificate collector,
    /// the certificates of the blocks it adds, the election records it judges), keeps on disk the first texts of each signer
    /// at each height and each pair <see cref="SlashingEvidence.Check"/> would take, and sends the pair as evidence from this
    /// node's validator account, again every <see cref="ResubmitInterval"/> (plus a little), until the offence is recorded or
    /// its window has passed. Node-local and never a consensus input: what it keeps and sends is judged by every node as any
    /// evidence is. Below the evidence height it reads, keeps and sends nothing. It never keeps or sends a pair against this
    /// node's own key: each text it is shown goes first to <see cref="OwnKeyAlarm"/>, which silences the node instead.
    /// </summary>
    public static class EvidenceWatcher
    {
        /// <summary>One offence this node holds the two signed messages of, and what became of sending it.</summary>
        public sealed class WatchedPair
        {
            /// <summary>
            /// The offence (<see cref="SlashingEvidence.OffenceKey"/>), as the check keys it; an election's epoch hash in lower
            /// case (the table is read under any spelling of it).
            /// </summary>
            [BsonId] public string Key { get; set; } = "";
            public string Signer { get; set; } = "";
            public string Kind { get; set; } = "";
            /// <summary>The older message's height: the pair is dropped once it is outside the window.</summary>
            public long MessageHeight { get; set; }
            /// <summary>The newer message's height: no block below it takes the evidence, so it is not sent before.</summary>
            public long DueFromHeight { get; set; }
            /// <summary>The evidence as it is sent (Kind, Signer, A, B), written compactly.</summary>
            public string Evidence { get; set; } = "";
            public DateTime FoundUtc { get; set; }
            public DateTime? LastSubmittedUtc { get; set; }
            /// <summary>When it may be sent again: the interval and a random part of a quarter of it after the last send.</summary>
            public DateTime? NextSubmitUtc { get; set; }
            public int Submissions { get; set; }
            public string LastTransactionHash { get; set; } = "";
            public string LastRefusal { get; set; } = "";
            /// <summary>
            /// The chain holds the offence's row. The pair is kept until its window passes, unsent: a rollback that undoes the
            /// row makes it due again at once.
            /// </summary>
            public bool Recorded { get; set; }
        }

        /// <summary>One attestation text a signer signed at a height, kept so a later text there pairs with it, across restarts too.</summary>
        public sealed class WatchedText
        {
            /// <summary>The height, the signer and the text's own hash.</summary>
            [BsonId] public string Id { get; set; } = "";
            public string Signer { get; set; } = "";
            public long Height { get; set; }
            public string Text { get; set; } = "";
            public string Signature { get; set; } = "";
        }

        /// <summary>
        /// An elector's first signed election text for an epoch and rung, kept so a later record with another text pairs with
        /// it, across restarts too.
        /// </summary>
        public sealed class WatchedElection
        {
            /// <summary>The offence the pair would be (<see cref="SlashingEvidence.OffenceKey"/>): elector, epoch, rung.</summary>
            [BsonId] public string Key { get; set; } = "";
            public string Signer { get; set; } = "";
            /// <summary>The record's effective height: the text is forgotten once it is outside the window.</summary>
            public long EffectiveFromHeight { get; set; }
            /// <summary>The record without signatures, as JSON, as the evidence carries it.</summary>
            public string Record { get; set; } = "";
            public string Signature { get; set; } = "";
            /// <summary>The text the signature was verified over.</summary>
            public string Payload { get; set; } = "";
        }

        /// <summary>Kept in the node's config database, which no snapshot restore or rollback touches.</summary>
        public const string Collection = "evidence_watcher_pairs";
        public const string TextCollection = "evidence_watcher_texts";
        public const string ElectionCollection = "evidence_watcher_elections";
        /// <summary>
        /// Pairs kept at once. A pair is two texts a bonded signer signed where it was seated, both verified, that the check
        /// would take, so only real offences fill it, at most <see cref="SlashingEvidence.MaxRowsPerSigner"/> per signer; this
        /// bounds the disk if many signers offend at once.
        /// </summary>
        public const int MaxPairs = 1_024;
        /// <summary>
        /// Distinct texts kept per signer per height: <see cref="AttestationV2.MaxGaveUp"/> + 2. A given-up block's time is
        /// below the text naming it, so of two exempt texts only the later names the other, and in a set of pairwise exempt
        /// texts the latest names all the rest: an honest signer signs at most MaxGaveUp + 1 texts at a height (the guard's
        /// cap), and the disk keeps every one of them. A later text that conflicts with any of them then pairs with one kept,
        /// after a restart too. Of MaxGaveUp + 2 texts at least two are not exempt, and were compared when the later of them
        /// arrived (both kept): an offence held, or two texts for one block. Past that the signer is no honest one, and
        /// keeping more would only let it fill the disk.
        /// </summary>
        public const int MaxTextsPerSigner = AttestationV2.MaxGaveUp + 2;
        /// <summary>
        /// Texts kept per height: <see cref="MaxTextsPerSigner"/> for each caster the attestation store keeps there
        /// (<see cref="ConsensusAttestationStore.MaxPerHeight"/>). Only verified texts of bonded signers naming this chain
        /// are kept, nothing outside the window: at most 72 × the window (14,400 heights on mainnet) rows, about 5 per height
        /// in practice (one per committee member).
        /// </summary>
        public const int MaxTextsPerHeight = MaxTextsPerSigner * ConsensusAttestationStore.MaxPerHeight;
        /// <summary>First election texts kept on disk, one per elector, epoch and rung, inside the window.</summary>
        public const int MaxElectionTexts = 4_096;
        /// <summary>Same-block alarms remembered (so each is counted once) inside the window; past it, a new one is not raised.</summary>
        public const int MaxAlarms = 4_096;
        public static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

        private static readonly object PairLock = new();
        private static readonly object TextLock = new();
        private static readonly object ElectionLock = new();
        private static long _sameHashAlarms, _pairsFound, _submissions;
        private static readonly HashSet<string> AlarmsRaised = new(StringComparer.Ordinal);

        private static ILiteCollection<WatchedPair>? Pairs() => DbContext.DB_Config?.GetCollection<WatchedPair>(Collection);

        private static LiteDatabase? _electionsIndexedIn;

        private static ILiteCollection<WatchedElection>? Elections()
        {
            var db = DbContext.DB_Config;
            if (db == null) return null;
            var elections = db.GetCollection<WatchedElection>(ElectionCollection);
            if (!ReferenceEquals(_electionsIndexedIn, db))
            {
                elections.EnsureIndex(x => x.EffectiveFromHeight);
                _electionsIndexedIn = db;
            }
            return elections;
        }

        private static LiteDatabase? _textsIndexedIn;

        private static ILiteCollection<WatchedText>? Texts()
        {
            var db = DbContext.DB_Config;
            if (db == null) return null;
            var texts = db.GetCollection<WatchedText>(TextCollection);
            if (!ReferenceEquals(_textsIndexedIn, db))
            {
                texts.EnsureIndex(x => x.Height);
                _textsIndexedIn = db;
            }
            return texts;
        }

        private static long Tip => Globals.LastBlock?.Height ?? 0;

        /// <summary>Whether the watcher works: from the evidence height, judged at the next block.</summary>
        public static bool Watching => SlashingEvidence.Active(Tip + 1);

        /// <summary>
        /// How long a pair waits before it is sent again: an hour, or a quarter of the window in block time where that is
        /// shorter (devnet's 600 blocks are two hours, so an hour would give two tries). Each send adds a random part of a
        /// quarter of it, so the watchers holding one pair do not all send it at once.
        /// </summary>
        public static TimeSpan ResubmitInterval =>
            TimeSpan.FromSeconds(Math.Min(3_600d, SlashingEvidence.WindowBlocks / 4d * Globals.BlockTime / 1_000d));

        /// <summary>Two different texts by one signer for one block seen since start: not an offence (rule D spec 4.2), counted as an alarm.</summary>
        public static long SameHashAlarms => Interlocked.Read(ref _sameHashAlarms);

        private static bool InWindow(long messageHeight) => messageHeight <= Tip + 1 && messageHeight >= Tip + 1 - SlashingEvidence.WindowBlocks;

        /// <summary>
        /// An election record's effective height the watcher reads: inside the window, or up to
        /// <see cref="VreeElection.HandoverBlocks"/> above the next block, where rung 0 of a rotation takes effect at the
        /// lapse plus the handover and is announced from the lapse.
        /// </summary>
        private static bool InElectionWindow(long effective) =>
            effective <= Tip + 1 + VreeElection.HandoverBlocks && effective >= Tip + 1 - SlashingEvidence.WindowBlocks;

        // ── What the node sees ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The attestation store kept <paramref name="arrived"/>, by <paramref name="signer"/> at <paramref name="height"/>;
        /// <paramref name="kept"/> are its other blocks there. The store keeps only texts whose signature it verified.
        /// </summary>
        public static void SawAttestation(long height, string signer, CasterAttestation arrived, IReadOnlyList<CasterAttestation> kept)
        {
            OwnKeyAlarm.SawAttestation(height, signer, arrived, verified: true);
            SawText(height, signer, arrived, kept, verified: true, "EvidenceWatcher.SawAttestation()");
        }

        /// <summary>The attestation store already held <paramref name="kept"/> for the block <paramref name="arrived"/> names.</summary>
        public static void SawSameBlock(long height, string signer, CasterAttestation kept, CasterAttestation arrived)
        {
            OwnKeyAlarm.SawAttestation(height, signer, arrived, verified: true);
            if (!Watching) return;
            try { Compare(height, signer, arrived, kept); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Comparing {signer}'s attestations at {height}: {ex.Message}", "EvidenceWatcher.SawSameBlock()"); }
        }

        /// <summary>
        /// A certificate collector counted <paramref name="polled"/>, an attestation a peer served for a block at
        /// <paramref name="height"/> (its signature verified by the count): against what this node holds from that caster there.
        /// </summary>
        public static void SawPolled(long height, CasterAttestation polled)
        {
            if (polled == null) return;
            OwnKeyAlarm.SawAttestation(height, polled.CasterAddress, polled, verified: true);
            if (!Watching) return;
            SawText(height, polled.CasterAddress, polled, ConsensusAttestationStore.GetForCaster(height, polled.CasterAddress), verified: true, "EvidenceWatcher.SawPolled()");
        }

        /// <summary>A block was added: each text in its certificate against what this node holds from that signer there, and kept.</summary>
        public static void SawBlock(Block? block)
        {
            if (block?.ConsensusCertificate?.Attestations is not { Count: > 0 } entries) return;
            // This node's own key's texts first, from the V2 height (each verified before it alarms), whether or not the watcher works.
            foreach (var own in entries.Where(e => e?.Text != null && OwnKeyAlarm.IsOwn(e.CasterAddress)).Take(ConsensusAttestationStore.MaxPerHeight))
                OwnKeyAlarm.SawAttestation(block.Height, own.CasterAddress, own, verified: false);
            if (!Watching) return;
            // A certificate's entries are outside the block's hash: anyone who passes the block on can add some, so each is
            // verified before it is kept (at most the store's count per height).
            foreach (var entry in entries.Where(e => e?.Text != null && !string.IsNullOrEmpty(e.CasterAddress)).Take(ConsensusAttestationStore.MaxPerHeight))
                SawText(block.Height, entry.CasterAddress, entry, ConsensusAttestationStore.GetForCaster(block.Height, entry.CasterAddress), verified: false, "EvidenceWatcher.SawBlock()");
        }

        /// <summary>
        /// One text by <paramref name="signer"/> at <paramref name="height"/>: against the texts <paramref name="known"/> in
        /// memory and those kept on disk, then kept on disk itself (<see cref="Remember"/>).
        /// </summary>
        private static void SawText(long height, string signer, CasterAttestation arrived, IEnumerable<CasterAttestation> known, bool verified, string location)
        {
            if (!Watching) return;
            try
            {
                if (string.IsNullOrEmpty(signer) || arrived?.Text == null || !AttestationV2.TryParse(arrived.Text, out var fields)
                    || fields!.Height != height || !InWindow(height))
                    return;
                var others = known.Concat(KeptTexts(height, signer))
                    .Where(o => o?.Text != null && !string.Equals(o.Text, arrived.Text, StringComparison.Ordinal))
                    .GroupBy(o => o.Text, StringComparer.Ordinal).Select(g => g.First()).ToList();
                foreach (var other in others)
                    if (Compare(height, signer, arrived, other)) break;
                Remember(height, signer, arrived, fields, verified);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading {signer}'s attestation at {height}: {ex.Message}", location); }
        }

        /// <summary>
        /// Two attestation texts by <paramref name="signer"/> at <paramref name="height"/>: a pair the check would take is
        /// kept, and two texts for one block raise the same-hash alarm. In order of cost: the texts' structure, whether the
        /// offence is held already, room for the pair, the signer's bond and its seat on a committee either text names, and
        /// only then both signatures. True once the offence is kept or recorded, so the caller looks no further.
        /// </summary>
        internal static bool Compare(long height, string signer, CasterAttestation x, CasterAttestation y)
        {
            if (string.IsNullOrEmpty(signer) || x?.Text == null || y?.Text == null || string.Equals(x.Text, y.Text, StringComparison.Ordinal)) return false;
            // Never evidence against this node's own key: it would burn its own operator. The own-key alarm silences it instead.
            if (OwnKeyAlarm.IsOwn(signer)) return false;
            if (!AttestationV2.TryParse(x.Text, out var fx) || !AttestationV2.TryParse(y.Text, out var fy)) return false;
            if (fx!.Height != height || fy!.Height != height || !InWindow(height)) return false;
            if (fx.Block == fy.Block)
            {
                if (Signed(signer, x) && Signed(signer, y)) SameHashAlarm(height, signer, fx.Block);
                return false;
            }
            var (a, b, fa, fb) = string.CompareOrdinal(fx.Block, fy.Block) < 0 ? (x, y, fx, fy) : (y, x, fy, fx);
            var chain = ConsensusMessageFormatter.ChainIdAt(height);
            if (!ConsensusMessageFormatter.NamesTheChainAt(height) || fa.Chain != chain || fb.Chain != chain) return false;
            if (SlashingEvidence.Exempt(fa, fb)) return false;
            var key = SlashingEvidence.OffenceKey(signer, SlashingEvidence.AttestationKind, height);
            if (Held(key)) return true;
            if (!Room(signer) || ValidatorBond.Row(signer) == null) return false;
            if (SlashingEvidence.CommitteeRefusal(signer, height, Tip + 1, fa.Committee, fb.Committee) != null) return false;
            if (!Signed(signer, a) || !Signed(signer, b)) return false;
            var evidence = new JObject
            {
                ["Kind"] = SlashingEvidence.AttestationKind, ["Signer"] = signer,
                ["A"] = new JObject { ["Text"] = a.Text, ["Signature"] = a.Signature },
                ["B"] = new JObject { ["Text"] = b.Text, ["Signature"] = b.Signature },
            };
            return Keep(key, signer, SlashingEvidence.AttestationKind, height, height, evidence);
        }

        private static bool Signed(string signer, CasterAttestation att) =>
            !string.IsNullOrEmpty(att.Signature) && SignatureService.VerifySignature(signer, att.Text!, att.Signature);

        private static void SameHashAlarm(long height, string signer, string block)
        {
            lock (AlarmsRaised)
                if (AlarmsRaised.Count >= MaxAlarms || !AlarmsRaised.Add($"{height}|{signer}|{block}")) return;
            Interlocked.Increment(ref _sameHashAlarms);
            ErrorLogUtility.LogError($"ALARM: {signer} signed two different texts for block {block} at height {height}. Not an offence (one block), but an honest signer keeps one text per block.",
                "EvidenceWatcher.SameHashAlarm()");
        }

        /// <summary>
        /// An election record this node judged up to its signatures (<see cref="VreeElection.ContentRefusal"/>), with
        /// <paramref name="verified"/>, the signatures that judgement verified over <paramref name="payload"/>, each an
        /// elector's of <paramref name="epoch"/>, at most its ratifying count. Each is kept on disk as that elector's first text
        /// for the epoch and rung (at most <see cref="MaxElectionTexts"/>, until its window passes), so a later record with
        /// another text for one of them makes a pair, after a restart too. Nothing is verified here:
        /// a record whose content is not the rung, or whose signatures do not verify, leaves nothing, and costs nothing more.
        /// Only records of the V2 election text, inside the window or announced ahead of it, are read.
        /// </summary>
        internal static void SawElectionRecord(VreeElection.ElectionEpoch? epoch, CasterMembershipRecord? record, string payload, IReadOnlyList<RecordSignature> verified)
        {
            OwnKeyAlarm.SawElectionRecord(epoch, record, verified);
            if (!Watching || epoch == null || record == null || verified.Count == 0) return;
            var elections = Elections();
            if (elections == null) return;
            try
            {
                if (!ElectionTextV2.AppliesTo(record) || string.IsNullOrWhiteSpace(record.EpochHash) || !InElectionWindow(record.EffectiveFromHeight)
                    || record.Casters is not { Count: > 0 } casters || casters.Count > SlashingEvidence.MaxRecordCasters)
                    return;
                var epochHash = ConsensusMessageFormatter.NormalizeHash(record.EpochHash);
                var bare = WithoutSignatures(record);
                foreach (var sig in verified.Take(epoch.RatifyNeeded))
                {
                    if (string.IsNullOrEmpty(sig?.SignerAddress) || string.IsNullOrEmpty(sig.Signature) || !epoch.Electors.ContainsKey(sig.SignerAddress)) continue;
                    if (OwnKeyAlarm.IsOwn(sig.SignerAddress)) continue;   // never evidence against this node's own key: the own-key alarm instead
                    var key = SlashingEvidence.OffenceKey(sig.SignerAddress, SlashingEvidence.ElectionKind, epochHash, record.Rung);
                    WatchedElection? first;
                    lock (ElectionLock)
                    {
                        first = elections.FindById(key);
                        if (first == null)
                        {
                            if (elections.Count() < MaxElectionTexts)
                                elections.Insert(new WatchedElection
                                {
                                    Key = key, Signer = sig.SignerAddress, EffectiveFromHeight = record.EffectiveFromHeight,
                                    Record = JsonConvert.SerializeObject(bare), Signature = sig.Signature, Payload = payload,
                                });
                            continue;
                        }
                    }
                    if (string.Equals(first.Payload, payload, StringComparison.Ordinal) || Held(key)) continue;
                    if (!Room(sig.SignerAddress) || ValidatorBond.Row(sig.SignerAddress) == null) continue;
                    // The text is this node's copy of a peer's record, read back as any peer's text is: bounded.
                    var firstRecord = BoundedJson.Parse(first.Record, BoundedJson.ValidatorApi).ToObject<CasterMembershipRecord>();
                    if (firstRecord == null) continue;
                    var evidence = new JObject
                    {
                        ["Kind"] = SlashingEvidence.ElectionKind, ["Signer"] = sig.SignerAddress,
                        ["A"] = new JObject { ["Record"] = JObject.FromObject(firstRecord), ["Signature"] = first.Signature },
                        ["B"] = new JObject { ["Record"] = JObject.FromObject(bare), ["Signature"] = sig.Signature },
                    };
                    Keep(key, sig.SignerAddress, SlashingEvidence.ElectionKind,
                        Math.Min(first.EffectiveFromHeight, record.EffectiveFromHeight), Math.Max(first.EffectiveFromHeight, record.EffectiveFromHeight), evidence);
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading election record {record.RecordHash}: {ex.Message}", "EvidenceWatcher.SawElectionRecord()"); }
        }

        /// <summary>The record field for field, with no signatures (evidence carries the one it names beside it). Copied, never reparsed.</summary>
        private static CasterMembershipRecord WithoutSignatures(CasterMembershipRecord r) => new()
        {
            RecordSeq = r.RecordSeq, EffectiveFromHeight = r.EffectiveFromHeight, PrevRecordHash = r.PrevRecordHash, RecordHash = r.RecordHash,
            ChangeType = r.ChangeType, ChangedAddress = r.ChangedAddress, EpochHash = r.EpochHash, Rung = r.Rung, SchemeVersion = r.SchemeVersion,
            LapseHeight = r.LapseHeight, HoldSeconds = r.HoldSeconds, Replaced = r.Replaced?.ToList() ?? new List<string>(),
            Casters = r.Casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList(),
            Signatures = new List<RecordSignature>(),
        };

        // ── The disk store ──────────────────────────────────────────────────────────────────────────

        /// <summary>Whether the offence is kept here already, or recorded on chain under any spelling of its key.</summary>
        private static bool Held(string key) => Pairs()?.FindById(key) != null || SlashingEvidence.RecordedUnderAnySpelling(key);

        /// <summary>Whether a pair against <paramref name="signer"/> could be kept: checked before any signature is.</summary>
        private static bool Room(string signer)
        {
            var pairs = Pairs();
            if (pairs == null) return false;
            lock (PairLock)
                return pairs.Count() < MaxPairs && pairs.Count(p => p.Signer == signer) < SlashingEvidence.MaxRowsPerSigner;
        }

        /// <summary>
        /// Keeps a pair: one per offence (the first found; later texts for it are ignored), at most
        /// <see cref="SlashingEvidence.MaxRowsPerSigner"/> per signer and <see cref="MaxPairs"/> in all.
        /// </summary>
        private static bool Keep(string key, string signer, string kind, long messageHeight, long dueFromHeight, JObject evidence)
        {
            var pairs = Pairs();
            if (pairs == null || OwnKeyAlarm.IsOwn(signer)) return false;
            lock (PairLock)
            {
                if (pairs.FindById(key) != null) return true;
                if (pairs.Count() >= MaxPairs)
                {
                    ErrorLogUtility.LogError($"The watcher holds {MaxPairs} pairs: {key} is not kept.", "EvidenceWatcher.Keep()");
                    return false;
                }
                if (pairs.Count(p => p.Signer == signer) >= SlashingEvidence.MaxRowsPerSigner) return false;
                pairs.Insert(new WatchedPair
                {
                    Key = key, Signer = signer, Kind = kind, MessageHeight = messageHeight, DueFromHeight = dueFromHeight,
                    Evidence = evidence.ToString(Formatting.None), FoundUtc = DateTime.UtcNow,
                });
            }
            Interlocked.Increment(ref _pairsFound);
            ErrorLogUtility.LogError($"EVIDENCE: {signer} signed two conflicting {kind} texts ({key}); kept to send as evidence.", "EvidenceWatcher.Keep()");
            return true;
        }

        /// <summary>The texts kept on disk from <paramref name="signer"/> at <paramref name="height"/>.</summary>
        private static IEnumerable<CasterAttestation> KeptTexts(long height, string signer) =>
            Texts()?.Find(x => x.Height == height).Where(t => t.Signer == signer)
                .Select(t => new CasterAttestation { CasterAddress = t.Signer, Text = t.Text, Signature = t.Signature }).ToList()
            ?? new List<CasterAttestation>();

        /// <summary>
        /// Keeps a text on disk: the first <see cref="MaxTextsPerSigner"/> distinct texts per signer per height and
        /// <see cref="MaxTextsPerHeight"/> per height, only a text naming this chain at the height, by a bonded signer, whose
        /// signature verifies (checked here unless the caller verified it), so a later text there pairs with it, after a
        /// restart too. Nothing outside the window (<see cref="Prune"/>).
        /// </summary>
        private static void Remember(long height, string signer, CasterAttestation att, AttestationV2Fields fields, bool verified)
        {
            var texts = Texts();
            if (texts == null || fields.Chain != ConsensusMessageFormatter.ChainIdAt(height)) return;
            bool Full(List<WatchedText> here) => here.Any(t => t.Signer == signer && t.Text == att.Text)
                || here.Count(t => t.Signer == signer) >= MaxTextsPerSigner || here.Count >= MaxTextsPerHeight;
            lock (TextLock)
                if (Full(texts.Find(x => x.Height == height).ToList())) return;
            if (ValidatorBond.Row(signer) == null || (!verified && !Signed(signer, att))) return;
            lock (TextLock)
            {
                if (Full(texts.Find(x => x.Height == height).ToList())) return;
                texts.Insert(new WatchedText { Id = $"{height}|{signer}|{HashOf(att.Text!)}", Signer = signer, Height = height, Text = att.Text!, Signature = att.Signature });
            }
        }

        private static string HashOf(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        /// <summary>The pairs held, oldest message first.</summary>
        public static List<WatchedPair> HeldPairs() =>
            Pairs()?.FindAll().OrderBy(p => p.MessageHeight).ThenBy(p => p.Key, StringComparer.Ordinal).ToList() ?? new List<WatchedPair>();

        /// <summary>
        /// Drops what the window has passed; marks what the chain has recorded (and takes this node's own evidence of it out
        /// of the pool: it is not mined now), and makes due again at once what it no longer records (a rollback undid it);
        /// forgets texts, election texts and alarms outside the window.
        /// </summary>
        private static void Prune()
        {
            var floor = Tip + 1 - SlashingEvidence.WindowBlocks;
            var pairs = Pairs();
            if (pairs != null)
                lock (PairLock)
                    foreach (var pair in pairs.FindAll().ToList())
                    {
                        if (pair.MessageHeight < floor)
                        {
                            pairs.Delete(pair.Key);
                            LogUtility.Log($"Evidence {pair.Key} is outside the window: no longer sent.", "EvidenceWatcher.Prune()");
                            continue;
                        }
                        var recorded = SlashingEvidence.RecordedUnderAnySpelling(pair.Key);
                        if (recorded == pair.Recorded) continue;
                        pair.Recorded = recorded;
                        if (recorded)
                        {
                            if (!string.IsNullOrEmpty(pair.LastTransactionHash))
                                TransactionData.GetPool()?.DeleteManySafe(x => x.Hash == pair.LastTransactionHash);
                            LogUtility.Log($"Evidence {pair.Key} is recorded: kept unsent until its window passes.", "EvidenceWatcher.Prune()");
                        }
                        else
                        {
                            pair.NextSubmitUtc = null;
                            LogUtility.Log($"Evidence {pair.Key} is no longer recorded (a rollback): sent again.", "EvidenceWatcher.Prune()");
                        }
                        pairs.Update(pair);
                    }
            var texts = Texts();
            if (texts != null)
                lock (TextLock)
                    texts.DeleteMany(x => x.Height < floor);
            var elections = Elections();
            if (elections != null)
                lock (ElectionLock)
                    elections.DeleteMany(x => x.EffectiveFromHeight < floor);
            lock (AlarmsRaised)
                AlarmsRaised.RemoveWhere(a => long.TryParse(a.Split('|')[0], out var h) && h < floor);
        }

        // ── Sending ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>The watcher's loop, started with the node.</summary>
        public static async Task RunAsync()
        {
            while (true)
            {
                try { await TickAsync(DateTime.UtcNow); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Watcher tick failed: {ex.Message}", "EvidenceWatcher.RunAsync()"); }
                await Task.Delay(TickInterval);
            }
        }

        /// <summary>
        /// One tick: prunes, then sends the oldest pair that is due (not recorded, its newer message at or below the next
        /// block, its time come), from this node's validator account. One at a time: peers take only a sender's next nonce,
        /// so a second evidence waits until the first is mined or dropped; this node's own stale evidence
        /// (<see cref="MempoolEvictionUtility.DropStaleEvidence"/>) holds nothing back. Returns the transaction sent, or null.
        /// </summary>
        public static async Task<string?> TickAsync(DateTime nowUtc)
        {
            if (!Watching) return null;
            Prune();
            var account = Globals.ValidatorAddress;
            var pairs = Pairs();
            if (string.IsNullOrEmpty(account) || pairs == null) return null;
            if (TransactionData.GetPool() is { } pool && MempoolEvictionUtility.DropStaleEvidence(pool, pool.Find(x => x.FromAddress == account).ToList()).Count > 0)
                return null;
            // The store gives a time back in local time: compared in UTC.
            var next = Tip + 1;
            // A pair against this node's own key (kept before its key was this one) is never sent.
            var due = HeldPairs().FirstOrDefault(p => !p.Recorded && !OwnKeyAlarm.IsOwn(p.Signer) && p.DueFromHeight <= next && (p.NextSubmitUtc is not { } at || nowUtc >= at.ToUniversalTime()));
            return due == null ? null : await SubmitAsync(pairs, due, account, nowUtc);
        }

        private static async Task<string?> SubmitAsync(ILiteCollection<WatchedPair> pairs, WatchedPair pair, string account, DateTime nowUtc)
        {
            pair.LastSubmittedUtc = nowUtc;
            pair.NextSubmitUtc = nowUtc + ResubmitInterval + TimeSpan.FromSeconds(Random.Shared.NextDouble() * ResubmitInterval.TotalSeconds / 4);
            var wallet = AccountData.GetSingleAccount(account);
            var key = wallet?.GetPrivKey;
            if (wallet == null || key == null)
            {
                pair.LastRefusal = $"No key for {account} in this node's wallet.";
                pairs.Update(pair);
                return null;
            }
            var evidence = ConsensusData.ParseObjectNoDates(pair.Evidence, Tip + 1);
            var tx = SlashingEvidence.BuildTransaction(account, SlashingEvidence.InCanonicalOrder(evidence));
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, wallet.PublicKey);
            using var verdict = EvidenceAdmission.Watch();
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (!ok)
            {
                if (verdict.RefusedForGood)
                {
                    pairs.Delete(pair.Key);
                    ErrorLogUtility.LogError($"Evidence {pair.Key} is refused for good and dropped: {why}", "EvidenceWatcher.SubmitAsync()");
                    return null;
                }
                pair.LastRefusal = why;
                pairs.Update(pair);
                return null;
            }
            if (await TransactionData.SubmitOwnTransaction(tx, account, tx.Fee + tx.Amount) is { } notSent)
            {
                pair.LastRefusal = notSent;
                pairs.Update(pair);
                return null;
            }
            pair.Submissions++;
            pair.LastTransactionHash = tx.Hash;
            pair.LastRefusal = "";
            pairs.Update(pair);
            Interlocked.Increment(ref _submissions);
            LogUtility.Log($"Evidence {pair.Key} sent as {tx.Hash} (send {pair.Submissions}).", "EvidenceWatcher.SubmitAsync()");
            return tx.Hash;
        }

        /// <summary>The watcher's counters, for the consensus state route.</summary>
        public static object Snapshot() => new
        {
            Watching,
            PairsHeld = Pairs()?.Count() ?? 0,
            PairsRecorded = Pairs()?.Count(p => p.Recorded) ?? 0,
            TextsHeld = Texts()?.Count() ?? 0,
            PairsFound = Interlocked.Read(ref _pairsFound),
            Submissions = Interlocked.Read(ref _submissions),
            SameHashAlarms,
            ResubmitSeconds = (long)ResubmitInterval.TotalSeconds,
        };

        /// <summary>Test seam: forgets what the watcher holds in memory (the disk store goes with its database).</summary>
        internal static void ForgetForTests()
        {
            lock (AlarmsRaised) AlarmsRaised.Clear();
            Interlocked.Exchange(ref _sameHashAlarms, 0);
            Interlocked.Exchange(ref _pairsFound, 0);
            Interlocked.Exchange(ref _submissions, 0);
        }

        /// <summary>Test seam: how many first election texts are kept on disk.</summary>
        internal static int ElectionTextsHeldForTests() { lock (ElectionLock) return Elections()?.Count() ?? 0; }
    }
}
