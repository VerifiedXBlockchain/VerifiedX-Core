using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task BookingsThatReleaseCoins_ChangeTheNextGroupWithoutReadingTheKeyAgain()
        {
            const int pairs = 50, free = 25_000;
            await Start();
            using var bookings = new BookingHeights(); // first: it puts back what it found, after putBack has
            var limits = BudgetHeights();
            var putBack = MarigoldExitRulesFromOne();
            var clock = TransactionData.ProposalMilliseconds;
            var prior = (Globals.StrictBookingAttestationsHeight, Globals.CanonicalReadsHeight, Globals.DepositMaturityHeight,
                Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height, Globals.WithdrawalWorkInTurnsHeight,
                Globals.CoinWaitsCountedHeight, Globals.SweepsInTurnHeight, Globals.BlockWriteLimitHeight);
            try
            {
                (Globals.StrictBookingAttestationsHeight, Globals.CanonicalReadsHeight, Globals.DepositMaturityHeight,
                    Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height, Globals.WithdrawalWorkInTurnsHeight,
                    Globals.CoinWaitsCountedHeight, Globals.SweepsInTurnHeight, Globals.BlockWriteLimitHeight) = (1, 1, 1, 1, 1, 1, 1, 1, 1);
                BudgetFrom(true);
                var (uid, script) = await VaultOfKeys(1);
                await MineAndReport(Pay(script, 200_000_000));
                await MineAndReport(Pay(script, 200_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, 3 * pairs + 1).Select(_ => (script, 30_000L)).ToArray()));
                var move = VBTCService.BuildS3CVaultMoveTx(uid, Minter.Address, _pool.Select(p => p.Address));
                move.Signature = SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                await ValidThenApply(Tip + 1, move);

                // Every other booking pays an already fixed request with different inputs.
                var address = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.Main);
                var pinned = Enumerable.Range(0, pairs).Select(_ => Request(uid, 25_000, 10, address.ToString())).ToArray();
                await ValidThenApply(Next(retry: false), pinned);
                Assert.All(pinned, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, uid).State));
                var ordinary = Enumerable.Range(0, pairs).Select(_ => Request(uid, 15_000, 10)).ToArray();
                var coins = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 30_000).ToList();
                var closing = coins.Take(pairs).Select(c => Spending(c, (address.ScriptPubKey, 19_200L), (script, 5_000L))).ToArray();
                var paying = coins.Skip(pairs).Take(pairs).Select(c => Spending(c, (Destination, 14_000L), (script, 15_000L))).ToArray();
                await MineAndReport(closing.Concat(paying).ToArray());
                VfxTx Book(VfxTx request, string txid, bool onChain)
                {
                    var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                    return BtcPaymentBooking.Create(request, uid, txid, _pool.Select(v => new BtcPaymentBooking.Attestation
                    {
                        ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(message, v.Key, v.Pub)
                    }), onChain, onChain ? RaiseFee(Minter, uid, request.Hash, 40) : null);
                }
                var wanted = Enumerable.Range(0, pairs).SelectMany(i => new[]
                {
                    Book(pinned[i], closing[i].GetHash().ToString(), true), Book(ordinary[i], paying[i].GetHash().ToString(), false)
                }).ToArray();
                BtcAttest19_EscapeTests.SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, free,
                    i => 5_000 + i % 100, (coin, _) => coin.CreatedInHeight = 1, tag: "old");
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var from = TimeUtil.GetTime() - wanted.Length;
                for (var i = 0; i < wanted.Length; i++)
                {
                    wanted[i].Timestamp = from + i;
                    wanted[i].Build();
                }
                var arrived = wanted.OrderBy(t => t.Hash, StringComparer.Ordinal).ToArray();
                foreach (var tx in arrived)
                {
                    var (ok, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                }

                // Each side starts cold. Measure the rows read as well as the free coins grouped in memory.
                TransactionData.ProposalMilliseconds = () => 1;
                using var producer = CountedAttestStore.Install();
                long visited = BtcAttestStore.FreeCoinsVisitedForTests;
                var chosen = await ThroughThePool(arrived);
                var order = chosen.Where(t => t.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED)
                    .Select(tx => Array.FindIndex(wanted, t => t.Hash == tx.Hash)).ToArray();
                // A producer can give individual places to another sender. The peer gets exactly its choice.
                Assert.Equal(Enumerable.Range(0, wanted.Length), order.OrderBy(i => i));
                Assert.True(order.Zip(order.Skip(1)).Count(pair => pair.First % 2 == 0 && pair.Second % 2 == 1) >= 40);
                void Check(string step, CountedAttestStore counts)
                {
                    var rows = counts.Documents(BtcAttestStore.Coins);
                    var walked = BtcAttestStore.FreeCoinsVisitedForTests - visited;
                    Console.WriteLine($"{step} read {rows} coin rows and visited {walked} free coins");
                    Assert.InRange(rows, 0, free * 2);
                    Assert.InRange(walked, free, free + 1_000);
                }
                Check("Producer", producer);
                using var peer = CountedAttestStore.Install();
                visited = BtcAttestStore.FreeCoinsVisitedForTests;
                var (taken, reason) = await InPeerBlock(NewKey(), chosen.ToArray());
                Assert.True(taken, reason);
                Check("Peer", peer);
                Assert.All(pinned.Concat(ordinary), r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: false),
                    BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1));
            }
            finally
            {
                TransactionData.ProposalMilliseconds = clock;
                (Globals.StrictBookingAttestationsHeight, Globals.CanonicalReadsHeight, Globals.DepositMaturityHeight,
                    Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height, Globals.WithdrawalWorkInTurnsHeight,
                    Globals.CoinWaitsCountedHeight, Globals.SweepsInTurnHeight, Globals.BlockWriteLimitHeight) = prior;
                putBack();
                RestoreBudgetHeights(limits);
            }
        }
    }
}
