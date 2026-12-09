using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-B2: from BaseBridgeV6Height Core works with the V6 vBTC.b contract. A mint names the VFX block its lock was mined in
    /// and every validator checks that block against its own chain before it signs; the signatures go in ascending signer
    /// order; the Base list is the seats (and seats that left, inside their hold), changed by a proposal the validators alone
    /// sign. Below the height nothing changes.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private sealed class V6From : IDisposable
        {
            private readonly long _prior = Globals.BaseBridgeV6Height;
            public V6From(long height) { Globals.BaseBridgeV6Height = height; }
            public void Dispose() => Globals.BaseBridgeV6Height = _prior;
        }

        /// <summary>This node as a validator whose key the tests hold, synced, with the bridge's contract set.</summary>
        private sealed class AsValidator : IDisposable
        {
            private readonly (string, bool, bool, bool, string) _prior = (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress);
            public AsValidator(V validator, string contract)
            {
                AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
                Globals.ValidatorAddress = validator.Address;
                Globals.IsChainSynced = true;
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
                BaseBridgeService.ContractAddress = contract;
            }
            public void Dispose()
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress) = _prior;
                BaseBridgeService.ReadSignerViewForTests = null;
            }
        }

        private static string ContractFor(string seed) => "0x" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)))[..40].ToLowerInvariant();

        [Fact]
        public async Task FromTheV6Height_AValidatorSignsOnlyAV6Mint_ThatNamesTheLocksVfxBlock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);
            var lockHeight = VBTCBridgeLockState.GetByLockId(lockId)!.LockBlockHeight;
            var lockHash = string.Concat(Enumerable.Repeat("ab", 32));
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = lockHeight, Hash = lockHash, Transactions = new List<VerifiedXCore.Models.Transaction>() });

            var validator = NewKey();
            var contract = ContractFor(nameof(FromTheV6Height_AValidatorSignsOnlyAV6Mint_ThatNamesTheLocksVfxBlock));
            var destination = "0x" + new string('a', 40);
            using var asValidator = new AsValidator(validator, contract);
            MintAttestationRequest Request(int version, long height, string hash) => new()
            {
                LockId = lockId, EvmDestination = destination, AmountSats = 400_000, Nonce = lockHeight,
                ChainId = Globals.BaseEvmChainId, ContractAddress = contract, MessageVersion = version, VfxHeight = height, VfxBlockHash = hash,
            };

            using (new V6From(Tip + 1))
            {
                Assert.Contains("Unsupported", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersion, 0, ""))).error);
                Assert.Contains("another VFX block", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight - 1, lockHash))).error);
                Assert.Contains("another VFX block", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight, string.Concat(Enumerable.Repeat("cd", 32))))).error);
                var (ok, sig, error) = await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight, "0x" + lockHash));
                Assert.True(ok, error);
                Assert.Equal(ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub),
                    ValidatorEthKeyService.RecoverSigner(VbtcbTypedData.MintDigestV6(destination, 400_000, lockId, lockHeight, lockHeight, lockHash, Globals.BaseEvmChainId, contract), sig, personalMessage: false),
                    StringComparer.OrdinalIgnoreCase);
            }
            // Below the height a V6 mint is never signed, and a V4 one is as before.
            Assert.Contains("Unsupported", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight, lockHash))).error);
            Assert.True((await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersion, 0, ""))).success);
        }

        /// <summary>A V6 mint goes to the contract with the lock's block and its signatures in ascending signer order; a V4 one as before.</summary>
        [Fact]
        public async Task AV6MintIsSent_WithTheLocksBlock_AndItsSignaturesInSignerOrder()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var lockHeight = VBTCBridgeLockState.GetByLockId(lockId)!.LockBlockHeight;
            var lockHash = string.Concat(Enumerable.Repeat("ef", 32));
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = lockHeight, Hash = lockHash, Transactions = new List<VerifiedXCore.Models.Transaction>() });
            var record = new BridgeLockRecord
            {
                LockId = lockId, EvmDestination = "0x" + new string('a', 40), AmountSats = 400_000, MintNonce = lockHeight,
                ValidatorSignatures = new Dictionary<string, string> { ["0xCC00000000000000000000000000000000000000"] = "0x03", ["0x0a00000000000000000000000000000000000000"] = "0x01", ["0xb000000000000000000000000000000000000000"] = "0x02" },
            };
            var v6 = BaseMintV6.Args(VbtcbTypedData.MessageVersionV6, record)!;
            Assert.Equal(7, v6.Length);
            Assert.Equal(new System.Numerics.BigInteger(lockHeight), v6[4]);
            Assert.Equal(Convert.FromHexString(lockHash), (byte[])v6[5]);
            Assert.Equal(new[] { 1, 2, 3 }, ((List<byte[]>)v6[6]).Select(b => (int)b[0]));     // ascending by signer
            var v4 = BaseMintV6.Args(VbtcbTypedData.MessageVersion, record)!;
            Assert.Equal(5, v4.Length);
            Assert.Equal(new[] { 3, 1, 2 }, ((List<byte[]>)v4[4]).Select(b => (int)b[0]));     // as collected, as before
        }

        /// <summary>
        /// From the V6 height a validator signs one change of the Base list: exactly the one to the seats it computes for the
        /// change point, as a validator on the contract. Nothing else, and no caster signs anything.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_TheBaseListIsTheSeats_AndAValidatorSignsOnlyThatChange()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);         // P at change point 1: three seats
            using var v6 = new V6From(1);
            var me = Signers[0];
            var contract = ContractFor(nameof(FromTheV6Height_TheBaseListIsTheSeats_AndAValidatorSignsOnlyThatChange));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(me), Base(Signers[3]), outsider }, VbtcbTypedData.MessageVersionV6, 2, 5));

            var target = BaseSignerSetPolicy.TargetV6(1, Tip + 1)!;
            Assert.Equal(Signers.Take(3).Select(Base).OrderBy(a => a, StringComparer.Ordinal), target);
            var change = BaseSignerSetPolicy.ChangeTo(1, target, new[] { Base(me), Base(Signers[3]), outsider });
            Assert.Equal(new[] { Base(Signers[1]), Base(Signers[2]) }.OrderBy(a => a, StringComparer.Ordinal), change.Add);
            Assert.Equal(new[] { Base(Signers[3]), outsider }.OrderBy(a => a, StringComparer.Ordinal), change.Remove);

            BaseValidatorSyncService.ValidatorUpdateSignRequest Req(string action, IEnumerable<string> add, IEnumerable<string> remove) =>
                new() { Action = action, TargetAddresses = add.ToArray(), RemoveAddresses = remove.ToArray(), VfxBlockHeight = 1, AdminNonce = "5" };
            var (ok, why) = await BaseValidatorSyncService.AuthorizeAsync(Req("CHANGE", change.Add, change.Remove));
            Assert.True(ok != null, why);
            Assert.Equal(VbtcbTypedData.ProposeValidatorChangeDigest(change.Add, change.Remove, 1, 5, BaseBridgeService.BaseChainId, contract), ok!.Digest);

            Assert.Contains("Not the change", (await BaseValidatorSyncService.AuthorizeAsync(Req("CHANGE", change.Add.Take(1), change.Remove))).Reason);
            Assert.Contains("CHANGE only", (await BaseValidatorSyncService.AuthorizeAsync(Req("ADD", change.Add, Array.Empty<string>()))).Reason);

            // A seat that sent an exit is still in P until its exit point: it stays on the Base list (the registry's active
            // list drops it at once, the seat's own key does not go away).
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock
            {
                Height = Tip, Hash = "exit-" + Tip, Transactions = new List<VerifiedXCore.Models.Transaction>
                {
                    new() { TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = Signers[1].Address, ToAddress = Signers[1].Address, Hash = "x1",
                            Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = Signers[1].Address }) },
                },
            });
            VBTCValidatorRegistry.InvalidateCache();
            Assert.Contains(Base(Signers[1]), BaseSignerSetPolicy.TargetV6(1, Tip + 1)!);
            Assert.Equal("10.0.0.1", BaseSignerSetPolicy.SeatContactsV6(Tip)[Signers[2].Address].IPAddress);   // where an added seat is asked

            // A V6 removal is signed only in the order the contract takes it.
            var unsorted = await BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request
            {
                Action = BaseAdminSigningService.ProposeRemoval, Validators = new[] { Base(Signers[3]), outsider }.OrderByDescending(x => x, StringComparer.Ordinal).ToArray(), VfxBlockHeight = 1, NotSigningOnBase = new[] { Base(Signers[3]) },
            });
            Assert.False(unsorted.Success);
            Assert.Contains("ascending", unsorted.Error);
        }

        /// <summary>A V6 change waits for its delay, then runs; one past the contract's grace period has lapsed, and a new one is proposed.</summary>
        [Fact]
        public void APendingV6Change_IsRunAfterItsDelay_AndReplacedOnceItLapses()
        {
            const long eta = 1_000_000;
            Assert.Equal(BaseValidatorSyncService.V6Step.Propose, BaseValidatorSyncService.PendingStep(0, eta));
            Assert.Equal(BaseValidatorSyncService.V6Step.Wait, BaseValidatorSyncService.PendingStep(eta, eta - 1));
            Assert.Equal(BaseValidatorSyncService.V6Step.Execute, BaseValidatorSyncService.PendingStep(eta, eta));
            Assert.Equal(BaseValidatorSyncService.V6Step.Execute, BaseValidatorSyncService.PendingStep(eta, eta + BaseValidatorSyncService.ProposalGraceSeconds));
            Assert.Equal(BaseValidatorSyncService.V6Step.Propose, BaseValidatorSyncService.PendingStep(eta, eta + BaseValidatorSyncService.ProposalGraceSeconds + 1));
        }
    }
}
