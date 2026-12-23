using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// On a re-keyed vault, from the heights at which its sweep fees are kept back from the owner and booked by the coins of
        /// payments on a moving key, the vault's figures are read again after every fix. The owner's figure among them needs no sweep
        /// fee (what it takes off is added back), and the free coins' read looks up each key once per script: a block of fixes on a
        /// vault of many pinned withdrawals looks up one key a fix, not every pinned coin's again. The fixes are as before.
        /// </summary>
        [Fact]
        public async Task OnAReKeyedVault_TheSweepFeesAheadLookUpEachKeyOncePerRead_AfterEveryFix()
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1, 1);
                const int pinned = 40, fixes = 10;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault.Uid).Count);

                // Under the new key: coins each held by a withdrawal, then free coins, one for each fix of the block.
                await Report(_btc.Mine(Pay(null, Enumerable.Range(0, pinned).Select(_ => (ceremony.Script, 100_000L)).ToArray())));
                await Apply(Tip + 1, Enumerable.Range(0, pinned).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 50)).ToArray());
                await Report(_btc.Mine(Pay(null, Enumerable.Range(0, fixes).Select(_ => (ceremony.Script, 15_000L)).ToArray())));
                var pinnedBefore = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count;
                Assert.True(pinnedBefore > pinned);   // with the sweep of the old key's coin

                var block = Enumerable.Range(0, fixes).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToArray();
                var height = Tip + 1;
                foreach (var tx in block)
                {
                    var (ok, why) = await Verify(tx, height);
                    Assert.True(ok, why);
                }
                var keys = BtcAttestStore.ScriptRowOfCoinCallsForTests;
                var figures = BtcWithdrawals.OwnerFigureReads;
                await Apply(height, block);
                var keyLookups = BtcAttestStore.ScriptRowOfCoinCallsForTests - keys;
                var ownerFigures = BtcWithdrawals.OwnerFigureReads - figures;

                Assert.All(block, r => Assert.Single(Assert.Single(Row(r, vault.Uid).Pins).Inputs));
                Assert.Equal(pinnedBefore + fixes, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count);
                // The owner's figure was read once a fix (each fix moved the store), and looked up no key. The free coins' read after
                // each fix looked up the new key once. Before, the sweep fees looked up every pinned coin's key and every free coin's
                // again, each time.
                Assert.Equal(fixes, ownerFigures);
                Assert.Equal(ownerFigures, keyLookups);
            }
            finally
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
            }
        }

        /// <summary>
        /// On a vault whose key was replaced, or is due to be, a fix reads none of the vault's fixed withdrawals and none of the coins
        /// they hold again: a block of ten fixes on a vault with forty of them, of ten coins each, reads as few rows as on a vault
        /// with one key. Before, each fix read them all for the sweep fees ahead. Where those fees are read, and where its sweeps are
        /// planned, the coins are read together, not by one search of the store each, and only those a sweep could move.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnAVaultWhoseKeyIsReplacedOrDueToBe_AFixReadsNoneOfItsFixedWithdrawalsAgain(bool replaced)
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1, 1);
                const int held = 40, coinsEach = 10, fixes = 10;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 100_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                var first = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                var script = first.ScriptHex;
                if (replaced)
                {
                    var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                    script = ScriptOf(NewTaprootAddress()).ToHex();
                    (current.ScriptHex, current.Generation, current.KeyUID) = (script, first.Generation + 1, vault.Uid + "-g1");
                    BtcAttestStore.SaveScript(current);
                    first.RetiredAtVfxHeight = 1;
                }
                else first.RekeyDueSinceVfxHeight = Tip;
                BtcAttestStore.SaveScript(first);
                for (var h = 0; h < held; h++)
                {
                    var row = new VaultWithdrawalRow
                    {
                        Ref = $"held-{h}|{vault.Uid}", RequestHash = $"held-{h}", SmartContractUID = vault.Uid, AmountSats = 20_000, FeeRate = 50, RequestVfxHeight = 1,
                        State = VaultWithdrawalState.Pinned, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                    };
                    var inputs = new System.Collections.Generic.List<string>();
                    BtcAttest19_EscapeTests.SeedCoins(vault.Uid, script, coinsEach, _ => 10_000, (c, _) =>
                    {
                        (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, row.Ref);
                        inputs.Add(c.Outpoint);
                    }, $"held{h}");
                    row.Pins.Add(new VaultPin { Txid = $"{h:x64}", Inputs = inputs, FeeRate = 50, FeeSats = 200, DestinationSats = 10_000, PinnedAtVfxHeight = Tip });
                    BtcAttestStore.SaveWithdrawal(row);
                }
                BtcAttest19_EscapeTests.SeedCoins(vault.Uid, script, fixes, _ => 15_000, tag: "free");
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                Assert.True(BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1) > 0);

                var block = Enumerable.Range(0, fixes).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToArray();
                foreach (var tx in block) Assert.True((await Verify(tx, Tip + 1)).Ok);
                var figures = BtcWithdrawals.OwnerFigureReads;
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1, block);
                Assert.All(block, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
                Assert.Equal(fixes, BtcWithdrawals.OwnerFigureReads - figures);
                var (coins, rows) = (counts.Documents(BtcAttestStore.Coins), counts.Documents(BtcAttestStore.Withdrawals));
                Assert.True(coins < 3 * held * coinsEach, $"{coins} coins read for {fixes} fixes");           // not once a fix
                Assert.True(rows < 6 * held, $"{rows} withdrawals read for {fixes} fixes");

                counts.Reset();
                Assert.True(BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1) > 0);
                BtcWithdrawals.PlanSweeps(vault.Uid, Tip + 1);
                // Due to be replaced, the coins of its fixed withdrawals are read: a sweep would move them. Under the key that replaced
                // another they stay where they are, and one of each withdrawal's tells so, for the fees and again for the plan.
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), replaced ? 2 * held : held * coinsEach, replaced ? 3 * held : 2 * held * coinsEach);
                Assert.True(counts.Queries(BtcAttestStore.Coins) < held / 2, $"{counts.Queries(BtcAttestStore.Coins)} searches of the coins");
            }
            finally
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
            }
        }
    }
}
