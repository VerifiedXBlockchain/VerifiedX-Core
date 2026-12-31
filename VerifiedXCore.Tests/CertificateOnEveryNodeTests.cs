using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Once the membership chain is active, a block is taken only with its committee's certificate naming its producer, on
    /// every node and every path that takes it (trust model of 3 December 2026, section 3: "Where that is skipped"):
    /// a node at the synced tip that holds no membership record of its own, a node catching up by download, and the full
    /// acceptance path behind every validate-only preflight. A validate-only check writes nothing: the block it judged is
    /// taken only through the full path, which asks for the certificate. Driven through BlockValidatorService.ValidateBlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class CertificateOnEveryNodeTests : MembershipChainTestBase
    {
        private readonly long _priorDownloadHeight = Globals.DownloadCertificateHeight;

        private List<V> Committee => Casters.Take(4).ToList();

        public override void Dispose()
        {
            Globals.DownloadCertificateHeight = _priorDownloadHeight;
            base.Dispose();
        }

        private async Task StartTheChain()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Committee, "Promotion", Committee.Last().Address);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
        }

        /// <summary>A node whose record store is empty (never received, or cleared): the chain, not the store, says a certificate is needed.</summary>
        private static void ForgetTheHeldRecords()
        {
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").DeleteAll();
            CasterMembershipStore.InvalidateCache();
            Globals.CertEnforceHeight = long.MaxValue;
        }

        [Fact]
        public async Task ANodeAtTheSyncedTipWithNoRecordOfItsOwn_RefusesABlockWithoutItsCommitteesCertificate()
        {
            await StartTheChain();
            ForgetTheHeldRecords();
            Assert.Null(CasterMembershipStore.GetCurrent());
            var tip = Tip;

            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            Assert.Equal(tip, Tip);
            Assert.Contains(CertStep, StepsSince(since));

            // Signed by as many keys as the committee's quorum (three of four), none of them on the chain's committee.
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(new[] { Producer, Casters[4], NewKey() }, null)), false));
            Assert.Equal(tip, Tip);

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Committee.Take(3), null)), false));
            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task ANodeCatchingUpWithNoRecordOfItsOwn_RefusesADownloadedBlockWithoutItsCertificate()
        {
            await StartTheChain();
            ForgetTheHeldRecords();
            Globals.DownloadCertificateHeight = Tip + 1;
            Globals.IsChainSynced = false;
            var tip = Tip;

            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false, blockDownloads: true));
            Assert.Equal(tip, Tip);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Committee.Take(3), null)), false, blockDownloads: true));
            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task AValidateOnlyCheck_WritesNothing_AndTheFullPathStillAsksForTheCertificate()
        {
            await StartTheChain();
            var tip = Tip;
            var uncertified = NextBlock(null, null);

            // The preflight a producer runs on its own block and a peer runs on a queued one: it never adds the block.
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(uncertified), false, false, validateOnly: true)); // judged good ...
            Assert.Equal(tip, Tip);                                                                                       // ... and not taken
            Assert.Null(BlockchainData.GetBlockByHeight(tip + 1));

            // Taking it is the full path, which refuses it without its certificate.
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(uncertified), false));
            Assert.Equal(tip, Tip);
        }

        private Block WithPayment() => NextBlock(Committee.Take(3), null, PaymentFrom(Minter));

        private Transaction PaymentFrom(V from)
        {
            var tx = new Transaction
            {
                Timestamp = Utilities.TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = Producer.Address,
                TransactionType = TransactionType.TX, Amount = 1.0M, Nonce = 0
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        [Theory]
        [InlineData("hub", true)]
        [InlineData("hub", false)]
        [InlineData("message 7", true)]
        [InlineData("message 7", false)]
        [InlineData("download", true)]
        [InlineData("download", false)]
        public async Task AProducersUnchosenBlockLeavesPriorityForTheChosenOne(string route, bool earlierHeight)
        {
            await StartTheChain();
            var unchosen = NextBlock(null, null);
            await CheckPriority(route, unchosen, CertStep, earlierHeight: earlierHeight);
        }

        // A block keeps its hash when the certificate or a transaction's signature differs.
        [Theory]
        [InlineData("hub", true)]
        [InlineData("hub", false)]
        [InlineData("message 7", true)]
        [InlineData("download", false)]
        public async Task ASecondCopyOfTheSameBlockKeepsPriorityThroughValidation(string route, bool certificate)
        {
            await StartTheChain();
            var block = WithPayment();
            var first = Relayed(block);
            if (certificate) first.ConsensusCertificate!.Attestations.RemoveAt(0);
            else first.Transactions.Last().Signature = first.ValidatorSignature;
            Assert.Equal(block.Hash, first.GetBlockHash());
            await CheckPriority(route, first, certificate ? CertStep : TxStep, good: block);
        }

        private async Task CheckPriority(string route, Block first, string refusal, bool earlierHeight = false, Block? good = null)
        {
            var before = Tip;
            var counted = new List<bool>();
            var prior = Globals.CertEnforceHeight;
            var hub = Sender(Peer);
            Globals.NetworkValidators[Producer.Address] = new NetworkValidator { Address = Producer.Address, PublicKey = Producer.Pub, IPAddress = Peer };
            try
            {
                Globals.CertEnforceHeight = first.Height;
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _ => { };
                BlockValidatorService.BlockLockTakenForTests = () => counted.Add(BlockValidatorService.BlockUnderWay);
                var copies = refusal == TxStep ? 3 : 1;
                for (var i = 0; i < copies; i++)
                {
                    var since = DateTime.UtcNow;
                    Assert.True(await hub.ReceiveBlock(Relayed(first)));
                    Assert.Contains(refusal, StepsSince(since));
                    Assert.Equal(before, Tip);
                    Assert.True(counted[i]);
                    Assert.False(BlockValidatorService.BlockUnderWay);
                }

                if (earlierHeight)
                {
                    var winner = NextBlockBy(NewKey(), Committee.Take(3), null);
                    Assert.True(await BlockValidatorService.ValidateBlock(Relayed(winner), false), BlockDiagnostics.MostRecentRollbackTag());
                    before++;
                    Assert.True(counted[copies]);
                }
                var block = good ?? WithPayment();
                Assert.Equal(good != null, first.Hash == block.Hash);
                bool? atPayment = null;
                BlockValidatorService.BlockGuardForTests = tx =>
                {
                    if (tx.Hash == block.Transactions.Last().Hash) atPayment = BlockValidatorService.BlockUnderWay;
                    return null;
                };
                if (route == "hub") Assert.True(await hub.ReceiveBlock(Relayed(block)));
                else if (route == "message 7")
                    await Nodes.ValidatorNode.ReceiveConfirmedBlock(Newtonsoft.Json.JsonConvert.SerializeObject(block), Peer);
                else
                {
                    await Globals.BlocksDownloadSlim.WaitAsync();
                    try
                    {
                        Assert.True(BlockStaging.Stage(Relayed(block), Peer));
                        await BlockValidatorService.ValidateBlocks();
                    }
                    finally { Globals.BlocksDownloadSlim.Release(); }
                }
                Assert.Equal(before + 1, Tip);
                Assert.Equal(copies + (earlierHeight ? 2 : 1), counted.Count);
                Assert.All(counted, value => Assert.True(value));
                Assert.True(atPayment);
            }
            finally
            {
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
                Globals.CertEnforceHeight = prior;
                BlockValidatorService.BlockLockTakenForTests = null;
                BlockValidatorService.BlockGuardForTests = null;
                BlockValidatorService.ScheduleTransactionRecoveryForTests = null;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OnlyACheckedHeaderOutsidePreflightOpensAnAllowance(bool download)
        {
            await Start();
            var earlier = NextBlock(null, null);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(earlier), false));
            var block = WithPayment();
            var old = Relayed(block);
            old.Hash = earlier.Hash;
            old.ValidatorSignature = earlier.ValidatorSignature;
            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(old, false, blockDownloads: download));
            Assert.Contains(HashStep, StepsSince(since));

            var preflight = NextBlock(null, null);
            Assert.NotEqual(preflight.Hash, block.Hash);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(preflight), false, blockDownloads: download, validateOnly: true));
            bool? priority = null;
            try
            {
                BlockValidatorService.BlockLockTakenForTests = () => priority = BlockValidatorService.BlockUnderWay;
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _ => { };
                var first = Relayed(block);
                first.Transactions.Last().Signature = first.ValidatorSignature;
                if (download)
                    Assert.False(await BlockValidatorService.ValidateBlock(first, false, blockDownloads: true));
                else
                    await Nodes.ValidatorNode.ReceiveConfirmedBlock(Newtonsoft.Json.JsonConvert.SerializeObject(first), "172.28.11.2");
                Assert.True(priority);
                using var other = StagedBlockArrival.Count(preflight, "172.28.11.3", Environment.TickCount64);
                Assert.Null(other);
                using var same = StagedBlockArrival.Count(Relayed(block), "172.28.11.3", Environment.TickCount64);
                Assert.NotNull(same);
            }
            finally
            {
                StagedBlockArrival.Taken(block);
                BlockValidatorService.BlockLockTakenForTests = null;
                BlockValidatorService.ScheduleTransactionRecoveryForTests = null;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FinishingOneCopyLeavesTheNextArrivalAlone(bool whileJudging)
        {
            await StartTheChain();
            var good = WithPayment();
            var first = Relayed(good);
            first.Transactions.Last().Signature = first.ValidatorSignature;
            using var initial = StagedBlockArrival.Count(first, "172.28.12.1", Environment.TickCount64);
            Assert.NotNull(initial);
            StagedBlockArrival? waiting = null;
            void Next() => waiting = StagedBlockArrival.Count(good, "172.28.12.2", Environment.TickCount64);
            try
            {
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _ => { };
                if (whileJudging) BlockValidatorService.BlockLockTakenForTests = Next;
                else Next();
                Assert.False(await BlockValidatorService.ValidateBlock(first, false));
                Assert.NotNull(waiting);
                StagedBlockArrival.Decided(first);
                Assert.True(StagedBlockArrival.Waiting);
                initial!.Dispose();
                Assert.True(StagedBlockArrival.Waiting);
                StagedBlockArrival.Decided(good);
                Assert.False(StagedBlockArrival.Waiting);
                bool? priority = null;
                BlockValidatorService.BlockLockTakenForTests = () => priority = BlockValidatorService.BlockUnderWay;
                Assert.True(await BlockValidatorService.ValidateBlock(good, false));
                Assert.True(priority);
            }
            finally
            {
                waiting?.Dispose();
                BlockValidatorService.ScheduleTransactionRecoveryForTests = null;
                BlockValidatorService.BlockLockTakenForTests = null;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CatchUpChecksOnlyTheRequiredCommitteesSignatures(bool atDownloadHeight)
        {
            await StartTheChain();
            Globals.IsChainSynced = false;
            Globals.DownloadCertificateHeight = atDownloadHeight ? Tip + 1 : long.MaxValue;
            var block = NextBlock(Committee.Take(3), null);
            Assert.True(ConsensusCertificateVerifier.Required(block));
            Assert.Equal(atDownloadHeight, BlockValidatorService.DownloadNeedsCertificate(block));
            var members = Committee.Select(c => c.Address).ToHashSet();
            var signatures = 0;
            void Count(string address)
            {
                if (members.Contains(address)) System.Threading.Interlocked.Increment(ref signatures);
            }
            SignatureService.BeforeVerifyOfForTests += Count;
            try { Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false, blockDownloads: true)); }
            finally { SignatureService.BeforeVerifyOfForTests -= Count; }
            Console.WriteLine($"Catch-up, certificate check {atDownloadHeight}, attestor signatures {signatures}");
            Assert.Equal(atDownloadHeight ? 3 : 0, signatures);
        }
    }
}
