using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A validator takes one pushed block at a time from each sender for a height, so the lock gets to the others' soon.</summary>
    public partial class CertificateOnEveryNodeTests
    {
        private static Task Push(Block block, string sender) => ValidatorNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(block), sender);

        private static Block OtherSignature(Block block)
        {
            var copy = Relayed(block);
            copy.Transactions.Last().Signature = copy.ValidatorSignature;
            return copy;
        }

        [Theory]
        [InlineData("172.28.11.2", "172.28.11.2")]
        [InlineData("172.28.11.2", "::ffff:172.28.11.2")] // the same address, written another way
        public async Task OfManyCopiesFromOneSender_OneWaitsForTheLock_AndTheBlockFromAnotherIsNext(string sender, string sameSender)
        {
            await Start();
            var block = WithPayment();
            var tip = Tip;
            var judged = new List<long>();
            var held = true;
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _ => { };
                BlockValidatorService.BlockLockTakenForTests = () => { lock (judged) judged.Add(Tip); };
                var pushes = Enumerable.Range(0, 20).Select(i => Push(OtherSignature(block), i % 2 == 0 ? sender : sameSender)).ToList();
                await Task.Delay(500); // they are at the lock, or left out
                pushes.Add(Push(Relayed(block), "172.28.11.3"));
                await Task.Delay(500);
                Assert.Empty(judged);
                BlockValidatorService.ValidateBlockSemaphore.Release();
                held = false;
                await Task.WhenAll(pushes).WaitAsync(TimeSpan.FromSeconds(60));

                Assert.Equal(tip + 1, Tip);
                Assert.Equal(new[] { tip, tip }, judged); // one copy, then the block
            }
            finally
            {
                if (held) BlockValidatorService.ValidateBlockSemaphore.Release();
                BlockValidatorService.BlockLockTakenForTests = null;
                BlockValidatorService.ScheduleTransactionRecoveryForTests = null;
                StagedBlockArrival.Taken(block);
            }
        }

        [Fact]
        public async Task AfterACopyThatIsRefused_TheSameSendersBlockIsTaken_AndItsNextOne()
        {
            await Start();
            const string sender = "172.28.11.2";
            try
            {
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _ => { };
                var first = WithPayment();
                var tip = Tip;
                await Push(OtherSignature(first), sender);
                Assert.Equal(tip, Tip);
                await Push(Relayed(first), sender);
                Assert.Equal(tip + 1, Tip);

                var next = NextBlock(Committee.Take(3), null);
                await Push(Relayed(next), sender);
                Assert.Equal(tip + 2, Tip);
            }
            finally { BlockValidatorService.ScheduleTransactionRecoveryForTests = null; }
        }
    }
}
