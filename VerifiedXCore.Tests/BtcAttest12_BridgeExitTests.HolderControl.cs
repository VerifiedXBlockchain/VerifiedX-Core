using System.Linq;
using System.Threading.Tasks;
using Nethereum.Signer;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.ExitHolderControlHeight the holder of a Base burn to Bitcoin controls its exit, whatever function it burned
    /// with, by a control signed with the Base key that burned: a higher fee rate (where its exit starts, or a replacement at
    /// once), or a cancellation before any of its transactions can be signed, the burn then refunded to its burner.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly EthECKey _exitHolder = EthECKey.GenerateKey();
        private string HolderAddress => _exitHolder.GetPublicAddress().ToLowerInvariant();

        /// <summary>The seats' attestation of a burn to Bitcoin by the holder's key, as chain state holds it.</summary>
        private void AttestHoldersBurn(string burn, long sats = 400_000) =>
            VerifiedXCore.Data.DbContext.DB_BtcAttest.GetCollection<BurnAttestationRow>(BurnAttestations.Collection).Insert(new BurnAttestationRow
            {
                Id = $"{ConsensusMessageFormatter.NormalizeHash(burn)}|{BurnAttestations.BtcExit}", BurnHash = burn, BurnType = BurnAttestations.BtcExit,
                AmountSats = sats, Destination = BtcDest, Burner = HolderAddress, RecordedAtHeight = Tip,
            });

        private VfxTx Control(string burn, string action, long rate = 0, EthECKey? signer = null)
        {
            var signature = new EthereumMessageSigner().Sign(BtcWithdrawals.ExitControlDigest(burn, action, rate), signer ?? _exitHolder);
            return BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, BtcWithdrawals.ExitControlData(new ExitControl(burn, action, rate, signature)));
        }

        private VfxTx HoldersExit(string burn, params (string LockId, string Vault, decimal Amount)[] allocations)
        {
            var data = JObject.Parse(Exit(burn, BtcDest, allocations).Data);
            data["BaseBurner"] = HolderAddress;
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
        }

        private async Task<(string Vault, string LockId, string Burn)> AHoldersBurn(bool gate = true, System.Collections.Generic.IEnumerable<V>? keyHolders = null)
        {
            await Start();
            if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)              // the chain a control names
                VerifiedXCore.Data.BlockData.GetBlocks().Insert(new Block { Height = 0, Hash = "genesis-" + System.Guid.NewGuid().ToString("N"), Transactions = new System.Collections.Generic.List<VfxTx>() });
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            var vault = await CreateVault(Tip + 1, keyHolders: keyHolders);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            AttestHoldersBurn(burn);
            Globals.ExitHolderControlHeight = gate ? Tip + 1 : long.MaxValue;
            return (vault.Uid, lockId, burn);
        }

        [Fact]
        public async Task ARateAskedBeforeTheExit_IsWhereItsPartsStart_OnlyTheBurnerSigns_AndEachRateIsHigher()
        {
            var prior = Globals.ExitHolderControlHeight;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                await RefusedInBlock(Control(burn, BtcWithdrawals.RateAction, 40, EthECKey.GenerateKey()), "not signed by the burn's burner");
                await RefusedInBlock(Control(burn, BtcWithdrawals.RateAction, BtcWithdrawals.ExitFeeRate), "above");
                await Mine(Control(burn, BtcWithdrawals.RateAction, 40));
                await RefusedInBlock(Control(burn, BtcWithdrawals.RateAction, 40), "a new rate is higher");

                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                var part = Part(burn, vault);
                Assert.Equal(40, part.FeeRate);
                Assert.Equal(40, part.Pins.Last(p => !p.Dead).FeeRate);
            }
            finally { Globals.ExitHolderControlHeight = prior; }
        }

        [Fact]
        public async Task ARateAskedAfterTheExit_ReplacesItsPinnedTransactionAtOnce_OutOfTheAmountPaid()
        {
            var prior = Globals.ExitHolderControlHeight;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                var first = Part(burn, vault).Pins.Last(p => !p.Dead);
                Assert.Equal(BtcWithdrawals.ExitFeeRate, first.FeeRate);

                await Mine(Control(burn, BtcWithdrawals.RateAction, 50));
                var part = Part(burn, vault);
                var newest = part.Pins.Last(p => !p.Dead);
                Assert.Equal(50, newest.FeeRate);
                Assert.True(part.Pins.Single(p => p.Txid == first.Txid).Superseded);
                Assert.True(newest.FeeSats > first.FeeSats);
                Assert.Equal(first.DestinationSats + first.FeeSats, newest.DestinationSats + newest.FeeSats);   // the fee out of the amount paid
            }
            finally { Globals.ExitHolderControlHeight = prior; }
        }

        [Fact]
        public async Task ACancelBeforeTheExit_RefusesTheExit_AndTheWholeBurnIsRefundedToItsBurner()
        {
            var prior = Globals.ExitHolderControlHeight;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                await RefusedInBlock(HoldersExit(burn, (lockId, vault, 0.004M)), "cancelled its exit");
                await RefusedInBlock(Control(burn, BtcWithdrawals.RateAction, 40), "cancelled this exit already");

                var record = new BurnExitConsensusService.ProcessedBurnRecord { BaseBurnTxHash = burn, ExitType = BurnExitConsensusService.BurnExitType.BtcExit, Amount = 0.004M, BtcDestination = BtcDest };
                Assert.Equal(VBTCBridgeRefundState.HolderCancelledReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                await RefusedInBlock(Refund(burn, 399_999, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), "the whole burn is refunded");
                await RefusedInBlock(Refund(burn, 400_000, "0x" + new string('c', 40), VBTCBridgeRefundState.HolderCancelledReason), "refunded to that address");
                await Mine(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason));
                Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
                Assert.False(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);                  // nothing was drawn
            }
            finally { Globals.ExitHolderControlHeight = prior; }
        }

        /// <summary>Below Globals.ExitCancelBeforePinHeight: a cancel after the exit's part is pinned is taken until it may be signed.</summary>
        [Fact]
        public async Task ACancelAfterTheExit_WhileNothingCanBeSigned_ClosesItsParts_RestoresItsLocks_AndIsRefunded()
        {
            var prior = (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.ExitCancelBeforePinHeight);
            BtcWithdrawalSigner.SettleBlocksOverride = 10;                                       // the production wait before signing
            Globals.ExitCancelBeforePinHeight = long.MaxValue;                                   // below the height
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault).State);

                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                Assert.True(Record(burn).IsFailedRecord);
                Assert.StartsWith(VBTCBridgeBtcExitState.FailedMarkerPrefix + "cancelled", Record(burn).BtcTxHash);
                var part = Part(burn, vault);
                Assert.Equal(VaultWithdrawalState.Cancelled, part.State);
                Assert.All(part.Pins.SelectMany(p => p.Inputs), o => Assert.NotEqual(VaultCoinStatus.Pinned, BtcAttestStore.Coin(o)!.Status));
                Assert.False(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);                  // drawn, then restored

                await RefusedInBlock(HoldersExit(burn, (lockId, vault, 0.004M)), "cancelled its exit");
                await Mine(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason));
            }
            finally { (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.ExitCancelBeforePinHeight) = prior; }
        }

        /// <summary>
        /// From Globals.ExitCancelBeforePinHeight a holder's cancel is taken only while nothing of the exit is fixed on coins: a
        /// pinned transaction is signed once its pin is SettleBlocks deep, and a cancel after the pin would be shallower than
        /// that then. Refused in the block right after the pin, and applied anyway it changes nothing (the part stays pinned,
        /// the burn is not refundable as cancelled); a higher fee rate is still taken. A cancel before the exit is taken as
        /// before (ACancelBeforeTheExit_RefusesTheExit_AndTheWholeBurnIsRefundedToItsBurner).
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ACancelIsRefusedOnceAPartIsPinned_AndAppliedAnywayChangesNothing()
        {
            var prior = (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.ExitCancelBeforePinHeight);
            BtcWithdrawalSigner.SettleBlocksOverride = 10;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                Globals.ExitCancelBeforePinHeight = Tip + 1;
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault).State);

                var cancel = Control(burn, BtcWithdrawals.CancelAction);
                await RefusedInBlock(cancel, "fixed on coins");
                await Apply(Tip + 1, cancel);                                                   // applied anyway
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault).State);
                Assert.False(Record(burn).IsFailedRecord);
                var record = new BurnExitConsensusService.ProcessedBurnRecord { BaseBurnTxHash = burn, ExitType = BurnExitConsensusService.BurnExitType.BtcExit, Amount = 0.004M, BtcDestination = BtcDest };
                Assert.NotEqual(VBTCBridgeRefundState.HolderCancelledReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                var (ok, why) = await Verify(Control(burn, BtcWithdrawals.RateAction, 30), Tip + 1);   // a higher rate still is
                Assert.True(ok, why);
            }
            finally { (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.ExitCancelBeforePinHeight) = prior; }
        }

        /// <summary>
        /// A report earlier in the cancel's own block brings the coins a waiting part needed and fixes it. Block validation judged
        /// the cancel against the state before the block (the part waiting), and it still applies: a pin made in the cancel's
        /// own block is exactly as deep as the cancel, which undoes it long before it could be signed.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ACancelBesideAReportThatPinsTheWaitingPart_StillApplies()
        {
            var prior = (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.ExitCancelBeforePinHeight);
            BtcWithdrawalSigner.SettleBlocksOverride = 10;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                Globals.ExitCancelBeforePinHeight = Tip + 1;
                await Mine(Request(vault, 0.001M));                                              // holds the vault's only coin
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);             // the part waits for coins

                var cancel = Control(burn, BtcWithdrawals.CancelAction);
                var (ok, why) = await Verify(cancel, Tip + 1);                                   // judged against the state before the block
                Assert.True(ok, why);
                var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
                var coinHeight = _btc.Mine(Pay(script, 500_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, coinHeight + BtcAttestRules.Depth);
                var report = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(coinHeight), coinHeight, headers, BtcAttestRules.EpochOf(Tip + 1))));
                Assert.True((await Verify(report, Tip + 1)).Ok);

                await Apply(Tip + 1, report, cancel);                                            // the report fixes the part, then the cancel applies
                var part = Part(burn, vault);
                Assert.Equal(VaultWithdrawalState.Cancelled, part.State);
                Assert.Contains(part.Pins, p => p.PinnedAtVfxHeight == Tip);                     // it was fixed in this block
                Assert.All(part.Pins.SelectMany(p => p.Inputs), o => Assert.NotEqual(VaultCoinStatus.Pinned, BtcAttestStore.Coin(o)!.Status));
                Assert.True(Record(burn).IsFailedRecord);
                await RefusedInBlock(Control(burn, BtcWithdrawals.CancelAction), "cancelled this exit already");
            }
            finally { (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.ExitCancelBeforePinHeight) = prior; }
        }

        [Fact]
        public async Task OnceAnExitsTransactionMayBeSigned_ItCanNoLongerBeCancelled_AndBelowTheHeightNoControlIsTaken()
        {
            var prior = (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            BtcWithdrawalSigner.SettleBlocksOverride = 10;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                await AdvanceTo(Tip + BtcWithdrawalSigner.SettleBlocks - 1);
                await RefusedInBlock(Control(burn, BtcWithdrawals.CancelAction), "may be signed");
                var (ok, why) = await Verify(Control(burn, BtcWithdrawals.RateAction, 30), Tip + 1);   // a higher rate still is
                Assert.True(ok, why);

                Globals.ExitHolderControlHeight = long.MaxValue;
                await RefusedInBlock(Control(burn, BtcWithdrawals.RateAction, 30), "only from");
            }
            finally { (Globals.ExitHolderControlHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior; }
        }

        /// <summary>An exit of a cancelled burn is judged at the height of the block that carries it, not at the tip after the stored one.</summary>
        [Fact]
        public async Task ACancelledBurnsExit_IsJudgedAtItsBlocksHeight()
        {
            var prior = Globals.ExitHolderControlHeight;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                var exit = HoldersExit(burn, (lockId, vault, 0.004M));
                Globals.ExitHolderControlHeight = Tip + 10;
                Assert.Null(BtcWithdrawals.ExitRefusal(exit, Tip + 9));                          // below the gate: not judged by it
                Assert.Contains("cancelled its exit", BtcWithdrawals.ExitRefusal(exit, Tip + 10));
                await RefusedInBlock(exit, "cancelled its exit", Tip + 10);                       // the block's height, through validation
            }
            finally { Globals.ExitHolderControlHeight = prior; }
        }

        /// <summary>A control and the burn's exit do not share a block, nor two controls of one burn: the first stays.</summary>
        [Fact]
        public async Task ABlockCarriesOneControlOfABurn_AndNoneBesideItsExit()
        {
            var prior = Globals.ExitHolderControlHeight;
            try
            {
                var (vault, lockId, burn) = await AHoldersBurn();
                var state = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(Control(burn, BtcWithdrawals.RateAction, 20), state).Ok);
                Assert.False(BtcAttestBlockRules.TryRegister(Control(burn, BtcWithdrawals.CancelAction), state).Ok);
                Assert.False(BtcAttestBlockRules.TryRegister(HoldersExit(burn, (lockId, vault, 0.004M)), state).Ok);

                var other = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(HoldersExit(burn, (lockId, vault, 0.004M)), other).Ok);
                Assert.False(BtcAttestBlockRules.TryRegister(Control(burn, BtcWithdrawals.CancelAction), other).Ok);
            }
            finally { Globals.ExitHolderControlHeight = prior; }
        }
    }
}
