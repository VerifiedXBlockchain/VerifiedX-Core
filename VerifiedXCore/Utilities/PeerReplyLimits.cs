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

        /// <summary>Refuses a message from the hub that is longer than <see cref="MaxMessageBytes"/>; the connection then ends.</summary>
        public static IHubConnectionBuilder WithBoundedReplies(this IHubConnectionBuilder builder)
        {
            // The connection uses the protocol registered last; this one reads as the JSON protocol does, within the bound.
            builder.Services.AddSingleton<IHubProtocol>(services =>
                new BoundedJsonHubProtocol(new JsonHubProtocol(services.GetRequiredService<IOptions<JsonHubProtocolOptions>>())));
            return builder;
        }

        /// <summary>The JSON hub protocol, refusing a message whose text is longer than the bound before it is parsed.</summary>
        internal sealed class BoundedJsonHubProtocol : IHubProtocol
        {
            private const byte RecordSeparator = 0x1e; // ends each message of the JSON hub protocol
            private readonly IHubProtocol _json;

            public BoundedJsonHubProtocol(IHubProtocol json) => _json = json;

            public string Name => _json.Name;
            public int Version => _json.Version;
            public TransferFormat TransferFormat => _json.TransferFormat;
            public bool IsVersionSupported(int version) => _json.IsVersionSupported(version);
            public void WriteMessage(HubMessage message, IBufferWriter<byte> output) => _json.WriteMessage(message, output);
            public ReadOnlyMemory<byte> GetMessageBytes(HubMessage message) => _json.GetMessageBytes(message);

            public bool TryParseMessage(ref ReadOnlySequence<byte> input, IInvocationBinder binder, out HubMessage message)
            {
                var limit = MaxMessageBytes;
                if (input.Length > limit)
                {
                    // More than one message may be waiting; only the first one's own length counts.
                    var end = input.PositionOf(RecordSeparator);
                    if (end == null || input.Slice(0, end.Value).Length > limit)
                        throw new InvalidDataException($"A hub message is longer than {limit} bytes.");
                }
                return _json.TryParseMessage(ref input, binder, out message!);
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
    }
}
