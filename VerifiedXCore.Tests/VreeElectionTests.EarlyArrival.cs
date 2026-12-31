using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block that carries an election can arrive while the state of the block before it is still being written. Its arrival asks nothing of the
    /// election, whose verdict is remembered: the block is judged under the validation lock, on the finished state, and has its priority from there.
    /// </summary>
    public partial class VreeElectionTests
    {
        [Fact]
        public async Task ABlockWithAnElection_ThatArrivesBeforeTheTipsStateIsWritten_IsJudgedOnTheFinishedState()
        {
            const string relay = "172.28.26.1", another = "172.28.26.2";
            var applied = StateData.StateAppliedThrough;
            BondEveryone();
            using var gate = new BurnGate(H);
            var clients = new Moq.Mock<Microsoft.AspNetCore.SignalR.IHubCallerClients>();
            clients.Setup(c => c.All).Returns(Moq.Mock.Of<Microsoft.AspNetCore.SignalR.IClientProxy>());
            var clockReads = 0;
            var locked = false;
            Member? producer = null;
            try
            {
                // The tip slashed the elector that would stand first, so the election seats others.
                StateData.NoteStateAppliedThrough(H);
                var slashed = View().Epoch.Ranked[0];
                BondOf(slashed, slashedAt: H);
                VreeElection.ClearCachesForTests();
                var record = Ratified(0);
                Assert.DoesNotContain(slashed, record.Casters.Select(c => c.Address));
                producer = _electors.First(e => e.Address != slashed && record.Casters.All(c => c.Address != e.Address));
                var block = ProducedBlock(producer, Members(record).Take(3), record);
                Block Copy() => JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(block))!;
                Globals.NetworkValidators[producer.Address] = new NetworkValidator { Address = producer.Address, PublicKey = producer.Pub, IPAddress = relay };

                // The tip is this one already, and its slash is not written yet.
                await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
                locked = true;
                BondOf(slashed);
                StateData.NoteStateAppliedThrough(H - 1);
                VreeElection.ClearCachesForTests();
                StagedBlockArrival.ClockForTests = () => { Interlocked.Increment(ref clockReads); return Environment.TickCount64; };
                var receiving = Task.Run(() => new P2P.P2PServer { Context = RefusedTransactionPlacesTests.Caller(relay), Clients = clients.Object }.ReceiveBlock(Copy()));
                // The clock is read before the certificate would be looked at, and once more after it.
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref clockReads) >= 2, 20_000));
                Assert.False(StagedBlockArrival.Waiting);

                BondOf(slashed, slashedAt: H);
                StateData.NoteStateAppliedThrough(H);
                Assert.Null(StagedBlockArrival.Count(Copy(), another, Environment.TickCount64)); // nor does it open anything on the finished state
                var since = DateTime.UtcNow;
                locked = false;
                BlockValidatorService.ValidateBlockSemaphore.Release();
                await receiving;

                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(Copy()));
                var steps = StepsSince(since);
                Assert.NotEmpty(steps); // it came to be judged
                Assert.DoesNotContain(steps, s => s.EndsWith("-cert"));
                using var later = StagedBlockArrival.Count(Copy(), another, Environment.TickCount64);
                Assert.NotNull(later);
            }
            finally
            {
                if (locked) BlockValidatorService.ValidateBlockSemaphore.Release();
                StagedBlockArrival.ClockForTests = null;
                StagedBlockArrival.Judged();
                if (producer != null)
                {
                    StagedBlockArrival.Taken(new Block { Validator = producer.Address });
                    Globals.NetworkValidators.TryRemove(producer.Address, out _);
                }
                StateData.NoteStateAppliedThrough(applied);
            }
        }
    }
}
