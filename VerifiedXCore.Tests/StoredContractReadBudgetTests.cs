using System;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.StoredReadBudgetHeight every contract body read while a transaction is judged (admission, and a block
    /// being built or verified at its own height) runs within a ContractReadBudget of its own: the stored body a rewrite's
    /// royalty and evolving rules read, the one a sale completion reads, the one the vault checks read. A read a limit
    /// stops refuses the transaction, also where the reader caught the throw and answered for it, and no held failure or
    /// answer read without a budget stands in for the read. Below the height those reads run as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StoredContractReadBudgetTests : IDisposable
    {
        private const long Gate = 8_000_000;
        private const string Refused = "Contract code costs more to read than a contract may: ";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorGate = Globals.StoredReadBudgetHeight;
        private readonly long _priorReadLimits = Globals.ContractReadLimitsHeight;
        private readonly long _priorRunLimits = Globals.ContractRunLimitsHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _minter = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly long _now = TimeUtil.GetTime();

        public StoredContractReadBudgetTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"stored_read_budget_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.StoredReadBudgetHeight = Gate;
            // As on every network: the limits on carried bodies are in force before stored reads are budgeted.
            Globals.ContractReadLimitsHeight = Gate - 1_000;
            Globals.ContractRunLimitsHeight = Gate - 1_000;
            Globals.LastBlock = new Block { Height = Gate - 1 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _minter.Address, Balance = 1000M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            Globals.StoredReadBudgetHeight = _priorGate;
            Globals.ContractReadLimitsHeight = _priorReadLimits;
            Globals.ContractRunLimitsHeight = _priorRunLimits;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
        private static void TipBelowGate() => Globals.LastBlock = new Block { Height = Gate - 2 };
        private static void TipAtGate() => Globals.LastBlock = new Block { Height = Gate - 1 };

        // ── Bodies ──────────────────────────────────────────────────────────────────────────────────────────────

        private SmartContractFeatures Royalty() => new SmartContractFeatures
        {
            FeatureName = FeatureName.Royalty,
            FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = _minter.Address }),
        };

        private string EvolvingWithRoyalty(string uid, string description) => VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
        {
            Royalty(),
            new SmartContractFeatures
            {
                FeatureName = FeatureName.Evolving,
                FeatureFeatures = JArray.FromObject(new[]
                {
                    new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" },
                    new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" },
                }),
            },
        }, description: description);

        /// <summary>The node's own largest kind of contract: a royalty, 25 states that evolve at dates, 25 assets.</summary>
        private string LargestOwnContract(string uid, string description)
        {
            var evolve = Enumerable.Range(1, 25).Select(i => new EvolvingFeature
            {
                EvolutionState = i, Name = "state" + i, Description = "state " + i + " of a long evolving collectible",
                IsDynamic = true, EvolveDate = new DateTime(2025, 1, 1).AddDays(i),
                Properties = new Dictionary<string, string> { ["color"] = "blue" + i, ["power"] = (i * 10).ToString() },
                SmartContractAsset = new SmartContractAsset { Name = "asset" + i + ".png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
            }).ToList();
            var assets = Enumerable.Range(1, 25).Select(i => new MultiAssetFeature { AssetId = new Guid(i, 0, 0, new byte[8]), AssetAuthorName = "artist", FileName = "extra" + i + ".png", Location = "Asset Folder", Extension = ".png", FileSize = 2000 + i }).ToList();
            return VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
            {
                Royalty(),
                new SmartContractFeatures { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(evolve) },
                new SmartContractFeatures { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(assets) },
            }, name: "Largest", description: description);
        }

        private static long Ticks(long unixSeconds) => DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime.Ticks;

        /// <summary>
        /// A royalty contract whose feature list doubles itself <paramref name="doublings"/> times: one more run for each
        /// entry, each compiling every run before it again. With <paramref name="fromDate"/> it does so only once that date
        /// has passed (a short list until then, so it is read cheaply at its mint); without, always.
        /// </summary>
        private string Grown(string uid, int doublings, long? fromDate)
        {
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures> { Royalty() }, name: "Grown")).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var end = source.IndexOf('\n', at);
            var doubling = string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", doublings));
            var features = "var Features = \"1\"\n" + (fromDate is long date
                ? "if(dateProc(\"" + Ticks(date) + "\") == true)\n{\n" + doubling + "}\n"
                : doubling);
            return NEW29_ContractCodeTests.Body(source.Substring(0, at) + features + source.Substring(end + 1));
        }

        private string Stored(string body, string uid, string owner, bool listed = false)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = _minter.Address, OwnerAddress = owner,
                IsLocked = listed, NextOwner = listed ? _owner.Address : null, PurchaseAmount = listed ? 10M : null, Nonce = 0,
            });
            return uid;
        }

        // ── Transactions ────────────────────────────────────────────────────────────────────────────────────────

        private static Transaction Signed(Transaction tx, (PrivateKey Key, string Pub, string Address) by)
        {
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private Transaction Evolve(string uid, string body) => Signed(new Transaction
        {
            FromAddress = _minter.Address, ToAddress = _owner.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Evolve()", ContractUID = uid, Data = body, MD5List = "NA", ToAddress = _owner.Address } }),
        }, _minter);

        /// <summary>A completion shaped the way the wallet shapes a royalty-less one: one inner payment to the seller.</summary>
        private Transaction SaleComplete(string uid) => SaleCompleteFrom(uid, _owner);

        private Transaction SaleCompleteFrom(string uid, (PrivateKey Key, string Pub, string Address) buyer)
        {
            var inner = Signed(new Transaction
            {
                FromAddress = buyer.Address, ToAddress = _minter.Address, Amount = 10M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
                Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid, Royalty = false, TXNum = "1/1" }),
            }, buyer);
            return Signed(new Transaction
            {
                FromAddress = buyer.Address, ToAddress = _minter.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
                Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid, Royalty = false, Transactions = new List<Transaction> { inner }, KeySign = Guid.NewGuid().ToString("N") }),
            }, buyer);
        }

        private Transaction Burn(string uid) => Signed(new Transaction
        {
            FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_BURN,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Burn()", ContractUID = uid } }),
        }, _owner);

        private Task<(bool, string)> Admit(Transaction tx) => TransactionValidatorService.VerifyTX(tx);
        private Task<(bool, string)> InBlock(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: _now);

        // ── A stored body that grew after its mint ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnEvolveOnAStoredBodyWhoseFeatureListGrew_IsRefusedFromTheGate_AtAdmissionAndInABlock()
        {
            var uid = NewUid();
            // Cheap to read at its mint, a long feature list once its date has passed.
            Assert.Single(SmartContractMain.GenerateSmartContractInMemory(Grown(uid, 8, fromDate: _now + 3600)).Features);
            var grown = Grown(uid, 8, fromDate: _now - 3600);
            Stored(grown, uid, _owner.Address);
            using (ContractReadScope.Suspend()) Assert.Equal(256, SmartContractMain.GenerateSmartContractInMemory(grown).Features.Count); // each run alone within its limits
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(grown)); // so no vault check runs it first: the royalty rule does

            var evolve = Evolve(uid, EvolvingWithRoyalty(uid, "evolved"));

            TipAtGate();
            var (ok, why) = await Admit(evolve);
            Assert.False(ok);
            Assert.StartsWith(Refused + "Reading the code ", why);
            var (okBlock, whyBlock) = await InBlock(evolve, Gate);
            Assert.False(okBlock);
            Assert.StartsWith(Refused, whyBlock);
            var (okAbove, whyAbove) = await InBlock(evolve, Gate + 10);
            Assert.False(okAbove);
            Assert.StartsWith(Refused, whyAbove);

            // Below the gate the whole list is read, as before, and the transaction is judged on what it says.
            TipBelowGate();
            var (_, whyBelow) = await Admit(evolve);
            Assert.DoesNotContain("costs more to read", whyBelow);
            var (_, whyBlockBelow) = await InBlock(evolve, Gate - 1);
            Assert.DoesNotContain("costs more to read", whyBlockBelow);
        }

        [Fact]
        public async Task ASaleOfAStoredBodyWhoseFeatureListGrew_IsRefusedFromTheGate_NotBelow()
        {
            var uid = NewUid();
            Stored(Grown(uid, 8, fromDate: _now - 3600), uid, _minter.Address, listed: true);
            var sale = SaleComplete(uid);

            TipAtGate();
            var (ok, why) = await Admit(sale);
            Assert.False(ok);
            Assert.StartsWith(Refused, why);
            var (okBlock, whyBlock) = await InBlock(sale, Gate);
            Assert.False(okBlock);
            Assert.StartsWith(Refused, whyBlock);

            TipBelowGate();
            var (_, whyBelow) = await Admit(sale);
            Assert.DoesNotContain("costs more to read", whyBelow);
            var (_, whyBlockBelow) = await InBlock(sale, Gate - 1);
            Assert.DoesNotContain("costs more to read", whyBlockBelow);
        }

        // ── Stored-body reads count toward the block (StoredBodyReadCountHeight) ───────────────────────────────

        /// <summary>The units a block's loop sums for <paramref name="tx"/> judged at <paramref name="height"/> (both loops open a ContractReadWork).</summary>
        private async Task<long> BlockUnits(Transaction tx, long height)
        {
            using var block = VerifiedXCore.Trillium.ContractReadWork.Begin();
            await InBlock(tx, height);
            return block.Units;
        }

        /// <summary>
        /// From StoredBodyReadCountHeight the stored body a sale completion reads counts toward the block's read work, as a
        /// carried body's does: each read was bounded, but nothing bounded a block of them. Not below the height. The
        /// producer counts the same units for it, so what it takes a block can hold.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ASaleCompletionsStoredRead_CountsTowardTheBlock_AsTheProducerCountsIt()
        {
            var prior = Globals.StoredBodyReadCountHeight;
            try
            {
                var uid = NewUid();
                Stored(EvolvingWithRoyalty(uid, "for sale"), uid, _minter.Address, listed: true);
                var sale = SaleComplete(uid);
                TipAtGate();

                Globals.StoredBodyReadCountHeight = Gate + 1;
                Assert.Equal(0, await BlockUnits(sale, Gate));                                 // below the height: not counted

                Globals.StoredBodyReadCountHeight = Gate;
                var counted = await BlockUnits(sale, Gate);
                Assert.True(counted > 0);
                Assert.Equal(counted, await BlockUnits(sale, Gate));                           // the same every time it is judged
                Assert.Equal(counted, LedgerIntegrityRules.StoredReadUnitsAsJudged(sale, Gate)); // and as the producer counts it
            }
            finally { Globals.StoredBodyReadCountHeight = prior; }
        }

        /// <summary>
        /// From StoredBodyReadCountHeight the stored code the V1 check reads (VbtcV1Frozen, for any transaction naming a stored
        /// contract, here a burn) counts toward the block's read work: the same for a fresh read and for the answer kept, and as
        /// the producer counts it, which takes such a transaction as one that may read contract code. Not below the height.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheV1ChecksStoredRead_CountsTowardTheBlock_AsTheProducerCountsIt()
        {
            var prior = (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight);
            try
            {
                var uid = NewUid();
                Stored(VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures> { Royalty() }, name: "Plain"), uid, _owner.Address);
                var burn = Burn(uid);
                TipAtGate();
                Globals.VbtcV1RetirementHeight = 1;

                Globals.StoredBodyReadCountHeight = Gate;
                var counted = await BlockUnits(burn, Gate);                                   // a fresh read
                Assert.True(counted > 0);
                Assert.Equal(counted, await BlockUnits(burn, Gate));                           // the answer kept: the same units
                Assert.Equal(counted, LedgerIntegrityRules.StoredReadUnitsAsJudged(burn, Gate)); // and as the producer counts it
                Assert.True(LedgerIntegrityRules.MayReadContractCode(burn, Gate));

                Globals.StoredBodyReadCountHeight = Gate + 1;                                  // below the height: not counted
                Assert.Equal(0, await BlockUnits(burn, Gate));
                Assert.False(LedgerIntegrityRules.MayReadContractCode(burn, Gate));
            }
            finally { (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight) = prior; }
        }

        /// <summary>A timeless body whose features are built up by doubling and then end in one that is not a number: its read works, then fails.</summary>
        private string FailingAfterWork(string uid, int doublings)
        {
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures> { Royalty() }, name: "Failing")).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var end = source.IndexOf('\n', at);
            var features = "var Features = \"1\"\n" + string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", doublings)) + "Features = Features + \":x\"\n";
            return NEW29_ContractCodeTests.Body(source.Substring(0, at) + features + source.Substring(end + 1));
        }

        /// <summary>
        /// A stored body can read for a long while and then fail (a feature that is not a number). From StoredBodyReadCountHeight
        /// the work such a failed read spent counts toward the block as a finished read's: for the V1 check (a burn naming the
        /// contract) and for the rewrite rules' read (an evolve of it), each time it is judged, and as the producer counts it.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AFailedStoredRead_CountsTheWorkItSpent()
        {
            var prior = (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight);
            try
            {
                var uid = NewUid();
                Stored(FailingAfterWork(uid, 4), uid, _owner.Address);                         // within the read's limits: it fails on the feature
                TipAtGate();
                Globals.VbtcV1RetirementHeight = 1;
                Globals.StoredBodyReadCountHeight = Gate;
                foreach (var tx in new[] { Burn(uid), Evolve(uid, FailingAfterWork(uid, 1)) })
                {
                    var counted = await BlockUnits(tx, Gate);
                    Assert.Equal(counted, await BlockUnits(tx, Gate));                           // read again, counted again
                    Globals.StoredBodyReadCountHeight = Gate + 1;                                // what the block counts without stored reads (a carried body's)
                    var carriedOnly = await BlockUnits(tx, Gate);
                    Globals.StoredBodyReadCountHeight = Gate;
                    Assert.True(counted > carriedOnly, "the failed read's work was not counted");
                    if (tx.TransactionType == TransactionType.NFT_TX && tx.Data!.Contains("Evolve()"))
                        Assert.False((await InBlock(tx, Gate)).Item1);                          // an unreadable stored body refuses the rewrite: in no block
                    else
                        Assert.Equal(counted - carriedOnly, LedgerIntegrityRules.StoredReadUnitsAsJudged(tx, Gate));   // a burn stays valid: as the producer counts it
                }
            }
            finally { (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight) = prior; }
        }

        /// <summary>
        /// From StoredReadOncePerBlockHeight a stored body is read once in a block, whichever transactions and contracts name it:
        /// a later V1 check there takes the first read's answer, a failed read's too. A block of transactions naming a body that
        /// reads for a while and then fails runs that read once and counts it once. Below the height it counts for each.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStoredBodyNamedAcrossABlock_IsReadOnce_AFailedReadToo_FromTheHeight(bool rule)
        {
            var prior = (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight, Globals.StoredReadOncePerBlockHeight);
            try
            {
                var uid = NewUid();
                var other = NewUid();
                var body = FailingAfterWork(uid, 4);
                Stored(body, uid, _owner.Address);
                Stored(body, other, _owner.Address);                                            // another contract with the same code
                TipAtGate();
                Globals.VbtcV1RetirementHeight = 1;
                Globals.StoredBodyReadCountHeight = Gate;
                Globals.StoredReadOncePerBlockHeight = rule ? Gate : long.MaxValue;
                var one = await BlockUnits(Burn(uid), Gate);                                   // one read, outside a block's scope
                Assert.True(one > 0);

                var runs = 0;
                SmartContractMain.DecompileForTests = text => { if (text == body) Interlocked.Increment(ref runs); };
                async Task<(int Runs, long Units)> Block(params Transaction[] txs)
                {
                    runs = 0;
                    using var block = ContractReadWork.BeginBlock();
                    foreach (var tx in txs) await InBlock(tx, Gate);
                    return (runs, block.Units);
                }
                var single = await Block(Burn(uid));                                           // every check's read of the body, once
                Assert.Equal(one, single.Units);
                var three = await Block(Burn(uid), Burn(other), Burn(uid));
                Assert.Equal(single.Runs, three.Runs);                                          // it failed for each: no check runs it again
                Assert.Equal(rule ? one : 3 * one, three.Units);
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight, Globals.StoredReadOncePerBlockHeight) = prior;
            }
        }

        /// <summary>
        /// The producer sizes a sale completion's stored read from the sold contract's header, which carries its code, and not
        /// from its full state, which builds every ledger row the contract has (a vault's whole ledger). The units are the
        /// ones the block counts.
        /// </summary>
        [Fact]
        public async Task TheProducersSizingOfASaleCompletion_ReadsTheSoldContractsHeader_AndCountsWhatTheBlockCounts()
        {
            var prior = Globals.StoredBodyReadCountHeight;
            var priorHook = SmartContractStateTrei.HeaderReadForTests;
            try
            {
                var uid = NewUid();
                Stored(EvolvingWithRoyalty(uid, "for sale"), uid, _minter.Address, listed: true);
                var sale = SaleComplete(uid);
                TipAtGate();
                Globals.StoredBodyReadCountHeight = Gate;
                var counted = await BlockUnits(sale, Gate);

                var headerReads = new List<string>();
                SmartContractStateTrei.HeaderReadForTests = headerReads.Add;
                Assert.Equal(counted, LedgerIntegrityRules.StoredReadUnitsAsJudged(sale, Gate));
                Assert.Contains(uid, headerReads);
            }
            finally
            {
                SmartContractStateTrei.HeaderReadForTests = priorHook;
                Globals.StoredBodyReadCountHeight = prior;
            }
        }

        /// <summary>
        /// The rewrite rules read a stored body's features and keep what they read by the body's digest: from the height the
        /// read's units count toward the block whether this node read the body or answered from what it kept, so a node
        /// that read it before sums the block as one that never did. The producer counts the same.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ARewritesStoredFeatureRead_CountsTheSame_WhetherReadOrKept()
        {
            var prior = Globals.StoredBodyReadCountHeight;
            try
            {
                var uid = NewUid();
                Stored(EvolvingWithRoyalty(uid, "first"), uid, _owner.Address);
                var evolve = Evolve(uid, EvolvingWithRoyalty(uid, "evolved"));
                TipAtGate();

                Globals.StoredBodyReadCountHeight = Gate + 1;
                LedgerIntegrityRules.ForgetStoredFeatureReads();
                var carriedOnly = await BlockUnits(evolve, Gate);

                Globals.StoredBodyReadCountHeight = Gate;
                LedgerIntegrityRules.ForgetStoredFeatureReads();
                var read = await BlockUnits(evolve, Gate);                                     // the stored body read
                var kept = await BlockUnits(evolve, Gate);                                     // answered from what was kept
                Assert.True(read > carriedOnly);
                Assert.Equal(read, kept);

                LedgerIntegrityRules.ForgetStoredFeatureReads();
                Assert.Equal(read - carriedOnly, LedgerIntegrityRules.StoredReadUnitsAsJudged(evolve, Gate));
            }
            finally { Globals.StoredBodyReadCountHeight = prior; }
        }

        /// <summary>
        /// A block whose carried bodies fit the cap but whose stored reads take it past is refused from the height, whether
        /// this node had kept the stored bodies' features (warm) or reads them now (cold); the producer takes only what fits,
        /// and the set it takes is within the cap.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_StoredReadsPastTheBlockCap_RefuseTheBlock_AndTheProducerTakesWhatFits()
        {
            var prior = (Globals.StoredBodyReadCountHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork);
            try
            {
                Globals.ContractBlockReadBudgetHeight = Gate;
                TipAtGate();
                var uids = Enumerable.Range(0, 2).Select(_ => NewUid()).ToList();
                foreach (var uid in uids) Stored(EvolvingWithRoyalty(uid, "first"), uid, _owner.Address);
                var evolves = uids.Select(uid => Evolve(uid, EvolvingWithRoyalty(uid, "evolved"))).ToList();

                async Task<long> BlockOf(IEnumerable<Transaction> txs)
                {
                    using var block = VerifiedXCore.Trillium.ContractReadWork.Begin();
                    foreach (var tx in txs) await InBlock(tx, Gate);
                    return block.Units;
                }

                Globals.StoredBodyReadCountHeight = Gate + 1;
                var carried = await BlockOf(evolves);                                        // the carried bodies alone
                Globals.StoredBodyReadCountHeight = Gate;
                foreach (var warm in new[] { false, true })
                {
                    if (!warm) LedgerIntegrityRules.ForgetStoredFeatureReads();
                    var total = await BlockOf(evolves);
                    Assert.True(total > carried);
                    Globals.MaxBlockContractReadWork = (carried + total) / 2;                // the carried fit, the stored reads take it past
                    Assert.Null(LedgerIntegrityRules.CarriedReadOverBlockBudget(carried, Gate));
                    Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, LedgerIntegrityRules.CarriedReadOverBlockBudget(total, Gate));

                    if (!warm) LedgerIntegrityRules.ForgetStoredFeatureReads();
                    var taken = LedgerIntegrityRules.WithinContractReadBudget(evolves, Gate);
                    Assert.Single(taken);
                    Assert.Null(LedgerIntegrityRules.CarriedReadOverBlockBudget(await BlockOf(taken), Gate));
                    Globals.MaxBlockContractReadWork = prior.MaxBlockContractReadWork;
                }
            }
            finally { (Globals.StoredBodyReadCountHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork) = prior; }
        }

        /// <summary>
        /// A completion is read against the stored body only once the sale is shown to be its sender's: one from anyone but
        /// the buyer the listing names is refused on the listing alone, at admission and in a block, and the body is never
        /// run for it. The buyer's own completion still reads it (and is refused here for what the body costs).
        /// </summary>
        [Fact]
        public async Task ACompletionFromAnyoneButTheListedBuyer_IsRefusedBeforeTheStoredBodyIsRead()
        {
            var uid = NewUid();
            var body = Grown(uid, 8, fromDate: _now - 3600);
            Stored(body, uid, _minter.Address, listed: true); // listed for _owner
            var stranger = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = stranger.Address, Balance = 1000M, Nonce = 0 });
            var reads = 0;
            SmartContractMain.DecompileForTests = text => { if (text == body) Interlocked.Increment(ref reads); };
            try
            {
                TipAtGate();
                var (ok, why) = await Admit(SaleCompleteFrom(uid, stranger));
                Assert.False(ok);
                Assert.Contains("not locked for you", why);
                var (okBlock, whyBlock) = await InBlock(SaleCompleteFrom(uid, stranger), Gate);
                Assert.False(okBlock);
                Assert.Contains("not locked for you", whyBlock);
                Assert.Equal(0, reads);

                var (okBuyer, whyBuyer) = await Admit(SaleComplete(uid));
                Assert.False(okBuyer);
                Assert.StartsWith(Refused, whyBuyer);
                Assert.True(reads > 0);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>
        /// The vault check reads a timeless stored body and answers "not a vault" for one it cannot read. Within the
        /// budget a read it stops refuses the transaction every time: the check neither holds the failure as its answer
        /// after a few tries nor takes the answer it cached when it read the body below the gate without a budget.
        /// </summary>
        [Fact]
        public async Task AReadTheVaultCheckCatches_StillRefuses_EveryTime_WhateverThisNodeReadBefore()
        {
            var uid = NewUid();
            var body = Grown(uid, 8, fromDate: null);
            Assert.True(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            Stored(body, uid, _owner.Address);
            var burn = Burn(uid);

            TipBelowGate();
            var (_, whyBelow) = await Admit(burn); // read in full, and its answer cached
            Assert.DoesNotContain("costs more to read", whyBelow);
            Assert.False(Bitcoin.Services.VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid)));

            TipAtGate();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var (ok, why) = await Admit(burn);
                Assert.False(ok, $"attempt {attempt}");
                Assert.StartsWith(Refused, why);
                var (okBlock, whyBlock) = await InBlock(burn, Gate);
                Assert.False(okBlock, $"attempt {attempt} in a block");
                Assert.StartsWith(Refused, whyBlock);
            }
        }

        /// <summary>
        /// The work each call makes the evaluator lay out (here a function with two thousand branches after its return,
        /// called a hundred times on every read of the contract's id) is counted for every run of a stored read too.
        /// </summary>
        [Fact]
        public async Task CallWorkIsCountedOnEveryRunOfAStoredRead()
        {
            var uid = NewUid();
            var fat = "function Fat() {\n return\n" + string.Concat(Enumerable.Range(0, 2_000).Select(i => " if 1 == " + i + " { print(\"" + i + "\") }\n")) + "}\n"
                + "function Ten() {\n" + string.Concat(Enumerable.Repeat(" Fat()\n", 10)) + "}\n"
                + "function Hundred() {\n" + string.Concat(Enumerable.Repeat(" Ten()\n", 10)) + "}\n";
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, _minter.Address, null, name: "Busy")).Replace("\r\n", "\n");
            Assert.Contains("   return SmartContractUID\n", source);
            var body = NEW29_ContractCodeTests.Body(source.Replace("   return SmartContractUID\n", "   Hundred()\n   return SmartContractUID\n") + "\n" + fat);
            var perRun = LedgerIntegrityRules.ContractCallWork(LedgerIntegrityRules.ParseContractBody(NEW29_ContractCodeTests.Source(body)).Root).Work;
            Assert.True(perRun < LedgerIntegrityRules.MaxContractCallWork, $"per run {perRun}"); // within one run's call limit ...
            Assert.True(perRun * 14 > ContractReadBudget.MaxCallWork, $"per run {perRun}");    // ... over the read's in the runs a read makes
            Assert.True(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            using (ContractReadScope.Suspend()) Assert.Equal(uid, SmartContractMain.GenerateSmartContractInMemory(body).SmartContractUID); // each run alone within the run limits
            Stored(body, uid, _owner.Address);
            var burn = Burn(uid);

            TipAtGate();
            var (ok, why) = await Admit(burn);
            Assert.False(ok);
            Assert.StartsWith(Refused, why);
            (ok, why) = await InBlock(burn, Gate);
            Assert.False(ok);
            Assert.Equal(Refused + $"Reading the code lays out more than {ContractReadBudget.MaxCallWork} units of called code.", why);

            TipBelowGate();
            var (_, whyBelow) = await Admit(burn);
            Assert.DoesNotContain("costs more to read", whyBelow);
        }

        /// <summary>
        /// An evolving royalty contract that names <paramref name="dates"/> past dates (in a function it never calls) and
        /// lists its royalty <paramref name="royalties"/> more times: in a block every run compiles the clock function
        /// written in front of it, with a branch for each date, again.
        /// </summary>
        private string Dated(string uid, int royalties, int dates, string description)
        {
            var source = NEW29_ContractCodeTests.Source(EvolvingWithRoyalty(uid, description)).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = \"", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var end = source.IndexOf('\n', at);
            var listed = source.Substring(at + "let Features = \"".Length, end - at - "let Features = \"".Length - 1);
            source = source.Substring(0, at) + "let Features = \"" + string.Concat(Enumerable.Repeat("1:", royalties)) + listed + "\"\n" + source.Substring(end + 1);
            var clock = "function Clock() : bool {\n var r = false\n"
                + string.Concat(Enumerable.Range(0, dates).Select(i => " r = dateProc(\"" + Ticks(_now - 86_400 - i * 60) + "\")\n")) + " return r\n}\n";
            return NEW29_ContractCodeTests.Body(source + "\n" + clock);
        }

        /// <summary>
        /// Admission reads a stored body that reads the clock as the next block will compile it, with the clock function
        /// in front of it: a contract near the compile limit gets the same verdict at admission and in a block. (Read
        /// without the clock function, as admission used to count it, both contracts compile within the limit.)
        /// </summary>
        [Theory]
        [InlineData(30, true)]
        [InlineData(40, false)]
        public async Task AStoredBodyThatReadsTheClock_GetsTheSameVerdictAtAdmissionAndInABlock(int dates, bool fits)
        {
            var uid = NewUid();
            var stored = Dated(uid, 160, dates, "first");
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(stored));
            using (var raw = ContractReadBudget.Begin())
            {
                SmartContractMain.GenerateSmartContractInMemory(stored);
                Assert.True(raw.Spent.CompileWork < ContractReadBudget.MaxCompileWork, $"compiled {raw.Spent.CompileWork}");
            }
            Stored(stored, uid, _owner.Address);
            // The evolution carries a light body (the same royalty, still evolving): only the stored read is near the limit.
            var evolve = Evolve(uid, EvolvingWithRoyalty(uid, "second"));

            TipAtGate();
            var (ok, why) = await Admit(evolve);
            var (okBlock, whyBlock) = await InBlock(evolve, Gate);
            Assert.Equal(fits, ok);
            Assert.Equal(fits, okBlock);
            if (!fits)
            {
                Assert.Equal(why, whyBlock);
                Assert.EndsWith($"compiles more than {ContractReadBudget.MaxCompileWork} units.", why);
            }
        }

        // ── Honest contracts ────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnHonestEvolveOfAnEvolvingRoyaltyContract_IsAcceptedFromTheGate()
        {
            var uid = NewUid();
            Stored(EvolvingWithRoyalty(uid, "first"), uid, _owner.Address);
            var evolve = Evolve(uid, EvolvingWithRoyalty(uid, "second"));

            TipAtGate();
            var (ok, why) = await Admit(evolve);
            Assert.True(ok, why);
            var (okBlock, whyBlock) = await InBlock(evolve, Gate);
            Assert.True(okBlock, whyBlock);
        }

        [Fact]
        public async Task AnEvolveOfTheNodesLargestKindOfContract_IsReadWithinTheBudget()
        {
            var uid = NewUid();
            Stored(LargestOwnContract(uid, new string('d', 500)), uid, _owner.Address);
            var evolve = Evolve(uid, LargestOwnContract(uid, new string('e', 500)));

            TipAtGate();
            var (ok, why) = await Admit(evolve);
            Assert.True(ok, why);
            var (okBlock, whyBlock) = await InBlock(evolve, Gate);
            Assert.True(okBlock, whyBlock);
        }

        [Fact]
        public async Task AnHonestSale_IsAcceptedFromTheGate()
        {
            var uid = Stored(VbtcTestContracts.PlainNftContractData, NewUid(), _minter.Address, listed: true);
            var sale = SaleComplete(uid);

            TipAtGate();
            var (ok, why) = await Admit(sale);
            Assert.True(ok, why);
            var (okBlock, whyBlock) = await InBlock(sale, Gate);
            Assert.True(okBlock, whyBlock);
        }

        /// <summary>
        /// A read this node makes for itself, outside any judgment, has a budget too, alone: one that is stopped stops no other. Only
        /// where a block is judged or applied does a read run without one (ContractReadScope.Suspend).
        /// </summary>
        [Fact]
        public void OutsideAJudgment_EachReadHasABudgetOfItsOwn_AndAStopRefusesNoOther()
        {
            Assert.False(ContractReadScope.IsOpen);
            var grown = Grown(NewUid(), 8, fromDate: null);
            using (ContractReadScope.Suspend()) Assert.Equal(256, SmartContractMain.GenerateSmartContractInMemory(grown).Features.Count);
            Assert.StartsWith("Reading the code ", Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(grown)).Message);
            var plain = VbtcTestContracts.PlainNftContractData;
            Assert.NotNull(SmartContractMain.GenerateSmartContractInMemory(plain));
            using (var scope = ContractReadScope.Begin(Gate))
            {
                Assert.NotNull(SmartContractMain.GenerateSmartContractInMemory(plain)); // a light read fits its budget
                Assert.Null(scope.Stopped);
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(grown));
                Assert.StartsWith("Reading the code ", scope.Stopped);
                // The transaction is refused now: no later read of its judgment runs, light or not.
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(plain));
            }
            using (ContractReadScope.Begin(Gate))
            {
                // A budget already counting the read (the carried-body rules') is the one it counts against.
                using var outer = ContractReadBudget.Begin();
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(grown));
            }
            Assert.False(ContractReadScope.IsOpen);
        }

        /// <summary>
        /// Work an API request starts (a validator's block loop begun from a request, say) keeps a copy of the request's flow.
        /// Once the request's scope is disposed that work reads as if it had been started outside it, even when a read
        /// within the request was stopped; before, it read within the request's budget for good, and every read after a stop
        /// failed. While the scope is open, the work still counts against it.
        /// </summary>
        [Fact]
        public async Task WorkStartedWithinARequest_ReadsOutsideItsScope_OnceTheRequestEnds()
        {
            var grown = Grown(NewUid(), 8, fromDate: null);
            var requestEnded = new TaskCompletionSource();
            var looked = new TaskCompletionSource();
            var plain = VbtcTestContracts.PlainNftContractData;
            Task<(bool OpenDuring, bool OpenAfter, bool Read, int Features)> work;
            using (var request = ContractReadScope.Begin(Gate))
            {
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(grown));
                Assert.NotNull(request.Stopped);
                work = Task.Run(async () =>
                {
                    var openDuring = ContractReadScope.IsOpen;
                    looked.SetResult();
                    await requestEnded.Task;
                    var (openAfter, read) = (ContractReadScope.IsOpen, SmartContractMain.GenerateSmartContractInMemory(plain) != null);
                    using (ContractReadScope.Suspend()) // as the block loop's own judging and applying do
                        return (openDuring, openAfter, read, SmartContractMain.GenerateSmartContractInMemory(grown).Features.Count);
                });
                await looked.Task;                                                         // the work has looked while the request runs
            }
            requestEnded.SetResult();
            var (openDuring, openAfter, read, features) = await work;
            Assert.True(openDuring);
            Assert.True(read);
            Assert.False(openAfter);
            Assert.Equal(256, features);

            // A read budget begun inside a judgment and closed is not counted against either.
            Task<bool> later;
            var budgetClosed = new TaskCompletionSource();
            using (ContractReadBudget.Begin())
                later = Task.Run(async () => { await budgetClosed.Task; return ContractReadBudget.Active == null; });
            budgetClosed.SetResult();
            Assert.True(await later);
        }

        /// <summary>
        /// Block validation and apply read with no budget of a request the work may have been started from: within them the
        /// flow's scope is suspended (each transaction's judgment opens its own), so a stopped request scope stops nothing.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void BlockValidationAndApply_SuspendTheFlowsReadScope_AtTheirEntry()
        {
            var grown = Grown(NewUid(), 8, fromDate: null);
            using (var request = ContractReadScope.Begin(Gate))
            {
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(grown));
                using (ContractReadScope.Suspend())
                {
                    Assert.False(ContractReadScope.IsOpen);
                    Assert.Equal(256, SmartContractMain.GenerateSmartContractInMemory(grown).Features.Count);
                }
                Assert.True(ContractReadScope.IsOpen);
            }

            static string Body(string file, string signature)
            {
                var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", file));
                var at = source.IndexOf(signature, StringComparison.Ordinal);
                Assert.True(at >= 0, $"{signature} not found in {file}");
                return source.Substring(at, Math.Min(900, source.Length - at));
            }
            foreach (var (file, signature) in new[]
                     {
                         (Path.Combine("Data", "StateData.cs"), "public static async Task<bool> UpdateTreis(Block block)"),
                         (Path.Combine("Services", "BlockValidatorService.cs"), "public static async Task<bool> ValidateBlock(Block block,"),
                         (Path.Combine("Services", "BlockValidatorService.cs"), "public static async Task<bool> ValidateBlockForTask(Block block,"),
                     })
                Assert.Contains("ContractReadScope.Suspend()", Body(file, signature));
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));
    }
}
