using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class FinalityTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SignedWaits_OnlyAQualifiedPaymentInTheLineBelongsToItsPayee_AfterRestartAndReplay(bool recover) => await AsAValidator(settleInTurns: true, async () =>
        {
            var prior = (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverRulesHeight);
            try
            {
                Globals.BlockWriteLimitHeight = Globals.ReserveRecoverRulesHeight = 600;
                const string recovery = "RRecoveryOfTheseTests";
                void Register()
                {
                    // This fixture starts after the seats were seeded. Restore checks the original start height.
                    DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(
                        new ValidatorSeatRow { Address = ValidatorSeats.SeededMarkerForTests, EnteredAtHeight = Globals.SeatPopulationHeight });
                    var account = StateData.GetSpecificAccountStateTrei(ReserveAddress)!;
                    account.RecoveryAccount = recovery;
                    StateData.GetAccountStateTrei().UpdateSafe(account);
                }
                Register();
                while (Globals.LastBlock.Height < 760) await Next(_clock += Block10Minutes);
                var sent = Enumerable.Range(0, ReserveSettlement.Units + 2).Select(i =>
                {
                    var tx = SentIn(_clock);
                    tx.Nonce += i;
                    tx.Build();
                    return tx;
                }).ToArray();
                await Next(_clock, sent);
                for (var i = 0; i < 10; i++) await Next(_clock += Block10Minutes);
                var later = SentIn(_clock);
                await Next(_clock, later);
                // Two quorums in consecutive blocks. The first qualifies the backlog, the second the later payment.
                while (Globals.LastBlock.Height < 912) await Next(_clock += Block10Minutes);
                _validatorsUp = false;
                while (Globals.LastBlock.Height < 921) await Next(_clock += Block10Minutes);
                await Next(_clock += Block10Minutes, VotesTx(Vote(_seats[0], 89, 90), Vote(_seats[1], 89, 90)));
                var parent = Globals.LastBlock;
                var due = sent.Where(tx => !Settled(tx)).ToArray();
                Assert.Equal(2, due.Length);
                var expected = DateByEveryPair() + Wait;
                Assert.NotNull(expected);

                Transaction Control(object data) => new()
                {
                    FromAddress = ReserveAddress, ToAddress = "Reserve_Base", TransactionType = TransactionType.RESERVE,
                    Timestamp = TimeUtil.GetTime(), Data = JsonConvert.SerializeObject(data), Signature = "signed", Hash = Hex(9001)
                };
                void CheckParent()
                {
                    var cutoff = ReserveSettlement.ParentTime(parent.Height + 1);
                    Assert.Equal(expected, cutoff);
                    Assert.Equal(parent.Height, WorldTrei.GetWorldTreiRecord().ReserveSettledAt);
                    Assert.Equal(expected, WorldTrei.GetWorldTreiRecord().ReserveDueBefore);
                    var held = new ReserveTransactions { TransactionType = TransactionType.VBTC_V2_TRANSFER,
                        Hash = Hex(9002), WaitedForCoins = true, ConfirmTimestamp = due[0].UnlockTime!.Value };
                    Assert.False(ClockRules.CallBackPassed(held, _clock, _clock, parent.Height + 1));
                    Assert.True(StateData.TakesBack(new ReserveRecovery { Height = parent.Height + 1, PayBefore = cutoff }, held));
                    Assert.True(due[0].UnlockTime < cutoff && later.UnlockTime >= cutoff);
                    foreach (var payment in new[] { due[0], later })
                    {
                        var call = Control(new { Function = "CallBack()", payment.Hash });
                        var paidFirst = payment == due[0];
                        var row = ReserveTransactions.GetTransactions(payment.Hash)!;
                        Assert.Equal(ReserveTransactionStatus.Pending, row.ReserveTransactionStatus);
                        Assert.Equal(paidFirst, ClockRules.CallBackPassed(row, _clock, _clock, parent.Height + 1));
                        Assert.Equal(paidFirst, MempoolEvictionUtility.PastItsDeadline(call, _clock));
                        Assert.Equal(paidFirst, ClockRules.ProducerRefusal(call) != null);
                        Assert.Equal(!paidFirst, StateData.TakesBack(new ReserveRecovery { Height = parent.Height + 1, PayBefore = cutoff }, row));
                    }
                }

                Assert.True(later.UnlockTime < parent.Timestamp);
                void Restart()
                {
                    DbContext.CloseDB();
                    DbContext.Initialize();
                    Globals.LastBlock = parent;
                    CheckParent();
                }
                CheckParent();
                Restart();
                Assert.Null(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.BuiltUnderOtherSettings(parent.Height));
                StateTreiStatusService.SetSynced(parent.Height);
                await StateSnapshotService.UpdateCycleAsync(parent.Height, parent.Hash);
                var slot = StateSnapshotService.PickVerifiedSlotForRestore(parent.Height);
                Assert.Equal(parent.Height, slot?.Height);
                var tx = recover ? Control(new { Function = "Recover()", RecoveryAddress = recovery, RecoverySigScript = "s" })
                    : Control(new { Function = "CallBack()", later.Hash });
                // The vote precedes the call. Updating the signed dates here cannot change the call's validity.
                var votes = VotesTx(Vote(_seats[0], 90, 91), Vote(_seats[1], 90, 91), Vote(_seats[3], 90, 91));
                await Next(_clock += Block10Minutes, votes, tx);
                var advanced = DateByEveryPair() + Wait;
                Assert.True(advanced > later.UnlockTime);
                Assert.Equal(advanced, WorldTrei.GetWorldTreiRecord().ReserveDueBefore);
                await Next(_clock += Block10Minutes);
                Assert.All(due, tx => Assert.True(Settled(tx)));
                Assert.Equal(recover ? ReserveTransactionStatus.Recovered : ReserveTransactionStatus.CalledBack,
                    ReserveTransactions.GetTransactions(later.Hash)!.ReserveTransactionStatus);
                var live = Rows();

                Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(_made.Where(b => b.Height > parent.Height), parent.Height));
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(parent.Height));
                Globals.LastBlock = parent;
                CheckParent();
                await StartAnew();
                Register();
                foreach (var block in _made)
                {
                    Assert.True(await StateData.UpdateTreis(block));
                    Assert.True(await ReserveService.SettleDue(block));
                    if (block.Height == parent.Height) Restart();
                }
                Assert.Equal(advanced, WorldTrei.GetWorldTreiRecord().ReserveDueBefore);
                Assert.Equal(live, Rows());
            }
            finally { (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverRulesHeight) = prior; }
        });
    }
}
