using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Bitcoin facts in consensus, part 12: a bridge exit that pays Bitcoin out of vaults the chain watches
    /// (docs/PLAN-vBTC-Bitcoin-Attestation.md, 5.6). The casters send the exit transaction and nothing after it. The
    /// Bitcoin transaction of every vault the exit draws on is fixed in that block (all of them or none), the vaults'
    /// signers sign only those, Bitcoin showing them completes the exit, and an exit that could not be pinned is failed
    /// by rule with its locks restored. Transactions are judged as block validation judges them and applied with
    /// UpdateTreis, under the bridge rules that are live on the network (submitter must be a caster).
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BtcAttest12_BridgeExitTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private Btc _btc = new(Checkpoint - 11);
        private readonly V _holder = NewKey();
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorGuard = Globals.BridgeIntraBlockGuardHeight;
        private readonly long _priorExitTakeover = Globals.ExitPartTakeoverHeight;
        private readonly long _priorBurnRefund = Globals.BridgeBurnRefundHeight;
        private readonly long _priorMinPayout = Globals.ExitMinPayoutHeight;
        private readonly long _priorFullReference = Globals.BridgeExitFullReferenceHeight;
        private readonly Func<VaultWithdrawalRow, VaultPin, Task<(bool, string)>> _realSign = BtcWithdrawalSigner.SignAndBroadcast;
        private readonly Func<VerifiedXCore.Bitcoin.Attestation.VaultPin, Task<NBitcoin.Transaction?>> _realKnown = BtcWithdrawalSigner.SignedCopyOnBitcoin;

        /// <summary>The caster that sends the exits.</summary>
        private V Caster => Signers[0];

        public BtcAttest12_BridgeExitTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.BootstrapCasterAddresses.Add(Caster.Address);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
            BtcWithdrawalSigner.ForgetAttempts();
        }

        public override void Dispose()
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = null;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _realKnown;
            BtcWithdrawalSigner.ForgetAttempts();
            Globals.BootstrapCasterAddresses.Remove(Caster.Address);
            Globals.BridgeIntraBlockGuardHeight = _priorGuard;
            Globals.ExitPartTakeoverHeight = _priorExitTakeover;
            Globals.BridgeBurnRefundHeight = _priorBurnRefund;
            Globals.ExitMinPayoutHeight = _priorMinPayout;
            Globals.ExitPartUnpaidRefundHeight = _priorUnpaidRefund;
            Globals.BridgeExitFullReferenceHeight = _priorFullReference;
            foreach (var signer in Signers.Skip(1)) Globals.BootstrapCasterAddresses.Remove(signer.Address); // seated by the refund tests
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        // ── Bitcoin side ────────────────────────────────────────────────────────────────────────────────────

        private async Task<BtcTx> Deposit(NBitcoin.Script vault, long sats)
        {
            var tx = Pay(vault, sats);
            await Report(_btc.Mine(tx));
            return tx;
        }

        /// <summary>Buries a Bitcoin block and has the validators report it.</summary>
        private async Task Report(long bitcoinHeight)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1)));
            var tx = Signed(report);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        /// <summary>Bitcoin reorganises: the blocks above <paramref name="sharedHeight"/> are replaced by a longer branch, and the validators sign the rewind.</summary>
        private async Task Reorganise(long sharedHeight)
        {
            var branch = _btc.ForkAfter(sharedHeight);
            branch.MineEmpty((int)(_btc.Tip - sharedHeight) + 2);
            var count = (int)(BtcAttestStore.GetMeta()!.TipHeight - sharedHeight) + 1;
            var rewind = Signed(BtcBlockScanner.BuildRewind(sharedHeight, branch.HeaderHexes(sharedHeight + 1, sharedHeight + count), BtcAttestRules.EpochOf(Tip + 1)));
            var (ok, why) = await Verify(rewind, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, rewind);
            _btc = branch;
        }

        /// <summary>What the vault's signers do with a pin: sign exactly that transaction and broadcast it. Here it is mined.</summary>
        private async Task<BtcTx> SignAndConfirm(VaultPin pin)
        {
            var tx = BtcTx.Parse(pin.TxHex, Network.Main);
            Assert.Equal(pin.Txid, tx.GetHash().ToString());
            await Report(_btc.Mine(tx));
            return tx;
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

        private VfxTx Transfer(string vault, decimal amount, V? from = null, V? to = null) =>
            SignedBy(from ?? Minter, (to ?? _holder).Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = (from ?? Minter).Address, ToAddress = (to ?? _holder).Address, Amount = amount });

        private VfxTx Request(string vault, decimal amount, V? from = null, int feeRate = 10) =>
            SignedBy(from ?? Minter, (from ?? Minter).Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") });

        private static VaultWithdrawalRow WithdrawalRow(VfxTx request, string vault) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault))!;

        /// <summary>A holder locks vBTC of a vault for the bridge; returns the lock's id.</summary>
        private async Task<string> Lock(string vault, decimal amount, V? from = null, string? id = null)
        {
            var lockId = id ?? Guid.NewGuid().ToString("N");
            await Mine(SignedBy(from ?? Minter, (from ?? Minter).Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = lockId, Amount = amount, AmountSats = (long)(amount * 100_000_000M), EvmDestination = "0x" + new string('a', 40) }));
            Assert.NotNull(VBTCBridgeLockState.GetByLockId(lockId));
            return lockId;
        }

        private static string NewBurn() => "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        /// <summary>The exit transaction a caster sends for a burn on Base: which locks pay it, and where the Bitcoin goes.</summary>
        private VfxTx Exit(string burn, string destination, params (string LockId, string Vault, decimal Amount)[] allocations)
        {
            var total = allocations.Sum(a => a.Amount);
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
            {
                Function = "VBTCBridgeExitToBTC()", ContractUID = allocations[0].Vault, LockId = allocations[0].LockId,
                Amount = total, AmountSats = (long)(total * 100_000_000M), TotalAmount = total, TotalAmountSats = (long)(total * 100_000_000M),
                BtcDestination = destination, BaseBurnTxHash = burn,
                Allocations = allocations.Select(a => new PoolUnlockAllocation { LockId = a.LockId, SmartContractUID = a.Vault, UnlockAmount = a.Amount }).ToList(),
            }, free: true);
        }

        private VfxTx ExitComplete(string burn, string btcTxid) =>
            SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE,
                new { Function = "VBTCBridgeExitToBTCComplete()", BaseBurnTxHash = burn, BtcTxHash = btcTxid }, free: true);

        private VfxTx ExitFail(string burn, VfxTx exit, params (string LockId, string Vault, decimal Amount)[] allocations) =>
            SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, new
            {
                Function = "VBTCBridgeExitToBTCFail()", BaseBurnTxHash = burn, ExitTxHash = exit.Hash, Reason = "test",
                FailedAllocations = allocations.Select(a => new PoolUnlockAllocation { LockId = a.LockId, SmartContractUID = a.Vault, UnlockAmount = a.Amount }).ToList(),
            }, free: true);

        /// <summary>Judged as a block's transaction, then mined in the next block.</summary>
        private async Task<VfxTx> Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return tx;
        }

        private async Task RefusedInBlock(VfxTx tx, string because, long? height = null)
        {
            var (ok, why) = await Verify(tx, height ?? Tip + 1);
            Assert.False(ok, "accepted in a block");
            Assert.Contains(because, why);
        }

        /// <summary>One vault's part of the exit the chain holds for a burn (its latest attempt).</summary>
        private static VaultWithdrawalRow Part(string burn, string vault) => BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(Record(burn), vault))!;
        private static VBTCBridgeBtcExitState Record(string burn) => VBTCBridgeBtcExitState.GetByBurnHash(burn)!;

        private async Task<decimal> Spendable(string vault, V who) =>
            (await VBTCService.TryGetAvailableTransparentVbtcBalance(vault, who.Address)).availableBalance;

        /// <summary>What a ceremony leader announces to the signers for a transaction: the bytes, the coins it spends, and every input's sighash.</summary>
        private static FrostSigningStartRequest Announce(string vault, NBitcoin.Script vaultScript, string reference, BtcTx tx, string leader)
        {
            var prevouts = tx.Inputs.Select(i =>
            {
                var coin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N));
                return new PinnedWithdrawalCoin { TxId = i.PrevOut.Hash.ToString(), Vout = i.PrevOut.N, ValueSats = (ulong)(coin?.ValueSats ?? 77_777), ScriptPubKeyHex = vaultScript.ToHex() };
            }).ToList();
            var spent = prevouts.Select(p => new TxOut(Money.Satoshis((long)p.ValueSats), NBitcoin.Script.FromHex(p.ScriptPubKeyHex))).ToArray();
            var precomputed = tx.PrecomputeTransactionData(spent);
            var sighashes = Enumerable.Range(0, tx.Inputs.Count)
                .Select(i => Convert.ToHexString(tx.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default }).ToBytes()).ToLowerInvariant())
                .ToList();
            return new FrostSigningStartRequest
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = vault, WithdrawalRequestHash = reference, LeaderAddress = leader,
                MessageHash = sighashes[0], InputIndex = 0, InputCount = tx.Inputs.Count, AllInputSighashes = sighashes,
                UnsignedTxHex = tx.ToHex(), Prevouts = prevouts, Timestamp = TimeUtil.GetTime(),
            };
        }

        // ── The ordinary path ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A lock's look-up trims its id and ignores case, while the duplicate check (in the exit and across a block)
        /// compared ids exactly: "L1" and "l1 " drew on one lock twice, the second draw failed at apply and the part was
        /// paid in full anyway. A lock is named by its own id exactly, and asked for no more than it holds (fourth review,
        /// round 11).
        /// </summary>
        /// <summary>
        /// Whether a burn was already used reads the locks an exit drew and the exit records; the bridge's other locks are
        /// not read, so locks that stay after redemption, a holder's one-satoshi ones included, do not make every exit's
        /// check longer. A burn is found under any spelling as before. And an exit is checked against them only once its
        /// sender has signed it.
        /// </summary>
        [Fact]
        public async Task WhetherABurnWasUsed_ReadsOnlyTheLocksAnExitDrew_AndOnlyForASignedExit()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var locks = VBTCBridgeLockState.GetCollection();
            locks.InsertBulk(Enumerable.Range(0, 20_000).Select(i => new VBTCBridgeLockState
            {
                LockId = $"dust-{i}-{Guid.NewGuid():N}", SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Amount = 0.00000001M, AmountSats = 1, EvmDestination = "0x" + new string('a', 40),
            }));
            // Locks drawn by exits, their burns written as the transactions spelled them.
            var bare = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var positioned = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            locks.Insert(new VBTCBridgeLockState { LockId = "drawn-1", SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, ExitBurnTxHash = " 0x" + bare.ToUpperInvariant() });
            locks.Insert(new VBTCBridgeLockState { LockId = "drawn-2", SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, ExitBurnTxHash = positioned + ":2" });

            Assert.True(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(bare));
            Assert.True(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere("0x" + bare + ":0"));
            Assert.True(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(positioned));
            Assert.True(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere("0X" + positioned.ToUpperInvariant() + ":2"));
            Assert.False(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(positioned + ":3"));

            var unknown = NewBurn();
            VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(unknown); // warm
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++) Assert.False(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(unknown));
            timer.Stop();
            Assert.True(timer.ElapsedMilliseconds < 500, $"20 checks took {timer.ElapsedMilliseconds} ms");

            // An exit naming the watched vault that its sender did not sign is refused before any lock is read.
            var unsigned = Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.004M));
            unsigned.Signature = null;
            timer.Restart();
            for (var i = 0; i < 20; i++)
                Assert.Equal((false, "Signature cannot be null."), await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(unsigned));
            timer.Stop();
            Assert.True(timer.ElapsedMilliseconds < 500, $"20 unsigned exits took {timer.ElapsedMilliseconds} ms");
            var (ok, why) = await Verify(unsigned, Tip + 1);
            Assert.False(ok);
            Assert.Equal("Signature cannot be null.", why);
        }

        [Fact]
        public async Task AnExit_NamesEachLockByItsOwnId_AndAsksNoMoreThanItHolds()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.002M), (lockId.ToUpperInvariant(), vault.Uid, 0.002M)), "a lock is named by its own id");
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (lockId + " ", vault.Uid, 0.004M)), "a lock is named by its own id");
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.002M), (lockId, vault.Uid, 0.002M)), "twice");
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.00400001M)), "it holds");
            // The first version's single-lock shape, naming no watched contract but a watched vault's lock: refused, as an
            // exit from that vault (it was recorded with no part, and its burn was used for good; round 12).
            var single = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
            {
                Function = "VBTCBridgeExitToBTC()", ContractUID = Guid.NewGuid().ToString("N") + ":1", LockId = lockId,
                Amount = 0.004M, AmountSats = 400_000L, BtcDestination = BtcDest, BaseBurnTxHash = NewBurn(),
            }, free: true);
            await RefusedInBlock(single, "carries its allocations");
            // ... also when the lock's id is given as a JSON number, which validation and apply read as its digits (round 13).
            var numbered = await Lock(vault.Uid, 0.002M, id: "777" + Random.Shared.Next(100_000, 999_999));
            var numeric = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
            {
                Function = "VBTCBridgeExitToBTC()", ContractUID = Guid.NewGuid().ToString("N") + ":1", LockId = long.Parse(numbered),
                Amount = 0.002M, AmountSats = 200_000L, BtcDestination = BtcDest, BaseBurnTxHash = NewBurn(),
            }, free: true);
            await RefusedInBlock(numeric, "carries its allocations");
            // ... and naming an older vault and a lock that does not exist: it drew no lock and had that vault's signers
            // pay the burn (round 14). The shape is refused from the recording height.
            var older = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
            {
                Function = "VBTCBridgeExitToBTC()", ContractUID = Guid.NewGuid().ToString("N") + ":1", LockId = "made-up",
                Amount = 0.002M, AmountSats = 200_000L, BtcDestination = BtcDest, BaseBurnTxHash = NewBurn(),
            }, free: true);
            await RefusedInBlock(older, "carries its allocations");
            // Allocations that add up to one satoshi more than the burn: refused (they took it from the pool; round 14).
            var over = JObject.Parse(Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.002M)).Data);
            over["TotalAmount"] = 0.00199999M;
            over["TotalAmountSats"] = 199_999L;
            await RefusedInBlock(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, over, free: true), "add up to");
            // An allocation's fields named in another case, or twice in two cases: refused (apply reads either; round 16).
            foreach (var spelled in new[] { "\"lockId\":\"" + lockId + "\"", "\"LockId\":\"other\",\"lockId\":\"" + lockId + "\"" })
            {
                var data = JObject.Parse(Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.002M)).Data);
                data["Allocations"] = JArray.Parse("[{" + spelled + ",\"UnlockAmount\":0.002,\"SmartContractUID\":\"" + vault.Uid + "\"}]");
                await RefusedInBlock(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true), "named exactly");
            }
            // ... or a fraction of a satoshi more, in the total and the allocation alike (round 15).
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.002000009M)), "decimal places");
        }

        /// <summary>
        /// The block guard keyed an exit to Bitcoin on ExitBurnTxHash, a field the exit never reads: one committee caster
        /// gave two copies of an exit their own made-up ExitBurnTxHash and spelled the burn differently, both passed in one
        /// block, and the second drew its locks, found the burn's record taken and was never paid or restored (fifth
        /// review, round 13). The guard keys the exit on the burn it redeems, and apply draws nothing for a burn that has
        /// an exit already.
        /// </summary>
        [Fact]
        public async Task TwoCopiesOfOneBurnsExit_InOneBlock_TheSecondIsRefused_AndDrawsNothingIfApplied()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var first = await Lock(vault.Uid, 0.002M);
            var second = await Lock(vault.Uid, 0.002M);
            var burn = NewBurn();
            VfxTx Copy(string spelling, string lockId)
            {
                var data = JObject.Parse(Exit(spelling, BtcDest, (lockId, vault.Uid, 0.002M)).Data);
                data["ExitBurnTxHash"] = NewBurn();
                return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
            }
            var one = Copy(burn, first);
            var two = Copy("0x" + burn[2..].ToUpperInvariant(), second);
            // Each passes on the chain's stored state; the block's guard takes the first and refuses the second.
            Assert.True((await Verify(one, Tip + 1)).Ok);
            Assert.True((await Verify(two, Tip + 1)).Ok);
            var guard = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(one, guard, Tip + 1).Ok);
            var (ok, why) = BridgeIntraBlockGuard.TryRegister(two, guard, Tip + 1);
            Assert.False(ok);
            Assert.Contains("Duplicate Base burn", why);

            // Applied anyway (as an older node would have): the second copy draws nothing.
            await Apply(Tip + 1, one, two);
            Assert.True(VBTCBridgeLockState.GetByLockId(first)!.IsUnlocked);
            var untouched = VBTCBridgeLockState.GetByLockId(second)!;
            Assert.False(untouched.IsUnlocked);
            Assert.Equal(200_000, untouched.RemainingAmountSats);
            Assert.Equal(one.Hash, Record(burn).ExitTxHash);
        }

        /// <summary>
        /// #277: two bridge burns in one Base transaction were keyed on its hash alone, so the second was taken for the
        /// first and never redeemed. From the path-audit rules each is named by its position ("{hash}:{n}") and redeemed on
        /// its own; neither is redeemed twice, under its position or under the transaction's hash, in the same block or a
        /// later one; and each exit's signing reference names its own record.
        /// </summary>
        [Fact]
        public async Task TwoBurnsInOneBaseTransaction_AreEachRedeemedOnce_UnderTheirPositions()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            await Deposit(vault.Script, 1_000_000);                                       // a coin for each exit's part
            await Deposit(vault.Script, 1_000_000);
            var first = await Lock(vault.Uid, 0.002M);
            var second = await Lock(vault.Uid, 0.002M);
            var spare = await Lock(vault.Uid, 0.002M);
            var baseTx = NewBurn();

            await RefusedInBlock(Exit($"{baseTx}:1", BtcDest, (second, vault.Uid, 0.002M)), "BaseBurnTxHash must be", Globals.PathAuditRulesHeight - 1);
            await RefusedInBlock(Exit($"{baseTx}:01", BtcDest, (second, vault.Uid, 0.002M)), "BaseBurnTxHash must be"); // one spelling per position

            var guard = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Exit($"{baseTx}:0", BtcDest, (first, vault.Uid, 0.002M)), guard, Tip + 1).Ok);
            Assert.True(BridgeIntraBlockGuard.TryRegister(Exit($"{baseTx}:1", BtcDest, (second, vault.Uid, 0.002M)), guard, Tip + 1).Ok);
            var (sameBlockOk, sameBlockWhy) = BridgeIntraBlockGuard.TryRegister(Exit(baseTx, BtcDest, (spare, vault.Uid, 0.002M)), guard, Tip + 1);
            Assert.False(sameBlockOk);                                                    // the transaction's hash is the same burns
            Assert.Contains("Duplicate Base burn", sameBlockWhy);

            await Mine(Exit($"{baseTx}:0", BtcDest, (first, vault.Uid, 0.002M)));
            await Mine(Exit($"{baseTx}:1", BtcDest, (second, vault.Uid, 0.002M)));
            Assert.NotNull(VBTCBridgeBtcExitState.GetByBurnHash($"{baseTx}:0"));
            Assert.NotNull(VBTCBridgeBtcExitState.GetByBurnHash($"{baseTx}:1"));

            await RefusedInBlock(Exit($"{baseTx}:1", BtcDest, (spare, vault.Uid, 0.002M)), "Duplicate Base burn");
            await RefusedInBlock(Exit(baseTx, BtcDest, (spare, vault.Uid, 0.002M)), "Duplicate Base burn");
            var plain = NewBurn();
            await Mine(Exit(plain, BtcDest, (spare, vault.Uid, 0.002M)));                 // a transaction's only burn keeps its hash
            Assert.False(Verify(Exit($"{plain}:0", BtcDest, (spare, vault.Uid, 0.002M)), Tip + 1).Result.Ok);

            foreach (var id in new[] { $"{baseTx}:0", $"{baseTx}:1" })
            {
                var reference = $"btcexit_{BaseBridgeService.BurnSigningPrefix(id)}_{vault.Uid[..8]}";
                var (exit, _, why) = FrostSigningAuthorization.ResolveBtcExitForContract(reference, vault.Uid);
                Assert.True(exit != null, why);
                Assert.Equal(id, exit!.BaseBurnTxHash);

                // #290: and its signers sign it. The reference the casters and the vault's signers send is the canonical
                // one, and a positioned exit's carries its position; the bare 16 characters are refused.
                Assert.Equal(reference, BtcWithdrawals.ExitSigningReference(id, vault.Uid));
                var pinned = BtcTx.Parse(Assert.Single(Part(id, vault.Uid).Pins).TxHex, Network.Main);
                var (signs, signWhy) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, pinned, Caster.Address));
                Assert.True(signs, signWhy);
                (signs, _) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, $"btcexit_{baseTx[..16]}_{vault.Uid[..8]}", pinned, Caster.Address));
                Assert.False(signs);
            }
        }

        /// <summary>A bridge lock whose id is blank or has spaces around it is refused: it was debited and stored where no look-up finds it (round 17).</summary>
        [Fact]
        public async Task ABridgeLockId_IsNotBlank_AndHasNoSpacesAroundIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            VfxTx LockAs(string id) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = id, Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x" + new string('a', 40) });
            foreach (var id in new[] { " ", "   ", " abc", "abc " })
                await RefusedInBlock(LockAs(id), "not blank");
            Assert.True((await Verify(LockAs("abc"), Tip + 1)).Ok);
        }

        /// <summary>
        /// A validator signed a Base mint over the lock id the caller gave, after finding the lock by a look-up that trims
        /// and ignores case; Base refuses a repeat only by the exact bytes of that id, so "abc", "ABC" and "abc " each
        /// minted one lock again (fourth review, round 12). Only the lock's own id is signed.
        /// </summary>
        [Fact]
        public async Task AMintAttestation_IsGivenOnlyForALockBeyondTheReorgWindow()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            Assert.Equal(Tip, VBTCBridgeLockState.GetByLockId(lockId)!.LockBlockHeight);   // the block that carried it
            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            Globals.ValidatorAddress = "xNotLoadedHere";
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = "0x" + new string('b', 40);   // the node's configured contract
            try
            {
                async Task<string?> Ask() => (await VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.HandleMintAttestationRequest(new()
                {
                    LockId = lockId, EvmDestination = "0x" + new string('a', 40), AmountSats = 400_000, Nonce = 1,
                    ChainId = Globals.BaseEvmChainId, ContractAddress = "0x" + new string('b', 40),
                })).Item3;
                const int depth = VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.MintAttestationDepth;
                Assert.True(depth > VerifiedXCore.Utilities.ForkChoiceUtility.MAX_REORG_DEPTH);
                Assert.Equal(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.LockInsideReorgWindowReason, await Ask());   // depth one
                for (var i = 0; i < depth - 1; i++) await Apply(Tip + 1);
                Assert.Equal(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.LockInsideReorgWindowReason, await Ask());   // still reorganisable
                await Apply(Tip + 1);

                // Deep enough, but not from a node off the network's height (here: resyncing, or not synced).
                Globals.IsResyncing = true;
                Assert.Contains("not at the network's height", await Ask());
                Globals.IsResyncing = false;
                Globals.IsChainSynced = false;
                Assert.Contains("not at the network's height", await Ask());
                Globals.IsChainSynced = true;

                var answer = await Ask();                                                           // goes on to the signing key
                Assert.NotEqual(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.LockInsideReorgWindowReason, answer);
                Assert.DoesNotContain("not at the network's height", answer ?? "");

                // A blacklisted lock pays no exit, so no mint is signed against it; given back, it may be minted again.
                Assert.True(VBTCBridgeLockState.BlacklistLock(lockId, 0M, 0L, "FROST fail: test"));
                Assert.Contains("is blacklisted", await Ask());
                Assert.Equal(1, VBTCBridgeLockState.GiveBackFailBlacklisted());
                Assert.DoesNotContain("is blacklisted", await Ask() ?? "");
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
            }
        }

        /// <summary>
        /// A validator signed a mint for whatever contract address the request named (only the chain id was checked), so a
        /// second contract deployed with the same validators could be minted on with this chain's locks. It now signs only
        /// for the contract it is configured for, and in the form that contract reads: the V4 EIP-712 Mint when the
        /// request says version 4, the deployed V3's packed hash otherwise. Neither signature is valid as the other.
        /// </summary>
        [Fact]
        public async Task AMintAttestation_IsSignedOnlyForTheConfiguredContract_InTheFormItReads()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            var validator = NewKey();
            AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
            var validatorBase = ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var destination = "0x" + new string('a', 40);

            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            Globals.ValidatorAddress = validator.Address;
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            try
            {
                Task<(bool success, string? signatureHex, string? error)> Ask(string contract, int version) =>
                    BaseBridgeAttestationService.HandleMintAttestationRequest(new MintAttestationRequest
                    {
                        LockId = lockId, EvmDestination = destination, AmountSats = 400_000, Nonce = 77,
                        ChainId = Globals.BaseEvmChainId, ContractAddress = contract, MessageVersion = version,
                    });

                foreach (var other in new[] { "0x" + new string('b', 40), "" })
                {
                    var (ok, _, error) = await Ask(other, 4);
                    Assert.False(ok);
                    Assert.Equal(BaseBridgeAttestationService.ContractOrChainMismatchReason, error);
                }
                var (okUnknown, _, unknownError) = await Ask(configured, 5);
                Assert.False(okUnknown);
                Assert.Equal(BaseBridgeAttestationService.UnsupportedMessageVersionReason, unknownError);

                var v4Digest = VbtcbTypedData.MintDigest(destination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured);
                var v3Hash = BaseBridgeAttestationService.ConstructMintMessageHash(destination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured);

                var (ok4, sig4, err4) = await Ask(configured.ToLowerInvariant(), 4);   // the address in any case
                Assert.True(ok4, err4);
                Assert.Equal(validatorBase, ValidatorEthKeyService.RecoverSigner(v4Digest, sig4, personalMessage: false), StringComparer.OrdinalIgnoreCase);
                Assert.NotEqual(validatorBase, ValidatorEthKeyService.RecoverSigner(v3Hash, sig4, personalMessage: true), StringComparer.OrdinalIgnoreCase);

                foreach (var v3 in new[] { 0, 3 })
                {
                    var (ok3, sig3, err3) = await Ask(configured, v3);
                    Assert.True(ok3, err3);
                    Assert.Equal(validatorBase, ValidatorEthKeyService.RecoverSigner(v3Hash, sig3, personalMessage: true), StringComparer.OrdinalIgnoreCase);
                    Assert.NotEqual(validatorBase, ValidatorEthKeyService.RecoverSigner(v4Digest, sig3, personalMessage: false), StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
            }
        }

        /// <summary>
        /// The mint collector asked caster-committee members, not the contract's validators, and kept whatever signature
        /// came back, so a round could end "complete" with signatures the contract ignores and the mint reverted. It now
        /// asks only validators on the contract, in the form the contract reads, and keeps a signature only when it is the
        /// asked validator's own. The validators answer through the node's own attestation code.
        /// </summary>
        [Fact]
        public async Task TheMintCollector_AsksOnlyTheContractsValidators_AndKeepsOnlyTheirOwnSignatures()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            // Five registered validators, each at its own IP; four on the contract, and one of those answers with a
            // signature by another key.
            var keys = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();
            var ipOf = new Dictionary<string, V>();
            for (var i = 0; i < keys.Count; i++)
            {
                var v = keys[i];
                var ip = $"10.0.9.{i + 1}";
                ipOf[ip] = v;
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                BlockchainData.GetBlocks().InsertSafe(new VerifiedXCore.Models.Block
                {
                    Height = 30 + i, Hash = $"h{30 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { new VfxTx
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rc" + i,
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = ip, FrostPublicKey = v.Pub, IsS3C = false }),
                    } },
                });
            }
            string BaseOf(V v) => ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub);
            var (a, b, c, d, outsider) = (keys[0], keys[1], keys[2], keys[3], keys[4]);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var record = new BridgeLockRecord
            {
                LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Amount = 0.004M, AmountSats = 400_000,
                EvmDestination = "0x" + new string('a', 40), Status = BridgeLockStatus.Locked, VfxLockConfirmedOnChain = true, VfxLockBlockHeight = Tip,
            };

            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorFactory = Globals.HttpClientFactory;
            var asked = new List<string>();
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            VBTCValidatorRegistry.InvalidateCache();
            Globals.HttpClientFactory = new AttesterHttpClientFactory(async (ip, request) =>
            {
                lock (asked) asked.Add(ip);
                Globals.ValidatorAddress = ipOf[ip].Address;                      // the node at that IP answers
                var answer = await BaseBridgeAttestationService.HandleMintAttestationRequest(request);
                if (ipOf[ip] == b && answer.success)                               // b hands back another key's signature
                {
                    Globals.ValidatorAddress = outsider.Address;
                    answer = await BaseBridgeAttestationService.HandleMintAttestationRequest(request);
                }
                return answer;
            });
            try
            {
                foreach (var version in new[] { 4, 3 })
                {
                    asked.Clear();
                    BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                        new BaseBridgeService.SignerView(new[] { BaseOf(a), BaseOf(b), BaseOf(c), BaseOf(d) }, version, 3, 0,
                            version == 4 ? new[] { BaseOf(a), BaseOf(b), BaseOf(c), BaseOf(d) } : null, version == 4 ? 3 : 0)); // V4: the same keys are its casters

                    var got = await UserBridgeMintService.CollectValidatorSignatures(record, 77, Globals.BaseEvmChainId, configured, 2);

                    Assert.DoesNotContain("10.0.9.5", asked);                     // not on the contract: never asked
                    Assert.Contains("10.0.9.2", asked);                            // three good signers exist; b had to be asked
                    Assert.Equal(new[] { BaseOf(a), BaseOf(c), BaseOf(d) }.OrderBy(x => x), got!.Keys.OrderBy(x => x), StringComparer.OrdinalIgnoreCase);
                    var hash = version == 4
                        ? VbtcbTypedData.MintDigest(record.EvmDestination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured)
                        : BaseBridgeAttestationService.ConstructMintMessageHash(record.EvmDestination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured);
                    foreach (var (signer, sig) in got)
                        Assert.Equal(signer, ValidatorEthKeyService.RecoverSigner(hash, sig, personalMessage: version != 4), StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
                BaseBridgeService.ReadSignerViewForTests = null;
                Globals.HttpClientFactory = priorFactory;
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// The caster's attestation loop asked for a mint signature without saying which form the contract reads, so after
        /// the V4 upgrade it gathered V3 signatures the contract rejects and the lock retried for ever. It now asks in the
        /// form the contract reads and keeps a signature only when it is the asked validator's own, on V4 and on V3.
        /// </summary>
        [Fact]
        public async Task TheCasterCollector_AsksInTheContractsForm_AndKeepsOnlyEachValidatorsOwnSignature()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            // Three registered validators, each at its own IP; the second answers with another key's signature.
            var keys = Enumerable.Range(0, 4).Select(_ => NewKey()).ToList();
            var ipOf = new Dictionary<string, V>();
            for (var i = 0; i < 3; i++)
            {
                var v = keys[i];
                var ip = $"10.0.8.{i + 1}";
                ipOf[ip] = v;
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                BlockchainData.GetBlocks().InsertSafe(new VerifiedXCore.Models.Block
                {
                    Height = 40 + i, Hash = $"h{40 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { new VfxTx
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rk" + i,
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = ip, FrostPublicKey = v.Pub, IsS3C = false }),
                    } },
                });
            }
            var outsider = keys[3];
            AccountData.GetAccounts().InsertSafe(new Account { Address = outsider.Address, PublicKey = outsider.Pub, PrivateKey = "0" + outsider.Key.secret.ToString("x") });
            string BaseOf(V v) => ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";

            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorFactory = Globals.HttpClientFactory;
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            VBTCValidatorRegistry.InvalidateCache();
            Globals.HttpClientFactory = new AttesterHttpClientFactory(async (ip, request) =>
            {
                Globals.ValidatorAddress = ipOf[ip].Address;                      // the node at that IP answers
                var answer = await BaseBridgeAttestationService.HandleMintAttestationRequest(request);
                if (ip == "10.0.8.2" && answer.success)                            // hands back another key's signature
                {
                    Globals.ValidatorAddress = outsider.Address;
                    answer = await BaseBridgeAttestationService.HandleMintAttestationRequest(request);
                }
                return answer;
            });
            try
            {
                foreach (var version in new[] { 4, 3 })
                {
                    BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                        new BaseBridgeService.SignerView(keys.Take(3).Select(BaseOf).ToArray(), version, 2, 0,
                            version == 4 ? keys.Take(3).Select(BaseOf).ToArray() : null, version == 4 ? 2 : 0)); // V4: the same keys are its casters
                    BridgeLockRecord.Save(new BridgeLockRecord
                    {
                        LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Amount = 0.004M, AmountSats = 400_000,
                        EvmDestination = "0x" + new string('a', 40), Status = BridgeLockStatus.Locked, VfxLockConfirmedOnChain = true, VfxLockBlockHeight = Tip,
                    });

                    await BaseBridgeAttestationService.CollectMintAttestationsForLock(BridgeLockRecord.GetByLockId(lockId)!, 2);

                    var stored = BridgeLockRecord.GetByLockId(lockId)!;
                    Assert.Equal(BridgeLockStatus.AttestationReady, stored.Status);
                    Assert.Equal(new[] { BaseOf(keys[0]), BaseOf(keys[2]) }.OrderBy(x => x), stored.ValidatorSignatures.Keys.OrderBy(x => x), StringComparer.OrdinalIgnoreCase);
                    var hash = version == 4
                        ? VbtcbTypedData.MintDigest(stored.EvmDestination, 400_000, lockId, stored.MintNonce, Globals.BaseEvmChainId, configured)
                        : BaseBridgeAttestationService.ConstructMintMessageHash(stored.EvmDestination, 400_000, lockId, stored.MintNonce, Globals.BaseEvmChainId, configured);
                    foreach (var (signer, sig) in stored.ValidatorSignatures)
                        Assert.Equal(signer, ValidatorEthKeyService.RecoverSigner(hash, sig, personalMessage: version != 4), StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
                BaseBridgeService.ReadSignerViewForTests = null;
                Globals.HttpClientFactory = priorFactory;
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// A V4 contract with casters needs 2/3 of its validators and a majority of its casters. Both collectors (the
        /// user's and the caster loop) ask the casters too, at the address the caster record gives, and hand over a set
        /// only when it meets both; short of the casters they hand over nothing and the lock is asked for again.
        /// </summary>
        [Fact]
        public async Task BothCollectors_GatherTheCastersToo_AndHandOverNothingShortOfThem()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            var validators = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
            var casters = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
            var ipOf = new Dictionary<string, V>();
            for (var i = 0; i < 3; i++)
            {
                var v = validators[i];
                ipOf[$"10.0.7.{i + 1}"] = v;
                BlockchainData.GetBlocks().InsertSafe(new VerifiedXCore.Models.Block
                {
                    Height = 50 + i, Hash = $"h{50 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { new VfxTx
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rj" + i,
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.7.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                    } },
                });
                ipOf[$"10.0.6.{i + 1}"] = casters[i];
            }
            foreach (var k in validators.Concat(casters))
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = casters.Select((c, i) => new CasterInfo { Address = c.Address, PeerIP = $"10.0.6.{i + 1}", PublicKey = c.Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            string BaseOf(V v) => ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            BridgeLockRecord Recorded() => new()
            {
                LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Amount = 0.004M, AmountSats = 400_000,
                EvmDestination = "0x" + new string('a', 40), Status = BridgeLockStatus.Locked, VfxLockConfirmedOnChain = true, VfxLockBlockHeight = Tip,
            };

            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorFactory = Globals.HttpClientFactory;
            var down = new HashSet<string>();
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            VBTCValidatorRegistry.InvalidateCache();
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(
                validators.Select(BaseOf).ToArray(), 4, 2, 0, casters.Select(BaseOf).ToArray(), 2));
            Globals.HttpClientFactory = new AttesterHttpClientFactory(async (ip, request) =>
            {
                if (down.Contains(ip)) return (false, null, "unreachable");
                Globals.ValidatorAddress = ipOf[ip].Address;                      // the node at that IP answers
                return await BaseBridgeAttestationService.HandleMintAttestationRequest(request);
            });
            try
            {
                var digest = VbtcbTypedData.MintDigest("0x" + new string('a', 40), 400_000, lockId, Tip, Globals.BaseEvmChainId, configured);
                void MeetsBoth(IEnumerable<KeyValuePair<string, string>> sigs)
                {
                    var signers = sigs.Select(s => ValidatorEthKeyService.RecoverSigner(digest, s.Value, personalMessage: false)!).ToList();
                    Assert.True(signers.Count(s => validators.Select(BaseOf).Contains(s, StringComparer.OrdinalIgnoreCase)) >= 2);
                    Assert.True(signers.Count(s => casters.Select(BaseOf).Contains(s, StringComparer.OrdinalIgnoreCase)) >= 2);
                }

                MeetsBoth((await UserBridgeMintService.CollectValidatorSignatures(Recorded(), Tip, Globals.BaseEvmChainId, configured, 2))!);
                BridgeLockRecord.Save(Recorded());
                await BaseBridgeAttestationService.CollectMintAttestationsForLock(BridgeLockRecord.GetByLockId(lockId)!, 2);
                Assert.Equal(BridgeLockStatus.AttestationReady, BridgeLockRecord.GetByLockId(lockId)!.Status);
                MeetsBoth(BridgeLockRecord.GetByLockId(lockId)!.ValidatorSignatures);

                // Two of the three casters cannot be reached: all three validators sign, and still nothing goes out.
                down.UnionWith(new[] { "10.0.6.1", "10.0.6.2" });
                Assert.Empty((await UserBridgeMintService.CollectValidatorSignatures(Recorded(), Tip, Globals.BaseEvmChainId, configured, 2))!);
                BridgeLockRecord.Save(Recorded());
                await BaseBridgeAttestationService.CollectMintAttestationsForLock(BridgeLockRecord.GetByLockId(lockId)!, 2);
                Assert.Equal(BridgeLockStatus.AttestationPending, BridgeLockRecord.GetByLockId(lockId)!.Status);

                // casters[2] has left the committee (the newest record) but is still on the contract for two days; with
                // casters[1] down, its signature is the one that makes the majority, at the address an earlier record gives.
                down.Clear();
                down.Add("10.0.6.2");
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(2L, new CasterMembershipRecord
                {
                    RecordSeq = 2, EffectiveFromHeight = 1,
                    Casters = casters.Take(2).Select((c, i) => new CasterInfo { Address = c.Address, PeerIP = $"10.0.6.{i + 1}", PublicKey = c.Pub }).ToList(),
                });
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                MeetsBoth((await UserBridgeMintService.CollectValidatorSignatures(Recorded(), Tip, Globals.BaseEvmChainId, configured, 2))!);
            }
            finally
            {
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(2L);
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(record.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseBridgeService.ReadSignerViewForTests = null;
                Globals.HttpClientFactory = priorFactory;
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// Both collectors keep a mint signature only in the form the contract counts and the node sends as it stands (65
        /// bytes of hex, v of 27 or 28, s in the lower half). A validator or caster that answers in any other form is
        /// passed over like one that did not answer, and the set handed over meets both thresholds with the others'.
        /// </summary>
        [Theory]
        [MemberData(nameof(VbtcbSignatureForms.NotCounted), MemberType = typeof(VbtcbSignatureForms))]
        public async Task BothCollectors_KeepOnlySignaturesTheContractCounts_AndMeetTheThresholdsWithTheOthers(string form)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            // Four validators (three must sign) and three casters (two must sign); the first of each answers in the form.
            var validators = Enumerable.Range(0, 4).Select(_ => NewKey()).ToList();
            var casters = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
            var ipOf = new Dictionary<string, V>();
            for (var i = 0; i < validators.Count; i++)
            {
                var v = validators[i];
                ipOf[$"10.0.3.{i + 1}"] = v;
                BlockchainData.GetBlocks().InsertSafe(new VerifiedXCore.Models.Block
                {
                    Height = 60 + i, Hash = $"h{60 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { new VfxTx
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rn" + i,
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.3.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                    } },
                });
            }
            for (var i = 0; i < casters.Count; i++) ipOf[$"10.0.2.{i + 1}"] = casters[i];
            foreach (var k in validators.Concat(casters))
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = casters.Select((c, i) => new CasterInfo { Address = c.Address, PeerIP = $"10.0.2.{i + 1}", PublicKey = c.Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            string BaseOf(V v) => ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var destination = "0x" + new string('a', 40);
            BridgeLockRecord Recorded() => new()
            {
                LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Amount = 0.004M, AmountSats = 400_000,
                EvmDestination = destination, Status = BridgeLockStatus.Locked, VfxLockConfirmedOnChain = true, VfxLockBlockHeight = Tip,
            };

            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorFactory = Globals.HttpClientFactory;
            var inTheForm = new HashSet<string> { "10.0.3.1", "10.0.2.1" };
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            VBTCValidatorRegistry.InvalidateCache();
            Globals.HttpClientFactory = new AttesterHttpClientFactory(async (ip, request) =>
            {
                Globals.ValidatorAddress = ipOf[ip].Address;                      // the node at that IP answers
                var answer = await BaseBridgeAttestationService.HandleMintAttestationRequest(request);
                return answer.Item1 && inTheForm.Contains(ip) ? (true, VbtcbSignatureForms.Reencode(answer.Item2!, form), null) : answer;
            });
            try
            {
                foreach (var version in new[] { 4, 3 })                           // V3 counts its validators alone
                {
                    var onCasters = version == 4 ? casters : new List<V>();
                    BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(
                        validators.Select(BaseOf).ToArray(), version, 3, 0, onCasters.Select(BaseOf).ToArray(), version == 4 ? 2 : 0));
                    var hash = version == 4
                        ? VbtcbTypedData.MintDigest(destination, 400_000, lockId, Tip, Globals.BaseEvmChainId, configured)
                        : BaseBridgeAttestationService.ConstructMintMessageHash(destination, 400_000, lockId, Tip, Globals.BaseEvmChainId, configured);
                    void CountedAndEnough(IEnumerable<KeyValuePair<string, string>> sigs)
                    {
                        var signers = new List<string>();
                        foreach (var (signer, sig) in sigs)
                        {
                            // As the mint is sent: the kept text, decoded as it stands.
                            var bytes = VerifiedXCore.Extensions.GenericExtensions.HexToByteArray(sig.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? sig[2..] : sig);
                            Assert.True(VbtcbSignatureForms.Counted(bytes));
                            Assert.Equal(signer, ValidatorEthKeyService.RecoverSigner(hash, "0x" + Convert.ToHexString(bytes), personalMessage: version != 4), StringComparer.OrdinalIgnoreCase);
                            signers.Add(signer);
                        }
                        Assert.DoesNotContain(BaseOf(validators[0]), signers, StringComparer.OrdinalIgnoreCase);
                        Assert.DoesNotContain(BaseOf(casters[0]), signers, StringComparer.OrdinalIgnoreCase);
                        Assert.Equal(3, signers.Count(s => validators.Skip(1).Select(BaseOf).Contains(s, StringComparer.OrdinalIgnoreCase)));
                        Assert.Equal(onCasters.Count == 0 ? 0 : 2, signers.Count(s => casters.Skip(1).Select(BaseOf).Contains(s, StringComparer.OrdinalIgnoreCase)));
                    }

                    CountedAndEnough((await UserBridgeMintService.CollectValidatorSignatures(Recorded(), Tip, Globals.BaseEvmChainId, configured, 3))!);
                    BridgeLockRecord.Save(Recorded());
                    await BaseBridgeAttestationService.CollectMintAttestationsForLock(BridgeLockRecord.GetByLockId(lockId)!, 3);
                    Assert.Equal(BridgeLockStatus.AttestationReady, BridgeLockRecord.GetByLockId(lockId)!.Status);
                    CountedAndEnough(BridgeLockRecord.GetByLockId(lockId)!.ValidatorSignatures!);
                }
            }
            finally
            {
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(record.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseBridgeService.ReadSignerViewForTests = null;
                Globals.HttpClientFactory = priorFactory;
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// A validator signed a mint only while it sat in the caster committee. The contract counts only its own validators
        /// anyway, so the rule added nothing, and an election that rotated two contract validators out of the committee
        /// stopped every mint. Under the released settings (casters-only on), a validator outside the committee signs.
        /// </summary>
        [Fact]
        public async Task AMintAttestation_IsGivenByAValidatorOutsideTheCasterCommittee()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            var validator = NewKey();
            AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var destination = "0x" + new string('a', 40);

            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            Globals.ValidatorAddress = validator.Address;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            try
            {
                Assert.True(Globals.BaseValidatorSetCastersOnly);                                   // as released
                Assert.DoesNotContain(validator.Address, BridgeCasterConsensus.GetCommitteeForHeight(Tip));
                var (ok, sig, error) = await BaseBridgeAttestationService.HandleMintAttestationRequest(new MintAttestationRequest
                {
                    LockId = lockId, EvmDestination = destination, AmountSats = 400_000, Nonce = 77,
                    ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion,
                });
                Assert.True(ok, error);
                Assert.Equal(ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub),
                    ValidatorEthKeyService.RecoverSigner(VbtcbTypedData.MintDigest(destination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured), sig, personalMessage: false),
                    StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
            }
        }

        /// <summary>Hands each SignMintAttestation request to the given answer, as the node at that IP would.</summary>
        private sealed class AttesterHttpClientFactory : System.Net.Http.IHttpClientFactory
        {
            private readonly Func<string, MintAttestationRequest, Task<(bool success, string? signatureHex, string? error)>> _answer;
            public AttesterHttpClientFactory(Func<string, MintAttestationRequest, Task<(bool success, string? signatureHex, string? error)>> answer) => _answer = answer;
            public System.Net.Http.HttpClient CreateClient(string name) => new(new Handler(_answer));
            private sealed class Handler : System.Net.Http.HttpMessageHandler
            {
                private readonly Func<string, MintAttestationRequest, Task<(bool success, string? signatureHex, string? error)>> _answer;
                public Handler(Func<string, MintAttestationRequest, Task<(bool success, string? signatureHex, string? error)>> answer) => _answer = answer;
                protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct)
                {
                    var body = JsonConvert.DeserializeObject<MintAttestationRequest>(await request.Content!.ReadAsStringAsync(ct))!;
                    var (success, signature, error) = await _answer(request.RequestUri!.Host, body);
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(JsonConvert.SerializeObject(new { success, signature, error })),
                    };
                }
            }
        }

        /// <summary>A lock written before its block height was recorded (0) is not held back: it predates the rule.</summary>
        [Fact]
        public void ALockRowWithoutItsBlockHeight_IsNotHeldBack() =>
            Assert.False(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.InsideReorgWindow(new VBTCBridgeLockState { LockId = "old", LockBlockHeight = 0 }));

        [Fact]
        public async Task AMintAttestation_IsGivenOnlyForTheLocksOwnId()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            Globals.ValidatorAddress = "xNotLoadedHere";
            Globals.BaseValidatorSetCastersOnly = false;
            try
            {
                VerifiedXCore.Bitcoin.Models.MintAttestationRequest Ask(string id) => new()
                {
                    LockId = id, EvmDestination = "0x" + new string('a', 40), AmountSats = 400_000, Nonce = 1,
                    ChainId = Globals.BaseEvmChainId, ContractAddress = "0x" + new string('b', 40),
                };
                foreach (var variant in new[] { lockId.ToUpperInvariant(), lockId + " ", " " + lockId })
                {
                    var (ok, _, error) = await VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.HandleMintAttestationRequest(Ask(variant));
                    Assert.False(ok);
                    Assert.Contains("own id exactly", error);
                }
                // The lock's own id passes this check (and goes on to the signing key, not loaded in this test).
                var (_, _, exactError) = await VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.HandleMintAttestationRequest(Ask(lockId));
                Assert.DoesNotContain("own id exactly", exactError ?? "");
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
            }
        }

        /// <summary>
        /// The vBTCb contract's admin messages (ADD, ADD_BATCH, REMOVE, REMOVE_BATCH, UPGRADE) begin with a text tag and
        /// are signed by the same validators the same way as a mint, whose message begins with the destination. A mint
        /// attestation is never given for a destination that begins with one of those tags (round 37); any other
        /// destination is judged as before. A lock to such a destination is refused itself (it would debit vBTC that is
        /// never minted); the signer still refuses one already held in state, as a lock made before that rule would be.
        /// </summary>
        [Fact]
        public async Task AMintAttestation_IsNotGivenForADestinationThatBeginsWithAnAdminTag()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var priorValidator = Globals.ValidatorAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            Globals.ValidatorAddress = "xNotLoadedHere";
            Globals.BaseValidatorSetCastersOnly = false;
            try
            {
                VfxTx LockTo(string destination, string lockId) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.001M, AmountSats = 100_000L, EvmDestination = destination });
                async Task<string?> AskFor(string destination)
                {
                    var lockId = Guid.NewGuid().ToString("N");
                    if (VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.DestinationStartsWithAdminTag(destination))
                    {
                        // The lock itself is refused, in a block and at admission.
                        await RefusedInBlock(LockTo(destination, lockId), VerifiedXCore.Services.TransactionValidatorService.BridgeLockDestinationIsAdminTagReason);
                        var (admitted, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(LockTo(destination, lockId));
                        Assert.False(admitted);
                        Assert.Equal(VerifiedXCore.Services.TransactionValidatorService.BridgeLockDestinationIsAdminTagReason, why);
                        // One already in state (made before the rule) is still never signed for.
                        Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VerifiedXCore.Models.Transaction { Hash = "pre" + lockId, FromAddress = Minter.Address, Height = Tip },
                            vault.Uid, lockId, 0.001M, 100_000L, destination));
                    }
                    else
                        await Mine(LockTo(destination, lockId));
                    Assert.NotNull(VBTCBridgeLockState.GetByLockId(lockId));
                    var (_, _, error) = await VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.HandleMintAttestationRequest(new VerifiedXCore.Bitcoin.Models.MintAttestationRequest
                    {
                        LockId = lockId, EvmDestination = destination, AmountSats = 100_000, Nonce = 1,
                        ChainId = Globals.BaseEvmChainId, ContractAddress = "0x" + new string('b', 40),
                    });
                    return error;
                }

                foreach (var tag in new[] { "414444", "52454d4f5645", "55504752414445" }) // ADD, REMOVE, UPGRADE
                    Assert.Equal(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.DestinationIsAdminTagReason,
                        await AskFor("0x" + tag + new string('1', 40 - tag.Length)));

                // An ordinary destination passes this check (and goes on to the signing key, not loaded in this test).
                Assert.NotEqual(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.DestinationIsAdminTagReason,
                    await AskFor("0x" + new string('a', 40)));
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
            }
        }

        /// <summary>
        /// C-206: the caster's collector checked the owner's remaining balance against the lock's amount, but the lock had
        /// already been taken out of that balance (ApplyVBTCBridgeLock), so a lock of the whole balance - of more than half
        /// of it - was never collected for. It now checks the lock row consensus holds: a lock of the whole balance is
        /// collected for, and a record whose lock is not in state is not.
        /// </summary>
        [Fact]
        public async Task ALockOfTheWholeBalance_IsCollectedFor_AndOneNotInStateIsNot()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            Assert.Equal(0.01M, await Spendable(vault.Uid, Minter));

            var priorContract = VerifiedXCore.Bitcoin.Services.BaseBridgeService.ContractAddress;
            var priorCastersOnly = Globals.BaseValidatorSetCastersOnly;
            var priorFactory = Globals.HttpClientFactory;
            var asked = new List<string>();
            VerifiedXCore.Bitcoin.Services.BaseBridgeService.ContractAddress = "0x" + new string('b', 40);
            Globals.BaseValidatorSetCastersOnly = false;
            Globals.HttpClientFactory = new RecordingHttpClientFactory(asked);
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(Array.Empty<string>(), 3, 2, 0));
            try
            {
                BridgeLockRecord Recorded(string id, decimal amount) => new()
                {
                    LockId = id, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Amount = amount, AmountSats = (long)(amount * 100_000_000M),
                    EvmDestination = "0x" + new string('a', 40), Status = BridgeLockStatus.Locked, VfxLockConfirmedOnChain = true, VfxLockBlockHeight = Tip,
                };

                var whole = Guid.NewGuid().ToString("N");
                await Lock(vault.Uid, 0.01M, id: whole);
                Assert.Equal(0M, await Spendable(vault.Uid, Minter));
                BridgeLockRecord.Save(Recorded(whole, 0.01M));
                await VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.CollectMintAttestationsForLock(BridgeLockRecord.GetByLockId(whole)!, 2);
                Assert.NotNull(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.GetAttestationState(whole));
                Assert.Equal(BridgeLockStatus.AttestationPending, BridgeLockRecord.GetByLockId(whole)!.Status);

                asked.Clear();
                var ghost = Guid.NewGuid().ToString("N");                                 // recorded here, never mined
                BridgeLockRecord.Save(Recorded(ghost, 0.001M));
                await VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.CollectMintAttestationsForLock(BridgeLockRecord.GetByLockId(ghost)!, 2);
                Assert.Null(VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.GetAttestationState(ghost));
                Assert.Empty(asked);
            }
            finally
            {
                BaseBridgeService.ReadSignerViewForTests = null;
                VerifiedXCore.Bitcoin.Services.BaseBridgeService.ContractAddress = priorContract;
                Globals.BaseValidatorSetCastersOnly = priorCastersOnly;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>Answers every request at once with a refusal, recording where it was sent.</summary>
        private sealed class RecordingHttpClientFactory : System.Net.Http.IHttpClientFactory
        {
            private readonly List<string> _asked;
            public RecordingHttpClientFactory(List<string> asked) => _asked = asked;
            public System.Net.Http.HttpClient CreateClient(string name) => new(new Handler(_asked));
            private sealed class Handler : System.Net.Http.HttpMessageHandler
            {
                private readonly List<string> _asked;
                public Handler(List<string> asked) => _asked = asked;
                protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct)
                {
                    lock (_asked) _asked.Add(request.RequestUri!.ToString());
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("{\"success\":false}") });
                }
            }
        }

        [Fact]
        public async Task AnExit_IsPinnedInItsOwnBlock_BitcoinCompletesIt_AndTheOwnerIsChargedOnce()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = await Deposit(vault.Script, 1_000_000);
            Assert.Equal(0.01M, await Spendable(vault.Uid, Minter));

            // The owner locks 0.004 for the bridge: debited at once, the Bitcoin stays in the vault.
            var lockId = await Lock(vault.Uid, 0.004M);
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));

            // That vBTC.b is burned on Base and a caster sends the exit.
            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var part = Part(burn, vault.Uid);
            Assert.True(part.IsBridgeExit);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            Assert.Equal(400_000, part.AmountSats);
            Assert.Equal(BtcWithdrawals.ExitFeeRate, part.FeeRate);
            Assert.Equal(Tip, part.LastModifiedHeight);
            var pin = Assert.Single(part.Pins);
            Assert.Equal(new[] { Outpoint(deposit, 0) }, pin.Inputs);
            Assert.Equal(154 * 10, pin.FeeSats);
            Assert.Equal(400_000 - 1_540, pin.DestinationSats);
            Assert.Equal(600_000, pin.ChangeSats);
            var btc = BtcTx.Parse(pin.TxHex, Network.Main);
            Assert.Equal(BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, btc.Outputs[0].ScriptPubKey);
            Assert.Equal(vault.Script, btc.Outputs[1].ScriptPubKey);

            // The lock is reserved, the exit is open, nothing changed for the owner.
            var reserved = VBTCBridgeLockState.GetByLockId(lockId)!;
            Assert.True(reserved.IsUnlocked);
            Assert.Equal(0.004M, reserved.UnlockedAmount);
            Assert.False(Record(burn).IsComplete);
            Assert.Equal(exit.Hash, Record(burn).ExitTxHash);
            Assert.False(VBTCBridgeConsumedBurn.IsConsumed(burn));
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));

            // No caster completes or fails it by hand, and the same burn cannot be exited twice.
            await RefusedInBlock(ExitComplete(burn, pin.Txid), "completed by the chain when Bitcoin shows its transactions");
            await RefusedInBlock(ExitFail(burn, exit, (lockId, vault.Uid, 0.004M)), "failed by the chain");
            await RefusedInBlock(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)), "Duplicate Base burn");

            // The signers sign the pinned transaction; Bitcoin confirms it; the validators report it.
            await SignAndConfirm(pin);
            part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Settled, part.State);
            Assert.Equal(pin.Txid, part.SettledTxid);
            var done = Record(burn);
            Assert.True(done.IsComplete);
            Assert.False(done.IsFailedRecord);
            Assert.Equal(pin.Txid, done.BtcTxHash);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
            await RefusedInBlock(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)), "Duplicate Base burn");

            // The vault holds 0.006 and all of it is the owner's: the 0.004 was debited once, at the lock.
            Assert.Equal(600_000, BtcAttestStore.Total(vault.Uid).UnspentSats);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).PinnedSats);
            Assert.Equal(400_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));
            await RefusedInBlock(Transfer(vault.Uid, 0.00600001M), "Insufficient vBTC balance");
            await Mine(Transfer(vault.Uid, 0.006M));
            Assert.Equal(0M, await Spendable(vault.Uid, Minter));
        }

        [Fact]
        public async Task AHoldersLock_PaidOutByAnExit_LeavesTheOwnerWhatTheVaultStillHolds()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            await Mine(Transfer(vault.Uid, 0.004M));                    // the owner pays a holder
            var lockId = await Lock(vault.Uid, 0.004M, _holder);         // who takes it to Base
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));
            Assert.Equal(0M, await Spendable(vault.Uid, _holder));

            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);
            Assert.True(Record(burn).IsComplete);
            Assert.Equal(0.006M, BtcAttestBalance.DepositBtc(vault.Uid));
            Assert.Equal(0.006M, await Spendable(vault.Uid, Minter));
            Assert.Equal(0M, await Spendable(vault.Uid, _holder));
        }

        // ── Several vaults ──────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnExitOnTwoVaults_IsPinnedOnBothInOneBlock_OrOnNeither()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            await Deposit(a.Script, 1_000_000);
            await Deposit(b.Script, 1_000_000);
            var lockA = await Lock(a.Uid, 0.003M);
            var lockB = await Lock(b.Uid, 0.002M);

            // Vault B's only coin is held by a withdrawal that Bitcoin has not confirmed yet.
            var withdrawal = await Mine(Request(b.Uid, 0.001M));
            var withdrawalRow = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(withdrawal.Hash, b.Uid))!;
            Assert.Equal(VaultWithdrawalState.Pinned, withdrawalRow.State);

            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockA, a.Uid, 0.003M), (lockB, b.Uid, 0.002M)));
            // Vault A could pay its part now. It is not pinned: an exit is paid in full or failed in full.
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, a.Uid).State);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, b.Uid).State);
            Assert.Contains("other vaults cannot pay", Part(burn, a.Uid).WaitingReason);
            Assert.Contains("free coins do not cover", Part(burn, b.Uid).WaitingReason);
            Assert.Equal(VaultCoinStatus.Unspent, Assert.Single(BtcAttestStore.CoinsOf(a.Uid)).Status);

            // The withdrawal confirms; its change is a free coin on vault B; the exit is pinned on both in that block.
            await SignAndConfirm(withdrawalRow.Pins[0]);
            var partA = Part(burn, a.Uid);
            var partB = Part(burn, b.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, partA.State);
            Assert.Equal(VaultWithdrawalState.Pinned, partB.State);
            Assert.Equal(Tip, partA.Pins[0].PinnedAtVfxHeight);
            Assert.Equal(Tip, partB.Pins[0].PinnedAtVfxHeight);
            Assert.Equal(300_000 - 1_540, partA.Pins[0].DestinationSats);
            Assert.Equal(200_000 - 1_540, partB.Pins[0].DestinationSats);

            // One vault's transaction confirms: the burn is used up, the exit is not complete yet.
            await SignAndConfirm(partA.Pins[0]);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, a.Uid).State);
            Assert.False(Record(burn).IsComplete);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));

            await SignAndConfirm(partB.Pins[0]);
            var done = Record(burn);
            Assert.True(done.IsComplete);
            Assert.False(done.IsFailedRecord);
            var inVaultOrder = new[] { (a.Uid, partA.Pins[0].Txid), (b.Uid, partB.Pins[0].Txid) }.OrderBy(p => p.Item1, StringComparer.Ordinal).Select(p => p.Item2);
            Assert.Equal(string.Join(",", inVaultOrder), done.BtcTxHash);

            // Each owner figure is what its vault still holds.
            Assert.Equal(0.007M, await Spendable(a.Uid, Minter));
            Assert.Equal(0.007M, await Spendable(b.Uid, Minter)); // 0.01 - 0.002 locked - 0.001 withdrawn
            Assert.Equal(0.007M, BtcAttestBalance.DepositBtc(a.Uid));
            Assert.Equal(0.007M, BtcAttestBalance.DepositBtc(b.Uid));
        }

        // ── Failure by rule ─────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnExitThatCannotBePinned_IsFailedByRule_ItsLocksComeBack_AndItCanBeMadeAgain()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var withdrawal = await Mine(Request(vault.Uid, 0.001M));   // holds the vault's only coin
            var withdrawalRow = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(withdrawal.Hash, vault.Uid))!;

            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var mined = Tip;
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State);
            Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);

            // No caster can fail it, and no signer will sign anything for it.
            await RefusedInBlock(ExitFail(burn, exit, (lockId, vault.Uid, 0.004M)), "failed by the chain");
            var anything = Pay(new[] { new OutPoint(uint256.Parse(withdrawalRow.Pins[0].Inputs[0].Split(':')[0]), 0) },
                (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, 398_460), (vault.Script, 600_000));
            var (signs, why) = FrostSigningAuthorization.Authorize(
                Announce(vault.Uid, vault.Script, BtcWithdrawals.ExitSigningReference(burn, vault.Uid), anything, Signers[1].Address));
            Assert.False(signs);
            Assert.Contains("No Bitcoin transaction is fixed in state", why);

            await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State); // the last block of its window
            Assert.False(Record(burn).IsComplete);
            await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

            var firstAttempt = BtcWithdrawals.ExitRefOf(Record(burn), vault.Uid);
            var expired = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Expired, expired.State);
            Assert.Equal(Tip, expired.ClosedAtVfxHeight);
            var failed = Record(burn);
            Assert.True(failed.IsFailedRecord);
            Assert.StartsWith("FAILED:expired@", failed.BtcTxHash);
            var restored = VBTCBridgeLockState.GetByLockId(lockId)!;
            Assert.False(restored.IsUnlocked);
            Assert.False(restored.IsBlacklisted);
            Assert.Equal(0M, restored.UnlockedAmount);
            Assert.Equal(0.004M, restored.RemainingAmount);
            Assert.False(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(burn));
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).SettledExitSats);

            // The withdrawal confirms; the casters make the exit again from the restored lock; this time it is paid.
            await SignAndConfirm(withdrawalRow.Pins[0]);
            Assert.Equal(VaultWithdrawalState.Expired, Part(burn, vault.Uid).State);
            // Even the very same transaction, mined again, is a new attempt with parts of its own.
            await Mine(exit);
            Assert.Equal(Tip, Record(burn).ExitVfxHeight);
            Assert.NotEqual(firstAttempt, BtcWithdrawals.ExitRefOf(Record(burn), vault.Uid));
            Assert.Equal(VaultWithdrawalState.Expired, BtcAttestStore.Withdrawal(firstAttempt)!.State); // the failed attempt stays closed
            var part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            await SignAndConfirm(part.Pins[0]);
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
            Assert.Equal(0.005M, await Spendable(vault.Uid, Minter)); // 0.01 - 0.004 locked - 0.001 withdrawn
            Assert.Equal(0.005M, BtcAttestBalance.DepositBtc(vault.Uid));
        }

        /// <summary>
        /// Following an open watched exit, and making it again once failed, rested on a caster's memory: after a restart
        /// the catch-up marked recent bridge transactions complete and read nothing older, and an exit failed by rule
        /// afterwards was never made again (fifth review, round 23). A restarted caster takes them up from the chain.
        /// </summary>
        [Fact]
        public async Task ARestartedCaster_TakesUpTheWatchedExitsTheChainHoldsOpenOrHasFailed()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            await Mine(Request(vault.Uid, 0.001M));   // holds the vault's only coin: the exit cannot be pinned
            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var mined = Tip;

            Assert.Equal(1, BurnExitConsensusService.ReloadUnfinishedWatchedExits(Tip));
            var open = BurnExitConsensusService.ProcessedBurnForTests(burn)!;
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.VfxTxCreated, open.Status);   // followed by the stuck-exit check
            Assert.Equal(exit.Hash, open.CompletionVfxTxHash);
            Assert.Equal(BtcDest, open.BtcDestination);
            Assert.Equal(0.004M, open.Amount);

            await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
            Assert.True(Record(burn).IsFailedRecord);
            Assert.Equal(1, BurnExitConsensusService.ReloadUnfinishedWatchedExits(Tip));
            var failed = BurnExitConsensusService.ProcessedBurnForTests(burn)!;
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.VfxTxCreated, failed.Status); // made again by the stuck-exit check
            Assert.Equal("", failed.CompletionVfxTxHash);

            // Paid: nothing to take up.
            var record = Record(burn);
            record.IsComplete = true; record.BtcTxHash = "aa";
            VBTCBridgeBtcExitState.Update(record);
            Assert.Equal(0, BurnExitConsensusService.ReloadUnfinishedWatchedExits(Tip));
        }

        /// <summary>
        /// The watcher starts before the node knows it is a caster: round 23's read-back ran on the first poll, handed no
        /// burn on, and moved past them (fifth review, round 24). It runs once the node handles burns, from where the
        /// cursor stood when it last did not.
        /// </summary>
        /// <summary>
        /// A caster holds a burn's work in memory only. The stretch read again after a restart is counted in Base blocks,
        /// and with Base's blocks at 200 ms it covered minutes: a burn read before that was not found again. The burns a
        /// caster handed on and the chain has not redeemed are kept with the cursor, and a restart reads Base again from
        /// the oldest of them.
        /// </summary>
        [Fact]
        public async Task AfterARestart_TheWatcherReadsBaseAgain_FromTheOldestBurnTheChainHasNotRedeemed()
        {
            await Start();
            BaseBridgeExitWatchService.ResetRewindForTests();
            const long cursor = 1_000_000;
            var state = BridgeExitSyncState.GetOrCreate();
            state.LastScannedBlock = cursor;
            var old = "0x" + new string('a', 64);
            var redeemed = "0x" + new string('b', 64);
            var older = cursor - 10 * BaseBridgeExitWatchService.RestartRewindBlocks;
            BaseBridgeExitWatchService.NoteOpenBurn(state, old, older);            // handed on long before the cursor
            BaseBridgeExitWatchService.NoteOpenBurn(state, old, older + 5);        // once
            BaseBridgeExitWatchService.NoteOpenBurn(state, redeemed, older - 100);
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(redeemed, "POOL_UNLOCK", "vfx-tx", Tip));
            BaseBridgeExitWatchService.PruneOpenBurns(state, latest: cursor);    // the chain has redeemed one: kept until that is final
            var seenAt = Tip + 1;                                                 // the block that recorded it
            Assert.Equal(seenAt, state.OpenBurns.Single(b => b.BurnId == redeemed).SettledAtVfx);
            PassTheRedemptionWatch();
            BaseBridgeExitWatchService.PruneOpenBurns(state, latest: cursor);    // its watch is over: dropped
            Assert.Equal(new[] { old }, state.OpenBurns.Select(b => b.BurnId));
            // Saved while its redemption was watched (the watcher prunes every few minutes): the restart drops it first.
            state.OpenBurns.Add(new OpenBridgeBurn { BurnId = redeemed, BaseBlock = older - 100, SettledAtVfx = seenAt });
            BridgeExitSyncState.Save(state);

            // Restart: the process forgets everything but what was saved.
            BaseBridgeExitWatchService.ResetRewindForTests();
            var reloaded = BridgeExitSyncState.GetOrCreate();
            Assert.Equal(2, reloaded.OpenBurns.Count);
            BaseBridgeExitWatchService.ConsumeRewind(reloaded, handling: false);
            BaseBridgeExitWatchService.ConsumeRewind(reloaded, handling: true);
            Assert.Equal(older, reloaded.CatchUpFromBlock);                      // the open burn's block is read again, not the redeemed one's
            Assert.Equal(cursor, reloaded.LastScannedBlock);                      // by the catch-up reader: the cursor stays
            Assert.Equal(older, Assert.Single(reloaded.OpenBurns).BaseBlock);
            Assert.Equal((older, cursor), (BridgeExitSyncState.GetOrCreate().CatchUpFromBlock, BridgeExitSyncState.GetOrCreate().CatchUpToBlock));

            // With no open burn, the stretch alone: two hours of 200 ms blocks.
            BaseBridgeExitWatchService.ResetRewindForTests();
            reloaded.OpenBurns.Clear();
            reloaded.CatchUpFromBlock = reloaded.CatchUpToBlock = null;
            BaseBridgeExitWatchService.ConsumeRewind(reloaded, handling: false);
            BaseBridgeExitWatchService.ConsumeRewind(reloaded, handling: true);
            Assert.Equal(cursor - 36_000 + 1, reloaded.CatchUpFromBlock);

            // A redeemed burn is kept only until its redemption is final. One older than a day of Base blocks is kept while
            // the chain has neither paid nor refunded it, and dropped once its refund is final.
            BaseBridgeExitWatchService.NoteOpenBurn(reloaded, redeemed, cursor);
            Assert.True(Assert.Single(reloaded.OpenBurns).SettledAtVfx > 0);
            PassTheRedemptionWatch();
            BaseBridgeExitWatchService.PruneOpenBurns(reloaded, latest: cursor);
            Assert.Empty(reloaded.OpenBurns);
            BaseBridgeExitWatchService.NoteOpenBurn(reloaded, old, cursor - BaseBridgeExitWatchService.MaxOpenBurnAgeBlocks - 1);
            BaseBridgeExitWatchService.PruneOpenBurns(reloaded, latest: cursor);
            Assert.Equal(new[] { old }, reloaded.OpenBurns.Select(b => b.BurnId));
            Assert.True(VBTCBridgeRefundState.TryInsert(new VBTCBridgeRefundState
            {
                RefundId = old, BaseBurnTxHash = old, BaseBurner = "0x00000000000000000000000000000000000000b1", AmountSats = 100_000,
                Reason = VBTCBridgeRefundState.BelowSmallestExitReason, VfxTxHash = "refund-tx", VfxHeight = Tip,
            }));
            BaseBridgeExitWatchService.PruneOpenBurns(reloaded, latest: cursor);
            Assert.True(Assert.Single(reloaded.OpenBurns).SettledAtVfx > 0);
            PassTheRedemptionWatch();
            BaseBridgeExitWatchService.PruneOpenBurns(reloaded, latest: cursor);
            Assert.Empty(reloaded.OpenBurns);
            BaseBridgeExitWatchService.ResetRewindForTests();
        }

        /// <summary>The VFX tip moves past the watch of a redemption recorded at the block after the tip (below the finality enforce height).</summary>
        private static void PassTheRedemptionWatch() =>
            Globals.LastBlock = new VerifiedXCore.Models.Block { Height = Tip + BurnExitConsensusService.RedemptionWatchBlocks + 2 };

        [Fact]
        public async Task TheWatcher_ReadsBaseAgain_OnceTheNodeHandlesBurns()
        {
            await Start();
            BaseBridgeExitWatchService.ResetRewindForTests();
            var state = new BridgeExitSyncState { LastScannedBlock = 100_000 };
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: false);   // started, not yet a caster
            state.LastScannedBlock = 100_050;                                       // polls move on meanwhile
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: false);
            Assert.Equal(100_050, state.LastScannedBlock);
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: true);
            // Read again by the catch-up reader, up to the cursor, which stays.
            Assert.Equal((100_000 - BaseBridgeExitWatchService.RestartRewindBlocks + 1, 100_050L), (state.CatchUpFromBlock, state.CatchUpToBlock));
            Assert.Equal(100_050, state.LastScannedBlock);
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: true);    // once
            Assert.Equal((100_000 - BaseBridgeExitWatchService.RestartRewindBlocks + 1, 100_050L), (state.CatchUpFromBlock, state.CatchUpToBlock));

            // A caster that loses its place and gets it back reads again from where it stopped handling burns.
            state.CatchUpFromBlock = state.CatchUpToBlock = null; // the catch-up has read its range
            state.LastScannedBlock = 120_000;
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: false);
            state.LastScannedBlock = 120_400;
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: true);
            Assert.Equal((120_000 - BaseBridgeExitWatchService.RestartRewindBlocks + 1, 120_400L), (state.CatchUpFromBlock, state.CatchUpToBlock));
            Assert.Equal(120_400, state.LastScannedBlock);
            BaseBridgeExitWatchService.ResetRewindForTests();
        }

        /// <summary>
        /// #294: a batched Base transaction named by its bare hash just before the path-audit rules and checked just after
        /// them failed for good. When the watcher sees the rules begin it reads the last few minutes of Base once more, and
        /// the batch is named by position; a node that starts after they began does not.
        /// </summary>
        [Fact]
        public async Task TheWatcher_ReadsTheLastMinutesAgain_WhenThePathAuditRulesBegin()
        {
            await Start();
            BaseBridgeExitWatchService.ResetRewindForTests();
            var prior = Globals.PathAuditRulesHeight;
            try
            {
                var state = new BridgeExitSyncState { LastScannedBlock = 50_000 };
                Globals.PathAuditRulesHeight = Tip + 2;                                     // not yet
                BaseBridgeExitWatchService.ConsumeRulesFlip(state);
                Assert.Equal(50_000, state.LastScannedBlock);
                state.LastScannedBlock = 50_010;
                Globals.PathAuditRulesHeight = Tip + 1;                                     // they begin at the next block
                BaseBridgeExitWatchService.ConsumeRulesFlip(state);
                Assert.Equal(50_010 - BaseBridgeExitWatchService.RulesFlipRewindBlocks, state.LastScannedBlock);
                BaseBridgeExitWatchService.ConsumeRulesFlip(state);                         // once
                Assert.Equal(50_010 - BaseBridgeExitWatchService.RulesFlipRewindBlocks, state.LastScannedBlock);

                BaseBridgeExitWatchService.ResetRewindForTests();                           // a node started after they began
                state.LastScannedBlock = 60_000;
                BaseBridgeExitWatchService.ConsumeRulesFlip(state);
                Assert.Equal(60_000, state.LastScannedBlock);
            }
            finally
            {
                Globals.PathAuditRulesHeight = prior;
                BaseBridgeExitWatchService.ResetRewindForTests();
            }
        }

        [Fact]
        public async Task APinnedExitCoinSpentByAnotherTransaction_VoidsThePart_AndTheExitCanBeMadeFromOtherLocks()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var other = await CreateVault(H1 + 2);
            var deposit = await Deposit(vault.Script, 1_000_000);
            await Deposit(other.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var otherLock = await Lock(other.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var attempt = BtcWithdrawals.ExitRefOf(Record(burn), vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault.Uid).State);

            // The coin leaves in a transaction that is not the pinned one (signers that signed something else).
            await Report(_btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 20_000), (vault.Script, 979_000))));

            var part = BtcAttestStore.Withdrawal(attempt)!;
            Assert.Equal(VaultWithdrawalState.Void, part.State);
            Assert.True(part.Pins[0].Dead);
            Assert.StartsWith("FAILED:void@", Record(burn).BtcTxHash);
            var restored = VBTCBridgeLockState.GetByLockId(lockId)!;
            Assert.Equal(0M, restored.UnlockedAmount);
            Assert.True(restored.IsBlacklisted);          // this vault's signers did what they must never do
            Assert.False(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(burn));
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).SettledExitSats);

            // The burn is still owed; another vault's lock pays it.
            Assert.Equal(otherLock, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.004M, null, Tip + 1)!).LockId);
            await Mine(Exit(burn, BtcDest, (otherLock, other.Uid, 0.004M)));
            await SignAndConfirm(Part(burn, other.Uid).Pins[0]);
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
        }

        /// <summary>
        /// From BridgeVoidKeepsLocksHeight a voided part's lock is given back for use, not blacklisted: the void proves the
        /// exit unpaid, and a blacklisted lock left the minter it backed with nothing to redeem against (every later plan
        /// passed it over). Its vault is kept out of exit plans for a while instead; the burn is paid from another lock, and
        /// the given-back lock backs a later exit.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AVoidedPartsLock_IsGivenBack_AndStillBacksALaterExit()
        {
            var priorHeight = Globals.BridgeVoidKeepsLocksHeight;
            Globals.BridgeVoidKeepsLocksHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var other = await CreateVault(H1 + 2);
                var deposit = await Deposit(vault.Script, 1_000_000);
                await Deposit(other.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var otherLock = await Lock(other.Uid, 0.004M);
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault.Uid).State);

                await Report(_btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 20_000), (vault.Script, 979_000))));

                Assert.StartsWith("FAILED:void@", Record(burn).BtcTxHash);
                var restored = VBTCBridgeLockState.GetByLockId(lockId)!;
                Assert.Equal(0M, restored.UnlockedAmount);
                Assert.False(restored.IsBlacklisted);

                // The vault's pause is read from the chain's rows, not kept in memory: a restart does not lift it, and it
                // ends after VoidPauseBlocks.
                Assert.False(VerifiedXCore.Bitcoin.Services.FrostContractBlacklist.IsBlacklisted(vault.Uid));
                Assert.True(BtcWithdrawals.PausedByVoidedExit(vault.Uid, Tip + 1));
                Assert.False(BtcWithdrawals.PausedByVoidedExit(other.Uid, Tip + 1));
                Assert.False(BtcWithdrawals.PausedByVoidedExit(vault.Uid, Tip + 1 + BtcWithdrawals.VoidPauseBlocks));

                // The burn is paid from the other vault's lock.
                await Mine(Exit(burn, BtcDest, (otherLock, other.Uid, 0.004M)));
                await SignAndConfirm(Part(burn, other.Uid).Pins[0]);
                Assert.True(Record(burn).IsComplete);

                // The given-back lock is what backs the next exit (the minter it backed can redeem).
                Assert.Equal(lockId, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.004M, null, Tip + 1)!).LockId);
            }
            finally
            {
                Globals.BridgeVoidKeepsLocksHeight = priorHeight;
            }
        }

        /// <summary>A lock a void blacklisted before BridgeVoidKeepsLocksHeight is given back for use when that block starts.</summary>
        [Fact]
        public async Task ALockAVoidBlacklistedBeforeTheHeight_IsGivenBackAtIt()
        {
            var priorHeight = Globals.BridgeVoidKeepsLocksHeight;
            Globals.BridgeVoidKeepsLocksHeight = long.MaxValue;                       // the void comes before the height
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var deposit = await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
                await Report(_btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 20_000), (vault.Script, 979_000))));
                Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsBlacklisted);
                Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.004M, null, Tip + 1));

                var height = Globals.LastBlock.Height + 1;
                Globals.BridgeVoidKeepsLocksHeight = height;
                BtcAttestApply.OnBlockStart(height);

                Assert.False(VBTCBridgeLockState.GetByLockId(lockId)!.IsBlacklisted);
                Assert.Equal(lockId, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.004M, null, Tip + 1)!).LockId);
            }
            finally { Globals.BridgeVoidKeepsLocksHeight = priorHeight; }
        }

        /// <summary>
        /// C-179: an exit drawn on two vaults, one part paid (the burn used), the other voided - its coin spent by
        /// another transaction. The voided part's locks were taken out of use and the exit left open, neither failed nor
        /// complete, so the burner's vBTC was burned on Base and that part never paid. It is now fixed again on its own
        /// vault's free coins in the same report, paid, and the exit completes; its locks stay drawn.
        /// </summary>
        [Fact]
        public async Task AVoidedPartOfAnExitAlreadyPartlyPaid_IsFixedAgainOnItsVault_AndTheExitCompletes()
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = 0;                        // the reopen itself (the wait: #262)
            await Start();
            var vault = await CreateVault(H1 + 1);
            var other = await CreateVault(H1 + 2);
            await Deposit(vault.Script, 1_000_000);
            var otherDeposit = await Deposit(other.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var otherLock = await Lock(other.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
            Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault.Uid).State);
            Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, other.Uid).State);

            await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);                    // one part paid: the burn is used
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault.Uid).State);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));

            // The other part's coin leaves in a transaction that is not the pinned one, with change back to its vault.
            await Report(_btc.Mine(Pay(new[] { new OutPoint(otherDeposit, 0) }, (Elsewhere(), 20_000), (other.Script, 979_000))));

            var part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);                   // fixed again, in the same report
            Assert.Equal(2, part.Pins.Count);
            Assert.True(part.Pins[0].Dead);
            Assert.False(part.Pins[1].Dead);
            Assert.False(VBTCBridgeLockState.GetByLockId(otherLock)!.IsBlacklisted);
            Assert.False(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);

            await SignAndConfirm(part.Pins[1]);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, other.Uid).State);
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
        }

        /// <summary>
        /// C-200: a part fixed again after its transactions were voided keeps them, dead, and they counted toward the
        /// eight payment transactions a part may have: a part whose fee had been raised seven times was fixed again at
        /// 10 sat/vB as its eighth and could never be raised again. Only live transactions count now.
        /// </summary>
        [Fact]
        public async Task APartFixedAgainAfterManyRaises_CanStillHaveItsFeeRaised()
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = 0;                        // the reopen itself (the wait: #262)
            await Start();
            var vault = await CreateVault(H1 + 1);
            var other = await CreateVault(H1 + 2);
            await Deposit(vault.Script, 1_000_000);
            var otherDeposit = await Deposit(other.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var otherLock = await Lock(other.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
            await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);                    // one part paid

            // The other part has had its fee raised seven times (eight transactions on the same coin), as the rule does.
            var raised = Part(burn, other.Uid);
            var first = raised.Pins[0];
            for (var i = 1; i < BtcWithdrawals.MaxPins; i++)
            {
                var copy = JsonConvert.DeserializeObject<VaultPin>(JsonConvert.SerializeObject(first))!;
                copy.Txid = Convert.ToHexString(RandomUtils.GetBytes(32)).ToLowerInvariant();
                copy.FeeRate = first.FeeRate << i;
                raised.Pins.Add(copy);
            }
            BtcAttestStore.SaveWithdrawal(raised);

            // Its coin leaves in another transaction: every one of them is dead, and the part is fixed again.
            await Report(_btc.Mine(Pay(new[] { new OutPoint(otherDeposit, 0) }, (Elsewhere(), 20_000), (other.Script, 979_000))));
            var part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            Assert.Equal(BtcWithdrawals.MaxPins + 1, part.Pins.Count);
            Assert.Equal(BtcWithdrawals.MaxPins, part.Pins.Count(p => p.Dead));
            var live = part.Pins.Last();
            Assert.Equal(BtcWithdrawals.ExitFeeRate, live.FeeRate);

            // Not confirming, its fee is raised by the rule as any part's.
            long Looks(long from) => from % BtcAttestRules.TakeRetryBlocks == 0 ? from : from + BtcAttestRules.TakeRetryBlocks - from % BtcAttestRules.TakeRetryBlocks;
            await AdvanceTo(Looks(live.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            part = Part(burn, other.Uid);
            Assert.Equal(BtcWithdrawals.MaxPins + 2, part.Pins.Count);
            Assert.Equal(BtcWithdrawals.ExitFeeRate * 2, part.Pins.Last().FeeRate);
        }

        /// <summary>
        /// C-200: the least an exit part may be (MinExitPartSats) is sized for one coin. A part at that size on a vault
        /// holding only small coins was pinned at 10 sat/vB on many of them, and its fee could then never be raised,
        /// while nothing else can move a pinned part. Such a part now waits instead (the exit fails by rule and its locks
        /// come back); the same part on one coin is pinned.
        /// </summary>
        [Fact]
        public async Task APartThatCouldNotBearTheRaisesOnTheCoinsItWouldSpend_IsNotPinned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Report(_btc.Mine(Pay(null, Enumerable.Repeat((vault.Script, 1_100L), 23).ToArray())));   // 23 small coins
            var amount = BtcWithdrawals.MinExitPartSats / 100_000_000M;
            var lockId = await Lock(vault.Uid, amount);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, amount)));
            var part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Waiting, part.State);
            Assert.Empty(part.Pins);
            Assert.Contains("its fee could not be raised to 160 sat/vB", part.WaitingReason);

            // On one coin the same part bears every raise, and is pinned.
            var single = await CreateVault(H1 + 2);
            await Deposit(single.Script, 1_000_000);
            var singleLock = await Lock(single.Uid, amount);
            var singleBurn = NewBurn();
            await Mine(Exit(singleBurn, BtcDest, (singleLock, single.Uid, amount)));
            Assert.Equal(VaultWithdrawalState.Pinned, Part(singleBurn, single.Uid).State);
        }

        /// <summary>
        /// C-245: an exit is signed for its vault up to that vault's part of the plan, but the plan was not checked against
        /// what applying the exit drew: the single-lock shape draws no lock at all, so an older vault's signers would pay
        /// its Bitcoin with no lock drawn behind it (and the lock could be planned again). What was drawn is now recorded
        /// with the exit, and signed for only.
        /// </summary>
        [Fact]
        public async Task AnOlderVaultsSingleLockExit_DrawsNoLock_AndIsNotSigned()
        {
            var older = await CreateVault(H1 - 50);
            await Start();
            var lockId = await Lock(older.Uid, 0.002M);
            var priorRecord = Globals.BitcoinAttestationRecordHeight;
            var priorRules = Globals.PathAuditRulesHeight;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;                   // as on mainnet before the rules
            Globals.PathAuditRulesHeight = long.MaxValue;
            try
            {
                var burn = NewBurn();
                await Mine(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = older.Uid, LockId = lockId, Amount = 0.002M, AmountSats = 200_000L,
                    BtcDestination = BtcDest, BaseBurnTxHash = burn,
                }, free: true));
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(lockId)!.UnlockedAmount);   // no lock was drawn
                Assert.Equal("[]", Record(burn).DrawnAllocationsJson);
                var (_, cap, _) = FrostSigningAuthorization.ResolveBtcExitForContract(BtcWithdrawals.ExitSigningReference(burn, older.Uid), older.Uid);
                Assert.Equal(0, cap);
            }
            finally
            {
                Globals.BitcoinAttestationRecordHeight = priorRecord;
                Globals.PathAuditRulesHeight = priorRules;
            }
        }

        /// <summary>
        /// C-262: a voided part reopened on other coins was paid twice when a Bitcoin rewind dropped the spend that voided
        /// it: its earlier transaction was signed and confirmed too. The part now waits until that spend is buried, and a
        /// rewind during the wait makes the earlier transaction its payment again - paid once.
        /// </summary>
        [Fact]
        public async Task AVoidedPartWhoseVoidingSpendIsRewound_IsPaidOnceByItsEarlierTransaction()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var other = await CreateVault(H1 + 2);
            await Deposit(vault.Script, 1_000_000);
            var otherDeposit = await Deposit(other.Script, 1_000_000);
            await Deposit(other.Script, 1_000_000);                                       // a spare coin it could be fixed on
            var lockId = await Lock(vault.Uid, 0.004M);
            var otherLock = await Lock(other.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
            await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);
            var first = Part(burn, other.Uid).Pins[0];

            var at = _btc.Mine(Pay(new[] { new OutPoint(otherDeposit, 0) }, (Elsewhere(), 20_000), (other.Script, 979_000)));
            await Report(at);
            var part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Waiting, part.State);                          // not fixed on the spare coin yet
            Assert.True(Assert.Single(part.Pins).Dead);
            Assert.Contains("once that spend has", part.WaitingReason);

            await Reorganise(at - 1);                                                      // the voiding spend is gone
            part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            Assert.False(Assert.Single(part.Pins).Dead);
            Assert.Equal(first.Txid, part.Pins[0].Txid);

            await SignAndConfirm(part.Pins[0]);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, other.Uid).State);
            Assert.True(Record(burn).IsComplete);
            Assert.Equal(400_000, BtcAttestStore.Total(other.Uid).SettledExitSats);         // once
        }

        /// <summary>C-262: once the voiding spend is buried past the wait, the part is fixed again on its vault's other coins and paid.</summary>
        [Fact]
        public async Task AVoidedPart_IsFixedAgainOnOtherCoins_OnceTheVoidingSpendIsBuried()
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var other = await CreateVault(H1 + 2);
            await Deposit(vault.Script, 1_000_000);
            var otherDeposit = await Deposit(other.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var otherLock = await Lock(other.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
            await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);

            await Report(_btc.Mine(Pay(new[] { new OutPoint(otherDeposit, 0) }, (Elsewhere(), 20_000), (other.Script, 979_000))));
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, other.Uid).State);
            await Deposit(other.Script, 50_000);                                           // Bitcoin moves on past the wait
            var part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            var fresh = part.Pins.Last();
            Assert.False(fresh.Dead);
            await SignAndConfirm(fresh);
            Assert.True(Record(burn).IsComplete);
            Assert.Equal(400_000, BtcAttestStore.Total(other.Uid).SettledExitSats);
        }

        /// <summary>
        /// C-262 residual: a Bitcoin reorganisation deeper than the wait drops the voiding spend after the part was fixed
        /// again on other coins. Its earlier transaction confirming went unnoticed (its coin had no holder), the part stayed
        /// pinned and the newer transaction was signed and paid it a second time. The earlier one now pays the part and
        /// frees the newer one's coin; if the newer one was signed already and confirms too, that payment is recorded as
        /// owed to nobody, and the part is credited once.
        /// </summary>
        [Fact]
        public async Task AVoidedPartsEarlierTransaction_ConfirmingAfterAReorgDeeperThanTheWait_PaysItOnce_AndASecondPaymentIsRecorded()
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var other = await CreateVault(H1 + 2);
            await Deposit(vault.Script, 1_000_000);
            var otherDeposit = await Deposit(other.Script, 1_000_000);
            await Deposit(other.Script, 1_000_000);                                       // the coin it is fixed again on
            var lockId = await Lock(vault.Uid, 0.004M);
            var otherLock = await Lock(other.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
            await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);
            var first = Part(burn, other.Uid).Pins[0];

            var at = _btc.Mine(Pay(new[] { new OutPoint(otherDeposit, 0) }, (Elsewhere(), 20_000), (Elsewhere(), 979_000)));
            await Report(at);
            await Deposit(other.Script, 50_000);                                           // past the wait
            var part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            Assert.Equal(0, part.ReopenedAtBitcoinHeight);
            var fresh = part.Pins.Last();
            Assert.False(fresh.Dead);
            Assert.NotEqual(first.Txid, fresh.Txid);

            await Reorganise(at - 1);                                                      // deeper than the wait
            Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, other.Uid).State);

            await SignAndConfirm(first);                                                   // the earlier transaction confirms
            part = Part(burn, other.Uid);
            Assert.Equal(VaultWithdrawalState.Settled, part.State);
            Assert.Equal(first.Txid, part.SettledTxid);
            Assert.True(Record(burn).IsComplete);
            Assert.All(fresh.Inputs, o => Assert.NotEqual(VaultCoinStatus.Pinned, BtcAttestStore.Coin(o)!.Status)); // no validator signs the newer one

            await SignAndConfirm(fresh);                                                   // signed before, it confirms too
            part = Part(burn, other.Uid);
            Assert.Equal(first.Txid, part.SettledTxid);
            Assert.Equal(new[] { fresh.Txid }, part.UnowedPaymentTxids);
            Assert.Equal(400_000, BtcAttestStore.Total(other.Uid).SettledExitSats);         // credited once
        }

        // ── What an exit may draw on ────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnExit_DrawsOnWatchedVaultsOrOlderOnes_NeverBoth_AndNeverOnAPartTooSmallToPay()
        {
            var older = await CreateVault(H1 - 50);
            await Start();
            var watched = await CreateVault(H1 + 1);
            await Deposit(watched.Script, 1_000_000);
            var olderLock = await Lock(older.Uid, 0.002M);
            var watchedLock = await Lock(watched.Uid, 0.003M);

            await RefusedInBlock(Exit(NewBurn(), BtcDest, (olderLock, older.Uid, 0.001M), (watchedLock, watched.Uid, 0.001M)), "not on both");
            // The lock's own record says which vault it belongs to, whatever the transaction claims.
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (olderLock, watched.Uid, 0.001M), (watchedLock, watched.Uid, 0.001M)), "not on both");
            await RefusedInBlock(Exit(NewBurn(), BtcDest, (watchedLock, watched.Uid, 0.00025185M)), "at least 25186 sats");
            await RefusedInBlock(Exit(NewBurn(), "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx", (watchedLock, watched.Uid, 0.001M)), "not an address on this network");
            // To the address of the vault that would pay it: the payment could not be told from the change, and no signer would sign it.
            await RefusedInBlock(Exit(NewBurn(), watched.Address, (watchedLock, watched.Uid, 0.001M)), "is the deposit address of vault");

            // The smallest part a vault can pay is accepted and pinned: what is left after its first fee (10 sat/vB) can
            // still pay four doublings of it and an output of the dust limit.
            var smallBurn = NewBurn();
            await Mine(Exit(smallBurn, BtcDest, (watchedLock, watched.Uid, 0.00025186M)));
            var pin = Assert.Single(Part(smallBurn, watched.Uid).Pins);
            Assert.Equal(25_186 - 1_540, pin.DestinationSats);

            // An exit on older vaults only is not touched by these rules: it is paid the earlier way, and nothing is pinned for it.
            var burn = NewBurn();
            var old = await Mine(Exit(burn, BtcDest, (olderLock, older.Uid, 0.001M)));
            Assert.Null(BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(Record(burn), older.Uid)));
            Assert.Empty(BtcAttestStore.ExitParts(old.Hash, Tip));
            Assert.Null(BtcWithdrawals.ExitRefusal(ExitComplete(burn, new string('b', 64))));
            Assert.True((await Verify(ExitComplete(burn, new string('b', 64)), Tip + 1)).Ok);
            // Closed only by the caster that made it: another could fail an exit this one had paid (round 20).
            var otherCaster = Signers[1];
            var notMine = SignedBy(otherCaster, otherCaster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, new
            {
                Function = "VBTCBridgeExitToBTCFail()", BaseBurnTxHash = burn, ExitTxHash = old.Hash, Reason = "test",
                FailedAllocations = new[] { new PoolUnlockAllocation { LockId = olderLock, SmartContractUID = older.Uid, UnlockAmount = 0.001M } },
            }, free: true);
            // (Outside the committee here, it is refused for that first: the committee is checked before the exit is read.)
            var (notMineOk, notMineWhy) = await Verify(notMine, Tip + 1);
            Assert.False(notMineOk);
            Assert.True(notMineWhy.Contains("only by the caster that made it") || notMineWhy.Contains(BridgeTxRules.SubmitterNotInCommitteeReason), notMineWhy);
            // From the freeze no failure is taken either.
            Assert.Contains("no longer accepted", BtcLegacyFreeze.Refusal(notMine, Globals.BitcoinAttestationHeight));

            // The caster fails an older-vault exit whose vault could not sign, and makes the exit again from what is left:
            // watched vaults' locks too (the handler's own retry; round 14's rule against it stranded honest burns and was
            // withdrawn in round 15).
            var failedBurn = NewBurn();
            var failedExit = await Mine(Exit(failedBurn, BtcDest, (olderLock, older.Uid, 0.0005M)));
            await Mine(ExitFail(failedBurn, failedExit, (olderLock, older.Uid, 0.0005M)));
            Assert.True(Record(failedBurn).IsFailedRecord);
            var (retryOk, retryWhy) = await Verify(Exit(failedBurn, BtcDest, (watchedLock, watched.Uid, 0.0005M)), Tip + 1);
            Assert.True(retryOk, retryWhy);
        }

        /// <summary>
        /// The handler fails the part of an older exit some vaults could not sign and completes the rest. A failure marked
        /// the whole exit failed: a completion mined later was refused, the burn was never consumed, and the burn could be
        /// exited again, the paid part paid twice (fifth review, round 21). A partial failure leaves the exit open.
        /// </summary>
        [Fact]
        public async Task APartialFailureOfAnOlderExit_LeavesItOpenForItsCompletion()
        {
            var older = await CreateVault(H1 - 50);
            await Start();
            var first = await Lock(older.Uid, 0.002M);
            var second = await Lock(older.Uid, 0.002M);
            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (first, older.Uid, 0.001M), (second, older.Uid, 0.001M)));
            await Mine(ExitFail(burn, exit, (second, older.Uid, 0.001M)));

            var record = Record(burn);
            Assert.False(record.IsFailedRecord);
            Assert.False(record.IsComplete);
            Assert.Equal(first, Assert.Single(JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(record.AllocationsJson!)!).LockId);
            await RefusedInBlock(Exit(burn, BtcDest, (second, older.Uid, 0.001M)), "Duplicate Base burn");
            var (ok, why) = await Verify(ExitComplete(burn, new string('c', 64)), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>
        /// A failed older-vault exit blacklisted every lock it drew on: the lock's whole remaining balance left the pool for
        /// good while the vBTC.b it backed stayed on Base, with nothing to redeem against. From the height the failure gives
        /// back what it reserved and the lock stays in use; at that block the locks earlier failures blacklisted come back.
        /// </summary>
        [Fact]
        public async Task AFailedOlderExit_LeavesItsLocksInUse_AndEarlierFailuresAreGivenBackAtTheHeight()
        {
            var gate = Globals.BridgeFailKeepsLocksHeight;
            Globals.BridgeFailKeepsLocksHeight = long.MaxValue;
            try
            {
                var older = await CreateVault(H1 - 50);
                await Start();
                var before = await Lock(older.Uid, 0.002M);
                var after = await Lock(older.Uid, 0.002M);

                // Below the height: blacklisted, the lock's other 0.0015 out of every exit and unlock.
                var burn = NewBurn();
                var exit = await Mine(Exit(burn, BtcDest, (before, older.Uid, 0.0005M)));
                await Mine(ExitFail(burn, exit, (before, older.Uid, 0.0005M)));
                Assert.True(VBTCBridgeLockState.GetByLockId(before)!.IsBlacklisted);
                Assert.DoesNotContain(VBTCBridgeLockState.GetAvailableLocksFIFO(), l => l.LockId == before); // what exits and unlocks draw on

                // At the height: the earlier failure's lock is given back.
                Globals.BridgeFailKeepsLocksHeight = Tip + 1;
                await Apply(Tip + 1);
                var givenBack = VBTCBridgeLockState.GetByLockId(before)!;
                Assert.False(givenBack.IsBlacklisted);
                Assert.Equal(0.002M, givenBack.RemainingAmount);
                Assert.Contains(VBTCBridgeLockState.GetAvailableLocksFIFO(), l => l.LockId == before);

                // From the height: a failure gives back what it reserved, and the lock stays in use.
                var second = NewBurn();
                var secondExit = await Mine(Exit(second, BtcDest, (after, older.Uid, 0.0005M)));
                Assert.Equal(0.0015M, VBTCBridgeLockState.GetByLockId(after)!.RemainingAmount);
                await Mine(ExitFail(second, secondExit, (after, older.Uid, 0.0005M)));
                var kept = VBTCBridgeLockState.GetByLockId(after)!;
                Assert.False(kept.IsBlacklisted);
                Assert.Equal(0.002M, kept.RemainingAmount);
                Assert.True(Record(second).IsFailedRecord);
                Assert.Contains(VBTCBridgeLockState.GetAvailableLocksFIFO(), l => l.LockId == after);
                Assert.Equal(0.004M, VBTCBridgeLockState.GetTotalAvailableAmount());
            }
            finally { Globals.BridgeFailKeepsLocksHeight = gate; }
        }

        /// <summary>
        /// From the height a failure gives its locks back for use, so a completion and a failure of one exit in one block
        /// would leave locks paid out on Bitcoin to be drawn again: both are judged on the exit as the block before left it.
        /// The block's guard takes only the first of the two (the other waits for the next block, where the exit's state
        /// decides it), and a failure applied to an exit already completed gives nothing back.
        /// </summary>
        [Fact]
        public async Task AnOlderExitCompletedAndFailedInOneBlock_LeavesItsPaidLocksSpent()
        {
            var gate = Globals.BridgeFailKeepsLocksHeight;
            Globals.BridgeFailKeepsLocksHeight = H1;
            try
            {
                var older = await CreateVault(H1 - 50);
                await Start();
                var lockId = await Lock(older.Uid, 0.002M);
                var burn = NewBurn();
                var exit = await Mine(Exit(burn, BtcDest, (lockId, older.Uid, 0.002M)));
                var complete = ExitComplete(burn, new string('d', 64));
                var fail = ExitFail(burn, exit, (lockId, older.Uid, 0.002M));
                Assert.True((await Verify(complete, Tip + 1)).Ok);
                Assert.True((await Verify(fail, Tip + 1)).Ok);

                // The guard the producer and block validation share takes the first of the two, in either order.
                foreach (var (first, second) in new[] { (complete, fail), (fail, complete) })
                {
                    var block = new VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.State();
                    Assert.True(VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(first, block, Tip + 1).Ok);
                    var (ok, why) = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(second, block, Tip + 1);
                    Assert.False(ok);
                    Assert.StartsWith(VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.ExitAlreadyClosedPrefix, why);
                }
                // Below the height the pair is not refused (as before).
                var below = new VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.State();
                Globals.BridgeFailKeepsLocksHeight = Tip + 2;
                Assert.True(VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(complete, below, Tip + 1).Ok);
                Assert.True(VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(fail, below, Tip + 1).Ok);
                Globals.BridgeFailKeepsLocksHeight = H1;

                // Applied together anyway: the completion stands, and the failure gives back nothing of the paid lock.
                await Apply(Tip + 1, complete, fail);
                var spent = VBTCBridgeLockState.GetByLockId(lockId)!;
                Assert.Equal(0M, spent.RemainingAmount);
                Assert.False(spent.IsBlacklisted);
                Assert.DoesNotContain(VBTCBridgeLockState.GetAvailableLocksFIFO(), l => l.LockId == lockId);
                Assert.True(Record(burn).IsComplete);
                Assert.False(Record(burn).IsFailedRecord);
            }
            finally { Globals.BridgeFailKeepsLocksHeight = gate; }
        }

        /// <summary>
        /// C-059: before the path-audit height an exit on an older vault may name one lock twice, the second time by an
        /// alias ("L1 "): both pass, the first draws the lock, the second draws nothing, and the plan records both. The
        /// signer's payout cap summed the plan, twice what the lock gave up. Each part is now the lock as its own record
        /// names it: an alias or a second naming leaves the exit unsigned (its FAIL and re-exit path stays open).
        /// </summary>
        [Fact]
        public async Task AnOlderExitNamingOneLockTwice_BeforeThePathAuditHeight_IsNotSigned()
        {
            var older = await CreateVault(H1 - 50);
            await Start();
            var lockId = await Lock(older.Uid, 0.002M);
            var gate = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = long.MaxValue;   // mainnet today: exits are not yet held to exact lock names
            try
            {
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (lockId, older.Uid, 0.002M), (lockId + " ", older.Uid, 0.002M)));
                Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);   // the lock gave up 0.002 BTC, once
                Assert.Equal(2, JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(Record(burn).AllocationsJson!)!.Count);

                var (exit, cap, why) = FrostSigningAuthorization.ResolveBtcExitForContract(BtcWithdrawals.ExitSigningReference(burn, older.Uid), older.Uid);
                Assert.Null(exit);
                Assert.Equal(0L, cap);
                Assert.Contains("does not allocate", why);

                // An exit that names its lock once, exactly, is still signed for what the lock gave up.
                var honestLock = await Lock(older.Uid, 0.002M);
                var honestBurn = NewBurn();
                await Mine(Exit(honestBurn, BtcDest, (honestLock, older.Uid, 0.002M)));
                var (honest, honestCap, _) = FrostSigningAuthorization.ResolveBtcExitForContract(BtcWithdrawals.ExitSigningReference(honestBurn, older.Uid), older.Uid);
                Assert.NotNull(honest);
                Assert.Equal(200_000L, honestCap);
            }
            finally { Globals.PathAuditRulesHeight = gate; }
        }

        /// <summary>
        /// C-059 (unlock): from the path-audit height a single-lock unlock names the lock by its own id, as an exit does.
        /// The lookup trims and ignores case and the block's guard compares ids as written, so an unlock under an alias
        /// ("L1 ") and an exit under the real id drew the same lock in one block, the exit then signed for a lock the
        /// unlock had freed. An alias is refused; the lock's own id is not refused for its spelling.
        /// </summary>
        [Fact]
        public async Task ASingleLockUnlock_NamesTheLockByItsOwnId()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.002M);
            VfxTx Unlock(string named) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_UNLOCK, new
            {
                Function = "VBTCBridgeUnlock()", ContractUID = vault.Uid, LockId = named, Amount = 0.002M, AmountSats = 200_000L,
                ExitBurnTxHash = "0x" + new string('e', 64),
            }, free: true);

            foreach (var alias in new[] { lockId + " ", " " + lockId, lockId.ToUpperInvariant() == lockId ? lockId.ToLowerInvariant() : lockId.ToUpperInvariant() })
                await RefusedInBlock(Unlock(alias), "by its own id");
            var (_, why) = await Verify(Unlock(lockId), Tip + 1);
            Assert.DoesNotContain("by its own id", why ?? "");
        }

        /// <summary>
        /// Two failures of the same part of an older exit in one block: each is judged on the plan the block before left,
        /// so both passed, and applied together the second found the trimmed plan, matched nothing and failed the whole
        /// exit - whose paid part could then be exited and paid again. The block takes one failure per exit; the second
        /// is refused there, and in a later block it is refused because the part is no longer in the plan.
        /// </summary>
        [Fact]
        public async Task TwoFailuresOfOnePartOfAnOlderExit_InOneBlock_TheSecondIsRefused()
        {
            var older = await CreateVault(H1 - 50);
            await Start();
            var first = await Lock(older.Uid, 0.002M);
            var second = await Lock(older.Uid, 0.002M);
            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (first, older.Uid, 0.001M), (second, older.Uid, 0.001M)));
            var one = ExitFail(burn, exit, (second, older.Uid, 0.001M));
            var two = ExitFail("0x" + burn[2..].ToUpperInvariant(), exit, (second, older.Uid, 0.001M));   // another spelling: another transaction
            Assert.NotEqual(one.Hash, two.Hash);
            Assert.True((await Verify(one, Tip + 1)).Ok);
            Assert.True((await Verify(two, Tip + 1)).Ok);   // each alone passes on the block before's state

            // The block's guard (BlockValidatorService.ValidateBlock and ProcessTxPool offer it every bridge transaction).
            Assert.True(BridgeIntraBlockGuard.AppliesTo(two.TransactionType));
            var guard = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(one, guard, Tip + 1).Ok);
            var (ok, why) = BridgeIntraBlockGuard.TryRegister(two, guard, Tip + 1);
            Assert.False(ok);
            Assert.StartsWith(BridgeIntraBlockGuard.ExitAlreadyFailedPrefix, why);
            Assert.False(VerifiedXCore.Services.BlockValidatorService.IsStateCorruptionSignal(why));   // a producer's fault: no restore or rebuild

            await Apply(Tip + 1, one);
            var record = Record(burn);
            Assert.False(record.IsFailedRecord);                 // the paid part stays open for its completion
            Assert.False(record.IsComplete);
            Assert.Equal(first, Assert.Single(JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(record.AllocationsJson!)!).LockId);
            await RefusedInBlock(two, "not part of this exit's plan");
        }

        /// <summary>
        /// The plan takes the oldest locks first and gave up when a vault's share came out under the smallest part an
        /// exit may have. One small lock at the front of the queue (a remnant of an earlier exit, or one made on purpose)
        /// then ended the plan for every exit that reached it. The vault is left out and the plan made without it.
        /// </summary>
        [Fact]
        public async Task ASmallLockAtTheFrontOfTheQueue_IsLeftOutOfThePlan_NotTheEndOfIt()
        {
            await Start();
            var small = await CreateVault(H1 + 1);
            var large = await CreateVault(H1 + 2);
            await Deposit(small.Script, 500_000);
            await Deposit(large.Script, 1_000_000);
            var smallLock = await Lock(small.Uid, 0.0001M);      // 10,000 sats: under the smallest part
            var largeLock = await Lock(large.Uid, 0.005M);

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1);
            Assert.NotNull(plan);
            Assert.Equal(largeLock, Assert.Single(plan!).LockId);
            Assert.Equal(0.002M, plan[0].UnlockAmount);
            Assert.DoesNotContain(plan, a => a.LockId == smallLock);
            // More than the rest can pay is still not planned.
            Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.00505M, null, Tip + 1));
        }

        /// <summary>
        /// A vault whose Bitcoin key had fewer holders that count than it needs to sign keeps its bridge locks, but no
        /// plan draws on them: an exit part there is never paid, and vBTC unlocked there can be neither withdrawn nor
        /// bridged (consensus side: BridgeAllocationsSignableTests).
        /// </summary>
        [Fact]
        public async Task AVaultWhoseKeyCannotSign_IsLeftOutOfExitAndUnlockPlans()
        {
            await Start();
            var weak = await CreateVault(H1 + 1);
            var sound = await CreateVault(H1 + 2);
            await Deposit(weak.Script, 1_000_000);
            await Deposit(sound.Script, 1_000_000);
            var weakLock = await Lock(weak.Uid, 0.005M);
            var soundLock = await Lock(sound.Uid, 0.005M);
            var at = VBTCBridgeLockState.GetByLockId(weakLock)!.LockTimestamp;
            var sr = VBTCBridgeLockState.GetByLockId(soundLock)!;
            sr.LockTimestamp = at + 1; VBTCBridgeLockState.GetCollection().Update(sr);                    // weak, then sound
            Assert.Equal(weakLock, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1)!).LockId);

            // Fewer holders than it needs, as BtcVaultKeys.CheckHealth records at an epoch (driven in BtcAttest21).
            var key = BtcAttestStore.ScriptRowForVault(weak.Uid)!;
            key.HealthyHolders = BtcVaultKeys.MinSigners(key) - 1;
            BtcAttestStore.SaveScript(key);
            Assert.NotNull(BtcVaultKeys.CannotSignRefusal(weak.Uid));

            Assert.Equal(soundLock, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1)!).LockId);
            Assert.Equal(soundLock, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.002M, Tip + 1)!).LockId);
            Assert.Equal(soundLock, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.002M, Tip + 1, _holder.Address)!).LockId);
            Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.006M, null, Tip + 1));         // more than the sound vault holds

        }

        /// <summary>
        /// An exit paying a vault it draws on is refused, and the plan never looked at the destination: a burn to a watched
        /// vault's deposit address was refused at every attempt and never paid (fifth review, round 23).
        /// </summary>
        [Fact]
        public async Task AnExitToAVaultsOwnDepositAddress_IsPlannedOnOtherVaults()
        {
            await Start();
            var first = await CreateVault(H1 + 1);
            var second = await CreateVault(H1 + 2);
            await Deposit(first.Script, 1_000_000);
            await Deposit(second.Script, 1_000_000);
            var firstLock = await Lock(first.Uid, 0.005M);
            var secondLock = await Lock(second.Uid, 0.005M);
            var firstAddress = BtcAttestStore.ScriptRowsForVault(first.Uid).First().DepositAddress;

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1, firstAddress)!;
            Assert.Equal(secondLock, Assert.Single(plan).LockId);
            var (ok, why) = await Verify(Exit(NewBurn(), firstAddress, plan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
            // The first vault's lock (the queue may take it first: both locks can share a second) would be refused.
            Assert.False((await Verify(Exit(NewBurn(), firstAddress, (firstLock, first.Uid, 0.002M)), Tip + 1)).Item1);
        }

        /// <summary>
        /// A lock made before the path-audit rules could carry an id consensus no longer takes in a transaction (not
        /// printable ASCII, spaces around): every plan reaching it was refused, freezing unlocks and exits (round 26). The
        /// store trims an id's surrounding spaces, so a control character stands for the second kind here: " padded " was
        /// stored as "padded", a lock a plan may take, and it passed only while the store's order put the other lock first.
        /// </summary>
        [Fact]
        public async Task ALockWhoseIdCannotBeNamed_IsLeftOutOfThePlan()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var odd = await Lock(vault.Uid, 0.002M);
            var next = await Lock(vault.Uid, 0.005M);
            foreach (var id in new[] { "été", "tab\there" })
            {
                var record = VBTCBridgeLockState.GetByLockId(odd)!;
                VBTCBridgeLockState.GetCollection().Delete(record.LockId);
                record.LockId = id; odd = id;
                VBTCBridgeLockState.GetCollection().Insert(record);
                var plan = BridgePoolUnlockService.ComputeAllocationPlan(0.003M)!;
                Assert.Equal(next, Assert.Single(plan).LockId);
            }
        }

        /// <summary>
        /// A plan is one transaction under the size cap: tiny locks at the front of the queue made every plan reaching
        /// them too large, and those burns went unpaid (round 27). Dust is passed over first; a plan names 100 locks at most.
        /// </summary>
        [Fact]
        public async Task TinyLocksAtTheFront_DoNotMakeEveryPlanTooLarge()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 2_000_000);
            for (var i = 0; i < 5; i++) await Lock(vault.Uid, 0.00001M);
            var big = await Lock(vault.Uid, 0.01M);
            Assert.Equal(big, Assert.Single(BridgePoolUnlockService.ComputeAllocationPlan(0.005M)!).LockId);   // dust passed over
            Assert.Equal(6, BridgePoolUnlockService.ComputeAllocationPlan(0.01005M)!.Count);                  // needed: used
            Assert.False(BridgePoolUnlockService.Nameable(new string('a', BridgePoolUnlockService.MaxLockIdLength + 1)));
        }

        /// <summary>
        /// Passing over dust could leave a vault's part under the exit minimum that its dust would have lifted over it;
        /// the vault was then left out and the exit could not be planned (round 28). Each kind of plan is tried first.
        /// </summary>
        [Fact]
        public async Task AVaultsDust_IsDrawnWhenItLiftsTheVaultsPartOverTheMinimum()
        {
            await Start();
            var b = await CreateVault(H1 + 1);
            var c = await CreateVault(H1 + 2);
            await Deposit(b.Script, 1_000_000);
            await Deposit(c.Script, 1_000_000);
            var b1 = await Lock(b.Uid, 0.00009M);   // dust
            var b2 = await Lock(b.Uid, 0.0002M);
            var c1 = await Lock(c.Uid, 0.001M);
            long t = VBTCBridgeLockState.GetByLockId(b1)!.LockTimestamp;
            foreach (var (id, at) in new[] { (b1, t), (b2, t + 1), (c1, t + 2) })   // b1, b2, c1 in that order
            {
                var rec = VBTCBridgeLockState.GetByLockId(id)!;
                rec.LockTimestamp = at;
                VBTCBridgeLockState.GetCollection().Update(rec);
            }
            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.0012M, null, Tip + 1);
            Assert.NotNull(plan);
            Assert.Equal(0.0012M, plan!.Sum(a => a.UnlockAmount));
            Assert.Contains(plan, a => a.LockId == b1);
        }

        /// <summary>
        /// A vault's part under the exit minimum is lifted by moving the shortfall from another vault that can spare it,
        /// where the plan was given up (round 29).
        /// </summary>
        [Fact]
        public async Task AVaultsPartUnderTheMinimum_IsLiftedFromAnotherVault()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            await Deposit(a.Script, 2_000_000);
            await Deposit(b.Script, 2_000_000);
            var la = await Lock(a.Uid, 0.01M);
            var lb = await Lock(b.Uid, 0.01M);
            var at = VBTCBridgeLockState.GetByLockId(la)!.LockTimestamp;
            var rb = VBTCBridgeLockState.GetByLockId(lb)!;
            rb.LockTimestamp = at + 1; VBTCBridgeLockState.GetCollection().Update(rb);                   // a, then b
            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.0101M, null, Tip + 1)!;
            Assert.NotNull(plan);
            Assert.Equal(0.0101M, plan.Sum(x => x.UnlockAmount));
            Assert.All(plan.GroupBy(x => x.SmartContractUID), g => Assert.True(g.Sum(x => x.UnlockAmount) * 100_000_000M >= BtcWithdrawals.MinExitPartSats));
            var (ok, why) = await Verify(Exit(NewBurn(), BtcDest, plan.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>Sets the locks' queue order (oldest first) as given.</summary>
        private static void InQueueOrder(params string[] lockIds)
        {
            long t = VBTCBridgeLockState.GetByLockId(lockIds[0])!.LockTimestamp;
            for (var i = 0; i < lockIds.Length; i++)
            {
                var rec = VBTCBridgeLockState.GetByLockId(lockIds[i])!;
                rec.LockTimestamp = t + i;
                VBTCBridgeLockState.GetCollection().Update(rec);
            }
        }

        private static long Sats(IEnumerable<PoolUnlockAllocation> plan, string vault) =>
            (long)(plan.Where(a => a.SmartContractUID == vault).Sum(a => a.UnlockAmount) * 100_000_000M);

        /// <summary>
        /// The auditors' case: 20,000 sats left in vault B first in the queue, then locks of 30,000 and 10,000 in vault A,
        /// and an exit of 33,000. Every candidate gave B a part under the minimum, the planner then left out both vaults by
        /// the shares that plan gave them, and returned nothing, although A's two locks pay the exit by themselves. B holds
        /// less than any part altogether, and A can pay it all: the plan is A's.
        /// </summary>
        [Fact]
        public async Task AnExitOneVaultCanPay_IsPlannedOnIt_EvenWhenAVaultTooSmallForAnyPartIsAheadInTheQueue()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            await Deposit(a.Script, 1_000_000);
            await Deposit(b.Script, 1_000_000);
            var b1 = await Lock(b.Uid, 0.0002M);
            var a1 = await Lock(a.Uid, 0.0003M);
            var a2 = await Lock(a.Uid, 0.0001M);
            InQueueOrder(b1, a1, a2);

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.00033M, null, Tip + 1);
            Assert.NotNull(plan);
            Assert.All(plan!, x => Assert.Equal(a.Uid, x.SmartContractUID));
            Assert.Equal(33_000, Sats(plan, a.Uid));
            var (ok, why) = await Verify(Exit(NewBurn(), BtcDest, plan.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>
        /// A vault short of the minimum in a split is lifted from its own next lock, not only from the locks the plan had
        /// already taken from it: 20,000 in vault A first, 100,000 in vault B, then 10,000 more in A, and an exit of
        /// 110,000 that neither vault pays alone. A takes 25,186 of its two locks and B the rest.
        /// </summary>
        [Fact]
        public async Task AVaultsPartUnderTheMinimum_IsLiftedFromItsOwnNextLock()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            await Deposit(a.Script, 1_000_000);
            await Deposit(b.Script, 1_000_000);
            var a1 = await Lock(a.Uid, 0.0002M);
            var b1 = await Lock(b.Uid, 0.001M);
            var a2 = await Lock(a.Uid, 0.0001M);
            InQueueOrder(a1, b1, a2);

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.0011M, null, Tip + 1);
            Assert.NotNull(plan);
            Assert.Equal(110_000, Sats(plan!, a.Uid) + Sats(plan!, b.Uid));
            Assert.True(Sats(plan!, a.Uid) >= BtcWithdrawals.MinExitPartSats);
            Assert.True(Sats(plan!, b.Uid) >= BtcWithdrawals.MinExitPartSats);
            Assert.Contains(plan!, x => x.LockId == a2);
            var (ok, why) = await Verify(Exit(NewBurn(), BtcDest, plan!.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>
        /// Each vault an exit draws on pays its own miner fee out of the holder's Bitcoin. Two earlier locks of 30,000 in
        /// vaults X and Y were drawn for a 60,000 exit although a later lock of vault Z could pay it alone; the plan is Z's.
        /// An unlock back to VFX is planned on one vault as well, leaving its recipient one position.
        /// </summary>
        [Fact]
        public async Task AnExitOrUnlockOneVaultCanPay_IsNotSplitAcrossVaultsAheadOfIt()
        {
            await Start();
            var x = await CreateVault(H1 + 1);
            var y = await CreateVault(H1 + 2);
            var z = await CreateVault(H1 + 3);
            foreach (var v in new[] { x, y, z }) await Deposit(v.Script, 1_000_000);
            var x1 = await Lock(x.Uid, 0.0003M);
            var y1 = await Lock(y.Uid, 0.0003M);
            var z1 = await Lock(z.Uid, 0.0006M);
            InQueueOrder(x1, y1, z1);

            Assert.Equal(z1, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.0006M, null, Tip + 1)!).LockId);
            Assert.Equal(z1, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0006M, Tip + 1)!).LockId);
            Assert.Equal(z1, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0006M, Tip + 1, _holder.Address)!).LockId);
            // Where no vault can pay alone, as few as can: Z and the first of the others, not all three.
            var split = BridgePoolUnlockService.ComputeExitAllocationPlan(0.0009M, null, Tip + 1)!;
            Assert.Equal(new[] { x1, z1 }, split.Select(s => s.LockId).ToArray());
        }

        /// <summary>
        /// A short vault is lifted from as many other vaults as it takes, each kept at its own minimum: three vaults of
        /// 30,000 sats and an exit of 80,000 left the third vault 5,186 short, more than any one vault could spare.
        /// </summary>
        [Fact]
        public async Task AShortVault_IsLiftedFromSeveralVaults_WhenNoOneCanSpareItAll()
        {
            await Start();
            var vaults = new[] { await CreateVault(H1 + 1), await CreateVault(H1 + 2), await CreateVault(H1 + 3) };
            foreach (var v in vaults) await Deposit(v.Script, 1_000_000);
            var locks = new List<string>();
            foreach (var v in vaults) locks.Add(await Lock(v.Uid, 0.0003M));
            InQueueOrder(locks.ToArray());

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.0008M, null, Tip + 1);
            Assert.NotNull(plan);
            Assert.Equal(80_000, vaults.Sum(v => Sats(plan!, v.Uid)));
            Assert.All(vaults, v => Assert.True(Sats(plan!, v.Uid) >= BtcWithdrawals.MinExitPartSats));
            var (ok, why) = await Verify(Exit(NewBurn(), BtcDest, plan!.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>
        /// Where no vault pays alone, the plan draws on as few vaults as can: 30,000 in X and Y first in the queue, 50,000
        /// in Z and W later, and an exit of 95,000 is paid by Z and W (two miner fees), not X, Y and Z (three).
        /// </summary>
        [Fact]
        public async Task AnExitNoVaultPaysAlone_DrawsOnAsFewVaultsAsCanPay()
        {
            await Start();
            var x = await CreateVault(H1 + 1);
            var y = await CreateVault(H1 + 2);
            var z = await CreateVault(H1 + 3);
            var w = await CreateVault(H1 + 4);
            foreach (var v in new[] { x, y, z, w }) await Deposit(v.Script, 1_000_000);
            var x1 = await Lock(x.Uid, 0.0003M);
            var y1 = await Lock(y.Uid, 0.0003M);
            var z1 = await Lock(z.Uid, 0.0005M);
            var w1 = await Lock(w.Uid, 0.0005M);
            InQueueOrder(x1, y1, z1, w1);

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.00095M, null, Tip + 1)!;
            Assert.Equal(new[] { w.Uid, z.Uid }.OrderBy(u => u, StringComparer.Ordinal), plan.Select(a => a.SmartContractUID).Distinct().OrderBy(u => u, StringComparer.Ordinal));
            Assert.Equal(95_000, Sats(plan, z.Uid) + Sats(plan, w.Uid));
            var (ok, why) = await Verify(Exit(NewBurn(), BtcDest, plan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>A plan is measured as it is carried (escapes included) and one over the room is not offered (round 29).</summary>
        [Fact]
        public async Task APlanTooLargeToCarry_IsNotOffered()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 5_000_000);
            var small = VBTCBridgeLockState.GetByLockId(await Lock(vault.Uid, 0.0001M))!;
            for (var i = 0; i < 90; i++)
            {
                small.LockId = new string('"', 60) + i.ToString("D3");                                   // an id that escapes to four bytes a character
                VBTCBridgeLockState.GetCollection().Insert(small);
            }
            var big = await Lock(vault.Uid, 0.03M);
            var bigRecord = VBTCBridgeLockState.GetByLockId(big)!;
            bigRecord.LockTimestamp = small.LockTimestamp + 1_000;
            VBTCBridgeLockState.GetCollection().Update(bigRecord);
            var plan = BridgePoolUnlockService.ComputeAllocationPlan(0.02M);
            Assert.NotNull(plan);
            Assert.True(BridgePoolUnlockService.PlanBytes(plan!) <= BridgePoolUnlockService.MaxPlanBytes);
        }

        /// <summary>More locks at the front than one plan names: the largest are taken, and the burn is paid (round 28).</summary>
        [Fact]
        public async Task MoreSmallLocksAtTheFrontThanOnePlanNames_TheLargestArePlanned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 5_000_000);
            var small = VBTCBridgeLockState.GetByLockId(await Lock(vault.Uid, 0.0001M))!;   // just above the dust line
            for (var i = 0; i < BridgePoolUnlockService.MaxPlanAllocations; i++)
            {
                small.LockId = Guid.NewGuid().ToString("N");
                VBTCBridgeLockState.GetCollection().Insert(small);                               // as many again at the front
            }
            var big = await Lock(vault.Uid, 0.03M);
            var bigRecord = VBTCBridgeLockState.GetByLockId(big)!;
            bigRecord.LockTimestamp = small.LockTimestamp + 1_000;                              // behind every small lock
            VBTCBridgeLockState.GetCollection().Update(bigRecord);
            var plan = BridgePoolUnlockService.ComputeAllocationPlan(0.02M);
            Assert.NotNull(plan);                                                  // paid (the cap returned no plan)
            Assert.Equal(0.02M, plan!.Sum(a => a.UnlockAmount));
            Assert.True(BridgePoolUnlockService.PlanBytes(plan) <= BridgePoolUnlockService.MaxPlanBytes);
            Assert.Contains(plan, a => a.LockId == big);
        }

        /// <summary>
        /// C-025 (new problem from the round-27 cap): a plan stopped at 100 locks, so a burn that needed more of them, while
        /// they fit in one transaction, got no plan and was never paid. A plan is now bounded by the bytes it takes in the
        /// transaction, the only limit consensus has: 120 locks that fit are planned.
        /// </summary>
        [Fact]
        public async Task ABurnNeedingMoreThanAHundredLocksThatFit_IsPlanned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 5_000_000);
            var lockRec = VBTCBridgeLockState.GetByLockId(await Lock(vault.Uid, 0.0002M))!;
            for (var i = 1; i < 120; i++)
            {
                lockRec.LockId = Guid.NewGuid().ToString("N");
                VBTCBridgeLockState.GetCollection().Insert(lockRec);
            }
            var plan = BridgePoolUnlockService.ComputeAllocationPlan(0.024M);   // every one of the 120
            Assert.NotNull(plan);
            Assert.Equal(120, plan!.Count);
            Assert.True(plan.Count > BridgePoolUnlockService.MaxPlanAllocations);
            Assert.True(BridgePoolUnlockService.PlanBytes(plan) <= BridgePoolUnlockService.MaxPlanBytes);
        }

        /// <summary>
        /// Locks made before amounts were held to 8 places (VX-01) can hold a fraction of a satoshi; the plan drew it, and
        /// consensus, which takes whole satoshis from the path-audit rules (round 15), refused every plan that reached it
        /// (fifth review, round 16). A lock is drawn down to its last whole satoshi.
        /// </summary>
        [Fact]
        public async Task ALockWithAFractionOfASatoshi_IsPlannedInWholeSatoshis()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var odd = await Lock(vault.Uid, 0.002M);
            var next = await Lock(vault.Uid, 0.005M);
            var record = VBTCBridgeLockState.GetByLockId(odd)!;
            record.Amount = 0.002000005M; // as an older lock could be
            VBTCBridgeLockState.GetCollection().Update(record);

            // An amount that needs both locks, whichever the queue takes first.
            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.006M, null, Tip + 1)!;
            Assert.Contains(plan, a => a.LockId == odd);
            Assert.Equal(0.006M, plan.Sum(a => a.UnlockAmount));
            Assert.All(plan, a => Assert.Equal(Math.Round(a.UnlockAmount, 8), a.UnlockAmount));
            var (ok, why) = await Verify(Exit(NewBurn(), BtcDest, plan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
        }

        [Fact]
        public async Task TheCastersPlan_UsesOlderVaultsFirst_ThenWatchedOnes_AndOnlyWatchedOnesOnceOldVaultsAreFrozen()
        {
            const long h2 = H1 + 300;
            var older = await CreateVault(H1 - 50);
            await Start();
            var watched = await CreateVault(H1 + 1);
            await Deposit(watched.Script, 1_000_000);
            var watchedLock = await Lock(watched.Uid, 0.003M);
            var olderLock = await Lock(older.Uid, 0.002M);
            Globals.BitcoinAttestationHeight = h2;                // restored by the base class

            // Before the enforcement height: older vaults pay while they can, so that they empty.
            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.001M, null, h2 - 1)!;
            Assert.Equal(olderLock, Assert.Single(plan).LockId);
            // More than the older vaults hold: watched vaults pay all of it. The two are never combined.
            plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.0025M, null, h2 - 1)!;
            Assert.Equal(watchedLock, Assert.Single(plan).LockId);
            Assert.Equal(0.0025M, plan[0].UnlockAmount);
            Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.004M, null, h2 - 1));
            // A part no Bitcoin transaction could pay is not planned.
            Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.00002M, new HashSet<string> { older.Uid }, h2 - 1));

            // From the enforcement height: watched vaults only, and consensus refuses an exit on a frozen one.
            plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.001M, null, h2)!;
            Assert.Equal(watchedLock, Assert.Single(plan).LockId);
            var onFrozen = Exit(NewBurn(), BtcDest, (olderLock, older.Uid, 0.001M));
            Assert.True((await Verify(onFrozen, h2 - 1)).Ok);
            await RefusedInBlock(onFrozen, "has been frozen since block " + h2, h2);

            // An unlock back to VFX is planned and judged the same way: it would hand out vBTC on a frozen vault.
            // (Both locks, in whichever order the pool holds them: they were mined in the same second.)
            Assert.Equal(new[] { watchedLock, olderLock }.OrderBy(l => l, StringComparer.Ordinal),
                BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.005M, h2 - 1)!.Select(a => a.LockId).OrderBy(l => l, StringComparer.Ordinal));
            Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.004M, h2));
            Assert.Equal(watchedLock, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.003M, h2)!).LockId);
            VfxTx Unlock(params (string LockId, string Vault, decimal Amount)[] allocations) => SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
            {
                Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                TotalAmount = allocations.Sum(a => a.Amount), TotalAmountSats = (long)(allocations.Sum(a => a.Amount) * 100_000_000M),
                Allocations = allocations.Select(a => new PoolUnlockAllocation { LockId = a.LockId, SmartContractUID = a.Vault, UnlockAmount = a.Amount }).ToList(),
            }, free: true);
            Assert.Null(BtcLegacyFreeze.Refusal(Unlock((olderLock, older.Uid, 0.001M)), h2 - 1));
            Assert.Contains("has been frozen since block " + h2, BtcLegacyFreeze.Refusal(Unlock((olderLock, older.Uid, 0.001M)), h2));
            Assert.Contains("has been frozen since block " + h2, BtcLegacyFreeze.Refusal(Unlock((watchedLock, watched.Uid, 0.001M), (olderLock, watched.Uid, 0.001M)), h2));
            Assert.Null(BtcLegacyFreeze.Refusal(Unlock((watchedLock, watched.Uid, 0.001M)), h2));
        }

        /// <summary>
        /// An unlock from the pool pays what a burner burned on Base to the address the burn names: a one-satoshi burn to
        /// each of 100,000 new addresses filled a watched vault's holder limit as one-satoshi transfers did. From the
        /// minimum-position height an unlock's share of a watched vault leaves its destination nothing or at least the
        /// vault's smallest position, in validation and in the casters' plan alike; a burn too small for that is not paid
        /// from a watched vault. The owner, and a holder who already has enough, take any share.
        /// </summary>
        [Fact]
        public async Task APoolUnlock_GivesANewHolderAtLeastTheSmallestPosition()
        {
            var gate = Globals.VaultMinimumPositionHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.003M);
                var fresh = NewKey();
                VfxTx Unlock(V to, decimal amount) => SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = to.Address,
                    TotalAmount = amount, TotalAmountSats = (long)(amount * 100_000_000M),
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = amount } },
                }, free: true);

                // Before the height a satoshi is unlocked to a new address as before.
                Globals.VaultMinimumPositionHeight = long.MaxValue;
                Assert.True((await Verify(Unlock(fresh, 0.00000001M), Tip + 1)).Ok);
                Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00000001M, Tip + 1, fresh.Address));

                Globals.VaultMinimumPositionHeight = H1;
                await RefusedInBlock(Unlock(fresh, 0.00005M), "less than the 0.0001 vBTC a holder keeps");
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00005M, Tip + 1, fresh.Address));
                // At least the minimum: paid, and planned.
                Assert.True((await Verify(Unlock(fresh, 0.0002M), Tip + 1)).Ok);
                Assert.Equal(lockId, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0002M, Tip + 1, fresh.Address)!).LockId);
                // The vault's owner takes any share; so does a holder that already keeps the minimum.
                Assert.True((await Verify(Unlock(Minter, 0.00005M), Tip + 1)).Ok);
                await Mine(Transfer(vault.Uid, 0.0002M));
                Assert.True((await Verify(Unlock(_holder, 0.00005M), Tip + 1)).Ok);
                Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00005M, Tip + 1, _holder.Address));
            }
            finally { Globals.VaultMinimumPositionHeight = gate; }
        }

        /// <summary>
        /// A burn two vaults can pay between them is planned as a split that gives the new holder the minimum on each,
        /// not given up: the first plan took one vault's whole lock and too little of the next, and leaving the second
        /// out left a vault that could not pay it alone.
        /// </summary>
        [Fact]
        public async Task APoolUnlockTwoVaultsCanPay_IsSplitSoEachShareKeepsTheMinimum()
        {
            var gate = Globals.VaultMinimumPositionHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                var first = await CreateVault(H1 + 1);
                await Deposit(first.Script, 1_000_000);
                var second = await CreateVault(H1 + 1);
                await Deposit(second.Script, 1_000_000);
                await Lock(first.Uid, 0.00015M);
                await Lock(second.Uid, 0.00015M);
                var fresh = NewKey();

                var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0002M, Tip + 1, fresh.Address);
                Assert.NotNull(plan);
                Assert.Equal(0.0002M, plan!.Sum(a => a.UnlockAmount));
                Assert.All(plan.GroupBy(a => a.SmartContractUID), g => Assert.True(g.Sum(a => a.UnlockAmount) >= BtcVaultLedger.MinPositionBtc, $"{g.Key}: {g.Sum(a => a.UnlockAmount)}"));
                var unlock = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = fresh.Address,
                    TotalAmount = 0.0002M, TotalAmountSats = 20_000L, Allocations = plan,
                }, free: true);
                var (ok, why) = await Verify(unlock, Tip + 1);
                Assert.True(ok, why);
                // More than the two hold, or a burn no split can give the minimum, is not planned.
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00031M, Tip + 1, fresh.Address));
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00005M, Tip + 1, fresh.Address));
            }
            finally { Globals.VaultMinimumPositionHeight = gate; }
        }

        /// <summary>
        /// An unlock's minimum share differs by vault: none where the recipient already keeps a position, a whole position
        /// elsewhere. Queue C 6,000 and D 6,000 (the recipient holds on both), then A 15,000 and B 14,000, and an unlock of
        /// 18,000: A and B, the two largest, cannot both reach 10,000, and the queue gave C 2,000, D 6,000 and A 10,000,
        /// three positions. A and C pay it as two.
        /// </summary>
        [Fact]
        public async Task APoolUnlock_IsPlannedOnAnotherPair_WhenTheTwoLargestVaultsCannotBothReachTheirMinimum()
        {
            var gate = Globals.VaultMinimumPositionHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                var c = await CreateVault(H1 + 1);
                var d = await CreateVault(H1 + 2);
                var a = await CreateVault(H1 + 3);
                var b = await CreateVault(H1 + 4);
                foreach (var v in new[] { c, d, a, b }) await Deposit(v.Script, 1_000_000);
                await Mine(Transfer(c.Uid, 0.0002M));                                          // the recipient keeps a position on C and D
                await Mine(Transfer(d.Uid, 0.0002M));
                var c1 = await Lock(c.Uid, 0.00006M);
                var d1 = await Lock(d.Uid, 0.00006M);
                var a1 = await Lock(a.Uid, 0.00015M);
                var b1 = await Lock(b.Uid, 0.00014M);
                InQueueOrder(c1, d1, a1, b1);

                var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00018M, Tip + 1, _holder.Address);
                Assert.NotNull(plan);
                Assert.Equal(18_000, new[] { a, b, c, d }.Sum(v => Sats(plan!, v.Uid)));
                Assert.Equal(2, plan!.Select(x => x.SmartContractUID).Distinct().Count());
                var unlock = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                    TotalAmount = 0.00018M, TotalAmountSats = 18_000L, Allocations = plan,
                }, free: true);
                var (ok, why) = await Verify(unlock, Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.VaultMinimumPositionHeight = gate; }
        }

        // ── Signing ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// #171: a coin pinned to a withdrawal and frozen by a spend too large to carry leaves the withdrawal pinned: not
        /// voided, nothing refunded. The freeze is the signers' word; if it was false the pinned transaction can still
        /// confirm, and a refund then would pay the requester twice. When it does confirm, the withdrawal is paid.
        /// </summary>
        [Fact]
        public async Task APinnedCoinFrozenBySpendOnly_KeepsItsWithdrawalPinned_AndRefundsNothing_UntilItsTransactionConfirms()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = await Deposit(vault.Script, 1_000_000);
            var withdrawal = await Mine(Request(vault.Uid, 0.001M));
            var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(withdrawal.Hash, vault.Uid))!;
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);
            Assert.Equal(1_000_000, BtcAttestStore.Total(vault.Uid).PinnedSats);

            var other = Elsewhere();
            await Report(_btc.Mine(Pay(new[] { new OutPoint(deposit.GetHash(), 0) }, Enumerable.Range(0, 3_300).Select(_ => (other, 1_000L)).ToArray())));
            Assert.Equal(VaultCoinStatus.Frozen, BtcAttestStore.Coin(Outpoint(deposit, 0))!.Status);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).PinnedSats);                    // no longer backing
            row = BtcAttestStore.Withdrawal(row.Ref)!;
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);                           // not voided
            Assert.False(Assert.Single(row.Pins).Dead);
            Assert.False(VBTCWithdrawalRequest.GetByTransactionHash(withdrawal.Hash, vault.Uid)!.IsCompleted); // not refunded

            await SignAndConfirm(row.Pins[0]);                                               // the claim was false: it confirms
            row = BtcAttestStore.Withdrawal(row.Ref)!;
            Assert.Equal(VaultWithdrawalState.Settled, row.State);
            Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Coin(Outpoint(deposit, 0))!.Status);
        }

        /// <summary>
        /// #274 (C-162): a peer's backup store took any number of backups from one registered validator, one per made-up
        /// contract id, and backups for a contract from an owner outside its snapshot. Ids that name no contract are kept
        /// to the owner's newest sixteen, and an owner outside the contract's snapshot is refused.
        /// </summary>
        [Fact]
        public async Task APeersBackupStore_KeepsAnOwnersNewestUnboundBackups_AndRefusesAnOwnerOutsideTheSnapshot()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers.Take(3));
            var priorSynced = Globals.IsChainSynced;
            var priorValidator = Globals.ValidatorAddress;
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[0].Address;                                  // this node holds a share
            VBTCValidatorRegistry.InvalidateCache();
            try
            {
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(
                    Microsoft.AspNetCore.Hosting.WebHostBuilderExtensions.UseStartup<FrostStartup>(new Microsoft.AspNetCore.Hosting.WebHostBuilder()));
                var client = server.CreateClient();
                async Task<System.Net.HttpStatusCode> Store(V owner, string uid)
                {
                    var ts = TimeUtil.GetTime();
                    var blob = "blob-" + uid;
                    var hash = new string('a', 64); // a SHA-256 in hex, as an owner's node writes it
                    var message = FrostKeyBackupService.BuildStoreSignMessage(owner.Address, uid, ts, 1, "", hash, blob);
                    var body = JsonConvert.SerializeObject(new
                    {
                        OwnerAddress = owner.Address, SmartContractUID = uid, EncryptedBlob = blob, PlaintextHash = hash, Version = 1, Timestamp = ts,
                        GroupPublicKey = "", Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, owner.Key, owner.Pub),
                    });
                    return (await client.PostAsync("/frost/backup/store", new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"))).StatusCode;
                }

                var owner = Signers[1];
                // Made-up ids are kept up to a bound: past it the newcomer is refused, and what is held stays.
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                    Assert.Equal(System.Net.HttpStatusCode.OK, await Store(owner, $"made-up-{i}"));
                for (var i = FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + 5; i++)
                    Assert.Equal((System.Net.HttpStatusCode)429, await Store(owner, $"made-up-{i}"));
                var kept = FrostPeerKeyBackup.GetBackupsForOwner(owner.Address);
                Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace, kept.Count(b => b.Unbound));
                Assert.Contains(kept, b => b.SmartContractUID == "made-up-0");
                Assert.DoesNotContain(kept, b => b.SmartContractUID == $"made-up-{FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + 4}");

                Assert.Equal(System.Net.HttpStatusCode.OK, await Store(owner, vault.Uid));      // a contract it holds a share of
                Assert.False(Assert.Single(FrostPeerKeyBackup.GetBackupsForOwner(owner.Address), b => b.SmartContractUID == vault.Uid).Unbound);
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, await Store(Signers[3], vault.Uid)); // registered, but outside the snapshot
            }
            finally
            {
                Globals.IsChainSynced = priorSynced;
                Globals.ValidatorAddress = priorValidator;
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// #274 (C-184): an exit's signing was led by any caster this node had heard of (its own list, which keeps casters
        /// that have left the committee), not by the committee in the signed membership record. Such a caster could pin or
        /// withhold the exit. Only a committee caster (or a signer of the vault) leads it now.
        /// </summary>
        [Fact]
        public async Task AnExitsSigning_IsLedByACommitteeCaster_NotByACasterThisNodeMerelyKnows()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var pinned = BtcTx.Parse(Assert.Single(Part(burn, vault.Uid).Pins).TxHex, Network.Main);
            var reference = BtcWithdrawals.ExitSigningReference(burn, vault.Uid);

            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, pinned, Caster.Address));
            Assert.True(ok, why);                                                          // in the committee

            var departed = new CasterInfo { Address = Unfunded.Address, PeerIP = "10.0.0.77" };
            lock (Globals.KnownCastersLock) Globals.KnownCasters.Add(departed);
            try
            {
                (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, pinned, Unfunded.Address));
                Assert.False(ok, "a caster outside the committee led an exit's signing");
                Assert.Contains("led by a committee caster", why);
            }
            finally
            {
                lock (Globals.KnownCastersLock) Globals.KnownCasters.Remove(departed);
            }
        }

        [Fact]
        public async Task TheVaultsSigners_SignThePinnedExitTransaction_AndNoOther_WithoutACaster()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var part = Part(burn, vault.Uid);
            var pin = Assert.Single(part.Pins);
            var pinned = BtcTx.Parse(pin.TxHex, Network.Main);
            var reference = BtcWithdrawals.ExitSigningReference(burn, vault.Uid);

            // Any signer of the vault may lead: the transaction is the same whoever does. Somebody who is neither a
            // signer of the vault nor a caster may not.
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, pinned, Signers[2].Address));
            Assert.True(ok, why);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, pinned, Unfunded.Address));
            Assert.False(ok);
            Assert.Contains("led by a committee caster", why);

            // A caster leading a transaction of its own making: right destination, within the vault's share, change to
            // the vault. Every earlier rule passes it. It is not the pinned one.
            var another = BtcTx.Parse(pin.TxHex, Network.Main);
            another.Outputs[0].Value -= Money.Satoshis(20_000);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, another, Caster.Address));
            Assert.False(ok, "a signer would have signed an exit transaction that is not the pinned one");
            Assert.Contains("Only the Bitcoin transaction fixed in state", why);

            // The signer loop takes the exit's part as it takes a withdrawal.
            var led = new List<(VaultWithdrawalRow Row, VaultPin Pin)>();
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { led.Add((row, p)); return Task.FromResult((true, p.Txid)); };
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            var txids = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, pin.PinnedAtVfxHeight + 4 * BtcWithdrawalSigner.TurnBlocks);
            Assert.Equal(new[] { pin.Txid }, txids);
            var (ledRow, ledPin) = Assert.Single(led);
            Assert.True(ledRow.IsBridgeExit);
            Assert.Equal(burn, ledRow.ExitBurnHash);
            Assert.Equal(pin.Txid, ledPin.Txid);

            // Once Bitcoin shows it, nothing more is signed for this exit.
            await SignAndConfirm(pin);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, pinned, Signers[2].Address));
            Assert.False(ok);
            Assert.Contains("already completed", why);
        }

        /// <summary>
        /// An exit has no requester on this chain who could raise its Bitcoin fee, and a pinned part cannot be given
        /// up. A part fixed at 10 sat/vB while Bitcoin asks for more would hold its vault's coins and its locks for as
        /// long as that lasted. So the chain raises the fee itself, by rule: after 2,160 blocks unconfirmed, a
        /// replacement at twice the rate on the same coins, the fee out of the amount paid.
        /// </summary>
        [Fact]
        public async Task AnExitPartThatDoesNotConfirm_HasItsFeeRaisedByRule_NobodySendsAnything()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var first = Assert.Single(Part(burn, vault.Uid).Pins);
            Assert.Equal(10, first.FeeRate);
            Assert.Equal(400_000 - 1_540, first.DestinationSats);

            // Not before 2,160 blocks, and then at the next block the rule looks (every thirtieth).
            long Looks(long from) => from % BtcAttestRules.TakeRetryBlocks == 0 ? from : from + BtcAttestRules.TakeRetryBlocks - from % BtcAttestRules.TakeRetryBlocks;
            var due = Looks(first.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks);
            await AdvanceTo(due - BtcAttestRules.TakeRetryBlocks);
            Assert.Single(Part(burn, vault.Uid).Pins);
            await AdvanceTo(due);
            var part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            Assert.Equal(2, part.Pins.Count);
            Assert.True(part.Pins[0].Superseded);
            var second = part.Pins[1];
            Assert.Equal(20, second.FeeRate);
            Assert.Equal(154 * 20, second.FeeSats);
            Assert.Equal(400_000 - 154 * 20, second.DestinationSats);   // the larger fee comes out of what the exit pays
            Assert.Equal(first.ChangeSats, second.ChangeSats);           // the vault gets back exactly what it would have
            Assert.Equal(first.Inputs, second.Inputs);
            Assert.Equal(due, second.PinnedAtVfxHeight);

            // The signers sign the replacement (and the first, should a miner take that one), and nothing else.
            var replacement = BtcTx.Parse(second.TxHex, Network.Main);
            var reference = BtcWithdrawals.ExitSigningReference(burn, vault.Uid);
            var (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, replacement, Signers[2].Address));
            Assert.True(signs, why);
            Assert.True(FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, BtcTx.Parse(first.TxHex, Network.Main), Signers[2].Address)).Item1);

            // Still nothing: twice again, 2,160 blocks later.
            var again = Looks(second.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks);
            await AdvanceTo(again);
            Assert.Equal(40, Part(burn, vault.Uid).Pins[2].FeeRate);

            // Bitcoin takes the second one. The exit is complete, and the owner is added back the amount, whatever the fee was.
            await SignAndConfirm(second);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault.Uid).State);
            Assert.Equal(second.Txid, Part(burn, vault.Uid).SettledTxid);
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
            Assert.Equal(400_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            Assert.Equal(600_000, BtcAttestStore.Total(vault.Uid).HeldSats);

            // The smallest part an exit may have bears four doublings (10 to 160 sat/vB), and then keeps what it has:
            // a fifth would leave nothing to pay.
            Assert.Equal(25_186, BtcWithdrawals.MinExitPartSats);
            var smallLock = await Lock(vault.Uid, 0.00025186M);
            var smallBurn = NewBurn();
            await Mine(Exit(smallBurn, BtcDest, (smallLock, vault.Uid, 0.00025186M)));
            for (var doubling = 1; doubling <= BtcWithdrawals.ExitPartBearsDoublings; doubling++)
            {
                var newest = Part(smallBurn, vault.Uid).Pins[^1];
                await AdvanceTo(Looks(newest.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
                Assert.Equal(doubling + 1, Part(smallBurn, vault.Uid).Pins.Count);
            }
            var last = Part(smallBurn, vault.Uid).Pins[^1];
            Assert.Equal(160, last.FeeRate);
            Assert.Equal(546, last.DestinationSats);                                         // the fee at 160 sat/vB and an output above dust
            await AdvanceTo(Looks(last.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            Assert.Equal(BtcWithdrawals.ExitPartBearsDoublings + 1, Part(smallBurn, vault.Uid).Pins.Count);
        }

        // ── An exit part whose fee can be raised no further (ExitPartTakeoverHeight) ─────────────────────────────

        private static long Looks(long from) => from % BtcAttestRules.TakeRetryBlocks == 0 ? from : from + BtcAttestRules.TakeRetryBlocks - from % BtcAttestRules.TakeRetryBlocks;

        /// <summary>
        /// The smallest exit part on a one-coin vault, raised by rule four times to 160 sat/vB (the most it bears); a
        /// withdrawal at 200 sat/vB made after the third raise. Returns the vault, its coin, the exit's burn and lock, and the request.
        /// </summary>
        private async Task<((string Uid, string Address, NBitcoin.Script Script) Vault, BtcTx Deposit, string Burn, string LockId, VfxTx Request)> AnExitPartRaisedToTheEnd_AndAWithdrawalWaiting()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var deposit = await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.00025186M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.00025186M)));
            for (var doubling = 1; doubling < BtcWithdrawals.ExitPartBearsDoublings; doubling++)
                await AdvanceTo(Looks(Part(burn, vault.Uid).Pins[^1].PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            Assert.Equal(80, Part(burn, vault.Uid).Pins[^1].FeeRate);

            // The vault's one coin is the exit's: a withdrawal paying more waits.
            var request = await Mine(Request(vault.Uid, 0.001M, feeRate: 200));
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(request, vault.Uid).State);

            // At the next raise the part can still be raised: it is raised, not taken. From the height the withdrawal is
            // kept past its 360 blocks for the part it waits on; below it, it expired long before.
            await AdvanceTo(Looks(Part(burn, vault.Uid).Pins[^1].PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            Assert.Equal(160, Part(burn, vault.Uid).Pins[^1].FeeRate);
            Assert.Equal(Tip >= Globals.ExitPartTakeoverHeight ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Expired, WithdrawalRow(request, vault.Uid).State);
            return (vault, deposit, burn, lockId, request);
        }

        /// <summary>
        /// Below ExitPartTakeoverHeight an exit part was never taken. One fixed at a fee Bitcoin will not take, and raised
        /// by rule as far as it can be, held its coin (here the vault's only coin) for good: no withdrawal could be paid.
        /// From the height, once its newest transaction has been unconfirmed for StuckPinBlocks and it can be raised no
        /// further, a withdrawal paying a higher rate is fixed on its coin, and the withdrawal waiting for it is kept alive
        /// until then. Bitcoin confirms the withdrawal: it is paid and the part is void. The part waits until that spend is
        /// buried, then is fixed again on the vault's change (the lock's Bitcoin is still in the vault) and paid once.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitPartThatCanBeRaisedNoFurther_IsTaken_AndFixedAgainOnceTheTakerIsBuried()
        {
            Globals.ExitPartTakeoverHeight = 1;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            var (vault, deposit, burn, lockId, request) = await AnExitPartRaisedToTheEnd_AndAWithdrawalWaiting();
            var last = Part(burn, vault.Uid).Pins[^1];

            await AdvanceTo(Looks(last.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks) - BtcAttestRules.TakeRetryBlocks);
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(request, vault.Uid).State);      // not yet: still moving
            await AdvanceTo(Looks(last.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            var taker = WithdrawalRow(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, taker.State);
            Assert.Equal(new[] { Outpoint(deposit, 0) }, taker.Pins[0].Inputs);
            Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault.Uid).State);                    // both hold the coin
            Assert.Equal(BtcWithdrawals.ExitPartBearsDoublings + 1, Part(burn, vault.Uid).Pins.Count); // and no raise after the last

            var takerTx = await SignAndConfirm(taker.Pins[0]);
            Assert.Equal(VaultWithdrawalState.Settled, WithdrawalRow(request, vault.Uid).State);
            var part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Waiting, part.State);                                    // void, waiting for the burial
            Assert.True(part.Pins.All(p => p.Dead));
            Assert.False(Record(burn).IsComplete);
            Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(lockId)!.RemainingAmount);                // still drawn by the exit

            var spare = await CreateVault(Tip + 1);
            await Deposit(spare.Script, 10_000);                                                       // Bitcoin moves past the burial
            await AdvanceTo(Looks(Tip + 1));
            part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            var fresh = part.Pins[^1];
            Assert.Equal(new[] { Outpoint(takerTx, 1) }, fresh.Inputs);                                // the withdrawal's change
            await SignAndConfirm(fresh);
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
            Assert.Equal(25_186, BtcAttestStore.Total(vault.Uid).SettledExitSats);                     // once
            Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(lockId)!.RemainingAmount);
        }

        /// <summary>
        /// From the height a part voided by a spend while nothing else of its exit is paying no longer fails its exit at
        /// once: its transaction was signed, and the exit made again elsewhere could be paid twice should a reorganisation
        /// drop the spend. With no coin to be fixed again on, the exit fails once the spend is buried, its lock restored once.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AVoidedPartsExitFails_OnlyOnceTheVoidingSpendIsBuried()
        {
            Globals.ExitPartTakeoverHeight = 1;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));

            await Report(_btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 999_000))));
            var part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Waiting, part.State);
            Assert.False(Record(burn).IsComplete);
            Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(lockId)!.RemainingAmount);
            await AdvanceTo(part.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + BtcAttestRules.TakeRetryBlocks);
            Assert.False(Record(burn).IsComplete);                                                     // past its window, not its burial
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State);

            var spare = await CreateVault(Tip + 1);
            await Deposit(spare.Script, 10_000);                                                       // Bitcoin moves past the burial
            await AdvanceTo(Tip + 1);
            Assert.Equal(VaultWithdrawalState.Void, Part(burn, vault.Uid).State);
            Assert.True(Record(burn).IsFailedRecord);
            Assert.Equal(0.004M, VBTCBridgeLockState.GetByLockId(lockId)!.RemainingAmount);           // restored once
            await AdvanceTo(Tip + 2 * BtcAttestRules.TakeRetryBlocks);
            Assert.Equal(0.004M, VBTCBridgeLockState.GetByLockId(lockId)!.RemainingAmount);
            Assert.True(BtcWithdrawals.PausedByVoidedExit(vault.Uid, Tip + 1));
        }

        /// <summary>And a rewind during that wait makes its earlier transaction its payment again: nothing failed, paid once.</summary>
        [Fact]
        public async Task FromTheHeight_AVoidedPartWhoseSpendIsRewoundBeforeTheBurial_IsPaidByItsEarlierTransaction()
        {
            Globals.ExitPartTakeoverHeight = 1;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 5;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var first = Part(burn, vault.Uid).Pins[0];

            var at = _btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 999_000)));
            await Report(at);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State);

            await Reorganise(at - 1);
            var part = Part(burn, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            Assert.Equal(first.Txid, part.Pins.Single(p => !p.Dead).Txid);
            await SignAndConfirm(part.Pins.Single(p => !p.Dead));
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
            Assert.Equal(400_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
        }

        /// <summary>The mirror: the exit's last transaction confirms after all; the exit is paid and the taker refunded in full.</summary>
        [Fact]
        public async Task FromTheHeight_ATakenExitPartConfirmingAfterAll_IsPaid_AndTheTakerIsRefundedInFull()
        {
            Globals.ExitPartTakeoverHeight = 1;
            var (vault, _, burn, _, request) = await AnExitPartRaisedToTheEnd_AndAWithdrawalWaiting();
            var last = Part(burn, vault.Uid).Pins[^1];
            await AdvanceTo(Looks(last.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(request, vault.Uid).State);
            var before = await Spendable(vault.Uid, Minter);

            await SignAndConfirm(last);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault.Uid).State);
            Assert.True(Record(burn).IsComplete);
            Assert.False(Record(burn).IsFailedRecord);
            Assert.Equal(25_186, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            Assert.Equal(VaultWithdrawalState.Void, WithdrawalRow(request, vault.Uid).State);
            Assert.Equal(VBTCWithdrawalStatus.Cancelled, VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid)!.Status);
            Assert.Equal(before + 0.001M, await Spendable(vault.Uid, Minter));                         // the whole amount back
        }

        /// <summary>Below the height the same part keeps its coin and the withdrawal is never fixed on it; from the height it is.</summary>
        [Fact]
        public async Task BelowTheHeight_AnExitPartIsNeverTaken_FromItTheWaitingWithdrawalTakesIt()
        {
            Globals.ExitPartTakeoverHeight = long.MaxValue;
            var (vault, deposit, burn, _, _) = await AnExitPartRaisedToTheEnd_AndAWithdrawalWaiting();
            var last = Part(burn, vault.Uid).Pins[^1];
            await AdvanceTo(Looks(last.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
            var late = await Mine(Request(vault.Uid, 0.001M, feeRate: 200));
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(late, vault.Uid).State);
            await AdvanceTo(Tip + BtcAttestRules.TakeRetryBlocks);
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(late, vault.Uid).State);

            Globals.ExitPartTakeoverHeight = Tip + 1;
            await AdvanceTo(Looks(Tip + 1));
            var taker = WithdrawalRow(late, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, taker.State);
            Assert.Equal(new[] { Outpoint(deposit, 0) }, taker.Pins[0].Inputs);
        }
    }
}
