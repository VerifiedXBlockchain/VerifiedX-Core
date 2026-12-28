using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task PaymentWindow_UsesOnlyTheIndex_AcrossReplacementRollbackAndRestart()
        {
            await Start();
            const string vault = "Vault:1";
            var other = new string('v', 210) + ":2";
            KeptAtHeight(vault, 1, 99, "51", 500);
            KeptAtHeight(vault, 2, 100, "51", 501);
            KeptAtHeight(vault, 3, 100, "51", 502);
            KeptAtHeight(other, 4, 101, "51", 503);
            var counts = CountedAttestStore.Install();
            var db = BtcAttestStore.Db;
            var plan = db.GetCollection(BtcAttestStore.PaymentHeights).Query()
                .Where(BtcAttestStore.PaymentHeightRange(db, vault, 100)).Select("{ exists: ANY(*._id) }").GetPlan();
            Assert.Equal("index", plan["lookup"]["loader"].AsString);
            Assert.StartsWith("INDEX RANGE", plan["index"]["mode"].AsString);
            void Check(string uid, long from)
            {
                var expected = BtcAttestStore.PaymentsOf(uid).Any(p => p.SeenAtVfxHeight >= from);
                counts.Reset();
                Assert.Equal(expected, BtcAttestStore.HasPaymentsSeenSince(uid, from));
                Assert.Equal(0, counts.Queries(BtcAttestStore.Payments));
            }
            foreach (var uid in new[] { vault, "VAULT:1", "va\u200dult:1", other, "|long", "Vault:12" })
                foreach (var from in new long[] { -1, 99, 100, 101, 102 }) Check(uid, from);
            var moved = BtcAttestStore.PaymentsOf(vault).Where(p => p.SeenAtVfxHeight == 100).ToList();
            Assert.Equal(2, moved.Count);
            moved[0].SeenAtVfxHeight = 98;
            BtcAttestStore.SavePayment(moved[0]);
            Check(vault, 100);
            BtcAttestStore.Db.BeginTrans();
            try
            {
                moved[1].SeenAtVfxHeight = 98;
                BtcAttestStore.SavePayment(moved[1]);
                Check(vault, 100);
                Check(vault, 99);
            }
            finally { DbContext.Rollback("test", "restore the payment window"); }
            Check(vault, 100);
            BtcAttestStore.SavePayment(moved[1]);
            counts = CountedAttestStore.Install();
            Check(vault, 100);
            Check(vault, 99);
            Check(other, 101);
        }
    }
}
