using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The own-key alarm (restart spec §8 L1). A text signed by this node's validator key that its signing record lacks was
    /// made by something other than this node as its record knows it: a restored or copied disk, or a second copy of the key.
    /// Whatever made it may sign again, and this node must not add a second text beside it. So, for a valid text that names
    /// a height (an attestation) or an election taking effect (an election record) inside the record's retained range and not
    /// in a past chain epoch, the node:
    /// <list type="bullet">
    /// <item>signs nothing slashable through that height + <see cref="SigningRecord.RestartFloorBlocks"/> (for an election,
    /// its effective height, plus the handover for a rotation, + the same: past every tip its epoch and rung can be signed
    /// at) at heights of that height's chain epoch, a stored silence that survives a restart and is never shortened, kept
    /// beside any other silence without widening or replacing it (<see cref="SigningRecord.Extend"/>);</item>
    /// <item>raises an alarm: the error log, and a count the operator sees on GetConsensusState until it is acknowledged
    /// (<see cref="Acknowledge"/>, the operator's route on this machine). Acknowledging lifts nothing. While an alarm waits
    /// and its silence is in force, a further text only extends the silence (the caster log notes it): one alarm for one
    /// cause, not one per block.</item>
    /// </list>
    /// Nothing is raised or written while a silence in force already covers the text, or while the missing-record wait is
    /// still to be counted: a record known to be incomplete lacks texts by its nature, and its silence covers them once
    /// counted. Nor for a height the record pruned (<see cref="AttestationGuard.HoldsText"/>), where it cannot tell.
    /// Older texts (below the retained range, or of a past chain epoch) are ignored: a peer replaying them changes nothing.
    /// Only texts from <see cref="Globals.SlashableMessageV2Height"/> exist to read, so below it nothing is ever raised.
    /// Evidence is never sent against this node's own key (<see cref="EvidenceWatcher"/>): that would burn its own operator,
    /// and the silence is what protects the bond. Node-local: never a consensus input.
    /// </summary>
    public static class OwnKeyAlarm
    {
        /// <summary>The alarm's count and last cause (Id = 1), in the node's config database.</summary>
        public sealed class AlarmRow
        {
            public int Id { get; set; } = 1;
            public long Raised { get; set; }
            public long Acknowledged { get; set; }
            public string LastKind { get; set; } = "";
            /// <summary>The attestation's height, or the election record's effective height.</summary>
            public long LastHeight { get; set; }
            public string LastWhat { get; set; } = "";
            public long LastSilencedThrough { get; set; }
            public DateTime? LastRaisedUtc { get; set; }
            public DateTime? AcknowledgedUtc { get; set; }
        }

        public const string Collection = "own_key_alarm";
        /// <summary>Texts already alarmed on, remembered so each raises once (inside the retained range).</summary>
        public const int MaxSeen = 4_096;

        private static readonly object Mut = new();
        private static readonly Dictionary<string, long> Seen = new(StringComparer.Ordinal);
        /// <summary>The row as last saved: read when the config database is not open, or while the row is not on disk.</summary>
        private static AlarmRow _memoryRow = new();
        /// <summary>The last save did not reach disk: the row in memory is the alarm, and the next save or snapshot writes it again.</summary>
        private static bool _unsaved;

        private static long Tip => Globals.LastBlock?.Height ?? 0;

        /// <summary>Whether <paramref name="signer"/> is this node's validator key.</summary>
        public static bool IsOwn(string? signer) =>
            !string.IsNullOrEmpty(signer) && !string.IsNullOrEmpty(Globals.ValidatorAddress) && string.Equals(signer, Globals.ValidatorAddress, StringComparison.Ordinal);

        /// <summary>
        /// Whether a text at <paramref name="height"/> can be read against the record: from the V2 height, inside the range
        /// the record keeps (<see cref="AttestationGuard.RetainHeights"/> below the next block), and of the chain epoch in force
        /// at the next block or a later one.
        /// </summary>
        private static bool Current(long height) =>
            ConsensusMessageFormatter.NamesTheChainAt(height)
            && height >= Tip + 1 - AttestationGuard.RetainHeights
            && ChainEpochs.EpochAt(Globals.ChainEpochList, height) >= ChainEpochs.EpochAt(Globals.ChainEpochList, Tip + 1);

        /// <summary>
        /// An attestation text by <paramref name="signer"/> at <paramref name="height"/>: when the signer is this node's key,
        /// the text is current, names this chain at its height and the record holds no claim with that text there, it is
        /// verified (unless <paramref name="verified"/>) and the alarm is raised. A record that cannot be read, or a height it
        /// pruned, says nothing.
        /// </summary>
        internal static void SawAttestation(long height, string? signer, CasterAttestation? attestation, bool verified)
        {
            if (!IsOwn(signer) || attestation?.Text is not { } text) return;
            try
            {
                if (!Current(height) || !AttestationV2.TryParse(text, out var fields) || fields!.Height != height
                    || fields.Chain != ConsensusMessageFormatter.ChainIdAt(height))
                    return;
                if (AttestationGuard.HoldsText(height, text, signer!) != false) return;
                var seen = $"A|{height}|{HashOf(text)}";
                if (WasSeen(seen)) return;
                if (!verified && !(attestation.Signature is { Length: > 0 } sig && SignatureService.VerifySignature(signer!, text, sig))) return;
                Raise(seen, "attestation", height, height + SigningRecord.RestartFloorBlocks,
                    $"block {fields.Block[..Math.Min(16, fields.Block.Length)]} at height {height}");
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading an own-key attestation at {height}: {ex.Message}", "OwnKeyAlarm.SawAttestation()"); }
        }

        /// <summary>
        /// An election record the node judged, with the signatures the judgement verified: when one is this node's key's, the
        /// record is a V2 election text whose effective height is current, and this node's mark for its epoch and rung is not
        /// this record, the alarm is raised. The silence covers every tip the epoch and rung can be signed at, as the
        /// attestation's covers its height: through the effective height + 13 for an emergency election (signed only at its
        /// stalled tip, the effective height - 1), and for a rotation + the handover as well (its epoch holds from the lapse to
        /// the lapse + the handover, and a later rung's record takes effect at the tip it is signed at + 1).
        /// </summary>
        internal static void SawElectionRecord(VreeElection.ElectionEpoch? epoch, CasterMembershipRecord? record, IReadOnlyList<RecordSignature> verified)
        {
            if (epoch == null || record == null || string.IsNullOrEmpty(Globals.ValidatorAddress)
                || !verified.Any(s => IsOwn(s?.SignerAddress)))
                return;
            try
            {
                var effective = record.EffectiveFromHeight;
                if (!ElectionTextV2.AppliesTo(record) || !Current(effective)) return;
                if (!CasterMembershipStore.TryReadElectionMark(epoch.EpochHash, record.Rung, effective, out var marked)) return;
                if (marked != null && string.Equals(marked, record.RecordHash, StringComparison.OrdinalIgnoreCase)) return;
                var seen = $"E|{ConsensusMessageFormatter.NormalizeHash(epoch.EpochHash)}|{record.Rung}|{record.RecordHash.ToLowerInvariant()}";
                if (WasSeen(seen)) return;
                var covered = record.ChangeType == VreeElection.ScheduledRotationChangeType ? effective + VreeElection.HandoverBlocks : effective;
                Raise(seen, "election", effective, covered + SigningRecord.RestartFloorBlocks,
                    $"rung {record.Rung} of election epoch {epoch.EpochHash[..Math.Min(16, epoch.EpochHash.Length)]}, record {record.RecordHash[..Math.Min(16, record.RecordHash.Length)]} taking effect at {effective}"
                    + (marked == null ? "" : $"; this node marked {marked[..Math.Min(16, marked.Length)]} for it"));
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading an own-key election record {record.RecordHash}: {ex.Message}", "OwnKeyAlarm.SawElectionRecord()"); }
        }

        private static bool WasSeen(string key)
        {
            lock (Mut) return Seen.ContainsKey(key);
        }

        /// <summary>
        /// Remembers a text judged, so it is judged once. Always stored: past <see cref="MaxSeen"/>, what left the range goes
        /// first, then the lowest heights.
        /// </summary>
        private static void Remember(string key, long height)
        {
            lock (Mut)
            {
                if (Seen.ContainsKey(key)) return;
                if (Seen.Count >= MaxSeen)
                {
                    var floor = Tip + 1 - AttestationGuard.RetainHeights;
                    foreach (var old in Seen.Where(kv => kv.Value < floor).Select(kv => kv.Key).ToList()) Seen.Remove(old);
                }
                if (Seen.Count >= MaxSeen)
                    foreach (var old in Seen.OrderBy(kv => kv.Value).Take(Seen.Count - MaxSeen + 1).Select(kv => kv.Key).ToList()) Seen.Remove(old);
                Seen[key] = height;
            }
        }

        /// <summary>
        /// The silence through <paramref name="through"/> in <paramref name="height"/>'s chain epoch first, then the alarm: the
        /// error log and the count. Nothing when the silence already covers it or the missing-record wait is still to be
        /// counted (then the text is judged again later); only the caster log when an alarm waits and its silence was in force.
        /// A silence that could not be written is held in this process (<see cref="SigningRecord.Extend"/>) and the text is not
        /// remembered, so its next sighting writes the silence again; each failure is logged as an error.
        /// </summary>
        private static void Raise(string seen, string kind, long height, long through, string what)
        {
            var reason = $"own-key alarm: this node's key signed an {kind} text its signing record lacks ({what})";
            var extension = SigningRecord.Extend(through, ChainEpochs.EpochAt(Globals.ChainEpochList, height), reason);
            if (extension.Outcome == SigningRecord.ExtendOutcome.RecordPending) return;
            var written = extension.Outcome != SigningRecord.ExtendOutcome.Unwritable;
            if (written) Remember(seen, height);
            if (extension.Outcome == SigningRecord.ExtendOutcome.AlreadyCovered) return;
            var silenced = written ? extension.Through : -1;
            lock (Mut)
            {
                var row = ReadUnsafe();
                if (extension.AlarmWasInForce && row.Raised > row.Acknowledged)
                {
                    // The waiting alarm's cause again: its silence grows, and no second alarm is raised.
                    row.LastHeight = height;
                    row.LastWhat = what;
                    row.LastSilencedThrough = silenced;
                    SaveUnsafe(row);
                    if (written)
                        CasterLogUtility.Log($"OWN-KEY ALARM (still waiting): this node's key signed an {kind} text its signing record lacks ({what}); nothing slashable is signed through height {silenced}.", "CERT");
                    else
                    {
                        var still = $"OWN-KEY ALARM (still waiting): this node's key signed an {kind} text its signing record lacks ({what}). The silence through height {through} could not be written to the signing record: this process signs nothing slashable through it and writes it again at the text's next sighting.";
                        ErrorLogUtility.LogError(still, "OwnKeyAlarm.Raise()");
                        CasterLogUtility.Log(still, "CERT");
                    }
                    return;
                }
            }
            var message = silenced < 0
                ? $"OWN-KEY ALARM: this node's key {Globals.ValidatorAddress} signed an {kind} text its signing record lacks ({what}). The silence through height {through} could not be written to the signing record: this process signs nothing slashable through it and writes it again at the text's next sighting, but a restart forgets it. Stop this node and find the other copy of its key or disk."
                : $"OWN-KEY ALARM: this node's key {Globals.ValidatorAddress} signed an {kind} text its signing record lacks ({what}). Another copy of this key or of an older disk may be signing. Nothing slashable is signed through height {silenced}. Find the other copy, then acknowledge with AcknowledgeOwnKeyAlarm; acknowledging does not shorten the silence.";
            ErrorLogUtility.LogError(message, "OwnKeyAlarm.Raise()");
            CasterLogUtility.Log(message, "CERT");
            lock (Mut)
            {
                var row = ReadUnsafe();
                row.Raised++;
                row.LastKind = kind;
                row.LastHeight = height;
                row.LastWhat = what;
                row.LastSilencedThrough = silenced;
                row.LastRaisedUtc = DateTime.UtcNow;
                SaveUnsafe(row);
            }
        }

        /// <summary>
        /// The operator's acknowledgement (the wallet API's operator route): the alarms raised so far no longer count as
        /// waiting. The silence each set stays as it is; nothing here touches the signing record.
        /// </summary>
        public static (bool Acknowledged, string Message) Acknowledge()
        {
            long waiting;
            lock (Mut)
            {
                var row = ReadUnsafe();
                waiting = row.Raised - row.Acknowledged;
                if (waiting <= 0)
                    return (false, "No own-key alarm is waiting to be acknowledged.");
                row.Acknowledged = row.Raised;
                row.AcknowledgedUtc = DateTime.UtcNow;
                SaveUnsafe(row);
            }
            var through = SigningRecord.SilencedThrough();
            var message = $"OWN-KEY ALARM ACKNOWLEDGED at {DateTime.UtcNow:O} UTC by the operator ({waiting} alarm(s)). The silence is unchanged: nothing slashable is signed through height {through}.";
            ErrorLogUtility.LogError(message, "OwnKeyAlarm.Acknowledge()");
            CasterLogUtility.Log(message, "CERT");
            return (true, message);
        }

        /// <summary>
        /// The alarm as the operator sees it on GetConsensusState. A row whose last save did not reach disk is written again
        /// first; <c>Unsaved</c> says it still is not.
        /// </summary>
        public static object Snapshot()
        {
            AlarmRow row;
            bool unsaved;
            lock (Mut)
            {
                if (_unsaved) SaveUnsafe(Copy(_memoryRow));
                row = ReadUnsafe();
                unsaved = _unsaved;
            }
            return new
            {
                Waiting = row.Raised > row.Acknowledged,
                Unsaved = unsaved,
                row.Raised,
                row.Acknowledged,
                row.LastKind,
                row.LastHeight,
                row.LastWhat,
                row.LastSilencedThrough,
                row.LastRaisedUtc,
                row.AcknowledgedUtc,
                SilencedThrough = SigningRecord.SilencedThrough(),
            };
        }

        private static ILiteCollection<AlarmRow>? Rows() => DbContext.DB_Config?.GetCollection<AlarmRow>(Collection);

        private static AlarmRow ReadUnsafe()
        {
            if (_unsaved) return Copy(_memoryRow);
            try
            {
                if (Rows() is { } rows) return rows.FindById(1) ?? new AlarmRow();
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The own-key alarm could not be read: {ex.Message}", "OwnKeyAlarm.ReadUnsafe()"); }
            return Copy(_memoryRow);
        }

        /// <summary>
        /// Writes the row and puts it on disk (<see cref="SigningRecord.Durable"/>) before it counts as saved, so a crash cannot
        /// leave the silence without the alarm that explains it. A write or flush that fails is logged as an error and the row
        /// is kept in memory, written again at the next save or snapshot.
        /// </summary>
        private static void SaveUnsafe(AlarmRow row)
        {
            _memoryRow = Copy(row);
            try
            {
                if (Rows() is { } rows)
                {
                    rows.Upsert(row);
                    if (!SigningRecord.Durable()) throw new IOException("the config database could not be flushed");
                }
                _unsaved = false;
            }
            catch (Exception ex)
            {
                _unsaved = true;
                ErrorLogUtility.LogError($"OWN-KEY ALARM: the alarm (raised {row.Raised}, acknowledged {row.Acknowledged}, last {row.LastKind} at {row.LastHeight}) could not be written to disk: {ex.Message}. It is held in this process and written again at the next alarm or GetConsensusState; a restart before then loses it, while the signing record's silence stays.", "OwnKeyAlarm.SaveUnsafe()");
            }
        }

        private static AlarmRow Copy(AlarmRow r) => new()
        {
            Id = 1, Raised = r.Raised, Acknowledged = r.Acknowledged, LastKind = r.LastKind, LastHeight = r.LastHeight, LastWhat = r.LastWhat,
            LastSilencedThrough = r.LastSilencedThrough, LastRaisedUtc = r.LastRaisedUtc, AcknowledgedUtc = r.AcknowledgedUtc,
        };

        private static string HashOf(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        /// <summary>Test seam: forgets the texts seen and the in-memory row (the database row goes with its database).</summary>
        internal static void ForgetForTests()
        {
            lock (Mut)
            {
                Seen.Clear();
                _memoryRow = new AlarmRow();
                _unsaved = false;
                try { Rows()?.DeleteAll(); } catch { }
            }
        }
    }
}
