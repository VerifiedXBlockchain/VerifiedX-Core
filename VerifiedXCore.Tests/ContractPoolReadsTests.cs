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
        private readonly (long, long) _limits = (ContractAdmissionReads.MostUnitsPerSender, Globals.PathAuditRulesHeight);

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
            (ContractAdmissionReads.MostUnitsPerSender, Globals.PathAuditRulesHeight) = _limits;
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
        private static async Task<List<VfxTx>> Chosen(int ahead = 0)
        {
            var (height, now) = (Tip + 1, TimeUtil.GetTime() + ahead);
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
        /// A mint whose code this producer cannot read now (its disk, its memory) is no bad mint: it waits in the pool, the others go into the
        /// block, and it is taken for the next one. So is a creation that cannot be read once the block's transactions are gone over again.
        /// </summary>
        [Fact]
        public async Task AMintTheProducerCannotReadNow_StaysInThePool_AndIsTakenLater()
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = Globals.PathAuditRulesHeight = 1;
                var (unread, other) = (NewUid(), NewUid());
                var body = Plain(unread, Casters[0]);
                var (mint, second) = (Mint(unread, body, Casters[0]), Mint(other, Plain(other, Casters[1]), Casters[1]));
                await Offer(mint);
                await Offer(second);
                foreach (var fault in new Func<Exception>[] { () => new OutOfMemoryException(), () => new System.IO.IOException("the disk") })
                {
                    var faults = 0;
                    LedgerIntegrityRules.ForgetStoredFeatureReads();
                    LedgerIntegrityRules.ParseFactsForTests = text => { if (text == body) { faults++; throw fault(); } };
                    try
                    {
                        Assert.Equal(new[] { second.Hash }, (await Chosen()).Select(t => t.Hash));
                        Assert.True(faults > 0);
                        Assert.True(Pooled(mint));
                        using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                        {
                            Assert.Equal(new[] { second.Hash }, TransactionData.DropDuplicateContractCreations(new List<VfxTx> { mint, second }).Select(t => t.Hash));
                            // Nor does it hold its UID against another's creation, which can be read.
                            var same = Mint(unread, Plain(unread, Casters[2]), Casters[2]);
                            Assert.Equal(new[] { same.Hash, second.Hash }, TransactionData.DropDuplicateContractCreations(new List<VfxTx> { mint, same, second }).Select(t => t.Hash));
                        }
                    }
                    finally { LedgerIntegrityRules.ParseFactsForTests = null; }
                }
                Assert.Equal(Hashes(new[] { mint, second }), Hashes(await Chosen()));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>The largest contract the node writes, evolved or rewritten, is offered, passed over the pool and taken into the next block, on both sides of the height.</summary>
        [Theory]
        [InlineData("Evolve()", false)]
        [InlineData("Evolve()", true)]
        [InlineData("Update()", false)]
        [InlineData("Update()", true)]
        public async Task TheLargestContractTheNodeWrites_IsTakenFromThePool(string function, bool fromTheHeight)
        {
            await Start();
            if (!fromTheHeight) Globals.ContractTextReadCountHeight = long.MaxValue;
            var (uid, owner) = (NewUid(), Casters[0]);
            Stored(uid, ContractTextReadCountTests.Largest(uid, owner.Address, token: true, 60, 6_000, 20_000), owner);
            var tx = Call(function, TransactionType.NFT_TX, uid, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData + " ", owner, owner.Address);
            await Offer(tx);
            Assert.Equal(tx.Hash, Assert.Single(await Chosen()).Hash);
        }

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
        /// Code that reads otherwise within the limits of the producer's pass over its pool than it does in a block below the heights that
        /// bound it there is judged for the block as every other node judges it: the producer leaves it out, and the next node takes the block.
        /// </summary>
        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 2)]
        public async Task CodeThePassReadsOtherwiseThanABlockDoes_IsLeftOutOfTheProducersBlock_BelowTheHeight(bool readsBounded, int times)
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;
            Globals.ContractTextReadCountHeight = long.MaxValue;
            if (!readsBounded)
                Globals.StoredReadBudgetHeight = Globals.ContractReadLimitsHeight = Globals.ContractBlockReadBudgetHeight = Globals.StoredBodyReadCountHeight =
                    Globals.StoredReadOncePerBlockHeight = Globals.RewriteRuleTypesHeight = Globals.ContractRunLimitsHeight = long.MaxValue;
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            var (uid, owner) = (NewUid(), Casters[0]);
            Stored(uid, Plain(uid, owner), owner);
            var body = Pack(ReadsOtherwiseWithinLimits(uid, owner.Address, readsBounded ? 3 : 4, doublesInCall: readsBounded));
            object named = new { Function = "Update()", ContractUID = uid, Data = body, MD5List = "NA", ToAddress = owner.Address };
            var update = Signed(new VfxTx { ToAddress = owner.Address, TransactionType = TransactionType.NFT_TX, Data = JsonConvert.SerializeObject(times == 1 ? new[] { named } : new[] { named, new { Data = body } }) }, owner);
            var payment = Signed(new VfxTx { ToAddress = Casters[2].Address, Amount = 0.1M, TransactionType = TransactionType.TX }, Casters[1]);
            var (ok, why) = await TransactionValidatorService.VerifyTX(update, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime());
            Assert.False(ok);
            Assert.Contains("Royalty", why);
            // In the pool as one that was admitted while its code read otherwise.
            update.TransactionRating = TransactionRating.A;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(update, TransactionData.GetPool(), out why), why);
            await Offer(payment);

            var height = Tip + 1;
            var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
            Block? block = null;
            for (var tries = 0; tries < 3; tries++)
            {
                block = await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true) ?? block;
                Assert.DoesNotContain(update.Hash, Hashes(block?.Transactions ?? new List<VfxTx>()));
            }
            Assert.NotNull(block);
            Assert.Contains(payment.Hash, Hashes(block!.Transactions));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(height, Tip);
        }

        /// <summary>
        /// A contract with a royalty whose id is read in a run that works through much text inside a built-in that takes a stopped argument for none:
        /// stopped there, the run fails, and the read with it; run to its end it does not.
        /// </summary>
        private static string ReadsOtherwiseWithinLimits(string uid, string minter, int copies, bool doublesInCall)
        {
            var build = "var Long = \"x\"\n" + string.Concat(Enumerable.Repeat("Long = Long + Long\n", 22));
            return $@"let SmartContractUID = ""{uid}""
let Name = ""n""
let Description = ""d""
let MinterAddress = ""{minter}""
let MinterName = ""m""
let FileSize = 0
let FileName = ""f""
let AssetAuthorName = ""a""
let SCVersion = 1
let Properties = ""a:b""
var within = 0
{(doublesInCall ? "" : build)}function Heavy() : string {{
within = 1
{(doublesInCall ? build : "")}var w = """"
{string.Concat(Enumerable.Repeat("w = Long + \"\"\n", copies))}within = 0
return ""T"" }}
function GetNFTId() : string {{
getTokenDetails(Heavy(), ""T"", 2, 1, false, false, ""0"", ""0"")
var q = 1 / (1 - within)
return SmartContractUID }}
function GetNFTFeatures() : string {{ return ""{(int)FeatureName.Royalty}"" }}
function NftMain(q : string) : string {{ if q == ""getroyaltydata"" {{ return ""0|->0.05|->{minter}"" }} return ""x"" }}
";
        }

        /// <summary>
        /// A producer reads the code of the block it makes once: for its pass over the pool, its choice and its own check of the block. Another
        /// node, or this one when the block comes back, reads it itself and counts the same.
        /// </summary>
        [Fact]
        public async Task TheCodeOfABlock_IsReadOnceInMakingIt()
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            string failing = NewUid(), clock = NewUid(), minted = NewUid();
            string FailingBody(string uid) => NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(Plain(uid, Casters[0])) + "\nlet x = y\n");
            var bodies = new[]
            {
                Stored(failing, FailingBody(failing), Casters[0]) is var _ ? FailingBody(failing) : "",
                Pack(NEW29_ContractCodeTests.Source(Plain(clock, Casters[1])) + "\nvar now = dateProc(\"\", \"\", \"\")\n"),
                Plain(minted, Casters[2]),
            };
            var pooled = new[]
            {
                Signed(new VfxTx { ToAddress = Casters[4].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = failing }) }, Casters[3]),
                Mint(clock, bodies[1], Casters[1]),
                Mint(minted, bodies[2], Casters[2]),
            };
            foreach (var tx in pooled) await Offer(tx);

            var reads = CountReads();
            var height = Tip + 1;
            var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
            var block = await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true);
            Assert.NotNull(block);
            Assert.Subset(Hashes(block!.Transactions).ToHashSet(), Hashes(pooled).ToHashSet());
            Assert.All(bodies, body => Assert.Equal(1, reads.GetValueOrDefault(body)));
            reads.Clear();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.All(bodies, body => Assert.True(reads.GetValueOrDefault(body) >= 1));
        }

        /// <summary>
        /// Packed code whose fault is at the end of the data (its checksum) is unpacked in full to be found out. That is done once where the
        /// transaction that carries it is offered, once by the producer of its block, and once by a node that judges and applies the block.
        /// </summary>
        [Fact]
        public async Task PackedCodeWithAFaultAtItsEnd_IsUnpackedOnce_OfferedMadeAndJudged()
        {
            await Start();
            var attested = Globals.VbtcV2DkgAttestationHeight;
            (Globals.PathAuditRulesHeight, Globals.VbtcV2DkgAttestationHeight) = (1, 1);                              // as on every network: a mint is asked whether it makes a vault
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            var minted = Enumerable.Range(0, 3).Select(i => (Uid: NewUid(), By: Casters[i])).Select(m => (m.Uid, m.By, Body: ContractTextReadCountTests.WithAWrongChecksum(Pack(m.Uid + new string(' ', 1_000_000))))).ToList();
            var unpacked = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            void EachOnce(string when)
            {
                Assert.All(minted, m => Assert.True(unpacked.GetValueOrDefault(m.Body) == 1, $"{when}: {unpacked.GetValueOrDefault(m.Body)} times"));
                unpacked.Clear();
                LedgerIntegrityRules.ForgetStoredFeatureReads();                                                    // the next is another node, or this one after a start
            }
            SmartContractUtility.UnpackForTests = packed => unpacked.AddOrUpdate(Convert.ToBase64String(packed), 1, (_, n) => n + 1);
            try
            {
                foreach (var (uid, by, body) in minted) await Offer(Mint(uid, body, by));
                EachOnce("offered");
                var height = Tip + 1;
                var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                var block = await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true);
                Assert.Equal(1 + minted.Count, block?.Transactions.Count);
                EachOnce("made");
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block!), false));
                Assert.Equal(height, Tip);
                EachOnce("judged and applied");
                Assert.All(minted, m => Assert.Equal(m.Body, SmartContractStateTrei.GetSmartContractState(m.Uid)?.ContractData));
            }
            finally
            {
                SmartContractUtility.UnpackForTests = null;
                Globals.VbtcV2DkgAttestationHeight = attested;
            }
        }

        /// <summary>What is taken from an earlier pass over the same transactions counts, is kept and is refused as its first reading was, and only for the block it was read for.</summary>
        [Fact]
        public async Task WhatWasReadInMakingABlock_CountsTheSame_AndStandsForThatBlockAlone()
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;
            string uid = NewUid(), failing = NewUid();
            var body = Plain(uid, Casters[0]);
            Stored(failing, NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(Plain(failing, Casters[0])) + "\nlet x = y\n"), Casters[0]);
            var (mint, names, refused) = (Mint(uid, body, Casters[0]),
                Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { ContractUID = failing }) }, Casters[0]),
                Mint(uid, NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(body) + "\nlet r = rand(5)\n"), Casters[0]));
            var (height, now) = (Tip + 1, TimeUtil.GetTime());
            var reads = CountReads();
            (string?, long, long, bool, int) Pass(long time)
            {
                reads.Clear();
                using var clock = ContractClock.ForBlock(time, height);
                using var block = ContractReadWork.BeginBlock();
                Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(mint, height, inBlock: true));
                var carried = block.Units;
                Assert.Equal(uid, SmartContractMain.ReadCarriedInMemory(body).SmartContractUID);
                var stored = LedgerIntegrityRules.StoredReadUnitsAsJudged(names, height);
                return (LedgerIntegrityRules.ContractBodyAllowed(refused, height, inBlock: true), carried, stored, stored > 0 && carried > 0, reads.Values.Sum());
            }
            var alone = Pass(now);
            Assert.Equal((true, 2), (alone.Item4, alone.Item5));
            Assert.NotNull(alone.Item1);
            using (CraftReads.Open())
            {
                Assert.Equal(alone, Pass(now));
                Assert.Equal(alone with { Item5 = 0 }, Pass(now));
                Assert.Equal(alone, Pass(now + 1));                                                                  // a block of another time
                Globals.ContractTextReadCountHeight = height + 1;                                                    // below the height nothing is kept
                Assert.Equal(2, Pass(now).Item5);
                Assert.Equal(2, Pass(now).Item5);
                Globals.ContractTextReadCountHeight = 1;
            }
            Assert.Equal(alone, Pass(now));
        }

        /// <summary>
        /// Code that is handed the chain's height is handed it again when what it gave is taken from an earlier pass: what is kept of the answer
        /// beyond the block is kept for that height alone.
        /// </summary>
        [Fact]
        public async Task CodeHandedTheHeight_IsTakenAsReadAtThatHeight()
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;
            var uid = NewUid();
            var source = NEW29_ContractCodeTests.Source(ContractTextReadCountTests.ReturningText(uid, Casters[0].Address, $"{(int)FeatureName.Evolving}", 10));
            var body = Pack(source.Replace("let EvolveDynamic = false", "let EvolveDynamic = true") + "\nfunction DynamicEvolve(state : int, height : int) : int { if height > 0 { return 1 } return 2 }\n");
            var reads = CountReads();
            var height = Tip + 1;
            using var craft = CraftReads.Open();
            using var clock = ContractClock.ForBlock(TimeUtil.GetTime(), height);
            long? units = null;
            for (var pass = 0; pass < 2; pass++)
            {
                using var work = ContractReadWork.Begin();
                using var scope = ContractReadScope.Begin(height);
                var mark = ContractClock.HeightMark;
                Assert.Equal(uid, LedgerIntegrityRules.ReadSoldContract(body)!.SmartContractUID);
                Assert.Equal(height - 1, ContractClock.HeightHandedSince(mark));
                Assert.Equal(units ??= work.Units, work.Units);
                Assert.True(work.Units > 0);
            }
            Assert.Equal(1, reads[body]);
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
            Globals.MaxBlockContractReadWork = 6_000_000;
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

        /// <summary>
        /// Payments carrying heavy contract code, dated first and paying the least per read, take their turn with the rest lane's
        /// readers, the best paid per read first, not the payments lane's: two honest mints are proposed in the first proposal
        /// beside them, whether their full check passes them or refuses them (reserves' sends with no unlock time, kept in the
        /// pool from before), also right after a restart, when no row's reads are counted yet; and a plain payment is
        /// proposed as before.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task HonestMints_AreProposedFirst_BesidePaymentsCarryingHeavyCode(bool refused, bool restarted)
        {
            await Start();
            Globals.MaxBlockContractReadWork = 60_000_000;
            var heavy = new List<VfxTx>();
            for (var i = 0; i < (restarted ? 12 : 3); i++)
            {
                var uid = NewUid();
                var by = refused ? AReserveKey() : restarted ? AFundedKey() : Casters[i]; // a reserve's send with no unlock time: its full check refuses it
                heavy.Add(Signed(new VfxTx { ToAddress = Casters[4].Address, Amount = 0.1M, TransactionType = TransactionType.TX,
                    Data = JsonConvert.SerializeObject(new { Data = Padded(Plain(uid, by, $"{i}"), 1_000_000) }) }, by, ago: 1_000 - i));
            }
            string first = NewUid(), second = NewUid();
            var mints = new[] { Mint(first, Plain(first, Casters[3]), Casters[3]), Mint(second, Plain(second, Casters[4]), Casters[4]) };
            // The heavy payments together leave less of the producer's nine tenths of the allowance than one mint reads.
            Globals.MaxBlockContractReadWork = (heavy.Sum(h => Units(h).Whole) + Units(mints[0]).Whole / 2) * 10 / 9;
            foreach (var tx in heavy)
            {
                if (!refused) { await Offer(tx); continue; }
                Assert.False((await TransactionValidatorService.VerifyTX(tx)).Item1); // in the pool from before (an older node's admission)
                tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(tx);
                MempoolEvictionUtility.NoteInserted(tx);
            }
            foreach (var tx in mints) await Offer(tx);
            var payer = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = payer.Address, Balance = 10M, Nonce = 0 });
            var plain = Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX }, payer);
            await Offer(plain);
            if (restarted)
            {
                ContractAdmissionReads.Forget(); // a node just restarted has counted none of their reads: by fee per length
                Assert.Null(ContractAdmissionReads.BlockUnitsOf(heavy[0].Hash));
            }
            var chosen = await Chosen();
            Assert.All(mints, m => Assert.Contains(chosen, t => t.Hash == m.Hash));
            Assert.Contains(chosen, t => t.Hash == plain.Hash);
            if (!refused) return;
            // Each refused one leaves the pool at the full check that refuses it: no later block's allowance is spent on it again.
            for (var block = 0; block < 3 && heavy.Any(Pooled); block++)
            {
                foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash); // a block takes them
                chosen = await Chosen();
            }
            Assert.All(heavy, h => Assert.False(Pooled(h)));
        }

        /// <summary>A funded key.</summary>
        private static V AFundedKey()
        {
            var key = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key.Address, Balance = 10M, Nonce = 0 });
            return key;
        }

        /// <summary>A funded reserve's key.</summary>
        private static V AReserveKey()
        {
            while (true)
            {
                var key = NewKey();
                var address = ReserveAccount.GetHumanAddress(key.Pub);
                if (!address.StartsWith("xRBX", StringComparison.Ordinal)) continue;
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 10M, Nonce = 0 });
                return key with { Address = address };
            }
        }

        /// <summary>
        /// An honest payment carrying a small contract body, beside payments carrying heavy code dated before it, is proposed
        /// within a few blocks: it is the best paid per read of the readers.
        /// </summary>
        [Fact]
        public async Task APaymentCarryingASmallBody_IsProposedWithinAFewBlocks_BesideHeavyOnes()
        {
            await Start();
            Globals.MaxBlockContractReadWork = 6_000_000;
            for (var i = 0; i < 3; i++)
            {
                var uid = NewUid();
                await Offer(Signed(new VfxTx { ToAddress = Casters[4].Address, Amount = 0.1M, TransactionType = TransactionType.TX,
                    Data = JsonConvert.SerializeObject(new { Data = Padded(Plain(uid, Casters[i], $"{i}"), 1_000_000) }) }, Casters[i], ago: 1_000 - i));
            }
            var small = NewUid();
            var honest = Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX,
                Data = JsonConvert.SerializeObject(new { Data = Plain(small, Casters[3]) }) }, Casters[3]);
            await Offer(honest);
            for (var block = 1; block <= 3; block++)
            {
                var chosen = await Chosen();
                if (chosen.Any(t => t.Hash == honest.Hash)) return;
                foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash); // a block takes them
            }
            Assert.True(false, "the payment carrying a small body was not proposed within three blocks");
        }

        /// <summary>
        /// One that does not fit what is left leaves out only itself and what its sender sends after it in its lane; it is not
        /// read for the pass that leaves it out. Its sender's later payment, in the payments' lane, is proposed.
        /// </summary>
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
            Assert.Equal(Hashes(new[] { first, small, largeSendersNext }).OrderBy(h => h, StringComparer.Ordinal), Hashes(chosen).OrderBy(h => h, StringComparer.Ordinal));
            Assert.False(reads.ContainsKey(bodies["large"]));
            Assert.True(Pooled(large));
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

        /// <summary>
        /// One refused in the pass uses its sender's allowance up for all that was read for it, also what no rule counts for a block: here
        /// whether the contract it names is a vault.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneRefusedInThePass_IsChargedForReadsNoRuleCounts(bool hasBalance)
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;
            V owner = Casters[0], stranger = Casters[1];
            var uid = NewUid();
            var body = Padded(Plain(uid, owner), 400_000);
            Stored(uid, body, owner);
            if (hasBalance)
            {
                // Let the full check reach the same plain contract and read its code.
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                state.SCStateTreiTokenizationTXes = new() { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = stranger.Address, Amount = 0.0003M } };
                SmartContractStateTrei.UpdateSmartContract(state);
            }
            long once;
            using (var budget = ContractReadBudget.Begin())
            {
                SmartContractMain.GenerateSmartContractInMemory(body);
                once = ContractReadUnits.Of(budget, LedgerIntegrityRules.BodyTextUnits(body)).Counted(text: true);
            }
            ContractAdmissionReads.MostUnitsPerSender = 4 * once;                                                   // a quarter is the least such a refusal uses up
            var refused = Signed(new VfxTx
            {
                ToAddress = stranger.Address, TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = uid, LockId = "lock-pass", Amount = 0.0003M, AmountSats = 30_000, EvmDestination = "0x" + new string('4', 40) }),
            }, stranger);
            refused.TransactionRating = TransactionRating.A;
            TransactionData.GetPool().InsertSafe(refused);                                                          // as when it was a vault to the node that took it
            var reason = new ProposalPrecheck(Tip + 1).DeadReason(refused);
            var reads = CountReads();
            Assert.Empty(await Chosen());
            Assert.False(Pooled(refused));
            if (!hasBalance)
            {
                Assert.Equal("its sender's vBTC balance does not cover the debit", reason);
                Assert.Equal(0, reads.Values.Sum());
                Assert.Equal(0, ContractAdmissionReads.UnitsOf(stranger.Address));
                return;
            }
            Assert.Null(reason);
            Assert.Equal(2, reads.Values.Sum());
            Assert.True(ContractAdmissionReads.UnitsOf(stranger.Address) >= 2 * once, $"{ContractAdmissionReads.UnitsOf(stranger.Address)}, one read {once}");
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
            Assert.Equal(new[] { other.Hash, mint.Hash, next.Hash }, TransactionData.BestPaidReadsFirst(new List<VfxTx> { mint, next, other }).Select(t => t.Hash));
            Assert.Equal(3, (await Chosen()).Count);
        }

        /// <summary><paramref name="tx"/> with another fee.</summary>
        private static VfxTx Paying(decimal fee, VfxTx tx, V by)
        {
            tx.Fee = fee;
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        /// <summary>
        /// A body cheap to read until <paramref name="from"/> (unix seconds), whose feature list has then doubled
        /// <paramref name="doublings"/> times: at eight a read of it is stopped by a limit.
        /// </summary>
        private static string Growing(string uid, V minter, long from, int doublings)
        {
            var royalty = new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = Newtonsoft.Json.Linq.JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = minter.Address }) }
            };
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, minter.Address, royalty)).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var ticks = DateTimeOffset.FromUnixTimeSeconds(from).UtcDateTime.Ticks;
            return Pack(source[..at] + "var Features = \"1\"\nif(dateProc(\"" + ticks + "\") == true)\n{\n"
                + string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", doublings)) + "}\n" + source[(source.IndexOf('\n', at) + 1)..]);
        }

        private static System.Collections.Concurrent.ConcurrentDictionary<string, int> CountReads()
        {
            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            SmartContractMain.DecompileForTests = body => reads.AddOrUpdate(body, 1, (_, n) => n + 1);
            return reads;
        }

        /// <summary>
        /// Mints that offer the highest fees, accepted into the pool while their code was cheap to read and refused once it is
        /// not, take none of the block's allowance and only a share of the pass: what others pay a usual fee for is taken in
        /// that same block. One sender's are read once in a pass, and it comes after everybody else in the next.
        /// </summary>
        [Fact]
        public async Task CodeRefusedOnlyWhenTheBlockIsMade_TakesNoneOfWhatOthersPayFor()
        {
            await Start();
            const int later = 600;
            var from = TimeUtil.GetTime() + later / 2;
            var bodies = new List<string>();
            var changing = new List<(VfxTx Tx, V By)>();
            for (var i = 0; i < 12; i++)
            {
                var (uid, by) = (NewUid(), Casters[i % 3]);
                bodies.Add(Growing(uid, by, from, doublings: 8));
                changing.Add((Paying(0.01M, Mint(uid, bodies[^1], by, ago: 900 - i), by), by));
            }
            foreach (var (tx, _) in changing) await Offer(tx);
            string moved = NewUid(), minted = NewUid();
            Stored(moved, Plain(moved, Casters[3]), Casters[3]);
            var usual = new List<VfxTx> { Mint(minted, Plain(minted, Casters[4]), Casters[4]), Call("Transfer()", TransactionType.NFT_TX, moved, Plain(moved, Casters[3]), Casters[3], Casters[4].Address) };
            foreach (var tx in usual) await Offer(tx);

            var reads = CountReads();
            var chosen = await Chosen(later);
            Assert.Equal(Hashes(usual), Hashes(chosen));
            var read = bodies.Select((b, i) => (Sender: changing[i].By.Address, Read: reads.ContainsKey(b))).Where(x => x.Read).Select(x => x.Sender).ToList();
            Assert.InRange(read.Count, 1, 3);
            Assert.Equal(read.Distinct().Count(), read.Count);
            Assert.All(read, sender => Assert.True(ContractAdmissionReads.UnitsOf(sender) >= ContractAdmissionReads.MostUnitsPerSender / 4));

            var waiting = changing.Where(c => Pooled(c.Tx) && read.Contains(c.By.Address)).Select(c => c.Tx).First();
            Assert.Equal(new[] { usual[0].Hash, waiting.Hash }, TransactionData.BestPaidReadsFirst(new List<VfxTx> { waiting, usual[0] }).Select(t => t.Hash));

            // One refused then is not judged again for a while, whoever offers it: it costs its sender no more than it did.
            var (gone, by1) = changing.First(c => !Pooled(c.Tx));
            var used = ContractAdmissionReads.UnitsOf(by1.Address);
            Assert.Contains("send the transaction again later", (await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(gone))).Message);
            Assert.Equal(used, ContractAdmissionReads.UnitsOf(by1.Address));
            Assert.True(used < ContractAdmissionReads.MostUnitsPerSender);
        }

        /// <summary>Mints of one UID, of which a block takes one: the others stay in the pool unread, and what they would have read is there for another's. Once it is mined they are refused unread.</summary>
        [Fact]
        public async Task MintsOfOneUid_AreReadForTheOneThatIsTaken()
        {
            await Start();
            var uid = NewUid();
            var bodies = Enumerable.Range(0, 4).Select(i => Padded(Plain(uid, Casters[i]), 700_000)).ToList();
            var same = bodies.Select((b, i) => Paying(0.01M, Mint(uid, b, Casters[i], ago: 900 - i), Casters[i])).ToList();
            foreach (var tx in same) await Offer(tx);
            var own = NewUid();
            var other = Mint(own, Padded(Plain(own, Casters[4]), 700_000), Casters[4]);
            await Offer(other);
            var each = Units(other).Whole;
            Globals.MaxBlockContractReadWork = (2 * each + each / 2) / 9 * 10;                                       // room for two and a half

            var reads = CountReads();
            var chosen = await Chosen();
            Assert.Equal(2, chosen.Count);
            Assert.Contains(chosen, t => t.Hash == other.Hash);
            Assert.Single(bodies, b => reads.ContainsKey(b));
            Assert.All(same, t => Assert.True(Pooled(t)));

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            reads.Clear();
            Assert.Empty(await Chosen());
            Assert.DoesNotContain(bodies, b => reads.ContainsKey(b));
            Assert.All(same, t => Assert.False(Pooled(t)));
        }

        /// <summary>One owner's transfers of a contract and an update of it, of which a block takes one: the others wait unread.</summary>
        [Fact]
        public async Task CallsOfOneContractThatNoBlockTakesTogether_AreReadForTheOneThatIsTaken()
        {
            await Start();
            var (owner, uid) = (Casters[0], NewUid());
            var (body, rewritten) = (Padded(Plain(uid, owner), 300_000), Padded(Plain(uid, owner, "rewritten"), 300_000));
            Stored(uid, body, owner);
            var calls = new List<VfxTx> { Paying(0.01M, Call("Update()", TransactionType.TKNZ_TX, uid, rewritten, owner, owner.Address, ago: 900), owner) };
            for (var i = 1; i < 4; i++) calls.Add(Paying(0.01M, Call("Transfer()", TransactionType.TKNZ_TX, uid, body, owner, Casters[i].Address, ago: 900 - i), owner));
            foreach (var tx in calls) await Offer(tx);
            var reads = CountReads();
            Assert.Equal(new[] { calls[0].Hash }, (await Chosen()).Select(t => t.Hash));
            Assert.InRange(reads.GetValueOrDefault(body), 0, 1);                                                     // the stored code the update replaces
            Assert.All(calls, t => Assert.True(Pooled(t)));
        }

        /// <summary>
        /// A transaction that replaces its sender's pooled one, for a higher fee, names the same contract: it is not kept waiting
        /// for that, and takes the other's place in the block. Another sender's then has the contract the replaced one named.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransactionThatReplacesAPooledOne_TakesItsPlaceInTheBlock(bool stored)
        {
            var prior = Globals.TXHeightRule4;
            try
            {
                await Start();
                Globals.TXHeightRule4 = Tip - 1; // nonces are enforced: a higher fee at the same nonce replaces
                var (by, uid, free) = (Casters[0], NewUid(), NewUid());
                var body = Plain(uid, by);
                if (stored) Stored(uid, body, by);
                var first = Paying(0.001M, stored ? Call("Transfer()", TransactionType.NFT_TX, uid, body, by, Casters[1].Address, ago: 900) : Mint(uid, body, by, ago: 900), by);
                var second = Paying(0.002M, stored ? Call("Update()", TransactionType.NFT_TX, uid, Plain(uid, by, "second"), by, by.Address, ago: 100) : Mint(uid, Plain(uid, by, "second"), by, ago: 100), by);
                var other = Mint(free, Plain(free, Casters[3]), Casters[3]);
                foreach (var tx in new[] { first, second, other }) { tx.TransactionRating = TransactionRating.A; TransactionData.GetPool().InsertSafe(tx); }

                var chosen = await Chosen();
                Assert.Equal(Hashes(new[] { second, other }), Hashes(chosen));
                var tip = Tip;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
                Assert.Equal(tip + 1, Tip);
                // Replaced in the proposal, or (offered after its replacement, which the first place takes by its fee) refused at its spent nonce by the next.
                await Chosen();
                Assert.False(Pooled(first));
            }
            finally { Globals.TXHeightRule4 = prior; }
        }

        /// <summary>A mint whose code came to cost more than twice what it did when it was accepted is not taken for its place then: it waits, and is taken in its place by what it costs now.</summary>
        [Fact]
        public async Task CodeThatCostsMoreThanItDid_IsTakenByWhatItCostsNow()
        {
            await Start();
            const int later = 600;
            string uid = NewUid(), other = NewUid();
            var grows = Paying(0.00001M, Mint(uid, Growing(uid, Casters[0], TimeUtil.GetTime() + later / 2, doublings: 5), Casters[0], ago: 900), Casters[0]);
            var usual = Mint(other, Plain(other, Casters[1]), Casters[1]);
            foreach (var tx in new[] { grows, usual }) await Offer(tx);
            var before = ContractAdmissionReads.BlockUnitsOf(grows.Hash)!.Value;
            Assert.Equal(new[] { usual.Hash }, (await Chosen(later)).Select(t => t.Hash));
            Assert.True(Pooled(grows));
            Assert.True(ContractAdmissionReads.BlockUnitsOf(grows.Hash) > 2 * before);
            Assert.Equal(new[] { usual.Hash, grows.Hash }, TransactionData.BestPaidReadsFirst(new List<VfxTx> { grows, usual }).Select(t => t.Hash));
            Assert.Equal(Hashes(new[] { usual, grows }), Hashes(await Chosen(later)));
        }

        private static VfxTx Vault(string uid, string address, V by, int ago) => Signed(new VfxTx
        {
            ToAddress = by.Address, TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.VaultContractData(uid, by.Address, address), MD5List = "NA" } }),
        }, by, ago);

        /// <summary>
        /// A block takes one creation of a contract and one vault of a deposit address. Whichever order the pass meets them in, one that cannot
        /// go in beside those taken takes no place from another that can.
        /// </summary>
        [Theory]
        [InlineData("BAC")]
        [InlineData("BCA")]
        [InlineData("ABC")]
        [InlineData("ACB")]
        [InlineData("CAB")]
        [InlineData("CBA")]
        public async Task CreationsThatExcludeEachOther_LeaveNoPlaceOfTheBlockEmpty(string order)
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;
            string one = NewUid(), two = NewUid(), first = NewTaprootAddress(), second = NewTaprootAddress();
            // B shares its contract id with C, and its deposit address with A.
            VfxTx Of(char which, int ago) => which switch { 'A' => Vault(one, first, Casters[0], ago), 'B' => Vault(two, first, Casters[1], ago), _ => Vault(two, second, Casters[2], ago) };
            var made = order.Select((which, i) => (which, Tx: Of(which, 900 - 100 * i))).ToDictionary(x => x.which, x => x.Tx);
            foreach (var which in order) await Offer(made[which]);
            var chosen = await Chosen();
            // B alone fills both, A and C fill one each. All are still there for the next block, but none is taken and then dropped.
            var expected = chosen.Any(t => t.Hash == made['B'].Hash) ? new[] { made['B'] } : new[] { made['A'], made['C'] };
            Assert.Equal(Hashes(expected), Hashes(chosen));
            Assert.All(made.Values, tx => Assert.True(Pooled(tx)));
            var tip = Tip;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, chosen.ToArray())), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>A creation that replaces its sender's pooled one, for a higher fee, takes its place with its deposit address too; the replaced one's address is then free for another.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACreationThatReplacesAPooledOne_TakesItsPlace_AndFreesItsAddress(bool sameAddress)
        {
            var prior = Globals.TXHeightRule4;
            try
            {
                await Start();
                Globals.PathAuditRulesHeight = 1;
                Globals.TXHeightRule4 = Tip - 1;
                string one = NewTaprootAddress(), two = NewTaprootAddress();
                var first = Paying(0.001M, Vault(NewUid(), one, Casters[0], ago: 900), Casters[0]);
                var second = Paying(0.002M, Vault(NewUid(), sameAddress ? one : two, Casters[0], ago: 500), Casters[0]);
                var other = Paying(0.001M, Vault(NewUid(), one, Casters[1], ago: 100), Casters[1]);
                foreach (var tx in new[] { first, second, other }) { tx.TransactionRating = TransactionRating.A; TransactionData.GetPool().InsertSafe(tx); }
                Assert.Equal(Hashes(sameAddress ? new[] { second } : new[] { second, other }), Hashes(await Chosen()));
                Assert.True(Pooled(other));
            }
            finally { Globals.TXHeightRule4 = prior; }
        }

        /// <summary>A transaction whose reads were done and that the block's last checks then leave out is counted against its sender.</summary>
        [Fact]
        public async Task OneReadAndThenLeftOut_IsCountedAgainstItsSender()
        {
            await Start();
            Globals.PathAuditRulesHeight = 1;                                                                        // a block takes one vault of a deposit address
            var address = NewTaprootAddress();
            var vaults = Casters.Take(2).Select(by => { var uid = NewUid(); return (By: by, Tx: Signed(new VfxTx
            {
                ToAddress = by.Address, TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.VaultContractData(uid, by.Address, address), MD5List = "NA" } }),
            }, by)); }).ToList();
            foreach (var (_, tx) in vaults) await Offer(tx);
            var chosen = await Chosen();
            Assert.Single(chosen);
            foreach (var (by, tx) in vaults)
                Assert.Equal(chosen[0].Hash != tx.Hash, ContractAdmissionReads.UnitsOf(by.Address) > 0);
        }
    }
}
