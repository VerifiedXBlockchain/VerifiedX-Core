using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A share leaves a validator only with the durable record of what it signed written. Without the record a restart,
    /// the in-memory expiry or a rollback of the request's block leaves the validator nothing that refuses a second
    /// transaction for the payment. Through <c>/frost/sign/start</c> and Round 2 of a watched vault's withdrawal.
    /// </summary>
    public partial class SigningRoomTests
    {
        [Fact]
        public async Task ASharesRecordThatCannotBeWritten_KeepsTheShareHere()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));

            (HttpStatusCode Code, string Body) answer;
            try
            {
                // The record is written right before the share would leave; the store fails at that moment.
                FrostSignedWithdrawalEvidence.WriteFailsForTests = true;
                answer = await Round2(start, Signers[0]);
            }
            finally { FrostSignedWithdrawalEvidence.WriteFailsForTests = false; }

            Assert.True(answer.Code == HttpStatusCode.ServiceUnavailable, $"{(int)answer.Code} {answer.Body}");
            Assert.Contains("could not record the signing", answer.Body);
            Assert.DoesNotContain("SignatureShare", answer.Body);
            Assert.Empty(FrostSessionStorage.SigningSessions[start.SessionId].Round2Shares);
        }

        [Fact]
        public async Task ASharesRecordWritten_LetsTheShareLeave()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));
            await ShareGiven(start, Signers[0]);
            Assert.NotEmpty(FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, vault.Request.Hash, throwIfUnreadable: true));
        }

        [Fact]
        public void SigningRecordsThatCannotBeRead_AreNotReadAsNone_WhereAShareIsAtStake()
        {
            var store = DbContext.DB_vBTC;
            try
            {
                DbContext.DB_vBTC = null!;
                Assert.Empty(FrostSignedWithdrawalEvidence.ForPayment("a-vault", "a-payment"));
                Assert.Throws<System.IO.IOException>(() => FrostSignedWithdrawalEvidence.ForPayment("a-vault", "a-payment", throwIfUnreadable: true));
            }
            finally { DbContext.DB_vBTC = store; }
        }

        [Fact]
        public async Task RoundTwoWaitsForTheEvidenceWriteBeforeReleasingTheShare()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));
            await NodeShutdownTests.WaitForCommit(DbContext.DB_vBTC, async () =>
            {
                await ShareGiven(start, Signers[0]);
                return true;
            });
            Assert.NotEmpty(FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, vault.Request.Hash, throwIfUnreadable: true));
        }

        /// <summary>
        /// A disk that does not take the record in time: the holder says that it cannot give its share, soon enough for the node that leads the
        /// run to hear it, and gives none. Once the disk writes again, the next run has the share.
        /// </summary>
        [Fact]
        public async Task WhileTheRecordIsNotOnDisk_TheHolderAnswersInTimeThatItGivesNoShare()
        {
            Assert.True(FrostSignedWithdrawalEvidence.DiskWait < FrostMPCService.SigningRound2Grace / 2);
            var vault = await WatchedVaultWithAWithdrawal();
            var start = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0]));
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_vBTC);
            try
            {
                var took = System.Diagnostics.Stopwatch.StartNew();
                var (code, body) = await Round2(start, Signers[0]);
                Assert.True(code == HttpStatusCode.ServiceUnavailable, $"{(int)code} {body}");
                Assert.True(took.Elapsed < FrostMPCService.SigningRound2Grace, $"{took.Elapsed}");
                Assert.Empty(FrostSessionStorage.SigningSessions[start.SessionId].Round2Shares);
                took.Restart(); // the first wait still goes on: the next record waits no longer for it
                Assert.False(FrostSignedWithdrawalEvidence.Record(vault.Uid, "another payment", "tx", null));
                Assert.True(took.Elapsed < FrostMPCService.SigningRound2Grace, $"{took.Elapsed}");
            }
            finally { release(); }
            await ShareGiven(await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0])), Signers[0]);
            Assert.NotEmpty(FrostSignedWithdrawalEvidence.ForPayment(vault.Uid, vault.Request.Hash, throwIfUnreadable: true));
        }

        /// <summary>No thread can be had for the wait: that record's share is not given, and the next record is waited for again once there is one.</summary>
        [Fact]
        public void AWaitThatGetsNoThread_KeepsBackItsOwnShareOnly()
        {
            var before = FrostSignedWithdrawalEvidence.WaitsOn;
            FrostSignedWithdrawalEvidence.WaitsOn = new NoThread();
            try
            {
                Assert.False(FrostSignedWithdrawalEvidence.Record("vault", "payment", "tx", null));
                Assert.False(FrostSignedWithdrawalEvidence.Record("vault", "payment", "tx", null));
            }
            finally { FrostSignedWithdrawalEvidence.WaitsOn = before; }
            Assert.True(FrostSignedWithdrawalEvidence.Record("vault", "payment", "tx", null));
        }

        /// <summary>
        /// A record written while a wait for the disk goes on is not covered by that wait: its share leaves only after a wait that began later,
        /// also when no wait could be made for the record before it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARecordWrittenDuringAWait_WaitsForTheNext(bool noneCouldBeMadeBetween)
        {
            var (scheduler, limit) = (FrostSignedWithdrawalEvidence.WaitsOn, FrostSignedWithdrawalEvidence.DiskWait);
            using var begun = new SemaphoreSlim(0);
            using var second = new ManualResetEventSlim();
            var waits = 0;
            FrostSignedWithdrawalEvidence.DiskWait = TimeSpan.FromSeconds(30);
            FrostSignedWithdrawalEvidence.WaitingForTests = entered =>
            {
                if (!entered) return;
                var nth = Interlocked.Increment(ref waits);
                begun.Release();
                if (nth == 2) second.Wait(TimeSpan.FromSeconds(20));
            };
            Task<bool> Ask(string payment) => Task.Factory.StartNew(() => FrostSignedWithdrawalEvidence.Record("vault", payment, "tx", null), TaskCreationOptions.LongRunning);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_vBTC);
            try
            {
                var one = Ask("one");
                Assert.True(await begun.WaitAsync(10_000));
                if (noneCouldBeMadeBetween)
                {
                    FrostSignedWithdrawalEvidence.WaitsOn = null!; // the call that makes the wait throws
                    Assert.False(await Ask("between"));
                    FrostSignedWithdrawalEvidence.WaitsOn = scheduler;
                }
                var next = Ask("next");
                await Task.Delay(300);
                release();

                Assert.True(await one.WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(300)));
                second.Set();
                Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.Equal(2, waits);
            }
            finally
            {
                second.Set();
                release();
                (FrostSignedWithdrawalEvidence.WaitsOn, FrostSignedWithdrawalEvidence.DiskWait, FrostSignedWithdrawalEvidence.WaitingForTests) = (scheduler, limit, null);
            }
        }

        private sealed class NoThread : TaskScheduler
        {
            protected override void QueueTask(Task task) => throw new OutOfMemoryException("no thread, as the test says");
            protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
            protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
        }

        /// <summary>
        /// Many signings at once share the waits for their records: a disk that hangs is waited for by one thread, and once it writes again each
        /// has its answer, all from the next wait.
        /// </summary>
        [Fact]
        public async Task ManySigningsAtOnce_ShareTheWaitsForTheDisk()
        {
            const int signings = 24;
            var (waits, atOnce, most) = (0, 0, 0);
            FrostSignedWithdrawalEvidence.WaitingForTests = entered =>
            {
                if (!entered) { Interlocked.Decrement(ref atOnce); return; }
                Interlocked.Increment(ref waits);
                var now = Interlocked.Increment(ref atOnce);
                int seen;
                while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
            };
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_vBTC);
            try
            {
                using var written = new CountdownEvent(signings);
                Task<bool> OnAThreadOfItsOwn(int i) => Task.Factory.StartNew(() =>
                {
                    written.Signal();
                    return FrostSignedWithdrawalEvidence.Record("vault", $"payment {i}", $"tx {i}", null);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var records = Enumerable.Range(0, signings).Select(OnAThreadOfItsOwn).ToArray();
                Assert.True(written.Wait(TimeSpan.FromSeconds(10)));
                await Task.Delay(1_000); // every record is written by now, and waits for the disk
                release();
                Assert.All(await Task.WhenAll(records), Assert.True);
                Assert.Equal(1, most);
                Assert.InRange(waits, 1, signings / 2);
            }
            finally
            {
                release();
                FrostSignedWithdrawalEvidence.WaitingForTests = null;
            }
        }
    }
}
