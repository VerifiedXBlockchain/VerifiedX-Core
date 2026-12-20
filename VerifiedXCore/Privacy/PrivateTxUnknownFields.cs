using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Privacy
{
    /// <summary>
    /// Log-only and node-local: the members of a private transaction's Data that its payload does not define, for a
    /// transaction that passed every check (TransactionValidatorService.VerifyTX), so a refused one takes no line. The payload
    /// reader (<see cref="PrivateTxPayloadCodec.TryDecode"/>) ignores them, while other readers of Data may give them meaning.
    /// The defined members are those the reader binds: the properties of <see cref="PrivateTxPayload"/> and, inside "outs",
    /// of <see cref="PrivateShieldedOutput"/>, matched in any case as the reader matches them. A transaction is logged once
    /// per hash, with its type and the names of the members, never their values, and at most
    /// <see cref="MaxLinesPerMinute"/> lines a minute. Nothing is refused.
    /// </summary>
    public static class PrivateTxUnknownFields
    {
        internal const int MaxLinesPerMinute = 10;
        internal const int MaxHashesRemembered = 10_000;
        internal const int MaxNamesPerLine = 8;
        internal const int MaxNameLength = 40;

        /// <summary>Where the lines go; replaced by tests.</summary>
        internal static Action<string> Sink = line => LogUtility.Log(line, "PrivateTxUnknownFields");

        /// <summary>The clock the rate limit reads, in seconds; replaced by tests.</summary>
        internal static Func<long> Now = () => TimeUtil.GetTime();

        private static readonly HashSet<string> PayloadMembers = MembersOf(typeof(PrivateTxPayload));
        private static readonly HashSet<string> OutputMembers = MembersOf(typeof(PrivateShieldedOutput));
        private static readonly object Gate = new();
        private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);
        private static long? _windowStart;
        private static int _linesInWindow;

        private static HashSet<string> MembersOf(Type type) =>
            ((JsonObjectContract)JsonSerializer.CreateDefault().ContractResolver.ResolveContract(type)).Properties
                .Where(p => !p.Ignored && p.Writable && p.PropertyName != null)
                .Select(p => p.PropertyName!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Notes <paramref name="tx"/>'s undefined members, if it is a private transaction with any. Never throws.</summary>
        public static void Note(Transaction tx)
        {
            try
            {
                if (tx == null || !PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType) || string.IsNullOrEmpty(tx.Data))
                    return;
                var key = tx.Hash ?? "";
                if (key.Length > 128) key = key.Substring(0, 128);
                lock (Gate)
                {
                    if (Seen.Contains(key)) return;
                    var now = Now();
                    if (_windowStart is not { } start || now - start >= 60) { _windowStart = now; _linesInWindow = 0; }
                    // Out of lines for this minute: not read now, so it can still be logged later.
                    if (_linesInWindow >= MaxLinesPerMinute) return;
                }

                var unknown = UnknownMembers(tx.Data);
                lock (Gate)
                {
                    // Remembered only once it is settled: logged here, or found to carry nothing undefined. One that finds the
                    // minute's lines taken meanwhile is not remembered, so it can still be logged later.
                    if (Seen.Contains(key)) return;
                    if (unknown.Count > 0 && _linesInWindow >= MaxLinesPerMinute) return;
                    if (Seen.Count >= MaxHashesRemembered) Seen.Clear();
                    Seen.Add(key);
                    if (unknown.Count == 0) return;
                    _linesInWindow++;
                }
                var shown = string.Join(", ", unknown.Take(MaxNamesPerLine).Select(n => Printable(n)));
                var more = unknown.Count > MaxNamesPerLine ? $" and {unknown.Count - MaxNamesPerLine} more" : "";
                Sink($"Private transaction {Printable(key, 128)} ({tx.TransactionType}) carries fields its payload does not define: {shown}{more}.");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Reading a private transaction's undefined fields failed: {ex.GetType().Name}", "PrivateTxUnknownFields.Note()");
            }
        }

        /// <summary>The member names of <paramref name="data"/> its payload does not define ("outs[].name" inside an output), in order.</summary>
        internal static List<string> UnknownMembers(string? data)
        {
            var names = new List<string>();
            var json = PrivateTxPayloadCodec.JsonTextOf(data);
            if (json == null) return names;
            JObject root;
            try { root = ConsensusData.ParseObjectNoDates(json); }
            catch (Exception ex) when (ex is JsonException or ArgumentException) { return names; }
            foreach (var member in root.Properties())
            {
                if (!PayloadMembers.Contains(member.Name))
                {
                    names.Add(member.Name);
                    continue;
                }
                if (!string.Equals(member.Name, "outs", StringComparison.OrdinalIgnoreCase) || member.Value is not JArray outs)
                    continue;
                foreach (var output in outs.OfType<JObject>())
                    foreach (var inner in output.Properties())
                        if (!OutputMembers.Contains(inner.Name) && !names.Contains("outs[]." + inner.Name))
                            names.Add("outs[]." + inner.Name);
            }
            return names;
        }

        /// <summary>A name as logged: at most <see cref="MaxNameLength"/> characters (a hash 128), anything outside printable ASCII shown as '?'.</summary>
        private static string Printable(string name) => Printable(name, MaxNameLength);

        private static string Printable(string name, int max)
        {
            var cut = name.Length > max ? name.Substring(0, max) + "..." : name;
            return new string(cut.Select(c => c >= 0x20 && c <= 0x7E ? c : '?').ToArray());
        }

        /// <summary>Forgets the hashes seen and the minute's count (tests).</summary>
        internal static void ResetForTests()
        {
            lock (Gate) { Seen.Clear(); _windowStart = null; _linesInWindow = 0; }
        }
    }
}
