using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A refund the chain records for a burner whose Base address begins with the bytes of an admin message tag (ADD,
    /// REMOVE, UPGRADE) was never signed: the signer refused such a recipient, a check that guards a packed mint message
    /// from reading as an admin message. The refund is signed in its typed form only, which no admin message shares, and
    /// the recorded refund had consumed the burn, so nothing paid it. It is now signed like any other refund; the refund's
    /// own checks (recipient, amount, contract, version, the burn on Base) still hold, and a mint to such a destination is
    /// still refused.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ARefundToABurnerWhoseAddressBeginsWithAnAdminTag_IsSigned_InItsTypedForm()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;

            var validator = NewKey();
            AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
            var validatorBase = ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub);
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorBurnEvents = BaseBridgeService.BurnEventsForTests;
            Globals.ValidatorAddress = validator.Address;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            BaseBridgeService.ContractAddress = configured;
            try
            {
                foreach (var tag in new[] { "414444", "52454d4f5645", "55504752414445" }) // ADD, REMOVE, UPGRADE
                {
                    var burner = "0x" + tag + new string('1', 40 - tag.Length);
                    Assert.True(BaseBridgeAttestationService.DestinationStartsWithAdminTag(burner));
                    var burn = NewBurn();
                    await Mine(Refund(burn, BelowSmallestExit, burner: burner));
                    for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);
                    var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = "bc1q", Burner = burner };
                    BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");

                    (bool Ok, string? Sig, string? Error) Ask(string to) =>
                        BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(new RefundAttestationRequest
                        {
                            RefundId = burn, To = to, AmountSats = BelowSmallestExit,
                            ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion,
                        }).GetAwaiter().GetResult();

                    // Still only to the recorded burner.
                    Assert.Equal("Refund recipient mismatch", Ask("0x" + new string('c', 40)).Error);

                    var (ok, sig, error) = Ask(burner);
                    Assert.True(ok, error);
                    var digest = VbtcbTypedData.RefundDigest(burner, BelowSmallestExit, burn, Globals.BaseEvmChainId, configured);
                    Assert.Equal(validatorBase, ValidatorEthKeyService.RecoverSigner(digest, sig, personalMessage: false), System.StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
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
