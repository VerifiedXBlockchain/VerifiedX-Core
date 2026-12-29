using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What BlockWriteLimit counts a transaction for is no less than the state rows it writes, for the kinds BlockWriteLimitRowsTests cannot make by
    /// hand: scenarios of other tests are run as they are, and the state is read before and after each transaction in them. Not among them: the
    /// votes on a cancellation, which no block takes for a vault with attested deposits, and shielded transactions, limited by their number.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockWriteLimitScenarioTests
    {
        private readonly ITestOutputHelper _out;
        public BlockWriteLimitScenarioTests(ITestOutputHelper output) => _out = output;

        /// <summary>Counts, for every transaction applied until it is disposed, its units and the rows of the state changed from its start to the next one's.</summary>
        private sealed class Watch : IDisposable
        {
            private Transaction? _tx;
            private long _units;
            private Dictionary<(string, string), (string Text, long Units)> _before = new();
            public readonly List<(TransactionType Type, long Units, long Rows, string Which)> Seen = new();

            public Watch()
            {
                StateData.TxApplyForTests = tx => { Close(); (_tx, _units, _before) = (tx, new BlockWriteLimit.RowSizes(tx.Height).UnitsOf(tx), BlockWriteLimitRowsTests.State()); };
                StateData.ApplyStepForTests = _ => Close();
            }

            /// <summary>Ends the transaction applied last. The last of a block has what the block's end writes counted with it.</summary>
            public void Close()
            {
                if (_tx == null) return;
                var after = BlockWriteLimitRowsTests.State();
                var rows = after.Where(r => !_before.TryGetValue(r.Key, out var was) || was.Text != r.Value.Text).Select(r => (r.Key.Item1, r.Value.Units)).Concat(_before.Keys.Except(after.Keys).Select(k => (k.Item1, 1L))).ToList();
                Seen.Add((_tx.TransactionType, _units, rows.Sum(r => r.Item2), string.Join(", ", rows.GroupBy(r => r.Item1).Select(g => $"{g.Key} {g.Count()}"))));
                _tx = null;
            }

            public void Dispose() => (StateData.TxApplyForTests, StateData.ApplyStepForTests) = (null, null);
        }

        [Theory]
        [InlineData(typeof(BtcAttest16_AccountingIdentityTests), nameof(BtcAttest16_AccountingIdentityTests.EveryKindOfStep_OnceInAFixedOrder_KeepsTheIdentity), TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_BTC_REPORT)]
        [InlineData(typeof(BtcAttest11_LegacyFreezeTests), nameof(BtcAttest11_LegacyFreezeTests.BetweenTheRecordingAndTheEnforcementHeights_AnOlderVaultsWithdrawalsWorkAsBefore_AndFromTheLatterAnOpenOneIsLeftAsItIs), TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE)]
        [InlineData(typeof(BtcAttest13_FeeBumpTests), nameof(BtcAttest13_FeeBumpTests.TheRequester_RaisesTheFee_TheReplacementSpendsTheSameCoins_AndCompletesTheWithdrawal), TransactionType.VBTC_V2_COIN_PIN)]
        [InlineData(typeof(BtcAttest17_DeepReorgTests), nameof(BtcAttest17_DeepReorgTests.ACompletedBridgeExit_IsOpenAgain_AndCompletedAgain_WithTheOwnerChargedOnceThroughout), TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, TransactionType.VBTC_V2_BTC_REPORT, TransactionType.VBTC_V2_BTC_REORG)]
        [InlineData(typeof(BtcAttest12_BridgeExitTests), nameof(BtcAttest12_BridgeExitTests.ACancelAfterTheExit_WhileNothingCanBeSigned_ClosesItsParts_RestoresItsLocks_AndIsRefunded), TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)]
        [InlineData(typeof(BtcAttest12_BridgeExitTests), nameof(BtcAttest12_BridgeExitTests.ABurnWhoseRefundWaits_IsRefundedOnceItsHolderCancelsItsExit), TransactionType.VBTC_V2_BURN_ATTESTATION)]
        [InlineData(typeof(BtcAttest12_BridgeExitTests), nameof(BtcAttest12_BridgeExitTests.AnOlderExitCompletedAndFailedInOneBlock_LeavesItsPaidLocksSpent), TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE)]
        [InlineData(typeof(BtcAttest12_BridgeExitTests), nameof(BtcAttest12_BridgeExitTests.AFailedOlderExit_LeavesItsLocksInUse_AndEarlierFailuresAreGivenBackAtTheHeight), TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL)]
        [InlineData(typeof(BtcAttest12_BridgeExitTests), nameof(BtcAttest12_BridgeExitTests.FromTheHeight_ALockAnOpenExitDrew_IsNotGivenAnotherExitsGiveBack_AndThePoolIsWhole), TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)]
        [InlineData(typeof(BtcAttest21_VaultRekeyTests), nameof(BtcAttest21_VaultRekeyTests.MovesOneAfterTheOther_GoBackEachForItsOwnKey), TransactionType.VBTC_V2_S3C_VAULT_MOVE, TransactionType.VBTC_V2_VAULT_REKEY)]
        [InlineData(typeof(BtcAttest23_PaymentAttributionTests), nameof(BtcAttest23_PaymentAttributionTests.ABooking_IsRefusedWhileItsRequesterHoldsLessThanTheRequest_AndBookedOnceItHoldsIt), TransactionType.VBTC_V2_PAYMENT_BOOKED)]
        [InlineData(typeof(BtcAttest27_AttestationOutageTests), nameof(BtcAttest27_AttestationOutageTests.SeatsThatWithholdReportSignatures_AreSuspendedAfterTheOutage_AndTheRestMineTheReport), TransactionType.VBTC_V2_BTC_STALLED_REPORT)]
        [InlineData(typeof(FinalityTests), nameof(FinalityTests.TwoThirdsOfTheSeats_JustifyACheckpoint_AndTheNextOne_FinalizesIt), TransactionType.FINALITY_VOTES)]
        [InlineData(typeof(SlashingEvidenceTests), nameof(SlashingEvidenceTests.SeventeenOffencesInOneBlock_RecordSixteen), TransactionType.VALIDATOR_EVIDENCE)]
        [InlineData(typeof(ValidatorSeatsTests), nameof(ValidatorSeatsTests.ASeatThatExitsOrDeclaresS3C_LeavesFromAChangePoint_OneAChangePointAtThisSize), TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_EXIT)]
        public async Task WhatAScenarioWrites_IsNoMoreRowsThanItCountsFor(Type of, string scenario, params TransactionType[] kinds)
        {
            var test = of.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(of)! : Activator.CreateInstance(of, _out)!;
            var watch = new Watch();
            try
            {
                if (of.GetMethod(scenario)!.Invoke(test, null) is Task run) await run;
                watch.Close();
            }
            finally
            {
                watch.Dispose();
                (test as IDisposable)?.Dispose();
            }
            foreach (var kind in kinds)
            {
                var seen = watch.Seen.Where(s => s.Type == kind).ToList();
                foreach (var (_, units, rows, which) in seen) _out.WriteLine($"{kind,-38} {units,5} units, {rows,3} rows: {which}");
                Assert.Contains(seen, s => s.Rows > 0);
                Assert.All(seen, s => Assert.True(s.Units >= s.Rows, $"{kind} counts for {s.Units} and wrote {s.Rows}: {s.Which}"));
            }
        }
    }
}
