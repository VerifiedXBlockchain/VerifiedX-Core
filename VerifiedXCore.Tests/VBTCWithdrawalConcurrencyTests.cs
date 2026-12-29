using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.ElectrumX.Results;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// S3C §0 revision — withdrawal concurrency (Globals.VbtcWithdrawalConcurrencyHeight):
    ///  - consensus: a request no longer locks its contract, and every request must clear the fee floor
    ///    (the live incident: 0.000001 BTC at 30 sat/vB was mined, then could never be paid, and froze the
    ///    contract for every other holder for 360 blocks);
    ///  - coin selection: smallest covering coin first, pinned coins never selected;
    ///  - validators: pins per withdrawal, disjoint transactions sign in parallel, a live withdrawal's coins
    ///    are refused, a withheld (reclaimable) one's are not;
    ///  - "can this signed tx still confirm": only a CONFIRMED spend of one of its inputs kills it.
    /// Mutates Globals and DbContext — serialized via the DbContextSequential collection.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VBTCWithdrawalConcurrencyTests : IDisposable
    {
        private const long TestHeight = 1000;
        // A real key: VerifyTX checks the signature before the rules these tests judge.
        private static readonly EllipticCurve.PrivateKey RequestorKey = new EllipticCurve.PrivateKey("secp256k1");
        private static readonly string RequestorPub = "04" + Convert.ToHexString(RequestorKey.publicKey().toString()).ToLowerInvariant();
        private static readonly string Requestor = AccountData.GetHumanAddress(RequestorPub);
        private const string OtherHolder = "RSomeoneElse000000000000000000000001";
        private const string BtcDestination = "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly long _priorConcurrencyHeight;
        private readonly long _priorExpiryFixHeight;
        private readonly Block _priorLastBlock;

        public VBTCWithdrawalConcurrencyTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vbtcconc_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorConcurrencyHeight = Globals.VbtcWithdrawalConcurrencyHeight;
            _priorExpiryFixHeight = Globals.V2WithdrawalExpiryFixHeight;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            FrostWithdrawalSigningTracker.ResetForTests();

            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Requestor, Balance = 1000M, Nonce = 0 });
            Globals.LastBlock = new Block { Height = TestHeight + 1 };
        }

        public void Dispose()
        {
            FrostWithdrawalSigningTracker.ResetForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.VbtcWithdrawalConcurrencyHeight = _priorConcurrencyHeight;
            Globals.V2WithdrawalExpiryFixHeight = _priorExpiryFixHeight;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void ConcurrencyOn() => Globals.VbtcWithdrawalConcurrencyHeight = 1;
        private static void ConcurrencyOff() => Globals.VbtcWithdrawalConcurrencyHeight = 999_999_999_999L;

        private static void SeedContract(string scUid, params (string From, string To, decimal Amount)[] rows)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = scUid,
                OwnerAddress = "xSomeOwner",
                ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = rows
                    .Select(r => new SmartContractStateTreiTokenizationTX { FromAddress = r.From, ToAddress = r.To, Amount = r.Amount })
                    .ToList(),
            });
        }

        private static void SeedOpenRequest(string scUid, string requester, string hash)
        {
            VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
            {
                RequestorAddress = requester,
                SmartContractUID = scUid,
                Amount = 0.00000100M,
                BTCDestination = BtcDestination,
                FeeRate = 30,
                OriginalUniqueId = hash,
                TransactionHash = hash,
                Status = VBTCWithdrawalStatus.Requested,
                IsCompleted = false,
                RequestBlockHeight = TestHeight,
            });
        }

        private static Transaction SingleRequest(string scUid, decimal amount, int feeRate)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = Requestor,
                ToAddress = Requestor,
                Amount = 0.0M,
                Fee = 0.00001M,
                Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalRequest()",
                    ContractUID = scUid,
                    RequestorAddress = Requestor,
                    BTCAddress = BtcDestination,
                    Amount = amount,
                    FeeRate = feeRate,
                }),
            };
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, RequestorKey, RequestorPub);
            return tx;
        }

        private static Transaction MultiRequest((string ScUid, decimal Amount)[] inputs, int feeRate)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = Requestor,
                ToAddress = Requestor,
                Amount = 0.0M,
                Fee = 0.00001M,
                Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = VBTCService.MultiWithdrawalFunction,
                    RequestorAddress = Requestor,
                    BTCAddress = BtcDestination,
                    TotalAmount = inputs.Sum(i => i.Amount),
                    FeeRate = feeRate,
                    Inputs = inputs.Select(i => new { SCUID = i.ScUid, Amount = i.Amount }).ToArray(),
                }),
            };
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, RequestorKey, RequestorPub);
            return tx;
        }

        // ── Fee floor (pure) ────────────────────────────────────────────────────────────────────

        [Fact]
        public void FeeFloor_ReportedIncident_Rejected()
        {
            // 100 sats at 30 sat/vB: the smallest withdrawal tx costs 4,620 sats.
            var error = VBTCService.GetWithdrawalFeeFloorError(0.00000100M, 30, "vBTC V2 withdrawal request");
            Assert.NotNull(error);
            Assert.Contains("4620 sats", error);
            Assert.Contains("0.0000495 BTC", error); // 4,620 + 330 dust
        }

        [Fact]
        public void FeeFloor_ExactBoundary()
        {
            Assert.Null(VBTCService.GetWithdrawalFeeFloorError(0.00004950M, 30, "x"));    // payout exactly 330
            Assert.NotNull(VBTCService.GetWithdrawalFeeFloorError(0.00004949M, 30, "x")); // payout 329
            Assert.Null(VBTCService.GetWithdrawalFeeFloorError(0.00000484M, 1, "x"));     // 154 + 330 at 1 sat/vB
            Assert.NotNull(VBTCService.GetWithdrawalFeeFloorError(0.00000483M, 1, "x"));
        }

        [Fact]
        public void FeeFloor_LeavesOtherRulesToTheirOwnChecks()
        {
            Assert.Null(VBTCService.GetWithdrawalFeeFloorError(0.00000100M, 0, "x"));  // fee-rate rule reports
            Assert.Null(VBTCService.GetWithdrawalFeeFloorError(-1M, 30, "x"));         // amount rule reports
        }

        [Fact]
        public void FeeFloor_MatchesTheBuildersSmallestTransaction()
        {
            // BitcoinTransactionService: (int)(57.5 × inputs + 43 × 2 + 10.5) vB.
            Assert.Equal((int)(57.5 * 1 + 43 * 2 + 10.5), VBTCService.MinWithdrawalTxVBytes);
        }

        // ── Consensus: single request ───────────────────────────────────────────────────────────

        [Theory]
        [InlineData(0, false)]
        [InlineData(40_000, false)]
        [InlineData(80_000, true)]
        [InlineData(90_000, true)]
        public async Task AHolderWithdrawal_UsesTheMovedBalanceAndTheExistingNameLookup(int heldSats, bool covered)
        {
            ConcurrencyOn();
            var prior = (Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight, SmartContractStateTrei.HeaderReadForTests);
            const string uid = "conc:held";
            var tx = SingleRequest(uid, 0.0008M, 30);
            try
            {
                Globals.VaultLedgerHeight = Globals.WithdrawalEscrowHeight = 1;
                SeedContract(uid, ("+", Requestor, heldSats / 100_000_000M));
                Assert.Equal(1, Bitcoin.Attestation.VaultLedgerStore.MoveAll(TestHeight));
                var (valid, reason) = await TransactionValidatorService.VerifyTX(tx);
                Assert.Equal(covered, valid);
                if (!covered) Assert.Contains("Insufficient vBTC balance", reason);

                CandidateFacts.Note(tx);
                var reads = 0;
                SmartContractStateTrei.HeaderReadForTests = key => { if (key == uid) reads++; };
                var check = new ProposalPrecheck(Globals.LastBlock.Height + 1);
                var refusal = check.DeadReason(tx);
                Assert.Equal(1, reads);
                if (covered) Assert.Null(refusal);
                else Assert.Contains("vBTC balance", refusal);
            }
            finally
            {
                (Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight, SmartContractStateTrei.HeaderReadForTests) = prior;
                CandidateFacts.Forget(tx.Hash);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(9)]
        [InlineData(-1)]
        public async Task AWithdrawalChecksEachMovedLedgerOnceIncludingTheLastInput(int shortAt)
        {
            ConcurrencyOn();
            var prior = (Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight, SmartContractStateTrei.HeaderReadForTests);
            var inputs = Enumerable.Range(0, VBTCService.MaxMultiWithdrawalInputs).Select(i => ($"conc:held{i}", 0.0008M)).ToArray();
            var tx = MultiRequest(inputs, 30);
            try
            {
                Globals.VaultLedgerHeight = Globals.WithdrawalEscrowHeight = 1;
                for (var i = 0; i < inputs.Length; i++)
                    SeedContract(inputs[i].Item1, ("+", Requestor, i == shortAt ? 0.0007M : 0.0008M));
                Assert.Equal(inputs.Length, Bitcoin.Attestation.VaultLedgerStore.MoveAll(TestHeight));
                var (valid, reason) = await TransactionValidatorService.VerifyTX(tx);
                Assert.Equal(shortAt < 0, valid);
                if (!valid) Assert.Contains("Insufficient vBTC balance for withdrawal input " + inputs[shortAt].Item1, reason);
                CandidateFacts.Note(tx);
                var reads = new List<string>();
                SmartContractStateTrei.HeaderReadForTests = key => reads.Add(key);
                var check = new ProposalPrecheck(Globals.LastBlock.Height + 1);
                var refusal = check.DeadReason(tx);
                Assert.Equal(refusal, check.DeadReason(tx));
                Assert.Equal(inputs.Select(i => i.Item1).OrderBy(id => id), reads.OrderBy(id => id));
                if (shortAt < 0) Assert.Null(refusal);
                else Assert.Contains("vBTC balance", refusal);
            }
            finally
            {
                (Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight, SmartContractStateTrei.HeaderReadForTests) = prior;
                CandidateFacts.Forget(tx.Hash);
            }
        }

        [Fact]
        public async Task AHolderWithdrawal_ChecksAnEmbeddedLedgerAndLeavesAnOwnerToTheFullCheck()
        {
            ConcurrencyOn();
            var prior = (Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight);
            const string uid = "conc:embedded";
            var single = SingleRequest(uid, 0.0008M, 30);
            var multi = MultiRequest(new[] { (uid, 0.0008M), ("conc:other", 0.0008M) }, 30);
            try
            {
                Globals.VaultLedgerHeight = Globals.WithdrawalEscrowHeight = 1;
                SeedContract(uid, ("+", Requestor, 0.001M));
                SeedContract("conc:other", ("+", OtherHolder, 0.001M));
                var height = Globals.LastBlock.Height + 1;
                Assert.True((await TransactionValidatorService.VerifyTX(single)).Item1);
                Assert.Null(new ProposalPrecheck(height).DeadReason(single));
                var (valid, refusal) = await TransactionValidatorService.VerifyTX(multi);
                Assert.False(valid);
                Assert.Contains("Insufficient vBTC balance for withdrawal input conc:other", refusal);
                Assert.Contains("vBTC balance", new ProposalPrecheck(height).DeadReason(multi));
                Assert.Equal(2, Bitcoin.Attestation.VaultLedgerStore.MoveAll(TestHeight));
                Assert.Contains("vBTC balance", new ProposalPrecheck(height).DeadReason(multi));

                var other = SmartContractStateTrei.GetSmartContractState("conc:other")!;
                other.OwnerAddress = Requestor;
                SmartContractStateTrei.GetSCST().UpdateSafe(other);
                var owner = SingleRequest("conc:other", 0.0008M, 30);
                Assert.Null(new ProposalPrecheck(height).DeadReason(multi));
                try { Assert.Null(new ProposalPrecheck(height).DeadReason(owner)); }
                finally { CandidateFacts.Forget(owner.Hash); }
            }
            finally
            {
                (Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight) = prior;
                CandidateFacts.Forget(single.Hash);
                CandidateFacts.Forget(multi.Hash);
            }
        }

        [Fact]
        public async Task Single_Active_DustRequestRejectedAtConsensus()
        {
            ConcurrencyOn();
            SeedContract("conc:dust", ("+", Requestor, 0.0001M));

            var (ok, message) = await TransactionValidatorService.VerifyTX(SingleRequest("conc:dust", 0.00000100M, 30));

            Assert.False(ok);
            Assert.Contains("cannot pay a Bitcoin withdrawal at 30 sat/vB", message);
        }

        [Fact]
        public async Task Single_BeforeHeight_DustRequestNotJudgedByTheFloor()
        {
            // Historical replay: block 1,017,408 on testnet holds exactly such a request.
            ConcurrencyOff();
            SeedContract("conc:legacydust", ("+", Requestor, 0.0001M));

            var (ok, message) = await TransactionValidatorService.VerifyTX(SingleRequest("conc:legacydust", 0.00000100M, 30));

            Assert.True(ok, message); // cleared every vBTC rule
        }

        [Fact]
        public async Task Single_Active_OtherHoldersOpenRequestDoesNotBlock()
        {
            ConcurrencyOn();
            Globals.V2WithdrawalExpiryFixHeight = 1;
            SeedContract("conc:shared", ("+", Requestor, 0.001M), ("+", OtherHolder, 0.001M));
            SeedOpenRequest("conc:shared", OtherHolder, "otherholderhash");

            var request = SingleRequest("conc:shared", 0.0008M, 30);
            var (ok, message) = await TransactionValidatorService.VerifyTX(request);
            Assert.Null(new ProposalPrecheck(Globals.LastBlock.Height + 1).DeadReason(request));

            Assert.True(ok, message);
        }

        [Fact]
        public async Task Single_BeforeHeight_OtherHoldersOpenRequestStillBlocks()
        {
            ConcurrencyOff();
            Globals.V2WithdrawalExpiryFixHeight = 1;
            SeedContract("conc:legacyshared", ("+", Requestor, 0.001M), ("+", OtherHolder, 0.001M));
            SeedOpenRequest("conc:legacyshared", OtherHolder, "legacyotherhash");

            var request = SingleRequest("conc:legacyshared", 0.0008M, 30);
            var (ok, message) = await TransactionValidatorService.VerifyTX(request);
            Assert.NotNull(new ProposalPrecheck(Globals.LastBlock.Height + 1).DeadReason(request));

            Assert.False(ok);
            Assert.Contains("A withdrawal is already in progress", message);
        }

        [Fact]
        public async Task Single_Active_OwnPriorOpenRequestDoesNotBlock()
        {
            // An exchange pays many customers from one address: several open requests per holder.
            ConcurrencyOn();
            Globals.V2WithdrawalExpiryFixHeight = 1;
            SeedContract("conc:self", ("+", Requestor, 0.01M));
            SeedOpenRequest("conc:self", Requestor, "ownpriorhash");

            var (ok, message) = await TransactionValidatorService.VerifyTX(SingleRequest("conc:self", 0.001M, 10));

            Assert.True(ok, message);
        }

        /// <summary>
        /// The repeat cooldown at its last block, for a request of the next block. Below WithdrawalGateBlockHeightHeight a
        /// single request is judged at the height before its block's, the tip it was judged at live: still in the cooldown,
        /// refused in the mempool, in the live block and in that block replayed with this node's tip anywhere else. From the
        /// height it is judged at its block's own height, one block past the cooldown: accepted in all three alike.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Single_RepeatCooldown_GivesOneVerdictLiveAndOnReplay_OnEachSideOfTheGate(bool fromTheGate)
        {
            const long requestedAt = 100;
            var block = requestedAt + VBTCWithdrawalRequest.EXPIRY_BLOCKS + VBTCWithdrawalRequest.REPEAT_REQUEST_COOLDOWN_BLOCKS + 1;
            var priorGate = Globals.WithdrawalGateBlockHeightHeight;
            try
            {
                ConcurrencyOff();
                Globals.V2WithdrawalExpiryFixHeight = 1;
                Globals.WithdrawalGateBlockHeightHeight = fromTheGate ? block : block + 1;
                SeedContract("conc:cooldown", ("+", Requestor, 0.01M));
                SeedExpiredRequest("conc:cooldown", Requestor, "expiredownhash", requestedAt);
                var request = SingleRequest("conc:cooldown", 0.001M, 10);

                Globals.LastBlock = new Block { Height = block - 1 };
                var (inMempool, whyMempool) = await TransactionValidatorService.VerifyTX(request);
                var (live, whyLive) = await TransactionValidatorService.VerifyTX(request, false, true, false, null, false, block);
                Assert.Equal(live, new ProposalPrecheck(block).DeadReason(request) == null);
                Assert.True(live == fromTheGate, whyLive);
                Assert.True(inMempool == live, $"mempool {inMempool} ({whyMempool}), block {live} ({whyLive})");
                if (!live) Assert.Contains("repeat-request cooldown", whyLive);

                foreach (var replayTip in new[] { block + 5_000, -1L })
                {
                    Globals.LastBlock = new Block { Height = replayTip };
                    var (replayed, whyReplayed) = await TransactionValidatorService.VerifyTX(request, false, true, false, null, false, block);
                    Assert.True(replayed == live, $"replayed with the tip at {replayTip}: {replayed} ({whyReplayed}), live {live} ({whyLive})");
                }
            }
            finally { Globals.WithdrawalGateBlockHeightHeight = priorGate; }
        }

        /// <summary>From WithdrawalGateBlockHeightHeight a multi-contract request is judged in the mempool at the block it would
        /// enter, as its block judges it: one block past the cooldown, accepted in both.</summary>
        [Fact]
        public async Task Multi_RepeatCooldown_FromTheGate_GivesTheMempoolTheBlocksVerdict()
        {
            const long requestedAt = 100;
            var block = requestedAt + VBTCWithdrawalRequest.EXPIRY_BLOCKS + VBTCWithdrawalRequest.REPEAT_REQUEST_COOLDOWN_BLOCKS + 1;
            var priorGate = Globals.WithdrawalGateBlockHeightHeight;
            try
            {
                ConcurrencyOff();
                Globals.V2WithdrawalExpiryFixHeight = 1;
                Globals.WithdrawalGateBlockHeightHeight = block;
                SeedContract("conc:multicooldown", ("+", Requestor, 0.01M));
                SeedExpiredRequest("conc:multicooldown", Requestor, "expiredmultihash", requestedAt);
                var request = MultiRequest(new[] { ("conc:multicooldown", 0.001M) }, 10);

                Globals.LastBlock = new Block { Height = block - 1 };
                var (inMempool, whyMempool) = await TransactionValidatorService.VerifyTX(request);
                var (inBlock, whyBlock) = await TransactionValidatorService.VerifyTX(request, false, true, false, null, false, block);
                Assert.True(inBlock, whyBlock);
                Assert.True(inMempool, whyMempool);
            }
            finally { Globals.WithdrawalGateBlockHeightHeight = priorGate; }
        }

        private static void SeedExpiredRequest(string scUid, string requester, string hash, long requestedAt)
        {
            VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
            {
                RequestorAddress = requester,
                SmartContractUID = scUid,
                Amount = 0.00000100M,
                BTCDestination = BtcDestination,
                FeeRate = 30,
                OriginalUniqueId = hash,
                TransactionHash = hash,
                Status = VBTCWithdrawalStatus.Requested,
                IsCompleted = false,
                RequestBlockHeight = requestedAt,
            });
        }

        // ── Consensus: multi request ────────────────────────────────────────────────────────────

        [Fact]
        public async Task Multi_Active_InputBelowFloorRejectedNamingIt()
        {
            ConcurrencyOn();
            SeedContract("conc:m1", ("+", Requestor, 0.01M));
            SeedContract("conc:m2", ("+", Requestor, 0.01M));

            var (ok, message) = await TransactionValidatorService.VerifyTX(MultiRequest(new[] { ("conc:m1", 0.001M), ("conc:m2", 0.00002M) }, 30));

            Assert.False(ok);
            Assert.Contains("input conc:m2", message);
            Assert.Contains("cannot pay a Bitcoin withdrawal", message);
        }

        [Fact]
        public async Task Multi_Active_InputContractWithOtherHoldersRequestAllowed()
        {
            ConcurrencyOn();
            Globals.V2WithdrawalExpiryFixHeight = 1;
            SeedContract("conc:ma", ("+", Requestor, 0.01M));
            SeedContract("conc:mb", ("+", Requestor, 0.01M), ("+", OtherHolder, 0.01M));
            SeedOpenRequest("conc:mb", OtherHolder, "multiotherhash");

            var (ok, message) = await TransactionValidatorService.VerifyTX(MultiRequest(new[] { ("conc:ma", 0.001M), ("conc:mb", 0.001M) }, 10));

            Assert.True(ok, message);
        }

        // ── Coin selection (pure) ───────────────────────────────────────────────────────────────

        private static BlockchainScripthashListunspentResult Utxo(string txid, uint vout, ulong sats) =>
            new BlockchainScripthashListunspentResult { TxHash = txid, TxPos = vout, Value = sats, Height = 1 };

        [Fact]
        public void Selection_Active_SmallestCoveringCoinFirst()
        {
            var utxos = new[] { Utxo("aa", 0, 1_000_000), Utxo("bb", 0, 60_000), Utxo("cc", 0, 20_000), Utxo("dd", 0, 5_000) };

            var ordered = BitcoinTransactionService.OrderUtxosForSelection(utxos, 50_000, null, smallestSufficientFirst: true);

            Assert.Equal("bb", ordered[0].TxHash); // 60k: the smallest single coin covering 50k
            Assert.Equal(new[] { "aa", "cc", "dd" }, ordered.Skip(1).Select(u => u.TxHash));
        }

        /// <summary>
        /// C-060: a coin still in the mempool (Electrum height 0) or with an unconfirmed parent (-1) never funds a
        /// withdrawal: its sender could replace it and void the payout after the COMPLETE burned the holder's vBTC.
        /// Before, it was ordered like any other coin, and a deposit just above the amount was picked first.
        /// </summary>
        [Fact]
        public void Selection_UnconfirmedCoinsNeverFundAWithdrawal()
        {
            var replaceable = new BlockchainScripthashListunspentResult { TxHash = "ee", TxPos = 0, Value = 55_000, Height = 0 };
            var unconfirmedParent = new BlockchainScripthashListunspentResult { TxHash = "ff", TxPos = 0, Value = 2_000_000, Height = -1 };
            var utxos = new[] { Utxo("aa", 0, 1_000_000), replaceable, unconfirmedParent, Utxo("bb", 0, 60_000) };

            foreach (var active in new[] { true, false })
            {
                var ordered = BitcoinTransactionService.OrderUtxosForSelection(utxos, 50_000, null, smallestSufficientFirst: active);
                Assert.DoesNotContain(ordered, u => u.Height <= 0);
                Assert.Equal(active ? new[] { "bb", "aa" } : new[] { "aa", "bb" }, ordered.Select(u => u.TxHash));
            }
        }

        /// <summary>
        /// A shortfall that only coins still waiting for their first confirmation would cover is transient (the caller
        /// retries; a bridge exit must not blacklist the vault for a day while its change confirms). One that no coin
        /// covers is plain insufficient funds.
        /// </summary>
        [Fact]
        public void Shortfall_CoveredOnlyByUnconfirmedCoins_IsTransient()
        {
            var change = new BlockchainScripthashListunspentResult { TxHash = "cc", TxPos = 1, Value = 90_000, Height = 0 };
            var coins = new[] { Utxo("aa", 0, 20_000), change };
            var waiting = BitcoinTransactionService.ShortfallReason(coins, coins, 20_000, 50_000);
            Assert.Contains(BitcoinTransactionService.TransientUtxoErrorMarker, waiting);
            Assert.Contains("confirmation", waiting);

            var notEnough = BitcoinTransactionService.ShortfallReason(coins, coins, 20_000, 500_000);
            Assert.DoesNotContain(BitcoinTransactionService.TransientUtxoErrorMarker, notEnough);
            Assert.StartsWith("Insufficient funds", notEnough);

            // Held (another withdrawal's pin) and unconfirmed together: neither alone covers it, both together do.
            var held = Utxo("hh", 0, 30_000);
            var all = new[] { Utxo("aa", 0, 20_000), held, new BlockchainScripthashListunspentResult { TxHash = "cc", TxPos = 1, Value = 30_000, Height = 0 } };
            var free = all.Where(u => u.TxHash != "hh").ToArray();
            var mixed = BitcoinTransactionService.ShortfallReason(all, free, 20_000, 75_000);
            Assert.Contains(BitcoinTransactionService.TransientUtxoErrorMarker, mixed);
        }

        [Fact]
        public void Selection_Active_NoSingleCoinCovers_LargestFirst()
        {
            var utxos = new[] { Utxo("aa", 0, 30_000), Utxo("bb", 0, 20_000), Utxo("cc", 0, 10_000) };

            var ordered = BitcoinTransactionService.OrderUtxosForSelection(utxos, 45_000, null, smallestSufficientFirst: true);

            Assert.Equal(new[] { "aa", "bb", "cc" }, ordered.Select(u => u.TxHash));
        }

        [Fact]
        public void Selection_Legacy_LargestFirst()
        {
            var utxos = new[] { Utxo("dd", 0, 5_000), Utxo("aa", 0, 1_000_000), Utxo("bb", 0, 60_000) };

            var ordered = BitcoinTransactionService.OrderUtxosForSelection(utxos, 50_000, null, smallestSufficientFirst: false);

            Assert.Equal(new[] { "aa", "bb", "dd" }, ordered.Select(u => u.TxHash));
        }

        [Fact]
        public void Selection_PreferredFirst_ThenLargestFirst()
        {
            var utxos = new[] { Utxo("aa", 0, 1_000_000), Utxo("bb", 0, 60_000), Utxo("cc", 1, 20_000) };

            var ordered = BitcoinTransactionService.OrderUtxosForSelection(utxos, 50_000, new HashSet<string> { "cc:1" }, smallestSufficientFirst: true);

            Assert.Equal(new[] { "cc", "aa", "bb" }, ordered.Select(u => u.TxHash));
        }

        [Fact]
        public void Selection_EqualValues_DeterministicTiebreak()
        {
            var a = new[] { Utxo("ff", 1, 60_000), Utxo("ee", 0, 60_000), Utxo("ff", 0, 60_000) };
            var b = a.Reverse().ToArray();

            var first = BitcoinTransactionService.OrderUtxosForSelection(a, 50_000, null, true).Select(u => $"{u.TxHash}:{u.TxPos}");
            var second = BitcoinTransactionService.OrderUtxosForSelection(b, 50_000, null, true).Select(u => $"{u.TxHash}:{u.TxPos}");

            Assert.Equal(first, second); // FIND-028: retries reproduce the same selection
        }

        // ── "Can this signed tx still confirm" (pure) ───────────────────────────────────────────

        [Fact]
        public void Spend_AllUnspent_NotSpent()
        {
            var verdict = BitcoinTransactionService.ClassifyOutpointSpends(new[] { "t:0", "t:1" }, new HashSet<string> { "t:0", "t:1" }, new HashSet<string>(), new HashSet<string> { "t:0", "t:1" });
            Assert.Equal(BitcoinTransactionService.OutpointSpendVerdict.NotSpentByConfirmed, verdict);
        }

        [Fact]
        public void Spend_MissingOnlyBecauseAMempoolTxSpendsIt_NotDead()
        {
            // The double-payout case: the spender can still be evicted or replaced, and the signed tx confirm.
            var verdict = BitcoinTransactionService.ClassifyOutpointSpends(new[] { "t:0", "t:1" }, new HashSet<string>(), new HashSet<string> { "t:0", "t:1" }, new HashSet<string> { "t:0", "t:1" });
            Assert.Equal(BitcoinTransactionService.OutpointSpendVerdict.NotSpentByConfirmed, verdict);
        }

        [Fact]
        public void Spend_OneInputSpentByConfirmedTx_Dead()
        {
            // Partial overlap is enough: a tx whose input is gone for good can never confirm.
            var verdict = BitcoinTransactionService.ClassifyOutpointSpends(new[] { "t:0", "t:1" }, new HashSet<string> { "t:1" }, new HashSet<string>(), new HashSet<string> { "t:0", "t:1" });
            Assert.Equal(BitcoinTransactionService.OutpointSpendVerdict.SpentByConfirmed, verdict);
        }

        [Fact]
        public void Spend_MempoolUnreadable_Inconclusive()
        {
            var verdict = BitcoinTransactionService.ClassifyOutpointSpends(new[] { "t:0" }, new HashSet<string>(), null, new HashSet<string> { "t:0" });
            Assert.Equal(BitcoinTransactionService.OutpointSpendVerdict.Inconclusive, verdict);
        }

        // ── Validator reclaim eligibility (pure) ────────────────────────────────────────────────

        private static VBTCWithdrawalRequest Row(bool completed = false, VBTCWithdrawalStatus status = VBTCWithdrawalStatus.Requested) =>
            new VBTCWithdrawalRequest { IsCompleted = completed, Status = status, TransactionHash = "h", SmartContractUID = "c" };

        [Fact]
        public void Reclaim_NoRow_NeverReclaimed()
        {
            // Bridge exits have no withdrawal row; their coins are never taken back.
            Assert.False(FrostStartup.IsPinReclaimEligible(null, 0, 100_000).Eligible);
        }

        [Fact]
        public void Reclaim_CompletedWithdrawal_NeverReclaimed()
        {
            // Its COMPLETE is mined: knocking out its tx would leave it finalized but unpaid.
            Assert.False(FrostStartup.IsPinReclaimEligible(Row(completed: true, status: VBTCWithdrawalStatus.Completed), 0, 100_000).Eligible);
            Assert.False(FrostStartup.IsPinReclaimEligible(Row(status: VBTCWithdrawalStatus.Completed), 0, 100_000).Eligible);
        }

        [Fact]
        public void Reclaim_CancelledWithdrawal_AtOnce()
        {
            // Its escrow was refunded, so its transaction must never pay: the next withdrawal that spends these
            // coins makes sure it cannot. No grace period.
            var now = 100_000L;
            var cancelled = Row(completed: true, status: VBTCWithdrawalStatus.Cancelled);
            Assert.True(FrostStartup.IsPinReclaimEligible(cancelled, now, now).Eligible);
        }

        [Fact]
        public void Reclaim_WithinGrace_NotYet()
        {
            var now = 100_000L;
            Assert.False(FrostStartup.IsPinReclaimEligible(Row(), now - FrostStartup.RECLAIM_GRACE_SECONDS + 1, now).Eligible);
            Assert.True(FrostStartup.IsPinReclaimEligible(Row(), now - FrostStartup.RECLAIM_GRACE_SECONDS, now).Eligible);
        }

        // ── Validator signing tracker, concurrency mode ─────────────────────────────────────────

        private const string ScUID = "vbtc-contract-C";
        private static readonly List<string> Tx1 = new() { "txid1:0", "txid1:1" };

        [Fact]
        public void Tracker_Active_DisjointTxForDifferentWithdrawal_Allowed()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");

            var (blocked, reason) = FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w2", 0, "bb", null, new List<string> { "txid9:0" });

            Assert.False(blocked, reason);
        }

        [Fact]
        public void Tracker_Active_TakingALiveWithdrawalsCoin_Refused()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");

            var (blocked, reason) = FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w2", 0, "bb", null, new List<string> { "txid1:1", "txid9:0" });

            Assert.True(blocked);
            Assert.Contains(FrostWithdrawalSigningTracker.PinMarker, reason);
            Assert.Contains("txid1:1", reason);
        }

        [Fact]
        public void Tracker_Active_TakingAReclaimablePinsCoin_Allowed()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");

            var (blocked, reason) = FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w2", 0, "bb", null,
                new List<string> { "txid1:1" }, new HashSet<string> { "w1" });

            Assert.False(blocked, reason);
        }

        [Fact]
        public void Tracker_Active_ReclaimOfOnePinDoesNotCoverAnother()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w3", "s3", 0, "cc", new List<string> { "txid3:0" }, "btc3");

            var (blocked, _) = FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w2", 0, "bb", null,
                new List<string> { "txid1:0", "txid3:0" }, new HashSet<string> { "w1" });

            Assert.True(blocked);
        }

        [Fact]
        public void Tracker_Active_UnannouncedInputsRefusedWhileOthersArePinned()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");

            var (blocked, _) = FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w2", 0, "bb");

            Assert.True(blocked);
        }

        [Fact]
        public void Tracker_Active_EachWithdrawalKeepsItsOwnPin()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w2", "s1", 0, "bb", new List<string> { "txid2:0" }, "btc2");

            var pins = FrostWithdrawalSigningTracker.GetContractPins(ScUID);
            Assert.Equal(2, pins.Count);

            FrostWithdrawalSigningTracker.ClearContractPin(ScUID, "w1", "test: confirmed");
            var left = Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(ScUID));
            Assert.Equal("w2", left.WithdrawalRequestHash);
        }

        [Fact]
        public void Tracker_Legacy_LatestSigningReplacesThePin()
        {
            ConcurrencyOff();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w2", "s1", 0, "bb", new List<string> { "txid1:0", "txid5:0" }, "btc2");

            var pin = Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(ScUID));
            Assert.Equal("w2", pin.WithdrawalRequestHash);
        }

        [Fact]
        public void Tracker_GetOverlappingPins_OnlyOtherWithdrawalsSharingACoin()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w2", "s1", 0, "bb", new List<string> { "txid2:0" }, "btc2");

            var overlapping = FrostWithdrawalSigningTracker.GetOverlappingPins(ScUID, "w2", new List<string> { "TXID1:1", "txid2:0" });

            var only = Assert.Single(overlapping);
            Assert.Equal("w1", only.WithdrawalRequestHash);
        }

        /// <summary>
        /// C-048: a contract pin (and every rival pin on its coins) was released as soon as Electrum said the pinned
        /// transaction was in a block - first one server's word, then two hosts', but hosts are not authenticated, so a
        /// path to them could speak for any of them and free the coins while the pinned transaction was unconfirmed. Electrum
        /// is no longer asked, at any height: only a confirmed spend proven to the attested headers releases a pin.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APin_IsNeverReleasedOnElectrumsWord(bool headersAttested)
        {
            ConcurrencyOn();
            var priorServers = Globals.ClientSettings;
            var priorQuery = BitcoinTransactionService.QueryConfirms;
            var priorRecord = Globals.BitcoinAttestationRecordHeight;
            var asked = 0;
            try
            {
                Globals.BitcoinAttestationRecordHeight = headersAttested ? 1 : long.MaxValue;
                FrostWithdrawalSigningTracker.ResetForTests();
                Assert.True(FrostWithdrawalSigningTracker.RestorePin(ScUID, "w1", "btcA", new List<string> { "c1:0" }, TimeUtil.GetTime()));
                Assert.True(FrostWithdrawalSigningTracker.RestorePin(ScUID, "w2", "btcB", new List<string> { "c1:0" }, TimeUtil.GetTime()));
                Globals.ClientSettings = new List<VerifiedXCore.Bitcoin.ElectrumX.ClientSettings>
                {
                    new() { Host = $"a-{Guid.NewGuid():N}", Port = 50002, UseSsl = true },
                    new() { Host = $"b-{Guid.NewGuid():N}", Port = 50002, UseSsl = true },
                    new() { Host = $"c-{Guid.NewGuid():N}", Port = 50002, UseSsl = true },
                };
                BitcoinTransactionService.QueryConfirms = (_, _) => { asked++; return Task.FromResult((true, 6)); };   // every host: "in a block"

                await FrostStartup.TryReleaseContractPinIfObservedOnChain(ScUID);

                Assert.Equal(2, FrostWithdrawalSigningTracker.GetContractPins(ScUID).Count(p => p.WithdrawalRequestHash is "w1" or "w2"));
                Assert.Equal(0, asked);
            }
            finally
            {
                BitcoinTransactionService.QueryConfirms = priorQuery;
                Globals.ClientSettings = priorServers;
                Globals.BitcoinAttestationRecordHeight = priorRecord;
            }
        }

        [Fact]
        public void Tracker_RestorePin_NeverReplacesALivePin()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");

            Assert.False(FrostWithdrawalSigningTracker.RestorePin(ScUID, "w1", "stale", new List<string> { "old:0" }, 1));
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(ScUID, "w9", "btc9", new List<string> { "txid9:0" }, 12345));

            var restored = FrostWithdrawalSigningTracker.GetContractPins(ScUID).Single(p => p.WithdrawalRequestHash == "w9");
            Assert.Equal(12345, restored.PinnedAt); // grace is measured from the original signing
            Assert.Equal("btc1", FrostWithdrawalSigningTracker.GetContractPins(ScUID).Single(p => p.WithdrawalRequestHash == "w1").BtcTxId);
        }

        [Fact]
        public void Tracker_ForgetDeadTransaction_AllowsAReplacementNow()
        {
            // Once the old tx is proven dead (confirmed conflict), the same withdrawal may sign a new tx at once
            // instead of waiting out the 24h in-memory record.
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RecordSigningCompleted(ScUID, "w1", "s0", 0, "aa", Tx1, "btc1");
            Assert.True(FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w1", 0, "bb").Blocked);

            FrostWithdrawalSigningTracker.ForgetDeadTransaction(ScUID, "w1", "test: conflicted by a confirmed tx");

            Assert.False(FrostWithdrawalSigningTracker.CheckWithdrawalSigning(ScUID, "w1", 0, "bb", null, new List<string> { "txid9:0" }).Blocked);
            Assert.Empty(FrostWithdrawalSigningTracker.GetContractPins(ScUID));
        }

        [Fact]
        public void Tracker_HasSignedTransaction_SeesEveryPinnedWithdrawal()
        {
            ConcurrencyOn();
            FrostWithdrawalSigningTracker.RestorePin(ScUID, "w7", "btc7", new List<string> { "txid7:0" }, 1);

            Assert.True(FrostWithdrawalSigningTracker.HasSignedTransaction(ScUID, "w7"));
        }
    }
}
