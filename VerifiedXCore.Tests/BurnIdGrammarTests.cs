using System;
using System.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight the burn ids a bridge unlock, pool unlock, exit or refund may name are those Base's
    /// burns are written as (BaseBridgeService.CanonicalBurnId): a position of up to 9 digits, where 3 left burns at
    /// position 1000 and later with neither an exit nor a refund. One spelling per burn at every height.
    /// </summary>
    public class BurnIdGrammarTests
    {
        private const string Hash = "0x" + "ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12";

        [Fact]
        public void FromTheHeight_EveryPositionBaseWrites_IsAValidBurnId_AndNoOtherSpelling()
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.PathAuditRulesHeight);
            try
            {
                (Globals.BridgeBurnOutcomeHeight, Globals.PathAuditRulesHeight) = (1_000, 1);
                foreach (var position in new[] { 0, 1, 9, 10, 99, 100, 999, 1_000, 65_535, 123_456_789, 999_999_999 })
                {
                    var id = BaseBridgeService.CanonicalBurnId($"{Hash}:{position}")!;
                    Assert.Equal($"{Hash}:{position}", id);
                    Assert.True(TransactionValidatorService.IsValidBurnId(id, 1_000), id);                 // from the height: every one
                    Assert.Equal(position < 1_000, TransactionValidatorService.IsValidBurnId(id, 999));  // below: three digits
                }
                foreach (var height in new long[] { 999, 1_000 })
                {
                    Assert.False(TransactionValidatorService.IsValidBurnId($"{Hash}:01000", height));      // a leading zero
                    Assert.False(TransactionValidatorService.IsValidBurnId($"{Hash}:1234567890", height)); // ten digits
                    Assert.False(TransactionValidatorService.IsValidBurnId($"{Hash}:", height));
                    Assert.False(TransactionValidatorService.IsValidBurnId($"{Hash}:1a", height));
                    Assert.True(TransactionValidatorService.IsValidBurnId(Hash, height));
                }
                Assert.Null(BaseBridgeService.CanonicalBurnId($"{Hash}:1234567890"));                       // Base writes none longer
            }
            finally { (Globals.BridgeBurnOutcomeHeight, Globals.PathAuditRulesHeight) = prior; }
        }
    }
}
