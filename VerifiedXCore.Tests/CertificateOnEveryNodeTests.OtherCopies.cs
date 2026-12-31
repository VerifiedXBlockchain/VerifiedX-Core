using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class CertificateOnEveryNodeTests
    {
        private const string NextPeer = "172.28.11.2";

        /// <summary>The next block with one payment, and a copy of it with the block's hash and another text where <paramref name="written"/> says.</summary>
        private (Block Good, Block Copy) BlockAndCopy(string written)
        {
            var payment = PaymentFrom(Minter);
            payment.Fee = 0.011M;
            payment.Build();
            payment.Signature = SignatureService.CreateSignature(payment.Hash, Minter.Key, Minter.Pub);
            var good = NextBlock(Committee.Take(3), null, payment);
            var copy = Relayed(good);
            var paid = copy.Transactions.Last();
            switch (written)
            {
                case "signature": paid.Signature = SignedAgain(paid, Minter); break;
                case "fee": (paid.Fee, paid.Nonce) = (0.01M, 10); break;
                case "payment twice": copy.Transactions.Add(paid); break;
                case "certificate": copy.ConsensusCertificate!.Attestations.Clear(); break;
                case "certificate's block": copy.ConsensusCertificate!.BlockHash = new string('a', 64); break;
                case "producer's signature": copy.ValidatorSignature = SignatureService.CreateSignature(copy.Hash, Minter.Key, Minter.Pub); break;
                default: throw new ArgumentException(written);
            }
            Assert.Equal(good.Hash, copy.GetBlockHash());
            return (good, copy);
        }

        private async Task WithTheNextBlocksRules(Func<Task> test)
        {
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = (Tip + 1, Tip + 1, Tip + 1, new(), 0, 10_485_760);
                Globals.DownloadCertificateHeight = Tip + 1;
                InputValidationHelper.ClearRecentlySeenBlocksForTests();
                await test();
            }
            finally
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = prior;
                InputValidationHelper.ClearRecentlySeenBlocksForTests();
                BlockDownloadService.BlockDict.Clear();
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
            }
        }

        private static async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 1_000 && !done(); i++) await Task.Delay(10);
            Assert.True(done());
        }

        private static Block? Waiting(long height) =>
            BlockDownloadService.BlockDict.TryGetValue(height, out var staged) ? Assert.Single(staged).block : null;

        /// <summary>
        /// A hub that refused one copy of a block takes the block from the next sender: what it remembers for some minutes is which sender
        /// brought a copy, not the block's hash alone.
        /// </summary>
        [Theory]
        [InlineData("hub", "signature")]
        [InlineData("hub", "certificate")]
        [InlineData("validators' hub", "signature")]
        [InlineData("validators' hub", "fee")]
        [InlineData("validators' hub", "payment twice")]
        [InlineData("validators' hub", "certificate")]
        [InlineData("validators' hub", "certificate's block")]
        [InlineData("casters' hub", "signature")]
        [InlineData("casters' hub", "certificate")]
        public async Task ACopyThatIsRefused_DoesNotTurnItsBlockAway(string route, string written)
        {
            await StartTheChain();
            await WithTheNextBlocksRules(async () =>
            {
                var (good, copy) = BlockAndCopy(written);
                await Send(route, copy, Peer);
                Assert.Equal(good.Height - 1, Tip);
                Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);

                await Send(route, good, NextPeer);
                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                Assert.Empty(Globals.BannedIPs);
            });
        }

        /// <summary>
        /// The same block from several senders is staged and taken once, and none of them is banned. A sender that brought one copy is
        /// not listened to for another of the same block.
        /// </summary>
        [Theory]
        [InlineData("validators' hub")]
        [InlineData("casters' hub")]
        public async Task TheSameBlockFromSeveralSenders_IsStagedOnce_AndASenderBringsItOnce(string route)
        {
            await StartTheChain();
            await WithTheNextBlocksRules(async () =>
            {
                var (good, copy) = BlockAndCopy("certificate");
                await Send(route, copy, Peer);
                await Send(route, good, Peer);
                Assert.Equal(good.Height - 1, Tip);

                await BlockValidatorService.ValidateBlocksSemaphore.WaitAsync();
                Task taken;
                try
                {
                    taken = Send(route, good, NextPeer);
                    await Until(() => Waiting(good.Height) != null);
                    var waiting = Waiting(good.Height);
                    foreach (var sender in Enumerable.Range(3, 8)) await Send(route, good, $"172.28.11.{sender}");
                    Assert.Same(waiting, Waiting(good.Height));
                }
                finally { BlockValidatorService.ValidateBlocksSemaphore.Release(); }
                await taken;
                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                Assert.Empty(Globals.BannedIPs);
            });
        }
    }
}
