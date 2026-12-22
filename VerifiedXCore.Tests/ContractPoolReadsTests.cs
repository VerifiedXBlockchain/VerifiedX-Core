using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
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
    /// How a producer shares a block's contract read allowance among the transactions in its pool: one that never fits is
    /// refused at admission and leaves the pool, one that does not fit what is left waits alone, and those that pay a usual
    /// fee for a usual contract go before heavy ones. Transactions enter through VerifyTX and the pool's own insert, and are
    /// chosen as a producer chooses them (TransactionData.ProcessTxPool, then LedgerIntegrityRules.WithinContractReadBudget).
    /// </summary>
    public class ContractPoolReadsTests : MembershipChainTestBase
    {
        private readonly (long, long, long, long, long, long, long, long, long, long, long) _prior =
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight);

        public ContractPoolReadsTests()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractBlockReadBudgetHeight = Globals.ContractReadLimitsHeight = 1;
            Globals.ContractRunLimitsHeight = Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = 1;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            ContractAdmissionReads.Forget();
        }

        public override void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight) = _prior;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            ContractAdmissionReads.Forget();
            base.Dispose();
        }

        private static int _uids;
        private static string NewUid() => $"b0{Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";

        private static string Pack(string source)
        {
            using var packed = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.SmallestSize))
                gzip.Write(System.Text.Encoding.Unicode.GetBytes(source));
            return Convert.ToBase64String(packed.ToArray());
        }

        private static string Plain(string uid, V minter, string description = "test fixture") => VbtcTestContracts.BuildContractData(uid, minter.Address, null, description: description);
        private static string Padded(string body, int lineBreaks) => Pack(NEW29_ContractCodeTests.Source(body) + new string('\n', lineBreaks));

        /// <summary><paramref name="tx"/> signed by <paramref name="by"/>, dated <paramref name="ago"/> seconds back.</summary>
        private static VfxTx Signed(VfxTx tx, V by, int ago = 0)
        {
            tx.FromAddress = by.Address;
            tx.Timestamp = TimeUtil.GetTime() - ago;
            tx.Fee = 0.00000100M;
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private static VfxTx Mint(string uid, string body, V by, int ago = 0) => Signed(new VfxTx
        {
            ToAddress = by.Address, TransactionType = TransactionType.NFT_MINT,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
        }, by, ago);

        private static VfxTx Call(string function, TransactionType type, string uid, string? body, V by, string to, int ago = 0) => Signed(new VfxTx
        {
            ToAddress = to, TransactionType = type,
            Data = body == null
                ? JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, ToAddress = to } })
                : JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA", ToAddress = to } }),
        }, by, ago);

        private static string Stored(string uid, string body, V owner)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address });
            return uid;
        }

        /// <summary>Offers a transaction as a peer does: judged alone, rated, put in the pool.</summary>
        private static async Task Offer(VfxTx tx)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(ok, $"{tx.TransactionType}: {why}");
            tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out why), why);
        }

        private static bool Pooled(VfxTx tx) => TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash) != null;

        /// <summary>The transactions a producer puts in the next block, as BlockchainData.CraftNewBlock chooses them.</summary>
        private static async Task<List<VfxTx>> Chosen()
        {
            var (height, now) = (Tip + 1, TimeUtil.GetTime());
            List<VfxTx> passed;
            using (ContractClock.ForBlock(now, height)) passed = await TransactionData.ProcessTxPool();
            return LedgerIntegrityRules.WithinContractReadBudget(LedgerIntegrityRules.WithinTransactionCap(passed, 1, height), height, now);
        }

        /// <summary>The units a producer counts for one transaction: the bodies it carries, and those with the stored code it reads.</summary>
        private static (long Carried, long Whole) Units(VfxTx tx)
        {
            using var clock = ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1);
            using var block = ContractReadWork.BeginBlock();
            using var carried = ContractReadWork.Begin();
            LedgerIntegrityRules.ContractBodyAllowed(tx, Tip + 1, inBlock: true);
            var alone = carried.Units;
            return (alone, alone + LedgerIntegrityRules.StoredReadUnitsAsJudged(tx, Tip + 1));
        }

        private static List<string> Hashes(IEnumerable<VfxTx> txs) => txs.Select(t => t.Hash).OrderBy(h => h, StringComparer.Ordinal).ToList();

        /// <summary>
        /// A rewrite that fits a block by itself and not with the stored code it replaces is refused at admission; one pooled
        /// before that code grew leaves the pool in the next pass, and what waits behind it is taken in that pass.
        /// </summary>
        [Fact]
        public async Task ARewriteThatNeverFitsWithTheCodeItReplaces_IsRefused_AndDoesNotHoldTheRestBack()
        {
            await Start();
            var owner = Casters[0];
            string heavy = NewUid(), burned = NewUid(), moved = NewUid(), minted = NewUid();
            Stored(heavy, Padded(Plain(heavy, owner), 400_000), owner);
            Stored(burned, Plain(burned, Casters[1]), Casters[1]);
            Stored(moved, Plain(moved, Casters[2]), Casters[2]);
            var update = Call("Update()", TransactionType.NFT_TX, heavy, Padded(Plain(heavy, owner, "second"), 400_000), owner, owner.Address, ago: 600);
            var (carried, whole) = Units(update);
            Assert.True(whole > carried + 400_000, $"{whole} against {carried}");
            Globals.MaxBlockContractReadWork = (carried + whole) / 2 / 9 * 10;                                       // it fits alone, not with the stored code

            var (ok, why) = await TransactionValidatorService.VerifyTX(update);
            Assert.False(ok);
            Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, why);

            update.TransactionRating = TransactionRating.A;
            TransactionData.GetPool().InsertSafe(update);
            var others = new[]
            {
                Call("Burn()", TransactionType.NFT_BURN, burned, null, Casters[1], Casters[1].Address),
                Call("Transfer()", TransactionType.NFT_TX, moved, Plain(moved, Casters[2]), Casters[2], Casters[3].Address),
                Mint(minted, Plain(minted, Casters[3]), Casters[3]),
            };
            foreach (var tx in others) await Offer(tx);
            var chosen = await Chosen();
            Assert.Equal(Hashes(others), Hashes(chosen));
            Assert.False(Pooled(update));
        }

        /// <summary>
        /// Heavy mints with a small fee, dated before everything else, go behind the usual ones and take what these leave of the
        /// block's allowance; those left out wait their turn, and take it.
        /// </summary>
        [Fact]
        public async Task HeavyContractCode_WaitsBehindWhatOthersPayAUsualFeeFor_AndIsTakenInItsTurn()
        {
            await Start();
            string burned = NewUid(), moved = NewUid(), minted = NewUid();
            Stored(burned, Plain(burned, Casters[1]), Casters[1]);
            Stored(moved, Plain(moved, Casters[2]), Casters[2]);
            var heavy = new List<VfxTx>();
            for (var i = 0; i < 4; i++) { var uid = NewUid(); heavy.Add(Mint(uid, Padded(Plain(uid, Casters[0], $"{i}"), 1_000_000), Casters[0], ago: 1_000 - i)); }
            Assert.InRange(Units(heavy[0]).Whole, Globals.MaxBlockContractReadWork / 4, Globals.MaxBlockContractReadWork / 10 * 9); // two or three fit a block
            foreach (var tx in heavy) await Offer(tx);
            var usual = new List<VfxTx>
            {
                Call("Burn()", TransactionType.NFT_BURN, burned, null, Casters[1], Casters[1].Address),
                Call("Transfer()", TransactionType.NFT_TX, moved, Plain(moved, Casters[2]), Casters[2], Casters[3].Address),
                Mint(minted, Plain(minted, Casters[3]), Casters[3]),
                Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX }, Casters[4]),
            };
            foreach (var tx in usual) await Offer(tx);

            var chosen = await Chosen();
            Assert.Subset(Hashes(chosen).ToHashSet(), Hashes(usual).ToHashSet());
            Assert.InRange(chosen.Count(t => heavy.Any(h => h.Hash == t.Hash)), 1, 3);
            Assert.All(heavy, h => Assert.True(Pooled(h)));
            var tip = Tip;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>One that does not fit what is left leaves out only itself and its sender's later ones; it is not read for the pass that leaves it out.</summary>
        [Fact]
        public async Task OneThatDoesNotFitWhatIsLeft_WaitsAlone_AndIsNotReadAgain()
        {
            await Start();
            var bodies = new Dictionary<string, string>();
            VfxTx MintOf(V by, int lineBreaks, int ago, string mark) { var uid = NewUid(); var body = Padded(Plain(uid, by, mark), lineBreaks); bodies[mark] = body; return Mint(uid, body, by, ago); }
            var first = MintOf(Casters[0], 0, 900, "first");
            var large = MintOf(Casters[1], 300_000, 800, "large");
            var largeSendersNext = Signed(new VfxTx { ToAddress = Casters[2].Address, Amount = 0.1M, TransactionType = TransactionType.TX }, Casters[1], ago: 700);
            var small = MintOf(Casters[2], 0, 600, "small");
            var room = Units(first).Whole + Units(large).Whole - 1;
            foreach (var tx in new[] { first, large, largeSendersNext, small }) await Offer(tx);
            Globals.MaxBlockContractReadWork = room / 9 * 10;

            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            SmartContractMain.DecompileForTests = body => reads.AddOrUpdate(body, 1, (_, n) => n + 1);
            var chosen = await Chosen();
            Assert.Equal(Hashes(new[] { first, small }), Hashes(chosen));
            Assert.False(reads.ContainsKey(bodies["large"]));
            Assert.True(Pooled(large) && Pooled(largeSendersNext));
        }

        /// <summary>
        /// After a restart no units are known: what is read in one pass, taken or not, is held to about two allowances however
        /// many heavy transactions wait, and each found not to fit is known by the next pass.
        /// </summary>
        [Fact]
        public async Task WithNoUnitsKnown_OnePassReadsNoMoreThanItsBound()
        {
            await Start();
            var heavy = new List<VfxTx>();
            for (var i = 0; i < 10; i++) { var uid = NewUid(); var by = Casters[i % 5]; heavy.Add(Mint(uid, Padded(Plain(uid, by, $"{i}"), 100_000), by, ago: 500 - i)); }
            foreach (var tx in heavy) await Offer(tx);
            var each = Units(heavy[0]).Whole;
            Globals.MaxBlockContractReadWork = (each + each / 2) / 9 * 10;                                          // room for one and a half
            ContractAdmissionReads.Forget();

            async Task<(int Taken, long Read)> Pass()
            {
                using var work = ContractReadWork.Begin();
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                    return ((await TransactionData.ProcessTxPool()).Count, work.Units);
            }
            var first = await Pass();
            Assert.Equal(1, first.Taken);
            Assert.InRange(first.Read, each, 4 * each);
            Assert.All(heavy, h => Assert.True(Pooled(h)));
        }

        /// <summary>A sender's payment that follows its mint is taken after the mint, and a transaction that reads no contract code keeps its place before both.</summary>
        [Fact]
        public async Task ASendersTransactions_KeepTheirOrder()
        {
            await Start();
            var uid = NewUid();
            var mint = Mint(uid, Plain(uid, Casters[0]), Casters[0], ago: 300);
            var next = Signed(new VfxTx { ToAddress = Casters[2].Address, Amount = 0.1M, TransactionType = TransactionType.TX }, Casters[0], ago: 200);
            var other = Signed(new VfxTx { ToAddress = Casters[2].Address, Amount = 0.1M, TransactionType = TransactionType.TX }, Casters[1], ago: 100);
            foreach (var tx in new[] { mint, next, other }) await Offer(tx);
            Assert.Equal(new[] { other.Hash, mint.Hash, next.Hash }, TransactionData.BestPaidReadsFirst(new List<VfxTx> { mint, next, other }, Tip + 1).Select(t => t.Hash));
            Assert.Equal(new[] { mint.Hash, next.Hash, other.Hash }, TransactionData.BestPaidReadsFirst(new List<VfxTx> { mint, next, other }, 0).Select(t => t.Hash)); // below the read budget's height: as before
            Assert.Equal(3, (await Chosen()).Count);
        }
    }
}
