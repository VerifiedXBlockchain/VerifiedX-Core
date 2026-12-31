using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using VBTCService = VerifiedXCore.Bitcoin.Services.VBTCService;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.ContractTextReadCountHeight the length of the contract code a block's transactions read counts toward
    /// the block's read work, and so does code that does not parse: before it only the compile work, calls and steps of
    /// code that parses did. Driven through VerifyTX at a height, BlockValidatorService.ValidateBlock and the producer's
    /// choice (LedgerIntegrityRules.WithinContractReadBudget), with the block's real cap.
    /// </summary>
    public partial class ContractTextReadCountTests : MembershipChainTestBase
    {
        private readonly (long, long, long, long) _bodyRules = (Globals.ContractBodyLimitsHeight, Globals.ContractBodyKeySpellingHeight, Globals.TokenIconFormatHeight, Globals.V2TransferMultiHeight);
        private readonly (long, long, long, long, long, long, long, long, long, long, long, long) _prior =
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight, Globals.PathAuditRulesHeight);

        public ContractTextReadCountTests()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractBlockReadBudgetHeight = Globals.ContractReadLimitsHeight = 1;
            Globals.ContractRunLimitsHeight = Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = 1;
            Globals.PathAuditRulesHeight = 1; // as on every network before the count starts: a block hands its code its own time
            Globals.ContractBodyLimitsHeight = Globals.ContractBodyKeySpellingHeight = Globals.TokenIconFormatHeight = Globals.V2TransferMultiHeight = 1;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
        }

        public override void Dispose()
        {
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight, Globals.PathAuditRulesHeight) = _prior;
            (Globals.ContractBodyLimitsHeight, Globals.ContractBodyKeySpellingHeight, Globals.TokenIconFormatHeight, Globals.V2TransferMultiHeight) = _bodyRules;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            base.Dispose();
        }

        // ── Bodies and transactions ─────────────────────────────────────────────────────────────────────────────

        /// <summary>How often a carried body that is no vault's counts from the height, and what was counted of it below, counted so.</summary>
        private const int Reads = LedgerIntegrityRules.CarriedOtherBodyReads;
        private static long FromTheHeight(long before) => before / LedgerIntegrityRules.CarriedBodyReads * Reads;

        private static int _uids;
        private static string NewUid() => $"{System.Threading.Interlocked.Increment(ref _uids):x32}:{TimeUtil.GetTime()}";
        /// <summary>A body as a mint carries it, packed as small as it goes.</summary>
        private static string Pack(string source)
        {
            using var packed = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.SmallestSize))
                gzip.Write(System.Text.Encoding.Unicode.GetBytes(source));
            return Convert.ToBase64String(packed.ToArray());
        }

        private static string Padded(string body, int lineBreaks) => Pack(NEW29_ContractCodeTests.Source(body) + new string('\n', lineBreaks));
        private static string Plain(string uid, V minter, string description = "test fixture") => VbtcTestContracts.BuildContractData(uid, minter.Address, null, description: description);

        /// <summary>Code with a syntax error, <paramref name="lineBreaks"/> line breaks long.</summary>
        private static string Broken(int lineBreaks, string mark = "") => Pack("let broken" + mark + " = = (\n" + new string('\n', lineBreaks));

        private static VfxTx Signed(VfxTx tx, V by)
        {
            tx.FromAddress = by.Address;
            tx.Timestamp = TimeUtil.GetTime();
            tx.Fee = 0.00000100M;
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private static VfxTx Mint(string uid, string body, V by) => Signed(new VfxTx
        {
            ToAddress = by.Address, TransactionType = TransactionType.NFT_MINT,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
        }, by);

        private static VfxTx Call(string function, TransactionType type, string uid, string? body, V by, string to) => Signed(new VfxTx
        {
            ToAddress = to, TransactionType = type,
            Data = body == null
                ? JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, ToAddress = to } })
                : JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA", ToAddress = to } }),
        }, by);

        private static string Stored(string uid, string body, V owner)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address });
            return uid;
        }

        /// <summary>A payment whose Data carries <paramref name="bodies"/> as contract code: nothing runs it, every node reads it.</summary>
        private static VfxTx PaymentCarrying(V by, V to, params string[] bodies) => Signed(new VfxTx
        {
            ToAddress = to.Address, Amount = 0.1M, TransactionType = TransactionType.TX,
            Data = JsonConvert.SerializeObject(bodies.Select(b => new { Data = b })),
        }, by);

        /// <summary>The units block validation counts for these transactions in one block at <paramref name="height"/>, each judged as the block judges it.</summary>
        private static async Task<long> CountedInABlock(long height, long timestamp, params VfxTx[] txs)
        {
            using var block = ContractReadWork.BeginBlock();
            foreach (var tx in txs)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: timestamp);
                Assert.True(ok, $"{tx.TransactionType}: {why}");
            }
            return block.Units;
        }

        /// <summary>The units the producer counts for one transaction (WithinContractReadBudget's sum).</summary>
        private static long CountedByTheProducer(VfxTx tx, long height, long timestamp)
        {
            using var clock = ContractClock.ForBlock(timestamp, height);
            using var block = ContractReadWork.BeginBlock();
            using (var carried = ContractReadWork.Begin())
            {
                LedgerIntegrityRules.ContractBodyAllowed(tx, height, inBlock: true);
                return carried.Units + LedgerIntegrityRules.StoredReadUnitsAsJudged(tx, height);
            }
        }

        // ── A long body, and one that does not parse ────────────────────────────────────────────────────────────

        [Fact]
        public async Task AMintPaddedWithLineBreaks_CountsItsLength_FromTheHeight()
        {
            await Start();
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            string uid = NewUid(), padded = NewUid();
            var plain = Mint(uid, Plain(uid, Casters[0]), Casters[0]);
            var padding = Mint(padded, Padded(Plain(padded, Casters[0]), 1_000_000), Casters[0]);
            Assert.True(padding.Data!.Length < 12_000, $"a million line breaks pack into a small transaction: {padding.Data!.Length}");

            Globals.ContractTextReadCountHeight = height + 1;
            var below = await CountedInABlock(height, now, plain);
            Assert.Equal(below, await CountedInABlock(height, now, padding));                                       // as if it were the short one

            Globals.ContractTextReadCountHeight = height;
            CandidateFacts.ForgetAllForTests(); CandidateFacts.ReadRuleHeights(); // a node's rule heights are set before it reads its pool: the facts read under the old height go
            var plainUnits = await CountedInABlock(height, now, plain);
            var paddedUnits = await CountedInABlock(height, now, padding);
            Assert.True(paddedUnits > plainUnits + Reads * 1_000_000, $"{paddedUnits} against {plainUnits}");       // its line breaks, for each of its reads
            Assert.True(plainUnits < below, $"an ordinary mint counts less than before: {plainUnits} against {below}");
        }

        [Fact]
        public async Task ABlockOfPaddedMints_IsRefusedFromTheHeight_AndTheProducerMakesNone()
        {
            await Start();
            var mints = Casters.Take(3).Concat(Casters.Take(3)).Select(c => { var uid = NewUid(); return Mint(uid, Padded(Plain(uid, c), 1_000_000), c); }).ToArray();
            var tip = Globals.LastBlock;

            Globals.ContractTextReadCountHeight = tip.Height + 1;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mints)), false));
            Assert.Same(tip, Globals.LastBlock);
            var chosen = LedgerIntegrityRules.WithinContractReadBudget(mints.ToList(), tip.Height + 1, TimeUtil.GetTime());
            Assert.Equal(mints.Take(4).Select(t => t.Hash), chosen.Select(t => t.Hash));                            // what fits
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            Assert.Equal(tip.Height + 1, Tip);
        }

        [Fact]
        public async Task BelowTheHeight_ABlockOfPaddedMints_IsAcceptedAsBefore()
        {
            await Start();
            Globals.ContractTextReadCountHeight = Tip + 2;
            var mints = Casters.Take(3).Select(c => { var uid = NewUid(); return Mint(uid, Padded(Plain(uid, c), 1_000_000), c); }).ToArray();
            var tip = Tip;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mints)), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>Code that does not parse, or does not even unpack, is read by every node too: its length counts, and a transaction carrying more of it than a block holds is refused.</summary>
        [Fact]
        public async Task CodeThatDoesNotParse_CountsItsLength_AndTooMuchOfItIsRefused_FromTheHeight()
        {
            await Start();
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            var one = PaymentCarrying(Casters[0], Casters[1], Broken(1_000_000));
            var nine = PaymentCarrying(Casters[0], Casters[1], Enumerable.Range(0, 9).Select(i => Broken(1_000_000, new string('x', i + 1))).ToArray());
            var whole = Convert.FromBase64String(Broken(1_000_000));
            var cut = PaymentCarrying(Casters[0], Casters[1], Convert.ToBase64String(whole.Take(whole.Length - 9).ToArray()));

            Globals.ContractTextReadCountHeight = height + 1;
            Assert.Equal(0, await CountedInABlock(height, now, one));
            Assert.Equal(0, await CountedInABlock(height, now, nine));

            Globals.ContractTextReadCountHeight = height;
            Assert.True(await CountedInABlock(height, now, one) > Reads * 1_000_000);
            Assert.True(await CountedInABlock(height, now, cut) > Reads * 10_000);                                         // unpacked, then found broken
            long read;
            using (var work = ContractReadWork.Begin())
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(nine, blockVerify: true, blockHeight: height, blockTimestamp: now);
                Assert.False(ok);
                Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, why);
                read = work.Units;
            }
            Assert.True(read < 2 * Globals.MaxBlockContractReadWork, $"the reading stops with the body that passes the room: {read} units");
            Assert.False((await TransactionValidatorService.VerifyTX(nine)).Item1);                                 // and at admission
        }

        /// <summary>Each of them counts, however many of their messages the parser keeps.</summary>
        [Fact]
        public async Task EachSyntaxErrorCounts_HoweverManyThereAre_FromTheHeight()
        {
            await Start();
            var (height, now) = (Tip + 1, TimeUtil.GetTime());
            Globals.ContractTextReadCountHeight = height;
            Task<long> Counted(int errors, char sign) => CountedInABlock(height, now, PaymentCarrying(Casters[0], Casters[1], Pack("let a = 1\n" + new string(sign, errors))));
            foreach (var (few, many) in new[] { (500, 900), (900, 5_000), (5_000, 20_000) })
            {
                var more = await Counted(many, '§') - await Counted(few, '§') - (await Counted(many, ' ') - await Counted(few, ' '));
                Assert.True(more >= Reads * 2 * (many - few), $"{more} units for {many - few} errors more");
            }
        }

        /// <summary>
        /// Every string tried as contract code counts, one that is no base64 and one that does not unpack too: a transaction
        /// holds over a thousand, and each is tried by every node. A block holds only so many, and the producer makes no other.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task StringsThatAreNoCode_CountForEach_FromTheHeight(bool base64)
        {
            await Start();
            Globals.MaxBlockContractReadWork = 1_250_000;
            const int strings = 1_000;
            var next = 0;
            VfxTx[] Payments() => Enumerable.Range(0, 3).Select(_ => PaymentCarrying(Casters[0], Casters[1],
                Enumerable.Range(0, strings).Select(_ => base64 ? Convert.ToBase64String(BitConverter.GetBytes(++next).Take(3).ToArray()) : "!" + ++next).ToArray())).ToArray();
            var (tip, now, payments) = (Tip, TimeUtil.GetTime(), Payments());

            Globals.ContractTextReadCountHeight = tip + 2;
            Assert.Equal(0, await CountedInABlock(tip + 1, now, payments[0]));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, payments)), false));
            Assert.Equal(tip + 1, Tip);

            payments = Payments();
            var units = await CountedInABlock(tip + 2, now, payments[0]);
            Assert.Equal(Reads * strings * ContractReadWork.EachBodyUnits, units);
            Assert.Equal(units, CountedByTheProducer(payments[0], tip + 2, now));
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, payments)), false));
            Assert.Equal(tip + 1, Tip);
            var chosen = LedgerIntegrityRules.WithinContractReadBudget(payments.ToList(), tip + 2, now);
            Assert.Equal(2, chosen.Count);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            Assert.Equal(tip + 2, Tip);
        }

        // ── Stored bodies ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// What a node kept of a body before the height counts, from the height, as what a node reads there for the first time:
        /// otherwise two nodes would sum one block differently.
        /// </summary>
        [Fact]
        public async Task ABodyReadBeforeTheHeight_CountsAsOneReadAtIt()
        {
            await Start();
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            var uid = NewUid();
            Stored(uid, Padded(VbtcTestContracts.BuildContractData(uid, Casters[0].Address, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = Casters[0].Address }) },
            }), 100_000), Casters[0]);
            var burn = Call("Burn()", TransactionType.NFT_BURN, uid, null, Casters[0], Casters[0].Address);
            var update = Call("Update()", TransactionType.NFT_TX, uid, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData + " ", Casters[0], Casters[0].Address);

            Globals.ContractTextReadCountHeight = height + 1;
            var before = CountedByTheProducer(burn, height, now);                                                  // kept from here on
            CountedByTheProducer(update, height, now);
            Globals.ContractTextReadCountHeight = height;
            var (keptBurn, keptUpdate) = (CountedByTheProducer(burn, height, now), CountedByTheProducer(update, height, now));
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var twin = NewUid();                                                                                   // the V1 check keeps its answer by contract
            Stored(twin, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData, Casters[0]);
            Assert.Equal(CountedByTheProducer(Call("Burn()", TransactionType.NFT_BURN, twin, null, Casters[0], Casters[0].Address), height, now), keptBurn);
            Assert.Equal(CountedByTheProducer(update, height, now), keptUpdate);
            Assert.True(keptBurn > before + 100_000, $"{keptBurn} against {before}");
        }

        /// <summary>A stored body the V1 check only parses (it reads the clock) counts its length, once in a block.</summary>
        [Fact]
        public async Task AStoredBodyThatReadsTheClock_CountsItsLength_OnceInABlock()
        {
            await Start();
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            var body = Padded(NEW29_ContractCodeTests.WithCode(Plain(NewUid(), Casters[0]), "var passed = dateProc(\"5\")"), 500_000);
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            var burns = Casters.Take(3).Select(c => Call("Burn()", TransactionType.NFT_BURN, Stored(NewUid(), body, c), null, c, c.Address)).ToArray();

            Globals.ContractTextReadCountHeight = height + 1;
            Assert.Equal(0, await CountedInABlock(height, now, burns));
            Globals.ContractTextReadCountHeight = height;
            var one = await CountedInABlock(height, now, burns[0]);
            Assert.True(one > 500_000, $"{one}");
            Assert.Equal(one, await CountedInABlock(height, now, burns));
        }

        /// <summary>Outside a block code that reads the clock counts no less than a block will count for it, with the function it writes in front.</summary>
        [Fact]
        public void CodeThatReadsTheClock_CountsNoLessBeforeItsBlock()
        {
            var (height, now) = (Tip + 1, TimeUtil.GetTime());
            Globals.ContractTextReadCountHeight = height;
            var body = NEW29_ContractCodeTests.WithCode(Plain(NewUid(), Casters[0]), "function Dated()\n{\n" + string.Concat(Enumerable.Range(0, 60).Select(i => $"dateProc(\"{638_000_000_000_000_000L + i}\")\n")) + "}");
            long Counted(bool inBlock)
            {
                using var clock = inBlock ? ContractClock.ForBlock(now, height) : null;
                using var scope = ContractReadScope.Begin(height);
                SmartContractMain.GenerateSmartContractInMemory(body, out var units);
                return units.Counted(text: true);
            }
            Assert.InRange(Counted(inBlock: false), Counted(inBlock: true), Counted(inBlock: true) * 11 / 10);
        }

        /// <summary>
        /// The producer counts what block validation counts, for each kind of transaction that reads contract code, on both
        /// sides of the height: a producer that counted less would build a block every node refuses.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheProducerCountsAsBlockValidation_ForEachKindOfTransaction(bool rule)
        {
            await Start();
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            Globals.ContractTextReadCountHeight = rule ? height : height + 1;
            V owner = Casters[0], other = Casters[1];
            string Clocked(string uid) => NEW29_ContractCodeTests.WithCode(Plain(uid, owner), "var passed = dateProc(\"5\")");
            string minted = NewUid(), updated = NewUid(), moved = NewUid(), burned = NewUid(), clocked = NewUid();
            foreach (var uid in new[] { updated, moved, burned }) Stored(uid, Plain(uid, owner), owner);
            Stored(clocked, Clocked(clocked), owner);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = "textcount:1", OwnerAddress = "xContractOwnerNotAHolder000000002", ContractData = VbtcTestContracts.VaultContractData("textcount:1", Minter.Address, "bc1q" + new string('4', 38)),
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = owner.Address, Amount = 1.0M } },
            });
            var txs = new[]
            {
                Mint(minted, Padded(Plain(minted, owner), 50_000), owner),
                Call("Update()", TransactionType.NFT_TX, updated, Padded(Plain(updated, owner, "second"), 20_000), owner, owner.Address),
                Call("Transfer()", TransactionType.NFT_TX, moved, Plain(moved, owner), owner, other.Address),
                Call("Burn()", TransactionType.NFT_BURN, burned, null, owner, owner.Address),
                Call("Burn()", TransactionType.NFT_BURN, clocked, null, owner, owner.Address),
                PaymentCarrying(owner, other, Broken(30_000)),
                Lock(owner, "textcount:1"),
            };
            foreach (var tx in txs)
                Assert.Equal((tx.TransactionType, await CountedInABlock(height, now, tx)), (tx.TransactionType, CountedByTheProducer(tx, height, now)));
        }

        // ── What parsing a body takes ───────────────────────────────────────────────────────────────────────────

        private static string Letters(int i) { var s = ""; do { s = (char)('A' + i % 26) + s; i = i / 26 - 1; } while (i >= 0); return s; }

        /// <summary>Functions, each called by a statement just before it when <paramref name="reported"/>: the parser then reports every one as calling itself, and nothing runs the code.</summary>
        private static string Functions(int count, string mark, bool reported) =>
            string.Concat(Enumerable.Range(0, count).Select(i => mark + Letters(i)).Select(name => $"{(reported ? name + "()" : "")}function {name}(){{}}"));

        /// <summary>A payment that names a stored contract: nothing runs its code, every node parses it to tell whether it is a V1 contract.</summary>
        private static VfxTx PaymentNaming(string uid, V by, V to) => Signed(new VfxTx
        {
            ToAddress = to.Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = uid }),
        }, by);

        /// <summary>
        /// A stored body that is only parsed (it does not parse, or it reads the clock) counts what parsing it takes, as a
        /// carried one does for each of its reads: few characters can hold thousands of functions.
        /// </summary>
        [Fact]
        public async Task AStoredBodyThatIsOnlyParsed_CountsWhatParsingItTakes_AsACarriedOneDoes_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            var broken = Pack(Functions(800, "br", reported: true));
            var clocked = Pack(NEW29_ContractCodeTests.Source(NEW29_ContractCodeTests.WithCode(Plain(NewUid(), owner), "var passed = dateProc(\"5\")")) + "\n" + Functions(800, "cl", reported: false));
            foreach (var body in new[] { broken, clocked })
            {
                Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body));
                var (naming, carrying) = (PaymentNaming(Stored(NewUid(), body, owner), owner, Casters[1]), PaymentCarrying(owner, Casters[1], body));

                Globals.ContractTextReadCountHeight = height + 1;
                Assert.Equal(0, await CountedInABlock(height, now, naming));
                Globals.ContractTextReadCountHeight = height;
                var (stored, carried) = (await CountedInABlock(height, now, naming), await CountedInABlock(height, now, carrying));
                Assert.True(stored > 15_000, $"{stored} for {body.Length} packed characters");
                if (body == broken) Assert.Equal(carried, Reads * stored);
                else Assert.True(carried > Reads * stored, $"{carried} against {stored}");     // run too
                foreach (var tx in new[] { naming, carrying }) Assert.Equal(await CountedInABlock(height, now, tx), CountedByTheProducer(tx, height, now));
            }
        }

        /// <summary>
        /// Bodies stored before the limits on carried ones held count what they take too: one of far more code than a body may
        /// have now, and one the parser faults on. Neither counts more than a block holds: a transaction naming it still fits.
        /// </summary>
        [Fact]
        public async Task AStoredBodyFromBeforeTheLimits_CountsWhatParsingItTakes_AndStillFitsABlock()
        {
            await Start();
            var (height, now) = (Tip + 1, TimeUtil.GetTime());
            Globals.ContractTextReadCountHeight = height;
            var large = Pack(string.Concat(Enumerable.Repeat("a ", 300_000)) + "= = (");
            var faulted = Pack(Functions(3_000, "f", reported: false) + string.Concat(Enumerable.Range(0, 3_000).Select(i => $"f{Letters(i)}()")));
            foreach (var (body, least) in new[] { (large, 2_000_000), (faulted, 200_000) })
            {
                var units = await CountedInABlock(height, now, PaymentNaming(Stored(NewUid(), body, Casters[0]), Casters[0], Casters[1]));
                Assert.InRange(units, least, Globals.MaxBlockContractReadWork / 10 * 9);
            }
        }

        /// <summary>A block of small payments, each naming another such body, is refused from the height where they are more than it holds, and the producer makes none.</summary>
        [Fact]
        public async Task ABlockOfPaymentsNamingBodiesThatDoNotParse_IsRefusedFromTheHeight_AndTheProducerMakesNone()
        {
            await Start();
            Globals.MaxBlockContractReadWork = 1_200_000;
            var uids = Enumerable.Range(0, 8).Select(i => Stored(NewUid(), Pack(Functions(800, "p" + Letters(i), reported: true)), Casters[0])).ToList();
            VfxTx[] Payments() => uids.Select(uid => PaymentNaming(uid, Casters[0], Casters[1])).ToArray();

            var tip = Tip;
            Globals.ContractTextReadCountHeight = tip + 2;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Payments())), false));
            Assert.Equal(tip + 1, Tip);

            var payments = uids.Select(uid => PaymentNaming(uid, Casters[1], Casters[0])).ToArray();
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, payments)), false));
            Assert.Equal(tip + 1, Tip);
            var chosen = LedgerIntegrityRules.WithinContractReadBudget(payments.ToList(), tip + 2, TimeUtil.GetTime());
            Assert.InRange(chosen.Count, 1, 7);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            Assert.Equal(tip + 2, Tip);
        }

        // ── A vault the chain watches ───────────────────────────────────────────────────────────────────────────

        private static VfxTx Lock(V holder, string vault) => Signed(new VfxTx
        {
            ToAddress = holder.Address, TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
            Data = JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = "textcount-" + Guid.NewGuid().ToString("N"), Amount = 0.0003M, AmountSats = 30_000, EvmDestination = "0x" + new string('1', 40) }),
        }, holder);

        /// <summary>
        /// A vault the chain watches is never a V1 contract (created with the vault feature and no other, and its code never
        /// changes), so from the height a transaction on it takes none of the block's read work: it is not left out of a block
        /// that contract code fills; at admission none is read for it on either side. A bridge lock, which reads the code to tell what kind
        /// of vault it is, counts that read. A vault the chain does not watch is read as before.
        /// </summary>
        [Fact]
        public async Task ATransactionOnAWatchedVault_TakesNoReadWork_FromTheHeight()
        {
            await Start();
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            var (vault, _, _) = await CreateVault(height);
            Assert.True(BtcAttestBalance.IsAttestedVault(vault));
            height = Tip + 1;
            var withdrawal = Call("VBTCV2Any()", TransactionType.VBTC_V2_TRANSFER, vault, null, Casters[0], Casters[1].Address);

            bool MayReadInABlock(VfxTx tx) { using var clock = ContractClock.ForBlock(now, height); return LedgerIntegrityRules.MayReadContractCode(tx, height); }
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.True(CountedByTheProducer(withdrawal, height, now) > 0);
            Assert.True(MayReadInABlock(withdrawal));
            Assert.False(LedgerIntegrityRules.MayReadContractCode(withdrawal, height));
            Globals.ContractTextReadCountHeight = height;
            Assert.Equal(0, CountedByTheProducer(withdrawal, height, now));
            Assert.False(MayReadInABlock(withdrawal));
            Assert.False(LedgerIntegrityRules.MayReadContractCode(withdrawal, height));
            Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(withdrawal, height));
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, LedgerIntegrityRules.VbtcV1Frozen(Call("TransferCoin()", TransactionType.TKNZ_TX, vault, null, Casters[0], Casters[1].Address), height));   // V1's own functions stay refused

            var unwatched = Call("VBTCV2Any()", TransactionType.VBTC_V2_TRANSFER, Vault, null, Casters[0], Casters[1].Address);
            Assert.False(BtcAttestBalance.IsAttestedVault(Vault));
            Assert.True(CountedByTheProducer(unwatched, height, now) > 0);

            var locks = Lock(Casters[0], vault);
            Assert.True(LedgerIntegrityRules.MayReadContractCode(locks, height));
            Assert.True(CountedByTheProducer(locks, height, now) > 0);
        }

        /// <summary>
        /// No vBTC moves on a contract the chain does not watch once Bitcoin is attested, vault or not: from the height it is refused so without
        /// its code being read to tell which. Below it is refused as before.
        /// </summary>
        [Fact]
        public async Task ATransferFromAContractTheChainDoesNotWatch_IsRefusedWithoutReadingItForThat_FromTheHeight()
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (height, now, holder, to) = (Tip + 1, TimeUtil.GetTime(), Casters[0], Casters[1]);
            Globals.VbtcV1RetirementHeight = long.MaxValue;                                                         // whose own read of it counts
            var reads = 0;
            async Task<string> Refused(VfxTx tx)
            {
                (reads, SmartContractMain.DecompileForTests) = (0, _ => reads++);
                try
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: now);
                    Assert.False(ok);
                    return why;
                }
                finally { SmartContractMain.DecompileForTests = null; }
            }
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.Contains("frozen", await Refused(TransferFrom(holder, to, Watched(holder, watched: false))), StringComparison.OrdinalIgnoreCase);
            Assert.True(reads > 0);
            Globals.ContractTextReadCountHeight = height;
            var nft = NewUid();
            Stored(nft, Plain(nft, holder), holder);
            foreach (var uid in new[] { Watched(holder, watched: false), nft })
                foreach (var tx in new[] { TransferFrom(holder, to, uid), TransferFromEach(holder, to, new List<string> { Watched(holder), uid }) })
                {
                    Assert.Contains($"Contract {uid} is not a vault whose Bitcoin the chain watches.", await Refused(tx));
                    Assert.Equal(0, reads);
                }
        }

        /// <summary>
        /// A bridge exit, an unlock or a cancellation that names a contract the chain does not watch is refused so, in a block and at
        /// admission, without the code of any contract it names being read, however it names it. Below the height a block reads them as before.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, "VBTCBridgeExitToBTC()")]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, "VBTCBridgePoolUnlock()")]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_UNLOCK, "VBTCBridgeUnlock()")]
        [InlineData(TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, "VBTCWithdrawalCancel()")]
        public async Task ABridgeTransactionNamingAContractTheChainDoesNotWatch_IsRefusedWithoutReadingIt_FromTheHeight(TransactionType type, string function)
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (height, now, by) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            string Nft() { var uid = NewUid(); return Stored(uid, Plain(uid, by), by); }
            VfxTx Naming(object data) => Signed(new VfxTx { ToAddress = by.Address, TransactionType = type, Data = JsonConvert.SerializeObject(data) }, by);
            VfxTx InItself(string uid) => Naming(new { Function = function, ContractUID = uid });
            VfxTx InItsAllocations(params string[] uids) => Naming(new { Function = function, Allocations = uids.Select((uid, i) => new { LockId = $"none{i}", UnlockAmount = 0.001M, SmartContractUID = uid }) });
            var reads = 0;
            async Task<string> Refused(VfxTx tx, bool inBlock)
            {
                (reads, SmartContractMain.DecompileForTests) = (0, _ => reads++);
                try
                {
                    var (ok, why) = inBlock ? await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: now) : await TransactionValidatorService.VerifyTX(tx);
                    Assert.False(ok);
                    return why;
                }
                finally { SmartContractMain.DecompileForTests = null; }
            }
            Globals.ContractTextReadCountHeight = height + 1;
            await Refused(InItself(Nft()), inBlock: true);
            Assert.True(reads > 0);

            Globals.ContractTextReadCountHeight = height;
            Globals.VbtcV1RetirementHeight = long.MaxValue;                                                         // whose own read of it counts
            foreach (var inBlock in new[] { true, false })
            {
                var (nft, vault) = (Nft(), Watched(by, watched: false));
                var named = new List<(string, VfxTx)> { (nft, InItself(nft)), (vault, InItself(vault)) };
                if (type != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL) named.Add((nft, InItsAllocations(Watched(by), nft, vault)));
                foreach (var (uid, tx) in named)
                {
                    Assert.Contains($"Contract {uid} is not a vault whose Bitcoin the chain watches.", await Refused(tx, inBlock));
                    Assert.Equal(0, reads);
                }
            }
        }

        /// <summary>
        /// The checks of a stored contract that ask whether it is a vault and whether it is a V1 contract take one read of its code between
        /// them, which counts once, whether the node had read it before or not.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABurn_ReadsTheContractOnce_AndCountsThatRead(bool fromTheHeight)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            Globals.ContractTextReadCountHeight = fromTheHeight ? height : height + 1;
            var uid = NewUid();
            var body = Plain(uid, owner);
            Stored(uid, body, owner);
            var burn = Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address);
            var reads = 0;
            SmartContractMain.DecompileForTests = text => reads += text == body ? 1 : 0;
            try
            {
                var first = await CountedInABlock(height, now, burn);
                Assert.Equal(1, reads);
                Assert.Equal(first, await CountedInABlock(height, now, burn));
                Assert.Equal(1, reads);
                Assert.Equal(first, CountedByTheProducer(burn, height, now));
                Assert.Equal(ReadAlone(body, height, now), first);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>What one read of the stored <paramref name="body"/> counts in a block at <paramref name="height"/>.</summary>
        private static long ReadAlone(string body, long height, long timestamp)
        {
            using var clock = ContractClock.ForBlock(timestamp, height);
            using var judged = ContractReadScope.Begin(height);
            SmartContractMain.GenerateSmartContractInMemory(body, out var units);
            return units.Counted(text: height >= Globals.ContractTextReadCountHeight);
        }

        /// <summary>
        /// A vault the chain watches, holding a tenth of a Bitcoin's worth for <paramref name="holder"/>, whose code no node has read since it started,
        /// made by the block at <paramref name="madeAt"/>: before reads had a budget when not given. Its code is <paramref name="code"/>, a vault's when not given.
        /// </summary>
        private string Watched(V holder, bool watched = true, long madeAt = 0, Func<string, string>? code = null, string? otherHolder = null)
        {
            var uid = NewUid();
            var address = "bc1q" + uid[..32].PadLeft(38, '4');
            var ledger = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder.Address, Amount = 0.1M } };
            if (otherHolder != null)
                ledger.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = otherHolder, Amount = 0.1M });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, OwnerAddress = Minter.Address, MinterAddress = Minter.Address, ContractData = code?.Invoke(uid) ?? VbtcTestContracts.VaultContractData(uid, Minter.Address, address),
                SCStateTreiTokenizationTXes = ledger,
            });
            if (watched)
                BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = uid[..32], SmartContractUID = uid, DepositAddress = address, KeyUID = uid, Holders = new List<string> { Minter.Address }, MinSigners = 1, CreatedAtVfxHeight = madeAt });
            Assert.Equal(watched, BtcAttestBalance.IsAttestedVault(uid));
            return uid;
        }

        private static VfxTx TransferFromEach(V by, V to, IReadOnlyList<string> vaults) => Signed(new VfxTx
        {
            ToAddress = to.Address, TransactionType = TransactionType.VBTC_V2_TRANSFER,
            Data = JsonConvert.SerializeObject(new
            {
                Function = "TransferVBTCMultiV2()", FromAddress = by.Address, ToAddress = to.Address, TotalAmount = 0.01M * vaults.Count,
                Inputs = vaults.Select(uid => new { SCUID = uid, Amount = 0.01M }),
            }),
        }, by);

        private static VfxTx TransferFrom(V by, V to, string vault) => Signed(new VfxTx
        {
            ToAddress = to.Address, TransactionType = TransactionType.VBTC_V2_TRANSFER,
            Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = by.Address, ToAddress = to.Address, Amount = 0.01M }),
        }, by);

        [Fact]
        public async Task RestTurns_AWithdrawalHasItsOwnTurnOnTheSameVault()
        {
            await Start();
            var (priorCheck, priorHeight) = (TransactionData.FullCheckingForTests, Globals.BitcoinAttestationHeight);
            try
            {
                Globals.BitcoinAttestationHeight = Globals.ContractTextReadCountHeight = 1;
                var (holder, from, to) = (Casters[0], Casters[1], Casters[2]);
                var vault = Watched(holder, madeAt: Tip, otherHolder: from.Address);
                var transfer = TransferFrom(holder, to, vault);
                var withdrawal = Signed(new VfxTx
                {
                    ToAddress = from.Address, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault,
                        BTCAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", Amount = 0.01M, FeeRate = 10 }),
                }, from);
                foreach (var tx in new[] { transfer, withdrawal })
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                    tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                    Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out why), why);
                }
                var checks = new List<string>();
                TransactionData.FullCheckingForTests = tx => checks.Add(tx.Hash);
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                    Assert.Equal(2, (await TransactionData.ProcessTxPool()).Count);
                Assert.Equal(new[] { withdrawal.Hash, transfer.Hash }, checks);
            }
            finally { (TransactionData.FullCheckingForTests, Globals.BitcoinAttestationHeight) = (priorCheck, priorHeight); }
        }

        [Fact]
        public async Task RestTurns_ASecondMintIsCheckedBeforeTheSecondWatchedTransfer()
        {
            await Start();
            var (priorCheck, priorHeight) = (TransactionData.FullCheckingForTests, Globals.BitcoinAttestationHeight);
            try
            {
                Globals.BitcoinAttestationHeight = Globals.ContractTextReadCountHeight = 1;
                var checks = new List<TransactionType>();
                foreach (var mint in new[] { false, false, true, true })
                {
                    var sender = NewKey();
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 100M, Nonce = 0 });
                    var uid = mint ? NewUid() : Watched(sender, madeAt: Tip);
                    var tx = mint ? Mint(uid, Plain(uid, sender), sender) : TransferFrom(sender, Casters[1], uid);
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                    tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                    Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out why), why);
                    Assert.Equal(mint, CandidateFacts.Of(tx).MayReadCode);
                }
                TransactionData.FullCheckingForTests = tx => checks.Add(tx.TransactionType);
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                    Assert.Equal(4, (await TransactionData.ProcessTxPool()).Count);
                Assert.Equal(new[] { TransactionType.NFT_MINT, TransactionType.VBTC_V2_TRANSFER,
                    TransactionType.NFT_MINT, TransactionType.VBTC_V2_TRANSFER }, checks);
            }
            finally { (TransactionData.FullCheckingForTests, Globals.BitcoinAttestationHeight) = (priorCheck, priorHeight); }
        }

        /// <summary>
        /// What a transfer names is known to be a vault without its code being read: a block of transfers from many vaults the chain watches,
        /// none of them read by the node before, runs no contract code, and is judged and applied as before. Below the height each is read.
        /// </summary>
        [Fact]
        public async Task ATransferFromManyWatchedVaults_RunsNoCode_FromTheHeight()
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (tip, holder, to) = (Tip, Casters[0], Casters[1]);
            const int each = 5;
            var vaults = new List<string>();
            VfxTx[] Transfers()
            {
                vaults = Enumerable.Range(0, each).Select(_ => Watched(holder)).Append(Watched(Casters[2])).ToList();
                return new[] { TransferFromEach(holder, to, vaults.Take(each).ToList()), TransferFrom(Casters[2], to, vaults[each]) };
            }
            var reads = 0;
            async Task Taken(int expected, VfxTx[] transfers)
            {
                var before = Tip;
                (reads, SmartContractMain.DecompileForTests) = (0, _ => reads++);
                try { Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, transfers)), false)); }
                finally { SmartContractMain.DecompileForTests = null; }
                Assert.Equal((before + 1, expected == 0), (Tip, reads == 0));
                Assert.True(reads >= expected, $"{reads}");
                Assert.Equal(0.01M * (each + 1), vaults.Sum(uid => VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(uid), to.Address)));
            }
            Globals.ContractTextReadCountHeight = tip + 2;
            await Taken(each + 1, Transfers());
            var transfers = Transfers();
            Assert.All(transfers, t => Assert.Equal(0, CountedByTheProducer(t, tip + 2, TimeUtil.GetTime())));
            await Taken(0, transfers);
        }

        /// <summary>
        /// Between the height reads have a budget from and the one their text counts from, the judgement and the apply of a creation could read
        /// the same code differently. A vault made there is held to its code from the second height on: where a judged read finds the vault on
        /// record in it, its vBTC moves as before; where it finds none, or another address, or takes more than a read may, the vault is frozen,
        /// in a block and at admission. Its code is read for that once, at admission as any other read there, and counted for the sender. One
        /// made before the first height, or from the second, is not read.
        /// </summary>
        [Fact]
        public async Task AVaultMadeBetweenTheReadHeights_IsFrozenFromTheSecond_UnlessItsCodeReadsAsTheVaultOnRecord()
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (holder, to, height) = (Casters[0], Casters[1], Tip + 1);
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height);
            var reads = 0;
            async Task<(bool Ok, string Why)> Judged(VfxTx tx, bool inBlock)
            {
                (reads, SmartContractMain.DecompileForTests) = (0, _ => reads++);
                try
                {
                    return inBlock ? await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: TimeUtil.GetTime()) : await TransactionValidatorService.VerifyTX(tx);
                }
                finally { SmartContractMain.DecompileForTests = null; }
            }
            VfxTx[] MovingItsVbtc(string vault, V from) => new[]
            {
                TransferFrom(from, to, vault), TransferFromEach(from, to, new List<string> { Watched(from), vault }),
                Signed(new VfxTx
                {
                    ToAddress = from.Address, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", Amount = 0.01M, FeeRate = 10 }),
                }, from),
                Lock(from, vault),
            };

            foreach (var madeAt in new[] { height - 2, height })
                foreach (var tx in MovingItsVbtc(Watched(holder, madeAt: madeAt), holder).Take(3))
                    foreach (var inBlock in new[] { true, false })
                    {
                        var (ok, why) = await Judged(tx, inBlock);
                        Assert.True(ok, why);
                        Assert.Equal(0, reads);
                    }

            var sound = Watched(holder, madeAt: height - 1);
            foreach (var first in new[] { true, false })
                foreach (var inBlock in new[] { true, false })
                {
                    var (ok, why) = await Judged(TransferFrom(holder, to, sound), inBlock);
                    Assert.True(ok, why);
                    Assert.Equal(first && inBlock ? 1 : 0, reads);
                }
            foreach (var tx in MovingItsVbtc(sound, holder))
                foreach (var inBlock in new[] { true, false })
                {
                    var (ok, why) = await Judged(tx, inBlock);
                    Assert.True(ok, $"{tx.TransactionType}, in a block: {inBlock}: {why}");
                }

            foreach (var code in new Func<string, string>[]
            {
                uid => CatchesALimit(uid, Minter.Address), uid => Plain(uid, Minter), uid => VbtcTestContracts.VaultContractData(uid, Minter.Address, "bc1q" + new string('7', 38)),
            })
            {
                var from = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from.Address, Balance = 100M, Nonce = 0 });
                var unsound = Watched(from, madeAt: height - 1, code: code);
                foreach (var tx in MovingItsVbtc(unsound, from))
                    foreach (var inBlock in new[] { false, true })
                    {
                        var (ok, why) = await Judged(tx, inBlock);
                        Assert.False(ok, $"{tx.TransactionType}, in a block: {inBlock}");
                        Assert.Contains($"The code of contract {unsound} does not read as the vault whose Bitcoin the chain watches", why);
                        Assert.True(reads <= 1);
                    }
                Assert.True(ContractAdmissionReads.UnitsOf(from.Address) > 0);
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, TransferFrom(from, to, unsound))), false));
                Assert.Equal((height - 1, 0M), (Tip, VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(unsound), to.Address)));
            }

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, TransferFrom(holder, to, sound))), false));
            Assert.Equal((height, 0.01M), (Tip, VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(sound), to.Address)));
        }

        /// <summary>
        /// A fault of this node while it reads the code of a vault made between the two heights (its disk, its memory) says nothing of the code:
        /// the transaction is not judged then, and is once the code reads. So it is when something else met the fault first.
        /// </summary>
        [Theory]
        [InlineData("text")]
        [InlineData("run")]
        [InlineData("text, read by another rule")]
        [InlineData("text, once the code has run")]
        public async Task AFaultOfThisNodeWhileItReadsAVaultsCode_DoesNotFreezeTheVault(string where)
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (holder, to, height) = (Casters[0], Casters[1], Tip + 1);
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height);
            foreach (var fault in new Func<Exception>[] { () => new OutOfMemoryException(), () => new System.IO.IOException("the disk") })
                foreach (var inBlock in new[] { true, false })
                {
                    var vault = Watched(holder, madeAt: height - 1);
                    var code = SmartContractStateTrei.GetSmartContractState(vault)!.ContractData;
                    var faults = 0;
                    void Fails(string body) { if (body == code) { faults++; throw fault(); } }
                    Task<(bool, string)> Judged() => inBlock
                        ? TransactionValidatorService.VerifyTX(TransferFrom(holder, to, vault), blockVerify: true, blockHeight: height, blockTimestamp: TimeUtil.GetTime())
                        : TransactionValidatorService.VerifyTX(TransferFrom(holder, to, vault));
                    void FailsFromNow(string body) { if (body == code && faults++ == 0) { LedgerIntegrityRules.ForgetStoredFeatureReads(); LedgerIntegrityRules.ParseFactsForTests = Fails; } }
                    if (where == "run") SmartContractMain.DecompileForTests = Fails;
                    else if (where.EndsWith("run")) SmartContractMain.DecompileForTests = FailsFromNow;
                    else LedgerIntegrityRules.ParseFactsForTests = Fails;
                    try
                    {
                        if (where.EndsWith("rule")) Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(code));
                        else if (where.EndsWith("has run")) await Xunit.Record.ExceptionAsync(Judged);                          // judged or not, no wrong answer is kept
                        else await Assert.ThrowsAnyAsync<Exception>(Judged);
                    }
                    finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; }
                    Assert.True(faults > 0);
                    var (ok, why) = await Judged();
                    Assert.True(ok, $"{where}, in a block: {inBlock}: {why}");
                }
        }

        /// <summary>
        /// A transfer or withdrawal the wallet or its API plans draws on no vault frozen for its code, whose part would have the whole of it
        /// refused, and one the caller plans is told so.
        /// </summary>
        [Fact]
        public async Task WhatTheWalletPlans_PassesOverAVaultFrozenForItsCode()
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (holder, height) = (NewKey(), Tip + 1);
            var frozen = Watched(holder, madeAt: height - 1, code: uid => VbtcTestContracts.VaultContractData(uid, Minter.Address, "bc1q" + new string('8', 38)));
            var sound = Watched(holder, madeAt: height - 1);
            async Task PlannedFrom(decimal amount, bool enough, params string[] vaults)
            {
                var (transferred, _, inputs) = await VBTCService.BuildTransferAllocationPlan(holder.Address, amount);
                var (withdrawn, _, outputs) = await VBTCService.BuildWithdrawalAllocationPlan(holder.Address, amount);
                Assert.Equal((enough, enough), (transferred, withdrawn));
                foreach (var plan in new[] { inputs.Select(a => a.SCUID), outputs.Select(a => a.SCUID) }) Assert.Equal(vaults.OrderBy(v => v), plan.OrderBy(v => v));
            }
            Task<(bool Ok, string Error)> Preflight(params string[] vaults) => VBTCService.ValidateTransferAllocations(holder.Address,
                vaults.Select(uid => new VerifiedXCore.Bitcoin.Models.VBTCV2MultiTransferInput { SCUID = uid, Amount = 0.01M }).ToList(), 0.01M * vaults.Length);
            Task<(bool Ok, string Error)> WithdrawalPreflight(params string[] vaults) => VBTCService.ValidateWithdrawalAllocations(holder.Address,
                vaults.Select(uid => new VerifiedXCore.Bitcoin.Models.VBTCV2MultiWithdrawalInput { SCUID = uid, Amount = 0.01M }).ToList(), 0.01M * vaults.Length, 10);

            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height + 1);
            await PlannedFrom(0.15M, enough: true, sound, frozen);
            Assert.Equal((true, ""), await Preflight(sound, frozen));
            Assert.Equal((true, ""), await WithdrawalPreflight(sound, frozen));

            Globals.ContractTextReadCountHeight = height;
            await PlannedFrom(0.05M, enough: true, sound);
            await PlannedFrom(0.15M, enough: false, sound);                                                        // more than the sound one holds
            Assert.Equal((true, ""), await Preflight(sound));
            Assert.Equal((false, $"No vBTC can be transferred from {frozen}: the vault is frozen."), await Preflight(sound, frozen));
            Assert.Equal((true, ""), await WithdrawalPreflight(sound));
            Assert.Equal((false, $"No vBTC can be withdrawn from {frozen}: the vault is frozen."), await WithdrawalPreflight(sound, frozen));
        }

        /// <summary>The code with a feature list that is not a number, so every read of it fails at its end.</summary>
        private static string FailsAtItsEnd(string body)
        {
            var source = NEW29_ContractCodeTests.Source(body);
            var failing = System.Text.RegularExpressions.Regex.Replace(source, @"(function GetNFTFeatures\(\) : string\s*\{\s*return )Features", "$1\"none\"");
            Assert.NotEqual(source, failing);
            return Pack(failing);
        }

        /// <summary>
        /// At admission the code of a vault made between the two heights is read in a place and for the sender also when the transaction names
        /// the vault's lock and not the vault, and where what it says after that lock cannot be read. So is code that fails, which is read
        /// again each time it is asked about.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_UNLOCK, "\"LockId\":\"{0}\"", false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, "\"LockId\":\"{0}\"", false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, "\"LockId\":\"{0}\"", false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_UNLOCK, "\"LockId\":\"{0}\"", true)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, "\"Allocations\":[{{\"LockId\":\"{0}\"}}]", false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_UNLOCK, "\"Allocations\":[{{\"LockId\":\"{0}\"}},null]", false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, "\"Allocations\":[{{\"LockId\":\"{0}\"}},null]", false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, "\"Allocations\":[{{\"LockId\":\"{0}\"}},null]", false)]
        public async Task ATransactionThatNamesALockOnly_HasItsVaultsCodeReadInAPlace_ForItsSender(TransactionType type, string naming, bool codeFails)
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (by, height) = (NewKey(), Tip + 1);
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = by.Address, Balance = 100M, Nonce = 0 });
            var vault = Watched(Casters[0], madeAt: height - 1, code: codeFails ? uid => FailsAtItsEnd(VbtcTestContracts.VaultContractData(uid, Minter.Address, "bc1q" + new string('8', 38))) : uid => CatchesALimit(uid, Minter.Address));
            var lockId = Guid.NewGuid().ToString("N");
            VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GetCollection().Insert(new VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState
            {
                LockId = lockId, SmartContractUID = vault, OwnerAddress = by.Address, Amount = 0.01M, AmountSats = 1_000_000, EvmDestination = "0x" + new string('1', 40),
            });
            var tx = Signed(new VfxTx { ToAddress = by.Address, TransactionType = type, Data = "{\"Function\":\"Any()\"," + string.Format(naming, lockId) + "}" }, by);

            var (reads, inNoPlace) = (0, 0);
            var placesTaken = typeof(ContractAdmissionReads).GetField("_reading", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            SmartContractMain.DecompileForTests = _ => { reads++; if ((int)placesTaken.GetValue(null)! == 0) inNoPlace++; };
            var held = new List<ContractAdmissionReads>();
            var wait = ContractAdmissionReads.PlaceWaitMs;
            try
            {
                for (var i = 0; i < ContractAdmissionReads.Places; i++)
                {
                    var (other, uid) = (NewKey(), NewUid());
                    held.Add(ContractAdmissionReads.For(Mint(uid, Plain(uid, other), other), admission: true, height, out _)!);
                    await held[^1].EnterAsync();
                }
                ContractAdmissionReads.PlaceWaitMs = 20;
                await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(tx));             // every place is taken
                Assert.Equal((0, 0L), (reads, ContractAdmissionReads.UnitsOf(by.Address)));
                held.ForEach(h => h.Dispose());
                held.Clear();
                Assert.Equal((false, $"The code of contract {vault} does not read as the vault whose Bitcoin the chain watches. No vBTC can be transferred, withdrawn or bridged from it."),
                    await TransactionValidatorService.VerifyTX(tx));
                Assert.Equal((codeFails ? 2 : 1, 0), (reads, inNoPlace));
                Assert.True(ContractAdmissionReads.UnitsOf(by.Address) > 0);
            }
            finally { SmartContractMain.DecompileForTests = null; ContractAdmissionReads.PlaceWaitMs = wait; held.ForEach(h => h.Dispose()); }
        }

        /// <summary>
        /// A transfer from many vaults made between the two heights has their code read a turn at a time at admission: what one turn read is
        /// counted for the sender before the next begins, and once its allowance is used up no more is read.
        /// </summary>
        [Fact]
        public async Task ATransferFromManyVaultsMadeBetweenTheReadHeights_HasTheirCodeReadATurnAtATime()
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (to, height) = (Casters[1], Tip + 1);
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height);
            var prior = (ContractAdmissionReads.MostUnitsPerTurn, ContractAdmissionReads.MostUnitsPerSender);
            V holder = null!;
            VfxTx FromFive()
            {
                holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                return TransferFromEach(holder, to, Enumerable.Range(0, 5).Select(_ => Watched(holder, madeAt: height - 1)).ToList());
            }
            var counted = new List<long>();
            SmartContractMain.DecompileForTests = _ => counted.Add(ContractAdmissionReads.UnitsOf(holder.Address));
            try
            {
                ContractAdmissionReads.MostUnitsPerTurn = 1;
                Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(FromFive()));
                Assert.Equal(5, counted.Distinct().Count());
                Assert.Equal((5, 0L), (counted.Count, counted[0]));
                Assert.Equal(counted.OrderBy(units => units), counted);

                counted.Clear();
                ContractAdmissionReads.MostUnitsPerSender = 1;
                await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(FromFive()));
                Assert.Single(counted);
            }
            finally { SmartContractMain.DecompileForTests = null; (ContractAdmissionReads.MostUnitsPerTurn, ContractAdmissionReads.MostUnitsPerSender) = prior; }
        }

        /// <summary>
        /// A producer's pass over its pool waits for no place and asks nobody's allowance when it meets a vault made between the two heights
        /// whose code this node has yet to read, as when the transactions were pooled before the second height: good ones are taken, a frozen
        /// vault's is not.
        /// </summary>
        [Fact]
        public async Task TheProducersPass_ReadsAVaultMadeBetweenTheReadHeights_InNoPlace()
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            var (to, height) = (Casters[1], Tip + 1);
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height + 1);
            async Task<VfxTx> Pooled(Func<string, string>? code)
            {
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                var tx = TransferFrom(holder, to, Watched(holder, madeAt: height - 1, code: code));
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, why);
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out why), why);
                return tx;
            }
            var good = new[] { await Pooled(null), await Pooled(null) };
            var frozen = await Pooled(uid => CatchesALimit(uid, Minter.Address));
            ContractAdmissionReads.ChargeRefused(good[1].FromAddress, ContractAdmissionReads.MostUnitsPerSender);             // its sender has no allowance left

            Globals.ContractTextReadCountHeight = height;                                                               // the block now made is the height's
            var held = new List<ContractAdmissionReads>();
            try
            {
                for (var i = 0; i < ContractAdmissionReads.Places; i++)
                {
                    var (other, uid) = (NewKey(), NewUid());
                    held.Add(ContractAdmissionReads.For(Mint(uid, Plain(uid, other), other), admission: true, height, out _)!);
                    await held[^1].EnterAsync();
                }
                var clock = System.Diagnostics.Stopwatch.StartNew();
                List<VfxTx> chosen;
                using (ContractClock.ForBlock(TimeUtil.GetTime(), height)) chosen = await TransactionData.ProcessTxPool();
                Assert.Equal(good.Select(tx => tx.Hash).OrderBy(h => h), chosen.Select(tx => tx.Hash).OrderBy(h => h));
                Assert.True(clock.ElapsedMilliseconds < ContractAdmissionReads.PlaceWaitMs, $"{clock.ElapsedMilliseconds} ms");
                Assert.All(good, tx => Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash)));
                Assert.Null(TransactionData.GetPool().FindOne(x => x.Hash == frozen.Hash));
            }
            finally { held.ForEach(h => h.Dispose()); }
        }

        /// <summary>
        /// The code of the vaults made between the two heights is read before a block asks: ahead of the second height, those made since at the
        /// next pass, and after a start past it. A block at the height then runs none of it, and judges as one that does. A fault of the node
        /// ends nothing: it is read at a later pass. A network with no height in between has nothing to read.
        /// </summary>
        [Fact]
        public async Task TheCodeOfVaultsMadeBetweenTheReadHeights_IsReadBeforeABlockAsks()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            Globals.BitcoinAttestationHeight = 1;
            var (holder, to, height, every) = (Casters[0], Casters[1], Tip + 1, BtcLegacyFreeze.ReadAheadEveryMs);
            var read = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            static string CodeOf(string uid) => SmartContractStateTrei.GetSmartContractState(uid)!.ContractData;
            async Task<bool> Taken(string vault) => (await TransactionValidatorService.VerifyTX(TransferFrom(holder, to, vault), blockVerify: true, blockHeight: height, blockTimestamp: TimeUtil.GetTime())).Item1;
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (height - 1, height + 1);
            var (sound, unsound) = (Watched(holder, madeAt: height - 1), Watched(holder, madeAt: height, code: uid => CatchesALimit(uid, Minter.Address)));
            var (older, later) = (Watched(holder, madeAt: height - 2), Watched(holder, madeAt: height + 1));
            var (faults, inNoUnit) = (0, 0);
            SmartContractMain.DecompileForTests = body =>
            {
                if (DbBackgroundWork.InsideForTests == 0) inNoUnit++;
                if (faults++ == 0) throw new System.IO.IOException("the disk");
                read.AddOrUpdate(body, 1, (_, n) => n + 1);
            };
            BtcLegacyFreeze.ReadAheadEveryMs = 20;
            try
            {
                async Task Until(Func<bool> done) { for (var i = 0; i < 1_000 && !done(); i++) await Task.Delay(10); Assert.True(done()); }
                var ahead = Task.Run(BtcLegacyFreeze.KeepReadAheadAsync);
                bool Known(string vault) => !BtcLegacyFreeze.HasCodeToRead(vault, height + 1);
                await Until(() => Known(sound) && Known(unsound));
                var made = Watched(holder, madeAt: height);
                await Until(() => Known(made));
                Assert.False(ahead.IsCompleted);                                                                    // the height is not reached: more may be made
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
                height++;                                                                                           // the next block is the height's
                Assert.Equal(new[] { true, true, false, true, true }, new[] { await Taken(sound), await Taken(made), await Taken(unsound), await Taken(older), await Taken(later) });
                Assert.Equal(new[] { CodeOf(sound), CodeOf(unsound), CodeOf(made) }.ToHashSet(), read.Keys.ToHashSet());
                Assert.All(read.Values, times => Assert.Equal(1, times));
                Assert.Equal(0, inNoUnit);                                                                          // a close of the stores waits for each
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
                await ahead.WaitAsync(TimeSpan.FromSeconds(10));

                await Task.Run(BtcLegacyFreeze.KeepReadAheadAsync).WaitAsync(TimeSpan.FromSeconds(10));               // a start past the height
                Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight;
                await BtcLegacyFreeze.KeepReadAheadAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(3, read.Count);
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                BtcLegacyFreeze.ReadAheadEveryMs = every;
                Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight;                                  // ends one still going
            }
        }

        /// <summary>
        /// From the second height on the read ahead ends once a pass has read every vault. One it could not read, for a fault of the node or
        /// because the stores were being closed, or did not find, because the state was being restored, is read at a later pass, not left to
        /// the first block that asks.
        /// </summary>
        [Theory]
        [InlineData("fault")]
        [InlineData("close")]
        [InlineData("restore")]
        [InlineData("restore, begun at the first read")]
        [InlineData("restore, begun at the last read")]
        public async Task WhatTheReadAheadMissedPastTheHeight_IsReadAtTheNextPass(string missed)
        {
            await Start();
            Globals.BitcoinAttestationHeight = 1;
            StateTreiStatusService.SetSynced(Tip);
            var (holder, every, closing, restoring) = (Casters[0], BtcLegacyFreeze.ReadAheadEveryMs, missed == "close", missed.StartsWith("restore"));
            (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (Tip - 1, Tip);                       // the second height is reached
            var (first, second) = (Watched(holder, madeAt: Tip - 1), Watched(holder, madeAt: Tip - 1));
            var (failing, code, faults, reads) = (missed == "fault", SmartContractStateTrei.GetSmartContractState(first)!.ContractData, 0, 0);
            var readMeanwhile = missed is "close" or "restore" ? 0 : missed.EndsWith("last read") ? 2 : 1;
            SmartContractMain.DecompileForTests = body =>
            {
                if (Volatile.Read(ref failing) && body == code) { Interlocked.Increment(ref faults); throw new System.IO.IOException("the disk"); }
                if (missed.EndsWith("read") && Volatile.Read(ref reads) == readMeanwhile - 1) StateIsWiped();
                Interlocked.Increment(ref reads);                                                                        // counted once it is wiped: the test goes on then
            };
            BtcLegacyFreeze.ReadAheadEveryMs = missed == "restore" ? 0 : 20;                                             // the restore ends in the middle of a pass
            bool Unread(string vault) => BtcLegacyFreeze.HasCodeToRead(vault, Tip);
            var rows = new[] { first, second }.Select(vault => BtcAttestStore.ScriptRowsForVault(vault).Single()).ToList();
            void StateIsWiped() { StateTreiStatusService.SetFailed("a snapshot restore is copying the state"); BtcAttestStore.WipeAll(); }
            if (missed == "restore") StateIsWiped();
            Task ahead;
            try
            {
                using (closing ? DbBackgroundWork.BeginClose() : default(IDisposable))
                {
                    ahead = Task.Run(BtcLegacyFreeze.KeepReadAheadAsync);
                    bool Passes(int i) => missed == "fault" ? Volatile.Read(ref faults) >= 3 && Volatile.Read(ref reads) >= readMeanwhile : i > 20 && Volatile.Read(ref reads) >= readMeanwhile;
                    for (var i = 0; i < 1_000 && !Passes(i) && !ahead.IsCompleted; i++) await Task.Delay(10);
                    Assert.Equal((false, readMeanwhile), (ahead.IsCompleted, Volatile.Read(ref reads)));
                }
                if (restoring) { rows.ForEach(row => BtcAttestStore.SaveScript(row)); StateTreiStatusService.SetSynced(Tip); }
                Volatile.Write(ref failing, false);
                await ahead.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal((false, false, 2), (Unread(first), Unread(second), Volatile.Read(ref reads)));
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                BtcLegacyFreeze.ReadAheadEveryMs = every;
                Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight;                                  // ends one still going
            }
        }

        /// <summary>A royalty contract with 25 dated states and 25 more assets, and a token when <paramref name="token"/>: the largest the node's own code writes.</summary>
        internal static string Largest(string uid, string minter, bool token, int properties, int each, int description)
        {
            var states = Enumerable.Range(1, 25).Select(i => new EvolvingFeature
            {
                EvolutionState = i, Name = "state" + i, Description = "state " + i + " " + new string('e', each), IsDynamic = true, EvolveDate = new DateTime(2025, 1, 1).AddDays(i),
                Properties = Enumerable.Range(0, properties).ToDictionary(k => "property" + k, k => "value " + i * k),
                SmartContractAsset = new SmartContractAsset { Name = "asset" + i + ".png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
            }).ToList();
            var assets = Enumerable.Range(1, 25).Select(i => new MultiAssetFeature { AssetId = Guid.NewGuid(), AssetAuthorName = "artist", FileName = "extra" + i + ".png", Location = "Asset Folder", Extension = ".png", FileSize = 2000 + i }).ToList();
            var features = new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = minter }) },
                new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(states) },
                new() { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(assets) },
            };
            if (token) features.Insert(1, new() { FeatureName = FeatureName.Token, FeatureFeatures = new TokenFeature { TokenName = "tok", TokenTicker = "TK", TokenDecimalPlaces = 2, TokenSupply = 5 } });
            return VbtcTestContracts.BuildContractData(uid, minter, features, description: new string('d', description));
        }

        /// <summary>The largest contract the node writes, made, evolved or rewritten, is admitted, and fits what one block's producer takes.</summary>
        [Theory]
        [InlineData(false, 2, 40, 500)]
        [InlineData(true, 2, 40, 500)]
        [InlineData(false, 60, 6_000, 20_000)]
        [InlineData(true, 60, 6_000, 20_000)]
        public async Task TheLargestContractTheNodeWrites_StillFitsABlock(bool token, int properties, int each, int description)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            Globals.ContractTextReadCountHeight = height;
            var (minted, stored) = (NewUid(), NewUid());
            Stored(stored, Largest(stored, owner.Address, token, properties, each, description), owner);
            foreach (var tx in new[]
            {
                Mint(minted, Largest(minted, owner.Address, token, properties, each, description), owner),
                Call("Evolve()", TransactionType.NFT_TX, stored, SmartContractStateTrei.GetSmartContractState(stored)!.ContractData + " ", owner, owner.Address),
                Call("Update()", TransactionType.NFT_TX, stored, SmartContractStateTrei.GetSmartContractState(stored)!.ContractData + " ", owner, owner.Address),
            })
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, $"{tx.Data![..60]}: {why}");
                Assert.InRange(await CountedInABlock(height, now, tx), 1, Globals.MaxBlockContractReadWork / 10 * 9);
                Assert.Single(LedgerIntegrityRules.WithinContractReadBudget(new List<VfxTx> { tx }, height, now));
            }
        }

        // ── What the code returns, and what its runs do ─────────────────────────────────────────────────────────

        /// <summary>A variable of code holding <paramref name="unit"/> over and over, <paramref name="characters"/> of it at least and less than twice that.</summary>
        private static string Text(string name, string unit, int characters)
        {
            var (code, length) = ($"var {name} = \"{unit}\"\n", unit.Length);
            for (; length < characters; length *= 2) code += $"{name} = {name} + {name}\n";
            return code;
        }

        /// <summary>
        /// Code that names <paramref name="features"/> as its feature list and gives <paramref name="characters"/> of text or more from every
        /// function a reader of a feature calls, or as much as that feature's reading takes.
        /// </summary>
        private static string Returning(string uid, V minter, string features, int characters, string more = "", string unit = "|->") =>
            ReturningText(uid, minter.Address, features, characters, more, unit);

        internal static string ReturningText(string uid, string minter, string features, int characters, string more = "", string unit = "|->") => Pack($@"{Text("Big", unit, characters)}
let SmartContractUID = ""{uid}""
let Name = ""n""
let Description = ""d""
let MinterAddress = ""{minter}""
let MinterName = ""m""
let FileSize = 0
let FileName = ""f""
let AssetAuthorName = ""a""
let SCVersion = 1
let Properties = ""a:b""
let AssetName = ""a""
let AssetTicker = ""t""
let DepositAddress = ""d""
let TokenizationVersion = 2
let RequiredThreshold = 51
let ProofBlockHeight = 1
let MultiAssetCount = 2
let EvolveDynamic = false
let EvolveStateAProperties = ""a:"" + Big
let EvolveStateBProperties = ""a:"" + Big
function GetNFTId() : string {{ return SmartContractUID }}
function GetNFTFeatures() : string {{ return ""{features}"" }}
function NftMain(q : string) : string
{{
    if q == ""getroyaltydata"" {{ return ""0|->0.05|->{minter}|->"" + Big }}
    return ""x""
}}
function GetTokenDetails() : any {{ return getTokenDetails(Big, ""T"", 2, 1, false, false, ""0"", ""0"") }}
function GetPublicKeyProofs() : string {{ return Big }}
function GetImageBase() : string {{ return Big }}
function GetFrostGroupPublicKey() : string {{ return ""k"" }}
function GetCeremonyId() : string {{ return ""c"" }}
function GetValidatorSnapshot() : string {{ return Big }}
function GetDKGProof() : string {{ return Big }}
function GetIsStC() : string {{ return ""false"" }}
function GetLinkedContractUID() : string {{ return """" }}
function MultiAssetA() : string {{ return ""f|->1|->a|->"" + Big }}
function MultiAssetB() : string {{ return ""f|->1|->a|->"" + Big }}
function EvolveStates() : int {{ return 2 }}
function GetCurrentEvolveState() : string {{ return ""{{*0}}"" }}
function EvolveStateA() : string {{ return ""1|->n|->d|->|->|->x|->"" + Big }}
function EvolveStateB() : string {{ return ""2|->n|->d|->|->|->x|->"" + Big }}
{more}");

        private static string Times(int count, FeatureName feature) => string.Join(":", Enumerable.Repeat((int)feature, count));

        public static IEnumerable<object[]> EveryFeature() => Enum.GetValues<FeatureName>().Select(f => new object[] { f });

        /// <summary>
        /// The node works through the text a contract's code gives it once for each entry of the feature list, whatever the feature:
        /// each time counts, from the height. A feature nothing is read for costs nothing more. A new feature's functions belong in
        /// <see cref="Returning"/>.
        /// </summary>
        [Theory]
        [MemberData(nameof(EveryFeature))]
        public async Task TextTheCodeReturns_CountsForEachEntryOfTheFeatureList_FromTheHeight(FeatureName feature)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int characters = 50_000, more = 4;
            // Named together with one the reader passes over: a list of one is read by code of its own (the last case).
            string One(string features) => Returning(NewUid(), owner, features, characters);
            var (once, again, alone) = (One(Times(1, feature) + ":999"), One(Times(1 + more, feature) + ":999"), One(Times(1, feature)));
            int Read(string body) => SmartContractMain.GenerateSmartContractInMemory(body).Features!.Count(f => f.FeatureName == feature);
            var isRead = Read(once) == 1;
            Assert.Equal(isRead ? (1, 1 + more, 1) : (0, 0, 0), (Read(once), Read(again), Read(alone)));

            async Task<long> Units(string body) => await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], body));
            Globals.ContractTextReadCountHeight = height + 1;
            var before = (Once: await Units(once), Again: await Units(again), Alone: await Units(alone), None: await Units(One("999:999")));
            Globals.ContractTextReadCountHeight = height;
            var from = (Once: await Units(once), Again: await Units(again), Alone: await Units(alone), None: await Units(One("999:999")));
            var reads = feature == FeatureName.TokenizationV2 ? LedgerIntegrityRules.CarriedBodyReads : Reads;     // a vault's is read more often
            long Of(long below) => below / LedgerIntegrityRules.CarriedBodyReads * reads;
            var text = reads * characters / 4;                                                                      // of one entry, at the least
            if (isRead)
            {
                Assert.True(from.Again - from.Once >= Of(before.Again - before.Once) + more * text, $"{feature}: {from} against {before}");
                Assert.True(from.Alone - from.None >= Of(before.Alone) - FromTheHeight(before.None) + text, $"{feature}: {from} against {before}");
            }
            else Assert.True(from.Again - from.Once < text, $"{feature} is not read: {from}");
        }

        /// <summary>
        /// Code that gives the node more text than one read may count is not read to its end: a mint of it is refused from the height, in
        /// the block and at admission, and the producer takes none. Below the height a block of it stands as it did.
        /// </summary>
        [Theory]
        [InlineData(FeatureName.Royalty, "a|->", 8)]
        [InlineData(FeatureName.Token, "\u0001", 8)]
        [InlineData(FeatureName.TokenizationV2, "a,", 3)]
        [InlineData(FeatureName.Evolving, "a|->", 2)]
        public async Task CodeThatReturnsMoreTextThanAReadMayTake_IsRefusedFromTheHeight_AndStandsBelowIt(FeatureName feature, string unit, int entries)
        {
            await Start();
            var tip = Tip;
            VfxTx Payment(V by) => PaymentCarrying(by, Casters[4], Returning(NewUid(), by, Times(entries, feature), 2_000_000, unit: unit));
            Globals.ContractTextReadCountHeight = tip + 2;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Payment(Casters[0]))), false));
            Assert.Equal(tip + 1, Tip);

            var payment = Payment(Casters[1]);
            var units = 0L;
            using (var work = ContractReadWork.Begin())
            {
                var (inBlock, refusal) = await TransactionValidatorService.VerifyTX(payment, blockVerify: true, blockHeight: tip + 2, blockTimestamp: TimeUtil.GetTime());
                Assert.False(inBlock);
                Assert.Contains($"counts more than {ContractReadBudget.MaxUnits} units", refusal);
                units = work.Units;
            }
            Assert.True(units >= Reads * ContractReadBudget.MaxUnits, $"what was read of it counts: {units}");
            var (admitted, why) = await TransactionValidatorService.VerifyTX(payment);
            Assert.False(admitted);
            Assert.Contains($"counts more than {ContractReadBudget.MaxUnits} units", why);
            TransactionData.GetPool().InsertSafe(payment);                                                         // as a node that took it earlier has it
            using (ContractClock.ForBlock(TimeUtil.GetTime(), tip + 2)) Assert.Empty(await TransactionData.ProcessTxPool());
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, payment)), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>
        /// Text under what a read may take fills a block as code does: the block holds what its read work allows, and the producer
        /// leaves the rest out.
        /// </summary>
        [Fact]
        public async Task ABlockOfMintsThatReturnMuchText_IsRefusedFromTheHeight_AndTheProducerMakesNone()
        {
            await Start();
            VfxTx MintBy(V by) { var uid = NewUid(); return Mint(uid, Returning(uid, by, Times(6, FeatureName.Royalty), 350_000), by); }
            var tip = Tip;
            Globals.ContractTextReadCountHeight = tip + 2;
            VfxTx[] Mints() => Casters.Concat(Casters).Select(MintBy).ToArray();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Mints())), false));
            Assert.Equal(tip + 1, Tip);

            var mints = Mints();
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mints)), false));
            Assert.Equal(tip + 1, Tip);
            var chosen = LedgerIntegrityRules.WithinContractReadBudget(mints.ToList(), tip + 2, TimeUtil.GetTime());
            Assert.InRange(chosen.Count, 1, mints.Length - 1);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            Assert.Equal(tip + 2, Tip);
        }

        /// <summary>
        /// A stored contract that returns more than a read may take, read by a node before the height, is refused at it as by a node
        /// that reads it there for the first time.
        /// </summary>
        [Fact]
        public async Task AStoredContractReadBeforeTheHeight_IsRefusedAtItLikeOneReadThereFirst()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            string Big(string uid) => Stored(uid, Returning(uid, owner, Times(12, FeatureName.Royalty), 1_000_000), owner);
            VfxTx Burn(string uid) => Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address);
            VfxTx Send(string uid) => Call("Transfer()", TransactionType.NFT_TX, uid, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData, owner, Casters[1].Address);
            async Task<(bool, string)> At(long h, VfxTx tx) => await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: h, blockTimestamp: now);
            VfxTx Name(string uid) => Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = uid }) }, owner);
            var (known, fresh) = (Big(NewUid()), Big(NewUid()));

            Globals.ContractTextReadCountHeight = height + 1;
            Assert.True((await At(height, Burn(known))).Item1);
            bool? IsVault(string uid)
            {
                using var clock = ContractClock.ForBlock(now, height);
                using var scope = ContractReadScope.Begin(height);
                try { return Bitcoin.Services.VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid)!); }
                catch (ContractReadLimitException) { return null; }
            }
            Assert.False(IsVault(known));
            await At(height, Send(known));
            bool Stops(string uid)                                                                                  // the rule that reads its features, alone
            {
                using var clock = ContractClock.ForBlock(now, height);
                using var scope = ContractReadScope.Begin(height);
                LedgerIntegrityRules.RoyaltyUnchangedByRewrite(Call("Transfer()", TransactionType.NFT_TX, uid, Plain(uid, owner), owner, Casters[1].Address), height);
                return scope.Stopped != null;
            }
            Assert.False(Stops(known));
            Globals.ContractTextReadCountHeight = height;
            Assert.Equal((true, true), (Stops(known), Stops(fresh)));
            Assert.False(Bitcoin.Services.VBTCService.VaultAnswerKept(SmartContractStateTrei.GetSmartContractHeader(known)!)); // admission reads it in its turn
            Assert.Equal((null, null), (IsVault(known), IsVault(fresh)));                                           // stopped, neither answered from before
            foreach (var of in new Func<string, VfxTx>[] { Name, Burn, Send })
            {
                var (keptRead, firstRead) = (await At(height, of(known)), await At(height, of(fresh)));
                Assert.False(firstRead.Item1);
                Assert.Equal(firstRead, keptRead);
            }
        }

        /// <summary>
        /// Below the height a stored contract that returns more than a read may take from there on is read once for each check that asks of it,
        /// however many blocks name it, and counts the same in each, as it always did.
        /// </summary>
        [Fact]
        public async Task BelowTheHeight_AStoredContractOverTheLimits_IsReadOnce_HoweverManyBlocksNameIt()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            Globals.ContractTextReadCountHeight = height + 1;
            var uid = NewUid();
            var body = Returning(uid, owner, Times(12, FeatureName.Royalty), 1_000_000);
            Stored(uid, body, owner);
            var reads = 0;
            SmartContractMain.DecompileForTests = read => { if (read == body) reads++; };
            try
            {
                foreach (var naming in new[]
                {
                    Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = uid }) }, owner), // the V1 check
                    Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address),                                                       // and the V2 check
                    Call("Transfer()", TransactionType.NFT_TX, uid, Plain(uid, owner), owner, Casters[1].Address),                                  // and its features
                })
                {
                    async Task<(int, long)> Block()
                    {
                        reads = 0;
                        using var block = ContractReadWork.BeginBlock();
                        await TransactionValidatorService.VerifyTX(naming, blockVerify: true, blockHeight: height, blockTimestamp: now);
                        return (reads, block.Units);
                    }
                    var (first, second) = (await Block(), await Block());
                    Assert.True(first.Item1 > 0, naming.TransactionType.ToString());
                    Assert.Equal((0, first.Item2), second);
                }
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>Each parse of a body goes through every function it declares several times over: each counts for that, carried or stored, from the height.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FunctionsCountForEachParse_FromTheHeight(bool stored)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int functions = 1_000;
            var declared = string.Concat(Enumerable.Range(0, functions).Select(i => $"function Q{Letters(i)}(){{}}\n"));
            async Task<long> Units(string more)
            {
                var uid = NewUid();
                var body = Returning(uid, owner, "999", 10, "let x = y\n" + more);                                   // y is not declared: compiled, and never run
                if (!stored) return await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], body));
                Stored(uid, body, owner);
                return await CountedInABlock(height, now, Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = uid }) }, owner));
            }
            var parts = declared.Replace("function ", "let ").Replace("(){}", " = 1");                                // as long, and more to compile
            var reads = stored ? 1 : Reads;
            Globals.ContractTextReadCountHeight = height;
            Assert.True(await Units(declared) - await Units("") >= reads * 256L * functions);
            Assert.True(await Units(declared) - await Units(parts) >= reads * 200L * functions);
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.True(await Units(declared) - await Units("") < reads * 256L * functions);
        }

        /// <summary>
        /// A fault a built-in catches lets the code run on and make another: what the code can make of them counts from the height, and
        /// code that can make too many is not run.
        /// </summary>
        [Fact]
        public async Task FaultsTheCodeCatches_Count_AndTooManyAreRefused_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            string Faults(int calls, int times) => Returning(NewUid(), owner, "999:999", 10,
                $"function Once() : int {{ {string.Concat(Enumerable.Repeat("getVotingRules(int(\"x\"), \"\", 1, true)\n", calls))} return 1 }}\n" + string.Concat(Enumerable.Repeat("Once()\n", times)) + "function Last() : int { return 1 }");
            var (none, some, many) = (Faults(1, 1), Faults(20, 10), Faults(100, 50));
            async Task<long> Units(string body) => await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], body));

            Globals.ContractTextReadCountHeight = height + 1;
            await Units(many);                                                                                     // stands, as before
            var before = await Units(some) - await Units(none);
            Globals.ContractTextReadCountHeight = height;
            Assert.True(await Units(some) - await Units(none) > FromTheHeight(before) + Reads * 12 * 200 * (64 + 8 * 12)); // in twelve runs or more: the call, and the nodes within it
            var (ok, why) = await TransactionValidatorService.VerifyTX(PaymentCarrying(owner, Casters[1], many), blockVerify: true, blockHeight: height, blockTimestamp: now);
            Assert.False(ok);
            Assert.Contains($"counts more than {ContractReadBudget.MaxUnits} units", why);
        }

        /// <summary>A run that fails does not say what it did, and counts, from the height, as much as it can have done.</summary>
        [Fact]
        public async Task CodeWhoseRunFails_CountsWhatItCanHaveDone_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            string Working(string end) => Pack(Text("Big", "x", 4_000_000) + string.Concat(Enumerable.Repeat("Big = \"\" + Big\n", 5)) + end);
            var fails = Working("let number = int(\"x\")");
            Assert.ThrowsAny<Exception>(() => SmartContractMain.GenerateSmartContractInMemory(fails));
            var payment = PaymentCarrying(owner, Casters[1], fails);
            Globals.ContractTextReadCountHeight = height + 1;
            var before = await CountedInABlock(height, now, payment);
            Globals.ContractTextReadCountHeight = height;
            var from = await CountedInABlock(height, now, payment);
            Assert.True(from > FromTheHeight(before) + Reads * (5 * 4_000_000L / 64), $"{from} against {before}");
            Assert.Equal(from, CountedByTheProducer(payment, height, now));

            // So do the steps it took, or can have: as many as the code its calls lay out.
            const int calls = 1_000, statements = 40;
            string Calls(string name, string of) => $"function {name}() {{ {string.Concat(Enumerable.Repeat(of + "()\n", 10))} }}\n";
            VfxTx Steps(int each) => PaymentCarrying(owner, Casters[1], Pack($"function Leaf() {{ var a = 0\n{string.Concat(Enumerable.Repeat("a = a + 1\n", each))} }}\n"
                + Calls("Ten", "Leaf") + Calls("Hundred", "Ten") + Calls("Thousand", "Hundred") + "Thousand()\nlet number = int(\"x\")\nfunction Last() : int { return 1 }"));
            async Task<long> More() => await CountedInABlock(height, now, Steps(1 + statements)) - await CountedInABlock(height, now, Steps(1));
            Globals.ContractTextReadCountHeight = height + 1;
            before = await More();
            Globals.ContractTextReadCountHeight = height;
            from = await More();
            Assert.True(from >= FromTheHeight(before) + Reads * calls * statements, $"{from} against {before}");
        }

        /// <summary>
        /// Code that fails for a reason of its own is judged as code that cannot be read, from the height as below it, also where it has a call
        /// that can catch a limit and never comes to it, or a function of its own by such a name: no limit can have made it fail.
        /// </summary>
        [Theory]
        [InlineData("function GetTokenDetails() : any { return getTokenDetails(\"T\", \"T\", 2, 1, false, false, \"0\", \"0\") }")]
        [InlineData("function getVotingRules() : string { return \"mine\" }\nfunction Rules() : string { return getVotingRules() }")]
        public async Task AStoredContractThatFailsForItsOwnReasons_StillMoves_FromTheHeight(string more)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            foreach (var gate in new[] { height + 1, height })
            {
                Globals.ContractTextReadCountHeight = gate;
                var uid = NewUid();
                var source = NEW29_ContractCodeTests.Source(Returning(uid, owner, "1", 10)).Replace("function GetTokenDetails()", "function Unused()").Replace("getTokenDetails(Big,", "string(").Replace("string( \"T\", 2, 1, false, false, \"0\", \"0\")", "Big")
                    .Replace("if q == \"getroyaltydata\" {", "if q == \"getroyaltydata\" { var z = 0\nvar never = 1 / z\n");
                Assert.DoesNotContain("getTokenDetails", source);
                var body = Pack(source + "\n" + more);
                Assert.ThrowsAny<DivideByZeroException>(() => { using (ContractReadScope.Suspend()) try { SmartContractMain.GenerateSmartContractInMemory(body); } catch (Exception ex) { throw ex.GetBaseException(); } });
                var send = Call("Transfer()", TransactionType.NFT_TX, Stored(uid, body, owner), body, owner, Casters[1].Address);
                Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(send));
                Assert.True(await CountedInABlock(height, now, send) > 0);
            }
        }

        /// <summary>
        /// The producer counts what block validation counts for code of every shape above, on both sides of the height.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheProducerCountsReturnedTextAsBlockValidation(bool rule)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            Globals.ContractTextReadCountHeight = rule ? height : height + 1;
            string minted = NewUid(), burned = NewUid();
            foreach (var tx in new[]
            {
                Mint(minted, Returning(minted, owner, Times(3, FeatureName.Royalty), 100_000), owner),
                Call("Burn()", TransactionType.NFT_BURN, Stored(burned, Returning(burned, owner, Times(3, FeatureName.Royalty), 100_000), owner), null, owner, owner.Address),
                PaymentCarrying(owner, Casters[1], Returning(NewUid(), owner, Times(2, FeatureName.Token) + ":" + Times(2, FeatureName.Evolving), 60_000)),
            })
                Assert.Equal((tx.TransactionType, await CountedInABlock(height, now, tx)), (tx.TransactionType, CountedByTheProducer(tx, height, now)));
        }

        /// <summary>
        /// A carried body is run no more often, in judging and applying its block, than it counts for (LedgerIntegrityRules.CarriedBodyReads
        /// for a vault's, CarriedOtherBodyReads for any other): the rules and the apply take the answer of the contract-body rule's read.
        /// </summary>
        [Fact]
        public async Task ACarriedBody_IsRunNoMoreOftenThanItCounts()
        {
            await Start();
            Globals.ContractTextReadCountHeight = Tip + 1;
            var owner = Casters[0];
            string plain = NewUid(), royalty = NewUid(), token = NewUid(), clocked = NewUid(), failing = NewUid();
            var mints = new[]
            {
                Mint(plain, Plain(plain, owner), owner),
                Mint(royalty, Returning(royalty, owner, Times(2, FeatureName.Royalty), 1_000), owner),
                Mint(clocked, NEW29_ContractCodeTests.WithCode(Plain(clocked, owner), "var passed = dateProc(\"5\")"), owner),
                Mint(failing, FailingLate(Plain(failing, owner)), owner),
                Signed(new VfxTx
                {
                    ToAddress = owner.Address, TransactionType = TransactionType.FTKN_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "TokenDeploy()", ContractUID = token, Data = VbtcTestContracts.TokenContractData(token, owner.Address, 1_000), MD5List = "NA" } }),
                }, owner),
            };
            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            foreach (var mint in mints)
            {
                reads.Clear();
                var tip = Tip;
                SmartContractMain.DecompileForTests = body => reads.AddOrUpdate(body, 1, (_, n) => n + 1);
                try { Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mint)), false)); }
                finally { SmartContractMain.DecompileForTests = null; }
                Assert.Equal(tip + 1, Tip);
                Assert.InRange(Assert.Single(reads).Value, 1, Reads);
            }

            reads.Clear();
            SmartContractMain.DecompileForTests = body => reads.AddOrUpdate(body, 1, (_, n) => n + 1);
            try { await CreateVault(Tip + 1); }                                                                    // applied alone: its judging takes one more
            finally { SmartContractMain.DecompileForTests = null; }
            Assert.InRange(Assert.Single(reads).Value, 1, LedgerIntegrityRules.CarriedBodyReads - 1);
        }

        /// <summary>A body two transactions of a block carry is judged and applied as if each were alone: what is kept of the read changes no answer.</summary>
        [Fact]
        public async Task WhatIsKeptOfACarriedRead_IsForgottenWithItsTransaction_AndNotTakenAtAnotherHeight()
        {
            await Start();
            Globals.ContractTextReadCountHeight = 1;
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            var uid = NewUid();
            var body = Plain(uid, owner);
            var mint = Mint(uid, body, owner);
            var runs = 0;
            SmartContractMain.DecompileForTests = _ => runs++;
            try
            {
                using var block = ContractReadWork.BeginBlock();
                using (var tx = ContractReadWork.Begin())
                {
                    using (ContractClock.ForBlock(now, height))
                    {
                        Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(mint, height, inBlock: true));
                        Assert.Equal(uid, SmartContractMain.ReadCarriedInMemory(body).SmartContractUID);
                        Assert.Equal(1, runs);
                    }
                    using (ContractClock.ForBlock(now, height + 1)) SmartContractMain.ReadCarriedInMemory(body);
                    Assert.Equal(2, runs);
                    tx.GiveBackBodies();
                }
                using (ContractClock.ForBlock(now, height)) SmartContractMain.ReadCarriedInMemory(body);
                Assert.Equal(3, runs);

                // Another time matters to code that reads the clock alone.
                var clocked = NEW29_ContractCodeTests.WithCode(Plain(NewUid(), owner), "var passed = dateProc(\"5\")\nfunction Last() : int { return 1 }");
                using var another = ContractReadWork.Begin();
                using (ContractClock.ForBlock(now, height))
                    foreach (var code in new[] { body, clocked }) SmartContractMain.KeepCarried(code, SmartContractMain.GenerateSmartContractInMemory(code), null);
                runs = 0;
                using (ContractClock.ForBlock(now, height)) foreach (var code in new[] { body, clocked }) SmartContractMain.ReadCarriedInMemory(code);
                Assert.Equal(0, runs);
                using (ContractClock.ForBlock(now + 60, height)) SmartContractMain.ReadCarriedInMemory(body);
                Assert.Equal(0, runs);
                using (ContractClock.ForBlock(now + 60, height)) SmartContractMain.ReadCarriedInMemory(clocked);
                Assert.Equal(1, runs);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>Small contracts of the node's own kinds count little for what they return, for what compiling them takes besides their compile work, and for the slow built-in a token calls.</summary>
        [Fact]
        public async Task TheNodesOwnContracts_CountLittleForWhatTheyReturn()
        {
            await Start();
            var owner = Casters[0];
            Globals.ContractTextReadCountHeight = 1;
            foreach (var (kind, body) in new[]
            {
                ("ordinary", Plain(NewUid(), owner)),
                ("token", VbtcTestContracts.TokenContractData(NewUid(), owner.Address, 1_000)),
                ("vault", VbtcTestContracts.VaultContractData(NewUid(), owner.Address, "bc1q" + new string('4', 38))),
            })
            {
                using var budget = ContractReadBudget.Begin();
                SmartContractMain.GenerateSmartContractInMemory(body);
                var (all, rest) = (ContractReadUnits.Of(budget, 0).Counted(text: true), budget.OtherUnits);
                Assert.False(budget.PastLimit);
                Assert.True(rest * 4 <= all, $"{kind}: {rest} of {all}");
            }
        }

        /// <summary>
        /// The largest vault a key ceremony can make (FrostDkgAttestation.MaxParticipants holders, and a proof their attestations fill) is
        /// read well within what a read may count, and a block has room for it.
        /// </summary>
        [Fact]
        public async Task TheLargestVault_IsReadWithinTheLimits()
        {
            await Start();
            Globals.ContractTextReadCountHeight = 1;
            var owner = Casters[0];
            var uid = NewUid();
            var holders = Enumerable.Range(0, Bitcoin.FROST.FrostDkgAttestation.MaxParticipants).Select(i => $"x{i:D33}").ToList();
            var body = VbtcTestContracts.VaultContractData(uid, owner.Address, "bc1q" + new string('4', 38), snapshot: holders, dkgProof: string.Concat(Enumerable.Range(0, 28_000).Select(i => $"{i * 7919L % 99_999_999:D8}")));
            using (var budget = ContractReadBudget.Begin())
            {
                Assert.Equal(holders, SmartContractMain.GenerateSmartContractInMemory(body).Features!.Select(f => f.FeatureFeatures).OfType<TokenizationV2Feature>().Single().ValidatorAddressesSnapshot);
                var units = ContractReadUnits.Of(budget, 0).Counted(text: true);
                Assert.True(units * 2 <= ContractReadBudget.MaxUnits, $"{units}");
            }
            using var work = ContractReadWork.Begin();
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(uid, body, owner), Tip + 1, inBlock: false));
            Assert.True(work.Units * 2 <= Globals.MaxBlockContractReadWork, $"{work.Units}");
        }

        // ── What compiling the code takes ───────────────────────────────────────────────────────────────────────

        /// <summary>Code that parses and does not bind, with <paramref name="pairs"/> pairs of parentheses, sixty within each other.</summary>
        private static string Nested(string mark, int pairs)
        {
            string Sum(int depth) => depth == 0 ? new string('(', 60) + "1" + new string(')', 60) : $"({Sum(depth - 1)}+{Sum(depth - 1)})";
            return Pack($"{mark}\n" + string.Concat(Enumerable.Repeat("var a=" + Sum(5) + "\n", pairs / (60 * 32))));
        }

        /// <summary>
        /// Every node of the code counts for each read that parses it, those within an operator or parentheses too, whether a transaction
        /// carries the code or names a contract that has it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CodeWithinParentheses_CountsEachNode_FromTheHeight(bool carried)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int pairs = 60 * 32 * 6;
            var body = Nested("unbound", pairs);
            var uid = carried ? null : Stored(NewUid(), body, owner);
            var payment = carried ? PaymentCarrying(owner, Casters[1], body) : Signed(new VfxTx
            {
                ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = uid }),
            }, owner);
            Globals.ContractTextReadCountHeight = height + 1;
            var before = await CountedInABlock(height, now, payment);
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            Globals.ContractTextReadCountHeight = height;
            var from = await CountedInABlock(height, now, payment);
            Assert.True(from - (carried ? FromTheHeight(before) : before) >= (carried ? Reads : 1) * 8L * 3 * pairs, $"{from} against {before}"); // each pair two tokens and an expression
            Assert.Equal(from, CountedByTheProducer(payment, height, now));
        }

        /// <summary>Code that runs is compiled again for every run of the read: its nodes within parentheses count for each.</summary>
        [Fact]
        public async Task CodeWithinParentheses_CountsForEveryRun_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int pairs = 60 * 100, runs = 12;                                                                  // or more, for any body
            async Task<long> Units(int depth) => await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], Returning(NewUid(), owner, "999:999", 10,
                "function Never() {\n" + string.Concat(Enumerable.Range(0, 100).Select(i => $"let v{Letters(i)} = {new string('(', depth)}1{new string(')', depth)}\n")) + "}")));
            Globals.ContractTextReadCountHeight = height + 1;
            var before = await Units(60) - await Units(0);
            Globals.ContractTextReadCountHeight = height;
            var from = await Units(60) - await Units(0);
            Assert.True(from >= FromTheHeight(before) + Reads * (8 + runs) * 3L * pairs, $"{from} against {before}"); // eight for parsing each node, of three a pair, and one for each run
        }

        /// <summary>A block of such code is refused from the height, and the producer makes none; below it the block stands.</summary>
        [Fact]
        public async Task ABlockOfCodeWithinParentheses_IsRefusedFromTheHeight_AndTheProducerMakesNone()
        {
            await Start();
            var tip = Tip;
            var mark = 0;
            VfxTx[] Payments() => Casters.Take(4).Concat(Casters.Take(4)).Select(by => PaymentCarrying(by, Casters[4], Enumerable.Range(0, 3).Select(_ => Nested("unbound" + (char)('a' + mark++), 60 * 32 * 6)).ToArray())).ToArray();
            Globals.ContractTextReadCountHeight = tip + 2;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Payments())), false));
            Assert.Equal(tip + 1, Tip);
            var payments = Payments();
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, payments)), false));
            Assert.Equal(tip + 1, Tip);
            Assert.InRange(LedgerIntegrityRules.WithinContractReadBudget(payments.ToList(), tip + 2, TimeUtil.GetTime()).Count, 1, payments.Length - 1);
        }

        /// <summary>
        /// A name the code declares is gone through again in every run of the read, however long it is: its length counts for each, and a
        /// read of many runs stops at what a read may count.
        /// </summary>
        [Fact]
        public async Task LongNames_CountForEveryRun_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int length = 50_000, more = 4, runs = 3;                                                          // the runs of one such entry
            VfxTx Named(int entries, int characters) => PaymentCarrying(owner, Casters[1], Returning(NewUid(), owner, Times(entries, FeatureName.MultiAsset) + ":999", 10,
                $"var {new string('N', characters)} = 0\nfunction Last() : int {{ return 1 }}"));
            async Task<long> OfEntries(int characters) => await CountedInABlock(height, now, Named(1 + more, characters)) - await CountedInABlock(height, now, Named(1, characters));
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.Equal(await OfEntries(1), await OfEntries(length));
            await CountedInABlock(height, now, Named(75, length));                                                  // stands, as before
            Globals.ContractTextReadCountHeight = height;
            var (shortName, longName) = (await OfEntries(1), await OfEntries(length));
            Assert.True(longName - shortName >= Reads * more * runs * 10L * length / 256, $"{longName} against {shortName}"); // each after ten runs or more
            var (ok, why) = await TransactionValidatorService.VerifyTX(Named(75, length), blockVerify: true, blockHeight: height, blockTimestamp: now);
            Assert.False(ok);
            Assert.Contains($"counts more than {ContractReadBudget.MaxUnits} units", why);
        }

        /// <summary>A hundred names of four letters with one hash, so in one place of a table of any size.</summary>
        private static List<string> SamePlace()
        {
            const uint start = (5381u << 16) + 5381u;
            var mixed = System.Numerics.BitOperations.RotateLeft(start, 5) + start;
            static string Two(uint pair) => new(new[] { (char)(pair & 0xffff), (char)(pair >> 16) });
            return (from c in Enumerable.Range(0x4e00, 0x5000) from d in Enumerable.Range(0x4e00, 16)
                    let last = (uint)(d | c << 16)
                    select Two((0x12345678u - (mixed ^ last) * 1566083941u) ^ mixed) + Two(last)).Where(name => name.All(char.IsLetter)).Take(100).ToList();
        }

        private static readonly List<string> Spread = Enumerable.Range(0, 100).Select(i => $"N{(char)('a' + i / 26)}{(char)('a' + i % 26)}").ToList();

        /// <summary>Code with ten blocks within each other that each declare <paramref name="names"/>, and four thousand uses of a name from outside them all.</summary>
        private static string Blocks(IEnumerable<string> names) => "function Deep(X : int)\n{\n" + string.Concat(Enumerable.Repeat("{" + string.Concat(names.Select(n => $"let {n} = 0\n")), 10))
            + string.Concat(Enumerable.Range(0, 20).Select(i => $"let S{(char)('a' + i)} = ({string.Join("+", Enumerable.Repeat("X", 200))})\n")) + new string('}', 11) + "\n";

        /// <summary>
        /// The compiler looks for a name among those of every scope around it, and compares it with each that falls in the same place of the
        /// scope's table. Code whose names all fall in one place counts for that, a contract's ordinary names next to nothing.
        /// </summary>
        [Fact]
        public async Task NamesThatFallInOnePlace_CountForWhatComparingThemTakes_FromTheHeight()
        {
            // Filed as the runtime files them, the compiler's tables being its own.
            var runtime = typeof(string).GetMethod("GetNonRandomizedHashCode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null)!;
            foreach (var name in new[] { "", "a", "ab", "abc", "abcd", "abcde", "abcdef", "GetNFTFeatures", "\u4e00\uac00x", new string('z', 101) })
                Assert.Equal((uint)(int)runtime.Invoke(name, null)!, LedgerIntegrityRules.NameHash(name));
            var together = SamePlace();
            Assert.Equal((100, 2 * 4 * 99 * 100 / 2), LedgerIntegrityRules.FiledNames(together));
            Assert.InRange(LedgerIntegrityRules.FiledNames(Spread).Longest, 1, 8);

            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            async Task<long> Units(string more) => await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], Returning(NewUid(), owner, "999:999", 10, more)));
            string Functions(IEnumerable<string> names) => string.Concat(names.Select(n => $"function {n}() {{ }}\n"));
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.Equal(await Units(Blocks(Spread)), await Units(Blocks(together)));
            Assert.Equal(await Units(Functions(Spread)), await Units(Functions(together)));
            Globals.ContractTextReadCountHeight = height;
            const int runs = 12;                                                                                    // or more, for any body
            Assert.True(await Units(Blocks(together)) - await Units(Blocks(Spread)) >= Reads * runs * (4_000L * 10 * 90 * 4 / 256));
            Assert.True(await Units(Functions(together)) - await Units(Functions(Spread)) >= Reads * (runs * runs / 2) * (2L * 4 * 4_000 / 256)); // declared again for every run before
        }

        // ── Printing, listing functions, and signs ──────────────────────────────────────────────────────────────

        /// <summary>Counts how often a letter is written.</summary>
        private sealed class Written : System.IO.TextWriter
        {
            public const char Letter = '\u01c2';
            public long Count;
            public override System.Text.Encoding Encoding => System.Text.Encoding.Unicode;
            public override void Write(char value) { if (value == Letter) System.Threading.Interlocked.Increment(ref Count); }
        }

        /// <summary>
        /// What code prints is written nowhere by a node that reads it: in a block's judgement and apply, at admission, for itself or by the
        /// evolving helpers. What the node itself writes then, on another thread too, and what the operator runs on the console, is.
        /// </summary>
        [Fact]
        public async Task WhatCodePrints_IsNotWritten_ButForTheOperator()
        {
            await Start();
            var (tip, owner, uid, stored) = (Tip, Casters[0], NewUid(), NewUid());
            Globals.ContractTextReadCountHeight = 1;
            var letter = Written.Letter.ToString();
            string Loud(string of) => Returning(of, owner, "999:999", 10, $"function Said() : string {{ print(\"{letter}\")\nreturn \"s\" }}\nlet Before = Said()\nprint(\"{letter}\")\nfunction Last() : int {{ return 1 }}");
            Stored(stored, Loud(stored), owner);
            var (console, written) = (Console.Out, new Written());
            Console.SetOut(written);
            try
            {
                var mint = Mint(uid, Loud(uid), owner);
                var (ok, why) = await TransactionValidatorService.VerifyTX(mint);
                Assert.True(ok, why);
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mint)), false));
                Assert.Equal(tip + 1, Tip);
                var body = SmartContractStateTrei.GetSmartContractState(stored)!.ContractData;
                SmartContractMain.GenerateSmartContractInMemory(body);
                await EvolvingFeature.GetNewEvolveState(body);
                Assert.Equal(0, written.Count);

                Console.WriteLine(letter);
                ContractOutput.Quietly(() => { Task.Run(() => Console.Write(letter)).Wait(); Console.Write(letter); return 0; });
                Assert.Equal(2, written.Count);
                Assert.Throws<InvalidOperationException>(() => ContractOutput.Quietly<int>(() => throw new InvalidOperationException()));
                Console.Write(letter);                                                                              // written again after a run that failed
                new TrilliumRepl().RunConsoleCommand($"print(\"{letter}\")");
                Assert.Equal(4, written.Count);
            }
            finally { Console.SetOut(console); }
        }

        /// <summary>getMethods writes out every parameter of the code's functions: each call counts one for each of them.</summary>
        [Fact]
        public async Task ListingTheFunctions_CountsTheirParameters_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            string Listing(int calls, int parameters) => Returning(NewUid(), owner, "999:999", 10,
                $"function Many({string.Join(",", Enumerable.Range(0, parameters).Select(i => $"{Letters(i)}:any"))}) {{ }}\nfunction List() {{ {string.Concat(Enumerable.Repeat("getMethods()\n", calls))} }}\nList()\nfunction Last() : int {{ return 1 }}");
            async Task<long> Units(int calls, int parameters) => await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], Listing(calls, parameters)));
            async Task<long> Each(int parameters) => await Units(41, parameters) - await Units(1, parameters);       // of 40 more calls
            Globals.ContractTextReadCountHeight = height + 1;
            var below = await Each(1_000) - await Each(1);                                                          // what their text counted already
            Globals.ContractTextReadCountHeight = height;
            var (many, one) = (await Each(1_000), await Each(1));
            Assert.True(many - one >= FromTheHeight(below) + Reads * 40 * 999, $"{many} {one} {below}");
            Assert.False((await TransactionValidatorService.VerifyTX(PaymentCarrying(owner, Casters[1], Listing(400, 4_500)), blockVerify: true, blockHeight: height, blockTimestamp: now)).Item1);
        }

        /// <summary>A sign can be a token, or half a comment, that the parser makes and then drops: signs count more than letters.</summary>
        [Fact]
        public async Task SignsCountMoreThanLetters_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int length = 10_000;
            async Task<long> Units(string rest) => await CountedInABlock(height, now, PaymentCarrying(owner, Casters[1], Pack("let a = \"" + rest + "\"")));
            var (signs, letters) = (new string(';', length), new string('x', length));
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.Equal(await Units(letters), await Units(signs));
            Globals.ContractTextReadCountHeight = height;
            Assert.True(await Units(signs) - await Units(letters) >= Reads * length / 2);
        }

        // ── Stored code that fails ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A stored contract whose code fails is read once in a block, whichever checks ask and however many transactions name it, as it is
        /// counted: each check that finds no answer kept read it again. Every block reads and counts it anew.
        /// </summary>
        [Fact]
        public async Task AStoredContractThatFails_IsReadOnceInABlock_AsItCounts()
        {
            await Start();
            Globals.ContractTextReadCountHeight = 1;
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            var uid = Stored(NewUid(), Pack("function u() { undeclared }"), owner);
            VfxTx Burn() => Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address);
            VfxTx Naming() => Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = uid }) }, owner);
            var reads = 0;
            SmartContractMain.DecompileForTests = _ => reads++;
            try
            {
                var units = await CountedInABlock(height, now, Burn());
                Assert.Equal(1, reads);
                Assert.Equal(units, await CountedInABlock(height, now, Naming(), Burn(), Naming()));
                Assert.Equal(2, reads);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>
        /// The contract in <paramref name="body"/>, whose code fails, for a reason of its own, when it is asked for its id. With
        /// <paramref name="splits"/> it has a function that splits a text, never called: what a run that failed did is not known, so its text
        /// counts as split, as much as the read has left.
        /// </summary>
        private static string FailingLate(string body, bool splits = false)
        {
            var source = NEW29_ContractCodeTests.Source(body);
            var failing = new System.Text.RegularExpressions.Regex(@"function GetNFTId\(\)[^{]*\{").Replace(source, id =>
                $"var zero = 0\n{(splits ? "function Split() { getProperties(\"a:b\") }\n" : "")}{id.Value}\nvar never = 1 / zero\n");
            Assert.NotEqual(source, failing);
            return Pack(failing);
        }

        /// <summary>
        /// Code whose run fails is held to what a read may count as code that finishes: past it, what carries or names the code is refused,
        /// from the height in a block and always at admission. It was taken for code that cannot be read, and its answer, past the limit,
        /// was kept for no later check, so one new contract was read five times in a block that counted two.
        /// </summary>
        [Fact]
        public async Task CodeThatFailsPastWhatAReadMayCount_IsRefused_FromTheHeight()
        {
            await Start();
            var now = TimeUtil.GetTime();
            V owner = Casters[0], second = Casters[1], third = Casters[2], fourth = Casters[3];                     // a node reads only so much for one of them
            Globals.ContractTextReadCountHeight = long.MaxValue;
            string within = NewUid(), below = NewUid(), rewritten = Stored(NewUid(), Plain(NewUid(), second), second), stored = NewUid();
            Stored(stored, FailingLate(Plain(stored, fourth), splits: true), fourth);
            foreach (var mint in new[] { Mint(within, FailingLate(Plain(within, owner)), owner), Mint(below, FailingLate(Plain(below, owner), splits: true), owner) })
            {
                var made = Tip;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mint)), false));
                Assert.Equal(made + 1, Tip);
            }

            var tip = Tip;
            var another = NewUid();
            foreach (var tx in new[]
            {
                Mint(another, FailingLate(Plain(another, owner), splits: true), owner),
                Call("Update()", TransactionType.NFT_TX, rewritten, FailingLate(Plain(rewritten, second), splits: true), second, second.Address),
                PaymentCarrying(third, owner, FailingLate(Plain(another, third), splits: true)),
                Call("Burn()", TransactionType.NFT_BURN, stored, null, fourth, fourth.Address),
            })
            {
                Globals.ContractTextReadCountHeight = tip + 2;
                Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: tip + 1, blockTimestamp: now));
                var (admitted, whyNot) = await TransactionValidatorService.VerifyTX(tx);
                Globals.ContractTextReadCountHeight = tip + 1;
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: tip + 1, blockTimestamp: now);
                Assert.Equal((false, false), (admitted, ok));
                Assert.All(new[] { whyNot, why }, reason => Assert.Contains($"counts more than {ContractReadBudget.MaxUnits} units", reason));
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, tx)), false));
                Assert.Equal(tip, Tip);
            }
            Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(SmartContractStateTrei.GetSmartContractState(stored)!.ContractData));

            // One whose failed run counts within it is judged as code that cannot be read, as before.
            var fine = NewUid();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Mint(fine, FailingLate(Plain(fine, owner)), owner))), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>
        /// A run that fails counts as no more than it can have done: the node's own getProperties(Properties) splits that one text, also where
        /// the code has a call of getProperties of its own, so a small contract whose properties cannot be split still moves.
        /// </summary>
        [Theory]
        [InlineData("size")]
        [InlineData("a:1<|>a:2")]
        public async Task AContractWhosePropertiesCannotBeSplit_StillMoves_FromTheHeight(string properties)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            foreach (var gate in new[] { height + 1, height })
            {
                Globals.ContractTextReadCountHeight = gate;
                var uid = NewUid();
                var source = NEW29_ContractCodeTests.Source(Returning(uid, owner, "999:999", 10, "function Traits() : any { return getProperties(Properties) }"));
                var body = Pack(source.Replace("let Properties = \"a:b\"", $"let Properties = \"{properties}\""));
                Assert.NotEqual(Pack(source), body);
                var why = Assert.ThrowsAny<Exception>(() => SmartContractMain.GenerateSmartContractInMemory(body));
                Assert.IsNotType<ContractReadLimitException>(why);
                Stored(uid, body, owner);
                foreach (var tx in new[] { Call("Transfer()", TransactionType.NFT_TX, uid, body, owner, Casters[1].Address), Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address) })
                {
                    Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: now));
                    Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(tx));
                }
            }
        }

        /// <summary>A run that fails for a fault of this node counts too, but is not told as a limit's stop: no other node refuses what it read.</summary>
        [Fact]
        public void AFaultOfThisNode_IsNotTakenForALimit()
        {
            using var budget = ContractReadBudget.Begin();
            budget.BeforeRun(1, 0, textWeight: 1, ContractRunLimits.Contract);
            budget.AfterFailedRun(1, long.MaxValue, 1, new InvalidOperationException("the evaluator", new OutOfMemoryException()));
            Assert.True(budget.PastLimit);
            Assert.Throws<ContractReadLimitException>(() => budget.AfterFailedRun(1, long.MaxValue, 1, new DivideByZeroException()));
        }

        // ── Code that catches a limit ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The runs of a judged read share one limit, and those of an apply alone do not; a built-in that catches the fault of a run past it
        /// would give the two different answers. From the height such a deploy is refused. Below it the block stands, and what it writes is
        /// what the apply reads, not what the rule's read was left with.
        /// </summary>
        [Fact]
        public async Task ATokenWhoseCodeCatchesALimit_IsRefusedFromTheHeight_AndIsMadeAsTheApplyReadsItBelowIt()
        {
            await Start();
            var tip = Tip;
            VfxTx Deploy(V by, string uid)
            {
                var source = NEW29_ContractCodeTests.Source(Returning(uid, by, $"{(int)FeatureName.Token}:{(int)FeatureName.TokenizationV2}", 10, Text("Long", "x", 4_000_000)
                    + $"function Work() : string {{\nvar w = \"\"\n{string.Concat(Enumerable.Repeat("w = Long + \"\"\n", 4))}return \"T\" }}"));
                var working = source.Replace("GetNFTId() : string { return", "GetNFTId() : string { Work()\nreturn").Replace("getTokenDetails(Big,", "getTokenDetails(Work(),");
                Assert.Equal(source.Length + "Work()\n".Length + "Work()".Length - "Big".Length, working.Length);
                return Signed(new VfxTx
                {
                    ToAddress = by.Address, TransactionType = TransactionType.FTKN_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "TokenDeploy()", ContractUID = uid, Data = Pack(working), MD5List = "NA" } }),
                }, by);
            }
            Globals.ContractTextReadCountHeight = tip + 2;
            var below = NewUid();
            var madeBelow = Deploy(Casters[0], below);
            var (stands, refusal) = await TransactionValidatorService.VerifyTX(madeBelow, blockVerify: true, blockHeight: tip + 1, blockTimestamp: TimeUtil.GetTime());
            Assert.True(stands, refusal);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, madeBelow)), false));
            Assert.Equal(tip + 1, Tip);
            Assert.Equal("T", SmartContractStateTrei.GetSmartContractState(below)?.TokenDetails?.TokenName);
            Assert.Contains(StateData.GetSpecificAccountStateTrei(Casters[0].Address)!.TokenAccounts!, a => a.SmartContractUID == below && a.Balance == 1);

            var from = Deploy(Casters[1], NewUid());
            foreach (var (ok, why) in new[] { await TransactionValidatorService.VerifyTX(from, blockVerify: true, blockHeight: tip + 2, blockTimestamp: TimeUtil.GetTime()), await TransactionValidatorService.VerifyTX(from) })
            {
                Assert.False(ok);
                Assert.Contains("works through more text, than a run may", why);
            }
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, from)), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>
        /// The contract in <paramref name="body"/>, whose code catches a limit within one read of it and then fails, and does not when each run
        /// has its own. With <paramref name="splits"/> it has a function that splits a text, never called: a run then has less text than it may.
        /// </summary>
        private static string CatchingAndFailing(string body, bool splits = false)
        {
            string Rep(string line, int times) => string.Concat(Enumerable.Repeat(line + "\n", times));
            var source = NEW29_ContractCodeTests.Source(body);
            var working = new System.Text.RegularExpressions.Regex(@"function GetNFTId\(\)[^{]*\{").Replace(source, id => $@"var Long = ""x""
{Rep("Long = Long + Long", splits ? 21 : 22)}var within = 0
var w = """"
{(splits ? "function Split() { getProperties(\"a:b\") }\n" : Rep("w = Long + \"\"", 4))}function Heavy() : string {{
within = 1
{Rep("w = Long + \"\"", splits ? 8 : 4)}within = 0
return ""T"" }}
{id.Value}
getTokenDetails(Heavy(), ""T"", 2, 1, false, false, ""0"", ""0"")
var q = 1 / (1 - within)
");
            Assert.NotEqual(source, working);
            return Pack(working);
        }

        /// <summary>
        /// Code that catches a limit and then fails for it gives the apply, which reads it alone, another answer than the judged read had: that
        /// is not taken for code that cannot be read. A new contract and a rewrite with such code are refused from the height, and at
        /// admission always.
        /// </summary>
        [Theory]
        [InlineData(false, "works through more text, than a run may")]
        [InlineData(true, "counts more than")]
        public async Task CodeThatFailsForALimitItCaught_IsRefused_FromTheHeight(bool splits, string refusal)
        {
            await Start();
            var (tip, owner) = (Tip, Casters[0]);
            var uid = NewUid();
            Globals.ContractTextReadCountHeight = tip + 2;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Mint(uid, Plain(uid, owner), owner))), false));
            Assert.Equal(tip + 1, Tip);
            var another = NewUid();
            foreach (var tx in new[] { Mint(another, CatchingAndFailing(Plain(another, owner), splits), owner), Call("Update()", TransactionType.NFT_TX, uid, CatchingAndFailing(Plain(uid, owner, "second"), splits), owner, owner.Address) })
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: tip + 2, blockTimestamp: TimeUtil.GetTime());
                Assert.False(ok);
                Assert.Contains(refusal, why);
                Globals.ContractTextReadCountHeight = long.MaxValue;
                (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.False(ok);
                Assert.Contains(refusal, why);
                Globals.ContractTextReadCountHeight = tip + 2;
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, tx)), false));
                Assert.Equal(tip + 1, Tip);
            }
        }

        /// <summary>
        /// Below the height the block stands, and a node that judged it and one that only applies it write the same. What the rules' reads
        /// of the stored contract then fail with is not taken by a read without their limits.
        /// </summary>
        [Fact]
        public async Task BelowTheHeight_CodeThatFailsForALimitItCaught_IsAppliedAlikeByANodeThatDidNotJudgeIt()
        {
            await Start();
            var tip = Tip;
            Globals.ContractTextReadCountHeight = long.MaxValue;
            VfxTx MintBy(V by, string uid) => Mint(uid, CatchingAndFailing(Returning(uid, by, "999:999", 10)), by);
            var (judged, applied) = (NewUid(), NewUid());
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, MintBy(Casters[0], judged))), false));
            Assert.Equal(tip + 1, Tip);
            var alone = NextBlock(null, null, MintBy(Casters[1], applied));
            await StateData.UpdateTreis(alone);
            var (first, second) = (SmartContractStateTrei.GetSmartContractState(judged)!, SmartContractStateTrei.GetSmartContractState(applied)!);
            Assert.NotNull(second.MinterManaged);
            Assert.Equal((second.MinterManaged, second.IsToken), (first.MinterManaged, first.IsToken));

            foreach (var splits in new[] { false, true })
            {
                var vault = NewUid();
                Stored(vault, CatchingAndFailing(VbtcTestContracts.VaultContractData(vault, Casters[0].Address, "bc1q" + new string('4', 38)), splits), Casters[0]);
                bool IsVault() => Bitcoin.Services.VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(vault));
                for (var i = 0; i < 4; i++) { Assert.False(IsVault()); SmartContractMain.ForgetRefusedReads(); }     // nor what this node's own reads fail with
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                {
                    if (!splits)
                        for (var i = 0; i < 4; i++)
                            using (ContractReadScope.Begin(Tip + 1)) Assert.False(IsVault());
                    Assert.True(IsVault());
                }
                // From the height, and at admission always, what a judged read fails with then is no answer: what names the contract is refused.
                foreach (var inBlock in new[] { false, true })
                {
                    if (inBlock) Globals.ContractTextReadCountHeight = Tip + 1;
                    var (ok, why) = await TransactionValidatorService.VerifyTX(Call("Update()", TransactionType.NFT_TX, vault, Plain(vault, Casters[0]), Casters[0], Casters[0].Address),
                        blockVerify: inBlock, blockHeight: inBlock ? Tip + 1 : null, blockTimestamp: inBlock ? TimeUtil.GetTime() : null);
                    Assert.False(ok);
                    Assert.StartsWith("Contract code costs more to read than a contract may", why);
                }
                Globals.ContractTextReadCountHeight = long.MaxValue;
            }
        }

        /// <summary>A vault's code with a getProperties of its own, which catches a limit and fails: a read of it from the height is stopped.</summary>
        internal static string CatchesALimit(string uid, string owner)
        {
            string Rep(string line, int times) => string.Concat(Enumerable.Repeat(line + "\n", times));
            return Pack(NEW29_ContractCodeTests.Source(VbtcTestContracts.VaultContractData(uid, owner, "bc1p" + new string('4', 58))) + $@"
var Long = ""x""
{Rep("Long = Long + Long", 21)}var within = 0
var w = """"
function Heavy() : string {{
within = 1
{Rep("w = Long + \"\"", 8)}within = 0
return ""T"" }}
let Properties = ""a:b""
let Zero = 0
function getProperties(p : string) : any {{
getTokenDetails(Heavy(), ""T"", 2, 1, false, false, ""0"", ""0"")
var q = 1 / (1 - within)
return getVotingRules(1 / Zero, ""a"", 1, true)
}}
");
        }

        /// <summary>
        /// The node's read asks a contract for getProperties(Properties), a built-in, unless the code declares a function of that name: then
        /// that is what runs. One that catches a limit in it and fails counts as code that failed for a limit, so the contract is refused.
        /// So it is at testnet's block 462,800, with the heights of the reads as testnet has them.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AVaultWhoseOwnGetPropertiesFailsForALimitItCaught_IsRefused_FromTheHeight(bool asOnTestnet)
        {
            await Start();
            var (tip, owner, uid) = (Tip, Casters[0], NewUid());
            var body = CatchesALimit(uid, owner.Address);
            Globals.ContractTextReadCountHeight = tip + 1;
            if (asOnTestnet)
                (Globals.ContractRunLimitsHeight, Globals.ContractReadLimitsHeight, Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) =
                    (Globals.ContractRunLimitsTestnetHeight, Globals.ContractReadLimitsTestnetHeight, Globals.StoredReadBudgetTestnetHeight, Globals.ContractTextReadCountTestnetHeight);
            var mint = Mint(uid, body, owner);
            foreach (var (ok, why) in new[] { await TransactionValidatorService.VerifyTX(mint, blockVerify: true, blockHeight: asOnTestnet ? 462_800 : tip + 1, blockTimestamp: TimeUtil.GetTime()), await TransactionValidatorService.VerifyTX(mint) })
            {
                Assert.False(ok);
                Assert.Contains("counts more than", why);
            }
            if (asOnTestnet) return;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mint)), false));
            Assert.Equal(tip, Tip);
        }

        /// <summary>
        /// Below the heights of the limits a block's transfer from a contract whose code catches one is judged by the code without them. A node
        /// that was asked for the contract over and over before, by its API or another node, reads it for that within the limits: what
        /// it was answered, or failed with, is not taken by the block, which stands there as on every other node.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockBelowTheLimits_IsJudgedAlike_HoweverOftenTheNodeReadTheContractForItself(bool fails)
        {
            await Start();
            var (tip, owner, holder, to) = (Tip, Casters[0], Casters[1], Casters[2]);
            Globals.ContractTextReadCountHeight = Globals.StoredReadBudgetHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadOncePerBlockHeight = tip + 1_000;
            Globals.ContractBlockReadBudgetHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = tip + 1_000;
            var priorAttestation = Globals.BitcoinAttestationHeight;
            Globals.BitcoinAttestationHeight = tip + 1_000;
            try
            {
                for (var asked = 0; asked <= 4; asked += 4)
                {
                    var uid = NewUid();
                    SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                    {
                        SmartContractUID = uid, OwnerAddress = owner.Address, MinterAddress = owner.Address,
                        ContractData = VbtcContractCacheRunLimitsTests.CatchingTheTextLimit(VbtcTestContracts.VaultContractData(uid, owner.Address, "bc1q" + new string('4', 38)), fails),
                        SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder.Address, Amount = 1M } },
                    });
                    for (var i = 0; i < asked; i++) Assert.False(Bitcoin.Services.VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid)));
                    Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, TransferFrom(holder, to, uid))), false), $"asked {asked} times");
                    Assert.Equal(++tip, Tip);
                }
            }
            finally { Globals.BitcoinAttestationHeight = priorAttestation; }
        }

        // ── Signatures, and names in the compiler's messages ────────────────────────────────────────────────────

        /// <summary>
        /// Code stored before new code was refused it may check signatures: each check counts, and the key it reads by the square of its
        /// length. A contract that checks a few is read as before; one that checks a key of any length is not read past what a read may count.
        /// </summary>
        [Fact]
        public async Task StoredCodeThatChecksSignatures_CountsForEach_AndForTheirKeys_FromTheHeight()
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters.First(c => !c.Pub.StartsWith("0400"))); // the built-in does not read a key that starts with a zero byte
            string Calling(string builtin, int calls, int message, string signature) => Stored(NewUid(), Returning(NewUid(), owner, "999:999", 10,
                $"let Message = \"{new string('m', message)}\"\nlet Sig = \"{signature}\"\nfunction Check() {{ {string.Concat(Enumerable.Repeat(builtin + "\n", calls))} }}\nCheck()\nfunction Last() : int {{ return 1 }}"), owner);
            string Checking(int calls, int message) => Calling($"validateSig(Message, \"{owner.Address}\", Sig)", calls, message, SignatureService.CreateSignature(new string('m', message), owner.Key, owner.Pub));
            string Signing(int calls) => Calling("createSig(Message, \"1234567890abcdef\")", calls, 100, "");
            async Task<long> Units(string uid) => await CountedInABlock(height, now, PaymentNaming(uid, owner, Casters[1]));
            async Task<long> Moved(string uid) => await CountedInABlock(height, now, Call("Transfer()", TransactionType.NFT_TX, uid, null, owner, Casters[1].Address));
            Globals.ContractTextReadCountHeight = height + 1;
            Assert.InRange(await Units(Checking(4, 100)) - await Units(Checking(1, 100)), 0, 5_000);                 // the length of the code alone
            Globals.ContractTextReadCountHeight = height;
            var one = await Units(Checking(1, 100));
            Assert.InRange(one, 16_000, ContractReadBudget.MaxUnits / 2);                                           // read, and has room
            Assert.True(await Units(Checking(4, 100)) - one >= 3 * 16_000);
            Assert.True(await Units(Checking(1, 20_000)) - one >= 20_000L * 20_000 / 1_000);                       // text the call reads, of which any part can be the key
            Assert.True(await Moved(Signing(4)) - await Moved(Signing(1)) >= 3 * 32_000);

            var longKey = Calling("validateSig(Message, \"R\", Sig)", 1, 1, "a." + new string('2', 100_000));
            var (ok, why) = await TransactionValidatorService.VerifyTX(PaymentNaming(longKey, owner, Casters[1]), blockVerify: true, blockHeight: height, blockTimestamp: now);
            Assert.False(ok);
            Assert.Contains("costs more to read", why);
        }

        /// <summary>
        /// A value returned from a function that returns none is an error whose message repeats the function's name, once for each such return
        /// in every compile: the name counts for each. Code that names no type for the function, or one there is not, counts alike, and so
        /// does code that does not parse.
        /// </summary>
        [Theory]
        [InlineData("")]
        [InlineData(" : nothing")]
        public async Task AFunctionsName_CountsForEachReturnInIt_FromTheHeight(string type)
        {
            await Start();
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            const int length = 40_000, returns = 100;
            VfxTx Named(int characters, int count, string more = "") => PaymentCarrying(owner, Casters[1], Pack($"function {new string('N', characters)}(){type} {{ {string.Concat(Enumerable.Repeat("return 1 ", count))} }}{more}"));
            foreach (var more in new[] { "", "\nlet = (" })
            {
                async Task<long> Units(int characters) => await CountedInABlock(height, now, Named(characters, returns, more)) - await CountedInABlock(height, now, Named(characters, 1, more));
                Globals.ContractTextReadCountHeight = height + 1;
                Assert.Equal(await Units(1), await Units(length));
                Globals.ContractTextReadCountHeight = height;
                Assert.True(await Units(length) - await Units(1) >= Reads * (returns - 1L) * (length - 1) / 16);
                var (ok, why) = await TransactionValidatorService.VerifyTX(Named(20 * length, 2 * returns, more), blockVerify: true, blockHeight: height, blockTimestamp: now);
                Assert.False(ok);
                Assert.Contains("units", why);
            }
        }

        // ── A contract that evolves ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The routes that evolve a contract put the state its code gives in place of the one before, as often as that is in the code:
        /// code that would make itself longer than a contract may be that way gets no new state, and the node writes nothing out.
        /// </summary>
        [Fact]
        public async Task EvolvingAContract_WritesNoMoreThanAContractMayBe()
        {
            string Evolving(int characters) => Pack("var State = \"{*1}\"\n" + Text("Big", "2", characters) + @"
function GetNFTFeatures() : string { return ""0"" }
function EvolveStates() : int { return 3 }
function GetCurrentEvolveState() : string { return State }
function Change() : string
{
    State = ""{*"" + Big + ""}""
    return ""done""
}
function Evolve(state : int) : string { return Change() }
function Devolve(state : int) : string { return Change() }
function ChangeEvolveStateSpecific(state : int) : string { return Change() }
let Marks = ""1" + string.Concat(Enumerable.Repeat("{*1}", 1_000)) + "\"");
            foreach (var evolve in new Func<string, Task<(bool Done, string Code)>>[] { EvolvingFeature.GetNewEvolveState, EvolvingFeature.GetNewDevolveState, body => EvolvingFeature.GetNewSpecificState(body, 2) })
            {
                var (done, code) = await evolve(Evolving(1));
                Assert.True(done, code);
                Assert.Contains("{*2}{*2}", code);
                Assert.False((await evolve(Evolving(1_000_000))).Done);
                var grown = Pack(NEW29_ContractCodeTests.Source(Evolving(2)) + new string('\n', 900_000)); // a longer state, a thousand times over, still fits
                (done, code) = await evolve(grown);
                Assert.True(done, code);
                Assert.Contains("{*22}{*22}", code);
                var wide = Pack(NEW29_ContractCodeTests.Source(Evolving(1)).Replace("State = \"{*1}\"", "State = \"{*1" + new string(' ', 61) + "}\"")); // no state a contract has
                Assert.False((await evolve(wide)).Done);
            }
        }

        /// <summary>
        /// The routes that evolve a contract count what its calls can spend in every run, as any other read does: they opened a budget of their
        /// own and did not tell it, so calls and slow built-ins counted nothing.
        /// </summary>
        [Theory]
        [InlineData("validateSig(\"m\", \"a\", \"s\")", 1, 40)]                                                  // 16,000 units each
        [InlineData("Wide()", 1, 6_000)]                                                                          // 1,000 parts each
        public async Task EvolvingAContract_CountsWhatItsCallsCanSpend(string call, int few, int many)
        {
            string Evolving(int calls) => Pack(@"var State = ""{*1}""
function GetNFTFeatures() : string { return ""0"" }
function EvolveStates() : int { return 3 }
function GetCurrentEvolveState() : string { return State }
function Change() : string
{
    State = ""{*2}""
    return ""done""
}
function Evolve(state : int) : string { return Change() }
function Devolve(state : int) : string { return Change() }
function ChangeEvolveStateSpecific(state : int) : string { return Change() }
function Wide() { " + string.Concat(Enumerable.Repeat("print(\"\")\n", 200)) + "}\nfunction Never() { " + string.Concat(Enumerable.Repeat(call + "\n", calls)) + "}");
            foreach (var evolve in new Func<string, Task<(bool Done, string Code)>>[] { EvolvingFeature.GetNewEvolveState, EvolvingFeature.GetNewDevolveState, body => EvolvingFeature.GetNewSpecificState(body, 2) })
            {
                var (done, code) = await evolve(Evolving(few));
                Assert.True(done, code);
                try { Assert.False((await evolve(Evolving(many))).Done); }
                catch (ContractReadLimitException) { }                                                             // stopped before it was asked for its state
            }
        }
    }
}
