using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The contract code a node reads for a transaction offered to it alone: a call the dispatch refuses for its sender reads
    /// none, a body whose read fails is not read again for each call that names it, and what is read for transactions that
    /// do not reach the pool is held to an allowance for each sender and to a few reads at a time. Driven through
    /// TransactionValidatorService.VerifyTX as the peer and API routes call it, then the pool's own insert.
    /// </summary>
    public class ContractAdmissionReadsTests : MembershipChainTestBase
    {
        private readonly (long, long, long, long, long, long, long, long, long, long, long) _prior =
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight);
        private readonly (int, long, long, int) _limits = (ContractAdmissionReads.PlaceWaitMs, ContractAdmissionReads.MostUnitsPerSender, Globals.VbtcVaultTxSizeHeight, ContractAdmissionReads.MostWaiting);
        private readonly (long, long, long) _vaultHeights = (Globals.V2TransferMultiHeight, Globals.PathAuditRulesHeight, ContractAdmissionReads.MostUnitsPerTurn);

        public ContractAdmissionReadsTests()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractBlockReadBudgetHeight = Globals.ContractReadLimitsHeight = 1;
            Globals.ContractRunLimitsHeight = Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = 1;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            ContractAdmissionReads.Forget();
        }

        public override void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            (ContractAdmissionReads.PlaceWaitMs, ContractAdmissionReads.MostUnitsPerSender, Globals.VbtcVaultTxSizeHeight, ContractAdmissionReads.MostWaiting) = _limits;
            (Globals.V2TransferMultiHeight, Globals.PathAuditRulesHeight, ContractAdmissionReads.MostUnitsPerTurn) = _vaultHeights;
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight,
             Globals.ContractRunLimitsHeight, Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight) = _prior;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            ContractAdmissionReads.Forget();
            base.Dispose();
        }

        private static int _uids;
        private static string NewUid() => $"ad{Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";

        private static string Pack(string source)
        {
            using var packed = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.SmallestSize))
                gzip.Write(System.Text.Encoding.Unicode.GetBytes(source));
            return Convert.ToBase64String(packed.ToArray());
        }

        private static string Plain(string uid, V minter, string description = "test fixture") => VbtcTestContracts.BuildContractData(uid, minter.Address, null, description: description);
        private static string Padded(string body, int lineBreaks) => Pack(NEW29_ContractCodeTests.Source(body) + new string('\n', lineBreaks));

        /// <summary>A body that parses and runs, and whose feature list is not a number, so every read of it fails at its end.</summary>
        private static string FailingBody(string uid, V owner, int lineBreaks = 100_000)
        {
            var source = NEW29_ContractCodeTests.Source(Plain(uid, owner));
            var failing = Regex.Replace(source, @"(function GetNFTFeatures\(\) : string\s*\{\s*return )Features", "$1\"none\"");
            Assert.NotEqual(source, failing);
            return Pack(failing + new string('\n', lineBreaks));
        }

        private static string ClockBody(string uid, V owner, int lineBreaks) =>
            Padded(NEW29_ContractCodeTests.WithCode(Plain(uid, owner), "var passed = dateProc(\"5\")"), lineBreaks);

        private static string WithRoyalty(string uid, V owner, string description) => VbtcTestContracts.BuildContractData(uid, owner.Address, new List<SmartContractFeatures>
        {
            new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = owner.Address }) }
        }, description: description);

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

        private static VfxTx Call(string function, TransactionType type, string uid, string? body, V by, string to, string mark = "") => Signed(new VfxTx
        {
            ToAddress = to, TransactionType = type,
            Data = body == null
                ? JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, ToAddress = to, Mark = mark } })
                : JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA", ToAddress = to, Mark = mark } }),
        }, by);

        private static string Stored(string uid, string body, V owner, bool token = false)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address, IsToken = token ? true : null });
            return uid;
        }

        /// <summary>How often each body is read (run) until disposed.</summary>
        private static System.Collections.Concurrent.ConcurrentDictionary<string, int> CountReads(int eachTakesMs = 0)
        {
            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            SmartContractMain.DecompileForTests = body => { reads.AddOrUpdate(body, 1, (_, n) => n + 1); if (eachTakesMs > 0) Thread.Sleep(eachTakesMs); };
            return reads;
        }

        /// <summary>A Burn() the dispatch refuses for its sender reads no code: not the stranger's, a reserve account's, nor one of a locked contract.</summary>
        [Fact]
        public async Task ABurnItsSenderMayNotMake_IsRefusedInTheSameWords_BeforeAnyCodeIsRead()
        {
            await Start();
            V owner = Casters[0], stranger = Casters[1];
            var uid = NewUid();
            var body = FailingBody(uid, owner);
            Stored(uid, body, owner);
            var reads = CountReads();
            for (var i = 0; i < 5; i++)
            {
                var burn = Call("Burn()", TransactionType.NFT_BURN, uid, null, stranger, stranger.Address, $"{i}");
                Assert.Equal((false, "You are attempting to burn a Smart contract you don't own."), await TransactionValidatorService.VerifyTX(burn));
                Assert.Equal((false, "You are attempting to burn a Smart contract you don't own."),
                    await TransactionValidatorService.VerifyTX(burn, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime()));
            }
            var locked = SmartContractStateTrei.GetSmartContractState(uid)!;
            locked.IsLocked = true;
            SmartContractStateTrei.UpdateSmartContract(locked);
            Assert.Equal((false, "You are attempting to burn a Smart contract that is locked."),
                await TransactionValidatorService.VerifyTX(Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address)));
            Assert.Empty(reads);
            Assert.Equal(0, ContractAdmissionReads.UnitsOf(stranger.Address));

            locked.IsLocked = false;
            SmartContractStateTrei.UpdateSmartContract(locked);
            Assert.True((await TransactionValidatorService.VerifyTX(Call("Burn()", TransactionType.NFT_BURN, uid, null, owner, owner.Address))).Item1);
        }

        /// <summary>
        /// Code is judged without an object for each of its lines, and code of too many tokens is told without one for each of those: what
        /// that takes in memory does not grow with them.
        /// </summary>
        [Theory]
        [InlineData("\n", "Smart contract body UID does not match")]
        [InlineData(" a", "Contract code is too large: more than 65536 tokens.")]
        public async Task AMintOfAMillionLineBreaksOrTokens_IsJudgedInLittleMemory(string unit, string refusal)
        {
            await Start();
            var minter = Casters[0];
            VfxTx Of(string more) => Mint(NewUid(), Pack(NEW29_ContractCodeTests.Source(Plain(NewUid(), minter)) + more), minter);
            async Task<long> Allocated(VfxTx tx, string said)
            {
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                Assert.False(ok);
                Assert.StartsWith(said, why);
                return allocated;
            }
            await Allocated(Of(""), "Smart contract body UID does not match"); // compiled before it is measured
            var characters = 1_000_000L;
            var plain = await Allocated(Of(new string(' ', (int)characters)), "Smart contract body UID does not match");
            var many = await Allocated(Of(string.Concat(Enumerable.Repeat(unit, (int)characters / unit.Length))), refusal);
            Assert.True(many < plain + 12 * characters, $"{many} bytes, {plain} for as many spaces");
        }

        /// <summary>A stored body whose read fails is read twice and then not again for a while, by every rule and for every call that names it; a block reads it for itself.</summary>
        [Fact]
        public async Task AStoredBodyWhoseReadFails_IsNotReadAgainForEachRefusedCall()
        {
            await Start();
            var owner = Casters[0];
            string token = NewUid(), plain = NewUid(), broken = NewUid();
            var (tokenBody, plainBody) = (FailingBody(token, owner), FailingBody(plain, owner));
            var brokenBody = Pack("let broken = = (\n" + new string('\n', 100_000));
            Stored(token, tokenBody, owner, token: true);
            Stored(plain, plainBody, owner);
            Stored(broken, brokenBody, owner);
            var height = Tip + 1;
            var now = TimeUtil.GetTime();
            var burn = Call("Burn()", TransactionType.NFT_BURN, plain, null, owner, owner.Address);
            async Task<long> CountedInABlock()
            {
                using var block = ContractReadWork.BeginBlock();
                Assert.True((await TransactionValidatorService.VerifyTX(burn, blockVerify: true, blockHeight: height, blockTimestamp: now)).Item1);
                return block.Units;
            }
            var before = await CountedInABlock();

            var reads = CountReads();
            for (var i = 0; i < 12; i++)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(Call("Burn()", TransactionType.NFT_BURN, token, null, owner, owner.Address, $"{i}"));
                Assert.False(ok);
                Assert.Contains("Token Smart contract", why);
                foreach (var uid in new[] { plain, broken })
                {
                    (ok, why) = await TransactionValidatorService.VerifyTX(Call("Update()", TransactionType.NFT_TX, uid, WithRoyalty(uid, owner, $"{i}"), owner, owner.Address));
                    Assert.False(ok);
                    Assert.Contains("Royalty feature cannot be changed", why);
                }
            }
            Assert.InRange(reads[tokenBody], 1, 2);
            Assert.InRange(reads[plainBody], 1, 2);
            Assert.InRange(reads.GetValueOrDefault(brokenBody), 0, 2);

            reads.Clear();
            Assert.Equal(before, await CountedInABlock());                                                          // the same sum, from its own reads
            Assert.True(reads[plainBody] > 0);
        }

        private static VfxTx Lock(string uid, V by, string mark) => Signed(new VfxTx
        {
            ToAddress = by.Address, TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
            Data = JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = uid, LockId = $"lock-{mark}", Amount = 0.0003M, AmountSats = 30_000, EvmDestination = "0x" + new string('4', 40) }),
        }, by);

        /// <summary>
        /// Whether a contract is a vault, and what its code says of the vault (an S3C one, its deposit address, its key's
        /// holders), is read once: one bridge lock after another naming it, offered or in a block, does not run its code again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABridgeLock_DoesNotHaveTheContractItNamesReadAgain(bool inBlock)
        {
            await Start();
            V owner = Casters[0], stranger = Casters[1];
            string nft = NewUid(), vault = NewUid();
            var holders = new[] { "xHolderA", "xHolderB", "xHolderC" };
            var nftBody = Padded(Plain(nft, owner), 100_000);
            var vaultBody = VbtcTestContracts.VaultContractData(vault, owner.Address, "bcrt1psomewhere", isS3C: true, snapshot: holders);
            Stored(nft, nftBody, owner);
            Stored(vault, vaultBody, owner);
            var reads = CountReads();
            for (var i = 0; i < 6; i++)
                foreach (var (uid, refusal) in new[] { (nft, "is not a vBTC V2 contract"), (vault, "not available for S3C contracts") })
                {
                    var tx = Lock(uid, stranger, $"{inBlock}{i}");
                    var (ok, why) = inBlock
                        ? await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())
                        : await TransactionValidatorService.VerifyTX(tx);
                    Assert.False(ok);
                    Assert.Contains(refusal, why);
                }
            Assert.InRange(reads[nftBody], 1, 2);   // whether it is a V1 contract, and whether a V2 one
            Assert.InRange(reads[vaultBody], 1, 2);

            reads.Clear();
            var state = SmartContractStateTrei.GetSmartContractState(vault)!;
            Assert.True(VerifiedXCore.Bitcoin.Services.VBTCService.ResolveContractIsS3C(vault, state));
            Assert.Equal("bcrt1psomewhere", VerifiedXCore.Bitcoin.Services.VBTCService.ResolveDepositAddress(state, null));
            var voters = VerifiedXCore.Bitcoin.Services.VBTCService.ResolveContractSnapshot(vault);
            Assert.Equal(holders, voters);
            voters.Clear(); // the caller's own list
            Assert.Equal(holders, VerifiedXCore.Bitcoin.Services.VBTCService.ResolveContractSnapshot(vault));
            Assert.Empty(reads);
        }

        /// <summary>A transfer nobody signed does not have the contract it names read to choose its size cap.</summary>
        [Fact]
        public async Task ATransferNobodySigned_ReadsNoCode()
        {
            await Start();
            Globals.VbtcVaultTxSizeHeight = 1;
            V owner = Casters[0];
            var uid = NewUid();
            var body = FailingBody(uid, owner);
            Stored(uid, body, owner);
            var reads = CountReads();
            var transfer = Call("Transfer()", TransactionType.TKNZ_TX, uid, body, owner, Casters[1].Address);
            transfer.Signature = Call("Transfer()", TransactionType.TKNZ_TX, uid, body, Casters[1], Casters[1].Address, "other").Signature;
            var (ok, why) = await TransactionValidatorService.VerifyTX(transfer);
            Assert.False(ok);
            Assert.Contains("ignature", why);
            Assert.Empty(reads);
        }

        /// <summary>
        /// Code that reads the clock is read again as the clock moves: going round many such contracts, one sender's refused
        /// calls are judged until they have used up its allowance, and then not judged. Others' are, and so are blocks.
        /// </summary>
        [Fact]
        public async Task OneSendersRefusedCalls_StopBeingReadOnceItsAllowanceIsUsedUp()
        {
            await Start();
            V owner = Casters[0], other = Casters[1];
            var contracts = Enumerable.Range(0, 40).Select(_ => { var uid = NewUid(); return Stored(uid, ClockBody(uid, owner, 1_000_000), owner); }).ToList();
            var reads = CountReads();
            var (refused, notJudged) = (0, 0);
            for (var round = 0; round < 2; round++)
                foreach (var uid in contracts)
                {
                    try
                    {
                        var (ok, why) = await TransactionValidatorService.VerifyTX(Call("Update()", TransactionType.NFT_TX, uid, WithRoyalty(uid, owner, $"{round}"), owner, owner.Address));
                        Assert.False(ok);
                        Assert.Contains("Royalty feature cannot be changed", why);
                        refused++;
                    }
                    catch (NodeStateFaultException ex) { Assert.Contains("send the transaction again later", ex.Message); notJudged++; }
                }
            Assert.InRange(refused, 5, 30);
            Assert.Equal(80, refused + notJudged);
            Assert.True(ContractAdmissionReads.UnitsOf(owner.Address) >= ContractAdmissionReads.MostUnitsPerSender);
            var before = reads.Values.Sum();
            await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(Call("Burn()", TransactionType.NFT_BURN, contracts[0], null, owner, owner.Address)));
            Assert.Equal(before, reads.Values.Sum());

            var minted = NewUid();
            Assert.True((await TransactionValidatorService.VerifyTX(Mint(minted, Plain(minted, other), other))).Item1);
            var burn = Call("Burn()", TransactionType.NFT_BURN, contracts[0], null, owner, owner.Address);
            Assert.True((await TransactionValidatorService.VerifyTX(burn, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())).Item1);
            var payment = Signed(new VfxTx { ToAddress = other.Address, Amount = 0.1M, TransactionType = TransactionType.TX }, owner);
            Assert.True((await TransactionValidatorService.VerifyTX(payment)).Item1);                               // it reads no contract code
        }

        /// <summary>A sender whose transactions reach the pool uses up none of its allowance, by either way in.</summary>
        [Fact]
        public async Task ATransactionThatReachesThePool_UsesUpNoAllowance()
        {
            await Start();
            var sender = Casters[0];
            ContractAdmissionReads.MostUnitsPerSender = 300_000;
            for (var i = 0; i < 6; i++)
            {
                var uid = NewUid();
                var mint = Mint(uid, Plain(uid, sender), sender);
                var (ok, why) = await TransactionValidatorService.VerifyTX(mint);
                Assert.True(ok, why);
                Assert.True(ContractAdmissionReads.UnitsOf(sender.Address) > 0);
                mint.TransactionRating = await TransactionRatingService.GetTransactionRating(mint);
                if (i % 2 == 0) Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(mint, TransactionData.GetPool(), out why), why);
                else Assert.True(await TransactionData.AddToPool(mint));
                Assert.Equal(0, ContractAdmissionReads.UnitsOf(sender.Address));
                Assert.True((await TransactionValidatorService.VerifyTX(mint)).Item1);                              // a second delivery of it
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(mint, TransactionData.GetPool(), out _));
                Assert.Equal(0, ContractAdmissionReads.UnitsOf(sender.Address));
            }
        }

        /// <summary>
        /// Anyone can offer a sender's transaction again. Offered over and over, one that is refused uses up its sender's allowance
        /// for one reading and is then not read for a while; the sender's other transactions are judged all along.
        /// </summary>
        [Fact]
        public async Task OneTransactionOfferedAgainAndAgain_UsesUpOneReading_AndLeavesItsSendersOthersJudged()
        {
            await Start();
            var sender = Casters[0];
            var contract = NewUid();
            Stored(contract, ClockBody(contract, sender, 1_000_000), sender);
            var refused = Call("Update()", TransactionType.NFT_TX, contract, WithRoyalty(contract, sender, "again"), sender, sender.Address);
            Assert.Contains("Royalty feature cannot be changed", (await TransactionValidatorService.VerifyTX(refused)).Item2);
            var once = ContractAdmissionReads.UnitsOf(sender.Address);
            Assert.True(once > 1_000_000);
            ContractAdmissionReads.MostUnitsPerSender = 2 * once;
            var reads = CountReads();
            var notJudged = 0;
            for (var i = 0; i < 20; i++)
            {
                try { Assert.False((await TransactionValidatorService.VerifyTX(refused)).Item1); }
                catch (NodeStateFaultException ex) { Assert.Contains("send the transaction again later", ex.Message); notJudged++; }
            }
            Assert.Equal(20 - (ContractAdmissionReads.MostTimesRead - 1), notJudged);
            Assert.InRange(ContractAdmissionReads.UnitsOf(sender.Address), once, once + once / 4);

            var uid = NewUid();
            var mint = Mint(uid, Plain(uid, sender), sender);
            for (var i = 0; i < ContractAdmissionReads.MostTimesRead; i++) Assert.True((await TransactionValidatorService.VerifyTX(mint)).Item1);
            await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(mint));
            Assert.True((await TransactionValidatorService.VerifyTX(mint, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())).Item1);
            mint.TransactionRating = await TransactionRatingService.GetTransactionRating(mint);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(mint, TransactionData.GetPool(), out var why), why); // in the pool, it counts from the start again
            Assert.True((await TransactionValidatorService.VerifyTX(mint)).Item1);
        }

        /// <summary>
        /// A transfer sent before the block that gives its sender the contract is here comes from many peers at once and is
        /// refused; sent again once the block's state is applied, it is read again and good, whatever the tip's height is then: the
        /// block is the tip before its state is applied, and a reorganisation takes the height back. One that stays refused is read
        /// for against a few states only, and what was read for it is counted once for all of them.
        /// </summary>
        [Fact]
        public async Task ATransactionRefusedBeforeABlock_IsJudgedAgainAfterIt()
        {
            await Start();
            V sender = Casters[0], other = Casters[1];
            var tip = Globals.LastBlock;
            void TipAt(long height) => Globals.LastBlock = new Block { Height = height, Hash = tip.Hash, Timestamp = tip.Timestamp };
            try
            {
                var uid = NewUid();
                var transfer = Call("Transfer()", TransactionType.NFT_TX, uid, Plain(uid, sender), sender, other.Address);
                for (var i = 0; i < ContractAdmissionReads.MostTimesRead; i++) Assert.False((await TransactionValidatorService.VerifyTX(transfer)).Item1);
                await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(transfer));
                TipAt(tip.Height + 1); // the block is the tip, and its state is not applied yet
                await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(transfer));
                Stored(uid, Plain(uid, sender), sender);
                CacheTip.StateApplied();
                Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(transfer));

                var contract = NewUid();
                Stored(contract, ClockBody(contract, sender, 1_000_000), sender);
                var refused = Call("Update()", TransactionType.NFT_TX, contract, WithRoyalty(contract, sender, "stays"), sender, sender.Address);
                var before = ContractAdmissionReads.UnitsOf(sender.Address);
                var (judged, once) = (0, 0L);
                for (var block = 1; block < 2 * ContractAdmissionReads.MostStatesRead; block++)
                {
                    TipAt(tip.Height + 1 - block % 2); // two forks of the chain in turn
                    CacheTip.StateApplied();
                    try { Assert.False((await TransactionValidatorService.VerifyTX(refused)).Item1); judged++; }
                    catch (NodeStateFaultException ex) { Assert.Contains("send the transaction again later", ex.Message); }
                    if (once == 0) once = ContractAdmissionReads.UnitsOf(sender.Address) - before;
                }
                Assert.Equal(ContractAdmissionReads.MostStatesRead, judged);
                Assert.True(once > 1_000_000);
                Assert.InRange(ContractAdmissionReads.UnitsOf(sender.Address) - before, once, once + once / 4);
            }
            finally { Globals.LastBlock = tip; }
        }

        /// <summary>A transaction waiting in the pool, judged again (as the verify route does), uses up nothing of its sender's.</summary>
        [Fact]
        public async Task ATransactionInThePool_JudgedAgain_UsesUpNothing()
        {
            await Start();
            var sender = Casters[0];
            var uid = NewUid();
            var mint = Mint(uid, Plain(uid, sender), sender);
            Assert.True((await TransactionValidatorService.VerifyTX(mint)).Item1);
            mint.TransactionRating = await TransactionRatingService.GetTransactionRating(mint);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(mint, TransactionData.GetPool(), out var why), why);
            Assert.True((await TransactionValidatorService.VerifyTX(mint)).Item1);
            Assert.Equal(0, ContractAdmissionReads.UnitsOf(sender.Address));
            ContractAdmissionReads.Forget(); // a window later: nothing is known of its earlier reading
            Assert.True((await TransactionValidatorService.VerifyTX(mint)).Item1);
            Assert.Equal(0, ContractAdmissionReads.UnitsOf(sender.Address));
        }

        private static HubCallerContext Caller()
        {
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            connection.Setup(x => x.RemoteIpAddress).Returns(System.Net.IPAddress.Parse("172.28.0.99"));
            features.Set(connection.Object);
            var context = new Mock<HubCallerContext>();
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return context.Object;
        }

        /// <summary>
        /// A copy a peer relays waits to be read while another reaches the pool; it is then refused, and the pooled one is taken out.
        /// Where its code refuses it, having accepted it before, what was read for it is used up and it is not judged again for a
        /// while: it could be pooled and refused over and over. One refused because it was mined meanwhile uses up nothing,
        /// whether its block has taken it out of the pool yet or not, nor
        /// does one whose code answers the same at any time, refused because its contract is another's now. The nonce it carries
        /// says nothing of it: its sender's is above it throughout.
        /// </summary>
        [Theory]
        [InlineData(false, false, "its code")]
        [InlineData(false, true, "its code")]
        [InlineData(true, false, "its code")]
        [InlineData(true, true, "its code")]
        [InlineData(false, false, "a block with it")]
        [InlineData(true, true, "a block with it")]
        [InlineData(false, true, "a block with it, out of the pool")]
        [InlineData(true, false, "a block with it, out of the pool")]
        [InlineData(false, true, "another's contract")]
        [InlineData(true, false, "another's contract")]
        public async Task ACopyRefusedOnceAnotherIsPooled_UsesUpWhatWasReadForIt_WhereItsCodeRefusedIt(bool validatorsRoute, bool othersPooled, string refusedBy)
        {
            await Start();
            V sender = Casters[0], other = Casters[1];
            async Task Pool(VfxTx tx)
            {
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out var why), why);
            }
            if (othersPooled) { var id = NewUid(); await Pool(Mint(id, Plain(id, other), other)); }
            var account = StateData.GetSpecificAccountStateTrei(sender.Address);
            account.Nonce += 5;
            StateData.GetAccountStateTrei().UpdateSafe(account);
            var (byItsCode, mined, outOfThePool) = (refusedBy == "its code", refusedBy.StartsWith("a block with it"), refusedBy.EndsWith("out of the pool"));
            var (uid, changes) = (NewUid(), TimeUtil.GetTime() + (byItsCode ? 4 : 600));
            var mint = Mint(uid, byItsCode || mined ? TooLongToRead(uid, sender, from: changes) : Padded(Plain(uid, sender), 100_000), sender);
            Assert.True(mint.Nonce < account.Nonce);
            Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(mint));

            var held = await EveryPlaceTaken();
            ContractAdmissionReads.PlaceWaitMs = 60_000;
            string answer;
            try
            {
                var copy = Task.Run(() => validatorsRoute ? new P2PValidatorServer { Context = Caller() }.SendTxToMempoolVals(mint) : new P2PServer { Context = Caller() }.SendTxToMempool(mint));
                for (var i = 0; i < 500 && ContractAdmissionReads.WaitingForTests != 1; i++) await Task.Delay(10);
                Assert.Equal(1, ContractAdmissionReads.WaitingForTests);
                await Pool(mint);
                Assert.Equal(0, ContractAdmissionReads.UnitsOf(sender.Address));
                if (byItsCode) while (TimeUtil.GetTime() <= changes) await Task.Delay(50);
                else
                {
                    if (mined) TxHashGuard.Add(new Block { Height = Tip + 1, Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { mint } }, Globals.LastBlock); // as a block's commit does
                    var minter = mined ? sender : other;
                    Stored(uid, Plain(uid, minter), minter);
                    CacheTip.StateApplied();
                    if (outOfThePool) TransactionData.GetPool().DeleteManySafe(x => x.Hash == mint.Hash);
                }
                held.ForEach(h => h.Dispose());
                answer = await copy;
            }
            finally { held.ForEach(h => h.Dispose()); Globals.MemBlocks.TryRemove(mint.Hash, out _); TxHashGuard.ForgetAbove(Tip); }

            Assert.Equal("TFVP", answer);
            Assert.False(TransactionData.GetPool().Exists(x => x.Hash == mint.Hash));
            var used = ContractAdmissionReads.UnitsOf(sender.Address);
            CacheTip.StateApplied();
            if (!byItsCode)
            {
                Assert.Equal(0, used);
                Assert.False((await TransactionValidatorService.VerifyTX(mint)).Item1);
            }
            else
            {
                Assert.True(used > 100_000, $"{used}");
                Assert.Contains("send the transaction again later", (await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(mint))).Message);
            }
            Assert.Equal(used, ContractAdmissionReads.UnitsOf(sender.Address)); // counted once
        }

        /// <summary>Transactions offered at once are read a few at a time; one that gets no place in time is not judged, and a block is judged all the same.</summary>
        [Fact]
        public async Task TransactionsOfferedTogether_AreReadAFewAtATime()
        {
            await Start();
            var mints = Enumerable.Range(0, 12).Select(i => { var uid = NewUid(); var by = Casters[i % Casters.Count]; return Mint(uid, Plain(uid, by), by); }).ToList();
            var (together, most) = (0, 0);
            var gate = new object();
            SmartContractMain.DecompileForTests = _ =>
            {
                lock (gate) most = Math.Max(most, ++together);
                Thread.Sleep(10);
                lock (gate) together--;
            };
            var verdicts = await Task.WhenAll(mints.Select(m => Task.Run(() => TransactionValidatorService.VerifyTX(m))));
            Assert.All(verdicts, v => Assert.True(v.Item1, v.Item2));
            Assert.InRange(most, 1, ContractAdmissionReads.Places);

            ContractAdmissionReads.PlaceWaitMs = 20;
            var held = new List<ContractAdmissionReads>();
            try
            {
                for (var i = 0; i < ContractAdmissionReads.Places; i++)
                {
                    held.Add(ContractAdmissionReads.For(mints[0], admission: true, Tip + 1, out _)!);
                    await held[^1].EnterAsync();
                }
                var busy = await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(mints[1]));
                Assert.Contains("send the transaction again shortly", busy.Message);
                Assert.True((await TransactionValidatorService.VerifyTX(mints[1], blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())).Item1);
                using (ContractReadWork.BeginBlock()) // the producer's pass over the pool
                    Assert.True((await TransactionValidatorService.VerifyTX(mints[1])).Item1);
            }
            finally { held.ForEach(h => h.Dispose()); }
            Assert.True((await TransactionValidatorService.VerifyTX(mints[1])).Item1);
        }

        /// <summary>A body whose feature list is so long, once <paramref name="from"/> (unix seconds) has passed if it is given, that a read of it is stopped by a limit.</summary>
        private static string TooLongToRead(string uid, V owner, long? from = null)
        {
            var source = NEW29_ContractCodeTests.Source(WithRoyalty(uid, owner, "grown")).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var growth = string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", 8));
            if (from is { } time) growth = $"if(dateProc(\"{DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime.Ticks}\") == true)\n{{\n{growth}}}\n";
            return Pack(source[..at] + "var Features = \"1\"\n" + growth + source[(source.IndexOf('\n', at) + 1)..]);
        }

        /// <summary>
        /// Reading whether a contract is a vault takes a place too, wherever it is first asked: with every place taken, nothing
        /// is read for a lock that names one; and locks offered together have their contracts read a few at a time.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)] // older vaults are frozen: the first rule on the transaction asks whether the contract is one
        public async Task WhetherAContractIsAVault_IsReadInAPlaceToo(bool frozen)
        {
            await Start();
            if (frozen) Globals.BitcoinAttestationHeight = 1;
            V owner = Casters[0], stranger = Casters[1];
            var locks = Enumerable.Range(0, 12).Select(i => { var uid = NewUid(); Stored(uid, Plain(uid, owner), owner); return Lock(uid, stranger, $"p{frozen}{i}"); }).ToList();
            var (together, most, reads) = (0, 0, 0);
            var gate = new object();
            SmartContractMain.DecompileForTests = _ =>
            {
                lock (gate) { reads++; most = Math.Max(most, ++together); }
                Thread.Sleep(20);
                lock (gate) together--;
            };
            var held = await EveryPlaceTaken();
            ContractAdmissionReads.PlaceWaitMs = 20;
            try
            {
                await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(locks[0]));
                Assert.Equal(0, reads);
            }
            finally { held.ForEach(h => h.Dispose()); }

            ContractAdmissionReads.PlaceWaitMs = 20_000;
            var verdicts = await Task.WhenAll(locks.Select(l => Task.Run(() => TransactionValidatorService.VerifyTX(l))));
            Assert.All(verdicts, v => Assert.Contains("is not a vBTC V2 contract", v.Item2));
            Assert.InRange(reads, 12, 24);
            Assert.InRange(most, 1, ContractAdmissionReads.Places);
        }

        private static async Task<List<ContractAdmissionReads>> EveryPlaceTaken()
        {
            var held = new List<ContractAdmissionReads>();
            for (var i = 0; i < ContractAdmissionReads.Places; i++)
            {
                var (by, uid) = (NewKey(), NewUid());
                held.Add(ContractAdmissionReads.For(Mint(uid, Plain(uid, by), by), admission: true, Tip + 1, out _)!);
                await held[^1].EnterAsync();
            }
            return held;
        }

        /// <summary>A read that a limit stops, and one that only tells whether a contract is a vault, are counted for their sender as they were done.</summary>
        [Fact]
        public async Task AReadThatWasStopped_AndOneNoRuleCounts_UseUpTheSendersAllowance()
        {
            await Start();
            V owner = Casters[0], stranger = Casters[1];
            string big = NewUid(), nft = NewUid();
            Stored(big, TooLongToRead(big, owner), owner);
            Stored(nft, Padded(Plain(nft, owner), 400_000), owner);
            var (ok, why) = await TransactionValidatorService.VerifyTX(Call("Burn()", TransactionType.NFT_BURN, big, null, owner, owner.Address));
            Assert.False(ok);
            Assert.Contains("costs more to read than a contract may", why);
            Assert.True(ContractAdmissionReads.UnitsOf(owner.Address) > 1_000_000, $"{ContractAdmissionReads.UnitsOf(owner.Address)}");

            var reads = CountReads();
            Assert.Contains("is not a vBTC V2 contract", (await TransactionValidatorService.VerifyTX(Lock(nft, stranger, "counted"))).Item2);
            Assert.Equal(2, reads.Values.Sum());
            Assert.True(ContractAdmissionReads.UnitsOf(stranger.Address) > 2 * 400_000, $"{ContractAdmissionReads.UnitsOf(stranger.Address)}");
        }

        // ── A transaction that names many contracts ─────────────────────────────────────────────────────────────

        /// <summary>One transfer that draws on each of <paramref name="contracts"/>, as a wallet writes it.</summary>
        private static VfxTx TransferFromEach(V by, V to, IReadOnlyList<string> contracts) => Signed(new VfxTx
        {
            ToAddress = to.Address, TransactionType = TransactionType.VBTC_V2_TRANSFER,
            Data = JsonConvert.SerializeObject(new
            {
                Function = "TransferVBTCMultiV2()", FromAddress = by.Address, ToAddress = to.Address, TotalAmount = 0.001M * contracts.Count,
                Inputs = contracts.Select(uid => new { SCUID = uid, Amount = 0.001M }),
            }),
        }, by);

        private static List<string> FailingContracts(int count, V owner, int lineBreaks) =>
            Enumerable.Range(0, count).Select(_ => { var uid = NewUid(); return Stored(uid, FailingBody(uid, owner, lineBreaks), owner); }).ToList();

        private async Task StartWithManyInputs(bool frozen)
        {
            await Start();
            Globals.V2TransferMultiHeight = Globals.PathAuditRulesHeight = 1;
            if (frozen) Globals.BitcoinAttestationHeight = 1; // the first rule that asks whether a contract is a vault is then another
        }

        /// <summary>
        /// A transfer that names many contracts has their code read a turn at a time, so another's transaction waits for one turn
        /// and not for them all; and each is read once, however many rules ask about it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransferThatNamesManyContracts_GivesItsPlaceUpBetweenThem(bool frozen)
        {
            await StartWithManyInputs(frozen);
            V honest = Casters[0], to = Casters[1];
            const int each = 12, readTakesMs = 200;
            ContractAdmissionReads.MostUnitsPerTurn = 1; // these bodies are short, and the reads slow
            var many = Enumerable.Range(0, ContractAdmissionReads.Places).Select(_ => NewKey()).ToList();
            foreach (var by in many) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = by.Address, Balance = 10M, Nonce = 0 });
            var transfers = many.Select(by => TransferFromEach(by, to, FailingContracts(each, honest, 10))).ToList();
            var uid = NewUid();
            var mintBody = Plain(uid, honest);
            var mint = Mint(uid, mintBody, honest);
            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            SmartContractMain.DecompileForTests = body => { if (body == mintBody) return; reads.AddOrUpdate(body, 1, (_, n) => n + 1); Thread.Sleep(readTakesMs); };
            ContractAdmissionReads.PlaceWaitMs = each * readTakesMs / 2;
            var judged = transfers.Select(t => Task.Run(() => TransactionValidatorService.VerifyTX(t))).ToList();
            for (var i = 0; i < 500 && reads.Count < many.Count; i++) await Task.Delay(5);
            Assert.Equal((true, "Transaction has been verified."), await TransactionValidatorService.VerifyTX(mint));
            Assert.Contains(judged, j => !j.IsCompleted);                                                           // judged while they were
            Assert.All(await Task.WhenAll(judged), v => Assert.Contains("is not a vBTC V2 contract", v.Item2));
            Assert.Equal(many.Count * each, reads.Count);
            Assert.All(reads.Values, times => Assert.Equal(1, times));
        }

        /// <summary>Between two of the contracts a transfer names, its sender's allowance is asked again: once it is used up, no more of them are read.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransferThatNamesManyContracts_IsNotReadPastItsSendersAllowance(bool frozen)
        {
            await StartWithManyInputs(frozen);
            V sender = Casters[0], to = Casters[1];
            var transfer = TransferFromEach(sender, to, FailingContracts(20, sender, 100_000));
            (ContractAdmissionReads.MostUnitsPerTurn, ContractAdmissionReads.MostUnitsPerSender) = (100_000, 500_000);
            var reads = CountReads();
            var stopped = await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(transfer));
            Assert.Contains("send the transaction again later", stopped.Message);
            Assert.InRange(reads.Values.Sum(), 2, 5);
            Assert.True(ContractAdmissionReads.UnitsOf(sender.Address) >= 500_000);
        }

        /// <summary>An honest transfer from many vaults is judged on a node that has read none of them, and their code is not read again after.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransferFromManyVaults_IsJudged_AndTheirCodeReadOnce(bool frozen)
        {
            await StartWithManyInputs(frozen);
            V holder = Casters[0], to = Casters[1];
            var vaults = Enumerable.Range(0, VerifiedXCore.Bitcoin.Services.VBTCService.MaxMultiTransferInputs).Select(i =>
            {
                var uid = NewUid();
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, OwnerAddress = Minter.Address, ContractData = VbtcTestContracts.VaultContractData(uid, Minter.Address, "bcrt1p" + uid[..34]),
                    SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder.Address, Amount = 1.0M } },
                });
                return uid;
            }).ToList();
            var transfer = TransferFromEach(holder, to, vaults);
            var reads = CountReads();
            var (ok, why) = await TransactionValidatorService.VerifyTX(transfer);
            if (frozen) Assert.Contains("has been frozen since block", why);
            else Assert.True(ok, why);
            Assert.Equal(vaults.Count, reads.Values.Sum());
            Assert.Equal((ok, why), await TransactionValidatorService.VerifyTX(transfer));
            Assert.Equal(vaults.Count, reads.Values.Sum());
        }

        /// <summary>
        /// A bridge caster's transaction names the vault of every lock it draws on: it is judged to its end, whatever that takes
        /// of its sender's allowance. One that names no more than anybody's may is not, and one of a retired kind has none read.
        /// </summary>
        [Fact]
        public async Task ABridgeCastersTransactionThatNamesManyVaults_IsJudgedToItsEnd()
        {
            await StartWithManyInputs(frozen: true);
            V caster = Casters[0], other = Casters[4];
            Hold(Record(3, 1, "prev", Casters.Take(4), "Promotion", Casters[3].Address)); // the bridge's committee
            VfxTx Of(TransactionType type, V by, List<string> contracts) => Signed(new VfxTx
            {
                ToAddress = by.Address, TransactionType = type,
                Data = JsonConvert.SerializeObject(new { Function = "Any()", LockId = "none", Allocations = contracts.Select((uid, i) => new { LockId = $"none{i}", SmartContractUID = uid, Amount = 0.001M }) }),
            }, by);
            (ContractAdmissionReads.MostUnitsPerTurn, ContractAdmissionReads.MostUnitsPerSender) = (1, 10);
            var reads = CountReads();
            Assert.Contains("no longer accepted", (await TransactionValidatorService.VerifyTX(Of(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, other, FailingContracts(3, other, 1_000)))).Item2);
            Assert.Empty(reads);

            await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(Of(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, other, FailingContracts(4, other, 1_000))));
            Assert.Equal(1, reads.Values.Sum());

            reads.Clear();
            var (ok, why) = await TransactionValidatorService.VerifyTX(Of(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, caster, FailingContracts(8, other, 1_000)));
            Assert.False(ok);
            Assert.True(reads.Values.Sum() == 8, $"{reads.Values.Sum()}: {why}");
        }

        /// <summary>A body refused once it is parsed, for what it costs to compile or for a fault of the parser on it, has that work counted for its sender, whether the code parses or not.</summary>
        [Theory]
        [InlineData("function last(){}", "costs more to compile than a contract may")]
        [InlineData("function last(){} = = (", "costs more to compile than a contract may")]
        [InlineData("", "cannot be read")] // a call after the last function
        public async Task ABodyRefusedOnceItIsParsed_UsesUpWhatParsingItTook(string end, string refusal)
        {
            await Start();
            var sender = Casters[0];
            var names = Enumerable.Range(0, 2_600).Select(i => $"f{(char)('a' + i / 676)}{(char)('a' + i / 26 % 26)}{(char)('a' + i % 26)}").ToList();
            var body = Pack(string.Concat(names.Select(n => $"function {n}(){{}}")) + string.Concat(names.Select(n => $"{n}()")) + end);
            var payment = Signed(new VfxTx { ToAddress = Casters[1].Address, Amount = 0.1M, TransactionType = TransactionType.TX, Data = JsonConvert.SerializeObject(new { Data = body }) }, sender);
            var (ok, why) = await TransactionValidatorService.VerifyTX(payment);
            Assert.False(ok);
            Assert.Contains(refusal, why);
            Assert.True(ContractAdmissionReads.UnitsOf(sender.Address) >= LedgerIntegrityRules.CarriedBodyReads * LedgerIntegrityRules.MaxContractCompileWork, $"{ContractAdmissionReads.UnitsOf(sender.Address)}");
        }

        /// <summary>
        /// A mint refused for what its code says has the code run once, and not to its end where it returns more text than a read may
        /// count: the place it is read in is free again as soon. All it can have taken counts for its sender.
        /// </summary>
        [Theory]
        [InlineData(2, false)]
        [InlineData(120, true)]
        public async Task AMintRefusedForItsMinter_HasItsCodeRunOnce_AndTheTextItReturnsUsesUpItsSendersAllowance(int royalties, bool stopped)
        {
            await Start();
            V sender = Casters[0], named = Casters[1];
            async Task<(string Why, long Used)> Refused(int characters)
            {
                ContractAdmissionReads.Forget();
                var uid = NewUid();
                var mint = Mint(uid, ContractTextReadCountTests.ReturningText(uid, named.Address, string.Join(":", Enumerable.Repeat("1", royalties)), characters), sender);
                var reads = CountReads();
                var (ok, why) = await TransactionValidatorService.VerifyTX(mint);
                Assert.False(ok);
                Assert.Equal(1, Assert.Single(reads).Value);
                return (why, ContractAdmissionReads.UnitsOf(sender.Address));
            }
            var (small, large) = (await Refused(10), await Refused(1_000_000));
            Assert.DoesNotContain("counts more than", small.Why);
            Assert.Equal(stopped, large.Why.Contains("counts more than"));
            var returned = Math.Min(royalties * 1_000_000L, 4 * ContractReadBudget.MaxUnits);
            Assert.True(large.Used - (stopped ? 0 : small.Used) >= LedgerIntegrityRules.CarriedBodyReads * returned / 4, $"{large} against {small}");
        }

        /// <summary>
        /// The next place goes to the sender least is read for: one offered after many of another sender's is read after the first
        /// of them, not the last. With the line full, the one that would be read last gives way at once, not the newcomer.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManyTransactionsOfOneSender_DoNotKeepAnothersWaiting(bool lineFull)
        {
            await Start();
            V many = Casters[0], other = Casters[1];
            VfxTx MintBy(V by) { var uid = NewUid(); return Mint(uid, Plain(uid, by), by); }
            var (theirs, last) = (Enumerable.Range(0, 8).Select(_ => MintBy(many)).ToList(), MintBy(other));
            Assert.True((await TransactionValidatorService.VerifyTX(MintBy(many))).Item1); // some was read for it lately
            var order = new List<string>();
            var held = await EveryPlaceTaken();
            ContractAdmissionReads.PlaceWaitMs = 60_000;
            var judged = new Dictionary<string, Task<(bool, string)>>();
            async Task Offer(VfxTx tx, int waiting)
            {
                judged[tx.Hash] = Task.Run(async () =>
                {
                    var verdict = await TransactionValidatorService.VerifyTX(tx);
                    lock (order) order.Add(tx.Hash);
                    return verdict;
                });
                for (var i = 0; i < 500 && ContractAdmissionReads.WaitingForTests != waiting; i++) await Task.Delay(10);
                Assert.Equal(waiting, ContractAdmissionReads.WaitingForTests);
            }
            try
            {
                for (var i = 0; i < theirs.Count; i++) await Offer(theirs[i], i + 1);
                if (lineFull)
                {
                    ContractAdmissionReads.MostWaiting = theirs.Count;
                    await Offer(last, theirs.Count);
                    var gaveWay = await Assert.ThrowsAsync<NodeStateFaultException>(() => judged[theirs[^1].Hash]);
                    Assert.Contains("send the transaction again shortly", gaveWay.Message);
                    judged.Remove(theirs[^1].Hash);
                }
                else await Offer(last, theirs.Count + 1);
                held[0].Dispose(); // one place, for the rest of the test
                var verdicts = await Task.WhenAll(judged.Values);
                Assert.All(verdicts, v => Assert.True(v.Item1, v.Item2));
                Assert.InRange(order.IndexOf(last.Hash), 0, 1);
            }
            finally { held.ForEach(h => h.Dispose()); }
        }
    }
}
