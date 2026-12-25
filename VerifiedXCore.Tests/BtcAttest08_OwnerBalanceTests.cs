using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Bitcoin facts in consensus, part 8: what a vault owner can spend (docs/PLAN-vBTC-Bitcoin-Attestation.md, 4.2 and 6).
    ///
    /// A vault owner's balance is its vault's Bitcoin plus its ledger. The Bitcoin part used to be an Electrum answer,
    /// which a block cannot be judged by, so block validation took the producer's word for every owner debit: a
    /// validator that won a block could spend vBTC its vault did not hold. For a vault the chain watches, the Bitcoin
    /// part is now the attested coins in state. Every test here judges transactions as block validation does
    /// (VerifyTX with the block's height) and applies them with UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BtcAttest08_OwnerBalanceTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly V _holder = NewKey();

        public BtcAttest08_OwnerBalanceTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
        }

        private static long Tip => Globals.LastBlock.Height;

        /// <summary>A Bitcoin payment to the vault, mined, buried, reported by the validators and applied.</summary>
        private async Task<BtcTx> Deposit(NBitcoin.Script vault, long sats)
        {
            var tx = Pay(vault, sats);
            await Report(_btc.Mine(tx));
            return tx;
        }

        private async Task Report(long bitcoinHeight)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, 0));
            await Apply(Tip + 1, Signed(report));
        }

        /// <summary>
        /// A vault coin spent by a transaction of exactly 64 bytes (its key holders can make one; a miner takes it
        /// directly). The scanner used to report it as an event and every verifier refused the report, so nothing of
        /// that Bitcoin block, or of any after it, was ever recorded for any vault. It is now proven and recorded like
        /// any other spend (second path audit, 14 October 2026).
        /// </summary>
        [Fact]
        public async Task A64ByteSpendOfAVaultCoin_IsReportedAndRecorded()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var first = await Deposit(vault.Script, 100_000);
            Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid)!.HeldSats);

            var small = Pay(new[] { new OutPoint(first.GetHash(), 0) }, (new NBitcoin.Script(new byte[] { 0x51, 0x51, 0x51, 0x51 }), 90_000));
            Assert.Equal(64, small.WithOptions(NBitcoin.TransactionOptions.None).GetSerializedSize());
            var second = Pay(vault.Script, 40_000);
            await Report(_btc.Mine(small, second));

            // The block was reported: the deposit in it is credited, and the chain's view of Bitcoin has moved past it.
            Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(Outpoint(second, 0))!.Status);
            // And the 64-byte spend is recorded: the coin it took is no longer counted as held.
            Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Coin(Outpoint(first, 0))!.Status);
            Assert.Equal(40_000, BtcAttestStore.Total(vault.Uid)!.HeldSats);
        }

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private VfxTx Transfer(string vault, decimal amount, V? from = null, V? to = null) =>
            SignedBy(from ?? Minter, (to ?? _holder).Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = (from ?? Minter).Address, ToAddress = (to ?? _holder).Address, Amount = amount });

        private VfxTx Withdrawal(string vault, decimal amount, V? from = null) =>
            SignedBy(from ?? Minter, (from ?? Minter).Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") });

        private VfxTx BridgeLock(string vault, decimal amount, V? from = null) =>
            SignedBy(from ?? Minter, (from ?? Minter).Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = Guid.NewGuid().ToString("N"), Amount = amount, AmountSats = (long)(amount * 100_000_000M), EvmDestination = "0x" + new string('a', 40) });

        private async Task InBlock(VfxTx tx, bool accepted, string? because = null)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            if (accepted) Assert.True(ok, why);
            else
            {
                Assert.False(ok, "accepted in a block");
                if (because != null) Assert.Contains(because, why);
            }
        }

        // ── Deposit maturity (#652, #648) ───────────────────────────────────────────────────────────────────

        private const long Btc = 100_000_000L;

        /// <summary>Reports Bitcoin blocks, each with a small deposit, until the chain's events-through height has moved past <paramref name="bitcoinHeight"/>.</summary>
        private async Task MoveBitcoinPast(NBitcoin.Script vault, long bitcoinHeight)
        {
            while (BtcAttestStore.GetMeta()!.EventsThroughHeight < bitcoinHeight)
                await Deposit(vault, 1_000);
        }

        /// <summary>
        /// A deposit was spendable once buried under the usual depth, whatever its size, so for a large one a Bitcoin double
        /// spend deeper than that was worth more than it cost, and other holders carried the loss. From
        /// DepositMaturityHeight a block that credits vaults more than 10 BTC is spendable only deeper: 12 blocks up to 100
        /// BTC. The coin counts as held at once; its owner can transfer, withdraw or lock it only once it is deep enough.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALargeDeposit_IsSpendableOnlyOnceBuriedDeepEnoughForItsValue(bool fromTheHeight)
        {
            var prior = Globals.DepositMaturityHeight;
            Globals.DepositMaturityHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = _btc.Mine(Pay(vault.Script, 50 * Btc));
                await Report(at);
                Assert.Equal(50 * Btc, BtcAttestStore.Total(vault.Uid).HeldSats);            // held, and backing its vBTC, at once
                var coin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(at).Transactions[1].GetHash().ToString(), 0))!;
                Assert.Equal(12, BtcDepositMaturity.RequiredDepth(coin));                        // 50 BTC in one block

                if (!fromTheHeight)
                {
                    Assert.Equal(50M, BtcAttestBalance.DepositBtc(vault.Uid));
                    await InBlock(Transfer(vault.Uid, 1M), accepted: true);
                    return;
                }
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault.Uid));
                await InBlock(Transfer(vault.Uid, 1M), accepted: false, "Insufficient vBTC balance");
                await InBlock(Withdrawal(vault.Uid, 1M), accepted: false);
                await InBlock(BridgeLock(vault.Uid, 1M), accepted: false);
                // A young coin is the vault's all the same: it is no shortfall, and withdrawals are not cut for it.
                Assert.Equal(0, BtcWithdrawals.ShortfallShare(vault.Uid, 1_000_000, Tip + 1));

                await MoveBitcoinPast(vault.Script, at + 12 - BtcAttestRules.Depth);
                Assert.True(BtcAttestBalance.DepositBtc(vault.Uid) >= 50M);
                await InBlock(Transfer(vault.Uid, 1M), accepted: true);
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        /// <summary>An ordinary deposit waits no longer than it did; one split into many outputs waits as the whole it is.</summary>
        [Fact]
        public async Task ASmallDeposit_IsSpendableAtOnce_AndASplitOneWaitsAsTheWhole()
        {
            var prior = Globals.DepositMaturityHeight;
            Globals.DepositMaturityHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1 * Btc);
                Assert.Equal(1M, BtcAttestBalance.DepositBtc(vault.Uid));
                await InBlock(Transfer(vault.Uid, 1M), accepted: true);

                var split = _btc.Mine(Pay(null, Enumerable.Range(0, 20).Select(_ => (vault.Script, 1 * Btc)).ToArray()));
                await Report(split);
                Assert.Equal(20 * Btc, BtcDepositMaturity.BlockCreditSats(split));
                Assert.Equal(21 * Btc, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(1M, BtcAttestBalance.DepositBtc(vault.Uid));                     // the twenty wait together
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        /// <summary>A coinbase output to a vault waits Bitcoin's own 100 blocks before its owner can spend it, as it must before it can be spent at all.</summary>
        [Fact]
        public async Task ACoinbaseDeposit_IsSpendableOnlyAfter100Blocks()
        {
            var prior = Globals.DepositMaturityHeight;
            Globals.DepositMaturityHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = _btc.MineWithCoinbase(new[] { (vault.Script, 1 * Btc) });
                await Report(at);
                Assert.Equal(1 * Btc, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault.Uid));
                await MoveBitcoinPast(vault.Script, at + 99 - BtcAttestRules.Depth);
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault.Uid) - BtcAttestStore.Total(vault.Uid).HeldSats / (decimal)Btc + 1M);
                await MoveBitcoinPast(vault.Script, at + 100 - BtcAttestRules.Depth);
                Assert.Equal(BtcAttestStore.Total(vault.Uid).HeldSats / (decimal)Btc, BtcAttestBalance.DepositBtc(vault.Uid));
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        /// <summary>
        /// A coin the vault's own signers made (a withdrawal's change, a sweep) cannot be double spent by anybody outside:
        /// it counts at the usual depth whatever its size, and it does not count toward what its block credited.
        /// </summary>
        [Fact]
        public async Task TheVaultsOwnChange_IsSpendableAtOnce_AndIsNoCredit()
        {
            var prior = Globals.DepositMaturityHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var big = await Deposit(vault.Script, 60 * Btc);                              // credited before the height
                Globals.DepositMaturityHeight = Tip + 1;
                var at = _btc.Mine(Pay(new[] { new OutPoint(big.GetHash(), 0) }, (Elsewhere(), 1 * Btc), (vault.Script, 59 * Btc - 10_000)));
                await Report(at);
                var change = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(at).Transactions[1].GetHash().ToString(), 1))!;
                Assert.True(change.VaultMade);
                Assert.True(change.CreditedAtVfxHeight > 0);
                Assert.Equal(0, BtcDepositMaturity.BlockCreditSats(at));
                Assert.Equal((59 * Btc - 10_000) / (decimal)Btc, BtcAttestBalance.DepositBtc(vault.Uid));
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        /// <summary>
        /// Change made by the vault's own transaction from a deposit that is still waiting waits as that deposit would have:
        /// a withdrawal paid from a young 2,000 BTC coin does not turn the rest of it into change its owner can spend at once.
        /// </summary>
        [Fact]
        public async Task ChangeMadeFromAYoungDeposit_WaitsAsTheDepositWould()
        {
            var prior = Globals.DepositMaturityHeight;
            Globals.DepositMaturityHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var big = Pay(vault.Script, 2_000 * Btc);
                var at = _btc.Mine(big);
                await Report(at);
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault.Uid));

                var spend = _btc.Mine(Pay(new[] { new OutPoint(big.GetHash(), 0) }, (Elsewhere(), 1 * Btc), (vault.Script, 1_999 * Btc - 10_000)));
                await Report(spend);
                var change = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(spend).Transactions[1].GetHash().ToString(), 1))!;
                Assert.True(change.VaultMade);
                Assert.Equal(at + BtcDepositMaturity.MostRequired, BtcDepositMaturity.SpendableFrom(change));
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault.Uid));                      // still waiting, as the deposit would
                await InBlock(Transfer(vault.Uid, 1M), accepted: false, "Insufficient vBTC balance");
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        /// <summary>
        /// A block's credits are complete only once all of it is applied. One block: a 1 BTC deposit, its spend back to the
        /// vault, a 2,000 BTC deposit, and that one's spend back to the vault. Both changes wait as a 2,000 BTC block's coins
        /// do, the first too, though it was made before the large deposit was counted.
        /// </summary>
        [Fact]
        public async Task ChangeMadeInTheSameBlockAsALargeDeposit_WaitsAsThatBlocksCreditsAsk()
        {
            var prior = Globals.DepositMaturityHeight;
            Globals.DepositMaturityHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var a = Pay(vault.Script, 1 * Btc);
                var b = Pay(new[] { new OutPoint(a.GetHash(), 0) }, (Elsewhere(), 10_000), (vault.Script, 1 * Btc - 20_000));
                var c = Pay(vault.Script, 2_000 * Btc);
                var d = Pay(new[] { new OutPoint(c.GetHash(), 0) }, (Elsewhere(), 10_000), (vault.Script, 2_000 * Btc - 20_000));
                var at = _btc.Mine(a, b, c, d);
                await Report(at);

                Assert.Equal(2_001 * Btc, BtcDepositMaturity.BlockCreditSats(at));
                foreach (var change in new[] { b, d })
                {
                    var coin = BtcAttestStore.Coin(Outpoint(change, 1))!;
                    Assert.True(coin.VaultMade);
                    Assert.Equal(at + BtcDepositMaturity.MostRequired, BtcDepositMaturity.SpendableFrom(coin));
                }
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault.Uid));
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        /// <summary>
        /// A backfill can add to an older block's credits after change was made from that block's deposits: the change's
        /// wait is worked out when read, so it grows with them. Block H pays vault A 100 BTC and an address that is not a
        /// vault yet 1,000 BTC; a later block spends A's deposit back to A; then the address becomes vault B and its backfill
        /// credits H with the 1,000 BTC.
        /// </summary>
        [Fact]
        public async Task ChangeFromAnOlderBlock_WaitsLongerWhenABackfillAddsToThatBlocksCredits()
        {
            var prior = Globals.DepositMaturityHeight;
            Globals.DepositMaturityHeight = 1;
            try
            {
                await Start();
                var a = await CreateVault(H1 + 1);
                var bAddress = NewTaprootAddress();
                var deposit = Pay(a.Script, 100 * Btc);
                var h = _btc.Mine(deposit, Pay(ScriptOf(bAddress), 1_000 * Btc));
                await Report(h);
                Assert.Equal(100 * Btc, BtcDepositMaturity.BlockCreditSats(h));

                var j = _btc.Mine(Pay(new[] { new OutPoint(deposit.GetHash(), 0) }, (Elsewhere(), 1 * Btc), (a.Script, 99 * Btc - 10_000)));
                await Report(j);
                var change = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(j).Transactions[1].GetHash().ToString(), 1))!;
                Assert.True(change.VaultMade);
                Assert.Equal(h + 12, BtcDepositMaturity.SpendableFrom(change));                // 100 BTC in H: twelve blocks

                var b = await CreateVault(Tip + 1, bAddress);
                Assert.True(BtcAttestStore.ScriptRowForVault(b.Uid)!.WatchFromBitcoinHeight <= h);
                await Apply(Tip + 1, Signed(Assert.Single(BtcBlockScanner.BuildBackfill(_btc.Block(h), h, b.Uid, 0))));
                Assert.Equal(1_100 * Btc, BtcDepositMaturity.BlockCreditSats(h));
                Assert.Equal(h + BtcDepositMaturity.MostRequired, BtcDepositMaturity.SpendableFrom(BtcAttestStore.Coin(change.Outpoint)!));
            }
            finally { Globals.DepositMaturityHeight = prior; }
        }

        private VaultCoinRow DepositCoin(long bitcoinHeight) =>
            BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(bitcoinHeight).Transactions[1].GetHash().ToString(), 0))!;

        /// <summary>
        /// From DepthAtCreditHeight a large block is counted with the large blocks before it, as one reorganisation would undo
        /// them together: 60 BTC and then 60 BTC seven blocks later is 120 BTC, which asks 36 blocks, less the seven between.
        /// An ordinary block after them waits the usual depth. Below the height each large block is judged alone.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ADepositSplitOverLargeBlocks_WaitsAsMadeInOne_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, fromTheHeight ? 1 : long.MaxValue);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var first = _btc.Mine(Pay(vault.Script, 60 * Btc));
                await Report(first);
                var second = _btc.Mine(Pay(vault.Script, 60 * Btc));
                await Report(second);
                var small = _btc.Mine(Pay(vault.Script, 1 * Btc));
                await Report(small);

                Assert.Equal(12, BtcDepositMaturity.RequiredDepth(DepositCoin(first)));
                Assert.Equal(fromTheHeight ? 36 - (int)(second - first) : 12, BtcDepositMaturity.RequiredDepth(DepositCoin(second)));
                Assert.Equal(fromTheHeight ? 36 - (int)(second - first) : 0, DepositCoin(second).RequiredDepthAtCredit);
                Assert.Equal(BtcAttestRules.Depth, BtcDepositMaturity.RequiredDepth(DepositCoin(small)));   // never held up by others
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }

        /// <summary>
        /// From DepthAtCreditHeight a coin's depth is fixed when it is credited: a backfill that adds to its block's credits
        /// later (the scenario above) does not make it, or change made from it, young again. The backfilled coin waits as its
        /// block's credits ask when it is credited.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ABackfillDoesNotMakeACreditedCoinYoungAgain()
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                var a = await CreateVault(H1 + 1);
                var bAddress = NewTaprootAddress();
                var deposit = Pay(a.Script, 100 * Btc);
                var h = _btc.Mine(deposit, Pay(ScriptOf(bAddress), 1_000 * Btc));
                await Report(h);
                var j = _btc.Mine(Pay(new[] { new OutPoint(deposit.GetHash(), 0) }, (Elsewhere(), 1 * Btc), (a.Script, 99 * Btc - 10_000)));
                await Report(j);
                var change = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(j).Transactions[1].GetHash().ToString(), 1))!;
                Assert.Equal(h + 12, BtcDepositMaturity.SpendableFrom(change));

                var b = await CreateVault(Tip + 1, bAddress);
                await Apply(Tip + 1, Signed(Assert.Single(BtcBlockScanner.BuildBackfill(_btc.Block(h), h, b.Uid, 0))));
                Assert.Equal(1_100 * Btc, BtcDepositMaturity.BlockCreditSats(h));
                Assert.Equal(h + 12, BtcDepositMaturity.SpendableFrom(BtcAttestStore.Coin(change.Outpoint)!));     // unchanged
                Assert.Equal(12, BtcDepositMaturity.RequiredDepth(BtcAttestStore.Coin(BtcAttestStore.OutpointKey(deposit.GetHash().ToString(), 0))!));
                var backfilled = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(h).Transactions[2].GetHash().ToString(), 0))!;
                Assert.Equal(BtcDepositMaturity.MostRequired, backfilled.RequiredDepthAtCredit);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }

        /// <summary>Every copy of a coin row carries every field: a field one of them leaves out is lost the first time the coin changes.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryCopyOfACoinRow_CarriesEveryField()
        {
            var original = new VaultCoinRow
            {
                Outpoint = "o", SmartContractUID = "v", ValueSats = 7, Status = VaultCoinStatus.Pinned, CreatedInHeight = 9, IsCoinbase = true,
                SpentByTxid = "s", SpentInHeight = 11, PinnedToRef = "p", AlsoPinnedTo = new List<string> { "q" }, FreeOf = "f", ScriptHex = "h",
                LastModifiedHeight = 13, CreditedAtVfxHeight = 15, VaultMade = true,
            };
            foreach (var (type, name) in new[] { (typeof(BtcAttestApply), "Clone"), (typeof(BtcWithdrawals), "Copy") })
            {
                var copy = (VaultCoinRow)type.GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, new[] { typeof(VaultCoinRow) })!.Invoke(null, new object[] { original })!;
                foreach (var property in typeof(VaultCoinRow).GetProperties().Where(p => p.Name != nameof(VaultCoinRow.FreeOf))) // FreeOf is set from the status on save
                    Assert.True(JsonConvert.SerializeObject(property.GetValue(original)) == JsonConvert.SerializeObject(property.GetValue(copy)), $"{type.Name}.{name} leaves out {property.Name}");
            }
        }

        [Fact]
        public async Task ABlock_CannotCarryAnOwnerSpendingMoreThanTheVaultHolds()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            Assert.True(BtcAttestBalance.IsAttestedVault(vault.Uid));
            Assert.Equal(Minter.Address, SmartContractStateTrei.GetSmartContractState(vault.Uid)!.OwnerAddress);
            await Deposit(vault.Script, 150_000);
            Assert.Equal(0.0015M, BtcAttestBalance.DepositBtc(vault.Uid));

            // An Electrum server that would say the vault holds 10 BTC: nobody asks it, in any mode.
            using var electrum = new FakeElectrum(("a", true, 10M));

            await InBlock(Transfer(vault.Uid, 0.0015M), accepted: true);
            await InBlock(Transfer(vault.Uid, 0.00150001M), accepted: false, "Insufficient vBTC balance");
            await InBlock(Transfer(vault.Uid, 5M), accepted: false, "Insufficient vBTC balance");

            // The same answers at admission and in a block proposal.
            Assert.True((await TransactionValidatorService.VerifyTX(Transfer(vault.Uid, 0.0015M))).Item1);
            Assert.False((await TransactionValidatorService.VerifyTX(Transfer(vault.Uid, 0.00150001M))).Item1);
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                Assert.False((await TransactionValidatorService.VerifyTX(Transfer(vault.Uid, 0.00150001M))).Item1);
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                Assert.False((await TransactionValidatorService.VerifyTX(Transfer(vault.Uid, 0.00150001M))).Item1);
            Assert.Empty(electrum.Asked);
        }

        [Fact]
        public async Task EveryKindOfOwnerDebit_IsJudgedInTheBlock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 150_000);
            using var electrum = new FakeElectrum(("a", true, 10M));

            await InBlock(Withdrawal(vault.Uid, 0.001M), accepted: true);
            await InBlock(Withdrawal(vault.Uid, 0.002M), accepted: false, "Insufficient vBTC balance");
            await InBlock(BridgeLock(vault.Uid, 0.001M), accepted: true);
            await InBlock(BridgeLock(vault.Uid, 0.002M), accepted: false, "Insufficient vBTC balance");
            await InBlock(SignedBy(Minter, _holder.Address, TransactionType.TKNZ_TX,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = _holder.Address, Amount = 0.002M }), accepted: false, "Insufficient vBTC balance");

            // The shapes that draw on several vaults in one transaction: each vault is judged on its own.
            var second = await CreateVault(Tip + 1);
            await Deposit(second.Script, 60_000);
            var priorGate = Globals.V2TransferMultiHeight;
            Globals.V2TransferMultiHeight = 1;
            try
            {
                VfxTx MultiTransfer(decimal fromFirst, decimal fromSecond) => SignedBy(Minter, _holder.Address, TransactionType.VBTC_V2_TRANSFER, new
                {
                    Function = VBTCService.MultiTransferFunction, FromAddress = Minter.Address, ToAddress = _holder.Address, TotalAmount = fromFirst + fromSecond,
                    Inputs = new[] { new { SCUID = vault.Uid, Amount = fromFirst }, new { SCUID = second.Uid, Amount = fromSecond } },
                });
                await InBlock(MultiTransfer(0.0015M, 0.0006M), accepted: true);
                await InBlock(MultiTransfer(0.0015M, 0.0007M), accepted: false, "Insufficient vBTC balance");
                await InBlock(MultiTransfer(0.0016M, 0.0001M), accepted: false, "Insufficient vBTC balance");

                VfxTx MultiWithdrawal(decimal fromFirst, decimal fromSecond) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, new
                {
                    Function = VBTCService.MultiWithdrawalFunction, RequestorAddress = Minter.Address, BTCAddress = BtcDest, TotalAmount = fromFirst + fromSecond, FeeRate = 10,
                    UniqueId = Guid.NewGuid().ToString("N"),
                    Inputs = new[] { new { SCUID = vault.Uid, Amount = fromFirst }, new { SCUID = second.Uid, Amount = fromSecond } },
                });
                await InBlock(MultiWithdrawal(0.0015M, 0.0006M), accepted: true);
                await InBlock(MultiWithdrawal(0.0015M, 0.0007M), accepted: false, "Insufficient vBTC balance");
            }
            finally { Globals.V2TransferMultiHeight = priorGate; }
            Assert.Empty(electrum.Asked);
        }

        [Fact]
        public async Task TheOwnersBalance_FollowsWhatBitcoinHolds()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);

            // A payment to the vault that is mined but not yet buried and reported counts for nothing.
            var first = Pay(vault.Script, 150_000);
            var at = _btc.Mine(first);
            await InBlock(Transfer(vault.Uid, 0.0001M), accepted: false, "Insufficient vBTC balance");
            await Report(at);
            await InBlock(Transfer(vault.Uid, 0.0015M), accepted: true);

            // The owner sends 0.001 to a holder: 0.0005 is left to the owner, 0.001 is the holder's.
            await Apply(Tip + 1, Transfer(vault.Uid, 0.001M));
            await InBlock(Transfer(vault.Uid, 0.0005M), accepted: true);
            await InBlock(Transfer(vault.Uid, 0.00050001M), accepted: false, "Insufficient vBTC balance");
            await InBlock(Transfer(vault.Uid, 0.001M, from: _holder, to: Minter), accepted: true);
            await InBlock(Transfer(vault.Uid, 0.00100001M, from: _holder, to: Minter), accepted: false);

            // A second deposit raises the owner's figure, and only the owner's.
            await Deposit(vault.Script, 50_000);
            await InBlock(Transfer(vault.Uid, 0.001M), accepted: true);
            await InBlock(Transfer(vault.Uid, 0.00100001M), accepted: false);
            await InBlock(Transfer(vault.Uid, 0.00100001M, from: _holder, to: Minter), accepted: false);

            // Bitcoin leaves the vault: the first coin is spent, 0.0004 comes back as change. The vault now holds
            // 0.0009 against the holder's 0.001, so the owner has nothing to spend.
            var spend = Pay(new[] { new OutPoint(first, 0) }, (Elsewhere(), 110_000), (vault.Script, 40_000));
            await Report(_btc.Mine(spend));
            Assert.Equal(0.0009M, BtcAttestBalance.DepositBtc(vault.Uid));
            await InBlock(Transfer(vault.Uid, 0.00000001M), accepted: false, "Insufficient vBTC balance");
        }

        [Fact]
        public async Task TwoOwnerDebitsInOneBlock_AreAddedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 150_000);

            // Each is within the balance on its own; block validation checks each against the state before the block.
            var one = Transfer(vault.Uid, 0.001M);
            var two = BridgeLock(vault.Uid, 0.001M);
            await InBlock(one, accepted: true);
            await InBlock(two, accepted: true);

            // The block's debit guard is where they are added up. It used to leave owners out: their balance was not in state.
            var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
            Assert.True(SameBlockDebitGuard.TryRegister(one, block).Ok);
            var (ok, why) = SameBlockDebitGuard.TryRegister(two, block);
            Assert.False(ok);
            Assert.Contains(Minter.Address, why);

            var within = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
            Assert.True(SameBlockDebitGuard.TryRegister(Transfer(vault.Uid, 0.001M), within).Ok);
            Assert.True(SameBlockDebitGuard.TryRegister(BridgeLock(vault.Uid, 0.0005M), within).Ok);
        }

        /// <summary>
        /// From the height a holder's balance on a watched vault is nothing or at least the vault's smallest position: one
        /// satoshi to each of 100,000 new addresses filled the holder limit for the price of fees, and no new address could
        /// be paid on the vault again. A holder moves at least the minimum or all it has and keeps nothing or at least the
        /// minimum; the owner's transfers move at least the minimum. Judged by the block's debit guard (block validation,
        /// the producer and admission), on what the block's earlier debits leave.
        /// </summary>
        [Fact]
        public async Task AWatchedVaultsPositions_AreNothingOrAtLeastTheMinimum()
        {
            var gate = Globals.VaultMinimumPositionHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 150_000);
                var other = NewKey();
                (bool Ok, string Why) InBlockGuard(params VfxTx[] txs)
                {
                    var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                    (bool, string) last = (true, "");
                    foreach (var tx in txs) { last = SameBlockDebitGuard.TryRegister(tx, block); if (!last.Item1) break; }
                    return last;
                }

                // Before the height a satoshi moves as it did.
                Globals.VaultMinimumPositionHeight = long.MaxValue;
                Assert.True(InBlockGuard(Transfer(vault.Uid, 0.00000001M)).Ok);

                Globals.VaultMinimumPositionHeight = H1;
                // The owner makes positions of at least the minimum, in a block and at admission alike.
                var dust = Transfer(vault.Uid, 0.00005M);
                var (ok, why) = InBlockGuard(dust);
                Assert.False(ok);
                Assert.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, why);
                Assert.False(SameBlockDebitGuard.CheckAgainstPending(dust, Array.Empty<VfxTx>()).Ok);
                // Its own withdrawals and locks are not held to it: what comes back to the owner makes no new position.
                Assert.True(InBlockGuard(Withdrawal(vault.Uid, 0.00005M)).Ok);
                Assert.True(InBlockGuard(BridgeLock(vault.Uid, 0.00005M)).Ok);

                await InBlock(Transfer(vault.Uid, 0.0003M), accepted: true);
                await Apply(Tip + 1, Transfer(vault.Uid, 0.0003M));

                // A holder of 0.0003: less than the minimum and not all of it, or leaving less than the minimum, is refused,
                // for a transfer, a withdrawal and a lock alike.
                Assert.False(InBlockGuard(Transfer(vault.Uid, 0.00005M, from: _holder, to: other)).Ok);
                Assert.False(InBlockGuard(Transfer(vault.Uid, 0.00025M, from: _holder, to: other)).Ok);
                Assert.False(InBlockGuard(Withdrawal(vault.Uid, 0.00005M, from: _holder)).Ok);
                Assert.False(InBlockGuard(BridgeLock(vault.Uid, 0.00025M, from: _holder)).Ok);
                // Leaving the minimum, or moving everything, is allowed.
                Assert.True(InBlockGuard(Transfer(vault.Uid, 0.0002M, from: _holder, to: other)).Ok);
                Assert.True(InBlockGuard(Transfer(vault.Uid, 0.0003M, from: _holder, to: other)).Ok);
                Assert.True(InBlockGuard(Withdrawal(vault.Uid, 0.0003M, from: _holder)).Ok);

                // Two debits in one block are judged on what the first leaves: 0.00015 then 0.0001 would leave 0.00005.
                (ok, why) = InBlockGuard(Transfer(vault.Uid, 0.00015M, from: _holder, to: other), Transfer(vault.Uid, 0.0001M, from: _holder, to: other));
                Assert.False(ok);
                Assert.Contains("leaves 0.00005", why);
                Assert.True(InBlockGuard(Transfer(vault.Uid, 0.0001M, from: _holder, to: other), Transfer(vault.Uid, 0.0002M, from: _holder, to: other)).Ok); // leaves 0.0002, then nothing
            }
            finally { Globals.VaultMinimumPositionHeight = gate; }
        }

        [Fact]
        public async Task TheWalletFigure_IsTheAttestedOne_WithNoElectrum()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 150_000);
            await Apply(Tip + 1, Transfer(vault.Uid, 0.001M));
            using var electrum = new FakeElectrum(("a", false, 0M)); // no server answers at all

            var owner = await VBTCService.TryGetAvailableTransparentVbtcBalance(vault.Uid, Minter.Address);
            Assert.True(owner.success, owner.error);
            Assert.Equal(0.0005M, owner.availableBalance);
            var holder = await VBTCService.TryGetAvailableTransparentVbtcBalance(vault.Uid, _holder.Address);
            Assert.True(holder.success);
            Assert.Equal(0.001M, holder.availableBalance);
            Assert.Empty(electrum.Asked);
        }

        [Fact]
        public async Task AVaultCreatedBeforeTheRecordingHeight_KeepsTheEarlierRules()
        {
            var legacy = await CreateVault(H1 - 50);
            await Start();
            Assert.False(BtcAttestBalance.IsAttestedVault(legacy.Uid));

            // Admission asks Electrum, as before.
            using (var electrum = new FakeElectrum(("a", true, 1M)))
            {
                Assert.True((await TransactionValidatorService.VerifyTX(Transfer(legacy.Uid, 0.5M))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(Transfer(legacy.Uid, 1.5M))).Item1);
                Assert.NotEmpty(electrum.Asked);
            }
            // Block validation still cannot judge it (this is the hole the attested vaults close; these vaults are
            // frozen at the enforcement height instead).
            using (var electrum = new FakeElectrum(("a", true, 0M)))
            {
                await InBlock(Transfer(legacy.Uid, 1.5M), accepted: true);
                Assert.Empty(electrum.Asked);
            }
        }
    }
}
