using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using VerifiedXCore.Data;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Marks a wallet API answer about a transaction this request sent that no peer took (TransactionData.RelayOwn), so a
    /// client can tell it from one that was relayed without reading the message: <c>Relayed: false</c>,
    /// <c>RelayStatus</c> (Refused, Unknown, HeldHere or NotSent: TransactionData.NotRelayedNote.Status),
    /// <c>WaitsInMempool</c> (this node's mempool has it and sends it again: it must not be sent again), its <c>Hash</c>,
    /// and the peers' answers (<c>PeersAccepted</c>, <c>PeersRefused</c>, <c>PeersSilent</c>, <c>PushedToInbound</c>). An
    /// answer that reads as accepted (one that waits in the mempool is answered so) also gets a <c>Warning</c>, and its
    /// message says the same: the sentence that says it was sent gives way to the warning. So does a plain-text answer. Every
    /// marked answer also carries the headers <c>X-VFX-Relayed</c>, <c>X-VFX-Relay-Status</c>, <c>X-VFX-Waits-In-Mempool</c>
    /// and <c>X-VFX-Tx-Hash</c>.
    /// <para>
    /// What is marked is scoped to the request that sent it: the API filter every wallet controller carries
    /// (Controllers.ActionFilterController) opens a scope when the action starts, RelayOwn notes into the scope it runs in,
    /// and only those notes mark the answer, so a request that overlaps another's send is left as it is.
    /// </para>
    /// </summary>
    internal static class NotRelayedAnswer
    {
        /// <summary>The HttpContext item holding the request's notes.</summary>
        public const string ScopeKey = "NotRelayedAnswer.Scope";

        private static readonly AsyncLocal<List<TransactionData.NotRelayedNote>?> Current = new();
        private static readonly JsonSerializerOptions Written = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly JsonSerializerOptions WebNames = new(JsonSerializerDefaults.Web);

        /// <summary>Opens the request's scope as its action starts (the code the action runs, awaited or not, notes into it).</summary>
        public static void Start(HttpContext http) => http.Items[ScopeKey] = Current.Value = new List<TransactionData.NotRelayedNote>();

        /// <summary>A scope for code a wallet filter does not wrap (the validator host's routes, the console): notes made
        /// in what it runs, read with <see cref="Notes"/>.</summary>
        public static List<TransactionData.NotRelayedNote> BeginScope() => Current.Value = new List<TransactionData.NotRelayedNote>();

        /// <summary>The current scope's notes so far (empty outside a scope).</summary>
        public static List<TransactionData.NotRelayedNote> Notes(List<TransactionData.NotRelayedNote> scope)
        {
            lock (scope) return scope.ToList();
        }

        /// <summary>Notes a transaction no peer took into the scope the code runs in, if any (TransactionData.RelayOwn).</summary>
        internal static void Note(TransactionData.NotRelayedNote note)
        {
            if (Current.Value is not { } scope) return;
            lock (scope) scope.Add(note);
        }

        /// <summary>Marks the action's answer when the action sent a transaction no peer took.</summary>
        public static void Mark(ActionExecutedContext context)
        {
            if (!context.HttpContext.Items.TryGetValue(ScopeKey, out var held) || held is not List<TransactionData.NotRelayedNote> scope)
                return;
            var notRelayed = Notes(scope);
            if (notRelayed.Count == 0)
                return;
            TransactionData.NotRelayedNote? marked = null;
            switch (context.Result)
            {
                case ObjectResult { Value: string text } answer:
                    (answer.Value, marked) = MarkTextFor(text, notRelayed);
                    break;
                case ContentResult { Content: { } content } answer:
                    (answer.Content, marked) = MarkTextFor(content, notRelayed);
                    break;
                case ObjectResult { Value: { } value } answer:
                    if (MarkObject(value, notRelayed) is { } done) (answer.Value, marked) = (done.Answer, done.Note);
                    break;
            }
            // Headers for the note the answer is about (a plain-text answer, a bare hash say, is matched as text is); none
            // when the answer is about none of the request's notes.
            if (marked is not { } note)
                return;
            var headers = context.HttpContext.Response.Headers;
            headers["X-VFX-Relayed"] = "false";
            headers["X-VFX-Relay-Status"] = note.Status;
            headers["X-VFX-Waits-In-Mempool"] = note.WaitsInMempool ? "true" : "false";
            headers["X-VFX-Tx-Hash"] = note.Hash;
        }

        /// <summary>
        /// The note an answer is about: the one whose hash it names. An answer that names none of them is about one only when
        /// it names no transaction hash at all and the request noted just one; else (it names another transaction, say one a
        /// peer took) it is not marked.
        /// </summary>
        private static TransactionData.NotRelayedNote? Pick(string text, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed) =>
            notRelayed.FirstOrDefault(x => text.Contains(x.Hash, StringComparison.Ordinal))
            ?? (notRelayed.Count == 1 && !NamesAHash.IsMatch(text) ? notRelayed[0] : null);

        private static readonly System.Text.RegularExpressions.Regex NamesAHash = new("[0-9a-fA-F]{64}", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// A text answer of a request that sent <paramref name="notRelayed"/>, marked. A JSON object gets the fields; a plain
        /// "Transaction ... was not sent: ..." message becomes <c>{ Success: false, Message, Relayed, WaitsInMempool, Hash }</c>;
        /// a bare hash becomes the warning, which names it, and any other text is followed by it. A list is left as it is
        /// (the headers say it).
        /// </summary>
        public static string MarkText(string text, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed) =>
            notRelayed.Count == 0 ? text : MarkTextFor(text, notRelayed).Text;

        private static (string Text, TransactionData.NotRelayedNote? Note) MarkTextFor(string text, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed)
        {
            if (Pick(text, notRelayed) is not { } hit)
                return (text, null);
            JsonObject? answer = null;
            if (text.TrimStart().StartsWith('{'))
            {
                try { answer = JsonNode.Parse(text) as JsonObject; }
                catch (JsonException) { answer = null; }
            }
            if (answer == null)
            {
                if (text.TrimStart().StartsWith('['))
                    return (text, hit);
                if (!text.Contains(" was not sent: ", StringComparison.Ordinal))
                {
                    var warning = Warning(hit);
                    return (text.Contains(warning, StringComparison.Ordinal) ? text : string.IsNullOrWhiteSpace(text) || IsBareHash(text) ? warning : $"{text.TrimEnd().TrimEnd('.')}. {warning}", hit);
                }
                answer = new JsonObject { ["Success"] = false, ["Message"] = text };
            }
            AddFields(answer, hit);
            MarkParts(answer, notRelayed);
            return (answer.ToJsonString(Written), hit);
        }

        /// <summary>An object answer (written by the API's JSON formatter, with web names) of a request that sent
        /// <paramref name="notRelayed"/>, marked; null when it is not a JSON object.</summary>
        public static (JsonObject Answer, TransactionData.NotRelayedNote Note)? MarkObject(object value, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed)
        {
            if (JsonSerializer.SerializeToNode(value, value.GetType(), WebNames) is not JsonObject answer)
                return null;
            if (Pick(answer.ToJsonString(Written), notRelayed) is not { } hit)
                return null;
            AddFields(answer, hit);
            MarkParts(answer, notRelayed);
            return (answer, hit);
        }

        /// <summary>The warning an accepted answer carries for a transaction no peer took yet.</summary>
        public static string Warning(TransactionData.NotRelayedNote note) =>
            note.LeftTheMempool ? $"Transaction {note.Hash} was not taken by any peer it was relayed to ({note.Answers.NoneTookReason()}). {TransactionData.LeftTheMempoolWords}."
            : !note.WaitsInMempool ? $"Transaction {note.Hash} was not sent: {note.WhyNotPooled ?? TransactionData.NotPooledWords}."
            : note.Answers.EveryAnswerRefused
                ? $"Transaction {note.Hash}: every peer that answered refused it ({note.Answers.Refused} answered TFVP, which a peer also answers when it is too busy to judge it{(note.Answers.Unanswered > 0 ? $"; {note.Answers.Unanswered} did not answer" : "")}); it waits in this node's mempool until it expires, from which this node sends it to its peers again while it keeps it there; do not send it again."
                : $"Transaction {note.Hash} was not yet taken by any peer ({note.Answers.NoneTookReason()}). This node's mempool keeps it and this node sends it to its peers again while it does: do not send it again.";

        /// <summary>What a plain text says of the transaction <paramref name="hash"/>, which was made: <paramref name="sent"/>, or the
        /// warning while no peer has taken it. For the answers that have no fields, and the console.</summary>
        public static string Or(string hash, string sent) => TransactionData.NotRelayedNoteFor(hash) is { } note ? Warning(note) : sent;

        /// <summary>The parts of an answer about several sends (a withdrawal's share of each vault): each is marked for the transaction it names
        /// itself, whatever became of the others.</summary>
        private static void MarkParts(JsonObject answer, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed)
        {
            foreach (var part in answer.Select(x => x.Value).OfType<JsonArray>().SelectMany(x => x).OfType<JsonObject>().ToList())
                if (notRelayed.FirstOrDefault(x => part.Any(f => f.Value is JsonValue v && v.TryGetValue<string>(out var said) && said == x.Hash)) is { } its)
                    AddFields(part, its);
        }

        private static void AddFields(JsonObject answer, TransactionData.NotRelayedNote hit)
        {
            // An answer written with lower-case names (the browser wallet's) gets lower-case names.
            var lower = answer.ContainsKey("success") || answer.ContainsKey("message") || answer.ContainsKey("hash");
            string Name(string pascal) => lower ? char.ToLowerInvariant(pascal[0]) + pascal[1..] : pascal;

            answer[Name("Relayed")] = false;
            answer[Name("RelayStatus")] = hit.Status;
            answer[Name("WaitsInMempool")] = hit.WaitsInMempool;
            if (answer[Name("Hash")] is null)
                answer[Name("Hash")] = hit.Hash;
            answer[Name("PeersAccepted")] = hit.Answers.Took;
            answer[Name("PeersRefused")] = hit.Answers.Refused;
            answer[Name("PeersSilent")] = hit.Answers.Unanswered;
            answer[Name("PushedToInbound")] = hit.Answers.PushedToInbound;
            answer[Name("PeersNotAsked")] = hit.Answers.NotAsked;
            if (ReadsAsFailure(answer))
                return;
            var warning = Warning(hit);
            answer[Name("Warning")] = warning;
            if (!ReadsAsSuccess(answer))
                return; // a transaction or a record answered as it is: its own fields are left alone
            foreach (var name in new[] { "Message", "message" })
                if (answer[name] is JsonValue message && message.TryGetValue<string>(out var said))
                    answer[name] = InsteadOfSent(said, warning);
        }

        /// <summary>An accepted answer's message with its first sentence, which says the transaction was sent, replaced by the
        /// warning; the sentences after it say what comes next and are kept. One that says it already, or holds only the hash,
        /// is left as it is.</summary>
        private static string InsteadOfSent(string message, string warning)
        {
            if (message.Contains(warning, StringComparison.Ordinal) || IsBareHash(message)) return message;
            var end = message.IndexOf(". ", StringComparison.Ordinal);
            return end < 0 ? warning : $"{warning} {message[(end + 2)..]}";
        }

        private static bool IsBareHash(string text) => text.Trim() is { Length: 64 } hash && NamesAHash.IsMatch(hash);

        private static bool ReadsAsFailure(JsonObject answer)
        {
            foreach (var name in new[] { "Success", "success" })
                if (answer[name] is JsonValue flag && flag.TryGetValue<bool>(out var ok) && !ok)
                    return true;
            foreach (var name in new[] { "Result", "result" })
                if (answer[name] is JsonValue result && result.TryGetValue<string>(out var said) && said.StartsWith("Fail", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static bool ReadsAsSuccess(JsonObject answer)
        {
            foreach (var name in new[] { "Success", "success" })
                if (answer[name] is JsonValue flag && flag.TryGetValue<bool>(out var ok) && ok)
                    return true;
            foreach (var name in new[] { "Result", "result" })
                if (answer[name] is JsonValue result && result.TryGetValue<string>(out var said) && said == "Success")
                    return true;
            return false;
        }
    }
}
