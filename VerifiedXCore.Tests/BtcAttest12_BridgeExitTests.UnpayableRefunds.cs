using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.BridgeUnpayableBurnRefundHeight two more burns VFX cannot pay are refunded rather than left burned: a
    /// Bitcoin exit to a destination that is not a Bitcoin address on this network (no exit to it is accepted), and an exit
    /// to VFX below the smallest position a holder keeps on a watched vault, which no pool unlock may pay to a destination
    /// without a position there. The casters put each to a refund round, and the chain accepts the refund. Below the height
    /// both refunds are refused, as before.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Bitcoin destinations no exit on mainnet pays: another network's, a broken checksum, not an address at all.</summary>
        private static readonly string[] UnpayableDestinations =
        {
            "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx",  // a testnet address
            "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t5",  // one checksum character wrong
            "not-a-bitcoin-address-at-all",                 // 28 characters, passes the contract's length check
        };

        private static long BelowSmallestPosition => BridgeBurnRefundRules.SmallestPositionSats - 1;

        /// <summary>
        /// A refund for <paramref name="reason"/> naming <paramref name="destination"/> (none when null), with the committee's
        /// votes signed over <paramref name="votedDestination"/> (by default the destination the refund names), for
        /// <paramref name="votedReason"/> (by default the refund's reason).
        /// </summary>
        private VfxTx RefundNaming(string burn, long sats, string reason, string? destination, string? votedDestination = null, bool plainVotes = false, string? votedReason = null, string? burner = null)
        {
            burner ??= Burner;
            var ts = TimeUtil.GetTime();
            var signed = plainVotes ? null : votedDestination ?? BridgeBurnRefundRules.VotedDestination(reason, destination);
            var votes = Signers.Select(v => new CasterConsensusVote
            {
                CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = BridgeCasterConsensus.RefundBurnType, Timestamp = ts,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(!plainVotes && votedDestination == null
                    ? BridgeBurnRefundRules.VoteMessage(burn, sats, burner, votedReason ?? reason, destination, ts)
                    : BridgeCasterConsensus.BuildRefundVoteMessage(burn, sats, burner, signed, ts), v.Key, v.Pub),
            }).ToList();
            object data = destination == null
                ? new { Function = BridgeBurnRefundRules.Function, BaseBurnTxHash = burn, BaseBurner = burner, AmountSats = sats, Reason = reason, CasterConsensusVotes = votes }
                : new { Function = BridgeBurnRefundRules.Function, BaseBurnTxHash = burn, BaseBurner = burner, AmountSats = sats, Reason = reason, Destination = destination, CasterConsensusVotes = votes };
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, data, free: true);
        }

        private static BurnExitConsensusService.ProcessedBurnRecord BtcExitRecord(string burn, long sats, string destination) => new()
        {
            BaseBurnTxHash = burn, ExitType = BurnExitConsensusService.BurnExitType.BtcExit, Amount = sats / 100_000_000M,
            BtcDestination = destination, BurnerAddress = Burner, FieldsFromBase = true,
        };

        private static BurnExitConsensusService.ProcessedBurnRecord VfxExitRecord(string burn, long sats, string destination) => new()
        {
            BaseBurnTxHash = burn, ExitType = BurnExitConsensusService.BurnExitType.VfxPoolUnlock, Amount = sats / 100_000_000M,
            VfxDestinationAddress = destination, BurnerAddress = Burner, FieldsFromBase = true,
        };

        [Fact]
        public async Task ABitcoinExitToADestinationNoExitPays_IsRefunded_FromTheHeight()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                const long sats = 400_000;

                foreach (var destination in UnpayableDestinations)
                {
                    var burn = NewBurn();
                    // No exit to it is accepted, at any height.
                    await RefusedInBlock(Exit(burn, destination, (lockId, vault.Uid, 0.004M)), "not an address on this network");

                    // Unset, and below the height: the refund is refused as before, and the casters' round is the exit round.
                    var record = BtcExitRecord(burn, sats, destination);
                    Globals.BridgeUnpayableBurnRefundHeight = long.MaxValue;
                    await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, destination), "is not refunded for the reason");
                    Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                    Globals.BridgeUnpayableBurnRefundHeight = Tip + 2;
                    Assert.False((await Verify(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, destination), Tip + 1)).Ok);
                    Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));

                    // From the height the casters agree on a refund naming the destination, and the chain takes it once.
                    Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                    Assert.Equal(VBTCBridgeRefundState.UnpayableBtcDestinationReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                    Assert.Equal(BridgeCasterConsensus.RefundBurnType, BurnExitConsensusService.RoundBurnType(record, Tip + 1));
                    var ts = TimeUtil.GetTime();
                    Assert.Equal(BridgeCasterConsensus.BuildRefundVoteMessage(burn, sats, Burner, destination, ts), BurnExitConsensusService.RoundVoteMessage(record, ts, Tip + 1));
                    var refund = await Mine(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, destination));
                    var recorded = VBTCBridgeRefundState.Get(burn)!;
                    Assert.Equal(VBTCBridgeRefundState.UnpayableBtcDestinationReason, recorded.Reason);
                    Assert.Equal(Burner, recorded.BaseBurner);
                    Assert.Equal(sats, recorded.AmountSats);
                    Assert.Equal(refund.Hash, recorded.VfxTxHash);
                    Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
                    await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, destination), "already redeemed");
                }
            }
            finally { Globals.BridgeUnpayableBurnRefundHeight = gate; }
        }

        /// <summary>
        /// The contract takes a destination of spaces; Base gives it trimmed, empty. From the height such a burn is refunded
        /// like any destination no exit pays: kept and handed to the casters, put to a refund round, and taken by the chain
        /// with its destination as Base gives it (or as burned). Below the height it is refused as before.
        /// </summary>
        [Fact]
        public async Task ABitcoinExitToAnEmptyOrBlankDestination_IsRefunded_FromTheHeight()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                const long sats = 400_000;

                // Kept for a restart with its empty destination, so it is handed back to the casters.
                var kept = new OpenBridgeBurn { BurnId = NewBurn(), ExitType = BurnExitConsensusService.BurnExitType.BtcExit, Amount = sats / 100_000_000M, Burner = Burner, Destination = "" };
                Assert.True(kept.CanBeRetaken);
                // An exit to VFX kept without its destination (one longer than an alert carries) is handed back too: its round
                // reads the destination from Base.
                Assert.True(new OpenBridgeBurn { BurnId = NewBurn(), ExitType = BurnExitConsensusService.BurnExitType.VfxPoolUnlock, Amount = 0.001M, Burner = Burner, Destination = "" }.CanBeRetaken);

                foreach (var blank in new[] { "", new string(' ', 26) })
                {
                    var burn = NewBurn();
                    var record = BtcExitRecord(burn, sats, blank.Trim());

                    Globals.BridgeUnpayableBurnRefundHeight = long.MaxValue;
                    Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                    await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, blank), "is not refunded for the reason");
                    Globals.BridgeUnpayableBurnRefundHeight = Tip + 2;
                    Assert.False((await Verify(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, blank), Tip + 1)).Ok);

                    Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                    Assert.Equal(VBTCBridgeRefundState.UnpayableBtcDestinationReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                    var ts = TimeUtil.GetTime();
                    Assert.Equal(BridgeCasterConsensus.BuildRefundVoteMessage(burn, sats, Burner, "", ts), BurnExitConsensusService.RoundVoteMessage(record, ts, Tip + 1));

                    // At admission it is checked against the burn as Base gives it, trimmed.
                    BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                    var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = sats, Destination = "", Burner = Burner };
                    BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");
                    var (admitted, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, blank));
                    Assert.True(admitted, why);
                    BaseBridgeService.ContractAddress = priorContract;
                    BaseBridgeService.BurnEventsForTests = priorEvents;

                    await Mine(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, blank));
                    Assert.Equal(VBTCBridgeRefundState.UnpayableBtcDestinationReason, VBTCBridgeRefundState.Get(burn)!.Reason);
                }
                // A refund naming no destination at all is for the empty one: its votes are over it.
                var unnamed = NewBurn();
                await Mine(RefundNaming(unnamed, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, null));
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorEvents;
            }
        }

        [Fact]
        public async Task ABitcoinExitToAnAddressOnThisNetwork_IsNotRefundedForItsDestination_AndTheVotesBindTheDestination()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                const long sats = 400_000;
                var burn = NewBurn();
                var bad = UnpayableDestinations[0];

                // A payable destination is paid by an exit, not refunded; the casters' round stays the exit round.
                await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, BtcDest), "is a Bitcoin address on this network");
                Assert.Null(BurnExitConsensusService.RefundReasonFor(BtcExitRecord(burn, sats, BtcDest), Tip + 1));
                Assert.Equal("BTC_EXIT", BurnExitConsensusService.RoundBurnType(BtcExitRecord(burn, sats, BtcDest), Tip + 1));
                // The votes are over the destination the refund names: votes over another, or over none, do not count.
                const string votesRejected = "Caster consensus votes rejected for the bridge burn refund";
                await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, bad, votedDestination: UnpayableDestinations[1]), votesRejected);
                await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, bad, plainVotes: true), votesRejected);
                // A Bitcoin exit too small to pay stays a refund below the smallest exit, whatever its destination.
                Assert.Equal(VBTCBridgeRefundState.BelowSmallestExitReason, BurnExitConsensusService.RefundReasonFor(BtcExitRecord(burn, BelowSmallestExit, bad), Tip + 1));

                Assert.True((await Verify(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, bad), Tip + 1)).Ok);
            }
            finally { Globals.BridgeUnpayableBurnRefundHeight = gate; }
        }

        [Fact]
        public async Task AnExitToVfxBelowTheSmallestPosition_ThatNoUnlockCanPay_IsRefunded_FromTheHeight()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Lock(vault.Uid, 0.003M);
                var fresh = NewKey();
                var burn = NewBurn();
                var record = VfxExitRecord(burn, BelowSmallestPosition, fresh.Address);
                // No unlock can pay it to a destination with no position on the vault.
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(BelowSmallestPosition / 100_000_000M, Tip + 1, fresh.Address));

                // Unset, and below the height: refused, and the casters' round is the unlock round it always was.
                Globals.BridgeUnpayableBurnRefundHeight = long.MaxValue;
                await RefusedInBlock(RefundNaming(burn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null), "is not refunded for the reason");
                Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                Assert.Equal("POOL_EXIT", BurnExitConsensusService.RoundBurnType(record, Tip + 1));
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 2;
                Assert.False((await Verify(RefundNaming(burn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null), Tip + 1)).Ok);

                // From the height the casters agree on a refund, with the plain refund vote, and the chain takes it once.
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                Assert.Equal(VBTCBridgeRefundState.BelowSmallestPositionReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                Assert.Equal(BridgeCasterConsensus.RefundBurnType, BurnExitConsensusService.RoundBurnType(record, Tip + 1));
                var ts = TimeUtil.GetTime();
                Assert.Equal(BridgeCasterConsensus.BuildRefundVoteMessage(burn, BelowSmallestPosition, Burner, ts), BurnExitConsensusService.RoundVoteMessage(record, ts, Tip + 1));
                // The smallest position itself can be paid by an unlock: not refunded.
                await RefusedInBlock(RefundNaming(burn, BridgeBurnRefundRules.SmallestPositionSats, VBTCBridgeRefundState.BelowSmallestPositionReason, null), "a pool unlock can pay it");
                var refund = await Mine(RefundNaming(burn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null));
                var recorded = VBTCBridgeRefundState.Get(burn)!;
                Assert.Equal(VBTCBridgeRefundState.BelowSmallestPositionReason, recorded.Reason);
                Assert.Equal(BelowSmallestPosition, recorded.AmountSats);
                Assert.Equal(refund.Hash, recorded.VfxTxHash);
                Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
                await RefusedInBlock(RefundNaming(burn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null), "already redeemed");
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
            }
        }

        [Fact]
        public async Task BeforeTheMinimumPositionHeight_ASmallExitToVfxIsUnlocked_NotRefunded()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = long.MaxValue;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Lock(vault.Uid, 0.003M);
                var burn = NewBurn();
                // No minimum to keep: the unlock pays it, and a refund of it is refused.
                Assert.Null(BurnExitConsensusService.RefundReasonFor(VfxExitRecord(burn, BelowSmallestPosition, NewKey().Address), Tip + 1));
                await RefusedInBlock(RefundNaming(burn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null), "only from Globals.VaultMinimumPositionHeight");
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
            }
        }

        /// <summary>The handler's refund names the destination its round voted on, and the chain takes it as built.</summary>
        [Fact]
        public async Task TheHandlersRefundForAnUnpayableDestination_IsTakenByTheChain()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                AccountData.GetAccounts().InsertSafe(new Account { Address = Caster.Address, PublicKey = Caster.Pub, PrivateKey = "0" + Caster.Key.secret.ToString("x") });
                const long sats = 400_000;
                var burn = NewBurn();
                var destination = UnpayableDestinations[1];
                var record = BtcExitRecord(burn, sats, destination);
                var reason = BurnExitConsensusService.RefundReasonFor(record, Tip + 1)!;
                var ts = TimeUtil.GetTime();
                var votes = Signers.Select(v => new CasterConsensusVote
                {
                    CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = BurnExitConsensusService.RoundBurnType(record, Tip + 1), Timestamp = ts,
                    Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BurnExitConsensusService.RoundVoteMessage(record, ts, Tip + 1), v.Key, v.Pub),
                }).ToList();

                var (ok, hashOrError) = await VBTCService.CreateBridgeBurnRefundTx(Caster.Address, burn, Burner, sats, reason, votes,
                    BridgeBurnRefundRules.VotedDestination(reason, record.BtcDestination));
                Assert.True(ok, hashOrError);
                var sent = TransactionData.GetPool().FindOne(t => t.Hash == hashOrError);
                Assert.NotNull(sent);
                await Mine(sent);
                Assert.Equal(VBTCBridgeRefundState.UnpayableBtcDestinationReason, VBTCBridgeRefundState.Get(burn)!.Reason);
            }
            finally { Globals.BridgeUnpayableBurnRefundHeight = gate; }
        }

        /// <summary>The votes of a round on <paramref name="record"/> as the handler holds them, for what it agrees to do at the next block.</summary>
        private void HoldVotesForTheRoundNow(BurnExitConsensusService.ProcessedBurnRecord record)
        {
            var next = Tip + 1;
            var ts = TimeUtil.GetTime();
            record.ConsensusAction = BurnExitConsensusService.RoundAction(record, next);
            record.ConsensusVotes = Signers.Select(v => new CasterConsensusVote
            {
                CasterAddress = v.Address, BaseBurnTxHash = record.BaseBurnTxHash, BurnType = BurnExitConsensusService.RoundBurnType(record, next), Timestamp = ts,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BurnExitConsensusService.RoundVoteMessage(record, ts, next), v.Key, v.Pub),
            }).ToList();
            record.HandlerCasterAddress = Signers[0].Address;
            record.Status = BurnExitConsensusService.BurnExitStatus.ConsensusReached;
        }

        /// <summary>
        /// A small exit to VFX can turn from an unlock into a refund while its handler waits its turn (the destination's
        /// position goes, so no unlock can pay it), or back (it gains one). The votes held are for what the round agreed
        /// to do: the handler gives them up and the burn goes to a fresh round at once, rather than sending a transaction
        /// they do not carry and giving the burn up.
        /// </summary>
        [Fact]
        public async Task VotesForAnUnlockOrARefund_AreGivenUpForAFreshRound_WhenTheBurnWouldNowBePaidTheOtherWay()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Lock(vault.Uid, 0.003M);
                await Mine(Transfer(vault.Uid, 0.0002M)); // the holder keeps a position: a small unlock to it can be paid

                // Votes for an unlock; the holder's position goes before the handler sends it.
                var unlock = VfxExitRecord(NewBurn(), BelowSmallestPosition, _holder.Address);
                HoldVotesForTheRoundNow(unlock);
                Assert.Equal("POOL_EXIT", unlock.ConsensusAction);
                Assert.True(BurnExitConsensusService.VotesAreFor(unlock, BurnExitConsensusService.RoundAction(unlock, Tip + 1), Tip + 1));
                var stranger = NewKey();
                await Mine(Transfer(vault.Uid, 0.0002M, from: _holder, to: stranger));
                Assert.Equal($"{BridgeCasterConsensus.RefundBurnType}:{VBTCBridgeRefundState.BelowSmallestPositionReason}", BurnExitConsensusService.RoundAction(unlock, Tip + 1));
                await BurnExitConsensusService.ExecuteExitTransaction(unlock);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, unlock.Status); // not given up
                Assert.Empty(unlock.ConsensusVotes);
                Assert.Equal("", unlock.ConsensusAction);
                Assert.Equal("", unlock.HandlerCasterAddress);
                Assert.Equal(0, unlock.NextAttemptAt);
                Assert.Empty(TransactionData.GetPool().FindAll().Where(t => t.TransactionType is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND));

                // The other way: votes for a refund; the destination gains a position before the handler sends it.
                var refund = VfxExitRecord(NewBurn(), BelowSmallestPosition, _holder.Address);
                HoldVotesForTheRoundNow(refund);
                Assert.StartsWith(BridgeCasterConsensus.RefundBurnType, refund.ConsensusAction);
                await Mine(Transfer(vault.Uid, 0.0002M)); // from the vault's owner
                Assert.Equal("POOL_EXIT", BurnExitConsensusService.RoundAction(refund, Tip + 1));
                await BurnExitConsensusService.ExecuteExitTransaction(refund);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, refund.Status);
                Assert.Empty(refund.ConsensusVotes);
                Assert.Equal(0, refund.NextAttemptAt);
                Assert.Empty(TransactionData.GetPool().FindAll().Where(t => t.TransactionType is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND));

                // Votes held before the round's action was kept are judged by their vote type.
                var older = VfxExitRecord(NewBurn(), BelowSmallestPosition, NewKey().Address);
                HoldVotesForTheRoundNow(older);
                older.ConsensusAction = "";
                Assert.True(BurnExitConsensusService.VotesAreFor(older, BurnExitConsensusService.RoundAction(older, Tip + 1), Tip + 1));
                older.ConsensusVotes.ForEach(v => v.BurnType = "POOL_EXIT");
                Assert.False(BurnExitConsensusService.VotesAreFor(older, BurnExitConsensusService.RoundAction(older, Tip + 1), Tip + 1));
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
            }
        }

        [Fact]
        public async Task ASmallExitToVfxThatAnUnlockCanPay_IsPaidByTheUnlock_NotRefunded()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Lock(vault.Uid, 0.003M);
                await Mine(Transfer(vault.Uid, 0.0002M)); // the holder keeps a position on the vault

                // The vault's owner, and a holder that keeps the minimum, take any share: their small exits are unlocked.
                foreach (var to in new[] { Minter.Address, _holder.Address })
                {
                    var record = VfxExitRecord(NewBurn(), BelowSmallestPosition, to);
                    Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                    Assert.Equal("POOL_EXIT", BurnExitConsensusService.RoundBurnType(record, Tip + 1));
                }
                // The smallest position and more are unlocked to anyone.
                Assert.Null(BurnExitConsensusService.RefundReasonFor(VfxExitRecord(NewBurn(), BridgeBurnRefundRules.SmallestPositionSats, NewKey().Address), Tip + 1));
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
            }
        }

        [Fact]
        public async Task AtAdmission_TheNewRefundsAreCheckedAgainstTheBurnOnBase_OfItsKind()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            var positions = Globals.VaultMinimumPositionHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                Globals.VaultMinimumPositionHeight = H1;
                BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                var btcBurn = NewBurn();
                var vfxBurn = NewBurn();
                var bad = UnpayableDestinations[2];
                var btcOnBase = new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = bad, Burner = Burner };
                var vfxOnBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestPosition, Destination = _holder.Address, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) =>
                    id == btcBurn && !vfx ? (true, btcOnBase, "") : id == vfxBurn && vfx ? (true, vfxOnBase, "") : (false, null, "No matching burn event emitted by the bridge contract");
                async Task<(bool Ok, string Why)> Admit(VfxTx tx) => await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(tx);

                var (ok, why) = await Admit(RefundNaming(btcBurn, 400_000, VBTCBridgeRefundState.UnpayableBtcDestinationReason, bad));
                Assert.True(ok, why);
                // The destination is the one burned on Base.
                Assert.Contains("destination does not match", (await Admit(RefundNaming(btcBurn, 400_000, VBTCBridgeRefundState.UnpayableBtcDestinationReason, UnpayableDestinations[0]))).Why);
                // An exit to VFX is read on Base as one: the Bitcoin exit burn is not refunded as one, and the other way round.
                (ok, why) = await Admit(RefundNaming(vfxBurn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null));
                Assert.True(ok, why);
                Assert.Contains("could not be verified", (await Admit(RefundNaming(vfxBurn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestExitReason, null))).Why);
                Assert.Contains("could not be verified", (await Admit(RefundNaming(btcBurn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null))).Why);
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorEvents;
            }
        }

        [Fact]
        public async Task ARefundOfASmallExitToVfx_IsAttestedByTheSeats_AndSignedByTheValidators_FromItsBurnOnBase()
        {
            var gate = Globals.BridgeUnpayableBurnRefundHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorBurnEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                var burn = NewBurn();
                var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestPosition, Destination = _holder.Address, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");

                // A seat attests the refund of the burn from its read of Base, where it is an exit to VFX.
                using (new SeatsInForce(Signers, rolesHeight: Tip))
                {
                    var me = Signers[0];
                    AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
                    Globals.ValidatorAddress = me.Address;
                    var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.Refund, AmountSats = BelowSmallestPosition, Burner = Burner };
                    var (signature, refusal) = await BurnAttestations.SignAsync(claim, 1, me.Address);
                    Assert.True(signature != null, refusal);
                    Assert.Contains("sats burned", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.Refund, AmountSats = 1, Burner = Burner }, 1, me.Address)).Refusal);
                    Assert.Contains("does not show the burn", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.Refund, AmountSats = BelowSmallestPosition, Burner = Burner }, 1, me.Address)).Refusal);
                }

                await Mine(RefundNaming(burn, BelowSmallestPosition, VBTCBridgeRefundState.BelowSmallestPositionReason, null));
                for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

                // A validator signs the contract's refund once it reads the burn on Base as the exit to VFX it was.
                var validator = NewKey();
                AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
                const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
                Globals.ValidatorAddress = validator.Address;
                Globals.IsChainSynced = true;
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
                BaseBridgeService.ContractAddress = configured;
                (bool Ok, string? Sig, string? Error) Ask() => BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(new RefundAttestationRequest
                {
                    RefundId = burn, To = Burner, AmountSats = BelowSmallestPosition,
                    ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion,
                }).GetAwaiter().GetResult();
                var (ok, sig, error) = Ask();
                Assert.True(ok, error);
                var digest = VbtcbTypedData.RefundDigest(Burner, BelowSmallestPosition, burn, Globals.BaseEvmChainId, configured);
                Assert.Equal(ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub), ValidatorEthKeyService.RecoverSigner(digest, sig, personalMessage: false), StringComparer.OrdinalIgnoreCase);
                // Base showing no burn of either kind: not signed.
                BaseBridgeService.BurnEventsForTests = (_, _) => (false, null, "No matching burn event emitted by the bridge contract");
                Assert.StartsWith(BaseBridgeAttestationService.BurnNotOnBaseReason, Ask().Error);

                // A small exit to VFX recorded under the reason for a Bitcoin exit too small to pay (the votes do not bind the
                // kind of exit) is still signed from its burn on Base, so the holder is still refunded.
                var relabelled = NewBurn();
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == relabelled && vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");
                await Mine(Refund(relabelled, BelowSmallestPosition, reason: VBTCBridgeRefundState.BelowSmallestExitReason));
                for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);
                var relabelledAnswer = BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(new RefundAttestationRequest
                {
                    RefundId = relabelled, To = Burner, AmountSats = BelowSmallestPosition,
                    ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion,
                }).GetAwaiter().GetResult();
                Assert.True(relabelledAnswer.success, relabelledAnswer.error);
            }
            finally
            {
                Globals.BridgeUnpayableBurnRefundHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorBurnEvents;
            }
        }
    }
}
