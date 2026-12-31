using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.TransactionsAsWrittenHeight a block commits to its transactions as they are written: a leaf of its merkle tree is the
    /// hash of the whole transaction, its signature with it (Block.TransactionText). Below the height a block keeps its root and its hash.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TransactionsAsWrittenTests : MembershipChainTestBase
    {
        private readonly long[] _prior = { Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.VrfMixHeight, Globals.MembershipChainHeight };

        public override void Dispose()
        {
            (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.VrfMixHeight) = (_prior[0], _prior[1], _prior[2]);
            base.Dispose();
        }

        private static List<Transaction> Fixed() => new()
        {
            new() { Hash = new string('1', 64), Timestamp = 1_700_000_000, FromAddress = "Coinbase_BlkRwd", ToAddress = "xV", Amount = 0.0M, Fee = 0.0M, TransactionType = TransactionType.TX },
            new()
            {
                Hash = new string('2', 64), Timestamp = 1_700_000_001, FromAddress = "xA", ToAddress = "xB", Amount = 12.50M, Fee = 0.0110M, Nonce = 13, TransactionType = (TransactionType)26,
                Data = " é\U0001F600\r\n", UnlockTime = 0, Signature = "s.p ", Height = 77, TransactionRating = TransactionRating.C, TransactionStatus = TransactionStatus.Pending,
            },
            new()
            {
                Hash = new string('3', 64), Timestamp = 1_700_000_002, FromAddress = "xC", ToAddress = "xD", Amount = 7M, Fee = 0.000000000000000001M, Nonce = -1, TransactionType = (TransactionType)3,
                Data = "", UnlockTime = -5, Signature = "s2.p2",
            },
        };

        /// <summary>
        /// Fixed transactions with their text, their roots and the hash of a block with them written out, computed apart from the code: a
        /// change to the tag, a field's order or how one is written changes every root from the height, and this fails. Below the
        /// height the roots and both forms of the hash are those a chain already has.
        /// </summary>
        [Fact]
        public void TheRootAndTheHash_OfFixedTransactions_AreTheOnesWrittenHere_OnBothSidesOfTheHeight()
        {
            var transactions = Fixed();
            var one = new string('1', 64);
            Assert.Equal("VFXBLOCKTX1;64:" + one + ";10:1700000000;15:Coinbase_BlkRwd;2:xV;3:0.0;3:0.0;1:0;1:0;-;-;-;", Block.TransactionText(transactions[0]));
            Assert.Equal("VFXBLOCKTX1;64:" + new string('2', 64) + ";10:1700000001;2:xA;2:xB;4:12.5;5:0.011;2:13;2:26;6: é\U0001F600\r\n;1:0;4:s.p ;", Block.TransactionText(transactions[1]));

            Globals.TransactionsAsWrittenHeight = 1_000;
            var before = new[] { one, "1140b574afee3cb89a4db3dc8037acfa856f5112e68a954e3ca0a908082c98ba", "cacd895c5e82f37a37b6f4923c214ca6089e5f7b075b9fca7e11e782a0f3f5e6" };
            var from = new[] { "337ae4e9392e0bee1b65ac042fd1dfec88a254e48a9704084d4dbe2e1bc3464d", "44225e88fed003ad0c0bfc7d9c1149840e93eaecfcf8942e3a3a5232ee39b355", "8ac6c5c75037ac9a5144ade5c28a20d11e68417f30c76211a5787db7cfebd632" };
            for (var count = 1; count <= 3; count++)
            {
                Assert.Equal(before[count - 1], Block.MerkleRootOf(999, transactions.Take(count)));
                Assert.Equal(from[count - 1], Block.MerkleRootOf(1_000, transactions.Take(count)));
            }

            // The rest of the header is as it was, and a header alone (no transactions at hand) still has its hash.
            var header = new Block
            {
                Height = 1_000, Version = 5, PrevHash = "ab", MerkleRoot = before[2], Timestamp = 1_700_000_000, NumOfTx = 3, Validator = "xV", TotalValidators = 3, ValidatorAnswer = "ans",
                ChainRefId = "c|d", Transactions = null!,
            };
            (Globals.VrfMixHeight, Globals.MembershipChainHeight, Globals.BlockHashV2Height) = (long.MaxValue, long.MaxValue, long.MaxValue);
            Assert.Equal("549e63503ce86a9afdabae1f0822e6316661a4300c08f5a4a9d46f5457582757", header.GetBlockHash());
            Globals.BlockHashV2Height = 0;
            Assert.Equal("a0e963228323215202975069be82d3b78f5e27c376de7077d7e0330af238e66e", header.GetBlockHash());
            header.MerkleRoot = from[2];
            Assert.Equal("5c5b4ae0ab7d3b3cfc46856ff4bfd0c2a37e13ec3c363bbda87ce9cf23dee875", header.GetBlockHash());
        }

        /// <summary>
        /// Every field of a transaction is in the leaf, or is one a node writes itself and is set to its plain value before the block is
        /// judged. A new field fails here until it is one or the other.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryFieldOfATransaction_IsInTheLeaf_OrIsSetByTheNode()
        {
            Globals.TransactionsAsWrittenHeight = 1_000;
            var setByTheNode = new List<string>();
            foreach (var field in typeof(Transaction).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Transaction With(object? value)
                {
                    var tx = Fixed()[1];
                    field.SetValue(tx, value);
                    return tx;
                }
                var type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
                var (a, b) = type == typeof(string) ? ("aa", "ab") : type == typeof(long) ? (5L, 6L) : type == typeof(decimal) ? (5.1M, 5.2M)
                    : type.IsEnum ? (Enum.ToObject(type, 1), Enum.ToObject(type, 2))
                    : type == typeof(LiteDB.ObjectId) ? ((object, object))(LiteDB.ObjectId.NewObjectId(), LiteDB.ObjectId.NewObjectId())
                    : throw new InvalidOperationException($"{field.Name} is a new field of another type: say how two of its values differ");
                string Root(Transaction tx) => Block.MerkleRootOf(1_000, new[] { Fixed()[0], tx })!;
                Assert.Equal(Root(With(a)), Root(With(a)));
                if (Root(With(a)) != Root(With(b))) continue;

                setByTheNode.Add(field.Name);
                var (one, other) = (With(a), With(b));
                Block.SetFieldsOutsideTheRoot(1_000, one);
                Block.SetFieldsOutsideTheRoot(1_000, other);
                Assert.True(Equals(field.GetValue(one), field.GetValue(other)), $"{field.Name} is neither in the leaf nor set by the node");
            }
            Assert.Equal(new[] { "Height", "Id", "TransactionRating", "TransactionStatus" }, setByTheNode.OrderBy(n => n, StringComparer.Ordinal));

            // No unlock time and one of 0 are two transactions; no data and empty data are one, as the store has them.
            Transaction Edited(Action<Transaction> edit) { var tx = Fixed()[1]; edit(tx); return tx; }
            Assert.NotEqual(Block.TransactionText(Edited(t => t.UnlockTime = null)), Block.TransactionText(Edited(t => t.UnlockTime = 0)));
            Assert.Equal(Block.TransactionText(Edited(t => t.Data = null!)), Block.TransactionText(Edited(t => t.Data = "")));
            // Nobody signs a reward: what that field holds is no part of the block, and none is stored.
            var reward = Fixed()[0];
            reward.Signature = "text";
            Assert.Equal(Block.TransactionText(Fixed()[0]), Block.TransactionText(reward));
            new Block { Height = 1_000, Transactions = new List<Transaction> { reward } }.SetTextsOutsideTheHash();
            Assert.Null(reward.Signature);
        }

        /// <summary>
        /// An amount and a fee have one spelling for each value in a leaf, with every place the value has: 28 of them, and no sign on a
        /// zero. Two values have two spellings, however close they are.
        /// </summary>
        [Fact]
        public void AnAmountHasOneSpellingForEachValue_AndKeepsAllItsPlaces()
        {
            static string Written(decimal amount, bool fee)
            {
                var tx = Fixed()[1];
                if (fee) tx.Fee = amount; else tx.Amount = amount;
                var fields = Block.TransactionText(tx).Split(';');
                return fields[fee ? 6 : 5].Split(':')[1];
            }
            foreach (var fee in new[] { false, true })
            {
                foreach (var zero in new[] { 0M, 0.0M, 0.00M, -0.0M, new decimal(0, 0, 0, true, 28), decimal.Negate(0M) })
                    Assert.Equal("0.0", Written(zero, fee));
                Assert.Equal("1.0", Written(1M, fee));
                Assert.Equal("1.0", Written(1.0000000000000000000000000000M, fee));
                Assert.Equal("100.0", Written(100.0M, fee));
                Assert.Equal("0.0000000000000000000000000001", Written(new decimal(1, 0, 0, false, 28), fee));
                Assert.Equal("1.0000000000000000000000000001", Written(1.0000000000000000000000000001M, fee));
                Assert.Equal("7.9228162514264337593543950335", Written(7.9228162514264337593543950335M, fee));
                Assert.Equal("79228162514264337593543950335", Written(decimal.MaxValue, fee)); // no room for a place: no other spelling either
                Assert.Equal("-1.5", Written(-1.50M, fee));
            }

            var random = new Random(7);
            for (var i = 0; i < 100_000; i++)
            {
                var value = new decimal(random.Next(), i % 3 == 0 ? 0 : random.Next(), i % 2 == 0 ? 0 : random.Next(), random.Next(2) == 0, (byte)random.Next(29));
                var text = Written(value, false);
                Assert.Equal(value, decimal.Parse(text, CultureInfo.InvariantCulture)); // nothing rounded
                var places = decimal.GetBits(value)[3] >> 16 & 0xFF;
                if (places < 28 && Math.Abs(value) < 1_000_000_000_000_000M)
                    Assert.Equal(text, Written(value * 1.0M, false));                     // one spelling
                var next = value + new decimal(1, 0, 0, false, (byte)places);
                if (next != value) Assert.NotEqual(text, Written(next, false));
            }
        }

        private Transaction Payment(long nonce, string? data = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Producer.Address, TransactionType = TransactionType.TX, Amount = 1.0M, Fee = 0.011M, Nonce = nonce, Data = data!,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        /// <summary>
        /// A chain goes over the height: each block has the root of its own side, one with the other side's is not taken there, and
        /// the good block is taken after it. Read back, every block has its root.
        /// </summary>
        [Fact]
        public async Task AChainGoesOverTheHeight_AndEachBlockHasTheRootOfItsOwnSide()
        {
            await Start();
            var first = Tip + 1;
            Globals.TransactionsAsWrittenHeight = first + 2;
            for (var i = 0; i < 4; i++)
            {
                var good = NextBlock(null, null, Payment(i));
                var other = NextBlock(null, null, Payment(i));
                other.MerkleRoot = Block.MerkleRootOf(i < 2 ? first + 2 : first + 1, other.Transactions);
                Assert.NotEqual(other.MerkleRootOf(), other.MerkleRoot);
                other.Hash = other.GetBlockHash();
                other.ValidatorSignature = SignatureService.CreateSignature(other.Hash, Producer.Key, Producer.Pub);

                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(other), false));
                Assert.False(await BlockValidatorService.ValidateBlockForTask(Relayed(other), false));
                Assert.Equal(first + i - 1, Tip);
                Assert.True(await BlockValidatorService.ValidateBlockForTask(Relayed(good), false));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(good), false), BlockDiagnostics.MostRecentRollbackTag());
                Assert.Equal(first + i, Tip);
            }
            for (var height = first; height < first + 4; height++)
            {
                var kept = BlockchainData.GetBlockByHeight(height)!;
                Assert.True(kept.HasItsRoot());
                Assert.Equal(kept.Hash, kept.GetBlockHash());
                Assert.Equal(height < first + 2, kept.MerkleRoot == Block.MerkleRootOf(first, kept.Transactions));
            }
        }

        /// <summary>
        /// What a producer makes is what every node judges: the transactions of its pool go into its block without this node's own
        /// fields, the root is of that form, and the block is taken on the way it leaves and after the store.
        /// </summary>
        [Fact]
        public async Task AProducersBlock_HasTheRootOfTheFormEveryNodeJudges()
        {
            await Start();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            Globals.TransactionsAsWrittenHeight = Tip + 1;
            var payments = new[] { Payment(0, "a memo é\U0001F600\r\nof two lines"), Payment(1) };
            foreach (var payment in payments)
            {
                (payment.TransactionRating, payment.TransactionStatus, payment.Height) = (TransactionRating.A, TransactionStatus.Pending, 7);
                Assert.True((await TransactionValidatorService.VerifyTX(payment)).Item1);
                TransactionData.GetPool().InsertSafe(payment);
            }
            var height = Tip + 1;
            var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;

            var block = (await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true))!;

            Assert.Equal(payments.Select(p => p.Hash), block.Transactions.Skip(1).Select(t => t.Hash));
            Assert.True(block.HasItsRoot());
            Assert.All(block.Transactions, tx => Assert.Equal((height, null, null, null), (tx.Height, tx.Id, tx.TransactionRating, tx.TransactionStatus)));
            Assert.Null(ForkCorrectionService.TransactionIntegrityError(Relayed(block)));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), BlockDiagnostics.MostRecentRollbackTag());
            var kept = BlockchainData.GetBlockByHeight(height)!;
            Assert.Null(ForkCorrectionService.TransactionIntegrityError(Relayed(kept)));
            Assert.Equal(block.MerkleRoot, kept.MerkleRootOf());
            Assert.Equal(block.Hash, kept.GetBlockHash());
        }

        /// <summary>
        /// A transaction set to the form the root has it in is refused or taken as the spelling its sender signed is, at the height and above it: its own
        /// hash and the rule on amounts take one spelling there (Globals.CanonicalInputHeight is never higher), and that one is the root's, digit
        /// for digit. For every type, with amounts of any length.
        /// </summary>
        [Theory]
        [InlineData(1_000)]
        [InlineData(400)]
        public void TheFormInTheRoot_IsTakenWhereTheSpellingThatWasSignedIs(long oneSpellingFrom)
        {
            var prior = (Globals.CanonicalInputHeight, Globals.PathAuditRulesHeight);
            var random = new Random(463);
            var (taken, refused) = (0, 0);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.PathAuditRulesHeight) = (1_000, oneSpellingFrom, 1);
                decimal Any(int i) => (i % 8) switch
                {
                    0 => decimal.Parse(new[] { "1.50", "1.5", "2.0", "2", "0", "0.0", "0.00", "-0.0", "100", "100.0", "0.0000060", "0.000006" }[random.Next(12)], CultureInfo.InvariantCulture),
                    1 => new decimal(random.Next(), random.Next(), random.Next(), false, (byte)random.Next(29)), // up to 29 digits
                    2 => new decimal(-1, -1, -1, false, (byte)random.Next(1, 29)) - new decimal(random.Next(), 0, 0, false, (byte)28),
                    3 => LedgerIntegrityRules.CanonicalDecimal(new decimal(random.Next(), random.Next(), random.Next(), random.Next(9) == 0, (byte)random.Next(29))),
                    _ => LedgerIntegrityRules.CanonicalDecimal(new decimal(random.Next(), random.Next(4) == 0 ? random.Next() : 0, 0, false, (byte)random.Next(19))),
                };
                foreach (var type in Enum.GetValues<TransactionType>())
                    for (var i = 0; i < 2_000; i++)
                        foreach (var height in new[] { 1_000L, 1_001L, 5_000_000L })
                        {
                            var tx = new Transaction { Timestamp = 1_790_000_000, FromAddress = "xFrom", ToAddress = "xTo", Amount = Any(i), Fee = Any(i / 8), Nonce = i, TransactionType = type, Data = i % 3 == 0 ? "" : "{}", UnlockTime = i % 5 == 0 ? 7 : null };
                            var isPrivate = VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(type);
                            if (isPrivate) tx.BuildPrivate(height); else tx.Build();
                            bool Passes() => LedgerIntegrityRules.CanonicalAmountAndFee(tx, height) == null
                                && (isPrivate ? VerifiedXCore.Privacy.PrivateTransactionValidatorService.VerifyPrivateHash(tx, height) : TransactionValidatorService.StandardHashMatches(tx, height));
                            var (signed, amounts, text) = (Passes(), (tx.Amount, tx.Fee), Block.TransactionText(tx));

                            Block.SetFieldsOutsideTheRoot(height, tx);

                            Assert.True(signed == Passes(), $"{type} at {height}: {amounts} was {(signed ? "taken" : "refused")}, and is not as {(tx.Amount, tx.Fee)}");
                            Assert.Equal((amounts, text), ((tx.Amount, tx.Fee), Block.TransactionText(tx)));
                            if (signed && !isPrivate) // the digits its sender signed; no sign on a zero is in a hash
                                Assert.Equal(new[] { amounts.Item1, amounts.Item2 }.SelectMany(a => decimal.GetBits(a == 0M ? 0.0M : a)), new[] { tx.Amount, tx.Fee }.SelectMany(decimal.GetBits));
                            if (signed) taken++; else refused++;
                        }
                Assert.True(taken > 40_000 && refused > 40_000, $"{taken} taken, {refused} refused");
            }
            finally { (Globals.CanonicalInputHeight, Globals.PathAuditRulesHeight) = prior; }
        }

        /// <summary>
        /// Wherever a block's transactions are judged at the block's height, or applied, the fields a node writes itself are set first in
        /// the same method: no way in measures a transaction with the values a copy carried.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void WhereABlocksTransactionsAreJudgedOrApplied_TheNodesOwnFieldsAreSetFirst()
        {
            var root = Path.Combine(Root(), "VerifiedXCore");
            var sep = Path.DirectorySeparatorChar;
            var (judged, without) = (0, new List<string>());
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains(sep + "bin" + sep) || file.Contains(sep + "obj" + sep)) continue;
                var text = File.ReadAllText(file);
                if (!text.Contains("VerifyTX(") && !text.Contains("UpdateTreisCore(") && !text.Contains("VerifyTXSize(")) continue;
                foreach (var method in CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    static string Name(InvocationExpressionSyntax call) => (call.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.Text ?? (call.Expression as IdentifierNameSyntax)?.Identifier.Text ?? "";
                    var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
                    var set = calls.Where(c => Name(c) == "NormalizeTransactionHeights").Select(c => c.SpanStart).DefaultIfEmpty(int.MaxValue).Min();
                    var takesABlock = method.ParameterList.Parameters.Any(p => p.Type?.ToString() == "Block");
                    foreach (var call in calls.Where(c => Name(c) == "VerifyTX" && c.ArgumentList.Arguments.Any(a => a.NameColon?.Name.Identifier.Text == "blockHeight")
                        || takesABlock && Name(c) == "VerifyTXSize"))
                    {
                        judged++;
                        if (set > call.SpanStart) without.Add($"{Path.GetRelativePath(root, file)}, {method.Identifier.Text}");
                    }
                    if (method.Identifier.Text != "UpdateTreisCore") continue;
                    judged++;
                    if (set == int.MaxValue) without.Add("the apply");
                }
            }
            Assert.True(judged >= 5, $"only {judged} places found: the scan no longer sees them");
            Assert.True(without.Count == 0, "without LedgerIntegrityRules.NormalizeTransactionHeights first: " + string.Join("; ", without));
        }

        /// <summary>
        /// A transaction that states no hash, or one that is not hex, has no leaf, and its block no root: whatever root the block names, it is
        /// not taken, and asking for the root is safe. Every producer states the hash of each transaction, its reward's with them.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("abc")]
        [InlineData("zz")]
        public async Task ABlockWithATransactionThatStatesNoHash_HasNoRoot(string? hash)
        {
            await Start();
            Globals.TransactionsAsWrittenHeight = Tip + 1;
            foreach (var at in new[] { 0, 1 })
            {
                foreach (var named in new[] { null, "", hash, new string('a', 64) })
                {
                    var block = NextBlock(null, null, Payment(0));
                    block.Transactions[at].Hash = hash!;
                    block.MerkleRoot = named!;
                    block.Hash = block.GetBlockHash();
                    block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
                    Assert.Null(Block.MerkleRootOf(block.Height, block.Transactions));
                    Assert.False(block.HasItsRoot());
                    Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                    Assert.False(await BlockValidatorService.ValidateBlockForTask(Relayed(block), false));
                }
            }
            Assert.True(await BlockValidatorService.ValidateBlock(NextBlock(null, null, Payment(0)), false), BlockDiagnostics.MostRecentRollbackTag());
        }

        /// <summary>
        /// The root over the transactions as they are written and the block hash over each field with its length may start in either order. The
        /// older hash joins the time and the number of transactions: a copy with a digit moved from one to the other has the block's
        /// hash, and is not whole from the root's height, neither with the block's transactions nor with as many as it states. A copy whose
        /// payment is written differently is refused from that height whichever hash the block has, and the producer's block is taken each time.
        /// </summary>
        [Theory]
        [InlineData(1, 3)]
        [InlineData(3, 1)]
        public async Task TheRootAndTheBlockHash_StartInEitherOrder(int root, int hash)
        {
            await Start();
            var first = Tip + 1;
            (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height) = (first + root, first + hash);
            for (var i = 0; i < 5; i++)
            {
                var good = NextBlock(null, null, Payment(i));
                Assert.True(good.HasItsRoot());
                var digits = 10L;
                while (good.Timestamp % digits * 10 < digits) digits *= 10; // a number is written without a zero before it
                foreach (var stated in new[] { false, true })
                {
                    var moved = Relayed(good);
                    (moved.Timestamp, moved.NumOfTx) = (good.Timestamp / digits, (int)(good.Timestamp % digits * 10) + good.NumOfTx);
                    while (stated && moved.Transactions.Count < moved.NumOfTx) moved.Transactions.Add(moved.Transactions[^1]);
                    Assert.Equal(i < hash, moved.GetBlockHash() == good.Hash);
                    Assert.Equal(i < root && !stated, moved.HasItsRoot());
                    Assert.False(await BlockValidatorService.ValidateBlock(Relayed(moved), false));
                }
                if (i >= root)
                {
                    var copy = Relayed(good);
                    copy.Transactions[^1].Signature = good.ValidatorSignature;
                    Assert.Equal(good.Hash, copy.GetBlockHash());
                    var since = DateTime.UtcNow;
                    Assert.False(await BlockValidatorService.ValidateBlock(copy, false));
                    Assert.Equal(HashStep, Assert.Single(StepsSince(since)));
                }
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(good), false), BlockDiagnostics.MostRecentRollbackTag());
                Assert.Equal(first + i, Tip);
            }
        }

        private static readonly string[] HalfPairs = { "\uD83D", "\uDE00", "a\uD83Db", "\uDE00\uD83D", "\uD83D\uD83D\uDE00", "\uD83D\uDE00\uDE00", "x\uDBFF", "\uDC00x" };

        /// <summary>
        /// A text holding half of a surrogate pair is no text a store or the wire gives back, so a transaction with one has no leaf,
        /// whichever of its texts it is in: each text field is taken here, a new one with them. Whole pairs have a leaf, and two
        /// halves in two fields are no pair. What a reward's signature field holds is outside the root, and below the height the
        /// root is the one it was.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void ATextWithHalfASurrogatePair_HasNoLeaf_InAnyFieldOfATransaction()
        {
            Globals.TransactionsAsWrittenHeight = 1_000;
            var texts = typeof(Transaction).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(f => f.PropertyType == typeof(string)).ToList();
            Assert.Equal(new[] { "Data", "FromAddress", "Hash", "Signature", "ToAddress" }, texts.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal));
            string? Root(long height, Action<Transaction> edit)
            {
                var txs = Fixed();
                edit(txs[1]);
                return Block.MerkleRootOf(height, txs);
            }
            foreach (var field in texts)
            {
                foreach (var half in HalfPairs) Assert.True(Root(1_000, tx => field.SetValue(tx, half)) == null, $"{field.Name} with {half.Length} characters has a leaf");
                if (field.Name == nameof(Transaction.Hash)) continue;
                foreach (var whole in new[] { "\uD83D\uDE00", "a\U0001F600\U00010000\U0010FFFFb", "\uFFFD", "\uD7FF\uE000" }) Assert.NotNull(Root(1_000, tx => field.SetValue(tx, whole)));
                foreach (var half in HalfPairs) Assert.Equal(Root(999, _ => { }), Root(999, tx => field.SetValue(tx, half)));
            }
            Assert.Null(Root(1_000, tx => (tx.FromAddress, tx.ToAddress) = ("x\uD83D", "\uDE00x")));

            var reward = Fixed();
            reward[0].Signature = "\uD83D";
            Assert.Equal(Block.MerkleRootOf(1_000, Fixed()), Block.MerkleRootOf(1_000, reward));
        }

        /// <summary>
        /// A block over such a transaction has no root that fits, the one over the text's own units included: it is refused at its root
        /// and none of its transactions is judged, wherever its root is asked for. The next producer's block at the height is taken.
        /// </summary>
        [Theory]
        [InlineData("Data")]
        [InlineData("ToAddress")]
        [InlineData("Signature")]
        public async Task ABlockWithHalfASurrogatePairInATransaction_IsRefusedAtItsRoot_BeforeAnyTransactionIsJudged(string field)
        {
            await Start();
            Globals.TransactionsAsWrittenHeight = Tip + 1;
            var judged = new List<string>();
            var prior = BlockValidatorService.BlockGuardForTests;
            BlockValidatorService.BlockGuardForTests = tx => { judged.Add(tx.Hash); return null; };
            try
            {
                foreach (var half in HalfPairs)
                {
                    var tx = Payment(1, field == "Data" ? half : null);
                    if (field == "ToAddress")
                    {
                        tx.ToAddress = half;
                        tx.Build();
                        tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
                    }
                    if (field == "Signature") tx.Signature += half;
                    var block = NextBlock(null, null, Payment(0), tx);
                    block.MerkleRoot = MerkleService.CreateMerkleRoot(block.Transactions.Select(t =>
                        HashingService.BytesToHex(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Block.TransactionText(t).AsSpan())))).ToArray());
                    block.Hash = block.GetBlockHash();
                    block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);

                    Assert.Null(block.MerkleRootOf());
                    Assert.False(block.HasItsRoot());
                    Assert.False(ProofUtility.IsWholeCopy(block, out _));
                    Assert.False(AttestationGuard.TimeIsBound(block));
                    Assert.NotNull(ForkRecoveryUtility.ReplacementRefusal(block, block.Height, block.Hash));
                    Assert.False(await BlockValidatorService.ValidateBlockForTask(Relayed(block), false));
                    var since = DateTime.UtcNow;
                    Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                    Assert.Equal(HashStep, Assert.Single(StepsSince(since)));
                    Assert.Empty(judged);
                }
            }
            finally { BlockValidatorService.BlockGuardForTests = prior; }
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Payment(0), Payment(1))), false), BlockDiagnostics.MostRecentRollbackTag());
        }

        /// <summary>
        /// Such a transaction is not admitted from the height on, so none is in a pool or in a block. One admitted below the height is
        /// kept by the pool's store with the replacement character in the half's place: a whole text under the same hash, which
        /// every node takes in a block. The producer goes on making blocks over both kinds and the other payments.
        /// </summary>
        [Fact]
        public async Task AProducer_LeavesATransactionWithHalfASurrogatePairOutOfItsBlock_AndGoesOnMakingBlocks()
        {
            await Start();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            var pool = TransactionData.GetPool();
            var earlier = Payment(0, "a\uD83Db");
            Assert.True((await TransactionData.AdmitReceived(earlier, pool)).Admitted);
            var row = Assert.Single(pool.FindAll());
            Assert.Equal((earlier.Hash, earlier.Hash, "a\uFFFDb"), (row.Hash, row.GetHash(), row.Data));

            Globals.TransactionsAsWrittenHeight = Tip + 1;
            for (var i = 0; i < 3; i++)
            {
                var half = Payment(i == 0 ? 0 : 1, HalfPairs[i]);
                Assert.False((await TransactionValidatorService.VerifyTX(half)).Item1);
                Assert.False((await TransactionData.AdmitReceived(half, pool)).Admitted);

                var other = Payment(0);
                other.FromAddress = Casters[i].Address;
                other.Build();
                other.Signature = SignatureService.CreateSignature(other.Hash, Casters[i].Key, Casters[i].Pub);
                Assert.True((await TransactionData.AdmitReceived(other, pool)).Admitted);
                var height = Tip + 1;
                var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                var block = (await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true))!;
                Assert.Equal((i == 0 ? new[] { earlier.Hash, other.Hash } : new[] { other.Hash }).OrderBy(h => h), block.Transactions.Skip(1).Select(t => t.Hash).OrderBy(h => h));
                Assert.True(block.HasItsRoot());
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), BlockDiagnostics.MostRecentRollbackTag());
                Assert.Empty(pool.FindAll());
            }
        }

        /// <summary>
        /// A block states how many transactions it has, and its hash covers the number. One that carries another number is not whole wherever
        /// its root is asked for, with its last payment twice as well or with the producer's transactions under another number: it is refused at each
        /// of these places, and the producer's is taken.
        /// </summary>
        [Fact]
        public async Task ABlockThatCarriesAnotherNumberOfTransactionsThanItStates_IsNotWhole_WhereverItsRootIsAskedFor()
        {
            await Start();
            Globals.TransactionsAsWrittenHeight = Tip + 1;
            var (good, sibling) = (NextBlock(null, null, Payment(0), Payment(1)), NextBlock(null, null, Payment(0), Payment(1), Payment(2), Payment(3)));
            static Block LastTwice(Block block)
            {
                var copy = Relayed(block);
                copy.Transactions.Add(Relayed(block).Transactions[^1]);
                Assert.Equal((block.Hash, block.MerkleRoot, block.MerkleRoot), (copy.GetBlockHash(), copy.MerkleRoot, copy.MerkleRootOf()));
                return copy;
            }
            static Block Stating(Block block, int number)
            {
                var copy = Relayed(block);
                copy.NumOfTx = number;
                Assert.Equal((block.Hash, block.MerkleRoot, block.MerkleRoot), (copy.Hash, copy.MerkleRoot, copy.MerkleRootOf()));
                return copy;
            }
            var (priorCertificate, priorReorg) = (ForkCorrectionService.HasValidCertificate, ForkCorrectionService.Reorg);
            var reorgs = new List<string>();
            try
            {
                ForkCorrectionService.HasValidCertificate = _ => true;
                ForkCorrectionService.Reorg = (_, hash, _, _, _) => { reorgs.Add(hash); return Task.FromResult(true); };
                foreach (var (block, whole) in new[]
                {
                    (LastTwice(good), false), (Stating(good, good.NumOfTx + 1), false), (Stating(good, good.NumOfTx - 1), false), (Stating(good, 0), false), (Relayed(good), true),
                })
                {
                    Assert.Equal(whole, block.HasItsRoot());
                    Assert.Equal(whole, ProofUtility.IsWholeCopy(block, out _));
                    Assert.Equal(whole, AttestationGuard.TimeIsBound(block));
                    Assert.Equal(whole, ForkRecoveryUtility.ReplacementRefusal(block, block.Height, block.Hash) == null);
                    Assert.Equal(whole, await BlockValidatorService.ValidateBlockForTask(Relayed(block), false));
                    Assert.Equal(whole, await BlockValidatorService.ValidateBlock(block, false));
                    Assert.Equal(whole ? good.Height : good.Height - 1, Tip);
                }
                Assert.Equal(good.Transactions.Count, BlockchainData.GetBlockByHeight(good.Height)!.NumOfTx);
                // Another block of the height just taken, as a caster's correction for it.
                foreach (var copy in new[] { LastTwice(sibling), Stating(sibling, sibling.NumOfTx + 1) })
                    await ForkCorrectionService.HandleForkCorrectionAsync(sibling.Height, Newtonsoft.Json.JsonConvert.SerializeObject(copy), "10.0.0.9");
                Assert.Empty(reorgs);
                await ForkCorrectionService.HandleForkCorrectionAsync(sibling.Height, Newtonsoft.Json.JsonConvert.SerializeObject(sibling), "10.0.0.9");
                Assert.Equal(sibling.Hash, Assert.Single(reorgs));
            }
            finally { (ForkCorrectionService.HasValidCertificate, ForkCorrectionService.Reorg) = (priorCertificate, priorReorg); }

            // Below the height the root alone is asked for, as before.
            Globals.TransactionsAsWrittenHeight = long.MaxValue;
            var below = NextBlock(null, null);
            below.NumOfTx = 0;
            Assert.True(below.HasItsRoot());
            Assert.True(await BlockValidatorService.ValidateBlockForTask(Relayed(below), false));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(below), false), BlockDiagnostics.MostRecentRollbackTag());
        }

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") => Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>The root of as large a block as there is, 3,000 transactions in 10 MB, takes a small part of a block's time.</summary>
        [Fact]
        public void TheRootOfAFullBlock_TakesLittleTime()
        {
            Globals.TransactionsAsWrittenHeight = 1_000;
            var transactions = Enumerable.Range(0, Globals.MaxTransactionsPerBlock).Select(i =>
            {
                var tx = Fixed()[1];
                (tx.Hash, tx.Nonce, tx.Data, tx.Signature) = (i.ToString("x64"), i, new string((char)('a' + i % 26), 2_900), new string('s', 180));
                return tx;
            }).ToList();
            double Milliseconds(long height)
            {
                Block.MerkleRootOf(height, transactions);
                var clock = Stopwatch.StartNew();
                for (var i = 0; i < 5; i++) Block.MerkleRootOf(height, transactions);
                return clock.Elapsed.TotalMilliseconds / 5;
            }
            var (before, from) = (Milliseconds(999), Milliseconds(1_000));
            Console.WriteLine($"Root of a full block ({transactions.Sum(t => Newtonsoft.Json.JsonConvert.SerializeObject(t).Length):N0} characters): {before:F1} ms below the height, {from:F1} ms from it");
            Assert.True(from < 2_000, $"{from} ms");
        }
    }
}
