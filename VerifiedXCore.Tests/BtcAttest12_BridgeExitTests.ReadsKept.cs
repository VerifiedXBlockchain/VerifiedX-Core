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
    }
}
