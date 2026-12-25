using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>Coins the vault holds free, and its totals with them.</summary>
        private static List<string> AddCoins(string uid, int count, string tag, Func<int, bool>? backsNothing = null)
        {
            var before = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Select(c => c.Outpoint).ToHashSet();
            SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, count, _ => 10_100, (coin, i) => coin.BacksNothing = backsNothing?.Invoke(i) == true, tag);
            var added = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Where(c => !before.Contains(c.Outpoint)).ToList();
            var total = BtcAttestStore.Total(uid);
            total.UnspentSats += added.Sum(c => c.ValueSats);
            total.UnbackedSats += added.Where(c => c.BacksNothing).Sum(c => c.ValueSats);
            BtcAttestStore.Db.GetCollection<VaultDepositTotalRow>(BtcAttestStore.Totals).Upsert(total);
            BtcAttestStore.NoteWritten();
            return added.OrderBy(c => c.BacksNothing ? 0 : 1).ThenBy(c => c.Outpoint, StringComparer.Ordinal).Select(c => c.Outpoint).ToList();
        }

        /// <summary>Another withdrawal fixed on these coins, one transaction for each set of them; those it shares are held by the others too.</summary>
        private static string AlsoFixedOn(VaultWithdrawalRow like, string name, params string[][] pins)
        {
            var row = new VaultWithdrawalRow
            {
                Ref = $"{name}|{like.SmartContractUID}", RequestHash = name, SmartContractUID = like.SmartContractUID, AmountSats = 40_000, FeeRate = 5, RequestVfxHeight = 1,
                State = VaultWithdrawalState.Pinned, DestinationScriptHex = like.DestinationScriptHex, Requester = like.Requester,
                Pins = pins.Select((inputs, i) => new VaultPin
                {
                    Txid = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{name}-{i}"))).ToLowerInvariant(),
                    TxHex = like.Pins[0].TxHex, Inputs = inputs.ToList(), FeeRate = 5 + i, FeeSats = 5_000, DestinationSats = 10_000 + i, PinnedAtVfxHeight = 1,
                }).ToList(),
            };
            BtcAttestStore.SaveWithdrawal(row);
            foreach (var outpoint in pins.SelectMany(p => p).Distinct())
            {
                var (held, was) = (BtcAttestStore.Coin(outpoint)!, BtcAttestStore.Coin(outpoint)!);
                if (held.PinnedToRef == null) held.PinnedToRef = row.Ref;
                else held.AlsoPinnedTo = (held.AlsoPinnedTo ?? new List<string>()).Append(row.Ref).ToList();
                held.Status = VaultCoinStatus.Pinned;
                BtcAttestStore.SaveCoin(held, was);
            }
            return row.Ref;
        }

        /// <summary>
        /// One Bitcoin block confirms three withdrawals of fifty coins: by its first transaction, by one with a raised fee, and by a
        /// release. Others hold some of the same coins: they lose their transactions and, with the last, are closed, and their coins go
        /// to whoever else still holds them, or are free. One of those holders loses a transaction earlier in the block, and one is
        /// closed later in it: each coin ends as the withdrawals' rows say at the end. Each row is read a few times, not
        /// again for each of its coins or for each other one closed, and the vault's totals are not read for each coin that is freed.
        /// </summary>
        [Fact]
        public async Task AReportOfManyCoins_LeavesEveryCoinWithWhoeverStillHoldsIt_AndReadsEachRowAFewTimes()
        {
            var prior = (Globals.ReplacementRealSizeHeight, Globals.SharedCoinReplacementHeight);
            Globals.ReplacementRealSizeHeight = Globals.SharedCoinReplacementHeight = 0;
            try
            {
                await Start();
                const int coins = 50;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 500_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                       // holds the only large coin
                AddCoins(vault.Uid, 3 * coins, "asked");
                var asks = new[] { await Mine(Request(vault.Uid, 0.005M, feeRate: 1)), await Mine(Request(vault.Uid, 0.005M, feeRate: 1)), await Mine(Request(vault.Uid, 0.005M, feeRate: 1)) };
                await Mine(Bump(vault.Uid, asks[1].Hash, 8));
                await Mine(Release(vault.Uid, asks[2].Hash, 20));
                var (paid, raised, released) = (Row(asks[0], vault.Uid), Row(asks[1], vault.Uid), Row(asks[2], vault.Uid));
                Assert.All(new[] { paid, raised, released }, r => Assert.Equal((VaultWithdrawalState.Pinned, coins), (r.State, r.Pins[0].Inputs.Count)));
                Assert.Equal((1, 2, 2), (paid.Pins.Count, raised.Pins.Count, released.Pins.Count));

                var own = AddCoins(vault.Uid, 80, "own", i => i < 2);                                       // the first two back nothing
                string[] Of(VaultWithdrawalRow row, params int[] at) => at.Select(i => row.Pins[0].Inputs[i]).ToArray();
                string[] Own(int from, int to) => own.Skip(from).Take(to - from).ToArray();
                var allTheSame = AlsoFixedOn(raised, "all-the-same", raised.Pins[0].Inputs.ToArray());
                var losesOne = AlsoFixedOn(paid, "loses-one", Of(paid, 3).Concat(Own(15, 16)).ToArray(), Own(16, 17));
                var closed = AlsoFixedOn(paid, "closed", Of(raised, 7).Concat(Own(0, 16)).Concat(Own(17, 79)).ToArray());
                var closedLater = AlsoFixedOn(paid, "closed-later", Of(released, 5).Concat(Own(0, 10)).ToArray());
                var stays = AlsoFixedOn(paid, "stays", Own(10, 15).Concat(Own(79, 80)).ToArray());
                var ofOneCoin = Enumerable.Range(10, 40).Select(i => AlsoFixedOn(paid, $"of-one-coin-{i}", Of(paid, i))).ToList();

                var height = _btc.Mine(new[] { paid.Pins[0], raised.Pins[1], released.Pins[1] }.Select(p => BtcTx.Parse(p.TxHex, Network.Main)).ToArray());
                _btc.MineEmpty(BtcAttestRules.Depth);
                var report = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(height), height, _btc.HeaderHexes(Meta.TipHeight + 1, height + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1))));
                var (ok, why) = await Verify(report, Tip + 1);
                Assert.True(ok, why);
                var counts = CountedAttestStore.Install();
                async Task<(long Rows, long Totals)> Reads(params VerifiedXCore.Models.Transaction[] txs)
                {
                    counts.Reset();
                    await Apply(Tip + 1, txs);
                    return (counts.Documents(BtcAttestStore.Withdrawals), counts.Documents(BtcAttestStore.Totals));
                }
                var plain = await Reads();
                var before = Tip;
                var read = await Reads(report);

                Assert.Equal((VaultWithdrawalState.Settled, paid.Pins[0].Txid), (Row(asks[0], vault.Uid).State, Row(asks[0], vault.Uid).SettledTxid));
                Assert.Equal((VaultWithdrawalState.Settled, raised.Pins[1].Txid), (Row(asks[1], vault.Uid).State, Row(asks[1], vault.Uid).SettledTxid));
                Assert.Equal(VaultWithdrawalState.Released, Row(asks[2], vault.Uid).State);
                foreach (var reference in ofOneCoin.Append(allTheSame).Append(closed).Append(closedLater)) Assert.Equal(VaultWithdrawalState.Void, BtcAttestStore.Withdrawal(reference)!.State);
                Assert.Equal(new[] { true, false }, BtcAttestStore.Withdrawal(losesOne)!.Pins.Select(p => p.Dead));
                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), (BtcAttestStore.Withdrawal(losesOne)!.State, BtcAttestStore.Withdrawal(stays)!.State));

                void Held(IEnumerable<string> outpoints, VaultCoinStatus status, string? by, bool written)
                {
                    foreach (var outpoint in outpoints)
                    {
                        var coin = BtcAttestStore.Coin(outpoint)!;
                        Assert.Equal((status, by, null), (coin.Status, coin.PinnedToRef, coin.AlsoPinnedTo));
                        Assert.Equal(status == VaultCoinStatus.Unspent ? vault.Uid : null, coin.FreeOf);
                        Assert.Equal(written, coin.LastModifiedHeight == Tip);
                    }
                }
                Assert.Equal(before + 1, Tip);
                Held(Own(0, 10), VaultCoinStatus.Unspent, null, written: true);                             // held by the one closed, and by the one closed later
                Held(Own(10, 15), VaultCoinStatus.Pinned, stays, written: true);
                Held(Own(15, 16), VaultCoinStatus.Unspent, null, written: true);                            // of the transaction the other had lost already
                Held(Own(16, 17), VaultCoinStatus.Pinned, losesOne, written: false);
                Held(Own(17, 79), VaultCoinStatus.Unspent, null, written: true);
                Held(Own(79, 80), VaultCoinStatus.Pinned, stays, written: false);
                Assert.All(new[] { paid, raised, released }.SelectMany(r => r.Pins[0].Inputs), o => Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Coin(o)!.Status));

                var all = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Where(c => c.SmartContractUID == vault.Uid).ToList();
                var free = all.Where(c => c.Status == VaultCoinStatus.Unspent).ToList();
                var fixedOn = all.Where(c => c.Status == VaultCoinStatus.Pinned).ToList();
                var total = BtcAttestStore.Total(vault.Uid);
                Assert.Equal((free.Sum(c => c.ValueSats), fixedOn.Sum(c => c.ValueSats)), (total.UnspentSats, total.PinnedSats));
                Assert.Equal(free.Concat(fixedOn).Where(c => c.BacksNothing).Sum(c => c.ValueSats), total.UnbackedSats);
                Assert.Equal(2 * 10_100, total.UnbackedSats);

                Assert.InRange(read.Rows - plain.Rows, 8, 75);                                             // was eight for each coin after a withdrawal's first, and more for a shared one
                Assert.InRange(read.Totals - plain.Totals, 3 * coins, 3 * coins + 30);                      // the spent coins', one by one; was one more for each coin freed
            }
            finally { (Globals.ReplacementRealSizeHeight, Globals.SharedCoinReplacementHeight) = prior; }
        }

        /// <summary>
        /// A withdrawal of fifty coins is closed by another spend of one of them, Bitcoin drops that spend, and the withdrawal's own
        /// transaction confirms: paid, though nothing was owed any more. That is written on it once, the payment is not kept for a
        /// later request, and the row is not read again for each coin.
        /// </summary>
        [Fact]
        public async Task AClosedWithdrawalOfManyCoinsPaidAfterAll_IsWrittenDownOnce_AndReadAFewTimes()
        {
            var prior = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;                                                               // a payment nothing answers to is kept for a request
            try
            {
                await Start();
                var (vault, asked, pin) = await FixedOnManyCoins();
                var elsewhere = pin.Inputs[20];
                var at = await MineAndReport(Pay(new[] { new OutPoint(uint256.Parse(elsewhere[..64]), uint.Parse(elsewhere[65..])) }, (new Key().PubKey.WitHash.ScriptPubKey, 9_000L)));
                Assert.Equal(VaultWithdrawalState.Void, Row(asked, vault).State);
                await Reorganise(at - 1);
                Assert.Equal(VaultWithdrawalState.Void, Row(asked, vault).State);
                Assert.All(pin.Inputs, o => Assert.Equal((VaultCoinStatus.Unspent, null), (BtcAttestStore.Coin(o)!.Status, BtcAttestStore.Coin(o)!.PinnedToRef)));

                var counts = CountedAttestStore.Install();
                await Confirm(pin);
                var row = Row(asked, vault);
                Assert.Equal(VaultWithdrawalState.Void, row.State);
                Assert.Equal(new[] { pin.Txid }, row.UnowedPaymentTxids);
                Assert.Null(BtcAttestStore.Payment(pin.Txid, vault));
                Assert.All(pin.Inputs, o => Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Coin(o)!.Status));
                Assert.InRange(counts.Documents(BtcAttestStore.Withdrawals), 1, 20);                        // was eight for each coin
            }
            finally { Globals.VreeActivationHeight = prior; }
        }

        /// <summary>
        /// A closed withdrawal and an open one have the same transaction and hold none of its fifty coins. Bitcoin confirms it: it pays
        /// the open one, whichever was written first, and so the closed one was not paid for nothing.
        /// </summary>
        [Theory]
        [InlineData("closed", "open")]
        [InlineData("open", "closed")]
        public async Task ATransactionOfWithdrawalsThatHoldNoneOfItsCoins_PaysTheOpenOne_AndIsNotUnowedToTheClosedOne(string writtenFirst, string writtenNext)
        {
            var prior = (Globals.SharedCoinReplacementHeight, Globals.VreeActivationHeight);
            Globals.SharedCoinReplacementHeight = 0;
            Globals.VreeActivationHeight = 1;
            try
            {
                await Start();
                var (vault, asked, pin) = await FixedOnManyCoins();
                var like = Row(asked, vault);
                like.State = VaultWithdrawalState.Void;
                BtcAttestStore.SaveWithdrawal(like);
                foreach (var name in new[] { writtenFirst, writtenNext })
                {
                    VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
                    {
                        RequestorAddress = Minter.Address, OriginalRequestTime = 1, OriginalSignature = name, OriginalUniqueId = name, Timestamp = 1, SmartContractUID = vault, Amount = 0.005M,
                        BTCDestination = BtcDest, FeeRate = 1, TransactionHash = name, Status = VBTCWithdrawalStatus.Requested,
                    }, true);
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = $"{name}|{vault}", RequestHash = name, SmartContractUID = vault, AmountSats = like.AmountSats, FeeRate = 1, RequestVfxHeight = 1,
                        State = name == "open" ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Void,
                        DestinationScriptHex = like.DestinationScriptHex, Requester = like.Requester,
                        Pins = new List<VaultPin> { new() { Txid = pin.Txid, TxHex = pin.TxHex, Inputs = pin.Inputs.ToList(), FeeRate = 1, FeeSats = pin.FeeSats, DestinationSats = pin.DestinationSats, PinnedAtVfxHeight = 1, Dead = true } },
                    });
                }
                foreach (var outpoint in pin.Inputs)
                {
                    var (free, was) = (BtcAttestStore.Coin(outpoint)!, BtcAttestStore.Coin(outpoint)!);
                    (free.Status, free.PinnedToRef) = (VaultCoinStatus.Unspent, null);
                    BtcAttestStore.SaveCoin(free, was);
                }

                await Confirm(pin);
                var (open, closed) = (BtcAttestStore.Withdrawal($"open|{vault}")!, BtcAttestStore.Withdrawal($"closed|{vault}")!);
                Assert.Equal((VaultWithdrawalState.Settled, pin.Txid), (open.State, open.SettledTxid));
                Assert.Equal((VaultWithdrawalState.Void, VaultWithdrawalState.Void), (closed.State, Row(asked, vault).State));
                Assert.All(new[] { open, closed, Row(asked, vault) }, r => Assert.Null(r.UnowedPaymentTxids));
                Assert.Null(BtcAttestStore.Payment(pin.Txid, vault));
            }
            finally { (Globals.SharedCoinReplacementHeight, Globals.VreeActivationHeight) = prior; }
        }

        /// <summary>A withdrawal fixed on fifty small coins, in a vault whose only large coin another one holds.</summary>
        private async Task<(string Vault, VerifiedXCore.Models.Transaction Asked, VaultPin Pin)> FixedOnManyCoins()
        {
            const int coins = 50;
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 500_000_000);
            await Mine(Request(vault.Uid, 0.001M, feeRate: 100));
            AddCoins(vault.Uid, coins, "asked");
            var asked = await Mine(Request(vault.Uid, 0.005M, feeRate: 1));
            var pin = Row(asked, vault.Uid).Pins.Single();
            Assert.Equal(coins, pin.Inputs.Count);
            return (vault.Uid, asked, pin);
        }
    }
}
