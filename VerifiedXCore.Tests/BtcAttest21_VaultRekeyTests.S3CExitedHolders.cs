using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CeremonyLivenessHeight a holder of an S3C vault's key that has exited still counts while its bond holds the stake:
    /// the chain never replaces an S3C key, the holder keeps its share and is still asked to sign. Counted out, two exits in a
    /// pool of four stopped every withdrawal from the vault. A public vault's key is judged as before: it is replaced instead.
    /// Driven through block validation of withdrawal requests, with the count stored at the check block.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task FromTheLivenessHeight_ExitedHoldersOfAnS3CKey_CountWhileTheirBondHolds()
        {
            using var gates = new KeyShareHoldGates();
            var priorLiveness = Globals.CeremonyLivenessHeight;
            try
            {
                await Start();
                var s3c = await CreateVault(H1 + 1, keyHolders: Signers, isS3C: true);
                var pub = await CreateVault(H1 + 2, keyHolders: Signers);
                await Deposit(s3c.Script, 300_000);
                await Deposit(pub.Script, 300_000);
                await BondsAndHoldsStart();

                var stillHere = Signers.Take(2).ToList();
                var exited = Signers.Skip(2).ToList();
                await Apply(Tip + 1, exited.Select(v => Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_EXIT, Tip + 1)).ToArray());
                Assert.All(exited, v => Assert.True(ValidatorBond.Holds(ValidatorBond.Row(v.Address), Tip + 1)));
                await ToNextEpoch(stillHere, leaving: exited);
                Assert.Equal(2, BtcAttestStore.ScriptRowForVault(s3c.Uid)!.HealthyHolders);
                await Refused(Request(s3c.Uid, 0.0005M), "nothing can be paid from it until it is moved to a new key");   // below the height

                Globals.CeremonyLivenessHeight = Tip + 1;
                await ToNextEpoch(stillHere);                                     // a check block counts again
                Assert.Equal(4, BtcAttestStore.ScriptRowForVault(s3c.Uid)!.HealthyHolders);
                Assert.Equal(4, BtcVaultKeys.HealthyHoldersAt(BtcAttestStore.ScriptRowForVault(s3c.Uid)!, Tip));
                Assert.Null(BtcVaultKeys.CannotSignRefusal(s3c.Uid, Tip + 1));
                var request = await Mine(Request(s3c.Uid, 0.0005M));             // accepted and pinned
                Assert.Single(Row(request, s3c.Uid).Pins);

                // The public vault's key is unchanged: its exited holders do not count, and it is due for a new key.
                var pubKey = BtcAttestStore.ScriptRowForVault(pub.Uid)!;
                Assert.Equal(2, pubKey.HealthyHolders);
                Assert.True(pubKey.RekeyDueSinceVfxHeight > 0);
                await Refused(Request(pub.Uid, 0.0005M), "nothing can be paid from it until it is moved to a new key");
            }
            finally { Globals.CeremonyLivenessHeight = priorLiveness; }
        }
    }
}
