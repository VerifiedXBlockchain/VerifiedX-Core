using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using BtcBlock = NBitcoin.Block;
using BtcTx = NBitcoin.Transaction;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Two leaders' ceremonies for one due key can both finish, and while the network's branches differ each re-key can be
    /// mined on its own branch. Bitcoin paid on the branch the network leaves goes to a key the other branch never recorded.
    /// From SiblingKeyHeight such a re-key is recorded beside the vault's current key, retired: what was paid to its key is
    /// reported and swept to the current key. Validators hold a mined re-key over a rewind and put it back.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>A vault whose first key fell due with 200,000 sats under it, and re-key ceremonies made for that key.</summary>
        private async Task<(string Vault, VaultDepositScriptRow K0, BtcTx Deposit, List<(string KeyUid, string Address, NBitcoin.Script Script, string Proof)> Ceremonies)> DueWithCeremonies(int count)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var deposit = await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var k0 = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.True(k0.RekeyDueSinceVfxHeight > 0);
            var ceremonies = Enumerable.Range(0, count).Select(i => Ceremony(vault.Uid, stillHere, 2, stillHere[i % 3].Address)).ToList();
            return (vault.Uid, k0, deposit, ceremonies);
        }

        /// <summary>A validator's view of Bitcoin: every block of the test chain, fetched.</summary>
        private sealed class ChainView : IBtcChainView
        {
            private readonly Btc _chain;
            public ChainView(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= _chain.Tip ? _chain.Header(height) : null;
            public BtcBlock? BlockAt(long height) => height >= Checkpoint - 11 && height <= _chain.Tip ? _chain.Block(height) : null;
        }

        private static OutPoint OutputTo(BtcTx tx, NBitcoin.Script script) =>
            new(tx.GetHash(), (uint)tx.Outputs.FindIndex(o => o.ScriptPubKey == script));

        /// <summary>One quiet report: the next <see cref="BtcAttestRules.QuietBlocks"/> Bitcoin blocks, with nothing in them for a vault.</summary>
        private async Task Quiet()
        {
            var meta = BtcAttestStore.GetMeta()!;
            var q = meta.EventsThroughHeight + BtcAttestRules.QuietBlocks;
            if (_btc.Tip < q + BtcAttestRules.Depth) _btc.MineEmpty((int)(q + BtcAttestRules.Depth - _btc.Tip));
            var tx = Signed(BtcBlockScanner.BuildQuiet(_btc.HeaderHexes(meta.TipHeight + 1, q + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1), _btc.Header(q).Hash));
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASweepPaidToAKeyMinedOnlyOnAnotherBranch_IsTheVaultsAgain_FromTheHeight(bool recordedDaysLater)
        {
            var prior = Globals.SiblingKeyHeight;
            try
            {
                Globals.SiblingKeyHeight = long.MaxValue;
                var (vault, k0, deposit, ceremonies) = await DueWithCeremonies(2);
                var (k2, k1) = (ceremonies[0], ceremonies[1]);
                // This branch mined K2; the branch the network left mined K1 and signed its sweep of K0's coin to K1.
                await Mine(RekeyTx(vault, k2.Proof));
                Assert.Equal(k2.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                var ownerBefore = await Spendable(vault, Minter);
                var otherSweep = Pay(new[] { OutputTo(deposit, ScriptOf(k0.DepositAddress)) }, (k1.Script, 199_000));
                var paidAt = _btc.Mine(otherSweep);
                await Report(paidAt);
                Assert.Equal(0, BtcAttestStore.Total(vault).HeldSats);           // the coin went to a key this branch does not know

                // Recorded only after reports have moved on by more than the blocks a new key looks back over.
                if (recordedDaysLater)
                {
                    await Quiet();
                    await Quiet();
                    Assert.True(BtcAttestStore.GetMeta()!.EventsThroughHeight - BtcAttestRules.WatchBackBlocks > paidAt);
                }

                // Below the height the other branch's re-key is refused here.
                await Refused(RekeyTx(vault, k1.Proof), "is not due for replacement");

                Globals.SiblingKeyHeight = Tip + 1;
                await Mine(RekeyTx(vault, k1.Proof));
                var recorded = BtcAttestStore.ScriptRowsForVault(vault);
                var sibling = recorded.Single(k => k.KeyUID == k1.KeyUid);
                Assert.Equal(k0.ScriptHex, sibling.SiblingOfScriptHex);
                Assert.True(sibling.RetiredAtVfxHeight > 0);
                Assert.Equal(k2.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID); // the current key is still K2
                Assert.Equal(k0.KeyUID, recorded[0].KeyUID);                              // and the first still K0

                // A validator that starts now (its planner's first run) offers the payment to it, which is reported and swept
                // to the current key.
                var planner = new BtcReportPlanner();
                var offered = new List<string>();
                for (var i = 0; i < 20 && !offered.Contains(BtcPlannedReport.Backfill); i++)
                {
                    var plan = planner.Plan(new ChainView(_btc), Tip);
                    if (plan.Reports.Count == 0) break;
                    var report = Signed(plan.Reports[0].Report);
                    var (ok, why) = await Verify(report, Tip + 1);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, report);
                    offered.Add(plan.Reports[0].Kind);
                }
                Assert.Contains(BtcPlannedReport.Backfill, offered);
                Assert.Equal(199_000, BtcAttestStore.Total(vault).HeldSats);
                Assert.Equal(ownerBefore - 1_000 / BtcAttestBalance.SatsPerBtc, await Spendable(vault, Minter));
                var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Where(w => w.IsSweep && w.SweepFromScriptHex == sibling.ScriptHex));
                Assert.Equal(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, sweep.DestinationScriptHex);
            }
            finally { Globals.SiblingKeyHeight = prior; }
        }

        [Fact]
        public async Task KeysMadeOnOtherBranches_AreRecordedUpToTheLimit_AndNeverBecomeTheVaultsKey()
        {
            var prior = Globals.SiblingKeyHeight;
            try
            {
                var (vault, _, _, ceremonies) = await DueWithCeremonies(BtcVaultKeys.MaxSiblingsPerKey + 2);
                Globals.SiblingKeyHeight = Tip + 1;
                await Mine(RekeyTx(vault, ceremonies[0].Proof));
                foreach (var other in ceremonies.Skip(1).Take(BtcVaultKeys.MaxSiblingsPerKey))
                {
                    await Mine(RekeyTx(vault, other.Proof));
                    Assert.Equal(ceremonies[0].KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                    // One recorded already is not recorded twice.
                    if (other == ceremonies[1]) await Refused(RekeyTx(vault, other.Proof), "the new key's UID is already a key's");
                }
                await Refused(RekeyTx(vault, ceremonies[^1].Proof), $"already records {BtcVaultKeys.MaxSiblingsPerKey} keys made on other branches");
            }
            finally { Globals.SiblingKeyHeight = prior; }
        }

        [Fact]
        public async Task AValidatorHoldsAMinedReKeyOverARewind_AndPutsItBackUntilItsKeyIsRecorded()
        {
            var prior = (Globals.SiblingKeyHeight, Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                Globals.SiblingKeyHeight = long.MaxValue;
                var (vault, _, _, ceremonies) = await DueWithCeremonies(2);
                var (k2, k1) = (ceremonies[0], ceremonies[1]);
                Globals.ValidatorAddress = Signers[0].Address;
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;

                // The block that carried K1's re-key is removed by a rewind; this branch has mined K2.
                var minedThere = RekeyTx(vault, k1.Proof);
                Assert.Equal(1, SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Hash = "removed", Transactions = new List<VfxTx> { minedThere } } }));
                await Mine(RekeyTx(vault, k2.Proof));

                // Refused here below the height: it stays held, with the reason.
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Contains("is not due for replacement", Assert.Single(SignedRequestCarry.Held()).LastRefusal);

                // From the height it goes back in the mempool, under a new time.
                Globals.SiblingKeyHeight = Tip + 1;
                var put = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                var pooled = TransactionData.GetPool().FindOne(x => x.Hash == put);
                Assert.Equal(minedThere.Data, pooled.Data);
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());          // one copy

                await Mine(pooled);
                Assert.Contains(BtcAttestStore.ScriptRowsForVault(vault), k => k.KeyUID == k1.KeyUid);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally
            {
                (Globals.SiblingKeyHeight, Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                TransactionData.GetPool().DeleteAll();
            }
        }
    }
}
