using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin exit the rules refused before it was sent. A refusal that said "already" was read as another caster's exit:
    /// the burn was marked complete and left every retry until its record expired a day later, though the rule that refused
    /// it was that a lock of its plan had been drawn in full since the plan was made. Now the burn is handled only when the
    /// chain holds it; an exit whose locks the rules refused is planned again shortly. Driven with the refusals the chain's
    /// own rules give for the two cases.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task AnExitRefusedForALockDrawnInFull_IsPlannedAgain_AndOneTheChainHolds_IsHandled()
        {
            await Start();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var drawn = await Lock(vault.Uid, 0.002M);
            var other = await Lock(vault.Uid, 0.002M);

            // Another exit draws the whole lock after this caster planned its own exit on it.
            var exited = NewBurn();
            await Mine(Exit(exited, BtcDest, (drawn, vault.Uid, 0.002M)));

            var burn = NewBurn();
            var plan = new List<PoolUnlockAllocation> { new() { LockId = drawn, SmartContractUID = vault.Uid, UnlockAmount = 0.002M } };
            var (ok, why) = await Verify(Exit(burn, BtcDest, (drawn, vault.Uid, 0.002M)), Tip + 1);
            Assert.False(ok);

            var record = BtcExitRecord(burn, 200_000, BtcDest);
            record.Status = BurnExitStatus.VfxTxCreated;
            record.SentPlan = plan;                                              // as the handler keeps it before it sends
            var before = TimeUtil.GetTime();
            NoteExitNotSent(record, $"TX Verify Failed: {why}");
            Assert.Equal(BurnExitStatus.Pending, record.Status);                 // not taken for another caster's exit
            Assert.True(record.NextAttemptAt > before);
            Assert.True(record.NextAttemptAt <= before + 300);                    // within minutes, not a day
            Assert.Single(DueForARound(new[] { record }, record.NextAttemptAt));

            // The same refusal for the "already fully unlocked" wording of the rules that read the allocations alone.
            var worded = BtcExitRecord(NewBurn(), 200_000, BtcDest);
            worded.Status = BurnExitStatus.VfxTxCreated;
            worded.SentPlan = plan;
            NoteExitNotSent(worded, $"TX Verify Failed: Bridge exit to BTC allocations invalid: lock {drawn} already fully unlocked");
            Assert.Equal(BurnExitStatus.Pending, worded.Status);

            // A refusal that says "already" while the plan's locks hold their parts and the chain does not hold the burn
            // is no other caster's exit: it fails, as any other refusal does.
            var intact = BtcExitRecord(NewBurn(), 200_000, BtcDest);
            intact.Status = BurnExitStatus.VfxTxCreated;
            intact.SentPlan = new List<PoolUnlockAllocation> { new() { LockId = other, SmartContractUID = vault.Uid, UnlockAmount = 0.002M } };
            NoteExitNotSent(intact, "TX Verify Failed: something already happened");
            Assert.Equal(BurnExitStatus.Failed, intact.Status);

            // The burn another caster's exit took: the chain holds it, so it is handled, whatever the refusal's words.
            var (dupOk, dupWhy) = await Verify(Exit(exited, BtcDest, (other, vault.Uid, 0.002M)), Tip + 1);
            Assert.False(dupOk);
            var duplicate = BtcExitRecord(exited, 200_000, BtcDest);
            duplicate.Status = BurnExitStatus.VfxTxCreated;
            NoteExitNotSent(duplicate, $"TX Verify Failed: {dupWhy}");
            Assert.Equal(BurnExitStatus.Complete, duplicate.Status);
        }
    }
}
