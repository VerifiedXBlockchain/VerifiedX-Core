using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The validator set at a height is read from the window's blocks; a block is read from the store once and reused
    /// while the chain above it still names it, so a new height reads its new block only (fifth review, round 33).
    /// </summary>
    [Collection("DbContextSequential")]
    public class Round33_ValidatorWindowTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public Round33_ValidatorWindowTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"r33vw_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (pub, AccountData.GetHumanAddress(pub));
        }

        private static Transaction Validator(TransactionType type, (string Pub, string Address) v, long height) => new Transaction
        {
            TransactionType = type, FromAddress = v.Address, ToAddress = v.Address, Hash = $"{type}-{height}-{Guid.NewGuid():N}",
            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
        };

        /// <summary>Blocks <paramref name="from"/>..<paramref name="to"/> chained on the block below, with a registration in some.</summary>
        private static void Chain(long from, long to, string tag, Func<long, Transaction?> txAt)
        {
            var below = BlockchainData.GetBlockByHeight(from - 1)?.Hash;
            for (var h = from; h <= to; h++)
            {
                var hash = $"{tag}{h}-{Guid.NewGuid():N}";
                var tx = txAt(h);
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = hash, PrevHash = below, Transactions = tx == null ? new List<Transaction>() : new List<Transaction> { tx } });
                below = hash;
            }
        }

        [Fact]
        public void OneProposalReadsTheValidatorWindowOnceUntilTheTipChanges()
        {
            var prior = (Globals.LastBlock, Globals.CsReportV3RulesHeight);
            var a = NewKey();
            var b = NewKey();
            var first = Validator(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, a, 111);
            var second = Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, b, 111);
            try
            {
                Globals.CsReportV3RulesHeight = 111;
                Chain(0, 110, "first", h => h == 110 ? Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, a, h) : null);
                var (db, counted) = CountedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME);
                DbContext.DB = db;
                int BlockQueries() => counted.Plans.Count(plan => plan.StartsWith(DbContext.RSRV_BLOCKS + ":", StringComparison.Ordinal));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(110)!;
                var proposal = new ProposalReceipts(100);
                Assert.Null(TransactionValidatorService.ValidatorTxRateRefusal(first, 110, proposal));
                var expected = TransactionValidatorService.ValidatorTxRateRefusal(first, 111);
                Assert.NotNull(expected);
                // The ordinary check has warmed the window. A proposal asks for the tip hash
                // once, reading the block itself only when the stored hash has changed.
                counted.Clear();
                var before = VBTCValidatorRegistry.BlocksReadOnThisThread;
                Assert.Equal(expected, TransactionValidatorService.ValidatorTxRateRefusal(first, 111, proposal));
                Assert.Null(TransactionValidatorService.ValidatorTxRateRefusal(second, 111, proposal));
                Assert.Equal(expected, TransactionValidatorService.ValidatorTxRateRefusal(first, 111, proposal));
                Assert.Equal(1, BlockQueries());
                Assert.Equal(0, VBTCValidatorRegistry.BlocksReadOnThisThread - before);

                BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == 110);
                Chain(110, 110, "replacement", h => Validator(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, b, h));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(110)!;
                counted.Clear();
                Assert.Null(TransactionValidatorService.ValidatorTxRateRefusal(first, 111, proposal));
                Assert.NotNull(TransactionValidatorService.ValidatorTxRateRefusal(second, 111, proposal));
                Assert.Equal(2, BlockQueries());
                Assert.Equal(1, VBTCValidatorRegistry.BlocksReadOnThisThread - before);
                counted.Clear();
                Assert.NotNull(TransactionValidatorService.ValidatorTxRateRefusal(second, 111, new ProposalReceipts(100)));
                Assert.Equal(1, BlockQueries());
                Assert.Equal(1, VBTCValidatorRegistry.BlocksReadOnThisThread - before);
            }
            finally { (Globals.LastBlock, Globals.CsReportV3RulesHeight) = prior; }
        }


        [Fact]
        public void ANewHeight_ReadsItsNewBlockOnly_AndARewrittenTailIsReadAgain()
        {
            var validators = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();
            Chain(0, 40, "a", h => h % 8 == 0 && h / 8 < validators.Count ? Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, validators[(int)(h / 8)], h) : null);
            Assert.Equal(5, VBTCValidatorRegistry.GetActiveValidatorsAt(40).Count);

            Chain(41, 41, "a", _ => null);
            var before = VBTCValidatorRegistry.BlocksReadOnThisThread;
            Assert.Equal(5, VBTCValidatorRegistry.GetActiveValidatorsAt(41).Count);
            Assert.Equal(1, VBTCValidatorRegistry.BlocksReadOnThisThread - before);         // block 41 only

            // A rollback replaces 33..41: validator 4 (registered at 32) now exits at 35.
            BlockchainData.GetBlocks().DeleteMany(b => b.Height >= 33);
            Chain(33, 41, "b", h => h == 35 ? Validator(TransactionType.VBTC_V2_VALIDATOR_EXIT, validators[4], h) : null);
            before = VBTCValidatorRegistry.BlocksReadOnThisThread;
            var after = VBTCValidatorRegistry.GetActiveValidatorsAt(41);
            Assert.Equal(4, after.Count);
            Assert.DoesNotContain(after, v => v.ValidatorAddress == validators[4].Address);
            Assert.InRange(VBTCValidatorRegistry.BlocksReadOnThisThread - before, 9, 10);    // the new 33..41 (and 32, to see it follows)
        }

        /// <summary>
        /// A block's transactions ask at the block before it while others ask at the new tip. Asked in turn, neither reads its top
        /// block again: each used to be read with every transaction in it. Another block in its place is read, and so is the same
        /// hash in another store.
        /// </summary>
        [Fact]
        public void TwoHeightsAskedInTurn_ReadNoBlockAgain_UntilAnotherTakesItsPlace()
        {
            var (at10, at11, other) = (NewKey(), NewKey(), NewKey());
            Chain(0, 9, "a", _ => null);
            Chain(10, 11, "a", h => Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, h == 10 ? at10 : at11, h));
            List<string> Active(long height) => VBTCValidatorRegistry.GetActiveValidatorsAt(height).Select(v => v.ValidatorAddress).ToList();
            Assert.Equal(new[] { at10.Address }, Active(10));
            Assert.Equal(new[] { at10.Address, at11.Address }, Active(11));

            var before = (VBTCValidatorRegistry.BlocksReadOnThisThread, BlockchainData.WholeBlockReadsForTests);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(new[] { at10.Address }, Active(10));
                Assert.Equal(new[] { at10.Address, at11.Address }, Active(11));
            }
            Assert.Equal(before, (VBTCValidatorRegistry.BlocksReadOnThisThread, BlockchainData.WholeBlockReadsForTests));

            // Another block takes 11's place.
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == 11);
            Chain(11, 11, "b", h => Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, other, h));
            Assert.Equal(new[] { at10.Address, other.Address }, Active(11));
            Assert.Equal(new[] { at10.Address }, Active(10));

            // The store is another one, whose block at 11 has the same hash: its own transactions are read.
            var hash = BlockchainData.StoredBlockHashAt(11);
            DbContext.CloseDB();
            Globals.CustomPath = Path.Combine(_tempRoot, "another") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            DbContext.Initialize();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 11, Hash = hash!, Transactions = new List<Transaction> { Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, at11, 11) } });
            Assert.Equal(new[] { at11.Address }, Active(11));
        }

        /// <summary>The list of who is active now is another one when another block takes the last one's place at its height.</summary>
        [Fact]
        public void TheActiveValidators_AreReadAgain_WhenAnotherBlockTakesTheTipsPlace()
        {
            var (last, synced) = (Globals.LastBlock, Globals.IsChainSynced);
            try
            {
                var (first, other) = (NewKey(), NewKey());
                Chain(0, 9, "a", _ => null);
                Chain(10, 10, "a", h => Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, first, h));
                (Globals.IsChainSynced, Globals.LastBlock) = (true, BlockchainData.GetBlockByHeight(10)!);
                VBTCValidatorRegistry.InvalidateCache();
                Assert.Equal(first.Address, Assert.Single(VBTCValidatorRegistry.GetActiveValidators()).ValidatorAddress);
                Assert.Same(VBTCValidatorRegistry.GetActiveValidators(), VBTCValidatorRegistry.GetActiveValidators());

                BlockchainData.GetBlocks().DeleteMany(b => b.Height == 10);
                Chain(10, 10, "b", h => Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, other, h));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(10)!;
                Assert.Equal(other.Address, Assert.Single(VBTCValidatorRegistry.GetActiveValidators()).ValidatorAddress);
                Assert.Null(VBTCValidatorRegistry.GetValidator(first.Address));
            }
            finally
            {
                (Globals.LastBlock, Globals.IsChainSynced) = (last, synced);
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// Blocks taken away while a scan goes through them, and the same ones put back: what the scan found without them is not kept for the
        /// block whose hash was the same before and after.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AScanDuringWhichBlocksWereAway_LeavesNoSetKept_OnceTheSameOnesAreBack(bool atAHeight)
        {
            var (last, synced) = (Globals.LastBlock, Globals.IsChainSynced);
            try
            {
                var (at5, at8) = (NewKey(), NewKey());
                Chain(0, 10, "a", h => h is 5 or 8 ? Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, h == 5 ? at5 : at8, h) : null);
                (Globals.IsChainSynced, Globals.LastBlock) = (true, BlockchainData.GetBlockByHeight(10)!);
                VBTCValidatorRegistry.InvalidateCache();
                VBTCValidatorRegistry.ResetWindowForTests();
                List<string> Active() => (atAHeight ? VBTCValidatorRegistry.GetActiveValidatorsAt(10) : VBTCValidatorRegistry.GetActiveValidators()).Select(v => v.ValidatorAddress).ToList();

                var away = BlockchainData.GetBlocks().Query().Where(b => b.Height >= 8).ToList();
                VBTCValidatorRegistry.BlockReadForTests = h =>
                {
                    if (h == 10) BlockchainData.GetBlocks().DeleteMany(b => b.Height >= 8);
                    if (h == 7) foreach (var block in away) BlockchainData.GetBlocks().InsertSafe(block);
                };
                Assert.Equal(new[] { at5.Address }, Active());                        // what was there while it looked
                VBTCValidatorRegistry.BlockReadForTests = null;
                Assert.Equal(new[] { at5.Address, at8.Address }, Active());

                // The set of a whole chain is kept, as before.
                var read = VBTCValidatorRegistry.BlocksReadOnThisThread;
                Assert.Equal(new[] { at5.Address, at8.Address }, Active());
                Assert.Equal(read, VBTCValidatorRegistry.BlocksReadOnThisThread);
            }
            finally
            {
                VBTCValidatorRegistry.BlockReadForTests = null;
                (Globals.LastBlock, Globals.IsChainSynced) = (last, synced);
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>A node that misses a block has the set kept all the same: else each question read every block below the gap whole again.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ANodeThatMissesABlock_ReadsTheWindowOnceForItsTip(bool atAHeight)
        {
            var (last, synced) = (Globals.LastBlock, Globals.IsChainSynced);
            try
            {
                var at5 = NewKey();
                Chain(0, 10, "a", h => h == 5 ? Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, at5, h) : null);
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == 7);
                (Globals.IsChainSynced, Globals.LastBlock) = (true, BlockchainData.GetBlockByHeight(10)!);
                VBTCValidatorRegistry.InvalidateCache();
                VBTCValidatorRegistry.ResetWindowForTests();
                List<string> Active() => (atAHeight ? VBTCValidatorRegistry.GetActiveValidatorsAt(10) : VBTCValidatorRegistry.GetActiveValidators()).Select(v => v.ValidatorAddress).ToList();

                Assert.Equal(new[] { at5.Address }, Active());
                var read = VBTCValidatorRegistry.BlocksReadOnThisThread;
                Assert.Equal(new[] { at5.Address }, Active());
                Assert.Equal(read, VBTCValidatorRegistry.BlocksReadOnThisThread);
            }
            finally
            {
                (Globals.LastBlock, Globals.IsChainSynced) = (last, synced);
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// A validator's transaction read while this node was out of memory is read again. What was made of it then was kept for as long as its
        /// block is in the window, so this node had other active validators than the rest.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_EXIT)]
        public void AValidatorTransactionReadWithoutMemory_IsReadAgain(TransactionType type)
        {
            var (settings, failed) = (JsonConvert.DefaultSettings, 0);
            try
            {
                var (first, second) = (NewKey(), NewKey());
                Chain(0, 10, "a", h => h switch
                {
                    5 => Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, first, h),
                    8 => Validator(type, type == TransactionType.VBTC_V2_VALIDATOR_EXIT ? first : second, h),
                    _ => null,
                });
                var reader = type == TransactionType.VBTC_V2_VALIDATOR_EXIT ? "ReadExit" : type == TransactionType.VBTC_V2_VALIDATOR_REGISTER ? "ProcessRegister" : "ProcessHeartbeat";
                bool InReader()
                {
                    var stack = new System.Diagnostics.StackTrace().ToString();
                    // The runtime can inline ReadExit into ProcessExit after the first calls.
                    return stack.Contains("." + reader + "(") || type == TransactionType.VBTC_V2_VALIDATOR_EXIT && stack.Contains(".ProcessExit(");
                }
                JsonConvert.DefaultSettings = () => failed == 0 && InReader()
                    ? throw new OutOfMemoryException($"this node's own {++failed}") : settings?.Invoke() ?? new JsonSerializerSettings();
                try { VBTCValidatorRegistry.GetActiveValidatorsAt(10); }
                catch (OutOfMemoryException) { }                                      // the block being judged then is judged again
                Assert.Equal(1, failed);

                Chain(11, 11, "a", _ => null);
                foreach (var height in new[] { 10, 11 })
                    Assert.Equal(type == TransactionType.VBTC_V2_VALIDATOR_EXIT ? Array.Empty<string>() : new[] { first.Address, second.Address },
                        VBTCValidatorRegistry.GetActiveValidatorsAt(height).Select(v => v.ValidatorAddress));
            }
            finally { JsonConvert.DefaultSettings = settings; }
        }

        /// <summary>
        /// Whether a signer's checks count as a bonded validator's is read again when another block takes the last one's place, and once more
        /// when a block's state is applied: it is the tip before that.
        /// </summary>
        [Fact]
        public void ASignersStake_IsReadAgain_WhenAnotherBlockTakesTheTipsPlace_AndOnceTheTipsStateIsApplied()
        {
            var last = Globals.LastBlock;
            try
            {
                var signer = NewKey().Address;
                void Holds(decimal balance)
                {
                    StateData.GetAccountStateTrei().DeleteMany(a => a.Key == signer);
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = signer, Balance = balance, Nonce = 0 });
                }
                Holds(5_000M);
                Globals.LastBlock = new Block { Height = 10, Hash = "one" };
                Assert.True(VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Bonded(signer));
                Holds(1M);
                Assert.True(VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Bonded(signer));         // read once for each state
                Globals.LastBlock = new Block { Height = 10, Hash = "another" };
                Assert.False(VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Bonded(signer));

                Globals.LastBlock = new Block { Height = 11, Hash = "next" };
                Assert.False(VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Bonded(signer));
                Holds(5_000M);
                CacheTip.StateApplied();                                                             // as BlockValidatorService does then
                Assert.True(VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Bonded(signer));
            }
            finally { Globals.LastBlock = last; }
        }

        /// <summary>
        /// Each kept validator transaction is read (parsed) once: the scan at the next height reads only the new block's, a
        /// rewritten tail is read again, and what the scans give is the same as reading every transaction afresh, on both
        /// sides of the height that changes how IsS3C is read (a JSON boolean only from CsReportV3RulesHeight).
        /// </summary>
        [Fact]
        public void EachKeptValidatorTransaction_IsReadOnce_AndTheScanGivesWhatAFreshReadGives()
        {
            var prior = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = 30;
                var v = Enumerable.Range(0, 6).Select(_ => NewKey()).ToList();
                Transaction With(TransactionType type, (string Pub, string Address) who, long h, object data) => new()
                {
                    TransactionType = type, FromAddress = who.Address, ToAddress = who.Address, Hash = $"{type}-{h}-{Guid.NewGuid():N}",
                    Data = JsonConvert.SerializeObject(data),
                };
                var odd = new Dictionary<long, Transaction>
                {
                    [2] = Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, v[0], 2),
                    [3] = With(TransactionType.VBTC_V2_VALIDATOR_REGISTER, v[1], 3, new { ValidatorAddress = v[1].Address, FrostPublicKey = v[1].Pub, IsS3C = "yes" }),   // typed read throws
                    [4] = With(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, v[2], 4, new { ValidatorAddress = v[2].Address, FrostPublicKey = v[2].Pub, IsS3C = "true" }),
                    [5] = With(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, v[3], 5, new { ValidatorAddress = new { x = 1 } }),                                        // not a string
                    [6] = new Transaction { TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = v[4].Address, ToAddress = v[4].Address, Hash = "bad", Data = "{not json" },
                    [7] = With(TransactionType.VBTC_V2_VALIDATOR_REGISTER, v[5], 7, new { ValidatorAddress = v[5].Address, IPAddress = "10.0.0.9", FrostPublicKey = v[5].Pub, RegistrationBlockHeight = 1, IsS3C = true }),
                    [8] = With(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, v[5], 8, new { ValidatorAddress = v[5].Address }),                                         // keeps the IP and key
                    [9] = With(TransactionType.VBTC_V2_VALIDATOR_EXIT, v[0], 9, new { ValidatorAddress = v[0].Address, ExitBlockHeight = 9 }),
                };
                Chain(0, 40, "m", h => odd.TryGetValue(h, out var tx) ? tx : null);

                // The scan itself, not the per-height cache in front of it.
                List<VerifiedXCore.Bitcoin.Models.VBTCValidator> Scan(long at) => VBTCValidatorRegistry.GetValidatorsSeenWithin(at, 1_000);
                string Seen(long at) => JsonConvert.SerializeObject(Scan(at).OrderBy(x => x.ValidatorAddress, StringComparer.Ordinal));
                string Fresh(long at)
                {
                    VBTCValidatorRegistry.MemoOffForTests = true;
                    try { return Seen(at); }
                    finally { VBTCValidatorRegistry.MemoOffForTests = false; }
                }
                foreach (var gate in new long[] { 1, 4, 30, 100 })                          // the IsS3C rule at, between and past the odd ones
                {
                    Globals.CsReportV3RulesHeight = gate;
                    foreach (var at in new long[] { 6, 20, 40 })
                        Assert.Equal(Fresh(at), Seen(at));
                }
                // Below the rule the typed read of "yes" passes the registration over; from it, it counts (IsS3C unread).
                Globals.CsReportV3RulesHeight = 1;
                Assert.Contains(Scan(40), x => x.ValidatorAddress == v[1].Address);
                Globals.CsReportV3RulesHeight = 100;
                Assert.DoesNotContain(Scan(40), x => x.ValidatorAddress == v[1].Address);
                var kept = Scan(40).Single(x => x.ValidatorAddress == v[5].Address);
                Assert.Equal(("10.0.0.9", v[5].Pub, 1L, true), (kept.IPAddress, kept.FrostPublicKey, kept.RegistrationBlockHeight, kept.IsS3C));

                // The next height reads only its new block's transaction.
                Chain(41, 41, "m", h => Validator(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, v[2], h));
                var before = VBTCValidatorRegistry.ReadsOnThisThread;
                Scan(41);
                Assert.Equal(1, VBTCValidatorRegistry.ReadsOnThisThread - before);

                // A rewritten tail is read again.
                BlockchainData.GetBlocks().DeleteMany(b => b.Height >= 8);
                Chain(8, 41, "n", h => odd.TryGetValue(h, out var tx) ? With(tx.TransactionType, h == 9 ? v[0] : v[5], h, JsonConvert.DeserializeObject(tx.Data)!) : null);
                before = VBTCValidatorRegistry.ReadsOnThisThread;
                Assert.Equal(Fresh(41), Seen(41));
                Assert.True(VBTCValidatorRegistry.ReadsOnThisThread - before >= 2);
            }
            finally { Globals.CsReportV3RulesHeight = prior; VBTCValidatorRegistry.MemoOffForTests = false; }
        }

        /// <summary>
        /// Two windows are asked at every new tip, the last 1,000 blocks and the two days a Base seat is judged over, and
        /// the 1,000 before an epoch boundary below the tip in between. On a chain whose blocks name the one before them,
        /// each of them reads only the block it has not seen: the short scan does not drop what the long one reuses, and a
        /// scan below the tip does not drop the tip's.
        /// </summary>
        [Fact]
        public void ScansOfTwoWindows_AndOneBelowTheTip_EachReadOnlyTheNewBlock()
        {
            const int twoDays = 14_400;
            const long boundary = 7_200, start = twoDays + 30;
            var (old, recent) = (NewKey(), NewKey());
            var blocks = new List<Block>();
            string? below = null;
            for (long h = 0; h <= start; h++)
            {
                var hash = $"w{h}-{Guid.NewGuid():N}";
                var tx = h == 100 ? Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, old, h)
                    : h == start - 50 ? Validator(TransactionType.VBTC_V2_VALIDATOR_REGISTER, recent, h) : null;
                blocks.Add(new Block { Height = h, Hash = hash, PrevHash = below, Transactions = tx == null ? new List<Transaction>() : new List<Transaction> { tx } });
                below = hash;
            }
            BlockchainData.GetBlocks().InsertBulkSafe(blocks);

            long Reads(Action scan)
            {
                var before = VBTCValidatorRegistry.BlocksReadOnThisThread;
                scan();
                return VBTCValidatorRegistry.BlocksReadOnThisThread - before;
            }
            void Long(long tip) => Assert.Equal(2, VBTCValidatorRegistry.GetValidatorsSeenWithin(tip, twoDays).Count);
            void Short(long tip) => Assert.Equal(recent.Address, Assert.Single(VBTCValidatorRegistry.GetActiveValidatorsAt(tip)).ValidatorAddress);

            Assert.InRange(Reads(() => Long(start)), twoDays, twoDays + 1);           // the first long scan reads its whole window
            Short(start);
            for (var tip = start + 1; tip <= start + 3; tip++)
            {
                Chain(tip, tip, "w", _ => null);
                Assert.Equal(1, Reads(() => Short(tip)));                              // the new block
                Assert.Equal(0, Reads(() => Long(tip)));                               // kept by the short scan
                Assert.Equal(0, Reads(() => VBTCValidatorRegistry.GetActiveValidatorsAt(boundary)));        // a scan below the tip: kept by the long one
                Assert.Equal(0, Reads(() => Long(tip)));                               // and the tip's blocks are still kept
            }
        }

        /// <summary>
        /// The summaries kept for a long window are let go once no scan has asked for that window over the last scan window
        /// of blocks: the kept window shrinks to what is still read.
        /// </summary>
        [Fact]
        public void ALongWindowNoLongerAsked_IsLetGo()
        {
            VBTCValidatorRegistry.ResetWindowForTests();
            var v = NewKey();
            Chain(0, 3_200, "w", h => h % 50 == 0 ? Validator(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, v, h) : null);
            VBTCValidatorRegistry.GetValidatorsSeenWithin(2_000, 2_000);                    // a long window, once
            var afterLong = VBTCValidatorRegistry.KeptSummariesForTests;
            Assert.True(afterLong > 1_500, $"{afterLong} kept");
            for (long h = 2_001; h <= 3_200; h++) VBTCValidatorRegistry.GetValidatorsSeenWithin(h, 100);   // only short ones
            Assert.True(VBTCValidatorRegistry.KeptSummariesForTests < 2_200, $"{VBTCValidatorRegistry.KeptSummariesForTests} kept");
            Assert.True(VBTCValidatorRegistry.KeptSummariesForTests < afterLong + 1_200);
        }
    }
}
