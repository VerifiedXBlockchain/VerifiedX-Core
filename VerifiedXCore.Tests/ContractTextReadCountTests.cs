using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.ContractTextReadCountHeight the length of the contract code a block's transactions read counts toward
    /// the block's read work, and so does code that does not parse: before it only the compile work, calls and steps of
    /// code that parses did. Driven through VerifyTX at a height, BlockValidatorService.ValidateBlock and the producer's
    /// choice (LedgerIntegrityRules.WithinContractReadBudget), with the block's real cap.
    /// </summary>
    public class ContractTextReadCountTests : MembershipChainTestBase
    {
        private readonly (long, long, long, long, long, long, long, long, long, long, long) _prior =
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight);

        public ContractTextReadCountTests()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractBlockReadBudgetHeight = Globals.ContractReadLimitsHeight = 1;
            Globals.ContractRunLimitsHeight = Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = 1;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
        }

        public override void Dispose()
        {
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight) = _prior;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            base.Dispose();
        }

        // ── Bodies and transactions ─────────────────────────────────────────────────────────────────────────────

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
            Assert.Equal(await CountedInABlock(height, now, plain), await CountedInABlock(height, now, padding));   // as if it were the short one

            Globals.ContractTextReadCountHeight = height;
            var plainUnits = await CountedInABlock(height, now, plain);
            var paddedUnits = await CountedInABlock(height, now, padding);
            Assert.True(paddedUnits > plainUnits + 4_000_000, $"{paddedUnits} against {plainUnits}");               // its line breaks, for each of the four reads
            Assert.True(plainUnits < 500_000, $"an ordinary mint stays small: {plainUnits}");
        }

        [Fact]
        public async Task ABlockOfPaddedMints_IsRefusedFromTheHeight_AndTheProducerMakesNone()
        {
            await Start();
            var mints = Casters.Take(3).Select(c => { var uid = NewUid(); return Mint(uid, Padded(Plain(uid, c), 1_000_000), c); }).ToArray();
            var tip = Globals.LastBlock;

            Globals.ContractTextReadCountHeight = tip.Height + 1;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mints)), false));
            Assert.Same(tip, Globals.LastBlock);
            var chosen = LedgerIntegrityRules.WithinContractReadBudget(mints.ToList(), tip.Height + 1, TimeUtil.GetTime());
            Assert.Equal(mints.Take(2).Select(t => t.Hash), chosen.Select(t => t.Hash));                            // what fits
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
            Assert.True(await CountedInABlock(height, now, one) > 4_000_000);
            Assert.True(await CountedInABlock(height, now, cut) > 50_000);                                          // unpacked, then found broken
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
            Globals.MaxBlockContractReadWork = 2_500_000;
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
            Assert.Equal(LedgerIntegrityRules.CarriedBodyReads * strings * ContractReadWork.EachBodyUnits, units);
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
                if (body == broken) Assert.Equal(carried, LedgerIntegrityRules.CarriedBodyReads * stored);
                else Assert.True(carried > LedgerIntegrityRules.CarriedBodyReads * stored, $"{carried} against {stored}");     // run too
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
            Globals.MaxBlockContractReadWork = 400_000;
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
        /// that contract code fills. A vault the chain does not watch is read as before.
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

            Globals.ContractTextReadCountHeight = height + 1;
            Assert.True(CountedByTheProducer(withdrawal, height, now) > 0);
            Assert.True(LedgerIntegrityRules.MayReadContractCode(withdrawal, height));
            Globals.ContractTextReadCountHeight = height;
            Assert.Equal(0, CountedByTheProducer(withdrawal, height, now));
            Assert.False(LedgerIntegrityRules.MayReadContractCode(withdrawal, height));
            Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(withdrawal, height));
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, LedgerIntegrityRules.VbtcV1Frozen(Call("TransferCoin()", TransactionType.TKNZ_TX, vault, null, Casters[0], Casters[1].Address), height));   // V1's own functions stay refused

            var unwatched = Call("VBTCV2Any()", TransactionType.VBTC_V2_TRANSFER, Vault, null, Casters[0], Casters[1].Address);
            Assert.False(BtcAttestBalance.IsAttestedVault(Vault));
            Assert.True(CountedByTheProducer(unwatched, height, now) > 0);
        }

        /// <summary>The node's largest own kind of contract, minted, still fits what one block's producer takes.</summary>
        [Fact]
        public async Task TheLargestContractTheNodeWrites_StillFitsABlock()
        {
            await Start();
            var height = Globals.ContractTextReadCountHeight = Tip + 1;
            var uid = NewUid();
            var states = Enumerable.Range(1, 25).Select(i => new EvolvingFeature
            {
                EvolutionState = i, Name = "state" + i, Description = "state " + i + " of a long evolving collectible", IsDynamic = true, EvolveDate = new DateTime(2025, 1, 1).AddDays(i),
                Properties = new Dictionary<string, string> { ["color"] = "blue" + i, ["power"] = (i * 10).ToString() },
                SmartContractAsset = new SmartContractAsset { Name = "asset" + i + ".png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
            }).ToList();
            var assets = Enumerable.Range(1, 25).Select(i => new MultiAssetFeature { AssetId = Guid.NewGuid(), AssetAuthorName = "artist", FileName = "extra" + i + ".png", Location = "Asset Folder", Extension = ".png", FileSize = 2000 + i }).ToList();
            var body = VbtcTestContracts.BuildContractData(uid, Casters[0].Address, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = Casters[0].Address }) },
                new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(states) },
                new() { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(assets) },
            }, description: new string('d', 500));
            var mint = Mint(uid, body, Casters[0]);
            var (ok, why) = await TransactionValidatorService.VerifyTX(mint);
            Assert.True(ok, why);
            Assert.Single(LedgerIntegrityRules.WithinContractReadBudget(new List<VfxTx> { mint }, height, TimeUtil.GetTime()));
        }
    }
}
