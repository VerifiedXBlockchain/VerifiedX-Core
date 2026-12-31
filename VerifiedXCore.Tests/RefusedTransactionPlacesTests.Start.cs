using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class RefusedTransactionPlacesTests
    {
        private static async Task WithAllTurns(Func<List<PeerTransactionTurns.Turn>, Task> test)
        {
            var held = new List<PeerTransactionTurns.Turn>();
            try
            {
                var places = Math.Clamp(Environment.ProcessorCount - 2, 1, 12);
                for (var i = 0; i < places; i++)
                {
                    var turn = PeerTransactionTurns.TakeAsync();
                    Assert.True(turn.IsCompletedSuccessfully);
                    held.Add(await turn);
                }
                await test(held);
            }
            finally { foreach (var turn in held) turn.Dispose(); }
        }

        [Fact]
        public async Task WithoutABlock_ThePeersTakeTurnsBySite_AndLocalSubmissionNeedsNoTurn()
        {
            await Start();
            var local = Payment(Funded(), 1M);
            var prior = PeerTransactionTurns.Serving.Value;
            using var gone = new CancellationTokenSource();
            try
            {
                await WithAllTurns(async held =>
                {
                    PeerTransactionTurns.Serving.Value = new("172.28.1.10", gone.Token, Pushed: true);
                    var first = PeerTransactionTurns.TakeAsync();
                    var second = PeerTransactionTurns.TakeAsync();
                    PeerTransactionTurns.Serving.Value = new("172.28.1.11", gone.Token, Pushed: true);
                    var other = PeerTransactionTurns.TakeAsync();
                    Assert.Equal(3, PeerTransactionTurns.Waiting);

                    PeerTransactionTurns.Serving.Value = null;
                    var submitted = TransactionData.AdmitSubmitted(local, () => Task.FromResult<string?>("local verdict"));
                    Assert.True(submitted.IsCompletedSuccessfully);
                    Assert.Equal("local verdict", (await submitted).Refused);

                    held[0].Dispose();
                    using (await first.WaitAsync(TimeSpan.FromSeconds(2)))
                    {
                        Assert.False(other.IsCompleted);
                        Assert.False(second.IsCompleted);
                    }
                    using (await other.WaitAsync(TimeSpan.FromSeconds(2)))
                        Assert.False(second.IsCompleted);
                    using var last = await second.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.True(last.Waited);
                });
            }
            finally
            {
                gone.Cancel();
                PeerTransactionTurns.Serving.Value = prior;
            }
        }

        [Fact]
        public async Task WithoutABlock_ExtraTurnsWaitWithoutAThread_AndALongOutsideWaitGivesRoom()
        {
            await WithAllTurns(async _ =>
            {
                var next = PeerTransactionTurns.TakeAsync();
                Assert.False(next.IsCompleted);
                Assert.Equal(1, PeerTransactionTurns.Waiting);
                using var after = await next.WaitAsync(TimeSpan.FromSeconds(6));
                Assert.True(after.Waited);
                Assert.Equal(0, PeerTransactionTurns.Waiting);
            });
        }

        [Fact]
        public async Task WithoutABlock_TheSenderMayLeaveTheLineAndShutdownDrainsIt()
        {
            var prior = PeerTransactionTurns.Serving.Value;
            try
            {
                await WithAllTurns(async _ =>
                {
                    using var gone = new CancellationTokenSource();
                    PeerTransactionTurns.Serving.Value = new("172.28.1.10", gone.Token, Pushed: true);
                    var left = PeerTransactionTurns.TakeAsync();
                    gone.Cancel();
                    using var ended = await left.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.True(ended.SenderLeft);
                    Assert.Equal(0, PeerTransactionTurns.Waiting);
                    PeerTransactionTurns.Serving.Value = new("172.28.1.11", default, Pushed: true);
                    var next = PeerTransactionTurns.TakeAsync();
                    ExitBegins();
                    using var last = await next.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(last.Waited);
                    Assert.Equal(0, PeerTransactionTurns.Waiting);
                });
            }
            finally
            {
                PeerTransactionTurns.Serving.Value = prior;
                NodeShutdown.ResetForTests();
            }
        }
    }
}
