using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Protocol;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.TransactionsAsWrittenHeight a block's merkle root is over its transactions as they are written, so it has to be the
    /// same wherever the block is kept and however it is sent. Every field of every type of transaction goes through the block store, the
    /// pool, the casters' own store, JSON and the hub here, and has to come back as the leaf has it: a field that no longer does would
    /// leave good blocks that no node can sync.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TransactionsAsStoredTests : MembershipChainTestBase
    {
        private readonly long _priorHeight = Globals.TransactionsAsWrittenHeight;
        private static readonly PropertyInfo[] Fields = typeof(Transaction).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        public TransactionsAsStoredTests()
        {
            Globals.TransactionsAsWrittenHeight = 1;
            SigningRecord.ResetForTests();
            AttestationGuard.ResetForTests();
        }

        public override void Dispose()
        {
            Globals.TransactionsAsWrittenHeight = _priorHeight;
            SigningRecord.ResetForTests();
            AttestationGuard.ResetForTests();
            base.Dispose();
        }

        /// <summary>Every character of the basic plane but the halves of surrogate pairs, in parts a hub takes as one text.</summary>
        private static readonly string[] EveryCharacter = Enumerable.Range(0, 0x10000).Where(c => c is < 0xD800 or > 0xDFFF).Select(c => (char)c).Chunk(8_000).Select(c => new string(c)).ToArray();

        private static readonly string?[] Texts =
        {
            null, "", " ", "x", " x", "x ", "  {\"a\":1}  ", "\t x \r\n", "\n", "{\"when\":\"2026-12-31T10:00:00Z\"}", "2026-12-31T10:00:00Z", "2026-12-31T10:00:00.1234567+02:00", "12/31/2026",
            "/Date(1700000000000)/", "null", "true", "1.10", "\0", "a\0b", "\uFEFFx", "\uFFFD", "é", "e\u0301", "\U0001F600", "\\ud800", "<b>&'+\"\\/", "\u2028\u2029\u0085\u00A0",
        };

        private static readonly decimal[] Amounts = new[]
        {
            "0", "0.0", "0.00", "-0.0", "0.000000000000000000", "1", "1.0", "1.00", "1.10", "100", "100.0", "12.500", "0.000003", "0.0000030", "0.000000000000000001", "1.100000000000000000",
            "123456789.123456789012345678", "0.0000000000000000000000000001", "1.0000000000000000000000000000", "79228162514264337593543950335", "7922816251426433759354395033.5", "-1.50",
        }.Select(s => decimal.Parse(s, CultureInfo.InvariantCulture)).ToArray();

        private static readonly long[] Numbers = { 0, 1, -1, 1_790_390_189, 9_007_199_254_740_993, long.MaxValue, long.MinValue };

        /// <summary>The values a field is taken through.</summary>
        private static IEnumerable<object?> ValuesOf(PropertyInfo field, TransactionType type)
        {
            if (field.Name == nameof(Transaction.Hash)) return new[] { "ab", "AB", new string('c', 64) };
            if (field.PropertyType == typeof(string)) return type == TransactionType.TX ? Texts.Concat(EveryCharacter) : Texts;
            if (field.PropertyType == typeof(decimal)) return Amounts.Cast<object?>();
            if (field.PropertyType == typeof(long)) return Numbers.Cast<object?>();
            if (field.PropertyType == typeof(long?)) return Numbers.Cast<object?>().Prepend(null);
            if (field.PropertyType == typeof(LiteDB.ObjectId)) return new object?[] { null, LiteDB.ObjectId.Empty, new LiteDB.ObjectId("65a1b2c3d4e5f60718293a4b") };
            if (field.PropertyType == typeof(TransactionType)) return new object?[] { type, (TransactionType)47_000 };
            if (field.PropertyType == typeof(TransactionRating?)) return Enum.GetValues<TransactionRating>().Append((TransactionRating)77).Cast<object?>().Prepend(null);
            if (field.PropertyType == typeof(TransactionStatus?)) return Enum.GetValues<TransactionStatus>().Append((TransactionStatus)77).Cast<object?>().Prepend(null);
            throw new InvalidOperationException($"{field.Name} is a new field: say which values it is taken through");
        }

        /// <summary>A transaction of <paramref name="type"/> for each value of each field.</summary>
        private static Transaction[] Every(TransactionType type) => Fields.SelectMany(field => ValuesOf(field, type).Select(value =>
        {
            var tx = new Transaction
            {
                Hash = new string('a', 64), Timestamp = 1_790_000_000, FromAddress = "xFrom", ToAddress = "xTo", Amount = 1.50M, Fee = 0.011M, Nonce = 3, TransactionType = type, Data = "{\"a\":1}", Signature = "sig.pub",
            };
            field.SetValue(tx, value);
            return tx;
        })).ToArray();

        /// <summary>
        /// A field as the leaf has it. None and empty text are one, an amount is its value, and a field a node writes itself says nothing;
        /// everything else is as it was given.
        /// </summary>
        private static object? AsTheLeafHasIt(PropertyInfo field, Transaction tx) => (field.Name, field.GetValue(tx)) switch
        {
            (nameof(Transaction.Id) or nameof(Transaction.Height) or nameof(Transaction.TransactionRating) or nameof(Transaction.TransactionStatus), _) => "written by the node",
            (_, "") => null,
            (_, decimal amount) => LedgerIntegrityRules.CanonicalDecimal(amount) == amount ? amount : throw new InvalidOperationException($"{amount} lost places"),
            var (_, value) => value,
        };

        // ── The ways a block is kept or sent ─────────────────────────────────────────────────────

        private static Block ByTheMapper(Block block)
        {
            var store = DbContext.DB.GetCollection<Block>("rsrv_blocks_as_stored_test");
            store.DeleteAll();
            store.Insert(block);
            return store.FindAll().Single();
        }

        /// <summary>As a node keeps a block it took, and reads it to serve it.</summary>
        private static async Task<Block> ByAddBlock(Block block)
        {
            await BlockchainData.AddBlock(block);
            return BlockchainData.GetBlockByHeight(block.Height)!;
        }

        /// <summary>As a caster keeps the block it signed, read back after a restart.</summary>
        private static Block ByTheCastersStore(Block block)
        {
            AttestationGuard.UseDatabaseStoreForTests();
            Assert.True(AttestationGuard.TryClaim(block));
            AttestationGuard.ForgetMemoryForTests();
            var kept = AttestationGuard.SignedBlockAt(block.Height);
            Assert.NotNull(kept);
            Globals.LastBlock = block; // the next one is a height up
            return kept!;
        }

        private static Block ByThePool(Block block)
        {
            var pool = DbContext.DB_Mempool.GetCollection<Transaction>("rsrv_pool_as_stored_test");
            pool.DeleteAll();
            block.Transactions = block.Transactions.Select(tx => { pool.Insert(tx); return pool.FindById(tx.Id); }).ToList();
            return block;
        }

        private static Block ByJson(Block block, JsonSerializerSettings? settings) =>
            JsonConvert.DeserializeObject<Block>(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(block))), settings)!;

        private sealed class OneBlock : Microsoft.AspNetCore.SignalR.IInvocationBinder
        {
            public Type GetReturnType(string invocationId) => typeof(Block);
            public IReadOnlyList<Type> GetParameterTypes(string methodName) => new[] { typeof(Block) };
            public Type GetStreamItemType(string streamId) => typeof(Block);
        }

        private static byte[] HubBytes(Block block) => new JsonHubProtocol().GetMessageBytes(new InvocationMessage("ReceiveBlock", new object?[] { block })).ToArray();

        /// <summary>As the bytes of a hub message, written and read by the protocol the hubs use.</summary>
        private static Block ByTheHub(Block block)
        {
            var hub = new PeerReplyLimits.BoundedJsonHubProtocol(new JsonHubProtocol(), () => BoundedJson.ValidatorApi, null);
            var bytes = new ReadOnlySequence<byte>(hub.GetMessageBytes(new InvocationMessage("ReceiveBlock", new object?[] { block })).ToArray());
            Assert.True(hub.TryParseMessage(ref bytes, new OneBlock(), out var message));
            return (Block)((InvocationMessage)message).Arguments[0]!;
        }

        [Theory]
        [InlineData("the block store's mapper")]
        [InlineData("AddBlock and the store")]
        [InlineData("the casters' own store")]
        [InlineData("the pool")]
        [InlineData("JSON")]
        [InlineData("JSON as a peer's block is read")]
        [InlineData("the hub")]
        public async Task EveryFieldOfEveryType_ComesBackAsTheLeafHasIt(string way)
        {
            await Start();
            var compared = 0;
            foreach (var type in Enum.GetValues<TransactionType>())
            {
                var block = NextBlock(null, null, Every(type));
                var (root, hash) = (block.MerkleRoot, block.Hash);
                var sent = block.Transactions.Select(tx => (Leaf: Block.TransactionText(tx), Fields: Fields.Select(f => AsTheLeafHasIt(f, tx)).ToArray())).ToList();
                var got = way switch
                {
                    "the block store's mapper" => ByTheMapper(block),
                    "AddBlock and the store" => await ByAddBlock(block),
                    "the casters' own store" => ByTheCastersStore(block),
                    "the pool" => ByThePool(block),
                    "JSON" => ByJson(block, null),
                    "JSON as a peer's block is read" => ByJson(block, JsonSecurityHelper.PeerObjectSettings),
                    _ => ByTheHub(block),
                };
                Assert.Equal(sent.Count, got.Transactions.Count);
                for (var i = 0; i < sent.Count; i++)
                {
                    for (var f = 0; f < Fields.Length; f++, compared++)
                        Assert.True(Equals(sent[i].Fields[f], AsTheLeafHasIt(Fields[f], got.Transactions[i])), $"{type}, {Fields[f].Name}: {sent[i].Fields[f] ?? "none"} came back as {Fields[f].GetValue(got.Transactions[i]) ?? "none"}");
                    Assert.Equal(sent[i].Leaf, Block.TransactionText(got.Transactions[i]));
                }
                Assert.Equal((root, hash), (got.MerkleRoot, got.Hash));
                Assert.True(got.HasItsRoot());
                Assert.Equal(hash, got.GetBlockHash());
            }
            Console.WriteLine($"{way}: {compared} fields compared");
        }

        /// <summary>
        /// Transactions that one leaf stands for are one transaction wherever a block is read, built, judged or stored: the same text and the
        /// same digits in every field, so nothing measured or judged tells two copies of a block apart. For every type, a reward among
        /// them, and every field. A genesis payment keeps its amounts as they were hashed: another spelling is refused there.
        /// </summary>
        [Theory]
        [InlineData("JSON")]
        [InlineData("JSON as a peer's block is read")]
        [InlineData("the hub")]
        [InlineData("a producer's block")]
        [InlineData("judged or applied")]
        [InlineData("AddBlock and the store")]
        public async Task WhatOneLeafStandsFor_IsOneTransaction(string way)
        {
            await Start();
            var (seen, compared) = (0, 0);
            foreach (var type in Enum.GetValues<TransactionType>())
                foreach (var from in type == TransactionType.TX ? new[] { "xFrom", "Coinbase_BlkRwd", "rbx_genesis_transaction" } : new[] { "xFrom" })
                {
                    var transactions = Every(type);
                    foreach (var tx in transactions.Where(tx => tx.FromAddress == "xFrom")) tx.FromAddress = from;
                    var block = NextBlock(null, null, transactions);
                    var leaves = block.Transactions.Select(Block.TransactionText).ToList();
                    var got = way switch
                    {
                        "JSON" => ByJson(block, null),
                        "JSON as a peer's block is read" => ByJson(block, JsonSecurityHelper.PeerObjectSettings),
                        "the hub" => ByTheHub(block),
                        "a producer's block" => new Block { Height = block.Height, Transactions = BlockchainData.GiveOtherInfos(block.Transactions.ToList(), block.Height) },
                        "judged or applied" => Judged(block),
                        _ => await ByAddBlock(block),
                    };
                    var one = new Dictionary<string, string>(StringComparer.Ordinal);
                    for (var i = 0; i < leaves.Count; i++, seen++)
                    {
                        var tx = got.Transactions[i];
                        if (tx.FromAddress == "rbx_genesis_transaction") (tx.Amount, tx.Fee) = (0M, 0M);
                        Assert.False(new[] { tx.FromAddress, tx.ToAddress, tx.Data, tx.Signature }.Contains("")); // none, as the store gives it back
                        tx.Id = null!; // the store's own
                        var form = JsonConvert.SerializeObject(tx) + string.Join(",", new[] { tx.Amount, tx.Fee }.SelectMany(decimal.GetBits));
                        if (one.TryGetValue(leaves[i], out var other)) { compared++; Assert.Equal(other, form); }
                        else one[leaves[i]] = form;
                    }
                }
            Assert.True(compared > 1_000, $"{compared} of {seen}");

            static Block Judged(Block block)
            {
                LedgerIntegrityRules.NormalizeTransactionHeights(block);
                return block;
            }
        }

        /// <summary>
        /// Below the height nothing of a block is set as it is read: the bytes a node keeps and the bytes it sends on are those it was sent, for
        /// every type and every field, a reward with a text for its signature among them. A block whose amounts, texts, ids and ratings are written any
        /// way goes on as it came, twice over.
        /// </summary>
        [Theory]
        [InlineData("the block store's mapper")]
        [InlineData("AddBlock and the store")]
        [InlineData("the casters' own store")]
        [InlineData("JSON")]
        [InlineData("JSON as a peer's block is read")]
        [InlineData("the hub")]
        public async Task BelowTheHeight_ABlockIsKeptAndSentByteForByteAsItCame(string way)
        {
            await Start();
            var compared = 0;
            foreach (var type in Enum.GetValues<TransactionType>())
            {
                Globals.TransactionsAsWrittenHeight = Tip + 2;
                var before = Globals.LastBlock;
                var transactions = Every(type);
                var texts = transactions.Where(tx => new[] { tx.FromAddress, tx.ToAddress, tx.Data, tx.Signature }.All(text => text != "")).ToArray();
                if (way is "the block store's mapper" or "AddBlock and the store") transactions = texts; // that store has always given back none for empty text
                if (way is "JSON" or "JSON as a peer's block is read" or "the hub") // an id's digits have never come back from JSON, so a block that was sent has none
                    foreach (var tx in transactions.Where(tx => tx.Id != null)) tx.Id = LiteDB.ObjectId.Empty;
                var block = NextBlock(null, null, transactions);
                block.Transactions[0].Signature = "COINBASE_TX";
                block.Size = 12_345;
                block.StateRoot = way == "AddBlock and the store" && block.GetStateRoot() is { Length: > 0 } own ? own : null!;
                Assert.True(block.HasItsRoot());
                var (text, bytes) = (JsonConvert.SerializeObject(block), HubBytes(block));
                var stored = InTheStore(DbContext.CreateDbMapper().ToDocument(block));
                for (var time = 0; time < 2; time++)
                {
                    var got = way switch
                    {
                        "the block store's mapper" => ByTheMapper(block),
                        "AddBlock and the store" => await ByAddBlock(block),
                        "the casters' own store" => ByTheCastersStore(block),
                        "JSON" => ByJson(block, null),
                        "JSON as a peer's block is read" => ByJson(block, JsonSecurityHelper.PeerObjectSettings),
                        _ => ByTheHub(block),
                    };
                    if (way == "AddBlock and the store")
                    {
                        Assert.Equal(stored, InTheStore(DbContext.DB.GetCollection(BlockchainData.GetBlocks().Name).FindOne(LiteDB.Query.EQ("Height", block.Height))));
                        BlockchainData.GetBlocks().DeleteMany(b => b.Height == got.Height);
                        Globals.LastBlock = BlockchainData.GetLastBlock() ?? before;
                    }
                    Assert.Equal(text, JsonConvert.SerializeObject(got));
                    if (time > 0 || !way.StartsWith("JSON")) Assert.Equal(bytes, HubBytes(got));
                    else bytes = HubBytes(got); // this JSON has always written a whole amount with one place
                    if (time > 0 || !(way.StartsWith("JSON") || way == "the hub")) // and either writes minus zero as zero
                        for (var i = 0; i < block.Transactions.Count; i++, compared++)
                            Assert.Equal(new[] { block.Transactions[i].Amount, block.Transactions[i].Fee }.SelectMany(decimal.GetBits), new[] { got.Transactions[i].Amount, got.Transactions[i].Fee }.SelectMany(decimal.GetBits));
                    block = got;
                }
            }
            Console.WriteLine($"{way}: {compared} transactions compared");

            static byte[] InTheStore(LiteDB.BsonDocument document) =>
                LiteDB.BsonSerializer.Serialize(new LiteDB.BsonDocument { ["Transactions"] = document["Transactions"] });
        }

        /// <summary>
        /// A block of each kind of transaction, taken by one node, read from its store, sent by its hub, taken by a second node and read
        /// from that one's store: it has the root its producer made at every step.
        /// </summary>
        [Fact]
        public async Task ABlockOfEachKind_KeepsItsRoot_FromOneNodesStoreToTheNexts()
        {
            await Start();
            var (first, start) = (DbContext.DB, Globals.LastBlock);
            using var second = new LiteDB.LiteDatabase(Path.Combine(Globals.CustomPath, "second-node.db"), DbContext.CreateDbMapper());
            var tips = (First: start, Second: start);
            try
            {
                foreach (var type in Enum.GetValues<TransactionType>())
                {
                    Globals.LastBlock = tips.First;
                    var tx = new Transaction
                    {
                        Timestamp = 1_790_000_000, FromAddress = Minter.Address, ToAddress = Signers[0].Address, Amount = 1.50M, Fee = 0.0110M, Nonce = 3, TransactionType = type,
                        Data = " {\"Function\":\"é\u0301 \U0001F600\",\"When\":\"2026-12-31T10:00:00.0Z\",\"Amount\":1.10} ", UnlockTime = (int)type % 2 == 0 ? null : 0,
                        Id = LiteDB.ObjectId.NewObjectId(), TransactionRating = TransactionRating.B, TransactionStatus = TransactionStatus.Pending,
                    };
                    if (VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(type)) tx.BuildPrivate(Tip + 1); else tx.Build();
                    tx.Signature = VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(type)
                        ? VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.SignatureSentinel : SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
                    var made = NextBlock(null, null, tx);
                    var (root, hash) = (made.MerkleRoot, made.Hash);
                    void Same(Block at, string step)
                    {
                        Assert.True(root == at.MerkleRootOf() && at.HasItsRoot() && hash == at.GetBlockHash(), $"{type}: another root {step}");
                        Assert.Equal(0.0110M, at.Transactions[1].Fee);
                    }

                    var kept = await ByAddBlock(ByTheHub(made));
                    Same(kept, "in the first store");
                    tips.First = Globals.LastBlock;
                    var sent = ByTheHub(kept);
                    Same(sent, "sent by the hub");
                    (DbContext.DB, Globals.LastBlock) = (second, tips.Second);
                    var again = await ByAddBlock(sent);
                    tips.Second = Globals.LastBlock;
                    Same(again, "in the second store");
                    Same(ByJson(again, JsonSecurityHelper.PeerObjectSettings), "as JSON from the second node");
                    DbContext.DB = first;
                }
            }
            finally { DbContext.DB = first; }
        }
    }
}
