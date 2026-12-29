using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// After the chain goes back below a block, a Bitcoin payment its key holders signed for a bridge exit confirms. It settles that exit,
    /// once, whatever coins and fee the new chain fixed for it, and an equal withdrawal of the vault is settled once as well. Through the
    /// snapshot restore, the carry's pass, ProcessTxPool, VerifyTX and UpdateTreis, as the node runs them.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The rules a part of an exit is voided, fixed again and failed by, with short waits, and the rule of these tests from <paramref name="height"/>.</summary>
        private sealed class ExitRules : IDisposable
        {
            private readonly (long, long, long, long, long, long, long, long) _prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.SignedPaymentSettlesHeight,
                Globals.SignedExitPaymentSettlesHeight, Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.CoinsInValueOrderHeight);
            public ExitRules(long height = 1)
            {
                (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.SignedPaymentSettlesHeight) = (1, 1, 1, 1);
                (Globals.SignedExitPaymentSettlesHeight, Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.CoinsInValueOrderHeight) = (height, 1, 1, 1);
                Globals.BridgeExitFullReferenceHeight = 1;
                (BtcAttestRules.StuckPinBlocksOverride, BtcAttestRules.ExitReopenBurialBlocksOverride, BtcAttestRules.ExitPartRefundBlocksOverride) = (40, 2, 2);
            }
            public void Dispose()
            {
                (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.SignedPaymentSettlesHeight,
                    Globals.SignedExitPaymentSettlesHeight, Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.CoinsInValueOrderHeight) = _prior;
                (BtcAttestRules.StuckPinBlocksOverride, BtcAttestRules.ExitReopenBurialBlocksOverride, BtcAttestRules.ExitPartRefundBlocksOverride) = (null, null, null);
            }
        }

        /// <summary>The vault's key holders: this node is the first and has its own signing records, the others answer at their addresses, each only for what it signed.</summary>
        private sealed class KeyHolders : HttpMessageHandler
        {
            private readonly BtcAttest12_BridgeExitTests _test;
            private readonly string _prior = Globals.ValidatorAddress;
            private readonly Dictionary<string, V> _at = new();
            private readonly HashSet<(string Txid, string For)> _signed = new();
            public KeyHolders(BtcAttest12_BridgeExitTests test) => _test = test;

            /// <summary>Three of them gave their shares for a transaction of an exit's part, or of a withdrawal.</summary>
            public void Signed(string vault, string burn, VaultPin pin) => SignedFor(vault, BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault), pin);
            public void SignedFor(string vault, string reference, VaultPin pin)
            {
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, pin.Txid, pin.Inputs));
                _signed.Add((pin.Txid, reference));
            }

            /// <summary>They register on the chain the node is on now; the node is one of them from here.</summary>
            public async Task Answer()
            {
                for (var i = 1; i < 3; i++)
                {
                    _at[$"10.0.9.{i}"] = _test.Signers[i];
                    await Apply(Tip + 1, new VfxTx { TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = _test.Signers[i].Address, ToAddress = _test.Signers[i].Address, Hash = $"reg{i}-{Guid.NewGuid():N}",
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = _test.Signers[i].Address, IPAddress = $"10.0.9.{i}", FrostPublicKey = _test.Signers[i].Pub, IsS3C = false }) });
                }
                FrostPeerHttp.ShortHandlerForTests = this;
                Globals.ValidatorAddress = _test.Signers[0].Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = _test.Signers[0].Address, PublicKey = _test.Signers[0].Pub, PrivateKey = "0" + _test.Signers[0].Key.secret.ToString("x") });
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var holder = _at[request.RequestUri!.Host];
                var asked = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                var (vault, txid, what) = ((string)asked["SmartContractUID"]!, (string)asked["Txid"]!, (string)asked["RequestHash"]!);
                if (!_signed.Contains((txid, what))) return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"Success\":false}") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, Signature = Word(vault, txid, what, holder).Signature })) };
            }

            protected override void Dispose(bool disposing)
            {
                FrostPeerHttp.ShortHandlerForTests = null;
                Globals.ValidatorAddress = _prior;
                base.Dispose(disposing);
            }
        }

        private static BtcPaymentBooking.Attestation Word(string vault, string txid, string signedFor, V holder) =>
            new() { ValidatorAddress = holder.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BtcPaymentBookingAttest.Message(vault, txid, signedFor), holder.Key, holder.Pub) };

        /// <summary>A booking of an exit's payment as its holders vouch for it.</summary>
        private VfxTx ExitBooking(string burn, string vault, string txid, string? rate = null, IEnumerable<V>? by = null, string? signedFor = null, string? signedTxid = null) =>
            BtcPaymentBooking.CreateForExit(burn, vault, txid, (by ?? Signers.Take(3)).OrderBy(v => v.Address, StringComparer.Ordinal)
                .Select(v => Word(vault, signedTxid ?? txid, signedFor ?? BtcWithdrawals.ExitSigningReference(Record(burn), vault), v)), rate);

        private static string Told(string burn, string vault)
        {
            var part = Part(burn, vault);
            return $"{part.State} at rate {part.FeeRate}, pins {string.Join(",", part.Pins.Select(p => $"{p.FeeRate}{(p.Dead ? "x" : "")}={p.DestinationSats}"))}, settled by {part.SettledTxid?[..6]}, exit failed {Record(burn).IsFailedRecord}, complete {Record(burn).IsComplete}, why {part.WaitingReason}";
        }

        /// <summary>
        /// The applied blocks as the node stores them: a request on the chain is read from its block. Each under a hash of its own: what the
        /// node keeps of a block by its hash (the validators it names) is another test's otherwise.
        /// </summary>
        private static void StoreBlocks()
        {
            foreach (var block in AppliedBlocks.Where(b => BlockchainData.GetBlockByHeight(b.Height) == null))
            {
                block.Hash = $"b{block.Height}-{Guid.NewGuid():N}";
                BlockchainData.GetBlocks().InsertSafe(block);
            }
            VBTCValidatorRegistry.InvalidateCache();
        }

        /// <summary>One pass of the carry sends one booking, this node proposes it, and it is mined.</summary>
        private async Task<VfxTx> TheCarryBooks()
        {
            StoreBlocks();
            var put = await SignedRequestCarry.ResubmitDueAsync();
            var booking = Assert.Single(TransactionData.GetPool().FindAll().ToList(), x => x.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED);
            Assert.Contains(booking.Hash, put);
            Assert.DoesNotContain(booking.Hash, await SignedRequestCarry.ResubmitDueAsync());      // it waits to be mined
            Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == booking.Hash);
            await Mine(booking);
            TransactionData.GetPool().DeleteAll();
            StoreBlocks();
            return booking;
        }

        private async Task NothingMoreToBook()
        {
            StoreBlocks();
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.DoesNotContain(TransactionData.GetPool().FindAll().ToList(), x => x.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED);
            TransactionData.GetPool().DeleteAll();
        }

        /// <summary>The exit's part is paid by that payment, none of its own transactions can confirm beside it, and it holds no coin.</summary>
        private static void ExitPaidBy(VaultPin payment, string burn, string vault)
        {
            var part = Part(burn, vault);
            Assert.True(part.State == VaultWithdrawalState.Settled, Told(burn, vault));
            Assert.Equal(payment.Txid, part.SettledTxid);
            Assert.All(part.Pins.Where(p => !p.Inputs.Intersect(payment.Inputs).Any()), p => Assert.True(p.Dead));
            Assert.DoesNotContain(BtcAttestStore.CoinsOf(vault), c => c.Status == VaultCoinStatus.Pinned && c.PinnedToRef == part.Ref);
            Assert.True(Record(burn).IsComplete, Told(burn, vault));
        }

        /// <summary>The burn is spent: no other exit of it and no refund is taken, and its lock stays drawn.</summary>
        private async Task TheBurnIsSpent(string burn, string lockId)
        {
            Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);
            var other = await CreateVault(Tip + 1);
            await Deposit(other.Script, 1_000_000);
            var elsewhere = await Lock(other.Uid, 0.004M);
            Assert.False((await Verify(HoldersExit(burn, (elsewhere, other.Uid, 0.004M)), Tip + 1)).Ok);
            Assert.False(VBTCBridgeRefundState.IsBurnRefunded(burn));
        }

        // ── A fee this chain does not have ──────────────────────────────────────────────────────────────────

        /// <summary>The chain raised the exit's fee by its own rule, in blocks a rewind removes; nobody signed that raise, and the new chain has it at the first rate.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(7)]
        public async Task APaymentAtTheChainsOwnRaise_SettlesItsExit(int raises)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                for (var i = 0; i < raises; i++) await AdvanceTo(Looks(Part(burn, vault).Pins.Last().PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
                signed = Part(burn, vault).Pins.Last();
            });
            Assert.Equal(BtcWithdrawals.ExitFeeRate << raises, signed!.FeeRate);
            Assert.Equal(BtcWithdrawals.ExitFeeRate, Assert.Single(Part(burn, vault).Pins).FeeRate);
            holders.Signed(vault, burn, signed);
            await holders.Answer();
            await SignAndConfirm(signed);
            Assert.NotEqual(VaultWithdrawalState.Settled, Part(burn, vault).State);
            Assert.Null(BtcAttestStore.Payment(signed.Txid, vault)!.ClaimedByRef);

            var booking = await TheCarryBooks();
            Assert.Null(JObject.Parse(booking.Data)["Rate"]);
            ExitPaidBy(signed, burn, vault);
            Assert.Contains("already settled exit:", (await Verify(ExitBooking(burn, vault, signed.Txid), Tip + 1)).Why);
            await NothingMoreToBook();
            await AdvanceTo(Looks(Tip + 400));
            ExitPaidBy(signed, burn, vault);
            await TheBurnIsSpent(burn, lockId);
        }

        /// <summary>Below the rule's height such a payment settles nothing, no booking of it is taken, and none is sent.</summary>
        [Fact]
        public async Task BelowTheHeight_NothingIsBookedForAnExit()
        {
            using var rules = new ExitRules(long.MaxValue);
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                await AdvanceTo(Looks(Tip + BtcAttestRules.StuckPinBlocks));
                signed = Part(burn, vault).Pins.Last();
            });
            holders.Signed(vault, burn, signed!);
            await holders.Answer();
            await SignAndConfirm(signed!);
            await NothingMoreToBook();
            var booking = ExitBooking(burn, vault, signed!.Txid);
            await RefusedInBlock(booking, "unknown payment booking version");
            Globals.SignedExitPaymentSettlesHeight = Tip + 2;
            await RefusedInBlock(booking, "unknown payment booking version");
            await Apply(Tip + 1, booking);                                                          // a block that carries it anyway
            Assert.NotEqual(VaultWithdrawalState.Settled, Part(burn, vault).State);
            await Mine(booking);                                                                    // at the height
            ExitPaidBy(signed, burn, vault);
        }

        // ── A fee rate the holder asked for ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// The holder asked for 50 and 60 sat/vB, and the rewind removed that and the exit. The exit is back on two coins, where it cannot bear
        /// 60, before the rate this node put back: 60 is recorded and the exit keeps its first transaction. The payment signed at
        /// either rate is booked for it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ThePaymentOfAnExitThatIsBackOnOtherCoinsBeforeItsRate_IsBookedForIt(bool atTheHigherRate)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            foreach (var _ in new int[2]) await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 250_000);
            Globals.ExitMinPayoutHeight = Tip + 1;
            var data = JObject.Parse(HoldersExit(burn, (lockId, vault, 0.004M)).Data);
            data["MinPayoutSats"] = 389_000;
            var exit = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                foreach (var rate in atTheHigherRate ? new[] { 50, 60 } : new[] { 60, 50 }.Reverse())
                {
                    await Mine(Control(burn, BtcWithdrawals.RateAction, rate));
                    if (rate == (atTheHigherRate ? 60 : 50)) signed = Part(burn, vault).Pins.Last();
                }
            });
            Assert.Equal((atTheHigherRate ? 60 : 50, 1), (signed!.FeeRate, signed.Inputs.Count));
            await Mine(Request(vault, 0.009M));                                                     // holds the coin the exit had
            var rateBack = TransactionData.GetPool().FindOne(x => x.Hash == Assert.Single(SignedRequestCarry.ResubmitDueAsync().Result))!;
            Assert.Equal(60, BtcWithdrawals.ParseExitControl(rateBack.Data, Tip)!.FeeRate);          // the exit waits for it
            await Mine(exit);
            await Mine(rateBack);
            TransactionData.GetPool().DeleteAll();
            Assert.Equal((BtcWithdrawals.ExitFeeRate, 2), (Assert.Single(Part(burn, vault).Pins).FeeRate, Part(burn, vault).Pins[0].Inputs.Count));

            holders.Signed(vault, burn, signed);
            await holders.Answer();
            await SignAndConfirm(signed);
            Assert.NotEqual(VaultWithdrawalState.Settled, Part(burn, vault).State);
            await TheCarryBooks();
            ExitPaidBy(signed, burn, vault);
            await NothingMoreToBook();
            Assert.Empty(HeldExits());
        }

        /// <summary>
        /// The exit is back at a rate it cannot bear on the coins that are left, and waits. Its holder cancels it. No node that holds it takes
        /// that, so the payment signed before the rewind settles it, and nothing is given back.
        /// </summary>
        [Fact]
        public async Task AnExitThatWaitsAtTheRateItWasSignedAt_IsNotCancelled_AndItsPaymentSettlesIt()
        {
            using var node = new Carrying(this);
            var (vault, burn, exit, signed) = await AnExitRemovedWithItsRates(ratesFirst: false, 50, 2_200);
            Assert.Equal(new long[] { 2_200 }, await node.Pass());
            await Mine(Request(vault, 0.009M));                                                     // holds the coin the exit had
            await Mine(exit);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);
            var cancel = Control(burn, BtcWithdrawals.CancelAction);
            Assert.Contains("does not take its cancellation", MempoolEvictionUtility.SenderLimitRefusal(cancel));
            TransactionData.GetPool().Insert(cancel);
            Assert.Empty(await TransactionData.ProcessTxPool());
            TransactionData.GetPool().DeleteAll();
            await SignAndConfirm(signed);
            Assert.Equal((VaultWithdrawalState.Settled, signed.Txid, true), (Part(burn, vault).State, Part(burn, vault).SettledTxid, Record(burn).IsComplete));
            await node.Pass();
            Assert.Empty(SignedRequestCarry.Held());
            Assert.False((await Verify(cancel, Tip + 1)).Ok);
        }

        /// <summary>
        /// Only one of the exit's two parts could bear the rate, so it waits here until the exit is back. The payment signed at it is reported
        /// before it is: the booking brings the rate along, as its holder signed it.
        /// </summary>
        [Fact]
        public async Task APaymentAtARateThatStillWaits_IsBookedWithThatRate()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, small, burn, exit) = await AHoldersBurnOnTwoVaults(0.0005M, Signers);
            VaultPin? signed = null, others = null;
            var rate = (long)1_500;                                                                 // more than the chain's own raises reach
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(Control(burn, BtcWithdrawals.RateAction, rate));
                (signed, others) = (Part(burn, vault).Pins.Last(), Part(burn, small.Uid).Pins.Single());
            });
            Assert.Equal(rate, signed!.FeeRate);
            await Mine(exit);
            holders.Signed(vault, burn, signed);
            await holders.Answer();
            await SignAndConfirm(signed);
            Assert.NotEqual(VaultWithdrawalState.Settled, Part(burn, vault).State);
            await RefusedInBlock(ExitBooking(burn, vault, signed.Txid), "more than the");
            var booking = await TheCarryBooks();
            Assert.Equal(rate, BtcWithdrawals.ParseExitControl((string)JObject.Parse(booking.Data)["Rate"]!, Tip)!.FeeRate);
            Assert.Equal((VaultWithdrawalState.Settled, signed.Txid), (Part(burn, vault).State, Part(burn, vault).SettledTxid));
            await SignAndConfirm(others!);
            Assert.True(Record(burn).IsComplete, Told(burn, small.Uid));
        }

        /// <summary>
        /// A second rewind removes the booking, and with it the rate it carried, which may be the only trace of what the holder signed. Every
        /// node holds that rate, and the payment is booked again.
        /// </summary>
        [Fact]
        public async Task ABookingASecondRewindRemoves_IsMadeAgain_WithTheRateItCarried()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var rate = Control(burn, BtcWithdrawals.RateAction, 1_500);
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(rate);
                signed = Part(burn, vault).Pins.Last();
            });
            holders.Signed(vault, burn, signed!);
            DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName).DeleteAll();        // a node that came later
            await Mine(exit);
            await SignAndConfirm(signed!);
            await ARestoreRemoves(async () =>
            {
                await Mine(ExitBooking(burn, vault, signed!.Txid, rate.Data));
                ExitPaidBy(signed, burn, vault);
            });
            Assert.NotEqual(VaultWithdrawalState.Settled, Part(burn, vault).State);
            Assert.Equal(1_500, BtcWithdrawals.ParseExitControl(HeldTransaction(Assert.Single(HeldRates())).Data, Tip)!.FeeRate);
            await holders.Answer();
            Assert.NotNull(JObject.Parse((await TheCarryBooks()).Data)["Rate"]);
            ExitPaidBy(signed!, burn, vault);
            await NothingMoreToBook();
            Assert.Empty(SignedRequestCarry.Held());
        }

        // ── Equal amounts ───────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A withdrawal and an exit of one vault pay the same address the same amount; a rewind removes both, and the one whose payment is not
        /// reported yet comes back first and is taken for paid by it. Each ends settled once when the other payment confirms: by the chain alone
        /// where that one was fixed here for the first, and by its holders' word where it was not.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task AnExitAndAnEqualWithdrawal_AreEachSettledOnce(bool theExitsPaymentFirst, bool fixedHere)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: theExitsPaymentFirst ? 12 : 8);            // so that each has transactions of its own
            VaultPin? exits = null, withdrawals = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(theExitsPaymentFirst ? request : exit);
                await Mine(theExitsPaymentFirst ? exit : request);
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
            });
            Assert.Empty(exits!.Inputs.Intersect(withdrawals!.Inputs));
            holders.Signed(vault, burn, exits);
            holders.SignedFor(vault, request.Hash, withdrawals);
            await holders.Answer();
            // The least coin that covers it: the first one back is fixed on this one, or on the coin its payment spends.
            var (first, second) = theExitsPaymentFirst ? (exits, withdrawals) : (withdrawals, exits);
            if (!fixedHere) await Deposit(script, 450_000);
            await Mine(theExitsPaymentFirst ? request : exit);
            Assert.Equal(fixedHere, (theExitsPaymentFirst ? WithdrawalRow(request, vault) : Part(burn, vault)).Pins.Any(p => p.Txid == second.Txid));
            await SignAndConfirm(first);
            await Mine(theExitsPaymentFirst ? exit : request);
            var wrong = theExitsPaymentFirst ? WithdrawalRow(request, vault) : Part(burn, vault);
            Assert.True(wrong.SettledTxid == first.Txid, $"exit {Told(burn, vault)}; withdrawal {WithdrawalRow(request, vault).State}; first pins {string.Join(",", wrong.Pins.Select(p => p.Txid[..6]))} of {first.Txid[..6]}, {second.Txid[..6]}");
            await NothingMoreToBook();

            await SignAndConfirm(second);
            var open = theExitsPaymentFirst ? Part(burn, vault) : WithdrawalRow(request, vault);
            if (open.State != VaultWithdrawalState.Settled) await TheCarryBooks();
            Assert.Equal(new[] { exits.Txid, withdrawals.Txid }.OrderBy(t => t), new[] { Part(burn, vault).SettledTxid!, WithdrawalRow(request, vault).SettledTxid! }.OrderBy(t => t));
            Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (Part(burn, vault).State, WithdrawalRow(request, vault).State));
            Assert.True(Record(burn).IsComplete);
            await NothingMoreToBook();
            await TheBurnIsSpent(burn, lockId);
        }

        /// <summary>Another transaction of the vault, to itself, confirms on those coins.</summary>
        private async Task SpentElsewhere(string vault, IEnumerable<string> coins)
        {
            var held = BtcAttestStore.CoinsAt(coins);
            var tx = Network.Main.CreateTransaction();
            foreach (var coin in held.Keys) tx.Inputs.Add(new OutPoint(uint256.Parse(coin.Split(':')[0]), int.Parse(coin.Split(':')[1])));
            tx.Outputs.Add(Money.Satoshis(held.Values.Sum(c => c.ValueSats) - 500), NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex));
            await Report(_btc.Mine(tx));
            Assert.All(BtcAttestStore.CoinsAt(coins).Values, c => Assert.Equal((VaultCoinStatus.Spent, tx.GetHash().ToString()), (c.Status, c.SpentByTxid)));
        }

        /// <summary>
        /// The payment of one settled the other, and nobody has signed the other's own. The first is then owed a payment, so its new
        /// transaction is signed; where this holder signed the other's payment, that one settles the first once it confirms, and nothing else is
        /// signed beside it while it can.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task TheOneOwedAPayment_IsSignedForAgain_OnlyWhereTheOthersCannotPayIt(bool theExitIsOwed, bool othersIsSigned)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: theExitIsOwed ? 12 : 8);
            VaultPin? exits = null, withdrawals = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(request);
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
            });
            var reference = BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault);
            var (first, second) = theExitIsOwed ? (exits!, withdrawals!) : (withdrawals!, exits!);
            var (owed, other) = theExitIsOwed ? (reference, request.Hash) : (request.Hash, reference);
            holders.SignedFor(vault, owed, first);
            if (othersIsSigned) holders.SignedFor(vault, other, second);
            await holders.Answer();
            await Deposit(script, 5_000_000);
            await Mine(theExitIsOwed ? request : exit);
            await SignAndConfirm(first);
            Assert.Equal(first.Txid, (theExitIsOwed ? WithdrawalRow(request, vault) : Part(burn, vault)).SettledTxid);
            await Mine(theExitIsOwed ? exit : request);
            var pin = (theExitIsOwed ? Part(burn, vault) : WithdrawalRow(request, vault)).Pins.Last();
            Assert.Empty(pin.Inputs.Intersect(first.Inputs.Concat(second.Inputs)));                  // both could confirm

            if (!theExitIsOwed) Assert.Equal(othersIsSigned, SignedRequestCarry.MayStillPay(owed, vault));
            var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, owed, pin.Txid, pin.Inputs);
            Assert.True(signs == !othersIsSigned, why);
            if (othersIsSigned)
            {
                Assert.Contains(second.Txid, why);
                await SpentElsewhere(vault, second.Inputs);                                              // Bitcoin took another transaction in its place
                (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, owed, pin.Txid, pin.Inputs);
                Assert.True(signs, why);
                Assert.False(SignedRequestCarry.MayStillPay(owed, vault));
            }
            await SignAndConfirm(pin);
            Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (Part(burn, vault).State, WithdrawalRow(request, vault).State));
            Assert.Equal(new[] { first.Txid, pin.Txid }.OrderBy(t => t), new[] { Part(burn, vault).SettledTxid!, WithdrawalRow(request, vault).SettledTxid! }.OrderBy(t => t));
            await NothingMoreToBook();
        }
    }
}
