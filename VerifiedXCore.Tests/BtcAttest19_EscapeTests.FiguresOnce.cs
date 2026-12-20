using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's young sats, backing and sweep fees are read once per vault for one operation while the store is not
    /// written: a block's owner debits each read them all again, and with many recent coins each read is slow. The
    /// verdicts are those of reading every time; a write in between reads them again.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task ABlocksOwnerDebits_ReadTheVaultsFiguresOnce_WithTheVerdictsOfReadingEachTime()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 150_000);
            for (var i = 0; i < 4; i++) await Deposit(vault.Script, 20_000);       // recent coins
            var transfers = Enumerable.Range(0, 8).Select(i => Transfer(vault.Uid, 0.00002M * (i + 1), _other)).ToList();
            var height = Tip + 1;

            async Task<(string[] Verdicts, long Reads)> Judge(bool memo)
            {
                VaultFigureReads.OffForTests = !memo;
                try
                {
                    using var scope = VaultFigureReads.Open();                     // as a block's validation opens it
                    var verdicts = new string[transfers.Count];
                    for (var i = 0; i < transfers.Count; i++)
                    {
                        var (ok, why) = await Verify(transfers[i], height);
                        verdicts[i] = ok ? "ok" : why;
                    }
                    return (verdicts, VaultFigureReads.ReadsInScope);
                }
                finally { VaultFigureReads.OffForTests = false; }
            }

            var each = await Judge(memo: false);
            var once = await Judge(memo: true);
            Assert.Equal(each.Verdicts, once.Verdicts);
            Assert.Contains("ok", once.Verdicts);
            Assert.True(each.Reads >= transfers.Count, $"{each.Reads} reads without the memo");
            Assert.True(once.Reads <= 3, $"{once.Reads} reads with it");               // each figure of the vault once

            // A write to the store in between: read again.
            using (VaultFigureReads.Open())
            {
                var young = BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(1, VaultFigureReads.ReadsInScope);
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(2, VaultFigureReads.ReadsInScope);
            }
        }

        /// <summary>
        /// A vault's young sats are kept through a block's pins: a coin saved with nothing changed but its pins (unspent and
        /// pinned are both held) and a withdrawal row saved do not read them again, as each withdrawal a block fixed made it read
        /// every recent coin of the vault once more. Any other write does: a coin's value, a new coin, the meta, a key row.
        /// </summary>
        [Fact]
        public async Task AVaultsYoungSats_AreKeptThroughPins_AndReadAgainOnAnyOtherWrite()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var coin = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000);
            // Credited, and needing more depth than its block has: young.
            var young0 = BtcAttestStore.Coin(coin.Outpoint)!;
            young0.CreditedAtVfxHeight = Tip;
            young0.RequiredDepthAtCredit = BtcDepositMaturity.MostRequired;
            BtcAttestStore.SaveCoin(young0, BtcAttestStore.Coin(coin.Outpoint));

            VaultCoinRow Copy(VaultCoinRow c) => BtcAttestStore.Coin(c.Outpoint)!;
            using (VaultFigureReads.Open())
            {
                var young = BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.True(young > 0);
                Assert.Equal(1, VaultFigureReads.ReadsInScope);

                // Pinned, released, and the withdrawal saved: kept.
                var before = Copy(coin);
                var pinned = Copy(coin);
                pinned.Status = VaultCoinStatus.Pinned;
                pinned.PinnedToRef = "a-withdrawal";
                BtcAttestStore.SaveCoin(pinned, before);
                var released = Copy(coin);
                released.Status = VaultCoinStatus.Unspent;
                released.PinnedToRef = null;
                BtcAttestStore.SaveCoin(released, Copy(coin));
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow { Ref = "a-withdrawal", SmartContractUID = vault.Uid, State = VaultWithdrawalState.Pinned });
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(1, VaultFigureReads.ReadsInScope);

                // A held coin's value changed: read again.
                var resized = Copy(coin);
                resized.ValueSats += 1;
                BtcAttestStore.SaveCoin(resized, Copy(coin));
                Assert.Equal(young + 1, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(2, VaultFigureReads.ReadsInScope);

                // A coin spent (no longer held), the meta, a key row: each read again.
                var spent = Copy(coin);
                spent.Status = VaultCoinStatus.Spent;
                BtcAttestStore.SaveCoin(spent, Copy(coin));
                BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(3, VaultFigureReads.ReadsInScope);
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!);
                BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(4, VaultFigureReads.ReadsInScope);
                BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(vault.Uid)!);
                BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(5, VaultFigureReads.ReadsInScope);
            }
        }
    }
}
