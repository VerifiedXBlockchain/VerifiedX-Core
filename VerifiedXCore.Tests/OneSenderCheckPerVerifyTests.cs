using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// VerifyTX asks for a transaction's hash and signature checks at several places, each before the work it guards. One
    /// run verifies the sender's signature once: a transfer, a bridge exit (which asks once more before its locks are
    /// read) and a contract creation (once more before its body is run) each cost one verification, in a block and at
    /// admission. What is refused, and with which reason, is unchanged: a transaction its sender did not sign, one whose
    /// content is not what its hash covers and one with no signature are refused as before, and the signed ones accepted.
    /// </summary>
    [Collection("DbContextSequential")]
    public class OneSenderCheckPerVerifyTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private const string NotSigned = "Signature Failed to verify.";
        private const string NoSignature = "Signature cannot be null.";
        private const string HashDiffers = "This transactions hash is not equal to the original hash.";
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorGuard = Globals.BridgeIntraBlockGuardHeight;

        /// <summary>The caster that sends the exits.</summary>
        private V Caster => Signers[0];

        public OneSenderCheckPerVerifyTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.BootstrapCasterAddresses.Add(Caster.Address);
        }

        public override void Dispose()
        {
            Globals.BootstrapCasterAddresses.Remove(Caster.Address);
            Globals.BridgeIntraBlockGuardHeight = _priorGuard;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object? data, decimal amount = 0.0M, bool free = false)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = amount, Fee = 0.0M, Nonce = 0,
                TransactionType = type, Data = data == null ? null : JsonConvert.SerializeObject(data),
            };
            if (!free) tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private async Task Deposit(NBitcoin.Script vault, long sats)
        {
            var bitcoinHeight = _btc.Mine(Pay(vault, sats));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1)));
            var tx = Signed(report);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        // ── The three kinds ─────────────────────────────────────────────────────────────────────────────────

        private VfxTx Transfer() => SignedBy(Minter, Signers[1].Address, TransactionType.TX, null, amount: 1.0M);

        private VfxTx Creation()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress());
            return SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_CONTRACT_CREATE, new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } });
        }

        /// <summary>A watched vault with a deposit and a lock on it, and a caster's exit that draws the lock.</summary>
        private async Task<Func<VfxTx>> AnExit()
        {
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = Guid.NewGuid().ToString("N");
            var locked = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.004M, AmountSats = 400_000L, EvmDestination = "0x" + new string('a', 40) });
            var (lockOk, lockWhy) = await Verify(locked, Tip + 1);
            Assert.True(lockOk, lockWhy);
            await Apply(Tip + 1, locked);
            return () => SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
            {
                Function = "VBTCBridgeExitToBTC()", ContractUID = vault.Uid, LockId = lockId,
                Amount = 0.004M, AmountSats = 400_000L, TotalAmount = 0.004M, TotalAmountSats = 400_000L,
                BtcDestination = BtcDest, BaseBurnTxHash = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                Allocations = new[] { new PoolUnlockAllocation { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = 0.004M } },
            }, free: true);
        }

        /// <summary>Accepted in a block and at admission, each with one signature verification.</summary>
        private static async Task AcceptedWithOneVerification(VfxTx tx)
        {
            var ((inBlock, blockWhy), blockChecks) = await CountingChecks(() => Verify(tx, Tip + 1));
            Assert.True(inBlock, blockWhy);
            Assert.Equal(1, blockChecks);
            var ((admitted, admissionWhy), admissionChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(tx));
            Assert.True(admitted, admissionWhy);
            Assert.Equal(1, admissionChecks);
        }

        /// <summary>Refused with exactly <paramref name="reason"/> in a block and at admission, after at most <paramref name="verifications"/> signature verifications.</summary>
        private static async Task RefusedWith(VfxTx tx, string reason, int verifications)
        {
            var ((inBlock, blockWhy), blockChecks) = await CountingChecks(() => Verify(tx, Tip + 1));
            Assert.False(inBlock, "accepted in a block");
            Assert.Equal(reason, blockWhy);
            Assert.Equal(verifications, blockChecks);
            var ((admitted, admissionWhy), admissionChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(tx));
            Assert.False(admitted, "admitted");
            Assert.Equal(reason, admissionWhy);
            Assert.Equal(verifications, admissionChecks);
        }

        private static VfxTx NotSignedBySender(VfxTx tx)
        {
            var other = NewKey();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, other.Key, other.Pub);
            return tx;
        }

        private static VfxTx Unsigned(VfxTx tx)
        {
            tx.Signature = null;
            return tx;
        }

        /// <summary>The sender's signature over the hash of other content: the timestamp was changed after signing.</summary>
        private static VfxTx ChangedAfterSigning(VfxTx tx)
        {
            tx.Timestamp += 1;
            return tx;
        }

        private static async Task RefusedAsBefore(Func<VfxTx> signed)
        {
            await RefusedWith(NotSignedBySender(signed()), NotSigned, verifications: 1);
            await RefusedWith(Unsigned(signed()), NoSignature, verifications: 0);
            await RefusedWith(ChangedAfterSigning(signed()), HashDiffers, verifications: 0);
        }

        [Fact]
        public async Task ATransfer_IsVerifiedOnce_AndRefusedAsBeforeWhenItsSenderDidNotSignIt()
        {
            await Start();
            await AcceptedWithOneVerification(Transfer());
            await RefusedAsBefore(Transfer);
        }

        [Fact]
        public async Task AContractCreation_IsVerifiedOnce_AndRefusedAsBeforeWhenItsSenderDidNotSignIt()
        {
            await Start();
            await AcceptedWithOneVerification(Creation());
            await RefusedAsBefore(Creation);
        }

        [Fact]
        public async Task ABridgeExit_IsVerifiedOnce_AndRefusedAsBeforeWhenItsSenderDidNotSignIt()
        {
            await Start();
            var exit = await AnExit();
            await AcceptedWithOneVerification(exit());
            await RefusedAsBefore(exit);
        }

        [Fact]
        public async Task APassedCheck_AnswersOnlyForTheSameContentAtTheSameHeight()
        {
            await Start();
            var passed = new TransactionValidatorService.SenderChecksPassed();
            var tx = Transfer();
            var (first, firstChecks) = await CountingChecks(() => Task.FromResult(passed.HashMatches(tx, Tip + 1) ? passed.SignatureError(tx) : "hash"));
            Assert.Null(first);
            Assert.Equal(1, firstChecks);

            // Another signature, or the same one judged at another height, is verified.
            var mine = tx.Signature;
            NotSignedBySender(tx);
            Assert.Equal(NotSigned, passed.SignatureError(tx));
            tx.Signature = mine;
            using (SignatureSpelling.Judging(Tip + 2))
            {
                var (atAnotherHeight, checks) = await CountingChecks(() => Task.FromResult(passed.SignatureError(tx)));
                Assert.Null(atAnotherHeight);
                Assert.Equal(1, checks);
            }

            // The amount written another way is other content: 1 for 1.0, which one spelling of amounts refuses.
            var priorCanonicalInput = Globals.CanonicalInputHeight;
            Globals.CanonicalInputHeight = 1;
            try
            {
                var strict = new TransactionValidatorService.SenderChecksPassed();
                Assert.True(strict.HashMatches(tx, Tip + 1));
                tx.Amount = 1M;
                Assert.False(TransactionValidatorService.StandardHashMatches(tx, Tip + 1));
                Assert.False(strict.HashMatches(tx, Tip + 1));
                tx.Amount = 1.0M;
            }
            finally { Globals.CanonicalInputHeight = priorCanonicalInput; }
            foreach (var change in new Action<VfxTx>[] { t => t.Timestamp++, t => t.Nonce++, t => t.Fee += 0.1M, t => t.ToAddress = Signers[2].Address, t => t.Data = "{}", t => t.UnlockTime = 5, t => t.Hash = new string('0', 64) })
            {
                var changed = Transfer();
                Assert.True(passed.HashMatches(changed, Tip + 1));
                change(changed);
                Assert.False(passed.HashMatches(changed, Tip + 1));
            }
        }

        // ── The entry limit read ────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnEntryLimitThatCannotBeRead_RefusesNothingItself_IsLogged_AndTheTransactionIsRefusedByItsOwnRule()
        {
            await Start();
            // A Function that is not text: the read of the limit throws, as the request's own rule does further down.
            var request = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = new[] { VBTCService.MultiWithdrawalFunction }, Inputs = Enumerable.Repeat(new { SCUID = "v", Amount = 0.0001M }, VBTCService.MaxMultiWithdrawalInputs + 1) });

            Assert.Null(TransactionValidatorService.EntryLimitRefusal(request, Tip + 1));

            var log = Path.Combine(Globals.CustomPath!, "RBX", "Databases", "errorlog.txt");
            var logged = false;
            for (var i = 0; i < 100 && !logged; i++)
            {
                try { logged = File.Exists(log) && File.ReadAllText(log).Contains("TransactionValidatorService.EntryLimitRefusal()"); } catch (IOException) { }
                if (!logged) await Task.Delay(50);
            }
            Assert.True(logged, "the failed read was not logged");

            var (inBlock, blockWhy) = await Verify(request, Tip + 1);
            Assert.False(inBlock, "accepted in a block");
            var (admitted, admissionWhy) = await TransactionValidatorService.VerifyTX(request);
            Assert.False(admitted, "admitted");
            Assert.Equal(blockWhy, admissionWhy);
        }
    }
}
