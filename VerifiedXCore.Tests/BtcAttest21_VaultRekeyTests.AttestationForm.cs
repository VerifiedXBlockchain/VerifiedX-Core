using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using T = VerifiedXCore.Tests.AttestationFormTestText;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// Below Globals.CanonicalReadsHeight a block takes a re-key whose ceremony proof carries an extra field or spaces in its
        /// Base64; a mempool and a proposal take one only with its proof as FrostDkgAttestation.Encode writes it. The re-key as
        /// the ceremony makes it is taken.
        /// </summary>
        [Fact]
        public async Task ARekey_IsTakenOnlyWithItsProofAsItsWriterGivesIt_AtAnyHeight()
        {
            var prior = Globals.CanonicalReadsHeight;
            try
            {
                Globals.CanonicalReadsHeight = long.MaxValue;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var proof = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address).Proof;
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(proof));

                Assert.True((await TransactionValidatorService.VerifyTX(RekeyTx(vault.Uid, proof))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(RekeyTx(vault.Uid, Convert.ToBase64String(Encoding.UTF8.GetBytes(T.WithField(json, 2_000)))))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(RekeyTx(vault.Uid, proof.Insert(4, new string(' ', 2_000))))).Item1);
            }
            finally { Globals.CanonicalReadsHeight = prior; }
        }
    }
}
