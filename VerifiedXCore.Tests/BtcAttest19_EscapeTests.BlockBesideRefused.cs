using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// Five addresses keep two hundred calls open each and send a withdrawal request that is refused again and again. A peer's block of requests is judged and applied, and
        /// meanwhile no more of theirs are judged than were under way or had an answer coming: two for each of their places.
        /// </summary>
        [Fact]
        public async Task ABlockOfRequests_IsApplied_WhileFiveAddressesKeepManyCallsOpenWithRefusedOnes()
        {
            const int addresses = 5, calls = 200, places = 25;
            using var stop = new CancellationTokenSource();
            var sending = Task.CompletedTask;
            try
            {
                Globals.MessageLocks.Clear();
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Transfer(vault.Uid, 0.3M));
                await Apply(Tip + 1);
                var refused = Request(vault.Uid, 1_000M);
                var block = Enumerable.Range(0, 100).Select(_ => Request(vault.Uid, 0.0001M, from: _holder)).ToArray();
                var answers = 0;
                sending = Task.WhenAll(Enumerable.Range(1, addresses).Select(a => RefusedTransactionPlacesTests.Keep(calls, $"172.29.1.{a}",
                    c => new P2PServer { Context = c }.SendTxToMempool(refused), _ => Interlocked.Increment(ref answers), stop.Token)));
                await Task.Delay(3_000);
                var (before, height) = (Volatile.Read(ref answers), Tip);

                var (taken, why) = await InPeerBlock(NewKey(), block);

                var meanwhile = Volatile.Read(ref answers) - before;
                Assert.True(taken, why);
                Assert.Equal(height + 1, Tip);
                Assert.InRange(before, 1, addresses * places);
                Assert.InRange(meanwhile, 0, 2 * addresses * places);
            }
            finally
            {
                stop.Cancel();
                await RefusedTransactionPlacesTests.End(sending);
            }
        }
    }
}
