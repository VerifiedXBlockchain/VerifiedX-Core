using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From ReplacedKeyCoinsHeight a re-key mined on another branch for a key this vault has replaced (a sibling) is recorded on
    /// the conditions true when that key fell due: its UID names the key whatever block it fell due at there, its
    /// participants are judged as the validators stood then, and the cap counts only siblings holding coins. Below the
    /// height each of these refused it, and Bitcoin paid to its key on that branch could not be moved again.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private async Task<T> WithSiblingRules<T>(bool fromTheHeight, System.Func<Task<T>> body)
        {
            var prior = (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (1, fromTheHeight ? 1 : long.MaxValue);
            try { return await body(); }
            finally { (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReKeyMadeWhereTheKeyFellDueAtAnotherBlock_IsRecorded_FromTheHeight(bool fromTheHeight) => await WithSiblingRules(fromTheHeight, async () =>
        {
            var (vault, k0, _, ceremonies) = await DueWithCeremonies(1);
            // The other branch had the key fall due seven blocks later, and its ceremony named the next key as fixed there.
            var there = Ceremony(vault, Signers.Take(3), 2, Signers[1].Address, dueOnOtherBranch: k0.RekeyDueSinceVfxHeight + 7);
            await Mine(RekeyTx(vault, ceremonies[0].Proof));
            if (!fromTheHeight)
            {
                await Refused(RekeyTx(vault, there.Proof), "is not due for replacement");
                return true;
            }
            await Mine(RekeyTx(vault, there.Proof));
            var sibling = BtcAttestStore.ScriptRowsForVault(vault).Single(k => k.KeyUID == there.KeyUid);
            Assert.Equal(k0.ScriptHex, sibling.SiblingOfScriptHex);
            Assert.True(sibling.RetiredAtVfxHeight > 0);
            Assert.Equal(ceremonies[0].KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            return true;
        });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReKeyWhoseParticipantHasLeftSince_IsRecorded_FromTheHeight(bool fromTheHeight) => await WithSiblingRules(fromTheHeight, async () =>
        {
            var (vault, _, _, ceremonies) = await DueWithCeremonies(2);
            var (k2, k1) = (ceremonies[0], ceremonies[1]);
            await Mine(RekeyTx(vault, k2.Proof));
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere.Take(2), leaving: stillHere.Skip(2));   // one of K1's participants leaves
            var tx = RekeyTx(vault, k1.Proof);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(fromTheHeight == ok, why);
            if (!fromTheHeight) Assert.Contains("eligible", why);
            if (ok) await Mine(tx);
            Assert.Equal(fromTheHeight, BtcAttestStore.ScriptRowsForVault(vault).Any(k => k.KeyUID == k1.KeyUid));
            return true;
        });

        [Fact]
        public async Task FromTheHeight_TheCapCountsOnlySiblingsHoldingCoins() => await WithSiblingRules(true, async () =>
        {
            var (vault, _, _, ceremonies) = await DueWithCeremonies(BtcVaultKeys.MaxSiblingsPerKey + 2);
            await Mine(RekeyTx(vault, ceremonies[0].Proof));
            foreach (var other in ceremonies.Skip(1))
                await Mine(RekeyTx(vault, other.Proof));                           // none holds a coin: none fills the cap
            Assert.Equal(BtcVaultKeys.MaxSiblingsPerKey + 1, BtcAttestStore.ScriptRowsForVault(vault).Count(k => k.SiblingOfScriptHex != null));
            return true;
        });
    }
}
