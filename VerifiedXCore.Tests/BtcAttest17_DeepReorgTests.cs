using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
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
    /// Bitcoin facts in consensus, part 17: a Bitcoin reorganisation that reaches blocks whose vault events this chain
    /// has already applied (docs/PLAN-vBTC-Bitcoin-Attestation.md, section 7). The validators sign a rewind
    /// (VBTC_V2_BTC_REORG): it names the last height the two branches share and carries the headers of the heavier
    /// branch. Everything the replaced blocks' events did is taken back, and the new branch is reported from there.
    /// Rewinds are judged by VerifyTX and applied by UpdateTreis like every other transaction.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcAttest17_DeepReorgTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private Btc _btc = new(Checkpoint - 11);
        private readonly V _holder = NewKey();
        private readonly long _priorGuard = Globals.BridgeIntraBlockGuardHeight;
        private readonly Func<VaultWithdrawalRow, VaultPin, Task<(bool, string)>> _realSign = BtcWithdrawalSigner.SignAndBroadcast;
        private readonly Func<VerifiedXCore.Bitcoin.Attestation.VaultPin, Task<NBitcoin.Transaction?>> _realKnown = BtcWithdrawalSigner.SignedCopyOnBitcoin;

        private V Caster => Signers[0];
        private static long Tip => Globals.LastBlock.Height;
        private static AttestationMetaRow Meta => BtcAttestStore.GetMeta()!;
        private static int Depth => BtcAttestRules.Depth;

        public BtcAttest17_DeepReorgTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.BootstrapCasterAddresses.Add(Caster.Address);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
            BtcWithdrawalSigner.ForgetAttempts();
        }

        public override void Dispose()
        {
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _realKnown;
            BtcWithdrawalSigner.ForgetAttempts();
            Globals.BootstrapCasterAddresses.Remove(Caster.Address);
            Globals.BridgeIntraBlockGuardHeight = _priorGuard;
            base.Dispose();
        }

        // ── Bitcoin side ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Mines Bitcoin transactions in one block of the chain the validators follow, buries it and has them report it. Returns the block's height.</summary>
        private async Task<long> MineAndReport(params BtcTx[] txs)
        {
            var height = _btc.Mine(txs);
            _btc.MineEmpty(Depth);
            var headers = _btc.HeaderHexes(Meta.TipHeight + 1, height + Depth);
            var report = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1))));
            var (ok, why) = await Verify(report, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, report);
            return height;
        }

        /// <summary>The rewind for a branch that leaves the attested chain after <paramref name="sharedHeight"/>: the fewest headers that outweigh what they replace.</summary>
        private VfxTx RewindTo(Btc branch, long sharedHeight, int? headers = null, IEnumerable<V>? signers = null)
        {
            var count = headers ?? (int)(Meta.TipHeight - sharedHeight) + 1;
            return Signed(BtcBlockScanner.BuildRewind(sharedHeight, branch.HeaderHexes(sharedHeight + 1, sharedHeight + count), BtcAttestRules.EpochOf(Tip + 1)), signers);
        }

        /// <summary>Bitcoin reorganises: the blocks above <paramref name="sharedHeight"/> are replaced by a longer branch, and the validators sign the rewind.</summary>
        private async Task<Btc> Reorganise(long sharedHeight)
        {
            var branch = _btc.ForkAfter(sharedHeight);
            branch.MineEmpty((int)(_btc.Tip - sharedHeight) + 2);
            var rewind = RewindTo(branch, sharedHeight);
            var (ok, why) = await Verify(rewind, Tip + 1);
            Assert.True(ok, why);
            var admitted = await TransactionValidatorService.VerifyTX(rewind);
            Assert.True(admitted.Item1, admitted.Item2);
            await Apply(Tip + 1, rewind);
            _btc = branch;
            return branch;
        }

        // ── VFX side ────────────────────────────────────────────────────────────────────────────────────────

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object data, bool free = false)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            if (!free) tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private async Task<VfxTx> Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return tx;
        }

        private VfxTx Transfer(string vault, decimal amount, V? from = null, V? to = null) =>
            SignedBy(from ?? Minter, (to ?? _holder).Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = (from ?? Minter).Address, ToAddress = (to ?? _holder).Address, Amount = amount });

        private Task<VfxTx> Request(string vault, decimal amount, V? from = null) =>
            Mine(SignedBy(from ?? Minter, (from ?? Minter).Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));

        private static VaultWithdrawalRow Row(VfxTx request, string vault) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault))!;
        private static VaultCoinRow Coin(BtcTx tx, long vout) => BtcAttestStore.Coin(Outpoint(tx, vout))!;

        private async Task<decimal> Spendable(string vault, V who) =>
            (await VBTCService.TryGetAvailableTransparentVbtcBalance(vault, who.Address)).availableBalance;

        // ── This node's storage failing during a block ──────────────────────────────────────────────────────

        private static int EscrowDebits(string vault, string address, decimal amount) =>
            SmartContractStateTrei.GetSmartContractState(vault)!.SCStateTreiTokenizationTXes?.Count(x => x.FromAddress == address && x.ToAddress == "-" && x.Amount == -amount) ?? 0;

        /// <summary>A withdrawal request of the holder's, judged valid for the next block but not applied: the test applies its block itself.</summary>
        private async Task<VfxTx> ValidRequest(string vault, decimal amount)
        {
            var request = SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") });
            var (ok, why) = await Verify(request, Tip + 1);
            Assert.True(ok, why);
            return request;
        }

        /// <summary>The chain as the node stores it (blocks are committed before they are applied), the state marked good, the holder holding vBTC on a funded vault.</summary>
        private async Task<(string Uid, string Address, NBitcoin.Script Script)> StoredChainWithAFundedVault()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await MineAndReport(Pay(vault.Script, 100_000));
            await Mine(Transfer(vault.Uid, 0.0005M));
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            return vault;
        }

        /// <summary>Applies the next block with <paramref name="tx"/> while the storage loses every write of a request row; the block is stored first, as the node stores it.</summary>
        private static async Task<(VerifiedXCore.Models.Block Block, bool Applied)> ApplyLosingTheRequestRow(VfxTx tx)
        {
            var block = new VerifiedXCore.Models.Block { Height = Tip + 1, Hash = $"b{Tip + 1}", StateRoot = "root" + (Tip + 1), Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { tx } };
            BlockchainData.GetBlocks().InsertSafe(block);
            VBTCWithdrawalRequest.FailWriteForTests = () => true;
            bool applied;
            try { applied = await StateData.UpdateTreis(block); }
            finally { VBTCWithdrawalRequest.FailWriteForTests = null; }
            Globals.LastBlock = block;
            return (block, applied);
        }

        /// <summary>
        /// A rewind whose take-back fails on this node's storage is not applied (nothing is taken back), and blocks are
        /// held until the state is rebuilt: a rewind taken back half-way is state no other node has. A fault in what the
        /// rewind says fails the block too, as before, without holding blocks for a rebuild of a store it did not touch.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARewindThatFailsPartWay_IsNotApplied_AndALocalFaultHoldsBlocksUntilTheStateIsRebuilt(bool localFault)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 40_000);
            var at = await MineAndReport(deposit);
            var branch = _btc.ForkAfter(at - 1);
            branch.MineEmpty((int)(_btc.Tip - (at - 1)) + 2);
            var rewind = RewindTo(branch, at - 1);
            var (ok, why) = await Verify(rewind, Tip + 1);
            Assert.True(ok, why);
            StateTreiStatusService.SetSynced(Tip);

            var block = new VerifiedXCore.Models.Block { Height = Tip + 1, Hash = $"b{Tip + 1}", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { rewind } };
            BtcWithdrawals.RewindStepForTests = _ => throw (localFault ? new System.IO.IOException("disk") : new FormatException("data"));
            bool applied;
            try { applied = await StateData.UpdateTreis(block); }
            finally { BtcWithdrawals.RewindStepForTests = null; }
            try
            {
                Assert.Equal(!localFault, applied);                             // a throw the data causes is the same on every node: not an incomplete apply
                Assert.Equal(at, Meta.EventsThroughHeight);                      // nothing was taken back
                Assert.Equal(VaultCoinStatus.Unspent, Coin(deposit, 0).Status);
                Assert.Equal(localFault, VBTCWithdrawalStoreRebuildService.HoldsBlocks());
                Assert.Equal(!localFault, StateTreiStatusService.IsSynced());
            }
            finally { VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests(); }
        }

        /// <summary>
        /// End to end on a watched vault: a request's escrow debit is written and then the write of its row is lost on
        /// this node. The block is not applied and blocks are held; the ledger and the store disagree (the debit is there,
        /// the request is not), and a rebuild of the store's rows alone would not mend that. A full state rebuild replays
        /// the stored chain: the row is back, the ledger holds the debit exactly once, and the hold lifts.
        /// </summary>
        [Fact]
        public async Task ARequestWhoseRowWriteWasLost_IsRepairedByAStateRebuild_WithRowAndLedgerAgreeing()
        {
            var vault = await StoredChainWithAFundedVault();
            var request = await ValidRequest(vault.Uid, 0.0003M);
            var (block, applied) = await ApplyLosingTheRequestRow(request);
            try
            {
                Assert.False(applied);
                Assert.True(VBTCWithdrawalStoreRebuildService.HoldsBlocks());
                Assert.False(StateTreiStatusService.IsSynced());
                Assert.Null(VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid));
                Assert.Equal(1, EscrowDebits(vault.Uid, _holder.Address, 0.0003M));   // the ledger moved, the store did not

                BlockRollbackUtility.StateWipedForTests = () =>
                {
                    SeedAccounts();                                                 // balances no block of this test creates
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
                };
                try { Assert.True(await BlockRollbackUtility.ResetTreis()); }
                finally { BlockRollbackUtility.StateWipedForTests = null; }

                var row = VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid);
                Assert.NotNull(row);
                Assert.Equal(0.0003M, row!.Amount);
                Assert.Equal(VBTCWithdrawalStatus.Requested, row.Status);
                Assert.Equal(block.Height, row.RequestBlockHeight);
                Assert.Equal(1, EscrowDebits(vault.Uid, _holder.Address, 0.0003M));   // once: the wipe took the first, the replay wrote it again
                Assert.NotNull(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid)));
                Assert.Equal(0.0002M, await Spendable(vault.Uid, _holder));            // 0.0005 held - 0.0003 in escrow
                Assert.False(VBTCWithdrawalStoreRebuildService.HoldsBlocks());
                Assert.True(StateTreiStatusService.IsSynced());
            }
            finally { VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests(); }
        }

        /// <summary>
        /// The same loss, mended at a restart by a snapshot restore: the slot taken before the fault (none is taken after
        /// it) brings back the store and the ledger as one, the stored block is replayed on them, and row and ledger
        /// agree - the request's row with its one escrow debit. The hold lifts.
        /// </summary>
        [Fact]
        public async Task ARequestWhoseRowWriteWasLost_IsRepairedByASnapshotRestore_WithRowAndLedgerAgreeing()
        {
            var vault = await StoredChainWithAFundedVault();
            var slotHeight = Tip;
            await StateSnapshotService.UpdateCycleAsync(slotHeight, Globals.LastBlock.Hash);
            Assert.Equal(slotHeight, StateSnapshotService.PickVerifiedSlotForRestore(slotHeight + 1)?.Height);

            var request = await ValidRequest(vault.Uid, 0.0003M);
            var (block, applied) = await ApplyLosingTheRequestRow(request);
            try
            {
                Assert.False(applied);
                Assert.True(VBTCWithdrawalStoreRebuildService.HoldsBlocks());
                Assert.Equal(1, EscrowDebits(vault.Uid, _holder.Address, 0.0003M));
                // No slot is taken while the store is marked: the one to restore from predates the fault.
                await StateSnapshotService.UpdateCycleAsync(block.Height, block.Hash);
                Assert.Equal(slotHeight, StateSnapshotService.PickVerifiedSlotForRestore(block.Height)?.Height);

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(block.Height));

                var row = VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid);
                Assert.NotNull(row);
                Assert.Equal(0.0003M, row!.Amount);
                Assert.Equal(VBTCWithdrawalStatus.Requested, row.Status);
                Assert.Equal(1, EscrowDebits(vault.Uid, _holder.Address, 0.0003M));
                Assert.NotNull(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid)));
                Assert.Equal(0.0002M, await Spendable(vault.Uid, _holder));
                Assert.False(VBTCWithdrawalStoreRebuildService.HoldsBlocks());
                Assert.True(StateTreiStatusService.IsSynced());
            }
            finally { VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests(); }
        }

        /// <summary>
        /// On a vault the chain watches, the transactions state fixes for a withdrawal all spend the same coins, so a signer
        /// signs each of them. A transaction this validator signed that state does not hold was signed on a chain the node
        /// has left (a rewind took the request and its fixed transaction; the request was mined again and fixed on other
        /// coins): both could confirm, so no second one is signed while the first can still pay. One that spends a common
        /// coin, or that state holds for the withdrawal, is signed as before.
        /// </summary>
        [Fact]
        public async Task ASignerOfAWatchedVault_DoesNotSignASecondPayment_ForATransactionStateDoesNotHold()
        {
            var vault = await StoredChainWithAFundedVault();
            var request = await Mine(await ValidRequest(vault.Uid, 0.0003M));
            var pin = Assert.Single(Row(request, vault.Uid).Pins);
            const string signedElsewhere = "ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11";

            // Nothing signed before, or only what state holds: signed.
            Assert.True((await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, request.Hash, pin.Txid, pin.Inputs)).Ok);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, pin.Txid, pin.Inputs));
            Assert.True((await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, request.Hash, pin.Txid, pin.Inputs)).Ok);

            // A transaction signed on a chain this node left, on other coins: no Bitcoin server shows it dead, so the fixed
            // transaction is not signed beside it.
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, signedElsewhere, new[] { "dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22:0" }));
            var (ok, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, request.Hash, pin.Txid, pin.Inputs);
            Assert.False(ok);
            Assert.Contains(signedElsewhere, why);

            // The same earlier transaction spending one of the fixed transaction's coins: at most one confirms, so it is signed.
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, signedElsewhere, pin.Inputs.Take(1)));
            var conflicting = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, request.Hash, pin.Txid, pin.Inputs);
            Assert.True(conflicting.Ok, conflicting.Reason);
        }

        /// <summary>
        /// Every transaction a validator signed for a payment keeps its own record. After two rewinds a signer has signed a
        /// first transaction, then a second that shared a coin with it; a third that shares a coin only with the second
        /// would pay beside the first. The first is still on record, so the third is refused.
        /// </summary>
        [Fact]
        public async Task ASigner_RemembersEveryTransactionItSignedForAPayment_NotOnlyTheLast()
        {
            var vault = await StoredChainWithAFundedVault();
            var request = await Mine(await ValidRequest(vault.Uid, 0.0003M));
            var pin = Assert.Single(Row(request, vault.Uid).Pins);
            const string first = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
            const string second = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
            const string coinA = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3:0";
            const string coinB = "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4:1";

            // Signed on two chains this node has left: the first on coins A and B, the second on B and a coin the transaction
            // fixed now also spends.
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, first, new[] { coinA, coinB }));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, second, new[] { coinB }.Concat(pin.Inputs.Take(1))));
            var records = FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, request.Hash);
            Assert.Equal(new[] { first, second }, records.Select(r => r.BtcTxId).OrderBy(t => t));
            Assert.Equal(second, FrostSignedWithdrawalEvidence.Get(vault.Uid, request.Hash)!.BtcTxId); // the last one signed
            // Signing the second again refreshes its record; it does not add one.
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, second.ToUpperInvariant(), new[] { coinB }.Concat(pin.Inputs.Take(1))));
            Assert.Equal(2, FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, request.Hash).Count);

            // The fixed transaction shares a coin with the second and none with the first, which may still pay: refused, naming the first.
            var (ok, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, request.Hash, pin.Txid, pin.Inputs);
            Assert.False(ok);
            Assert.Contains(first, why);
        }

        // ── Deposits ────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ADepositInADroppedBlock_StopsCounting_AndCountsAgainWhenItConfirmsAgain()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var kept = Pay(vault.Script, 40_000);
            await MineAndReport(kept);
            var dropped = Pay(vault.Script, 150_000);
            var at = await MineAndReport(dropped);
            Assert.Equal(190_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            // The owner pays a holder out of it while it still counts.
            await Mine(Transfer(vault.Uid, 0.001M));
            Assert.Equal(0.0009M, await Spendable(vault.Uid, Minter));

            // Bitcoin drops the block the deposit was in, and the three that buried it.
            var eventsThrough = Meta.EventsThroughHeight;
            Assert.Equal(at, eventsThrough);
            var branch = await Reorganise(at - 1);

            Assert.Equal(at - 1, Meta.EventsThroughHeight);
            Assert.Equal(branch.Header(Meta.TipHeight).Hash, Meta.TipHash);
            Assert.Equal(branch.Header(at).Hash, BtcAttestStore.HeaderAt(at)!.Hash);
            Assert.Equal(VaultCoinStatus.Orphaned, Coin(dropped, 0).Status);
            Assert.Equal(VaultCoinStatus.Unspent, Coin(kept, 0).Status);
            Assert.Equal(40_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            // What was sent on against the dropped deposit cannot be taken back: the holder keeps it, the owner carries it.
            Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));
            Assert.Equal(-0.0006M, await Spendable(vault.Uid, Minter));
            Assert.False((await Verify(Transfer(vault.Uid, 0.00000001M), Tip + 1)).Ok);         // the owner can debit nothing
            Assert.True((await Verify(Transfer(vault.Uid, 0.0002M, _holder, Minter), Tip + 1)).Ok); // a holder's vBTC is a holder's
            var shown = JObject.Parse(await new VBTCController().GetVaultBitcoin(vault.Uid))["Bitcoin"]!;
            Assert.Equal(Outpoint(dropped, 0), (string)Assert.Single((JArray)shown["OrphanedCoins"]!)["Outpoint"]!);
            Assert.Single((JArray)shown["Coins"]!);
            // The orphaned coin is never chosen for a withdrawal: only the 40,000 can be pinned.
            var request = await Request(vault.Uid, 0.0005M, from: _holder);
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);

            // The same transaction confirms on the new branch, two blocks later: the coin is back, under its outpoint.
            branch.MineEmpty(1);
            var again = await MineAndReport(dropped);
            var coin = Coin(dropped, 0);
            Assert.Equal(again, coin.CreatedInHeight);
            Assert.Equal(190_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            // ...and the withdrawal that was waiting for coins is pinned on it in that same block.
            Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);
            Assert.Equal(VaultCoinStatus.Pinned, coin.Status);
            Assert.Equal(0.0009M, await Spendable(vault.Uid, Minter));
        }

        // ── Completions ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// C-202: a vault created in a block is registered for watching as the block is applied. A decompile that failed
        /// for a reason of this node (its disk: the interpreter's submissions folder, raced by two decompiles at once) was
        /// answered "not a vault", so the vault stayed unwatched on this node alone and the block counted as applied. Such a
        /// fault is now passed on: the block is not applied and is flagged. Code that fails on every node is still "not a
        /// vault", without a flag (round 32: one cheap undecompilable mint must not mark every node's state failed).
        /// </summary>
        [Fact]
        public async Task AVaultWhoseDecompileFailsOnThisNodesDisk_IsNotLeftUnwatched_TheBlockIsFlagged()
        {
            await Start();
            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress());
            var create = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            create.Build();
            var block = new VerifiedXCore.Models.Block { Height = Tip + 1, Hash = $"b{Tip + 1}", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { create } };
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = text =>
            {
                if (text == body) throw new System.Reflection.TargetInvocationException(new UnauthorizedAccessException("Access to the path 'Submissions' is denied."));
            };
            try
            {
                Assert.False(await StateData.UpdateTreis(block));
                Assert.Equal(block.Height, StateData.BlockStartFailedAtHeight);
                Assert.Null(BtcAttestStore.ScriptRowForVault(uid));

                // The same fault answered by the code itself (it fails on every node) is "not a vault", and nothing throws.
                VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = text => { if (text == body) throw new FormatException("not base64"); };
                Assert.False(VBTCService.IsVbtcV2Contract(new SmartContractStateTrei { SmartContractUID = uid + "x", ContractData = body }));
            }
            finally
            {
                VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = null;
                StateData.BlockStartFailedAtHeight = priorFailedAt;
                VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests();
            }
            Assert.True(VBTCService.IsVbtcV2Contract(new SmartContractStateTrei { SmartContractUID = uid + "y", ContractData = body }));   // decompiles once the disk is free
        }

        /// <summary>
        /// C-187: a watched withdrawal's request row is gone only by a fault of this node's store, and Settle / Unsettle
        /// went on without it: the attested row was settled (or reopened) while the request row the owner's balance adds
        /// back was not, so this node alone judged the owner's debits wrongly. Either is now a storage fault: the block is
        /// not applied, and blocks are held until the state is rebuilt.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASettlementOrRewindWhoseRequestRowIsGone_IsNotApplied_AndHoldsBlocks(bool settling)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            await MineAndReport(deposit);
            var request = await Request(vault.Uid, 0.001M);
            var paying = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);

            VfxTx next;
            if (settling)
            {
                var height = _btc.Mine(paying);
                _btc.MineEmpty(Depth);
                next = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(height), height, _btc.HeaderHexes(Meta.TipHeight + 1, height + Depth), BtcAttestRules.EpochOf(Tip + 1))));
            }
            else
            {
                var at = await MineAndReport(paying);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                var branch = _btc.ForkAfter(at - 1);
                branch.MineEmpty((int)(_btc.Tip - (at - 1)) + 2);
                next = RewindTo(branch, at - 1);
            }
            var (ok, why) = await Verify(next, Tip + 1);
            Assert.True(ok, why);                                                    // a healthy node takes it

            VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!.DeleteMany(x => x.TransactionHash == request.Hash);
            StateTreiStatusService.SetSynced(Tip);
            var block = new VerifiedXCore.Models.Block { Height = Tip + 1, Hash = $"b{Tip + 1}", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { next } };
            try
            {
                Assert.False(await StateData.UpdateTreis(block));
                Assert.True(VBTCWithdrawalStoreRebuildService.HoldsBlocks());
                Assert.False(StateTreiStatusService.IsSynced());
            }
            finally { VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests(); }
        }

        [Fact]
        public async Task ACompletedWithdrawal_IsPinnedAgain_AndCompletedAgainByTheSameTransaction()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            await MineAndReport(deposit);
            var request = await Request(vault.Uid, 0.001M);
            var pin = Assert.Single(Row(request, vault.Uid).Pins);
            var paying = BtcTx.Parse(pin.TxHex, Network.Main);
            var at = await MineAndReport(paying);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            Assert.Equal(VBTCWithdrawalStatus.Completed, VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid)!.Status);
            Assert.Equal(0.0005M, await Spendable(vault.Uid, Minter));

            await Reorganise(at - 1);

            // The withdrawal is to be paid again, by the same transaction on the same coin; nothing moved for anyone.
            var row = Row(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);
            Assert.Null(row.SettledTxid);
            Assert.Equal(pin.Txid, Assert.Single(row.Pins).Txid);
            Assert.False(row.Pins[0].Dead);
            Assert.Equal(VaultCoinStatus.Pinned, Coin(deposit, 0).Status);
            Assert.Equal(row.Ref, Coin(deposit, 0).PinnedToRef);
            Assert.Null(Coin(deposit, 0).SpentByTxid);
            Assert.Equal(VaultCoinStatus.Orphaned, Coin(paying, 1).Status);   // its change does not exist yet
            Assert.Equal(150_000, BtcAttestStore.Total(vault.Uid).PinnedSats);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).UnspentSats);
            var reopened = VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid)!;
            Assert.Equal(VBTCWithdrawalStatus.Requested, reopened.Status);
            Assert.False(reopened.IsCompleted);
            Assert.Null(reopened.BTCTxHash);
            Assert.Null(reopened.CompletionTxHash);
            Assert.Equal(0.0005M, await Spendable(vault.Uid, Minter));
            var api = new VBTCController();
            Assert.Equal("Awaiting_BTC_Confirmation", (string)JObject.Parse(await api.CompleteWithdrawal(new VBTCWithdrawalCompletePayload { SmartContractUID = vault.Uid, WithdrawalRequestHash = request.Hash }))["Status"]!);
            Assert.Empty((JArray)JObject.Parse(await api.GetWithdrawalHistory(vault.Uid))["WithdrawalHistory"]!);
            // The signers still sign that transaction and no other.
            Assert.True(BtcWithdrawals.IsPinnedTransaction(request.Hash, vault.Uid, pin.Txid).Ok);

            // It confirms on the new branch.
            var again = await MineAndReport(paying);
            row = Row(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Settled, row.State);
            Assert.Equal(pin.Txid, row.SettledTxid);
            Assert.Equal(VBTCWithdrawalStatus.Completed, VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid)!.Status);
            Assert.Equal(again, Coin(deposit, 0).SpentInHeight);
            Assert.Equal(VaultCoinStatus.Unspent, Coin(paying, 1).Status);
            Assert.Equal(again, Coin(paying, 1).CreatedInHeight);
            Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0.0005M, await Spendable(vault.Uid, Minter));
            Assert.Single((JArray)JObject.Parse(await api.GetWithdrawalHistory(vault.Uid))["WithdrawalHistory"]!);
        }

        [Fact]
        public async Task AWithdrawalPinnedOnChangeThatNoLongerExists_StaysPinned_AndIsPaidOnceTheChangeIsBack()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var deposit = Pay(vault.Script, 150_000);
            await MineAndReport(deposit);
            var first = await Request(vault.Uid, 0.001M);
            var firstTx = BtcTx.Parse(Row(first, vault.Uid).Pins[0].TxHex, Network.Main);
            var at = await MineAndReport(firstTx);
            // A second withdrawal is pinned on the change of the first.
            var second = await Request(vault.Uid, 0.0003M);
            var secondPin = Assert.Single(Row(second, vault.Uid).Pins);
            Assert.Equal(new[] { Outpoint(firstTx, 1) }, secondPin.Inputs);

            await Reorganise(at - 1);

            // The first is to be paid again. The second keeps its transaction although its coin is not there:
            // signatures for it may be out, and nothing else is ever signed for it.
            Assert.Equal(VaultWithdrawalState.Pinned, Row(first, vault.Uid).State);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(second, vault.Uid).State);
            Assert.Equal(secondPin.Txid, Assert.Single(Row(second, vault.Uid).Pins).Txid);
            var change = Coin(firstTx, 1);
            Assert.Equal(VaultCoinStatus.Orphaned, change.Status);
            Assert.Equal(Row(second, vault.Uid).Ref, change.PinnedToRef);
            Assert.Equal(150_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0.0002M, await Spendable(vault.Uid, Minter));           // 0.0015 - 0.001 - 0.0003, as before
            // The signers lead the transaction that can be broadcast, not the one whose coin Bitcoin does not have.
            var led = new List<string>();
            BtcWithdrawalSigner.SignAndBroadcast = (_, p) => { led.Add(p.Txid); return Task.FromResult((true, p.Txid)); };
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            await BtcWithdrawalSigner.TickAsync(Signers[1].Address, Tip + 100);
            Assert.Equal(new[] { firstTx.GetHash().ToString() }, led);

            // The first confirms again: its change is back and is the second's coin at once.
            await MineAndReport(firstTx);
            change = Coin(firstTx, 1);
            Assert.Equal(VaultCoinStatus.Pinned, change.Status);
            Assert.Equal(Row(second, vault.Uid).Ref, change.PinnedToRef);
            Assert.Equal(VaultWithdrawalState.Settled, Row(first, vault.Uid).State);
            await MineAndReport(BtcTx.Parse(secondPin.TxHex, Network.Main));
            Assert.Equal(VaultWithdrawalState.Settled, Row(second, vault.Uid).State);
            Assert.Equal(20_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0.0002M, await Spendable(vault.Uid, Minter));
        }

        [Fact]
        public async Task ACompletedBridgeExit_IsOpenAgain_AndCompletedAgain_WithTheOwnerChargedOnceThroughout()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await MineAndReport(Pay(vault.Script, 1_000_000));
            var lockId = Guid.NewGuid().ToString("N");
            await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.004M, AmountSats = 400_000L, EvmDestination = "0x" + new string('a', 40) }));
            var burn = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            VfxTx Exit(string burnHash) => SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
            {
                Function = "VBTCBridgeExitToBTC()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.004M, AmountSats = 400_000L,
                TotalAmount = 0.004M, TotalAmountSats = 400_000L, BtcDestination = BtcDest, BaseBurnTxHash = burnHash,
                Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = 0.004M } },
            }, free: true);
            await Mine(Exit(burn));
            VaultWithdrawalRow Part() => BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(VBTCBridgeBtcExitState.GetByBurnHash(burn)!, vault.Uid))!;
            var paying = BtcTx.Parse(Part().Pins[0].TxHex, Network.Main);
            var at = await MineAndReport(paying);
            Assert.True(VBTCBridgeBtcExitState.GetByBurnHash(burn)!.IsComplete);
            Assert.Equal(400_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));

            await Reorganise(at - 1);

            Assert.Equal(VaultWithdrawalState.Pinned, Part().State);
            var open = VBTCBridgeBtcExitState.GetByBurnHash(burn)!;
            Assert.False(open.IsComplete);
            Assert.Null(open.BtcTxHash);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            Assert.Equal(1_000_000, BtcAttestStore.Total(vault.Uid).PinnedSats);
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));           // 1.0 held - 0.4 locked, as before the exit paid
            // The burn was paid for once and its exit is open: it cannot be used for another exit meanwhile.
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
            var (ok, why) = await Verify(Exit(burn), Tip + 1);
            Assert.False(ok);
            Assert.Contains("Duplicate Base burn", why);

            await MineAndReport(paying);
            Assert.Equal(VaultWithdrawalState.Settled, Part().State);
            var done = VBTCBridgeBtcExitState.GetByBurnHash(burn)!;
            Assert.True(done.IsComplete);
            Assert.Equal(paying.GetHash().ToString(), done.BtcTxHash);
            Assert.Equal(400_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));
        }

        // ── What is not taken back ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AWithdrawalMadeVoidByADroppedBlock_StaysVoid_AndItsCoinIsFreeAgain()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            await MineAndReport(deposit);
            await Mine(Transfer(vault.Uid, 0.001M));
            var request = await Request(vault.Uid, 0.001M, from: _holder);
            var pin = Row(request, vault.Uid).Pins[0];
            // The coin leaves in a transaction nobody pinned; the holder is refunded.
            var foreign = Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 20_000), (vault.Script, 129_000));
            var at = await MineAndReport(foreign);
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault.Uid).State);
            Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));

            // Bitcoin drops that block. The refund happened in a VFX block and stands: the withdrawal stays closed.
            await Reorganise(at - 1);
            var row = Row(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Void, row.State);
            Assert.True(row.Pins[0].Dead);
            Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));
            var coin = Coin(deposit, 0);
            Assert.Equal(VaultCoinStatus.Unspent, coin.Status);
            Assert.Null(coin.PinnedToRef);
            Assert.Null(coin.SpentByTxid);
            Assert.Equal(VaultCoinStatus.Orphaned, Coin(foreign, 1).Status);
            Assert.Equal(150_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0.0005M, await Spendable(vault.Uid, Minter));
            // No signer signs the closed withdrawal's transaction any more.
            Assert.False(BtcWithdrawals.IsPinnedTransaction(request.Hash, vault.Uid, pin.Txid).Ok);

            // If that transaction was already signed and broadcast, Bitcoin can now confirm it. The chain then sees a
            // coin leave that nothing was owed for: the Bitcoin is gone, nothing is completed, and the owner carries it.
            await MineAndReport(BtcTx.Parse(pin.TxHex, Network.Main));
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault.Uid).State);
            Assert.Equal(VaultCoinStatus.Spent, Coin(deposit, 0).Status);
            Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));
            Assert.Equal(-0.0005M, await Spendable(vault.Uid, Minter));
        }

        // ── The rules ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A copy of a rewind the mempool holds is refused before it is verified, as a report's copy is: each copy used to
        /// cost a full check of its signatures and headers (fourth review, round 10). A copy too poorly signed to pass
        /// verification shows it: it is refused as a copy, not for its signatures.
        /// </summary>
        [Fact]
        public async Task ACopyOfAHeldRewind_IsRefusedBeforeItIsVerified()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = await MineAndReport(Pay(vault.Script, 40_000));
            var branch = _btc.ForkAfter(at - 1);
            branch.MineEmpty((int)(_btc.Tip - at) + 3);
            var held = RewindTo(branch, at - 1);
            held.TransactionRating = await TransactionRatingService.GetTransactionRating(held);
            var admitted = await TransactionValidatorService.VerifyTX(held);
            Assert.True(admitted.Item1, admitted.Item2);
            TransactionData.GetPool().InsertSafe(held);

            var copy = RewindTo(branch, at - 1, signers: Signers.Take(1));
            copy.Timestamp = held.Timestamp + 1;
            copy.Build();
            var (ok, why) = await TransactionValidatorService.VerifyTX(copy);
            Assert.False(ok);
            Assert.Contains("already in the mempool", why);
        }

        [Fact]
        public async Task ARewind_NeedsAHeavierBranch_TwoThirdsOfTheSigners_AndSomethingToTakeBack()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            var at = await MineAndReport(deposit);
            _btc.MineEmpty(2);
            var tip = Meta.TipHeight;                                  // at + Depth
            var branch = _btc.ForkAfter(at - 1);
            branch.MineEmpty(Depth + 6);

            async Task Refused(VfxTx tx, string because)
            {
                var (ok, why) = await Verify(tx, Tip + 1);
                Assert.False(ok, "accepted in a block");
                Assert.Contains(because, why);
                Assert.False((await TransactionValidatorService.VerifyTX(tx)).Item1);
            }

            // As much work as it replaces is not more work.
            await Refused(RewindTo(branch, at - 1, headers: Depth + 1), "do not carry more work");
            // Two of four signers are not two thirds.
            await Refused(RewindTo(branch, at - 1, signers: Signers.Take(2)), "3 of 4 are required");
            // Headers that are not the branch above that height.
            await Refused(Signed(BtcBlockScanner.BuildRewind(at - 1, branch.HeaderHexes(at + 1, at + Depth + 2), 0)), "does not extend");
            // Nothing was applied above the events-through height: that is a report's header replacement, not a rewind.
            var above = _btc.ForkAfter(at);
            above.MineEmpty(Depth + 3);
            await Refused(RewindTo(above, at), "no events were applied above that height");
            await Refused(RewindTo(above, tip), "nothing above that height");
            // Not below the checkpoint.
            await Refused(Signed(BtcBlockScanner.BuildRewind(Checkpoint - 1, branch.HeaderHexes(Checkpoint, Checkpoint + 3), 0)), "below the checkpoint");
            // Headers only.
            var withBlock = BtcBlockScanner.BuildRewind(at - 1, branch.HeaderHexes(at, at + Depth + 1), 0);
            withBlock.BlockHeight = at;
            await Refused(Signed(withBlock), "a height and headers only");

            // A rewind and a report are different transactions and different signed texts.
            var rewind = BtcBlockScanner.BuildRewind(at - 1, branch.HeaderHexes(at, at + Depth + 1), 0);
            var asReport = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REPORT, Signed(rewind).Data);
            await Refused(asReport, "carried by its own transaction type");
            var replacement = BtcBlockScanner.BuildHeaderReplacement(at - 1, branch.HeaderHexes(at, at + Depth + 1), 0);
            replacement.Signatures = Signers.Take(3).Select(v => Sign(v, replacement)).ToList();
            await Refused(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REORG, replacement.ToCanonicalJson()), "a rewind says that it is one");
            await Refused(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REPORT, replacement.ToCanonicalJson()), "that takes a rewind");
            Assert.NotEqual(rewind.Hash(), replacement.Hash());

            // The envelope is the report's: no sender, no value, the sentinel signature.
            var good = RewindTo(branch, at - 1);
            var signedBySomebody = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REORG, good.Data);
            signedBySomebody.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(signedBySomebody.Hash, Signers[0].Key, Signers[0].Pub);
            Assert.False((await Verify(signedBySomebody, Tip + 1)).Ok);

            // A block carries one report or one rewind, not both.
            var state = new BtcAttestBlockRules.State();
            Assert.True(BtcAttestBlockRules.TryRegister(good, state).Ok);
            var also = Signed(BtcBlockScanner.BuildQuiet(new List<string>(), 0, _btc.Header(_btc.Tip).Hash));
            Assert.Equal(BtcAttestBlockRules.OneReportReason, BtcAttestBlockRules.TryRegister(also, state).Reason);

            // The good one is accepted, once: afterwards there is nothing left for it to take back.
            Assert.True((await Verify(good, Tip + 1)).Ok);
            await Apply(Tip + 1, good);
            Assert.Equal(at - 1, Meta.EventsThroughHeight);
            Assert.Equal(VaultCoinStatus.Orphaned, Coin(deposit, 0).Status);
            await Refused(good, "no events were applied above that height");
            // Applied a second time by a block that should not carry it, it changes nothing.
            var coinsBefore = JsonConvert.SerializeObject(BtcAttestStore.CoinsOf(vault.Uid));
            await Apply(Tip + 1, good);
            Assert.Equal(coinsBefore.Replace($"\"LastModifiedHeight\":{Tip}", ""), JsonConvert.SerializeObject(BtcAttestStore.CoinsOf(vault.Uid)).Replace($"\"LastModifiedHeight\":{Tip}", ""));
            Assert.Equal(at - 1, Meta.EventsThroughHeight);
        }

        /// <summary>
        /// A rewind built from the stored headers plus the next real Bitcoin header carries more work than the headers it
        /// "replaces", connects at the rewind point and is valid Bitcoin, with no reorganisation behind it. Two thirds of
        /// the signers could sign one to undo applied deposits. From RewindMustDivergeHeight a rewind's branch must leave
        /// the stored chain at its rewind point, as a report's header replacement already had to; below the height it is
        /// judged as before.
        /// </summary>
        [Fact]
        public async Task ARewindOfTheStoredHeadersPlusOneMore_IsRefused_FromItsHeight()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            var at = await MineAndReport(deposit);
            _btc.MineEmpty(1);                                         // the next real block, not yet attested
            var noReorg = RewindTo(_btc, at - 1);                       // the stored headers from `at`, and that one
            var prior = Globals.RewindMustDivergeHeight;
            try
            {
                Globals.RewindMustDivergeHeight = Tip + 1;
                var (ok, why) = await Verify(noReorg, Tip + 1);
                Assert.False(ok, "accepted in a block");
                Assert.Contains("does not leave the stored chain", why);
                var (admitted, reason) = await TransactionValidatorService.VerifyTX(noReorg);
                Assert.False(admitted);
                Assert.Contains("does not leave the stored chain", reason);

                // Carried by a block anyway, it takes nothing back.
                await Apply(Tip + 1, noReorg);
                Assert.Equal(at, Meta.EventsThroughHeight);
                Assert.Equal(VaultCoinStatus.Unspent, Coin(deposit, 0).Status);

                // A real reorganisation is still taken back: a branch that leaves the stored chain at the rewind point.
                var branch = _btc.ForkAfter(at - 1);
                branch.MineEmpty(Depth + 6);
                var real = RewindTo(branch, at - 1);
                Assert.True((await Verify(real, Tip + 1)).Ok);

                // Below the height, the old rule: more work is enough.
                Globals.RewindMustDivergeHeight = Tip + 2;
                Assert.True((await Verify(noReorg, Tip + 1)).Ok);
            }
            finally { Globals.RewindMustDivergeHeight = prior; }
        }

        /// <summary>#171: a coin frozen by a spend too large to carry comes back when Bitcoin drops the block of that spend.</summary>
        [Fact]
        public async Task ARewindBelowAFreeze_UnfreezesTheCoin_AndItCountsAgain()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var a = Pay(vault.Script, 50_000);
            await MineAndReport(a);
            var other = Elsewhere();
            var at = await MineAndReport(Pay(new[] { new OutPoint(a.GetHash(), 0) }, Enumerable.Range(0, 3_300).Select(_ => (other, 1_000L)).ToArray()));
            Assert.Equal(VaultCoinStatus.Frozen, Coin(a, 0).Status);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).HeldSats);

            await Reorganise(at - 1);
            Assert.Equal(VaultCoinStatus.Unspent, Coin(a, 0).Status);
            Assert.Null(Coin(a, 0).SpentByTxid);
            Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).HeldSats);
        }

        /// <summary>
        /// #295 / #644: a rewind orphans a deposit. On the new branch its transaction confirms lower, in the same block as a
        /// spend too large to carry. The report makes the coin again and should freeze it, but the freeze rule read the
        /// stored row's height, the one of the dropped branch, judged the coin made after the spend and skipped the freeze:
        /// Bitcoin the vault no longer had kept counting as backing. From FreezeRecreatedCoinHeight the coin is of this block.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACoinMadeAgainLowerAndSpentOversizedInItsBlock_IsFrozen(bool fromTheHeight)
        {
            var prior = Globals.FreezeRecreatedCoinHeight;
            Globals.FreezeRecreatedCoinHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var shared = _btc.Tip;
                _btc.MineEmpty(3);
                var deposit = Pay(vault.Script, 50_000);
                var first = await MineAndReport(deposit);
                Assert.Equal(first, Coin(deposit, 0).CreatedInHeight);

                var branch = _btc.ForkAfter(shared);
                var tooLarge = Pay(new[] { new OutPoint(deposit.GetHash(), 0) }, Enumerable.Range(0, 3_300).Select(_ => (Elsewhere(), 1_000L)).ToArray());
                var lower = branch.Mine(deposit, tooLarge);                              // lower than where it was
                Assert.True(lower < first);
                branch.MineEmpty((int)(_btc.Tip - shared) + 2);
                var rewind = RewindTo(branch, shared);
                Assert.True((await Verify(rewind, Tip + 1)).Ok);
                await Apply(Tip + 1, rewind);
                _btc = branch;
                Assert.Equal(VaultCoinStatus.Orphaned, Coin(deposit, 0).Status);

                var headers = _btc.HeaderHexes(Meta.TipHeight + 1, Math.Max(Meta.TipHeight, lower + Depth));
                var report = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(lower), lower, headers, BtcAttestRules.EpochOf(Tip + 1))));
                var (ok, why) = await Verify(report, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, report);

                Assert.Equal(fromTheHeight ? VaultCoinStatus.Frozen : VaultCoinStatus.Unspent, Coin(deposit, 0).Status);
                Assert.Equal(fromTheHeight ? 0 : 50_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            }
            finally { Globals.FreezeRecreatedCoinHeight = prior; }
        }

        [Fact]
        public async Task ARewindCanReachBackOverSeveralReportedBlocks_AndEachIsReportedAgainInOrder()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var a = Pay(vault.Script, 100_000);
            var b = Pay(vault.Script, 60_000);
            var c = Pay(vault.Script, 30_000);
            var first = await MineAndReport(a);
            await MineAndReport(b);
            await MineAndReport(c);
            Assert.Equal(190_000, BtcAttestStore.Total(vault.Uid).HeldSats);

            // Everything from the first deposit's block on is replaced.
            var branch = await Reorganise(first - 1);
            Assert.Equal(first - 1, Meta.EventsThroughHeight);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.All(new[] { a, b, c }, tx => Assert.Equal(VaultCoinStatus.Orphaned, Coin(tx, 0).Status));

            // On the new branch they confirm in another order, and one of them never does.
            await MineAndReport(c);
            await MineAndReport(a);
            Assert.Equal(130_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(VaultCoinStatus.Orphaned, Coin(b, 0).Status);
            Assert.True(Coin(c, 0).CreatedInHeight < Coin(a, 0).CreatedInHeight);
            Assert.Equal(branch.Tip, _btc.Tip);
        }

        /// <summary>
        /// A withdrawal has two transactions (its fee was raised). The first confirms, and another withdrawal is pinned
        /// on its change. Bitcoin then drops that block and confirms the second transaction instead. The first can
        /// never confirm now, so its change will never exist: the withdrawal pinned on it can never be paid. It is
        /// closed and refunded, and its requester asks again; left as it was it would have stayed pinned for good.
        /// </summary>
        [Fact]
        public async Task AWithdrawalPinnedOnChangeThatCanNeverExist_IsClosedAndRefunded()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            await MineAndReport(deposit);
            await Mine(Transfer(vault.Uid, 0.0003M));
            var first = await Request(vault.Uid, 0.001M);
            await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN,
                new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = vault.Uid, WithdrawalRequestHash = first.Hash, FeeRate = 25 }));
            var pins = Row(first, vault.Uid).Pins;
            var (lower, higher) = (BtcTx.Parse(pins[0].TxHex, Network.Main), BtcTx.Parse(pins[1].TxHex, Network.Main));

            // The lower-fee transaction confirms; a holder's withdrawal is pinned on its change.
            var at = await MineAndReport(lower);
            Assert.Equal(VaultWithdrawalState.Settled, Row(first, vault.Uid).State);
            var second = await Request(vault.Uid, 0.0003M, from: _holder);
            Assert.Equal(new[] { Outpoint(lower, 1) }, Row(second, vault.Uid).Pins[0].Inputs);
            Assert.Equal(0M, await Spendable(vault.Uid, _holder));

            // Bitcoin drops that block. The first withdrawal is to be paid again; the second rests on a coin that is not there.
            await Reorganise(at - 1);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(first, vault.Uid).State);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(second, vault.Uid).State);
            Assert.Equal(VaultCoinStatus.Orphaned, Coin(lower, 1).Status);

            // The higher-fee transaction confirms on the new branch. The lower one never can.
            await MineAndReport(higher);
            Assert.Equal(VaultWithdrawalState.Settled, Row(first, vault.Uid).State);
            Assert.Equal(pins[1].Txid, Row(first, vault.Uid).SettledTxid);
            var closed = Row(second, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Void, closed.State);
            Assert.Contains("can never exist", closed.WaitingReason);
            Assert.Equal(0.0003M, await Spendable(vault.Uid, _holder));
            Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0.0002M, await Spendable(vault.Uid, Minter));

            // The holder asks again, and is pinned on the change that does exist.
            var again = await Request(vault.Uid, 0.0003M, from: _holder);
            Assert.Equal(new[] { Outpoint(higher, 1) }, Row(again, vault.Uid).Pins[0].Inputs);
        }
    }
}
