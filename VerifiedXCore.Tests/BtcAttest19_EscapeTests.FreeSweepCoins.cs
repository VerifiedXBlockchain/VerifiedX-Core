using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task FreeSweepCoinsStayUntilTheirKeyChanges_EvenWhenTwoPinsTradePlaces()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var first = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            ReplaceTheKey(vault);
            var second = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            ReplaceTheKey(vault);
            const int n = BtcCanonicalWithdrawal.MaxInputs + 5;
            SeedCoins(vault, first, n, _ => 5_000, tag: "old");
            SeedCoins(vault, null, 1, _ => 5_000, tag: "early");
            SeedCoins(vault, second, n, _ => 6_000, tag: "later");
            using var counts = CountedAttestStore.Install();
            var db = BtcAttestStore.Db;
            var early = BtcAttestStore.FreeCoinsOf(vault).Single(c => c.ScriptHex == null);
            var named = BtcAttestStore.FreeCoinsOf(vault).First(c => c.ScriptHex == first);
            var other = BtcAttestStore.FreeCoinsOf(vault).First(c => c.ScriptHex == first && c.Outpoint != named.Outpoint);
            long Check(int read)
            {
                var fresh = BtcWithdrawals.ReadSweepFeesAhead(vault, db, Tip + 1, useTotals: false);
                counts.Reset();
                Assert.Equal(fresh, BtcWithdrawals.ReadSweepFeesAhead(vault, db, Tip + 1));
                Assert.Equal(read, counts.Documents(BtcAttestStore.Coins));
                return fresh;
            }
            (VaultCoinRow, VaultCoinRow) Pin(VaultCoinRow coin)
            {
                var next = BtcAttestStore.Coin(coin.Outpoint)!;
                next.Status = VaultCoinStatus.Pinned;
                next.PinnedToRef = "wait";
                return (next, coin);
            }
            var before = Check(2 * n + 1);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = $"{999:x64}:0", SmartContractUID = "other", ScriptHex = first,
                Status = VaultCoinStatus.Unspent, ValueSats = 5000, CreatedInHeight = 1 }, null);
            // The unrelated coin shares the script, so a cold range also visits it before filtering by vault.
            Assert.Equal(before, Check(0));
            Assert.True(db.BeginTrans());
            try
            {
                BtcAttestStore.SaveCoinHolders(new[] { Pin(early) });
                Assert.NotEqual(before, Check(n + 1));
                Check(0);
            }
            finally { Assert.True(db.Rollback()); }
            Assert.Equal(before, Check(n + 2));
            BtcAttestStore.SaveCoinHolders(new[] { Pin(named) });
            Check(n + 1);
            BtcAttestStore.SaveCoinHolders(new[] { (named, BtcAttestStore.Coin(named.Outpoint)!), Pin(other) });
            Check(n + 1);
            BtcAttestStore.SaveCoin(other, BtcAttestStore.Coin(other.Outpoint));
            Assert.Equal(before, Check(n + 2));
            BtcAttestStore.RebuildKeyCoins();
            Assert.Equal(before, Check(2 * n + 2));
        }
    }
}
