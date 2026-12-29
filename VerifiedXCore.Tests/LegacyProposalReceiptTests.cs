using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    [Collection("DbContextSequential")]
    public class LegacyProposalReceiptTests : BaseProviderTestBase
    {
        [Fact]
        public async Task AnOnTimeLegacyReceipt_IsUsedOnlyInTheProposalThatAsked()
        {
            var hash = NewBurn();
            var provider = Provider(Globals.BaseEvmChainId);
            Configure(provider);
            provider.Receipts[hash] = FakeBaseRpc.Receipt(hash, true);
            Assert.True(await ProposalReceipts.Legacy(new ProposalReceipts(5_000), hash));
            Assert.Null(await ProposalReceipts.Legacy(new ProposalReceipts(0), hash));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALateLegacyReceipt_OnlyTheSameRequestCanUseASuccess(bool succeeded)
        {
            var hash = NewBurn();
            var provider = Provider(Globals.BaseEvmChainId);
            Configure(provider);
            using var release = new ManualResetEventSlim();
            var reads = 0;
            provider.On = (method, args) =>
            {
                if (method != "eth_getTransactionReceipt") return null;
                var first = Interlocked.Increment(ref reads) == 1;
                if (first && !release.Wait(TimeSpan.FromSeconds(10))) return null;
                return FakeBaseRpc.Receipt(args[0]!.ToString(), !first || succeeded);
            };
            try
            {
                Assert.Null(await ProposalReceipts.Legacy(new ProposalReceipts(100), hash));
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1, TimeSpan.FromSeconds(3)));
                release.Set();
                var timeout = Stopwatch.StartNew();
                bool? next;
                do
                {
                    Assert.True(timeout.Elapsed < TimeSpan.FromSeconds(5), "the provider did not finish");
                    await Task.Delay(10);
                    Assert.Null(await ProposalReceipts.Legacy(new ProposalReceipts(0), NewBurn()));
                    next = await ProposalReceipts.Legacy(new ProposalReceipts(1_000), hash);
                } while (next == null);
                Assert.True(next);
                Assert.Equal(succeeded ? 1 : 2, Volatile.Read(ref reads));
                Assert.Null(await ProposalReceipts.Legacy(new ProposalReceipts(0), hash));
            }
            finally { release.Set(); }
        }
    }
}
