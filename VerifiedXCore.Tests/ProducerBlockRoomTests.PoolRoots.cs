using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        private static string PoolValue() => Convert.ToBase64String(PrivacyField.RandomCanonical());

        private static Transaction FromPool(string root, long timestamp, string? feeRoot = null)
        {
            var to = AKey().Address;
            var payload = new PrivateTxPayload
            {
                Version = 1, Kind = "unshield", SubType = "Unshield", Asset = "VFX",
                NullsB64 = new() { PoolValue(), PoolValue() }, SpentCommitmentTreePositions = new() { 0L, 1L },
                MerkleRootB64 = root, TransparentOutput = to, TransparentAmount = 0.1M, Fee = Globals.PrivateTxFixedFee,
                FeeInputNullifierB64 = feeRoot == null ? null : PoolValue(), FeeTreeMerkleRoot = feeRoot, FeeInputSpentTreePosition = feeRoot == null ? null : 2L
            };
            var tx = new Transaction
            {
                FromAddress = PrivacyConstants.ShieldedPoolAddress, ToAddress = to, Amount = 0.1M, Fee = 0M, Nonce = 0,
                Timestamp = timestamp, TransactionType = TransactionType.VFX_UNSHIELD,
                Data = PrivateTxPayloadCodec.SerializeToJson(payload), Signature = PrivacyConstants.PlonkSignatureSentinel
            };
            tx.BuildPrivate(Tip + 1);
            return tx;
        }

        private static void SetPoolRoot(string root)
        {
            var pool = ShieldedPoolService.GetOrCreateState("VFX");
            pool.CurrentMerkleRoot = root;
            pool.TotalShieldedSupply = 10M;
            Assert.True(PrivacyDbContext.PoolState().Update(pool));
        }

        [Fact]
        public async Task ChangedPoolRootLeavesOnlyTheCurrentRowForFullVerification()
        {
            try
            {
                await Start();
                ClockStandsStill();
                var old = PoolValue();
                var current = PoolValue();
                SetPoolRoot(old);
                var rows = Enumerable.Range(0, 12).Select(i => FromPool(old, Now - 13 + i)).ToList();
                await PoolWhileLive(rows);
                SetPoolRoot(current);
                var live = FromPool(current, rows[6].Timestamp);
                await PoolWhileLive(new[] { live });
                rows.Insert(6, live);
                var reads = 0;
                DbContext.DB_Privacy = WatchedStore.InPlaceOf(DbContext.DB_Privacy, DbContext.RSRV_DB_PRIVACY, (method, name) =>
                {
                    if (method == "Query" && name == PrivacyDbContext.PRIV_POOL_STATE) reads++;
                });
                var check = new ProposalPrecheck(Tip + 1, rows);
                foreach (var tx in rows) Assert.Equal(tx == live, check.DeadReason(tx) == null);
                Assert.Equal(1, reads);
                await OnlyLiveCallChecked(rows, live);
            }
            finally { RestoreLanes(); }
        }

        [Fact]
        public async Task UnreadablePoolRootLeavesTheDecisionToVerification()
        {
            await Start();
            var old = PoolValue();
            var current = PoolValue();
            SetPoolRoot(current);
            var reads = 0;
            DbContext.DB_Privacy = WatchedStore.InPlaceOf(DbContext.DB_Privacy, DbContext.RSRV_DB_PRIVACY, (method, name) =>
            {
                if (method == "Query" && name == PrivacyDbContext.PRIV_POOL_STATE && ++reads == 1)
                    throw new IOException("The first root read failed.");
            });
            var check = new ProposalPrecheck(Tip + 1);
            var stale = FromPool(old, Now);
            Assert.Null(check.DeadReason(stale));
            Assert.Null(check.DeadReason(FromPool(current, Now)));
            Assert.Equal(1, reads);
            var next = new ProposalPrecheck(Tip + 1);
            Assert.NotNull(next.DeadReason(stale));
            Assert.Null(next.DeadReason(FromPool(current, Now)));
            Assert.NotNull(next.DeadReason(FromPool(current, Now, old)));
            Assert.Equal(2, reads);
        }
    }
}
