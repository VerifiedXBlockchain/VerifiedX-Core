using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task AFreeSetReadInACallersTransaction_IsPrivateEvenAfterAWrite()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            SeedCoins(uid, script, 3, i => 100_000 + i);
            using var reads = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            BtcAttestStore.FreeSet Read() => BtcAttestStore.FreeForSweep(uid, script, true, db);

            Assert.True(db.BeginTrans());
            try
            {
                Assert.NotSame(Read(), Read());
                var coin = BtcAttestStore.FreeCoinsOf(uid)[0];
                coin.Status = VaultCoinStatus.Pinned;
                coin.PinnedToRef = "held";
                BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint), db);
                var written = Read();
                Assert.Equal(2, written.Count);
                Assert.NotSame(written, Read());
            }
            finally { Assert.True(db.Rollback()); }

            var original = Read();
            Assert.Equal(3, original.Count);
            Assert.True(db.BeginTrans());
            try { Assert.Same(original, Read()); }
            finally { Assert.True(db.Rollback()); }
        }

    }
}
