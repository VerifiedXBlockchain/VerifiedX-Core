using System;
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

            var reads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            using (VaultFigureReads.Open())
            using (VaultKeyCheckReads.Open())
                foreach (var tx in txs)
                {
                    var (ok, why) = await Verify(tx, Tip + 1);
                    Assert.True(ok, why);
                }
            var vaultKeyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - reads;

            // Checked as a block's check checks them: each exit's part asked whether its destination is the vault's own address,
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
                var used = BtcWithdrawals.PinBudgetUsedForTests;

                // Its part was matched to the kept payments when it was recorded: counted from the height, the payments read and each
                // one to its address; before it, nothing is counted for that.
                if (fromTheHeight) Assert.True(used >= payments + BtcWithdrawals.PinMatchCharge + payments, $"{used} counted");
                else Assert.True(used < payments, $"{used} counted");
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = prior; }
        }
    }
}
