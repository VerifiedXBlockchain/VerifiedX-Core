using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class CertificateOnEveryNodeTests
    {
        private const string Peer = "172.28.11.1";

        private static P2P.P2PServer Sender(string address)
        {
            var clients = new Moq.Mock<Microsoft.AspNetCore.SignalR.IHubCallerClients>();
            clients.Setup(c => c.All).Returns(Moq.Mock.Of<Microsoft.AspNetCore.SignalR.IClientProxy>());
            return new P2P.P2PServer { Context = RefusedTransactionPlacesTests.Caller(address), Clients = clients.Object };
        }

        [Fact]
        public async Task OnlyACertificateKeepsPriorityForTheHeight_AndCheckingLeavesTheStagedCopyAlone()
        {
            await StartTheChain();
            var chosen = WithPayment();
            var other = NextBlock(Committee.Take(3), null);
            var missing = Relayed(other);
            missing.ConsensusCertificate = null;
            var shortOne = Relayed(other);
            shortOne.ConsensusCertificate!.Attestations.RemoveAt(0);
            var same = Relayed(chosen);
            same.ConsensusCertificate = null;
            var prior = Globals.CertificateCheckBoundHeight;
            var opened = Environment.TickCount64;
            var now = opened;
            var checks = 0;
            var members = Committee.Select(c => c.Address).ToHashSet();
            void Count(string address) { if (members.Contains(address)) checks++; }
            StagedBlockArrival.ClockForTests = () => now;
            try
            {
                Assert.True(ConsensusCertificateVerifier.Required(chosen));
                Assert.Null(StagedBlockArrival.Count(missing, Peer, now));
                Assert.Null(StagedBlockArrival.Count(shortOne, Peer, now));
                Assert.False(StagedBlockArrival.Waiting);

                // Normal validation strips the extra text from a V1 attestation.
                Globals.CertificateCheckBoundHeight = chosen.Height;
                var entry = chosen.ConsensusCertificate!.Attestations[0];
                entry.Text = "extra";
                SignatureService.BeforeVerifyOfForTests += Count;
                using var one = StagedBlockArrival.Count(chosen, Peer, now);
                Assert.NotNull(one);
                Assert.Equal("extra", entry.Text);
                Assert.Equal(3, checks);
                Assert.Null(StagedBlockArrival.Count(shortOne, "172.28.11.2", now));
                Assert.Null(StagedBlockArrival.Count(missing, "172.28.11.3", now));
                Assert.Null(StagedBlockArrival.Count(other, "172.28.11.4", now));
                Assert.True(StagedBlockArrival.Waiting);
                now += 4_000;
                Assert.False(StagedBlockArrival.Waiting);
                now = opened + 59_999;
                using var copy = StagedBlockArrival.Count(same, Peer, now);
                Assert.NotNull(copy);
                Assert.Equal(3, checks);
                StagedBlockArrival.Judging(same);
                now++;
                Assert.True(StagedBlockArrival.Waiting);
                now += StagedBlockArrival.ForMs - 1;
                Assert.False(StagedBlockArrival.Waiting);
                Assert.True(StagedBlockArrival.LockCounts);
                StagedBlockArrival.Judged();

                now = opened + 600_000;
                Assert.Null(StagedBlockArrival.Count(other, Peer, now));
                StagedBlockArrival.Judging(other);
                Assert.False(StagedBlockArrival.LockCounts);
                StagedBlockArrival.HeaderChecked(other, now);
                Assert.False(StagedBlockArrival.LockCounts);
                StagedBlockArrival.Judged();
                using var next = StagedBlockArrival.Count(same, Peer, now);
                Assert.NotNull(next);
                Assert.Equal(3, checks); // the first certificate still serves copies of this hash
            }
            finally
            {
                SignatureService.BeforeVerifyOfForTests -= Count;
                StagedBlockArrival.Judged();
                StagedBlockArrival.Taken(chosen);
                StagedBlockArrival.ClockForTests = null;
                Globals.CertificateCheckBoundHeight = prior;
            }
        }

        [Theory]
        [InlineData(61_000)]
        [InlineData(600_000)]
        public async Task ACertifiedBlockKeepsPriorityAtTheLockUntilTaken(int elapsed)
        {
            await StartTheChain();
            var chosen = WithPayment();
            var now = Environment.TickCount64;
            var prior = StagedBlockArrival.RememberedForTests;
            StagedBlockArrival.ClockForTests = () => now;
            try
            {
                using (var first = StagedBlockArrival.Count(Relayed(chosen), Peer, now))
                    Assert.NotNull(first);
                now += elapsed;
                Assert.False(StagedBlockArrival.Waiting);

                // The first copy has gone. A later copy reaches the lock on its own.
                bool? atLock = null;
                BlockValidatorService.BlockLockTakenForTests = () => atLock = BlockValidatorService.BlockUnderWay;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(chosen), false));
                Assert.True(atLock);
                Assert.Equal(chosen.Hash, Globals.LastBlock.Hash);
                Assert.Equal(prior, StagedBlockArrival.RememberedForTests);
                Assert.Null(StagedBlockArrival.Count(Relayed(chosen), Peer, now));
                Assert.False(StagedBlockArrival.Waiting);
            }
            finally
            {
                BlockValidatorService.BlockLockTakenForTests = null;
                StagedBlockArrival.Taken(chosen);
                StagedBlockArrival.ClockForTests = null;
            }
        }

        [Fact]
        public async Task TheTipIsCheckedAgainAfterTheCommitteeHasBeenRead()
        {
            await StartTheChain();
            var block = WithPayment();
            var tip = Globals.LastBlock;
            void ChangeParent(string address)
            {
                if (address == Committee[0].Address) Globals.LastBlock = new Block { Height = tip.Height, Hash = "other" };
            }
            try
            {
                SignatureService.BeforeVerifyOfForTests += ChangeParent;
                using var counted = StagedBlockArrival.Count(block, Peer, Environment.TickCount64);
                Assert.NotSame(tip, Globals.LastBlock);
                Assert.Null(counted);
            }
            finally
            {
                SignatureService.BeforeVerifyOfForTests -= ChangeParent;
                Globals.LastBlock = tip;
            }
            block.ConsensusCertificate = null;
            Assert.Null(StagedBlockArrival.Count(block, Peer, Environment.TickCount64));
        }

        [Fact]
        public async Task TheSourceIsFreeBeforeCheckingAndMustStillBeFreeAfterwards()
        {
            await StartTheChain();
            var first = WithPayment();
            var second = NextBlockBy(NewKey(), Committee.Take(3), null);
            var checks = 0;
            StagedBlockArrival? pending = null;
            void OnFirstSignature(string address)
            {
                if (address != Committee[0].Address || ++checks != 1) return;
                pending = StagedBlockArrival.Count(second, Peer, Environment.TickCount64);
            }
            try
            {
                SignatureService.BeforeVerifyOfForTests += OnFirstSignature;
                using var arrived = StagedBlockArrival.Count(first, Peer, Environment.TickCount64);
                Assert.NotNull(pending);
                Assert.Null(arrived);
                Assert.Equal(2, checks);
                Assert.Null(StagedBlockArrival.Count(first, Peer, Environment.TickCount64));
                Assert.Equal(2, checks);
                pending!.Dispose();
                using var other = StagedBlockArrival.Count(NextBlock(Committee.Take(3), null), Peer, Environment.TickCount64);
                Assert.NotNull(other); // the first hash was never recorded
            }
            finally
            {
                SignatureService.BeforeVerifyOfForTests -= OnFirstSignature;
                pending?.Dispose();
                StagedBlockArrival.Taken(first);
                StagedBlockArrival.Taken(second);
            }
        }

        [Fact]
        public async Task AnExceptionAtArrivalDoesNotPreventJudgementOrBanTheSender()
        {
            await StartTheChain();
            var block = WithPayment();
            block.Size = BlockStaging.LocalSize(block);
            var hub = Sender(Peer);
            var validator = new P2P.P2PValidatorServer { Context = hub.Context, Clients = hub.Clients };
            var old = (Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes);
            var attempts = 0;
            bool? waiting = null;
            void FailOnce(string address)
            {
                if (address == Committee[0].Address && ++attempts == 1) throw new InvalidOperationException("committee read");
            }
            try
            {
                Globals.BannedIPs = new();
                Globals.MaxBlockSizeBytes = 10_485_760;
                Globals.BlockProcessingDelayMs = 0;
                Globals.NetworkValidators[Producer.Address] = new NetworkValidator { Address = Producer.Address, IPAddress = Peer, PublicKey = Producer.Pub };
                Globals.CertEnforceHeight = block.Height;
                SignatureService.BeforeVerifyOfForTests += FailOnce;
                BlockValidatorService.BlockLockTakenForTests = () => waiting = StagedBlockArrival.Waiting;
                Assert.True(await validator.ReceiveBlockVal(Relayed(block)));
                Assert.False(waiting);
                Assert.Equal(2, attempts);
                Assert.Equal(block.Hash, Globals.LastBlock.Hash);
                Assert.False(Globals.BannedIPs.ContainsKey(Peer));
            }
            finally
            {
                BlockValidatorService.BlockLockTakenForTests = null;
                SignatureService.BeforeVerifyOfForTests -= FailOnce;
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
                (Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = old;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACertificateCompletedAfterArrivalOpensAWindowOnlyIfValidationCheckedIt(bool catchingUp)
        {
            await StartTheChain();
            var block = WithPayment();
            var copy = Relayed(block);
            copy.ConsensusCertificate = null;
            Assert.Null(StagedBlockArrival.Count(copy, Peer, Environment.TickCount64));
            Globals.IsChainSynced = !catchingUp;
            Globals.DownloadCertificateHeight = long.MaxValue;
            block.Transactions.Last().Signature = block.ValidatorSignature;
            try
            {
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _ => { };
                var since = DateTime.UtcNow;
                Assert.False(await BlockValidatorService.ValidateBlock(block, false, blockDownloads: catchingUp));
                Assert.Contains(TxStep, StepsSince(since));
                using var later = StagedBlockArrival.Count(copy, Peer, Environment.TickCount64);
                Assert.Equal(!catchingUp, later != null);
            }
            finally
            {
                StagedBlockArrival.Taken(block);
                BlockValidatorService.ScheduleTransactionRecoveryForTests = null;
            }
        }

        [Fact]
        public async Task PaymentsAreAdmittedAlongsideUnchosenBlocksFromSeveralProducers()
        {
            await StartTheChain();
            var producers = Enumerable.Range(0, 10).Select(_ => NewKey()).ToList();
            var blocks = producers.Select(p => NextBlockBy(p, null, null)).ToList();
            var hub = Sender(Peer);
            var peers = Enumerable.Range(0, 16).Select(i => RefusedTransactionPlacesTests.Caller(RefusedTransactionPlacesTests.AddressOf(i))).ToList();
            var payments = Enumerable.Range(0, peers.Count * 25).Select(_ =>
            {
                var from = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from.Address, Balance = 100M, Nonce = 0 });
                return PaymentFrom(from);
            }).ToList();
            var pool = TransactionData.GetPool();
            Globals.CertEnforceHeight = Tip + 1;
            var start = Tip;
            var judged = 0;
            var waiting = 0;
            foreach (var producer in producers)
                Globals.NetworkValidators[producer.Address] = new NetworkValidator { Address = producer.Address, IPAddress = Peer, PublicKey = producer.Pub };
            BlockValidatorService.BlockLockTakenForTests = () =>
            {
                judged++;
                if (StagedBlockArrival.Waiting) waiting++;
            };
            var watch = Stopwatch.StartNew();
            async Task<string[]> SendAll()
            {
                var answers = await Task.WhenAll(payments.Select((tx, i) => Task.Run(() =>
                    new P2P.P2PServer { Context = peers[i % peers.Count] }.SendTxToMempool(tx))));
                watch.Stop();
                return answers;
            }
            var sent = SendAll();
            // Hub replies can be delayed after admission. Time the rows independently.
            async Task<long> InPool()
            {
                for (int i = 0; i < 600 && !sent.IsCompleted && pool.Count() < payments.Count; i++)
                    await Task.Delay(25);
                return watch.ElapsedMilliseconds;
            }
            var inPool = InPool();
            try
            {
                for (int round = 0; round < 10 && (round < 2 || !sent.IsCompleted); round++)
                    foreach (var block in blocks)
                        Assert.True(await hub.ReceiveBlock(Relayed(block)));
                Assert.All(await sent.WaitAsync(TimeSpan.FromSeconds(15)), answer => Assert.Equal("ATMP", answer));
                Assert.Equal(payments.Count, pool.Count());
                Console.WriteLine($"Pool after {await inPool} ms, replies after {watch.ElapsedMilliseconds} ms, {judged} unchosen blocks, {payments.Count} payments.");
                Assert.Equal(start, Tip);
                Assert.True(judged >= 2 * blocks.Count);
                Assert.Equal(0, waiting);
                Assert.All(payments, tx => Assert.True(pool.Exists(t => t.Hash == tx.Hash)));
            }
            finally
            {
                BlockValidatorService.BlockLockTakenForTests = null;
                foreach (var producer in producers) Globals.NetworkValidators.TryRemove(producer.Address, out _);
                await Task.WhenAll(sent, inPool).WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
    }
}
