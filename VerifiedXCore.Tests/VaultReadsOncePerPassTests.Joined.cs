using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task TransferFiguresReadDuringAGroup_SeeTheCommittedCoinsAtTheSameTip()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 50_000));
            using var other = new NodeThread();
            long Read() => other.Run(() =>
            {
                using var reading = VaultFigureReads.Open(admission: true, transfer: true);
                return Task.FromResult(BtcVaultKeys.BackingSats(vault.Uid));
            });
            var before = BtcVaultKeys.BackingSats(vault.Uid);
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            using var writing = StateWriteContext.WritingAt(Tip);
            using var group = new BtcAttestStore.CoinsTogether(null);
            group.Next();
            coin.Status = VaultCoinStatus.Spent;
            BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
            Assert.Equal(before, Read());
            group.Done();
            var after = BtcVaultKeys.BackingSats(vault.Uid);
            Assert.Equal(before - 50_000L, after);
            Assert.Equal(after, Read());
        }
    }
}
