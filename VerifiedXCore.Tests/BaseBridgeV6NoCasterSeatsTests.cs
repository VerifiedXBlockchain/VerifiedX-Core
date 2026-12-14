using System.Linq;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BaseBridgeV6Height Core calls the vBTCb V6 contract, which has no caster seats: nothing to propose a replacement
    /// caster with, no caster list and no caster signatures. A mint takes two thirds of the listed validators, the seats of the
    /// trust model, and the list changes only by the validators' own change. Casters approve nothing on Base, so neither
    /// seating casters with validators alone nor too few listed casters to sign can act on it.
    /// </summary>
    public class BaseBridgeV6NoCasterSeatsTests
    {
        [Fact]
        public void TheV6Contract_HasNoCasterSeats_AndItsMintsAreTheValidators()
        {
            var abi = new Nethereum.ABI.ABIDeserialisation.ABIJsonDeserialiser().DeserialiseContract(BaseBridgeService.CONTRACT_ABI_V6);
            var functions = abi.Functions.Select(f => f.Name).ToHashSet();
            foreach (var casterSeat in new[] { "proposeCasterReplacement", "getCasters", "requiredCasterSignatures", "updateCasters", "getPendingCasterRemovals" })
                Assert.DoesNotContain(casterSeat, functions);
            foreach (var byValidators in new[] { "mintWithProof", "requiredMintSignatures", "getValidators", "proposeValidatorChange", "executeValidatorChange" })
                Assert.Contains(byValidators, functions);
            // A mint names its signatures and nothing of a caster.
            var mint = abi.Functions.Single(f => f.Name == "mintWithProof");
            Assert.DoesNotContain(mint.InputParameters, p => p.Name.Contains("caster", System.StringComparison.OrdinalIgnoreCase));
        }
    }
}
