using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key made on another branch is judged by the key it names and those recorded beside it, looked up and not walked to: through
    /// blocks it is recorded at a cost that does not follow how many keys the vault has replaced.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>The mempool, a block's validation and its apply, of a vault that replaced this many keys before: the keys named are read, none walked to.</summary>
        [Theory]
        [InlineData(200)]
        [InlineData(1_000)]
        public async Task ASiblingIsRecorded_WithoutReadingTheKeysReplacedBefore(int replaced) => await WithSiblingRules(true, async () =>
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            ReplacedKeysSeed.Keys(new[] { vault.Uid }, replaced, Signers.Select(s => s.Address).ToList(), Tip);
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).UpdateMany("{ RekeyDueSinceVfxHeight: INT64(1) }", "RetiredAtVfxHeight > 0"); // as each was when it was replaced
            BtcAttestStore.RebuildKeyCoins();
            BtcAttestStore.NoteScriptsWritten();
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var k0 = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var ceremonies = Enumerable.Range(0, 3).Select(i => Ceremony(vault.Uid, stillHere, 2, stillHere[i].Address)).ToList();
            await Mine(RekeyTx(vault.Uid, ceremonies[0].Proof));

            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            Assert.True((await Verify(RekeyTx(vault.Uid, ceremonies[1].Proof), Tip + 1)).Item1); // what is read once a start
            counts.Reset();
            var tx = RekeyTx(vault.Uid, ceremonies[2].Proof);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            Assert.InRange(counts.Documents(BtcAttestStore.Scripts), 1, 12);
            Assert.InRange(counts.Documents(BtcAttestStore.RekeyTargets), 1, 6);
            await Mine(tx);
            Assert.Equal(k0.ScriptHex, BtcAttestStore.ScriptRow(ceremonies[2].Script.ToHex())!.SiblingOfScriptHex);
            return true;
        });
    }
}
