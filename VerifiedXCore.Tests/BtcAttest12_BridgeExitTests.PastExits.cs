using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The bridge's exits, redeemed burns, drawn locks and refunds are kept for good. A block that judges, applies, settles,
    /// expires or refunds an exit reads the records of the burns it names, however many the chain has behind it.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ABlocksExits_ReadNoMore_OnAChainWithALongPastOfThem()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 5_000_000);
            var reads = BridgeStoreReads.Open();

            // An exit judged and applied, paid on Bitcoin, one that expires unpaid and is made again, and a refund.
            async Task<List<(string Step, List<BridgeStoreReads.Read> Reads)>> ARound()
            {
                var steps = new List<(string, List<BridgeStoreReads.Read>)>();
                async Task Step(string name, Func<Task> step) => steps.Add((name, await reads.DuringAsync(step)));
                var lockId = await Lock(vault.Uid, 0.004M);
                var burn = NewBurn();
                await Step("exit", () => Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M))));
                await Step("exit again", () => RefusedInBlock(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)), "Duplicate Base burn"));
                await Step("paid", () => SignAndConfirm(Part(burn, vault.Uid).Pins.Last()));
                Assert.True(Record(burn).IsComplete);
                Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
                await Step("refund", () => Mine(Refund(NewBurn(), BelowSmallestExit)));

                var dry = await CreateVault(Tip + 1);
                await Deposit(dry.Script, 1_000_000);
                var waitingLock = await Lock(dry.Uid, 0.004M);
                await Mine(Request(dry.Uid, 0.001M)); // holds the vault's only coin
                var unpaid = NewBurn();
                await Step("exit that waits", () => Mine(Exit(unpaid, BtcDest, (waitingLock, dry.Uid, 0.004M))));
                await Step("expired", () => Apply(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1));
                Assert.StartsWith("FAILED:expired@", Record(unpaid).BtcTxHash);
                await Step("exit made again", () => Mine(Exit(unpaid, BtcDest, (waitingLock, dry.Uid, 0.004M))));
                Assert.False(Record(unpaid).IsFailedRecord);
                return steps;
            }

            var before = await ARound();
            BridgeBurnLookupTests.FillThePast(400, vault.Uid);
            var after = await ARound();
            foreach (var ((step, few), (_, many)) in before.Zip(after))
            {
                var told = $"{step}: {few.Sum(r => r.Records)} records before, {many.Sum(r => r.Records)} with the past.{Environment.NewLine}{string.Join(Environment.NewLine, many)}";
                Assert.True(many.Sum(r => r.Records) <= few.Sum(r => r.Records) + 5, told); // the round before it adds an exit that can still be taken back
                Assert.Contains(many, r => r.Collection == VBTCBridgeBtcExitState.CollectionName); // the step looked its exit up
            }
        }
    }
}
