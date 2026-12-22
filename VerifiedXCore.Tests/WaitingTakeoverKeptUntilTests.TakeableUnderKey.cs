using System;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class WaitingTakeoverKeptUntilTests
    {
        /// <summary>
        /// The coins a withdrawal may take under a key of its vault are the ones whose own key lookup finds that key
        /// (BtcAttestStore.ScriptRowOfCoin, coin by coin, as before), for every key, fee rate and height: coins of the current
        /// key, of the replaced key, of both, recorded without a script (the first key's), held by two rows, and on a vault
        /// with no key rows. The keys are looked up once per script in each read of the pinned withdrawals, not per coin.
        /// </summary>
        [Fact]
        public void TheCoinsAKeyMayTake_AreTheOnesFoundUnderIt_CoinByCoin_AtEveryRateAndHeight()
        {
            var vaults = Seed();
            var a = vaults[0];
            var keys = BtcAttestStore.ScriptRowsForVault(a.Uid);
            Assert.Equal(new[] { a.Old, a.Current }, keys.Select(k => k.ScriptHex));
            var rates = new long[] { 1, 2, 3, 4, 5, 10, 11, 12, 13, 20, 21, 40, 41, 100 };
            var compared = 0;
            for (var height = Base; height <= Base + 300; height += 10)
                foreach (var vault in vaults)
                    foreach (var key in keys)
                        foreach (var rate in rates)
                        {
                            var earlier = BtcWithdrawals.TakeableCoins(vault.Uid, rate, height, null)
                                .Where(t => string.Equals(BtcAttestStore.ScriptRowOfCoin(t.Coin)?.ScriptHex, key.ScriptHex, StringComparison.Ordinal))
                                .Select(t => (t.Coin.Outpoint, Holders: string.Join(",", t.Holders.Select(h => h.Ref)))).ToList();
                            var lookups = BtcAttestStore.ScriptRowOfCoinCallsForTests;
                            var now = BtcWithdrawals.TakeableCoins(vault.Uid, rate, height, null, under: key)
                                .Select(t => (t.Coin.Outpoint, Holders: string.Join(",", t.Holders.Select(h => h.Ref)))).ToList();
                            Assert.Equal(earlier, now);
                            // The coins' scripts: the current key's, the old key's and none (the first key's), each looked up once.
                            Assert.True(BtcAttestStore.ScriptRowOfCoinCallsForTests - lookups <= 3);
                            if (now.Count > 0) compared++;
                        }
            // Coins were takeable under each key, so the comparison was not of empty lists alone.
            Assert.True(compared > 0);
            foreach (var key in keys)
                Assert.NotEmpty(BtcWithdrawals.TakeableCoins(a.Uid, 100, Base + 300, null, under: key));
        }
    }
}
