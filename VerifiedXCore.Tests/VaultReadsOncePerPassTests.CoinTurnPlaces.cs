using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>Where the rounds of coin reads go on in the next block, and what new requests are left to while a vault waits for its turn (BtcWithdrawals.TurnsForCoinReads).</summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// One vault gets another exit in every block, and one behind it in the round has a single exit. Each takes a block's allowance, so the round must go on from where the
        /// last block left it, or the single exit never has its turn. With <paramref name="requests"/>, a vault before both gets a request in every block: the requests' place
        /// does not set the exits' back. The same the other way round, for a single request.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task ARoundGoesOnWhereItWas_WhileAVaultBeforeGetsAnotherRowInEveryBlock(bool exits, bool others)
        {
            const int spent = 800;
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v < 3; v++) vaults.Add(await VaultThatSpent(spent, 60, 100_000));
                vaults = InTheRound(vaults);
                await BeforeARetry(20);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                VaultWithdrawalRow Row(string vault, string name, bool exit) => exit ? AsAnExit(HeldForItsTurn(vault, name, Tip)) : HeldForItsTurn(vault, name, Tip);
                var single = Row(vaults[2], "single", exits);
                BtcAttestStore.SaveWithdrawals(new List<VaultWithdrawalRow> { single }, null);

                for (var i = 0; i < 6; i++)
                {
                    var more = new List<VaultWithdrawalRow> { Row(vaults[1], $"more{i}", exits) };
                    if (others) more.Add(Row(vaults[0], $"other{i}", !exits));
                    BtcAttestStore.SaveWithdrawals(more, null);
                    await Apply(Tip + 1);
                    Assert.Equal(1 + spent, BtcWithdrawals.CoinWaitsReadForTests); // one vault's turn, and no more
                }

                Assert.Equal(VaultWithdrawalState.Pinned, BtcAttestStore.Withdrawal(single.Ref)!.State);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// A vault's turn found no room in the block, though coins could still be read in it. A new request on a vault that spent as many is not read before it: it is held for its
        /// own turn and fixed by one of the next blocks. With nobody waiting its own block fixes it.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(300)]
        [InlineData(TurnsBudget / BtcWithdrawals.PinTryCharge + 100)] // more than a block's page
        public async Task ANewRequest_IsLeftToItsTurn_WhileAVaultWaitsForOne(int waiting)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v < 3; v++) vaults.Add(await VaultThatSpent(8, 40));
                vaults = InTheRound(vaults);
                await BeforeARetry(20);
                if (waiting > 0)
                {
                    for (var n = 0; n < 560; n++) BtcAttestStore.SavePayment(BookingPayment(vaults[1], 5_000 + n, 100, Tip, (BookingAddress(77), 14_000)));
                    BtcAttestStore.SaveWithdrawals(Enumerable.Range(0, waiting).Select(i => HeldForItsTurn(vaults[0], $"old{i}", Tip - 1))
                        .Append(HeldForItsTurn(vaults[1], "one", Tip)).ToList(), null);
                }
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                var request = Request(vaults[2], 10_000, 60);

                await PeerBlock(new[] { request });

                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 9, TurnsAllowance - 1); // there was room left
                var row = Row(request, vaults[2]);
                Assert.Equal(waiting == 0 ? (VaultWithdrawalState.Pinned, (bool?)null) : (VaultWithdrawalState.Waiting, true), (row.State, row.WaitsForCoinReads));
                for (var i = 0; i < 4; i++) await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vaults[2]).State);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }
    }
}
