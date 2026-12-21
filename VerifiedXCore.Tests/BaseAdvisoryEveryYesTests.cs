using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Numerics;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Controllers;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whether a lock is already minted, or a burn already refunded, on Base keeps this node from sending a mint or a refund.
    /// It is a yes only when every provider that answers says yes: taken from the first that answered, one provider saying
    /// yes stopped every mint and refund through this node. An honest no overrules it; with no answer there is none.
    /// Driven through the services' own reads against providers on loopback.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseAdvisoryEveryYesTests : BaseProviderTestBase
    {
        private FakeBaseRpc Answering(bool minted, bool refunded)
        {
            var p = Provider();
            p.On = (method, args) =>
            {
                if (method != "eth_call") return null;
                var data = (((JObject)args[0]!)["data"] ?? ((JObject)args[0]!)["input"])!.ToString()[..10];
                if (string.Equals(data, Selector("isLockIdUsed(string)"), StringComparison.OrdinalIgnoreCase)) return Encoded("bool", minted);
                if (string.Equals(data, Selector("isBurnRefunded(string)"), StringComparison.OrdinalIgnoreCase)) return Encoded("bool", refunded);
                return null;
            };
            return p;
        }

        [Fact]
        public async Task OneProviderSayingYes_DoesNotStopAMintOrARefund_WhileAnotherSaysNo()
        {
            Configure(Answering(minted: true, refunded: true), Answering(minted: false, refunded: false), Answering(minted: false, refunded: false));
            Assert.False(await UserBridgeMintService.LockMintedOnBaseAsync("lock-1"));
            Assert.False(await UserBridgeRefundService.IsRefundedOnBaseAsync("refund-1"));
        }

        /// <summary>A no settles the answer: it is given at once, without waiting on a provider that is slow to answer.</summary>
        [Fact]
        public async Task ANo_IsAnsweredAtOnce_WithoutWaitingOnASlowProvider()
        {
            var slow = Answering(minted: true, refunded: true);
            var inner = slow.On!;
            slow.On = (method, args) => { if (method == "eth_call") System.Threading.Thread.Sleep(5_000); return inner(method, args); };
            Configure(slow, Answering(minted: false, refunded: false));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(await UserBridgeMintService.LockMintedOnBaseAsync("lock-1"));
            Assert.True(watch.ElapsedMilliseconds < 3_000, $"{watch.ElapsedMilliseconds} ms");
        }

        /// <summary>
        /// A mint this node sent is taken as done (the lock marked minted, a retry refused) only when every provider that answers
        /// holds it in a block and succeeded. Taken from the first provider with a receipt, one provider's wrong success marked a
        /// mint that reverted as done. One that reverted, as any provider holds it, is a no; one a provider does not hold yet is
        /// not yet; a provider that cannot be read is passed over.
        /// </summary>
        [Fact]
        public async Task AMintsReceipt_IsASuccessOnlyWhenEveryProviderThatAnswersHoldsItSucceeded()
        {
            UserBridgeMintService.MintReceiptForTests = null;
            var tx = "0x" + new string('a', 64);
            FakeBaseRpc Holding(bool? succeeded)
            {
                var p = Provider();
                if (succeeded is bool s) p.Receipts[tx] = FakeBaseRpc.Receipt(tx, s);
                return p;
            }
            Configure(Holding(true), Holding(false));
            Assert.False(await UserBridgeMintService.MintReceiptAsync(tx));                     // one wrong success marks nothing
            Configure(Holding(true), Holding(null));
            Assert.Null(await UserBridgeMintService.MintReceiptAsync(tx));                      // one that does not hold it yet: not yet
            Configure(Holding(true), Holding(true));
            Assert.True(await UserBridgeMintService.MintReceiptAsync(tx));
            var down = Provider();
            down.On = (_, _) => throw new InvalidOperationException("down");
            Configure(down, Holding(true));
            Assert.True(await UserBridgeMintService.MintReceiptAsync(tx));
            Configure(down);
            Assert.Null(await UserBridgeMintService.MintReceiptAsync(tx));                      // none read: not yet
        }

        [Fact]
        public async Task EveryProviderSayingYes_IsAYes()
        {
            Configure(Answering(minted: true, refunded: true), Answering(minted: true, refunded: true));
            Assert.True(await UserBridgeMintService.LockMintedOnBaseAsync("lock-1"));
            Assert.True(await UserBridgeRefundService.IsRefundedOnBaseAsync("refund-1"));
        }

        [Fact]
        public async Task AProviderThatCannotBeRead_IsPassedOver_AndNoneReadIsNoAnswer()
        {
            var broken = Provider();
            broken.On = (_, _) => throw new InvalidOperationException("down");
            Configure(broken, Answering(minted: true, refunded: true));
            Assert.True(await UserBridgeMintService.LockMintedOnBaseAsync("lock-1"));

            var down = Provider();
            down.On = (_, _) => throw new InvalidOperationException("down");
            Configure(down);
            Assert.Null(await UserBridgeMintService.LockMintedOnBaseAsync("lock-1"));
        }

        /// <summary>
        /// The public contract-state route reads Base once and gives that answer to every request for its keep time; each
        /// anonymous request made five calls on the first provider, and enough of them used up its quota.
        /// </summary>
        [Fact]
        public async Task ThePublicContractStateRoute_ReadsBaseOnceForEveryRequestInItsKeepTime()
        {
            var p = Provider();
            var views = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Selector("getValidators()")] = Encoded("address[]", new List<string> { "0x00000000000000000000000000000000000000aa" }),
                [Selector("getAdminNonce()")] = Encoded("uint256", new BigInteger(3)),
                [Selector("validatorCount()")] = Encoded("uint256", new BigInteger(1)),
                [Selector("requiredMintSignatures()")] = Encoded("uint256", new BigInteger(2)),
                [Selector("requiredRemoveSignatures()")] = Encoded("uint256", new BigInteger(2)),
            };
            p.On = (method, args) =>
            {
                if (method != "eth_call") return null;
                var data = (((JObject)args[0]!)["data"] ?? ((JObject)args[0]!)["input"])!.ToString()[..10];
                return views.TryGetValue(data, out var v) ? v : null;
            };
            Configure(p);
            ValidatorController.ForgetBaseContractStateForTests();
            try
            {
                var controller = new ValidatorController();
                var first = await controller.GetBaseContractState();
                var calls = p.CallsTo("eth_call");
                Assert.Equal(5, calls);
                for (var i = 0; i < 20; i++) await controller.GetBaseContractState();
                Assert.Equal(calls, p.CallsTo("eth_call"));
                Assert.Contains("\"AdminNonce\":\"3\"", (string)((Microsoft.AspNetCore.Mvc.ObjectResult)first.Result!).Value!);
            }
            finally { ValidatorController.ForgetBaseContractStateForTests(); }
        }

        /// <summary>
        /// A read still running is shared however long it takes, and a finished one is kept from when it finished: a request
        /// arriving after the keep time while the first read still runs takes part in that read rather than starting another.
        /// </summary>
        [Fact]
        public async Task ThePublicContractStateRoute_SharesAReadStillRunning_PastItsKeepTime()
        {
            var p = Provider();
            p.On = (method, args) =>
            {
                if (method != "eth_call") return null;
                System.Threading.Thread.Sleep(400);                                      // five calls: about two seconds
                var data = (((JObject)args[0]!)["data"] ?? ((JObject)args[0]!)["input"])!.ToString()[..10];
                return string.Equals(data, Selector("getValidators()"), StringComparison.OrdinalIgnoreCase)
                    ? Encoded("address[]", new List<string> { "0x00000000000000000000000000000000000000aa" })
                    : Encoded("uint256", new BigInteger(2));
            };
            Configure(p);
            ValidatorController.ForgetBaseContractStateForTests();
            var priorKeep = ValidatorController.BaseContractStateKeepSeconds;
            ValidatorController.BaseContractStateKeepSeconds = 1;
            try
            {
                var controller = new ValidatorController();
                var first = controller.GetBaseContractState();
                await Task.Delay(1_300);                                                   // past the keep time, the read unfinished
                Assert.False(first.IsCompleted);
                var second = controller.GetBaseContractState();
                await Task.WhenAll(first, second);
                Assert.Equal(5, p.CallsTo("eth_call"));                                    // one read for both
            }
            finally
            {
                ValidatorController.BaseContractStateKeepSeconds = priorKeep;
                ValidatorController.ForgetBaseContractStateForTests();
            }
        }
    }
}
