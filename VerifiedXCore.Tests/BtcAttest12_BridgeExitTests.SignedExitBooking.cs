using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Nethereum.Signer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a booking of a bridge exit's payment has to show: as many key holders as sign for the vault, a payment to the exit's
    /// destination for its amount, and a fee no higher than the chain's own raises could have reached. And what it leaves alone.
    /// Through VerifyTX, the block's rules and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static string DestinationScript()
        {
            Assert.True(BtcCanonicalWithdrawal.TryDestinationScript(BtcDest, out var script));
            return script;
        }

        /// <summary>An exit on a vault with two coins, and a payment of it at that fee on the coin this chain did not fix it on, confirmed and kept for nothing open.</summary>
        private async Task<(string Vault, string LockId, string Burn, string Txid)> AnExitPaidOnAnotherCoin(long feeSats, long leastSats = 0, long inputs = 1)
        {
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            for (var i = 0; i < inputs; i++) await Deposit(script, 900_000 + i);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            if (leastSats > 0)
            {
                Globals.ExitMinPayoutHeight = Tip + 1;
                var data = JObject.Parse(exit.Data);
                data["MinPayoutSats"] = leastSats;
                exit = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
            }
            await Mine(exit);
            var free = BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Unspent).Take((int)inputs).ToList();
            Assert.Equal(inputs, free.Count);
            var tx = Pay(free.Select(c => new OutPoint(uint256.Parse(c.Outpoint.Split(':')[0]), int.Parse(c.Outpoint.Split(':')[1]))).ToArray(),
                (NBitcoin.Script.FromHex(DestinationScript()), 400_000 - feeSats), (script, free.Sum(c => c.ValueSats) - 400_000));
            await Report(_btc.Mine(tx));
            Assert.Null(BtcAttestStore.Payment(tx.GetHash().ToString(), vault)!.ClaimedByRef);
            return (vault, lockId, burn, tx.GetHash().ToString());
        }

        /// <summary>A booking names its payment in the chain's own letters: another spelling would be another booking of it, waiting beside it.</summary>
        [Fact]
        public async Task ABookingThatSpellsItsPaymentOtherwise_IsRefused()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000);
            var data = JObject.Parse(ExitBooking(burn, vault, paid).Data);
            (data["Txid"], data["PaymentId"]) = (paid.ToUpperInvariant(), VaultPaymentRow.IdOf(paid.ToUpperInvariant(), vault));
            var (ok, why) = await Verify(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, data.ToString(Formatting.None)), Tip + 1);
            Assert.False(ok);
            Assert.Contains("names its payment as the chain does", why);
            Assert.True((await Verify(ExitBooking(burn, vault, paid), Tip + 1)).Ok);
        }

        /// <summary>A second payment of a paid exit is matched to the vault's open rows: its figures are read as often for sixty of them as for one.</summary>
        [Fact]
        public async Task TheOneOwedAPaymentInstead_IsFoundWithTheVaultsFiguresReadOnce()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var shared = new Heights().At(1, nameof(Globals.VaultShortfallSharedFromStartHeight));
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 950_000);
            var coin = BtcAttestStore.CoinsOf(vault).First(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats == 950_000).Outpoint.Split(':');
            var second = Pay(new[] { new OutPoint(uint256.Parse(coin[0]), int.Parse(coin[1])) }, (NBitcoin.Script.FromHex(DestinationScript()), 395_000), (script, 550_000));
            await Report(_btc.Mine(second));
            await Mine(ExitBooking(burn, vault, paid));
            var booking = ExitBooking(burn, vault, second.GetHash().ToString());
            using var counts = CountedAttestStore.Install();
            async Task<(long Figures, long Rows)> ReadsWith(int open, bool smallAmount = false)
            {
                for (var i = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting).Count; i < open; i++)
                {
                    var row = JsonConvert.DeserializeObject<VaultWithdrawalRow>(JsonConvert.SerializeObject(Part(burn, vault)))!;
                    (row.Ref, row.State, row.Pins, row.SettledTxid, row.MinPayoutShareSats) = ($"{i:D6}|{vault}", VaultWithdrawalState.Waiting, new(), null, 399_999); // which that payment does not reach
                    if (smallAmount) (row.MinPayoutShareSats, row.AmountSats) = (0, 390_000);
                    BtcAttestStore.SaveWithdrawal(row);
                }
                await Verify(booking, Tip + 1);
                var reads = BtcWithdrawals.OwnerFigureReads;
                var rows = counts.Documents(BtcAttestStore.Withdrawals);
                var (ok, why) = await Verify(booking, Tip + 1);
                var read = (BtcWithdrawals.OwnerFigureReads - reads, counts.Documents(BtcAttestStore.Withdrawals) - rows);
                Assert.True(ok, why);                                                                    // written down as signed for the exit
                Assert.Null(BtcWithdrawals.OwedInstead(Part(burn, vault), BtcAttestStore.Payment(second.GetHash().ToString(), vault)!, Tip + 1, null));
                return read;
            }
            var one = await ReadsWith(1);
            var sixty = await ReadsWith(60);
            Assert.Equal(one.Figures, sixty.Figures);
            Assert.True(one.Rows > 0);
            Assert.Equal(one.Rows, sixty.Rows);

            // These pass the minimum and reach the vault figures, but the payment exceeds what each is owed.
            var first = await ReadsWith(61, smallAmount: true);
            var all = await ReadsWith(120, smallAmount: true);
            Assert.True(first.Figures > 0);
            Assert.Equal(first.Figures, all.Figures);
            Assert.True(all.Rows > first.Rows);

            // Equal payouts, with a younger request first by reference and an age tie behind it.
            foreach (var (name, height) in new[] { ("c", Tip), ("b", Tip), ("a", Tip + 1) })
            {
                var row = Part(burn, vault);
                (row.Ref, row.State, row.Pins, row.SettledTxid) = ($"{name}|{vault}", VaultWithdrawalState.Waiting, new(), null);
                (row.RequestVfxHeight, row.MinPayoutShareSats, row.AmountSats) = (height, 395_000, 400_000);
                BtcAttestStore.SaveWithdrawal(row);
            }
            string? Recipient() => BtcWithdrawals.OwedInstead(Part(burn, vault),
                BtcAttestStore.Payment(second.GetHash().ToString(), vault)!, Tip + 1, null)?.Ref;
            Assert.Equal($"b|{vault}", Recipient());
            using var reopened = CountedAttestStore.Install();
            Assert.Equal($"b|{vault}", Recipient());
            Assert.Equal(0, reopened.OverlappingQueries);
        }

        /// <summary>
        /// The most a payment may leave to Bitcoin's miners: its canonical size at the first rate, or the holder's, doubled seven times. One
        /// satoshi more is refused, whoever vouches for it. The holder's rate counts from the chain or from the booking alike.
        /// </summary>
        [Theory]
        [InlineData(0, false, 1)]
        [InlineData(0, false, 3)]
        [InlineData(11, false, 1)]
        [InlineData(11, true, 1)]
        public async Task ABookedPaymentsFee_IsAtMostWhatTheChainCouldHaveRaisedItTo(long rate, bool onTheChain, int inputs)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var bound = new Heights().At(1, nameof(Globals.TakeoverPayoutBoundHeight));
            var most = BtcCanonicalWithdrawal.VSize(inputs) * (Math.Max(rate, BtcWithdrawals.ExitFeeRate) << 7);
            var (vault, _, burn, over) = await AnExitPaidOnAnotherCoin(most + 1, inputs: inputs);
            var asked = rate > 0 ? Control(burn, BtcWithdrawals.RateAction, rate) : null;
            if (onTheChain) await Mine(asked!);
            var evidence = onTheChain ? null : asked?.Data;
            await RefusedInBlock(ExitBooking(burn, vault, over, evidence), "more than the");

            var free = BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Unspent).OrderByDescending(c => c.ValueSats).ToList();
            var coins = new List<VaultCoinRow>();
            while (coins.Count < inputs)
            {
                if (free.Count == 0)
                {
                    await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 900_000 + coins.Count);
                    free = BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Unspent && coins.All(x => x.Outpoint != c.Outpoint)).ToList();
                }
                coins.Add(free[0]);
                free.RemoveAt(0);
            }
            var tx = Pay(coins.Select(c => new OutPoint(uint256.Parse(c.Outpoint.Split(':')[0]), int.Parse(c.Outpoint.Split(':')[1]))).ToArray(),
                (NBitcoin.Script.FromHex(DestinationScript()), 400_000 - most), (NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), coins.Sum(c => c.ValueSats) - 400_000));
            await Report(_btc.Mine(tx));
            var at = tx.GetHash().ToString();
            if (evidence != null) await RefusedInBlock(ExitBooking(burn, vault, at), "more than the");       // without the rate
            await Mine(ExitBooking(burn, vault, at, evidence));
            Assert.Equal((VaultWithdrawalState.Settled, at), (Part(burn, vault).State, Part(burn, vault).SettledTxid));
            Assert.Equal(onTheChain ? rate : null, BtcWithdrawals.ExitControlOf(burn)?.FeeRate);             // evidence is not applied
        }

        /// <summary>The rate a booking brings along is the burner's own, for this burn, as it was signed.</summary>
        [Fact]
        public async Task ABookingsRate_MustBeTheBurnersOwn_OfThisBurn()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var fee = BtcCanonicalWithdrawal.VSize(1) * (BtcWithdrawals.ExitFeeRate << 7) + 1;
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(fee);
            var another = NewBurn();
            AttestHoldersBurn(another);
            var own = Control(burn, BtcWithdrawals.RateAction, 40).Data;
            foreach (var (rate, because) in new[]
            {
                (Control(burn, BtcWithdrawals.RateAction, 40, EthECKey.GenerateKey()).Data, "not signed by the burn's burner"),
                (Control(another, BtcWithdrawals.RateAction, 40).Data, "for another burn"),
                (Control(burn, BtcWithdrawals.CancelAction).Data, "above 10 and at most"),
                (Control(burn, BtcWithdrawals.RateAction, 10).Data, "above 10 and at most"),
                (Control(burn, BtcWithdrawals.RateAction, 5_001).Data, "above 10 and at most"),
                (own + " ", "canonical form"), (BtcWithdrawals.ExitControlData(BtcWithdrawals.ParseExitControl(own, Tip)! with { FeeRate = 41 }), "not signed by the burn's burner"), ("", "canonical form"), ("{}", "canonical form"), ("[", "canonical form"),
            })
                await RefusedInBlock(ExitBooking(burn, vault, paid, rate), because);
            await Mine(ExitBooking(burn, vault, paid, own));
            Assert.True(Record(burn).IsComplete);
        }

        /// <summary>The word of too few, of others than the holders, for another payment, burn or withdrawal, or twice of one, books nothing.</summary>
        [Fact]
        public async Task ABooking_NeedsTheWordOfAsManyHoldersAsSign_ForThisPaymentOfThisExit()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000);
            var other = new VBTCBridgeBtcExitState { BaseBurnTxHash = NewBurn(), ExitVfxHeight = Tip };
            var needed = BtcVaultKeys.MinSigners(BtcAttestStore.ScriptRowForVault(vault)!);
            await RefusedInBlock(ExitBooking(burn, vault, paid, by: Signers.Take(needed - 1)), $"{needed} are needed");
            await RefusedInBlock(ExitBooking(burn, vault, paid, by: Enumerable.Empty<V>()), $"0 of the paying key's holders");
            await RefusedInBlock(ExitBooking(burn, vault, paid, by: Enumerable.Range(0, needed).Select(_ => NewKey())), "0 of the paying key's holders");
            await RefusedInBlock(ExitBooking(burn, vault, paid, signedFor: BtcWithdrawals.ExitSigningReference(other, vault)), "is not valid");
            await RefusedInBlock(ExitBooking(burn, vault, paid, signedTxid: Hash64()), "is not valid");
            await RefusedInBlock(ExitBooking(burn, vault, paid, by: Signers.Take(needed - 1).Append(Signers[0])), "one attestation for each address");
            Assert.False(Record(burn).IsComplete);
        }

        /// <summary>What a booking of an exit names is one text: the burn as the exit has it, no withdrawal request, a vault and a payment of that exit.</summary>
        [Fact]
        public async Task ABooking_NamesTheExitAsTheChainHasIt()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000);
            var elsewhere = await CreateVault(Tip + 1, keyHolders: Signers);
            VfxTx With(Action<JObject> change)
            {
                var data = JObject.Parse(ExitBooking(burn, vault, paid).Data);
                change(data);
                data["PaymentId"] = VaultPaymentRow.IdOf((string)data["Txid"]!, (string)data["ContractUID"]!);
                return BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, data.ToString(Formatting.None));
            }
            await RefusedInBlock(With(d => d["Burn"] = burn.ToUpperInvariant()), "names the burn as its exit does");
            await RefusedInBlock(With(d => d["Burn"] = NewBurn()), "has no exit to Bitcoin");
            await RefusedInBlock(With(d => d.Remove("Burn")), "has no exit to Bitcoin");
            await RefusedInBlock(With(d => d["Request"] = "{}"), "carries no withdrawal request");
            await RefusedInBlock(With(d => d["Txid"] = Hash64()), "has no payment");
            await RefusedInBlock(With(d => d["ContractUID"] = elsewhere.Uid), "asks nothing of vault");
            await RefusedInBlock(With(d => d["ContractUID"] = "nowhere"), "is watched");
            foreach (var v in new[] { 1, 2 }) await RefusedInBlock(With(d => d["V"] = v), "names no burn");
            await RefusedInBlock(With(d => d["V"] = 4), "unknown payment booking version");
            Assert.False((await Verify(With(d => d["More"] = "x"), Tip + 1)).Ok);
            await Mine(With(_ => { }));
            Assert.True(Record(burn).IsComplete);
        }

        [Theory]
        [InlineData(395_000, true)]
        [InlineData(395_001, false)]
        public async Task AnExitBookingAgreesWithTheOutputWalkAcrossActivation(long least, bool meetsShare)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000, least);
            var booking = ExitBooking(burn, vault, paid);
            var activation = Tip + 2;
            using var height = new Heights().At(activation, nameof(Globals.SignedExitPaymentSettlesHeight));
            var previous = BtcWithdrawals.PaymentIndexOffForTests;
            try
            {
                foreach (var at in new[] { activation - 1, activation })
                {
                    BtcWithdrawals.PaymentIndexOffForTests = true;
                    var walk = await Verify(booking, at);
                    BtcWithdrawals.PaymentIndexOffForTests = false;
                    var indexed = await Verify(booking, at);
                    Assert.Equal(walk, indexed);
                    Assert.Equal(at == activation && meetsShare, indexed.Item1);
                }
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = previous; }
        }

        /// <summary>A payment below the least its holder agreed to is not booked, whoever vouches for it; at it, it is.</summary>
        [Theory]
        [InlineData(395_000, true)]
        [InlineData(395_001, false)]
        public async Task ABookedPayment_PaysAtLeastWhatTheHolderAgreedTo(long least, bool taken)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000, least);
            var (ok, why) = await Verify(ExitBooking(burn, vault, paid), Tip + 1);
            Assert.True(ok == taken, why);
            if (!taken) Assert.Contains("least payout", why);
        }

        /// <summary>
        /// Two payments of one exit are vouched for: a block takes one booking of a payment and one of an exit's part, applied together
        /// anyway the first stands, and the other payment is written down as signed for the exit and stays made for nothing.
        /// </summary>
        [Fact]
        public async Task AnExitIsBookedOnce_InABlockAndAfterIt()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, burn, paid) = await AnExitPaidOnAnotherCoin(5_000);
            await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 950_000);
            var coin = BtcAttestStore.CoinsOf(vault).First(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats == 950_000);
            var second = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint.Split(':')[0]), int.Parse(coin.Outpoint.Split(':')[1])) }, (NBitcoin.Script.FromHex(DestinationScript()), 395_000), (NBitcoin.Script.FromHex(coin.ScriptHex), 550_000));
            await Report(_btc.Mine(second));
            var (one, again, other) = (ExitBooking(burn, vault, paid), ExitBooking(burn, vault, paid, by: Signers.Take(4)), ExitBooking(burn, vault, second.GetHash().ToString()));
            foreach (var beside in new[] { again, other })
            {
                Assert.True((await Verify(beside, Tip + 1)).Ok);
                var block = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(one, block).Ok);
                Assert.False(BtcAttestBlockRules.TryRegister(beside, block).Ok);
            }
            await Apply(Tip + 1, one, again, other);
            Assert.Equal((VaultWithdrawalState.Settled, paid), (Part(burn, vault).State, Part(burn, vault).SettledTxid));
            Assert.Null(BtcAttestStore.Payment(second.GetHash().ToString(), vault)!.ClaimedByRef);
            Assert.Equal((second.GetHash().ToString(), Part(burn, vault).Ref), Assert.Single(BtcAttestStore.Payment(second.GetHash().ToString(), vault)!.SignedFor!.Select(s => (s.Txid, s.Ref))));
            await RefusedInBlock(other, "is not valid");                                                 // it stands for the first one now, which is the exit's too
            await RefusedInBlock(ExitBooking(burn, vault, second.GetHash().ToString(), signedTxid: paid), "already closed (Settled)");
        }

        /// <summary>
        /// Of an exit on two vaults the signed payment of each confirms, both at a raise nobody signed. Each books its own part, not the
        /// other's, and the exit is complete with the second.
        /// </summary>
        [Fact]
        public async Task EachPartOfAnExit_IsBookedByItsOwnVaultsPayment()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M, Signers);
            await Mine(exit);
            VaultPin? one = null, two = null;
            await ARestoreRemoves(async () =>
            {
                await AdvanceTo(Looks(Tip + BtcAttestRules.StuckPinBlocks));
                (one, two) = (Part(burn, vault).Pins.Last(), Part(burn, second.Uid).Pins.Last());
            });
            Assert.Equal((2 * BtcWithdrawals.ExitFeeRate, 2 * BtcWithdrawals.ExitFeeRate), (one!.FeeRate, two!.FeeRate));
            await SignAndConfirm(one!);
            await SignAndConfirm(two!);
            await RefusedInBlock(ExitBooking(burn, second.Uid, one!.Txid), "has no payment");
            await RefusedInBlock(ExitBooking(burn, vault, one.Txid, signedFor: BtcWithdrawals.ExitSigningReference(Record(burn), second.Uid)), "is not valid");
            await Mine(ExitBooking(burn, vault, one.Txid));
            Assert.Equal((VaultWithdrawalState.Settled, false), (Part(burn, vault).State, Record(burn).IsComplete));
            await Mine(ExitBooking(burn, second.Uid, two!.Txid));
            Assert.Equal((VaultWithdrawalState.Settled, true), (Part(burn, second.Uid).State, Record(burn).IsComplete));
        }

        /// <summary>
        /// Bitcoin reorganises after the booking and takes the payment away: the exit is open again on the payment and its own transactions,
        /// nothing is refunded, and whichever confirms settles it, once.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABitcoinReorganisationAfterTheBooking_LeavesTheExitOpen_AndItIsPaidOnce(bool thePaymentComesBack)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, lockId, burn, paid) = await AnExitPaidOnAnotherCoin(5_000);
            var at = _btc.Tip - BtcAttestRules.Depth;
            var payment = BtcTx.Parse(BtcAttestStore.Payment(paid, vault)!.TxHex, Network.Main);
            await Mine(ExitBooking(burn, vault, paid));
            Assert.True(Record(burn).IsComplete);

            await Reorganise(at - 1);
            Assert.False(Record(burn).IsComplete, Told(burn, vault));
            Assert.Contains(Part(burn, vault).State, new[] { VaultWithdrawalState.Pinned, VaultWithdrawalState.Waiting });
            Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);
            if (!thePaymentComesBack) await AdvanceTo(Looks(Tip + 2 * BtcAttestRules.StuckPinBlocks));
            Assert.True(thePaymentComesBack || Part(burn, vault).Pins.Any(p => !p.Dead && p.Txid != paid), Told(burn, vault));
            if (thePaymentComesBack) await Report(_btc.Mine(payment)); else await SignAndConfirm(Part(burn, vault).Pins.Last(p => !p.Dead && p.Txid != paid));
            Assert.Equal((VaultWithdrawalState.Settled, true), (Part(burn, vault).State, Record(burn).IsComplete));
            Assert.Equal(thePaymentComesBack ? paid : Part(burn, vault).Pins.Last(p => p.Txid != paid).Txid, Part(burn, vault).SettledTxid);
        }

        /// <summary>
        /// A chain that was never rewound: exits and withdrawals of one address for the same amount on one vault, raised by the chain and by
        /// their holders, cancelled, voided by a foreign spend, paid, and paid again after a Bitcoin reorganisation. Every row of
        /// the Bitcoin state and of the bridge is the same with the rule and without it, and nothing is left to book.
        /// </summary>
        [Fact]
        public async Task AChainWithoutARewind_HasTheSameState_WithAndWithoutTheRule()
        {
            using var rules = new ExitRules(long.MaxValue);
            using var node = new Carrying(this);
            using var cancels = new Heights().At(1, nameof(Globals.ExitCancelBeforePinHeight));
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            for (var i = 0; i < 6; i++) await Deposit(script, 900_000 + i);
            var burns = Enumerable.Range(0, 3).Select(_ => NewBurn()).ToList();
            foreach (var b in burns) AttestHoldersBurn(b);
            var locks = new List<string>();
            for (var i = 0; i < 4; i++) locks.Add(await Lock(vault, 0.004M));
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            AppliedBlocks.Clear();

            VaultPin Newest(string b) => Part(b, vault).Pins.Last(p => !p.Dead);
            await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
            var equal = await Mine(Request(vault, 0.004M));
            await Mine(HoldersExit(burns[0], (locks[0], vault, 0.004M)));
            await Mine(Control(burns[0], BtcWithdrawals.RateAction, 40));
            await SignAndConfirm(Newest(burns[0]));
            var first = Part(burn, vault).Pins.Single();
            await AdvanceTo(Looks(Tip + 2 * BtcAttestRules.StuckPinBlocks));                        // the chain raises what is stuck
            Assert.True(Part(burn, vault).Pins.Count > 1);
            await SignAndConfirm(first);                                                            // at the rate it started at
            var at = _btc.Tip - BtcAttestRules.Depth;
            await Reorganise(at - 1);
            await SignAndConfirm(Newest(burn));
            await SignAndConfirm(WithdrawalRow(equal, vault).Pins.Last(p => !p.Dead));
            await Mine(HoldersExit(burns[1], (locks[1], vault, 0.004M)));
            await SpentElsewhere(vault, Newest(burns[1]).Inputs);
            await AdvanceTo(Looks(Tip + 60));
            if (Part(burns[1], vault).State == VaultWithdrawalState.Pinned) await SignAndConfirm(Newest(burns[1]));
            await Mine(Control(burns[2], BtcWithdrawals.CancelAction));
            await Mine(Request(vault, 0.004M));
            await Apply(Tip + 400);

            // A store's own row numbers go on over a restore, the time of the last block is the clock's, and only the restore notes here that its block is done.
            static List<string> State() => AllRowsOfState().Where(row => !row.Contains(" state_trei_status: ", StringComparison.Ordinal) && !row.Contains($" {BlockApplyRecord.Collection}: ", StringComparison.Ordinal))
                .Select(row => System.Text.RegularExpressions.Regex.Replace(row, "(?<=(consumed_burns|withdrawal_requests): [{])\"_id\":([0-9]+|[{][^}]*[}]),", "")).OrderBy(row => row, StringComparer.Ordinal).ToList();
            var (without, blocks) = (State(), AppliedBlocks.ToList());
            Assert.Contains(without, row => row.Contains($"\"SettledTxid\":\"{Newest(burn).Txid}\"", StringComparison.Ordinal));
            Assert.Equal(3, new[] { burn, burns[0], burns[1] }.Count(b => VBTCBridgeBtcExitState.GetByBurnHash(b) != null));

            foreach (var block in blocks) BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
            Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
            Assert.NotEqual(without, State());
            Globals.SignedExitPaymentSettlesHeight = 1;
            foreach (var block in blocks)
            {
                Assert.True(await StateData.UpdateTreis(block));
                Globals.LastBlock = block;
            }
            var with = State();
            Assert.True(without.SequenceEqual(with), string.Join("\n", without.Except(with).Take(5).Select(r => "without: " + r).Concat(with.Except(without).Take(5).Select(r => "with: " + r))));
            Assert.All(BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll().ToList(), r => Assert.False(r.State == VaultWithdrawalState.Settled && VaultFigures.SettledByUnfixedPayment(r)));
        }
    }
}
