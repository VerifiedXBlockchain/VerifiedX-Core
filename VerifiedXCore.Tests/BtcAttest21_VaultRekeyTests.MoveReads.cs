using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task MoveLooksForOneEarlierPinEvenWhenTheVaultHasMany()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                var height = Globals.S3CVaultMoveHeight = Tip + 1;
                using var reads = CountedAttestStore.Install();
                var move = MoveBy(Minter, vault);
                void Fixed(string uid, int id, params long[] heights) =>
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = uid + "-" + id, SmartContractUID = uid, State = VaultWithdrawalState.Pinned,
                        Pins = heights.Select((h, i) => new VaultPin { PinnedAtVfxHeight = h, Dead = i > 0, Txid = i.ToString("x64") }).ToList()
                    });
                void Compare(string uid)
                {
                    bool before = FixedWithdrawal.OfVault(uid).Any(r => r.Says.FirstAt is not { } first || first < height);
                    reads.Reset();
                    Assert.Equal(before, BtcVaultKeys.PinnedBefore(uid, height, null));
                    Assert.Equal(before ? 1 : 0, reads.Documents(BtcAttestStore.Withdrawals));
                    Assert.Equal(0, reads.Documents(FixedFigures.Collection));
                }
                var index = BtcVaultKeys.EarlierPin(vault, height, vault + "|Pinned", null).GetPlan()["index"].AsDocument;
                Assert.Equal(BtcAttestStore.VaultStateIndexName, index["name"].AsString);
                Assert.StartsWith("INDEX SEEK", index["mode"].AsString);
                Fixed("other", 0, Tip);
                Fixed(vault, 0, height, height + 1);
                Compare(vault);
                Assert.Null(BtcVaultKeys.MoveRequestRefusal(move, height));
                var (allowed, reason) = await TransactionValidatorService.VerifyTX(move);
                Assert.True(allowed, reason);
                Fixed(vault, 1, height, Tip);
                Compare(vault);
                for (int i = 2; i < 502; i++) Fixed(vault, i, Tip);
                Compare(vault);
                reads.Reset();
                var (ok, why) = await TransactionValidatorService.VerifyTX(move);
                Assert.False(ok);
                Assert.Contains("pinned withdrawal", why);
                Assert.Equal(1, reads.Documents(BtcAttestStore.Withdrawals));
                Assert.Equal(0, reads.Documents(FixedFigures.Collection));

                var longVault = new string('a', 210);
                Fixed(longVault, 0, height);
                Compare(longVault);
                Fixed(longVault, 1);
                Compare(longVault);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }
    }
}
