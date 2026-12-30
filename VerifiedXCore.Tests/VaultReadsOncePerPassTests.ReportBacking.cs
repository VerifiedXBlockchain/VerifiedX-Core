using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task APaymentsOutputs_ReadItsInputsOnceForBacking()
        {
            var before = (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight);
            try
            {
                Globals.CoinBacksHeight = Globals.VaultMadeWithinInputsHeight = 1;
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                const int count = 100;
                var incoming = Pay(null, Enumerable.Repeat((vault.Script, 120_000L), count).ToArray());
                await MineAndReport(incoming);
                var inputs = BtcAttestStore.FreeCoinsOf(vault.Uid);
                Assert.Equal(count, inputs.Count);
                var payment = Pay(inputs.Select(OutPointOf), Enumerable.Repeat((vault.Script, 119_000L), count).ToArray());
                using var counts = CountedAttestStore.Install();
                await MineAndReport(payment);
                // Includes the scanner, verification, block start and the writes as well as the backing check.
                var rows = counts.Documents(BtcAttestStore.Coins);
                Assert.InRange(rows, count, 20L * count);
                var outputs = BtcAttestStore.FreeCoinsOf(vault.Uid);
                Assert.Equal(count, outputs.Count);
                Assert.All(outputs, coin =>
                {
                    Assert.True(coin.VaultMade);
                    Assert.False(coin.BacksNothing);
                    Assert.Equal(119_000, coin.ValueSats);
                });
            }
            finally { (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight) = before; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BackingOfAnOutput_FollowsItsOwnVaultAndPayment_ThroughASecondSpend(bool withinInputs)
        {
            var before = (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight);
            try
            {
                Globals.CoinBacksHeight = 1;
                Globals.VaultMadeWithinInputsHeight = withinInputs ? 1 : long.MaxValue;
                await Start();
                var second = await VaultOfKeys(2);
                var old = Script.FromHex(BtcAttestStore.FirstScriptRowForVault(second.Uid)!.ScriptHex);
                var first = await CreateVault(Tip + 1, keyHolders: Signers);
                var deposits = Pay(null, (first.Script, 120_000), (old, 120_000), (second.Script, 120_000));
                await MineAndReport(deposits);
                OutPoint Input(int n) => new OutPoint(deposits.GetHash(), n);
                VaultCoinRow Coin(NBitcoin.Transaction tx, int n) =>
                    BtcAttestStore.Coin(BtcAttestStore.OutpointKey(tx.GetHash().ToString(), n))!;
                Assert.False(Coin(deposits, 0).BacksNothing);
                Assert.True(Coin(deposits, 1).BacksNothing);
                Assert.False(Coin(deposits, 2).BacksNothing);

                var both = Pay(new[] { Input(0), Input(1) }, (first.Script, 119_000), (old, 59_000), (old, 59_000));
                var other = Pay(new[] { Input(2) }, (old, 119_000));
                var next = Pay(new[] { new OutPoint(both.GetHash(), 1) }, (old, 58_000));
                var results = new System.Collections.Generic.List<(bool Kept, bool Fresh)>();
                BtcAttestApply.CheckBackingForTests = (kept, fresh) => results.Add((kept, fresh));
                try { await MineAndReport(both, other, next); }
                finally { BtcAttestApply.CheckBackingForTests = null; }
                Assert.Equal(5, results.Count);
                Assert.All(results, result => Assert.Equal(result.Fresh, result.Kept));
                Assert.False(Coin(both, 0).BacksNothing);
                Assert.True(Coin(both, 1).BacksNothing);
                Assert.True(Coin(both, 2).BacksNothing);
                Assert.False(Coin(other, 0).BacksNothing);
                Assert.Equal(VaultCoinStatus.Spent, Coin(both, 1).Status);
                Assert.True(Coin(next, 0).VaultMade);
                Assert.True(Coin(next, 0).BacksNothing);
            }
            finally { (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight) = before; }
        }
    }
}
