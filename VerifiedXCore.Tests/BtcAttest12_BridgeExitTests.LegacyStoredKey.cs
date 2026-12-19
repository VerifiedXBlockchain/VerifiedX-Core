using System;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator whose account an older wallet's import stored (its key as a negative number) signs mints and refunds
    /// as the Base address its public key lists, the one the contract counts, through the node's own attestation code.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task AValidatorOnALegacyStoredKey_SignsAMintAsItsListedBaseAddress()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            var validator = NewKey();
            AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
            LegacyStoredKey.Store(validator.Address);
            var validatorBase = ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var destination = "0x" + new string('a', 40);

            var prior = (Globals.ValidatorAddress, Globals.BaseValidatorSetCastersOnly, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress);
            (Globals.ValidatorAddress, Globals.BaseValidatorSetCastersOnly, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress) =
                (validator.Address, false, true, false, false, configured);
            try
            {
                foreach (var version in new[] { VbtcbTypedData.MessageVersion, 3 })
                {
                    var (ok, sig, error) = await BaseBridgeAttestationService.HandleMintAttestationRequest(new MintAttestationRequest
                    {
                        LockId = lockId, EvmDestination = destination, AmountSats = 400_000, Nonce = 77,
                        ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = version,
                    });
                    Assert.True(ok, error);
                    var typed = version == VbtcbTypedData.MessageVersion;
                    var hash = typed
                        ? VbtcbTypedData.MintDigest(destination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured)
                        : BaseBridgeAttestationService.ConstructMintMessageHash(destination, 400_000, lockId, 77, Globals.BaseEvmChainId, configured);
                    Assert.Equal(validatorBase, ValidatorEthKeyService.RecoverSigner(hash, sig, personalMessage: !typed), StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.BaseValidatorSetCastersOnly, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress) = prior;
            }
        }

        [Fact]
        public async Task AValidatorOnALegacyStoredKey_SignsARefundAsItsListedBaseAddress()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            var burn = NewBurn();
            await Mine(Refund(burn, BelowSmallestExit));
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            var validator = NewKey();
            AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
            LegacyStoredKey.Store(validator.Address);
            var validatorBase = ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";

            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress, BaseBridgeService.BurnEventsForTests);
            var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = "bc1q", Burner = Burner };
            BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");
            (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress) = (validator.Address, true, false, false, configured);
            try
            {
                var (ok, sig, error) = await BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(new RefundAttestationRequest
                {
                    RefundId = burn, To = Burner, AmountSats = BelowSmallestExit,
                    ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion,
                });
                Assert.True(ok, error);
                var digest = VbtcbTypedData.RefundDigest(Burner, BelowSmallestExit, burn, Globals.BaseEvmChainId, configured);
                Assert.Equal(validatorBase, ValidatorEthKeyService.RecoverSigner(digest, sig, personalMessage: false), StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress, BaseBridgeService.BurnEventsForTests) = prior;
            }
        }
    }
}
