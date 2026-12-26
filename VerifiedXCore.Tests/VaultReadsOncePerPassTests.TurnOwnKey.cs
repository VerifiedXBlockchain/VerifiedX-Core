using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A row waiting for an address that has since become a key of its vault, beside a row a kept payment pays whose change goes to that
    /// key: the large vault's turn still sees the payment as paying the second row (the change is the vault's, not paid to the first row),
    /// and settles it; it is never fixed on other coins too. The key made by the store directly, and by a real re-key.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public async Task ARowToTheVaultsNewKey_BesideARowAKeptPaymentPays_TheTurnSettlesThePaidRow(bool ownRowWaits, bool large, bool realRekey)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            var ownRules = (Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight);
            (Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight) = (1, 1);
            BtcWithdrawals.CheckFixesAgainstKeptForTests = true;
            BtcWithdrawals.FixMismatchesForTests.Clear();
            try
            {
                await Start();
                var vault = realRekey ? await VaultOfKeys(1) : await PlainVault();
                async Task<(string Uid, Script Script)> PlainVault() { var v = await CreateVault(Tip + 1, keyHolders: Signers); return (v.Uid, v.Script); }
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = large ? 2 : 10_000;
                await MineAndReport(Pay(vault.Script, 200_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (vault.Script, 25_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                var big = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderByDescending(c => c.ValueSats).First();
                await MineAndReport(Spending(big, (Elsewhere(), 170_000_000L), (vault.Script, big.ValueSats - 170_000_000 - 1_000)));
                var small = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.ValueSats).First();
                await MineAndReport(Spending(small, (Elsewhere(), 10_000L), (vault.Script, small.ValueSats - 11_000)));

                // The vault's next key: its address known before the key is the vault's (from the re-key's ceremony, or as a key row written next).
                string nextAddress;
                string? proof = null;
                if (realRekey)
                {
                    // The owner's move to its validators, then their ceremony: the new key's address is known before the re-key is mined.
                    var move = VBTCService.BuildS3CVaultMoveTx(vault.Uid, Minter.Address, _pool.Select(p => p.Address));
                    move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                    await ValidThenApply(Tip + 1, move);
                    (proof, nextAddress) = CeremonyWithAddress(BtcAttestStore.ScriptRowForVault(vault.Uid)!, vault.Uid);
                }
                else nextAddress = new Key().PubKey.WitHash.ScriptPubKey.GetDestinationAddress(Network.Main)!.ToString();
                var nextScript = BitcoinAddress.Create(nextAddress, Network.Main).ScriptPubKey;
                VfxTx? toOwn = null;
                if (ownRowWaits)
                {
                    toOwn = RequestTo(Signers[0], vault.Uid, 20_000, 5, nextAddress);
                    BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                    await ValidThenApply(Next(retry: false), toOwn);
                    BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(toOwn, vault.Uid).State);
                }
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; // nothing fixed meanwhile
                if (realRekey)
                {
                    await ValidThenApply(Tip + 1, BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, new BtcRekey { ContractUID = vault.Uid, DKGProof = proof! }.ToCanonicalJson()));
                }
                else
                {
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = nextScript.ToHex(), SmartContractUID = vault.Uid, DepositAddress = nextAddress, CreatedAtVfxHeight = Tip, Generation = 2, KeyUID = "the-next-key",
                    });
                    BtcAttestStore.NoteScriptsWritten();
                }
                Assert.Contains(BtcAttestStore.ScriptRowsForVault(vault.Uid), k => string.Equals(k.ScriptHex, nextScript.ToHex(), StringComparison.OrdinalIgnoreCase));

                // A payment as the vault's signers make it: the row's amount less its share and the fee, its change to the new key. Kept.
                const long amount = 10_000_000, fee = 1_000;
                var share = BtcWithdrawals.ShareOf(BtcWithdrawals.ShortfallOf(vault.Uid, Tip + 1), amount, 0);
                Assert.True(share > 0, "the vault is not short");
                var paid = amount - share - fee;
                // A coin of the vault (after a re-key, under the key it replaced and held by its sweep: the signers may spend it so all the same).
                var coin = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= 20_000_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).First();
                var pay = Spending(coin, (Destination, paid), (nextScript, coin.ValueSats - paid - fee));
                await MineAndReport(pay);
                Assert.Null(BtcAttestStore.PaymentsOf(vault.Uid).Single(p => p.Txid == pay.GetHash().ToString()).ClaimedByRef);

                var request = RequestBy(Signers[0], vault.Uid, amount, 5);
                await ValidThenApply(Next(retry: false), request);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
                Assert.Equal(pay.GetHash().ToString(), BtcWithdrawals.KeptPaymentThatPaysForTests(Row(request, vault.Uid), Tip + 1));
                for (var b = 0; b < 3 && Row(request, vault.Uid).State == VaultWithdrawalState.Waiting; b++) await Apply(Next(retry: false));
                var row = Row(request, vault.Uid);
                Assert.Empty(BtcWithdrawals.FixMismatchesForTests);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(pay.GetHash().ToString(), row.SettledTxid);
            }
            finally
            {
                (Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight) = ownRules;
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.CheckFixesAgainstKeptForTests) = (null, false);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                RestoreMatchHeights(prior);
            }
        }
    }
}
