using LiteDB;
using Microsoft.AspNetCore.SignalR;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.P2P
{
    // A hub still hands the caller a JSON block, with the hub protocol's spelling and converters.
    // The byte array is produced here, never supplied as raw text by a caller.
    [JsonConverter(typeof(Body))]
    public sealed class WrittenBlock
    {
        internal readonly byte[] Bytes;
        internal WrittenBlock(Block block, JsonSerializerOptions options) => Bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(block, options);

        public sealed class Body : JsonConverter<WrittenBlock>
        {
            public override WrittenBlock Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                throw new NotSupportedException("A written block is a reply only.");

            public override void Write(Utf8JsonWriter writer, WrittenBlock value, JsonSerializerOptions options) =>
                writer.WriteRawValue(value.Bytes, skipInputValidation: true);
        }
    }

    // Only committed blocks have a store revision. A round, a queued block or a draft can
    // still change in memory, even when the block hash stays the same.
    internal sealed class BlockReplies
    {
        private readonly record struct Question(long Start, long End, JsonSerializerOptions? Hub = null, bool List = false);
        private static readonly ConditionalWeakTable<LiteDatabase, BlockReplies> Stores = new();
        private readonly StoreRoom.CollectionRevision _blocks;
        private readonly Dictionary<Question, Lazy<object?>> _answers = new();
        private readonly Queue<(Question Key, int Size)> _written = new();
        private long _version;
        private long _bytes;
        private const int Capacity = 64 * 1024 * 1024;

        private BlockReplies(StoreRoom.CollectionRevision blocks) => _blocks = blocks;
        internal static void Watch(LiteDatabase db, StoreRoom.CollectionRevision blocks) => Stores.Add(db, new BlockReplies(blocks));

        public static string? ForHttp(long height) => Read(new(height, height), () =>
            BlockchainData.GetBlockByHeight(height) is { } b ? Newtonsoft.Json.JsonConvert.SerializeObject(b) : null);

        public static WrittenBlock? ForHub(long height, JsonSerializerOptions options) => Read(new(height, height, options), () =>
            BlockchainData.GetBlockByHeight(height) is { } b ? new WrittenBlock(b, options) : null);

        public static string? List(long start, long end, Func<string?> build) => Read(new(start, end, List: true), build);

        private static T? Read<T>(Question key, Func<T?> build) where T : class
        {
            var db = DbContext.DB;
            if (!Stores.TryGetValue(db, out var store) || !store._blocks.SameForAll) return build();
            var version = store._blocks.Version;
            if (store._blocks.Pending) return build();
            return (T?)store.Answer(key, version, () => build());
        }

        private object? Answer(Question key, long version, Func<object?> build)
        {
            Lazy<object?>? answer;
            bool first = false;
            lock (_answers)
            {
                if (version > _version)
                {
                    _answers.Clear();
                    _written.Clear();
                    _bytes = 0;
                    _version = version;
                }
                if (version != _version) answer = null;
                else if (!_answers.TryGetValue(key, out answer))
                {
                    first = true;
                    _answers.Add(key, answer = new Lazy<object?>(build));
                }
            }
            if (answer == null) return build();
            if (!first) return answer.Value;

            // The first reader writes the reply outside the lock. Another reader asking
            // for the same thing shares it. Never remember failure or a missing block.
            object? value = null;
            try { return value = answer.Value; }
            finally
            {
                lock (_answers)
                {
                    if (_answers.GetValueOrDefault(key) == answer)
                    {
                        int size = value switch { string s => s.Length * 2, WrittenBlock b => b.Bytes.Length, _ => 0 };
                        if (size <= 0 || size > Capacity || _blocks.Pending || version != _blocks.Version) _answers.Remove(key);
                        else
                        {
                            while (_written.Count >= 256 || _bytes + size > Capacity)
                            {
                                var oldest = _written.Dequeue();
                                _bytes -= oldest.Size;
                                _answers.Remove(oldest.Key);
                            }
                            _bytes += size;
                            _written.Enqueue((key, size));
                        }
                    }
                }
            }
        }
    }
}
