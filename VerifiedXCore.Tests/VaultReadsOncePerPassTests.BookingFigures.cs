using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BookingsUseTheSameFiguresUntilTheCoinsKeysFixedRowsOrLocksChange(bool refunded)
        {
            var fees = Globals.VaultFeesBookedHeight;
            var limits = BudgetHeights();
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.VaultFeesBookedHeight = 1;
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                var requests = Enumerable.Range(0, 10).Select(_ => Request(uid, 15_000, 10)).ToArray();
                if (refunded)
                {
                    await ValidThenApply(Next(retry: false), requests);
                    await ValidThenApply(Next(retry: false), requests.Select(r => Cancel(Minter, uid, r.Hash)).ToArray());
                    Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Cancelled, Row(r, uid).State));
                }
                await MineAndReport(Pay(null, Enumerable.Range(0, 10).Select(_ => (vault.Script, 20_000L)).ToArray()));
                var coins = BtcAttestStore.FreeCoinsOf(uid);
                Assert.Equal(10, coins.Count);
                var payments = coins.Select(coin => Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
                await MineAndReport(payments);
                var second = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var bookings = requests.Select((request, i) =>
                {
                    var txid = payments[i].GetHash().ToString();
                    var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                    return BtcPaymentBooking.Create(request, uid, txid, Signers.Take(3).Select(v => new BtcPaymentBooking.Attestation
                    {
                        ValidatorAddress = v.Address,
                        Signature = SignatureService.CreateSignature(message, v.Key, v.Pub),
                    }), onChain: refunded);
                }).ToArray();
                using (StateWriteContext.WritingAt(Tip))
                {
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        SmartContractUID = uid, ScriptHex = OutputKey(42), Generation = -1, RetiredAtVfxHeight = Tip
                    });
                }
                var height = Next(retry: false);
                using (VaultFigureReads.Open())
                    foreach (var tx in bookings)
                    {
                        var (ok, why) = await Verify(tx, height);
                        Assert.True(ok, why);
                    }

                var reads = new List<long>();
                long afterCheck = 0;
                BtcPaymentBooking.BeforeApplyCheckForTests = () =>
                {
                    int i = reads.Count;
                    // Between checks the block ran the real booking, including its debit and settlement.
                    if (i > 0) Assert.Equal(afterCheck, VaultFigureReads.ReadsInScope);
                    if (i == 2)
                        BtcAttestStore.SaveCoin(new VaultCoinRow
                        {
                            Outpoint = BtcAttestStore.OutpointKey(99.ToString("x64"), 0), SmartContractUID = uid,
                            ValueSats = 150_000, ScriptHex = OutputKey(42), Status = VaultCoinStatus.Unspent,
                            CreatedInHeight = BtcAttestStore.GetMeta()!.EventsThroughHeight, CreditedAtVfxHeight = height,
                            RequiredDepthAtCredit = BtcDepositMaturity.MostRequired
                        }, null);
                    if (i == 4)
                        BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                        {
                            Ref = "fixed", SmartContractUID = uid, State = VaultWithdrawalState.Pinned, Requester = Minter.Address
                        });
                    if (i == 6)
                        Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new Transaction
                        {
                            FromAddress = Minter.Address, Hash = new string('3', 64), Height = height
                        }, uid, "booking-lock", 0.0006m, 60_000, "dest", height));
                    if (i == 8)
                    {
                        var key = BtcAttestStore.ScriptRow(OutputKey(42))!;
                        key.StrandedSinceVfxHeight = height;
                        BtcAttestStore.SaveScript(key);
                    }

                    Assert.True(BtcPaymentBooking.TryParse(bookings[i].Data, out var booking, out var error), error);
                    var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                    decimal Balance() => VBTCService.AttestedOwnerSpendable(state, Minter.Address, height);
                    string? Check() => BtcPaymentBooking.Refusal(booking!, height, out _);
                    var earlier = VaultFigureReads.ReadsInScope;
                    BtcDepositMaturity.YoungSats(second);
                    BtcWithdrawals.SweepFeesAhead(second, null, height);
                    if (i % 2 == 1) Assert.Equal(earlier, VaultFigureReads.ReadsInScope);
                    var before = VaultFigureReads.ReadsInScope;
                    var answer = (Balance(), Check());
                    reads.Add(VaultFigureReads.ReadsInScope - before);
                    VaultFigureReads.OffForTests = true;
                    try { Assert.Equal((Balance(), Check()), answer); }
                    finally { VaultFigureReads.OffForTests = false; }
                    Assert.Null(answer.Item2);
                    afterCheck = VaultFigureReads.ReadsInScope;
                };
                await Apply(height, bookings);
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                // The first takes the young sats the block's check read just before. The figures around them are read in each pass.
                Assert.Equal(new long[] { 2, 0, 3, 0, 1, 0, 1, 0, 3, 0 }, reads);
            }
            finally
            {
                BtcPaymentBooking.BeforeApplyCheckForTests = null;
                Globals.VaultFeesBookedHeight = fees;
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }
    }
}
