using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProbationWhileRunningTests
    {
        /// <summary>
        /// A block's root has one spelling for each amount, so a copy whose amount or fee is only spelled differently has the block's
        /// root; its transaction's own hash is of the spelling, and refuses it. However often such a copy comes, that says nothing
        /// about this node's state: nothing is counted, no restore is asked for, and the block itself is taken.
        /// </summary>
        [Theory]
        [InlineData("amount")]
        [InlineData("whole amount")]
        [InlineData("fee")]
        public async Task ACopyWithAnAmountSpelledDifferently_IsRefusedAtTheTransactionsHash_AndCountsNothing(string which)
        {
            await Start();
            await TakeBlocks(1);
            using var clock = new RecoveryClock();
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight);
            try
            {
                Globals.TransactionsAsWrittenHeight = Globals.CanonicalInputHeight = Globals.LastBlock.Height + 1; // amounts have one spelling in a hash too
                var payment = PaymentForRecovery(Minter);
                payment.Amount = which == "amount" ? 1.25M : 1.0M;
                payment.Build();
                payment.Signature = SignatureService.CreateSignature(payment.Hash, Minter.Key, Minter.Pub);
                var original = BlockOf(Signers[0], payment);
                Block Copy()
                {
                    var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<Block>(Newtonsoft.Json.JsonConvert.SerializeObject(original))!;
                    var paid = copy.Transactions.Last();
                    if (which == "fee") paid.Fee = 0.0110M;
                    else paid.Amount = which == "amount" ? 1.250M : 1.00M;
                    return copy;
                }
                Assert.True(Copy().HasItsRoot());
                Assert.Equal(original.Hash, Copy().GetBlockHash());
                for (var i = 0; i < 12; i++)
                {
                    Globals.CasterApprovedBlockHashDict[original.Height] = original.Hash;
                    var since = System.DateTime.UtcNow;
                    Assert.False(await BlockValidatorService.ValidateBlock(Copy(), false));
                    Assert.Contains("BlockValidatorService.ValidateBlock()-13", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => r.Location));
                    clock.Now += 10_000;
                }
                Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
                Assert.Empty(clock.Scheduled);
                Globals.CasterApprovedBlockHashDict[original.Height] = original.Hash;
                Assert.True(await BlockValidatorService.ValidateBlock(original, false));
            }
            finally { (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight) = prior; }
        }
    }
}
