using System;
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
            var (vault, k0, _, ceremonies) = await DueWithCeremonies(2);
            var (k2, k1) = (ceremonies[0], ceremonies[1]);
            await Mine(RekeyTx(vault, k2.Proof));
            var stillHere = Signers.Take(3).ToList();
            // Who could take part when the key fell due is saved on it then (from the height), the one leaving below with them.
            var saved = BtcAttestStore.ScriptRow(k0.ScriptHex)!.EligibleWhenDue;
            if (fromTheHeight) Assert.Contains(stillHere[2].Address, saved!);
            else Assert.Null(saved);
            await ToNextEpoch(stillHere.Take(2), leaving: stillHere.Skip(2));   // one of K1's participants leaves
            var tx = RekeyTx(vault, k1.Proof);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(fromTheHeight == ok, why);
            if (!fromTheHeight) Assert.Contains("eligible", why);
            if (ok) await Mine(tx);
            Assert.Equal(fromTheHeight, BtcAttestStore.ScriptRowsForVault(vault).Any(k => k.KeyUID == k1.KeyUid));
            return true;
        });

        /// <summary>
        /// The other branch's key fell due sooner, its ceremony ran, and the sweep there paid the key before the key fell due
        /// here. From the height the key is watched from a little before its ceremony's time, so the payment, attested here
        /// before the due block and more than a day of Bitcoin blocks ago, is still reported and swept to the current key.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ASiblingPaidBeforeTheKeyFellDueHere_IsWatchedFromItsCeremony() => await WithSiblingRules(true, async () =>
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var deposit = await Deposit(vault.Script, 200_000);
            var k0 = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var stillHere = Signers.Take(3).ToList();
            // On the other branch: the key fell due, its ceremony ran, and its sweep paid the new key, Bitcoin timed as now.
            var there = Ceremony(vault.Uid, stillHere, 2, stillHere[1].Address, dueOnOtherBranch: 1);
            _btc.Skip((uint)Math.Max(0, VerifiedXCore.Utilities.TimeUtil.GetTime() - _btc.Header(_btc.Tip).Time));
            var paidAt = _btc.Mine(Pay(new[] { OutputTo(deposit, ScriptOf(k0.DepositAddress)) }, (there.Script, 199_000)));
            await Report(paidAt);
            await Quiet();
            await Quiet();
            Assert.True(BtcAttestStore.GetMeta()!.EventsThroughHeight - BtcAttestRules.WatchBackBlocks > paidAt);

            // Here the key falls due only now, and this branch re-keys it.
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, stillHere[0].Address).Proof));
            await Mine(RekeyTx(vault.Uid, there.Proof));
            var sibling = BtcAttestStore.ScriptRowsForVault(vault.Uid).Single(k => k.KeyUID == there.KeyUid);
            Assert.True(sibling.WatchFromBitcoinHeight <= paidAt, $"watched from {sibling.WatchFromBitcoinHeight}, paid at {paidAt}");

            var planner = new BtcReportPlanner();
            for (var i = 0; i < 20 && BtcAttestStore.Total(vault.Uid).HeldSats == 0; i++)
            {
                var plan = planner.Plan(new ChainView(_btc), Tip);
                if (plan.Reports.Count == 0) break;
                var report = Signed(plan.Reports[0].Report);
                var (ok, why) = await Verify(report, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, report);
            }
            Assert.Equal(199_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            return true;
        });

        /// <summary>The same, and what each block keeps of the list of the vault's keys is a fresh reading after every write, the sibling's rows included.</summary>
        [Fact]
        public async Task TheKeptListsOfABlock_AreAFreshReading_WhileASiblingIsRecordedAndPaid()
        {
            using var watch = new KeptKeyListsWatch();
            await FromTheHeight_ASiblingPaidBeforeTheKeyFellDueHere_IsWatchedFromItsCeremony();
            watch.Check();
            Assert.True(watch.WithKeys > 0 && watch.Followed > 0, $"{watch.WithKeys} compared, {watch.Followed} kept");
        }

        /// <summary>From the height no cap refuses a re-key made on another branch: a capped one left what was paid to its key with no way back.</summary>
        [Fact]
        public async Task FromTheHeight_KeysMadeOnOtherBranches_AreNotCapped() => await WithSiblingRules(true, async () =>
        {
            var (vault, _, _, ceremonies) = await DueWithCeremonies(BtcVaultKeys.MaxSiblingsPerKey + 2);
            await Mine(RekeyTx(vault, ceremonies[0].Proof));
            foreach (var other in ceremonies.Skip(1))
                await Mine(RekeyTx(vault, other.Proof));
            Assert.Equal(BtcVaultKeys.MaxSiblingsPerKey + 1, BtcAttestStore.ScriptRowsForVault(vault).Count(k => k.SiblingOfScriptHex != null));
            Assert.Equal(ceremonies[0].KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            return true;
        });
    }
}
