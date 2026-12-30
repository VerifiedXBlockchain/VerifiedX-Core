using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>A payment that spends many coins of a vault and pays it many outputs: what it spent is read once, not again for each output.</summary>
        [Fact]
        public async Task CreditingTheOutputsOfAPaymentOfManyCoins_ReadsWhatItSpentOnce()
        {
            const int inputs = 200;
            var prior = Globals.CoinBacksHeight;
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                Globals.CoinBacksHeight = 1;
                await Start();
                while (Tip < H1 + 16) await Apply(Tip + 1);
                async Task<long> Read(int outputs)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    var deposit = Pay(null, Enumerable.Repeat((vault.Script, 60_000L), inputs).ToArray());
                    await MineAndReport(deposit);
                    var payment = Pay(Enumerable.Range(0, inputs).Select(i => new OutPoint(deposit, i)).ToArray(), Enumerable.Repeat((vault.Script, 50_000L), outputs).ToArray());
                    using var counts = CountedAttestStore.Install();
                    counts.Reset();
                    await MineAndReport(payment);
                    var made = BtcAttestStore.FreeCoinsOf(vault.Uid);
                    Assert.Equal(outputs, made.Count);
                    Assert.All(made, coin => Assert.Equal((true, false), (coin.VaultMade, coin.BacksNothing)));
                    return counts.Documents(BtcAttestStore.Coins);
                }
                var (few, many) = (await Read(10), await Read(110));
                Assert.InRange(few, inputs, 10 * inputs);
                Assert.InRange(many - few, 0, 100 * 10);                                                    // was 100 * 200 more
            }
            finally { Globals.CoinBacksHeight = prior; }
        }
    }
}
