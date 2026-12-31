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
        /// A block that waits for the validation lock is staged under its hash, which covers neither how its payments are written nor its certificate.
        /// A copy whose transactions do not give its root is not staged. One whose certificate or producer's signature does not hold gives
        /// its place to one where both do. So the producer's block is staged and taken while another copy of it was there first.
        /// </summary>
        [Theory]
        [InlineData("hub", "signature")]
        [InlineData("hub", "fee")]
        [InlineData("hub", "payment twice")]
        [InlineData("hub", "certificate")]
        [InlineData("hub", "certificate's block")]
        [InlineData("validators' hub", "signature")]
        [InlineData("validators' hub", "fee")]
        [InlineData("validators' hub", "payment twice")]
        [InlineData("validators' hub", "certificate")]
        [InlineData("validators' hub", "certificate's block")]
        [InlineData("casters' hub", "signature")]
        [InlineData("casters' hub", "certificate")]
        [InlineData("download", "signature")]
        [InlineData("download", "fee")]
        [InlineData("download", "payment twice")]
        [InlineData("download", "certificate")]
        [InlineData("download", "producer's signature")]
        public async Task TheProducersBlockIsStaged_AndTaken_WhileAnotherCopyOfItWaits(string route, string written)
        {
            await StartTheChain();
            await WithTheNextBlocksRules(async () =>
            {
                var (good, copy) = BlockAndCopy(written);
                Task first, second;
                await BlockValidatorService.ValidateBlocksSemaphore.WaitAsync(); // another block is being judged
                try
                {
                    if (route == "download")
                    {
                        BlockStaging.Stage(Relayed(copy), Peer);
                        first = Task.CompletedTask;
                        BlockStaging.Stage(Relayed(good), NextPeer);
                        second = BlockValidatorService.ValidateBlocks(true);
                    }
                    else
                    {
                        first = Send(route, copy, Peer);
                        await Until(() => first.IsCompleted || Waiting(good.Height) != null);
                        second = Send(route, good, NextPeer);
                        await Until(() => second.IsCompleted || Waiting(good.Height)?.HasItsRoot() == true
                            && ConsensusCertificateVerifier.HasValidCertificate(Waiting(good.Height)!.ForCertificateCheck()));
                    }
                }
                finally { BlockValidatorService.ValidateBlocksSemaphore.Release(); }
                await Task.WhenAll(first, second);
                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                Assert.Equal(Block.TransactionText(good.Transactions.Last()), Block.TransactionText(Globals.LastBlock.Transactions.Last()));
                Assert.Empty(Globals.BannedIPs);
            });
        }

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
        /// Each field of a block that its hash does not cover, with another value in it: the copy is there first, waiting for the validation
        /// lock or refused before it, and the producer's block is taken all the same.
        /// </summary>
        [Theory]
        [InlineData("hub")]
        [InlineData("validators' hub")]
        [InlineData("download")]
        public async Task WhateverFieldOfACopyIsAnother_ItsBlockIsTaken(string route)
        {
            await StartTheChain();
            await WithTheNextBlocksRules(async () =>
            {
                var tried = new System.Collections.Generic.List<string>();
                foreach (var field in typeof(Block).GetProperties().Where(p => p.CanWrite && p.GetSetMethod() != null))
                {
                    var payment = PaymentFrom(Minter);
                    payment.Nonce = AccountStateTrei.GetNextNonce(Minter.Address);
                    payment.Build();
                    payment.Signature = SignatureService.CreateSignature(payment.Hash, Minter.Key, Minter.Pub);
                    var good = NextBlock(Committee.Take(3), null, payment);
                    var copy = Relayed(good);
                    field.SetValue(copy, field.GetValue(copy) switch
                    {
                        long value => value + 1_000_000_000, int value => value + 1_000_000, decimal value => value + 7M, bool value => !value,
                        string value => value + "0", System.Collections.Generic.IList<Transaction> => new System.Collections.Generic.List<Transaction>(),
                        _ when field.PropertyType == typeof(string) => "0", _ => null,
                    });
                    if (field.Name == nameof(Block.MembershipRecord)) copy.MembershipRecord = Record(9, copy.Height, "prev", Committee, "Promotion", Committee.Last().Address);
                    bool sameHash;
                    try { sameHash = copy.Hash == good.Hash && copy.GetBlockHash() == good.Hash; } catch { sameHash = false; }
                    if (!sameHash || copy.Height != good.Height) continue;
                    tried.Add(field.Name);

                    Task first = Task.CompletedTask, second;
                    await BlockValidatorService.ValidateBlocksSemaphore.WaitAsync();
                    try
                    {
                        if (route == "download")
                        {
                            BlockStaging.Stage(copy, Peer);
                            BlockStaging.Stage(Relayed(good), NextPeer);
                            second = BlockValidatorService.ValidateBlocks(true);
                        }
                        else
                        {
                            first = Send(route, copy, Peer);
                            await Until(() => first.IsCompleted || Waiting(good.Height) != null);
                            second = Send(route, good, NextPeer);
                            await Task.WhenAny(second, Task.Delay(300));
                        }
                    }
                    finally { BlockValidatorService.ValidateBlocksSemaphore.Release(); }
                    await Task.WhenAll(first, second);
                    Assert.True(good.Hash == Globals.LastBlock.Hash, $"{field.Name}: {BlockDiagnostics.MostRecentRollbackTag()}");
                }
                Assert.Superset(new System.Collections.Generic.HashSet<string>
                {
                    nameof(Block.TotalReward), nameof(Block.TotalAmount), nameof(Block.Size), nameof(Block.BCraftTime), nameof(Block.StateRoot), nameof(Block.AdjudicatorSignature),
                    nameof(Block.ConsensusCertificate), nameof(Block.MembershipRecord), nameof(Block.ValidatorSignature), nameof(Block.VrfProof), nameof(Block.Transactions),
                }, tried.ToHashSet());
            });
        }

        /// <summary>The copy a caster's round agreed on stays, whatever comes under its hash and by whatever way.</summary>
        [Theory]
        [InlineData("hub")]
        [InlineData("validators' hub")]
        [InlineData("casters' hub")]
        [InlineData("download")]
        public async Task TheCopyARoundAgreedOn_KeepsItsPlace(string route)
        {
            await StartTheChain();
            await WithTheNextBlocksRules(async () =>
            {
                var (good, agreed) = BlockAndCopy("certificate"); // one this node cannot read as certified, where the other is
                var sent = Task.CompletedTask;
                await BlockValidatorService.ValidateBlocksSemaphore.WaitAsync();
                try
                {
                    BlockStaging.StageAgreed(agreed, Peer);
                    if (route == "download") Assert.False(BlockStaging.Stage(Relayed(good), NextPeer));
                    else await (sent = Send(route, good, NextPeer)).WaitAsync(TimeSpan.FromSeconds(20)); // turned away: it does not wait for the lock
                    Assert.Same(agreed, Waiting(good.Height));
                }
                finally
                {
                    BlockValidatorService.ValidateBlocksSemaphore.Release();
                    await sent.WaitAsync(TimeSpan.FromSeconds(20)); // one that did wait for it ends here, with the test
                }
                Assert.Same(agreed, Waiting(good.Height));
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

        /// <summary>A copy that cannot be read as a block is not staged by a hub or for a download, on both sides of Globals.TransactionsAsWrittenHeight.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACopyWhoseTransactionsCannotBeRead_IsNotStaged(bool asWritten)
        {
            await StartTheChain();
            await WithTheNextBlocksRules(async () =>
            {
                if (!asWritten) Globals.TransactionsAsWrittenHeight = long.MaxValue;
                var good = NextBlock(Committee.Take(3), null, PaymentFrom(Minter));
                foreach (var set in new Action<Block>[]
                {
                    b => b.Transactions[^1].Hash = "no hex", b => b.Transactions[^1].Hash = null!, b => b.Transactions[^1] = null!, b => b.Transactions = null!, b => b.Transactions.Clear(),
                })
                {
                    var copy = Relayed(good);
                    set(copy);
                    Assert.False(BlockStaging.Stage(copy, Peer));
                    Assert.False(BlockStaging.PassesGossipPreChecks(copy, out _));
                    Assert.Null(Waiting(good.Height));
                }
                await Send("hub", good, NextPeer);
                Assert.Equal(good.Hash, Globals.LastBlock.Hash);
            });
        }
    }
}
