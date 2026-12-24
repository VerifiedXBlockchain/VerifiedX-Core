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
    /// Marks a wallet API answer about a transaction this node sent during the request that no peer took
    /// (TransactionData.RelayOwn), so a client can tell it from one that was relayed without reading the message:
    /// <c>Relayed: false</c>, <c>WaitsInMempool</c> (this node's mempool has it and sends it again: it must not be sent
    /// again), its <c>Hash</c>, and the peers' answers (<c>PeersAccepted</c>, <c>PeersRefused</c>, <c>PeersSilent</c>,
    /// <c>GivenToInbound</c>). An answer that reads as accepted (one that waits in the mempool is answered so) also gets a
    /// <c>Warning</c>. Called by the API filter every wallet
    /// controller carries (Controllers.ActionFilterController); answers that name no such transaction are left as they are.
    /// </summary>
    internal static class NotRelayedAnswer
    {
        /// <summary>The HttpContext item holding when the action started, on TransactionData.NotRelayedClockMs.</summary>
        public const string SinceKey = "NotRelayedAnswer.SinceMs";

        private static readonly JsonSerializerOptions Written = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly JsonSerializerOptions WebNames = new(JsonSerializerDefaults.Web);

        /// <summary>Notes when an action starts: only transactions sent from then on mark its answer.</summary>
        public static void Start(HttpContext http) => http.Items[SinceKey] = TransactionData.NotRelayedClockMs();

        /// <summary>Marks the action's answer when it names a transaction sent during the action that no peer took.</summary>
        public static void Mark(ActionExecutedContext context)
        {
            if (!context.HttpContext.Items.TryGetValue(SinceKey, out var since) || since is not long sinceMs)
                return;
            var notRelayed = TransactionData.NotRelayedSince(sinceMs);
            if (notRelayed.Count == 0)
                return;
            switch (context.Result)
            {
                case ObjectResult { Value: string text } answer:
                    answer.Value = MarkText(text, notRelayed);
                    break;
                case ContentResult { Content: { } content } answer:
                    answer.Content = MarkText(content, notRelayed);
                    break;
                case ObjectResult { Value: { } value } answer:
                    if (MarkObject(value, notRelayed) is { } marked) answer.Value = marked;
                    break;
            }
        }

        /// <summary>
        /// A text answer, marked when it names one of <paramref name="notRelayed"/>. A JSON object gets the fields; a plain
        /// "Transaction ... was not sent: ..." message becomes <c>{ Success: false, Message, Relayed, WaitsInMempool, Hash }</c>;
        /// any other text is left as it is.
        /// </summary>
        public static string MarkText(string text, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed)
        {
            var hit = notRelayed.FirstOrDefault(x => text.Contains(x.Hash, StringComparison.Ordinal));
            if (hit == null)
                return text;
            JsonObject? answer = null;
            if (text.TrimStart().StartsWith('{'))
            {
                try { answer = JsonNode.Parse(text) as JsonObject; }
                catch (JsonException) { answer = null; }
            }
            if (answer == null)
            {
                if (!text.Contains(" was not sent: ", StringComparison.Ordinal))
                    return text;
                answer = new JsonObject { ["Success"] = false, ["Message"] = text };
            }
            AddFields(answer, hit);
            return answer.ToJsonString(Written);
        }

        /// <summary>An object answer (written by the API's JSON formatter, with web names) marked when it names one of
        /// <paramref name="notRelayed"/>; null when it names none.</summary>
        public static JsonObject? MarkObject(object value, IReadOnlyList<TransactionData.NotRelayedNote> notRelayed)
        {
            if (JsonSerializer.SerializeToNode(value, value.GetType(), WebNames) is not JsonObject answer)
                return null;
            var text = answer.ToJsonString(Written);
            var hit = notRelayed.FirstOrDefault(x => text.Contains(x.Hash, StringComparison.Ordinal));
            if (hit == null)
                return null;
            AddFields(answer, hit);
            return answer;
        }

        /// <summary>The warning an accepted answer carries for a transaction no peer took yet.</summary>
        public static string Warning(TransactionData.NotRelayedNote note) =>
            !note.WaitsInMempool ? $"Transaction {note.Hash} was not sent: {TransactionData.NotPooledWords}."
            : note.Answers.EveryAnswerRefused
                ? $"Transaction {note.Hash}: every peer that answered refused it ({note.Answers.Refused} answered that it failed their checks{(note.Answers.Unanswered > 0 ? $", {note.Answers.Unanswered} did not answer" : "")}); it waits in this node's mempool until it expires; do not send it again."
                : $"Transaction {note.Hash} was not yet taken by any peer ({note.Answers.NoneTookReason()}). This node sends it again: do not send it again.";

        private static void AddFields(JsonObject answer, TransactionData.NotRelayedNote hit)
        {
            // An answer written with lower-case names (the browser wallet's) gets lower-case names.
            var lower = answer.ContainsKey("success") || answer.ContainsKey("message") || answer.ContainsKey("hash");
            string Name(string pascal) => lower ? char.ToLowerInvariant(pascal[0]) + pascal[1..] : pascal;

            answer[Name("Relayed")] = false;
            answer[Name("WaitsInMempool")] = hit.WaitsInMempool;
            if (!answer.ContainsKey(Name("Hash")))
                answer[Name("Hash")] = hit.Hash;
            answer[Name("PeersAccepted")] = hit.Answers.Took;
            answer[Name("PeersRefused")] = hit.Answers.Refused;
            answer[Name("PeersSilent")] = hit.Answers.Unanswered;
            answer[Name("GivenToInbound")] = hit.Answers.GivenToInbound;
            if (ReadsAsSuccess(answer))
                answer[Name("Warning")] = Warning(hit);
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
