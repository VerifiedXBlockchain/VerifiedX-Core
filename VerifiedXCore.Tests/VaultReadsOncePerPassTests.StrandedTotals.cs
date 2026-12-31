using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(12)]
        public async Task AStrandedTotal_TakesOneLookupPerAmount(int number)
        {
            await Start();
            using var counts = CountedAttestStore.Install();
            using var write = StateWriteContext.WritingAt(Tip);
            const string uid = "stranded-sums";
            for (int i = 1; i <= number; i++)
            {
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = uid, ScriptHex = OutputKey(i), Generation = i,
                    RetiredAtVfxHeight = 1, StrandedSinceVfxHeight = 2
                });
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    SmartContractUID = uid, ScriptHex = OutputKey(i), Outpoint = $"{i:x64}:0",
                    ValueSats = 2_000, Status = VaultCoinStatus.Pinned, BacksNothing = i == 1
                }, null);
            }
            counts.Reset();
            Assert.Equal(number * 2_000L, BtcVaultKeys.StrandedSats(uid));
            Assert.Equal(0, BtcVaultKeys.UnbackedSats(uid));
            Assert.Equal(2, counts.Queries(BtcAttestStore.HeldByKey));
            Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));
            Assert.Equal(0, counts.Queries(BtcAttestStore.Coins));
        }

        [Fact]
        public async Task AStrandedTotal_FollowsTheFirstKeyAndKeepsCoinSpellingsApart()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var db = BtcAttestStore.Db;
            const string vault = "same-vault", other = "same-\u00advault";
            Assert.Equal(0, db.Collation.Compare(vault, other));
            void Save(int n, string uid, string? script) => BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = uid, ScriptHex = script, Outpoint = $"{n:x64}:0", ValueSats = 1000 * n,
                Status = VaultCoinStatus.Pinned, BacksNothing = script == null
            }, null);
            Save(1, vault, null);
            Save(2, other, null);
            Save(3, vault, OutputKey(15).ToUpperInvariant());
            Save(4, other, OutputKey(15));
            var first = new VaultDepositScriptRow
            {
                SmartContractUID = vault, ScriptHex = OutputKey(15), Generation = 1,
                RetiredAtVfxHeight = 1, StrandedSinceVfxHeight = 2
            };
            void Check(long named, long alias, long early, long aliasEarly)
            {
                Assert.Equal(named, BtcVaultKeys.StrandedSats(vault));
                Assert.Equal(alias, BtcVaultKeys.StrandedSats(other));
                Assert.Equal(early, BtcAttestStore.StrandedAmount(vault, true, db));
                Assert.Equal(aliasEarly, BtcAttestStore.StrandedAmount(other, true, db));
            }
            Check(0, 0, 0, 0);
            BtcAttestStore.SaveScript(first);
            Check(4000, 6000, 1000, 2000);
            var sibling = new VaultDepositScriptRow
            {
                SmartContractUID = other, ScriptHex = OutputKey(16), Generation = 1, SiblingOfScriptHex = first.ScriptHex
            };
            BtcAttestStore.SaveScript(sibling);
            Check(3000, 4000, 0, 0);
            Assert.True(db.BeginTrans());
            try
            {
                sibling.StrandedSinceVfxHeight = 5;
                BtcAttestStore.SaveScript(sibling);
                first.StrandedSinceVfxHeight = 0;
                BtcAttestStore.SaveScript(first);
                Check(1000, 2000, 1000, 2000);
            }
            finally { DbContext.Rollback("test", "undo the key changes"); }
            Check(3000, 4000, 0, 0);
            BtcAttestStore.RebuildHeldByKey();
            Check(3000, 4000, 0, 0);
        }
    }
}
