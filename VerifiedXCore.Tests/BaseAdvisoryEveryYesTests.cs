using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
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
    }
}
