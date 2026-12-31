using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Moq;
using VerifiedXCore.Data;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class RefusedTransactionPlacesTests
    {
        [Theory]
        [InlineData(null, 1)]
        [InlineData(0, 0)]
        [InlineData(31, 1)]
        public async Task ABlockcasterRelaysOneCopyWhenSeveralWaitForTheSamePayment(int? since, int expected)
        {
            await Start();
            var pool = TransactionData.GetPool();
            pool.Insert(Payment(Funded(), 1M));
            var payment = Payment(Funded(), 2M);
            const string ip = "172.29.4.8";
            var prior = (BlockcasterNode.HubContext, Globals.BlockCasterNodes);
            var relayed = 0;
            var proxy = new Mock<IClientProxy>();
            proxy.Setup(c => c.SendCoreAsync("GetCasterMessage", It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
                .Callback(() => Interlocked.Increment(ref relayed)).Returns(Task.CompletedTask);
            var hub = new Mock<IHubContext<P2PBlockcasterServer>>();
            hub.Setup(h => h.Clients.All).Returns(proxy.Object);
            try
            {
                BlockcasterNode.HubContext = hub.Object;
                Globals.BlockCasterNodes = new();
                if (since is int seconds) Globals.TxLastBroadcastTime[payment.Hash] = TimeUtil.GetTime() - seconds;
                await WithAllTurns(async _ =>
                {
                    for (var i = 0; i < Places; i++) await Bring("pushed to a caster", ip, payment);
                    await Until(() => PeerTransactionTurns.Waiting == Places, 2);
                });
                await Until(() => Globals.MessageLocks[ip].BufferCost == 0, 10);
                Assert.True(pool.Exists(t => t.Hash == payment.Hash));
                Assert.Equal(expected, relayed);
            }
            finally
            {
                Globals.TxLastBroadcastTime.TryRemove(payment.Hash, out _);
                (BlockcasterNode.HubContext, Globals.BlockCasterNodes) = prior;
            }
        }
    }
}
