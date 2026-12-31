using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// A vault with two keys whose coins are to move, each with very many small ones. Every other booking of the block frees a coin of the second
        /// key, and every one between them needs the owner's figure: neither key is gone through again for the other's change.
        /// </summary>
        [Fact]
        public async Task BookingsThatFreeACoinBesideAnotherLargeKey_GoThroughNeitherKeyAgain()
        {
            const int pairs = 50, each = 131_100;
            await Start();
            using var bookings = new BookingHeights(); // first: it puts back what it found, after putBack has
            var limits = BudgetHeights();
            var putBack = MarigoldExitRulesFromOne();
            var prior = (Globals.StrictBookingAttestationsHeight, Globals.CanonicalReadsHeight, Globals.DepositMaturityHeight,
                Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height, Globals.WithdrawalWorkInTurnsHeight,
                Globals.CoinWaitsCountedHeight, Globals.SweepsInTurnHeight, Globals.BlockWriteLimitHeight);
            try
            {
                (Globals.StrictBookingAttestationsHeight, Globals.CanonicalReadsHeight, Globals.DepositMaturityHeight,
                    Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height, Globals.WithdrawalWorkInTurnsHeight,
                    Globals.CoinWaitsCountedHeight, Globals.SweepsInTurnHeight, Globals.BlockWriteLimitHeight) = (1, 1, 1, 1, 1, 1, 1, 1, 1);
                BudgetFrom(true);
                var (uid, script) = await VaultOfKeys(2);
                await MineAndReport(Pay(script, 200_000_000));
                await MineAndReport(Pay(script, 200_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, 3 * pairs + 1).Select(_ => (script, 30_000L)).ToArray()));
                var move = VBTCService.BuildS3CVaultMoveTx(uid, Minter.Address, _pool.Select(p => p.Address));
                move.Signature = SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                await ValidThenApply(Tip + 1, move);
                var (old, due) = (BtcAttestStore.FirstScriptRowForVault(uid)!, BtcAttestStore.ScriptRowForVault(uid)!);
                Assert.True(old.RetiredAtVfxHeight > 0 && due.RekeyDueSinceVfxHeight > 0 && old.ScriptHex != due.ScriptHex);

                // Fifty requests are fixed on a coin each, then paid with another one: settling them frees the first.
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
                var block = Enumerable.Range(0, pairs).SelectMany(i => new[]
                {
                    Book(pinned[i], closing[i].GetHash().ToString(), true), Book(ordinary[i], paying[i].GetHash().ToString(), false)
                }).ToArray();
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                BtcAttest19_EscapeTests.SeedCoins(uid, null, 2 * each, i => 580 + i % 10,
                    (coin, i) => (coin.ScriptHex, coin.CreatedInHeight) = (i < each ? old.ScriptHex : due.ScriptHex, 1), tag: "old");
                var held = pinned.Select(r => Row(r, uid).Pins.Single().Inputs.Single()).ToArray();
                Assert.All(held, o => Assert.Equal(due.ScriptHex, BtcAttestStore.Coin(o)!.ScriptHex));
                var free = BtcAttestStore.CoinsByKey(uid).Sum(k => k.FreeCount);
                Assert.InRange(free, 2 * each, 2 * each + 500);

                using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                var visited = BtcAttestStore.FreeCoinsVisitedForTests;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var (taken, reason) = await InPeerBlock(NewKey(), block);
                watch.Stop();
                visited = BtcAttestStore.FreeCoinsVisitedForTests - visited;
                var rows = counts.Documents(BtcAttestStore.Coins);
                Console.WriteLine($"{block.Length} bookings on a vault of {free} free coins under two keys went through {visited} free coins and read {rows} coin rows, {watch.ElapsedMilliseconds} ms");
                Assert.True(taken, reason);
                Assert.All(pinned.Concat(ordinary), r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                Assert.All(held, o => Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(o)!.Status));
                Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: false),
                    BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1));
                // Once for the block's check and once for its apply, and a few for each booking.
                Assert.InRange(visited, 0, 2 * free + 10 * block.Length);
                Assert.InRange(rows, 0, 2 * free + 100 * block.Length);
            }
            finally
            {
                (Globals.StrictBookingAttestationsHeight, Globals.CanonicalReadsHeight, Globals.DepositMaturityHeight,
                    Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height, Globals.WithdrawalWorkInTurnsHeight,
                    Globals.CoinWaitsCountedHeight, Globals.SweepsInTurnHeight, Globals.BlockWriteLimitHeight) = prior;
                putBack();
                RestoreBudgetHeights(limits);
            }
        }
    }
}
