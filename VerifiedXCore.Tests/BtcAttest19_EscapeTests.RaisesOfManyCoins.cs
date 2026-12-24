using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// A raise and a release of a withdrawal of fifty coins, all of them held by another withdrawal too: judged and applied, each
        /// reads the coins and the two withdrawals a few times, not the withdrawals once more for every coin. What the other holder
        /// pays still decides: refused below it, taken above it.
        /// </summary>
        [Fact]
        public async Task ARaiseOfManyCoins_ReadsEachHolderOnce_AndStillHasToOutbidTheOther()
        {
            var prior = (Globals.ReplacementRealSizeHeight, Globals.SharedCoinReplacementHeight);
            Globals.ReplacementRealSizeHeight = Globals.SharedCoinReplacementHeight = 0;
            try
            {
                await Start();
                const int coins = 50;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 500_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                       // holds the only large coin
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, coins, _ => 10_100);
                var asked = await Mine(Request(vault.Uid, 0.005M, feeRate: 1));
                var row = Row(asked, vault.Uid);
                Assert.Equal((VaultWithdrawalState.Pinned, coins), (row.State, row.Pins.Single().Inputs.Count));

                var own = row.Pins[0];
                var other = new VaultWithdrawalRow
                {
                    Ref = $"other|{vault.Uid}", RequestHash = "other", SmartContractUID = vault.Uid, AmountSats = 500_000, FeeRate = 5, RequestVfxHeight = 1, State = VaultWithdrawalState.Pinned,
                    DestinationScriptHex = row.DestinationScriptHex, Requester = row.Requester,
                    Pins = new List<VaultPin> { new() { Txid = new string('e', 64), TxHex = own.TxHex, Inputs = own.Inputs.ToList(), FeeRate = 5, FeeSats = 5 * own.FeeSats, DestinationSats = own.DestinationSats - 4 * own.FeeSats, PinnedAtVfxHeight = 1 } },
                };
                BtcAttestStore.SaveWithdrawal(other);
                foreach (var outpoint in own.Inputs)
                {
                    var held = BtcAttestStore.Coin(outpoint)!;
                    held.AlsoPinnedTo = new List<string> { other.Ref };
                    BtcAttestStore.SaveCoin(held, BtcAttestStore.Coin(outpoint));
                }

                var below = Bump(vault.Uid, asked.Hash, 5);
                var (ok, why) = await Verify(below, Tip + 1);
                Assert.False(ok);
                Assert.Contains("Name at least", why);
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                await Apply(Tip + 1, below);
                Assert.Single(Row(asked, vault.Uid).Pins);

                var counts = CountedAttestStore.Install();
                async Task<(long Coins, long Rows)> Reads(VfxTx? tx)
                {
                    counts.Reset();
                    if (tx != null) Assert.True((await Verify(tx, Tip + 1)).Ok);
                    await Apply(Tip + 1, tx == null ? new VfxTx[0] : new[] { tx });
                    return (counts.Documents(BtcAttestStore.Coins), counts.Documents(BtcAttestStore.Withdrawals));
                }
                var plain = await Reads(null);
                foreach (var (tx, pins) in new[] { (Bump(vault.Uid, asked.Hash, 8), 2), (Release(vault.Uid, asked.Hash, 20), 3) })
                {
                    var read = await Reads(tx);
                    Assert.Equal(pins, Row(asked, vault.Uid).Pins.Count);
                    Assert.InRange(read.Coins - plain.Coins, 2 * coins, 4 * coins);                        // built from them, then their holders: judged, and applied
                    Assert.InRange(read.Rows - plain.Rows, 4, 12);                                         // was more than a row for each of its coins, twice over
                }
            }
            finally { (Globals.ReplacementRealSizeHeight, Globals.SharedCoinReplacementHeight) = prior; }
        }
    }
}
