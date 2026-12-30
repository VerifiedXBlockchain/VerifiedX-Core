using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Kept payments matched to waiting requests by destination, a payment spending many held coins matched on its outputs once,
    /// settlements asking whether a destination is the vault's own on the scripts the pass has, a check's keys kept per vault,
    /// and fee raises and releases built on the key a check or a block's apply has read. The same results as matching output by
    /// output, through the node's own block apply.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private static Script Destination => BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey;

        /// <summary>
        /// A vault with <paramref name="payments"/> kept payments of its key, each in a Bitcoin block of its own, with outputs to the
        /// requests' address of random values (some that pay a request, most dust), then a block of <paramref name="requests"/>
        /// requests of random amounts. What became of each request and each payment, by their order, and the outputs looked at.
        /// </summary>
        private async Task<(string Outcome, long OutputsLookedAt)> KeptPaymentsAgainstRequests(int seed, int payments, int requests, int dustOutputs)
        {
            var random = new Random(seed);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 200_000L)).ToArray()));
            var amounts = new[] { 10_000L, 12_000L, 15_000L };
            var txids = new List<string>();
            foreach (var coin in BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList())
            {
                var fee = random.Next(300, 800);
                var outputs = new List<(Script, long)>();
                for (var i = 0; i < dustOutputs; i++) outputs.Add((Destination, 546L + random.Next(0, 50)));
                for (var i = random.Next(0, 3); i > 0; i--) outputs.Add((Destination, amounts[random.Next(amounts.Length)] - fee - random.Next(0, 700)));
                if (random.Next(4) == 0) outputs.Add((Elsewhere(), 5_000L));
                outputs = outputs.OrderBy(_ => random.Next()).ToList();
                outputs.Add((vault.Script, coin.ValueSats - fee - outputs.Sum(o => o.Item2)));
                var tx = Spending(coin, outputs.ToArray());
                txids.Add(tx.GetHash().ToString());
                await MineAndReport(tx);
            }
            Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            // Each at a fee rate of its own: the order requests are tried in does not fall to their references, which differ between runs.
            var txs = Enumerable.Range(0, requests).Select(i => Request(vault.Uid, amounts[random.Next(amounts.Length)], 2 + i)).ToArray();
            var height = Next(retry: false);
            foreach (var tx in txs) Assert.True((await Verify(tx, height)).Ok);
            var looked = BtcWithdrawals.OutputsLookedAtForTests;
            await Apply(height, txs);
            looked = BtcWithdrawals.OutputsLookedAtForTests - looked;

            var payment = BtcAttestStore.PaymentsOf(vault.Uid).ToDictionary(p => p.Txid, StringComparer.Ordinal);
            var refs = txs.Select(t => Row(t, vault.Uid).Ref).ToList();
            var outcome = string.Join("\n", txs.Select(t => Row(t, vault.Uid)).Select(r =>
                    $"{r.State}|{r.ShortfallShareSats}|{(r.SettledTxid is { } settled ? txids.IndexOf(settled) : -1)}|{r.WaitingReason}|{string.Join(",", r.LiveCoins().Select(o => BtcAttestStore.Coin(o)!.ValueSats))}")
                .Concat(txids.Select(t => $"payment {txids.IndexOf(t)}: {(payment[t].ClaimedByRef is { } by ? refs.IndexOf(by) : -1)}")));
            return (outcome, looked);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task KeptPaymentsMatchedByDestination_SettleTheSameRequestsWithTheSamePayments_AsMatchingOutputByOutput(int seed)
        {
            const int payments = 6, requests = 30, dustOutputs = 100;
            await Start();
            var indexed = await KeptPaymentsAgainstRequests(seed, payments, requests, dustOutputs);
            BtcWithdrawals.PaymentIndexOffForTests = true;
            try
            {
                var byOutput = await KeptPaymentsAgainstRequests(seed, payments, requests, dustOutputs);
                Assert.Equal(byOutput.Outcome, indexed.Outcome);
                Assert.Contains("Settled|", indexed.Outcome); // some requests are paid by kept payments, the others are not
                Assert.Contains("Waiting|", indexed.Outcome);
                // Each request walked every output of every kept payment: requests x payments x outputs.
                Assert.True(indexed.OutputsLookedAt * 20 < byOutput.OutputsLookedAt, $"{indexed.OutputsLookedAt} outputs looked at, {byOutput.OutputsLookedAt} output by output");
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; }
        }

        /// <summary>
        /// Withdrawals each fixed on a coin of their own, requests waiting for the same address, and one Bitcoin transaction the
        /// chain did not fix that spends every held coin, with <paramref name="dustOutputs"/> outputs of dust to that address.
        /// </summary>
        private async Task<(string Outcome, long OutputsLookedAt)> APaymentSpendingManyHeldCoins(int held, int waiting, int dustOutputs)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, held).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var fixedOnes = Enumerable.Range(0, held).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            var coins = fixedOnes.Select(r => BtcAttestStore.Coin(Row(r, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
            var outputs = Enumerable.Range(0, dustOutputs).Select(i => (Destination, 546L + i % 7)).ToList();
            outputs.Add((Elsewhere(), held * 20_000L - outputs.Sum(o => o.Item2) - 2_000));
            var tx = Pay(coins.Select(c =>
            {
                var split = c.Outpoint.LastIndexOf(':');
                return new OutPoint(uint256.Parse(c.Outpoint[..split]), uint.Parse(c.Outpoint[(split + 1)..]));
            }), outputs.ToArray());
            var looked = BtcWithdrawals.OutputsLookedAtForTests;
            await MineAndReport(tx);
            looked = BtcWithdrawals.OutputsLookedAtForTests - looked;
            var outcome = string.Join("\n", fixedOnes.Concat(requests).Select(r => Row(r, vault.Uid)).Select(r => $"{r.State}|{r.ShortfallShareSats}|{r.SettledTxid != null}"))
                + $"\nkept {BtcAttestStore.PaymentsOf(vault.Uid).Count}";
            return (outcome, looked);
        }

        [Fact]
        public async Task APaymentSpendingManyHeldCoins_IsMatchedOnEachOfItsDestinationsOnce_WithTheSameResults()
        {
            const int held = 12, waiting = 30, dustOutputs = 200;
            await Start();
            var indexed = await APaymentSpendingManyHeldCoins(held, waiting, dustOutputs);
            BtcWithdrawals.PaymentIndexOffForTests = true;
            try
            {
                var byOutput = await APaymentSpendingManyHeldCoins(held, waiting, dustOutputs);
                Assert.Equal(byOutput.Outcome, indexed.Outcome);
                // Each held coin's holder voided, the transaction was matched again to every open row at that address, output by
                // output: coins x rows x outputs.
                Assert.True(indexed.OutputsLookedAt * 20 < byOutput.OutputsLookedAt, $"{indexed.OutputsLookedAt} outputs looked at, {byOutput.OutputsLookedAt} output by output");
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; }
        }

        [Fact]
        public async Task RequestsKeptPaymentsSettle_AskWhetherTheirDestinationIsTheVaultsOwn_OnTheScriptsThePassHas()
        {
            const int keys = 8, settled = 6;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, settled).Select(_ => (vault.Script, 50_000L)).ToArray()));
            await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => PaysTheAddress(c, vault.Script, 10_000)).ToArray());
            Assert.Equal(settled, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            var txs = Enumerable.Range(0, settled).Select(i => Request(vault.Uid, 10_000, 2 + i)).ToArray();
            var height = Next(retry: false);
            foreach (var tx in txs) Assert.True((await Verify(tx, height)).Ok);

            var seenFrom = height - BtcAttestRules.RememberedPaymentBlocks;
            KeptPaymentsCache.ClearForTests();
            KeptPaymentsCache.PackedSeenSince(vault.Uid, seenFrom, height, null);
            var beforeClaims = KeptPaymentsCache.SizeForTests;
            Assert.Equal(settled, beforeClaims.Transactions);
            var reads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            await Apply(height, txs);
            var vaultKeyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - reads;

            // Each settlement asked again, once the pass's reads were closed for it, reading every key of the vault.
            Assert.All(txs, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, vault.Uid).State));
            Assert.True(vaultKeyReads < settled, $"{vaultKeyReads} reads of the vault's keys settling {settled} requests");

            // A cache updated in place must count the same claim references as a fresh read.
            var afterClaims = KeptPaymentsCache.SizeForTests;
            KeptPaymentsCache.ClearForTests();
            KeptPaymentsCache.PackedSeenSince(vault.Uid, seenFrom, height, null);
            Assert.Equal(KeptPaymentsCache.SizeForTests, afterClaims);
            Assert.True(afterClaims.Bytes > beforeClaims.Bytes);
        }

        [Fact]
        public async Task ACheckKeepsAVaultsKeys_WhenAnotherVaultsKeyIsWritten_AndReadsThemAgainWhenItsOwnIs()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var other = await CreateVault(H1 + 2, keyHolders: Signers);
            var otherKey = BtcAttestStore.ScriptRowForVault(other.Uid)!;
            var ownKey = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            using (VaultKeyCheckReads.Open())
            {
                Assert.NotNull(VaultKeyCheckReads.CurrentKey(vault.Uid));
                Assert.Equal(ownKey.CreatedAtVfxHeight, VerifiedXCore.Bitcoin.Services.VBTCService.WatchedSince(vault.Uid));
                var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                var reads = BtcAttestStore.EndKeyCallsForTests;
                // Another vault's key written (as a move request of that vault writes it), between checks of this one.
                for (var i = 0; i < 10; i++)
                {
                    BtcAttestStore.SaveScript(otherKey);
                    Assert.NotNull(VaultKeyCheckReads.CurrentKey(vault.Uid));
                    Assert.Equal(ownKey.CreatedAtVfxHeight, VerifiedXCore.Bitcoin.Services.VBTCService.WatchedSince(vault.Uid));
                }
                Assert.Equal(0, BtcAttestStore.EndKeyCallsForTests - reads);
                // Its own key written: read again.
                BtcAttestStore.SaveScript(ownKey);
                Assert.NotNull(VaultKeyCheckReads.CurrentKey(vault.Uid));
                Assert.Equal(1, BtcAttestStore.EndKeyCallsForTests - reads);
                Assert.Equal(lists, BtcAttestStore.ScriptRowsForVaultCallsForTests);
            }
        }

        private VfxTx Bump(string vault, string requestHash, long feeRate)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_COIN_PIN,
                Data = JsonConvert.SerializeObject(new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = vault, WithdrawalRequestHash = requestHash, FeeRate = feeRate, Nonce = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        [Fact]
        public async Task FeeRaisesOfAVaultOfManyKeys_ReadItsKeysOnceForTheirCheckAndOnceForTheBlocksApply()
        {
            const int keys = 8, raises = 10;
            await Start();
            var vault = await VaultOfKeys(keys);
            await MineAndReport(Pay(null, Enumerable.Range(0, raises).Select(_ => (vault.Script, 50_000L)).ToArray()));
            var fixedOnes = Enumerable.Range(0, raises).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            Assert.All(fixedOnes, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
            var bumps = fixedOnes.Select(r => Bump(vault.Uid, r.Hash, 20)).ToArray();

            var reads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            var ends = BtcAttestStore.EndKeyCallsForTests;
            var height = Tip + 1;
            Assert.Equal(raises, (await ThroughThePool(bumps)).Count); // checked together, as a block's building checks them
            var checkReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - reads;
            var checkEnds = BtcAttestStore.EndKeyCallsForTests - ends;
            reads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            ends = BtcAttestStore.EndKeyCallsForTests;
            await Apply(height, bumps);
            var applyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - reads;

            var applyEnds = BtcAttestStore.EndKeyCallsForTests - ends;
            // Count the current key lookup as well as checking the limit on full histories.
            Assert.True(checkEnds < raises / 2, $"{checkEnds} end reads checking {raises} raises");
            Assert.True(applyEnds < raises / 2, $"{applyEnds} end reads applying {raises} raises");
            Assert.All(fixedOnes, r => Assert.Equal(2, Row(r, vault.Uid).Pins.Count));
            Assert.True(checkReads < raises / 2, $"{checkReads} reads of the vault's keys checking {raises} raises");
            Assert.True(applyReads < raises / 2, $"{applyReads} reads of the vault's keys applying {raises} raises");
        }

        /// <summary>
        /// Withdrawals each fixed on a coin of their own, and one Bitcoin transaction that spends every held coin with
        /// <paramref name="belowOwnOutputs"/> outputs to their address worth one sat less than their own transactions pay it: in
        /// the amount a payment of theirs may have, and never one (PaysAtLeastItsOwn).
        /// </summary>
        private async Task<(string Outcome, long OutputsLookedAt)> APaymentJustBelowWhatTheRowsOwnTransactionsPay(int held, int belowOwnOutputs)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, held).Select(_ => (vault.Script, 1_000_000L)).ToArray()));
            var fixedOnes = Enumerable.Range(0, held).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            var rows = fixedOnes.Select(r => Row(r, vault.Uid)).ToList();
            Assert.All(rows, r => Assert.Equal(VaultWithdrawalState.Pinned, r.State));
            var sats = rows.Min(r => r.Pins.Single().DestinationSats) - 1;
            var fee = rows.Min(r => BtcWithdrawals.OwedSats(r)) - sats;
            var coins = rows.Select(r => BtcAttestStore.Coin(r.Pins.Single().Inputs.Single())!).ToList();
            var outputs = Enumerable.Range(0, belowOwnOutputs).Select(_ => (Destination, sats)).ToList();
            outputs.Add((Elsewhere(), coins.Sum(c => c.ValueSats) - outputs.Sum(o => o.Item2) - fee));
            var tx = Pay(coins.Select(c =>
            {
                var split = c.Outpoint.LastIndexOf(':');
                return new OutPoint(uint256.Parse(c.Outpoint[..split]), uint.Parse(c.Outpoint[(split + 1)..]));
            }), outputs.ToArray());
            var looked = BtcWithdrawals.OutputsLookedAtForTests;
            await MineAndReport(tx);
            looked = BtcWithdrawals.OutputsLookedAtForTests - looked;
            return (string.Join("\n", fixedOnes.Select(r => Row(r, vault.Uid)).Select(r => $"{r.State}|{r.SettledTxid != null}")) + $"\nkept {BtcAttestStore.PaymentsOf(vault.Uid).Count}", looked);
        }

        [Fact]
        public async Task OutputsBelowWhatARowsOwnTransactionsPay_AreNotLookedAt_AndTheResultsAreTheSame()
        {
            const int held = 8;
            var prior = Globals.TakeoverPayoutBoundHeight;
            Globals.TakeoverPayoutBoundHeight = 1;
            try
            {
                await Start();
                var few = await APaymentJustBelowWhatTheRowsOwnTransactionsPay(held, 100);
                var many = await APaymentJustBelowWhatTheRowsOwnTransactionsPay(held, 400);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                try
                {
                    var byOutput = await APaymentJustBelowWhatTheRowsOwnTransactionsPay(held, 400);
                    Assert.Equal(byOutput.Outcome, many.Outcome);
                    Assert.True(byOutput.OutputsLookedAt > held * 400, $"{byOutput.OutputsLookedAt} outputs looked at output by output");
                }
                finally { BtcWithdrawals.PaymentIndexOffForTests = false; }
                Assert.Equal(few.Outcome, many.Outcome);
                // None of them can pay a row: none is looked at, however many there are.
                Assert.Equal(few.OutputsLookedAt, many.OutputsLookedAt);
                Assert.True(many.OutputsLookedAt < 400, $"{many.OutputsLookedAt} outputs looked at");
            }
            finally { Globals.TakeoverPayoutBoundHeight = prior; }
        }

        [Fact]
        public void APaymentsOutputForARow_IsTheSameWorkedOutOnceAsOutputByOutput()
        {
            var prior = (Globals.TakeoverPayoutBoundHeight, Globals.SignedExitPaymentSettlesHeight);
            Globals.SignedExitPaymentSettlesHeight = 1;
            Globals.TakeoverPayoutBoundHeight = 1;
            var random = new Random(1006);
            string[] destinations = { "0014aa", "0014AA", "0014Aa", "0014bb", "5120cc" };
            var own = new HashSet<string>(new[] { "5120cc" }, StringComparer.OrdinalIgnoreCase);
            int differ = 0, paid = 0;
            try
            {
                for (var t = 0; t < 40_000; t++)
                {
                    var outputs = Enumerable.Range(0, random.Next(0, 12)).Select(_ => new BtcTxOutput
                    {
                        ScriptHex = random.Next(10) == 0 ? null! : destinations[random.Next(destinations.Length)],
                        Sats = random.Next(10) == 0 ? random.Next(0, 600) : random.Next(400, 12_000),
                    }).ToList();
                    var inputSats = outputs.Sum(o => o.Sats) + random.Next(-200, 3_000);
                    var row = new VaultWithdrawalRow
                    {
                        Ref = "r", SmartContractUID = "v", State = VaultWithdrawalState.Waiting, DestinationScriptHex = destinations[random.Next(destinations.Length)],
                        AmountSats = random.Next(1_000, 12_000), ShortfallShareSats = random.Next(4) == 0 ? random.Next(-100, 2_000) : 0, IsBridgeExit = random.Next(3) == 0,
                    };
                    if (row.IsBridgeExit) row.MinPayoutShareSats = random.Next(3) == 0 ? random.Next(0, 12_000) : 0;
                    for (var i = random.Next(0, 3); i > 0; i--)
                        row.Pins.Add(new VaultPin { Txid = "p" + i, DestinationSats = random.Next(0, 12_000), IsRelease = random.Next(4) == 0, Dead = random.Next(2) == 0 });
                    var height = random.Next(2); // the payout bound and own-script attribution on or off
                    BtcWithdrawals.PaymentIndexOffForTests = true;
                    var byOutput = BtcWithdrawals.PaidOutput(row, outputs, inputSats, height, null, own);
                    BtcWithdrawals.PaymentIndexOffForTests = false;
                    var once = BtcWithdrawals.PaidOutput(row, outputs, inputSats, height, null, own);
                    var again = BtcWithdrawals.PaidOutput(row, outputs, inputSats, height, null, own); // the figures kept with the outputs
                    if (byOutput != null) paid++;
                    if (!ReferenceEquals(byOutput, once) || !ReferenceEquals(once, again)) differ++;

                    // A signed payment from an exit can replace its own pin only from the exit rule.
                    if (!row.IsBridgeExit || BtcWithdrawals.ExitsSettleBySignedPayment(height))
                    {
                        BtcWithdrawals.PaymentIndexOffForTests = true;
                        var signed = BtcWithdrawals.PaidOutput(row, outputs, inputSats, height, null, own, atLeastItsOwn: false);
                        BtcWithdrawals.PaymentIndexOffForTests = false;
                        Assert.Same(signed, BtcWithdrawals.PaidOutput(row, outputs, inputSats, height, null, own, atLeastItsOwn: false));
                    }
                }
            }
            finally
            {
                (Globals.TakeoverPayoutBoundHeight, Globals.SignedExitPaymentSettlesHeight) = prior;
                BtcWithdrawals.PaymentIndexOffForTests = false;
            }
            Assert.Equal(0, differ);
            Assert.True(paid > 1_000, $"{paid} cases paid");
        }

        [Fact]
        public async Task ACheckReadsAVaultsKeysAgain_WhenItsKeyIsWritten_HoweverTheVaultIsSpelledInTheCheck()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            foreach (var spelling in new[] { vault.Uid, vault.Uid.ToUpperInvariant(), vault.Uid + "\u200B", vault.Uid.Insert(3, "\u00AD") })
            {
                if (BtcAttestStore.ScriptRowsForVault(spelling).Count == 0) continue; // the store does not take this spelling for the vault
                using (VaultKeyCheckReads.Open())
                {
                    Assert.NotNull(VaultKeyCheckReads.CurrentKey(spelling));
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), SmartContractUID = vault.Uid, DepositAddress = "next",
                        Generation = BtcAttestStore.ScriptRowForVault(vault.Uid)!.Generation + 1, KeyUID = "next-" + Guid.NewGuid().ToString("N"),
                        Holders = key.Holders, GroupKeyHex = key.GroupKeyHex, MinSigners = key.MinSigners,
                    });
                    Assert.Equal(BtcAttestStore.ScriptRowForVault(spelling)!.ScriptHex, VaultKeyCheckReads.CurrentKey(spelling)!.ScriptHex);
                }
            }
        }

        /// <summary>
        /// The audit's shape, scaled: <paramref name="payments"/> kept payments of the vault's key that each send dust to the one
        /// address <paramref name="requests"/> requests name (a few also pay some of them), then the requests in one block, then
        /// a 30th block and a block start with the budget spent. What became of each request and payment, and the payments looked at.
        /// </summary>
        private async Task<(string Outcome, long Looked)> ManyRequestsAndPaymentsToOneAddress(int payments, int requests, bool budget)
        {
            var random = new Random(payments * 7 + requests);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 200_000L)).ToArray()));
            var txids = new List<string>();
            var i = 0;
            foreach (var coin in BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList())
            {
                var fee = 500L;
                var outputs = new List<(Script, long)> { (Destination, 546L) };
                if (i++ % 5 == 0) outputs.Add((Destination, 10_000L - fee - random.Next(0, 400))); // pays one request
                outputs.Add((vault.Script, coin.ValueSats - fee - outputs.Sum(o => o.Item2)));
                var tx = Spending(coin, outputs.ToArray());
                txids.Add(tx.GetHash().ToString());
                await MineAndReport(tx);
            }
            var txs = Enumerable.Range(0, requests).Select(n => Request(vault.Uid, 10_000, 2 + n)).ToArray();
            var looked = BtcWithdrawals.PaymentsLookedAtForTests;
            // With the budget: a small one, so that most requests are held back and matched to the payments at each block's start.
            if (budget) BtcWithdrawals.PinCoinReadBudgetForTests = 200;
            try
            {
                await ValidThenApply(Next(retry: false), txs);
                await Apply(Next(retry: true));
                await Apply(Next(retry: false));
            }
            finally { if (budget) BtcWithdrawals.PinCoinReadBudgetForTests = null; }
            looked = BtcWithdrawals.PaymentsLookedAtForTests - looked;
            var payment = BtcAttestStore.PaymentsOf(vault.Uid).ToDictionary(p => p.Txid, StringComparer.Ordinal);
            var refs = txs.Select(t => Row(t, vault.Uid).Ref).ToList();
            var outcome = string.Join("\n", txs.Select(t => Row(t, vault.Uid)).Select(r =>
                    $"{r.State}|{r.ShortfallShareSats}|{(r.SettledTxid is { } settled ? txids.IndexOf(settled) : -1)}|{r.WaitingReason}")
                .Concat(txids.Select(t => $"payment {txids.IndexOf(t)}: {(payment[t].ClaimedByRef is { } by ? refs.IndexOf(by) : -1)}")));
            return (outcome, looked);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManyRequestsToTheAddressManyKeptPaymentsPay_AreMatchedByAmount_WithTheSameResults(bool budget)
        {
            const int payments = 40, requests = 60;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            if (budget) (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (1, 1);
            BtcWithdrawals.CheckClaimByAmountForTests = true;
            BtcWithdrawals.ClaimByAmountMismatchesForTests.Clear();
            var checks = BtcWithdrawals.ClaimByAmountChecksForTests;
            try
            {
                await Start();
                var byAmount = await ManyRequestsAndPaymentsToOneAddress(payments, requests, budget);
                BtcWithdrawals.CheckClaimByAmountForTests = false;
                // Each answer by amount was the one going through the payments one by one gives, in the same block.
                Assert.Empty(BtcWithdrawals.ClaimByAmountMismatchesForTests);
                Assert.True(BtcWithdrawals.ClaimByAmountChecksForTests - checks >= requests, "too few answers checked");
                BtcWithdrawals.PaymentAmountsOffForTests = true;
                var oneByOne = await ManyRequestsAndPaymentsToOneAddress(payments, requests, budget);
                BtcWithdrawals.PaymentAmountsOffForTests = false;
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var asBefore = await ManyRequestsAndPaymentsToOneAddress(payments, requests, budget);
                BtcWithdrawals.PaymentIndexOffForTests = false;

                // Without the budget the blocks try the requests in the same order every run: the same result each way.
                if (!budget)
                {
                    Assert.Equal(asBefore.Outcome, byAmount.Outcome);
                    Assert.Equal(asBefore.Outcome, oneByOne.Outcome);
                }
                Assert.Contains("Settled|", byAmount.Outcome);
                Assert.Contains("Waiting|", byAmount.Outcome);
                // Each request was matched to each kept payment to its address: requests x payments, at each of the three blocks.
                Assert.True(byAmount.Looked * 10 < asBefore.Looked, $"{byAmount.Looked} payments looked at, {asBefore.Looked} one by one");
                Assert.True(byAmount.Looked < 4 * requests, $"{byAmount.Looked} payments looked at");
            }
            finally
            {
                (BtcWithdrawals.PaymentAmountsOffForTests, BtcWithdrawals.PaymentIndexOffForTests, BtcWithdrawals.CheckClaimByAmountForTests) = (false, false, false);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
            }
        }

        [Fact]
        public async Task APaymentSpendingManyHeldCoins_IsMatchedAgainOnlyToTheRowsTheVoidsChanged_WithTheSameResults()
        {
            const int held = 20, waiting = 60;
            await Start();
            var rows = BtcWithdrawals.RowsMatchedForTests;
            var once = await APaymentSpendingManyHeldCoins(held, waiting, 50);
            var onceRows = BtcWithdrawals.RowsMatchedForTests - rows;
            BtcWithdrawals.PaymentIndexOffForTests = true;
            try
            {
                rows = BtcWithdrawals.RowsMatchedForTests;
                var asBefore = await APaymentSpendingManyHeldCoins(held, waiting, 50);
                var asBeforeRows = BtcWithdrawals.RowsMatchedForTests - rows;
                Assert.Equal(asBefore.Outcome, once.Outcome);
                // Each held coin's holder voided, the payment was matched again to every open row at its address: coins x rows.
                Assert.True(onceRows * 5 < asBeforeRows, $"{onceRows} rows matched, {asBeforeRows} as before");
                Assert.True(onceRows < 2 * (held + waiting), $"{onceRows} rows matched");
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; }
        }

        [Fact]
        public async Task AReportSpendingAHeldCoinOfEachOfManyVaults_OffersEachSavedRowToItsOwnVaultOnly()
        {
            const int vaults = 12;
            await Start();
            var coins = new List<VaultCoinRow>();
            var fixedOnes = new List<(VfxTx Tx, string Vault)>();
            for (var v = 0; v < vaults; v++)
            {
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 20_000));
                var request = Request(vault.Uid, 15_000, 10);
                await ValidThenApply(Tip + 1, request);
                fixedOnes.Add((request, vault.Uid));
                coins.Add(BtcAttestStore.Coin(Row(request, vault.Uid).Pins.Single().Inputs.Single())!);
            }
            var tx = Pay(coins.Select(c =>
            {
                var split = c.Outpoint.LastIndexOf(':');
                return new OutPoint(uint256.Parse(c.Outpoint[..split]), uint.Parse(c.Outpoint[(split + 1)..]));
            }), (Elsewhere(), vaults * 20_000L - 5_000));
            var offered = BtcWithdrawals.RowsOfferedForTests;
            await MineAndReport(tx);
            offered = BtcWithdrawals.RowsOfferedForTests - offered;

            Assert.All(fixedOnes, f => Assert.Equal(VaultWithdrawalState.Void, Row(f.Tx, f.Vault).State));
            // Each row saved was offered to the kept rows of every vault the report had read so far: rows x vaults.
            Assert.True(offered <= 2 * vaults, $"{offered} offers of saved rows for {vaults} vaults");
        }
    }
}
