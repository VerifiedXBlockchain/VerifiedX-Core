using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VerifiedXCore.Models;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// What this node takes from a peer it connected to. The node's own hubs bound what a peer may send them
    /// (MaximumReceiveMessageSize); these are the bounds on the answers and pushes of a hub this node dialled.
    /// </summary>
    public static class PeerReplyLimits
    {
        /// <summary>The largest block this node accepts, as its size checks measure it.</summary>
        public static int MaxBlockBytes => Globals.MaxBlockSizeBytes > 0 ? Globals.MaxBlockSizeBytes : 10_485_760;

        /// <summary>
        /// The largest message taken from a hub this node connected to. A block is the largest thing a peer answers
        /// with, and on the wire a character of it is at most six bytes (the hub protocol writes some characters as
        /// \uXXXX) where the size checks count at least one, so no block that passes them is cut off.
        /// </summary>
        public static long MaxMessageBytes => 6L * MaxBlockBytes;

        /// <summary>
        /// The most transactions a block read from a hub message may list. A transaction is over 200 bytes in a block
        /// however little it carries, so a block listing more is larger than <see cref="MaxBlockBytes"/> and is refused
        /// by size anyway; it is refused here before its transactions are built.
        /// </summary>
        public static int MaxBlockTransactions => MaxBlockBytes / 200;

        /// <summary>
        /// The most objects and lists a block of any height holds. Each takes at least 30 bytes of the block as the size
        /// checks measure it (the least is a certificate entry with an empty witness list: 61 bytes for the two), so no
        /// block that passes them holds more.
        /// </summary>
        public static int MaxBlockContainers => MaxBlockBytes / 30;

        /// <summary>
        /// The most texts, numbers and other values a block of any height holds. Each takes at least 2 bytes of the block
        /// as the size checks measure it (a one-digit number and the comma after it), so no block that passes them holds
        /// more.
        /// </summary>
        public static int MaxBlockValues => MaxBlockBytes / 2;

        /// <summary>
        /// What a message from a hub this node connected to may hold: the objects and lists, and the texts, numbers and
        /// other values, of one block of any height, and the few of the message around it. An entry that is no more than
        /// <c>{}</c> or <c>""</c> is three bytes of a message and an object once built, so a message is held to the counts
        /// before any of it is built. The length of each text is bounded by the message's length alone.
        /// </summary>
        public static JsonShape Replies => new(MaxDepth: 64, MaxItems: int.MaxValue, MaxContainers: MaxBlockContainers + 16, MaxStringBytes: int.MaxValue,
            MaxValues: MaxBlockValues + 16);

        /// <summary>
        /// What a message a peer sends to one of this node's hubs may hold. The largest is a block just produced, which
        /// holds as many objects and lists as one posted to the validator API may (<see cref="BoundedJson.ValidatorApi"/>):
        /// a producer fills its block from 1 MB of pool, a few thousand transactions of two objects each.
        /// </summary>
        public static readonly JsonShape Requests = new(MaxDepth: 64, MaxItems: int.MaxValue, MaxContainers: BoundedJson.ValidatorApi.MaxContainers, MaxStringBytes: int.MaxValue);

        /// <summary>
        /// Why a text another node sent as a block, or as a list of blocks, is not built into one, or null when it may
        /// be. The text is a block as the size checks measure it, where each object and list takes at least 30 bytes
        /// (<see cref="MaxBlockContainers"/>): a block of any height holds no more of them than its text has room for,
        /// and neither does a list of blocks. An entry that is no more than <c>{}</c> is three bytes of the text.
        /// </summary>
        public static string? BlockTextRefusal(string? text) => string.IsNullOrEmpty(text) ? null
            : BoundedJson.Refusal(text, new JsonShape(MaxDepth: 64, MaxItems: int.MaxValue, MaxContainers: text.Length / 30 + 16, MaxStringBytes: int.MaxValue));

        /// <summary>
        /// Refuses a message from the hub that is longer than <see cref="MaxMessageBytes"/> or holds more than
        /// <see cref="Replies"/>; the connection then ends.
        /// </summary>
        public static IHubConnectionBuilder WithBoundedReplies(this IHubConnectionBuilder builder)
        {
            // The connection uses the protocol registered last; this one reads as the JSON protocol does, within the bound.
            builder.Services.AddSingleton<IHubProtocol>(services =>
                new BoundedJsonHubProtocol(new JsonHubProtocol(services.GetRequiredService<IOptions<JsonHubProtocolOptions>>()), () => Replies, () => MaxMessageBytes));
            return builder;
        }

        /// <summary>
        /// Holds a connection to <paramref name="totalBytes"/> of messages and <paramref name="totalMessages"/> messages
        /// (keep-alive pings are counted in bytes only) over its whole life, besides the bounds of
        /// <see cref="WithBoundedReplies"/>. A message past either is refused as it is read, before the connection hands
        /// it on or queues it for a handler, and the connection then ends. Each connection built has a budget of its own.
        /// </summary>
        public static IHubConnectionBuilder WithReplyBudget(this IHubConnectionBuilder builder, long totalBytes, int totalMessages, long? maxMessageBytes = null)
        {
            // Registered after WithBoundedReplies, so this one is used: the same bounds (one message's length lowered to
            // maxMessageBytes when given), and the budget.
            builder.Services.AddSingleton<IHubProtocol>(services =>
                new BoundedJsonHubProtocol(new JsonHubProtocol(services.GetRequiredService<IOptions<JsonHubProtocolOptions>>()), () => Replies,
                    () => maxMessageBytes is long most ? Math.Min(most, MaxMessageBytes) : MaxMessageBytes,
                    new ReplyBudget(totalBytes, totalMessages)));
            return builder;
        }

        /// <summary>What is left of a connection's budget (<see cref="WithReplyBudget"/>). Read by its one receive loop.</summary>
        internal sealed class ReplyBudget
        {
            public long BytesLeft;
            public int MessagesLeft;
            public ReplyBudget(long bytes, int messages) { BytesLeft = bytes; MessagesLeft = messages; }
        }

        /// <summary>
        /// Refuses a message a peer sends to this node's hubs that holds more than <see cref="Requests"/>, before the hub
        /// builds its arguments; the connection then ends. Its length is bounded by the hub (MaximumReceiveMessageSize).
        /// </summary>
        public static ISignalRServerBuilder WithBoundedRequests(this ISignalRServerBuilder builder)
        {
            // The hubs use the protocol registered last under its name; this one reads as the JSON protocol does, within the bound.
            builder.Services.AddSingleton<IHubProtocol>(services =>
                new BoundedJsonHubProtocol(new JsonHubProtocol(services.GetRequiredService<IOptions<JsonHubProtocolOptions>>()), () => Requests, null));
            return builder;
        }

        /// <summary>
        /// The JSON hub protocol, refusing a message whose text is longer than the bound before it is parsed, and one
        /// that holds more than its shape before any of it is built.
        /// </summary>
        internal sealed class BoundedJsonHubProtocol : IHubProtocol
        {
            private const byte RecordSeparator = 0x1e; // ends each message of the JSON hub protocol
            private readonly IHubProtocol _json;
            private readonly Func<JsonShape> _shape;
            private readonly Func<long>? _maxBytes;
            private readonly ReplyBudget? _budget;

            public BoundedJsonHubProtocol(IHubProtocol json, Func<JsonShape> shape, Func<long>? maxBytes, ReplyBudget? budget = null)
            {
                _json = json;
                _shape = shape;
                _maxBytes = maxBytes;
                _budget = budget;
            }

            public string Name => _json.Name;
            public int Version => _json.Version;
            public TransferFormat TransferFormat => _json.TransferFormat;
            public bool IsVersionSupported(int version) => _json.IsVersionSupported(version);
            public void WriteMessage(HubMessage message, IBufferWriter<byte> output) => _json.WriteMessage(message, output);
            public ReadOnlyMemory<byte> GetMessageBytes(HubMessage message) => _json.GetMessageBytes(message);

            public bool TryParseMessage(ref ReadOnlySequence<byte> input, IInvocationBinder binder, out HubMessage message)
            {
                while (true)
                {
                    // More than one message may be waiting; only the first one's own length and text count.
                    var end = input.PositionOf(RecordSeparator);
                    if (_maxBytes?.Invoke() is { } limit && input.Length > limit && (end == null || input.Slice(0, end.Value).Length > limit))
                        throw new InvalidDataException($"A hub message is longer than {limit} bytes.");
                    // What the connection still takes, counted before the message is parsed: what is waiting of it already counts.
                    if (_budget != null && (end == null ? input.Length : input.Slice(0, end.Value).Length + 1) > _budget.BytesLeft)
                        throw new InvalidDataException("A hub message is past the bytes this connection takes.");
                    // A whole message: read once as tokens, building nothing, before the protocol builds what it names.
                    if (end != null && BoundedJson.Refusal(input.Slice(0, end.Value), _shape()) is { } refusal)
                        throw new InvalidDataException($"A hub message is refused: {refusal}.");
                    if (_budget == null)
                        return _json.TryParseMessage(ref input, binder, out message!);
                    var before = input.Length;
                    var parsed = _json.TryParseMessage(ref input, binder, out message!);
                    var consumed = before - input.Length;
                    _budget.BytesLeft -= consumed;
                    if ((parsed ? message is not PingMessage : consumed > 0) && --_budget.MessagesLeft < 0)
                        throw new InvalidDataException("A hub message is past the messages this connection takes.");
                    // A whole message of a kind the protocol ignores was read and dropped, charged above: go on to the next
                    // one waiting, which the connection would otherwise not read until more arrives.
                    if (parsed || consumed == 0)
                        return parsed;
                }
            }
        }

        /// <summary>
        /// Reads a block's transaction list from a hub message, up to <see cref="MaxBlockTransactions"/> entries, and
        /// writes it as the list is written without it.
        /// </summary>
        public sealed class BlockTransactionList : System.Text.Json.Serialization.JsonConverter<IList<Transaction>>
        {
            public override IList<Transaction>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("A block's transactions are a list.");
                var max = MaxBlockTransactions;
                var transactions = new List<Transaction>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (transactions.Count >= max)
                        throw new JsonException($"A block lists at most {max} transactions.");
                    transactions.Add(JsonSerializer.Deserialize<Transaction>(ref reader, options)!);
                }
                return transactions;
            }

            public override void Write(Utf8JsonWriter writer, IList<Transaction> value, JsonSerializerOptions options)
            {
                writer.WriteStartArray();
                foreach (var transaction in value)
                    JsonSerializer.Serialize(writer, transaction, options);
                writer.WriteEndArray();
            }
        }

        /// <summary>
        /// The most electors a membership record read from a hub message may name as replaced: the bound its model names
        /// for the list (<see cref="ListSize.Validators"/>), which an election's ranked electors are within.
        /// </summary>
        public static int MaxReplacedEntries => BoundedJson.ItemsFor(ListSize.Validators);

        /// <summary>
        /// Reads a membership record's replaced electors from a hub message, up to <see cref="MaxReplacedEntries"/>
        /// entries, and writes the list as it is written without it.
        /// </summary>
        public sealed class RecordReplacedList : System.Text.Json.Serialization.JsonConverter<List<string>>
        {
            public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("A record's replaced electors are a list.");
                var max = MaxReplacedEntries;
                var replaced = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (replaced.Count >= max)
                        throw new JsonException($"A record names at most {max} replaced electors.");
                    if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                        throw new JsonException("A record's replaced electors are texts.");
                    replaced.Add(reader.GetString()!);
                }
                return replaced;
            }

            public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
            {
                writer.WriteStartArray();
                foreach (var entry in value)
                    writer.WriteStringValue(entry);
                writer.WriteEndArray();
            }
        }

        /// <summary>
        /// The most membership records a block read from a hub message may carry: the bound its model names for the list
        /// (<see cref="ListSize.Committee"/>). No block that passes validation carries more: MembershipChain.RunRefusal
        /// refuses a run longer than MembershipChain.MaxActivationRunRecords on the block that starts the chain and
        /// MembershipChain.MaxRunRecords on any other, and both are within this.
        /// </summary>
        public static int MaxMembershipRunRecords => BoundedJson.ItemsFor(ListSize.Committee);

        /// <summary>
        /// Reads a block's membership run from a hub message, up to <see cref="MaxMembershipRunRecords"/> entries, and
        /// writes it as the list is written without it.
        /// </summary>
        public sealed class BlockMembershipRun : System.Text.Json.Serialization.JsonConverter<List<CasterMembershipRecord>>
        {
            public override List<CasterMembershipRecord>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("A block's membership run is a list.");
                var max = MaxMembershipRunRecords;
                var run = new List<CasterMembershipRecord>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (run.Count >= max)
                        throw new JsonException($"A block carries at most {max} membership records.");
                    run.Add(JsonSerializer.Deserialize<CasterMembershipRecord>(ref reader, options)!);
                }
                return run;
            }

            public override void Write(Utf8JsonWriter writer, List<CasterMembershipRecord> value, JsonSerializerOptions options)
            {
                writer.WriteStartArray();
                foreach (var record in value)
                    JsonSerializer.Serialize(writer, record, options);
                writer.WriteEndArray();
            }
        }
    }
}
