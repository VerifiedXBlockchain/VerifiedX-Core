using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From the seats' roles height a burn is attested before its round: the caster that holds it asks the seats and sends
    /// the attestation, and the round waits until the chain records it. The attestation outlasts a change of committee,
    /// and once it is recorded every caster holding the burn takes it to its round at once.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ABurn_IsAttestedBeforeItsRound_AndTheRoundIsDueOnceTheChainRecordsIt()
        {
            await Start();
            SeatTheCommittee();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var burn = NewBurn();
            var priorCaster = Globals.IsBlockCaster;
            try
            {
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                        ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = Burner }, "")
                        : (false, null, "No matching burn event emitted by the bridge contract");
                    // Every seat signs what it is asked.
                    BurnAttestations.AskSeat = (seat, c, epoch) =>
                        Task.FromResult<(BurnAttestations.SeatSignature?, string?)>((SeatSigns(Signers.First(s => s.Address == seat), c, epoch), null));

                    // The watch of Base finds the burn: it is due for the sweep, whose round waits for the seats'
                    // attestation, which this caster sent.
                    await HandleDetectedBurn(burn, BurnExitType.BtcExit, "", BtcDest, 0.004M, Burner);
                    var record = TrackedBurns[burn];
                    Assert.Single(DueForARound(new[] { record }, TimeUtil.GetTime()));
                    await (Task)typeof(BurnExitConsensusService).GetMethod("RunConsensusRound", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                        .Invoke(null, new object[] { burn })!;
                    var now = TimeUtil.GetTime();
                    Assert.Equal(BurnExitStatus.Pending, record.Status);
                    Assert.Equal("", record.HandlerCasterAddress);
                    Assert.Empty(record.ConsensusVotes);
                    Assert.Equal(BurnAttestations.BtcExit, record.AwaitedAttestation);
                    Assert.True(record.NextAttemptAt > now);
                    var attestation = Assert.Single(TransactionData.GetPool().FindAll(),
                        t => t.TransactionType == TransactionType.VBTC_V2_BURN_ATTESTATION && t.Data!.Contains(burn, StringComparison.Ordinal));
                    Assert.Empty(DueForARound(new[] { record }, now));

                    // Mined: the burn's round is due at once, not after its wait.
                    await Mine(attestation);
                    Assert.NotNull(BurnAttestations.Row(burn, BurnAttestations.BtcExit));
                    Assert.Single(DueForARound(new[] { record }, now));

                    // Its round starts and cannot read Base: the burn waits that look-up's own retry time, not every sweep.
                    BaseBridgeService.BurnEventsForTests = (_, _) => (false, null, BaseBridgeService.NotYetOnBase + ": no provider answered");
                    await (Task)typeof(BurnExitConsensusService).GetMethod("RunConsensusRound", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                        .Invoke(null, new object[] { burn })!;
                    Assert.Equal(BurnExitStatus.Pending, record.Status);
                    Assert.Equal("", record.AwaitedAttestation);
                    Assert.True(record.NextAttemptAt > now);
                    Assert.Empty(DueForARound(new[] { record }, now));
                    return true;
                });
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                Globals.IsBlockCaster = priorCaster;
            }
        }

        /// <summary>
        /// An exit whose handler did not bring it on chain is taken to a new round by the casters. A node that has left the
        /// committee leaves it as it is: its round could elect no handler and its sweep takes no pending burn, so the reset
        /// left the burn pending there for good.
        /// </summary>
        [Fact]
        public async Task AStuckExit_IsLeftAsItIs_ByANodeThatIsNoLongerACaster()
        {
            await Start();
            var burn = NewBurn();
            var priorCaster = Globals.IsBlockCaster;
            var record = BtcExitRecord(burn, 400_000, BtcDest);
            record.Status = BurnExitStatus.ConsensusReached;
            record.HandlerCasterAddress = Signers[1].Address;
            record.DetectedAtBlock = record.StateSinceBlock = -1_000;           // agreed long before the stuck check's threshold
            TrackedBurns[burn] = record;
            try
            {
                Globals.IsBlockCaster = false;
                await TheStuckExitCheck();
                Assert.Equal(BurnExitStatus.ConsensusReached, record.Status);
                Assert.Equal(Signers[1].Address, record.HandlerCasterAddress);
                Assert.Empty(record.PassedOverHandlers);

                // A caster passes the handler over and holds a new round.
                Globals.IsBlockCaster = true;
                await TheStuckExitCheck();
                Assert.True(record.PassedOverHandlers.ContainsKey(Signers[1].Address));
                Assert.NotEqual(BurnExitStatus.ConsensusReached, record.Status);
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                Globals.IsBlockCaster = priorCaster;
            }
        }
    }
}
