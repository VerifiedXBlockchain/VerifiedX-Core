using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight exits waiting on a vault share what a retry reads of it; a fixed exit leaves the vault's keys,
    /// whether its key can sign and its kept payments to the next one, and each exit's parts ask whether the key can sign once a pass.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExitsFixedOneAfterAnotherInAReportsRetry_ReadTheVaultsKeysOnce(bool waiting)
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                Globals.CoinsInValueOrderHeight = 1;
                await Start();
                var (vault, script, burns) = await VaultWithWaitingExits(exits: 6, smallCoins: 0);
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3)) await Apply(Tip + 1);

                var keyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                // Coins for all six (fixed one after another), or a coin too small for any (each waits on).
                var coins = Enumerable.Range(0, waiting ? 1 : burns.Length).Select(_ => Pay(script, waiting ? 1_000 : 60_000)).ToArray();
                await ReportWith(_btc.Mine(coins));
                var vaultKeyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - keyReads;

                Assert.All(burns, b => Assert.Equal(waiting ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Pinned, Part(b, vault).State));
                // Each exit fixed made the next one read every key of the vault again: to ask whether its key can sign, whether its
                // destination is the vault's and which coins it may be built on. Now a few times for the report.
                Assert.True(vaultKeyReads < burns.Length, $"{vaultKeyReads} reads of the vault's keys by a report's retry of {burns.Length} exits");
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }

        [Fact]
        public async Task ExitsCheckedTogether_ReadTheirVaultsKeysOnce_NotForEachPart()
        {
            const int exits = 6;
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 2_000_000);
            var locks = new System.Collections.Generic.List<string>();
            for (var i = 0; i < exits; i++) locks.Add(await Lock(vault.Uid, 0.0003M));
            var txs = locks.Select(l => Exit(NewBurn(), BtcDest, (l, vault.Uid, 0.0003M))).ToArray();

            // Put in the pool as a peer's delivery leaves them, and checked together by a block's building.
            foreach (var tx in txs)
            {
                tx.TransactionRating = VerifiedXCore.Models.TransactionRating.A;
                VerifiedXCore.Extensions.DbExtensions.InsertSafe(VerifiedXCore.Data.TransactionData.GetPool(), tx);
            }
            var reads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            try { Assert.Equal(exits, (await VerifiedXCore.Data.TransactionData.ProcessTxPool()).Count); }
            finally { VerifiedXCore.Data.TransactionData.GetPool().DeleteAll(); }
            var vaultKeyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - reads;

            // Checked as a block's building checks them: each exit's part asked whether its destination is the vault's own address,
            // reading every key of the vault for it.
            Assert.True(vaultKeyReads < exits, $"{vaultKeyReads} reads of the vault's keys checking {exits} exits");
        }

        /// <summary>
        /// An exit recorded on a vault with kept payments of its key to the exit's address: from WithdrawalMatchBudgetHeight its
        /// parts' matching to them counts for the block's budget, though it is outside a retry pass (and never held back there);
        /// below the height it counts nothing, as before.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnExitRecordedOnAVaultWithKeptPayments_CountsItsMatchingForTheBlocksBudget_FromTheHeight(bool fromTheHeight)
        {
            const int payments = 8;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VreeActivationHeight) = (1, 1, 1); // payments are kept (attributed by destination)
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 2_000_000);
                var lockId = await Lock(vault.Uid, 0.0003M);
                // Payments of the vault's key that each send dust to the exit's address and pay nothing open: kept.
                var destination = NBitcoin.BitcoinAddress.Create(BtcDest, NBitcoin.Network.Main).ScriptPubKey;
                for (var i = 0; i < payments; i++)
                {
                    var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderByDescending(c => c.ValueSats).First();
                    var split = coin.Outpoint.LastIndexOf(':');
                    var spend = Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                        (destination, 546L), (vault.Script, coin.ValueSats - 546 - 500));
                    await Report(_btc.Mine(spend));
                }
                Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                while (IsLook(Tip + 1)) await Apply(Tip + 1);

                var exit = Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.0003M));
                var (ok, why) = await Verify(exit, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, exit);
                var used = BtcWithdrawals.VaultMatchUsedForTests(vault.Uid);

                // Its part was matched to the kept payments when it was recorded: counted for its vault from the height, the payments
                // read and each one to its address; before it, nothing is counted for that (its try itself is, from CoinsInValueOrderHeight).
                if (fromTheHeight) Assert.True(used >= payments + BtcWithdrawals.PinMatchCharge + payments, $"{used} counted");
                else Assert.Equal(0, used);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneHundredExitsRecordedTogether_ReadTheSameVaultsKeptPaymentsOnce(bool extraRoom)
        {
            const int exits = 100, payments = 24;
            var priorLimit = BtcWithdrawals.PinCoinReadBudgetForTests;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = (1, 1, 1, 1);
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 5_000_000);
                var locks = Enumerable.Range(0, exits).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
                await Apply(Tip + 1, locks.Select(id => LockTx(vault.Uid, id, 0.0003M)).ToArray());
                Assert.All(locks, id => Assert.NotNull(VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GetByLockId(id)));
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100)); // holds the only free coin
                while (IsLook(Tip + 1)) await Apply(Tip + 1);

                var script = NBitcoin.BitcoinAddress.Create(BtcDest, NBitcoin.Network.Main).ScriptPubKey.ToHex();
                using (VerifiedXCore.Data.StateWriteContext.WritingAt(Tip))
                    for (var n = 1; n <= payments; n++)
                        BtcAttestStore.SavePayment(new VaultPaymentRow
                        {
                            SmartContractUID = vault.Uid, Txid = n.ToString("x64"), SeenAtVfxHeight = Tip, BitcoinHeight = n,
                            InputSats = 1_046, Outputs = new List<BtcTxOutput> { new() { ScriptHex = script, Sats = 546 } }
                        });

                var burns = locks.Select(_ => NewBurn()).ToArray();
                var batch = locks.Select((id, i) => Exit(burns[i], BtcDest, (id, vault.Uid, 0.0003M))).ToArray();
                using var counts = CountedAttestStore.Install();
                KeptPaymentsCache.ClearForTests();
                // A new exit starts its own pass. Each pays 26 for the window (24 rows, 24 outputs),
                // then 4 for the match and 25 for this address. One vault has 5,000 units by default.
                var limit = BtcWithdrawals.PinCoinReadBudget * (extraRoom ? 2 : 1);
                BtcWithdrawals.PinCoinReadBudgetForTests = extraRoom ? limit : null;
                const int perExit = 26 + 4 + 25;
                var tried = Math.Min(exits, (limit / 10 + perExit - 1) / perExit);
                var before = BtcWithdrawals.ClaimsMatchedForTests;
                await Apply(Tip + 1, batch);
                Assert.Equal(extraRoom ? 100 : 91, tried);
                Assert.Equal(tried, BtcWithdrawals.ClaimsMatchedForTests - before);
                Assert.Equal(payments, counts.Documents(BtcAttestStore.Payments));
                Assert.All(burns, burn => Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State));
                Assert.Equal(tried * perExit, BtcWithdrawals.VaultMatchUsedForTests(vault.Uid));
                Assert.Equal(exits - tried, burns.Count(b => Part(b, vault.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason));
            }
            finally
            {
                BtcWithdrawals.PinCoinReadBudgetForTests = priorLimit;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = prior;
            }
        }

        [Theory]
        [InlineData(100)]
        [InlineData(12)]
        public async Task AnAdmittedExit_FinishesTheFirstBookingLookupOfBothVaults(int budget)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                Globals.VreeActivationHeight, Globals.DepthAtCreditHeight, Globals.SignedPaymentSettlesHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                    Globals.VreeActivationHeight, Globals.DepthAtCreditHeight, Globals.SignedPaymentSettlesHeight) = (1, 1, 1, 1, 1, 1);
                await Start();
                var vaults = new[] { await CreateVault(H1 + 1), await CreateVault(H1 + 2) };
                var locks = new List<string>();
                foreach (var vault in vaults)
                {
                    await Deposit(vault.Script, 2_000_000);
                    locks.Add(await Lock(vault.Uid, 0.0003M));
                }
                while (IsLook(Tip + 1)) await Apply(Tip + 1);
                var script = "0014" + new string('c', 40);
                using (VerifiedXCore.Data.StateWriteContext.WritingAt(Tip))
                    foreach (var vault in vaults)
                    {
                        BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                        {
                            Ref = "held-" + vault.Uid, SmartContractUID = vault.Uid, DestinationScriptHex = script,
                            State = VaultWithdrawalState.Held, AmountSats = 51_000, HeldUntilVfxHeight = Tip + 100
                        });
                        for (var n = 1; n <= 12; n++)
                            BtcAttestStore.SavePayment(new VaultPaymentRow
                            {
                                SmartContractUID = vault.Uid, Txid = n.ToString("x64"), SeenAtVfxHeight = Tip, BitcoinHeight = n,
                                InputSats = 41_000, Outputs = new List<BtcTxOutput> { new() { ScriptHex = script, Sats = 40_000 } }
                            });
                    }
                // Each first lookup takes 13 units, above a vault's share in both runs.
                // In the second run even the first vault alone takes more than the block.
                BtcWithdrawals.PinCoinReadBudgetForTests = budget;
                var burn = NewBurn();
                var before = BtcWithdrawals.ClaimsMatchedForTests;
                await Mine(Exit(burn, BtcDest, (locks[0], vaults[0].Uid, 0.0003M), (locks[1], vaults[1].Uid, 0.0003M)));
                Assert.Equal(2, BtcWithdrawals.ClaimsMatchedForTests - before);
                foreach (var vault in vaults)
                {
                    Assert.True(BtcWithdrawals.VaultMatchUsedForTests(vault.Uid) >= 13);
                    Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault.Uid).State);
                }
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                    Globals.VreeActivationHeight, Globals.DepthAtCreditHeight, Globals.SignedPaymentSettlesHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
            }
        }

        /// <summary>
        /// An exit over two vaults, waiting, each vault with kept payments of its key to the exit's address, and a block's budget
        /// that matching one part spends: from WithdrawalMatchBudgetHeight the exit is tried in full, so both its parts are matched
        /// to their vaults' payments before either is fixed (one not matched could be fixed on coins while a payment pays it).
        /// </summary>
        [Fact]
        public async Task AnExitOverTwoVaults_TriedInFull_HasEveryPartMatched_ThoughTheFirstSpentTheBudget()
        {
            const int payments = 60;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, Globals.DepthAtCreditHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VreeActivationHeight, Globals.DepthAtCreditHeight) = (1, 1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = 1;
                await Start();
                var vaults = new[] { await CreateVault(H1 + 1), await CreateVault(H1 + 2) };
                var locks = new List<string>();
                foreach (var vault in vaults)
                {
                    await Deposit(vault.Script, 2_000_000);
                    locks.Add(await Lock(vault.Uid, 0.0003M));
                    await Mine(Request(vault.Uid, 0.001M, feeRate: 100)); // holds the vault's only large coin
                }
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (locks[0], vaults[0].Uid, 0.0003M), (locks[1], vaults[1].Uid, 0.0003M)));
                Assert.All(vaults, v => Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, v.Uid).State));
                // Kept payments of each vault's key that send dust to the exit's address and pay nothing open.
                var destination = NBitcoin.BitcoinAddress.Create(BtcDest, NBitcoin.Network.Main).ScriptPubKey;
                foreach (var vault in vaults)
                {
                    await Report(_btc.Mine(Enumerable.Range(0, payments).Select(_ => Pay(vault.Script, 2_000)).ToArray()));
                    var spends = BtcAttestStore.FreeCoinsOf(vault.Uid).Select(coin =>
                    {
                        var split = coin.Outpoint.LastIndexOf(':');
                        return Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                            (destination, 546L), (vault.Script, coin.ValueSats - 546 - 300));
                    }).ToArray();
                    await Report(_btc.Mine(spends));
                    Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                }
                Assert.All(vaults, v => Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, v.Uid).State));
                while (!IsLook(Tip + 1)) await Apply(Tip + 1);

                // The block's budget one unit short of spent when the exit is tried: matching its first part spends it, so its second
                // part is matched only because the exit is tried in full.
                const int budget = 10_000;
                BtcWithdrawals.PinCoinReadBudgetForTests = budget;
                BtcWithdrawals.PinBudgetStartsUsedForTests = budget - 1;
                var matched = BtcWithdrawals.ClaimsMatchedForTests;
                await Apply(Tip + 1); // the 30th block: every waiting exit part is tried
                Assert.True(BtcWithdrawals.ClaimsMatchedForTests - matched >= 2, $"{BtcWithdrawals.ClaimsMatchedForTests - matched} part(s) matched");
                Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= budget, "the budget was not spent by the first part");
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, Globals.DepthAtCreditHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
            }
        }
    }
}
