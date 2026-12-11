using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key has no sender and pays no fee, and a pending one is public: anyone can wrap it again with another
    /// timestamp. While a valid re-key of the vault is held, a copy is refused before its ceremony proof is checked, and
    /// the held one's proof is checked once for the tip, however many copies ask.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task CopiesOfAHeldReKey_AreRefusedWithoutCheckingTheirProof_AndTheHeldOneIsCheckedOnceForTheTip()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var here = Signers.Take(3).ToList();
            await ToNextEpoch(here, leaving: Signers.Skip(3));
            var valid = RekeyTx(vault.Uid, Ceremony(vault.Uid, here, 2, here[0].Address).Proof);
            var (admitted, why) = await TransactionValidatorService.VerifyTX(valid);
            Assert.True(admitted, why);
            await Hold(valid);

            var checks = new List<int>();
            for (var i = 1; i <= 5; i++)
            {
                var copy = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, valid.Data, valid.Timestamp - i);
                Assert.NotEqual(valid.Hash, copy.Hash);
                var ((ok, copyWhy), n) = await CountingChecks(() => TransactionValidatorService.VerifyTX(copy));
                Assert.False(ok);
                Assert.Contains("A re-key of this vault is already in the mempool", copyWhy);
                checks.Add(n);
            }
            Assert.InRange(checks[0], 0, here.Count); // at most the held one's proof, once
            Assert.All(checks.Skip(1), n => Assert.Equal(0, n));

            // The held re-key is still the one mined.
            var chosen = await TransactionData.ProcessTxPool();
            Assert.Equal(valid.Hash, Assert.Single(chosen).Hash);
            await Apply(Tip + 1, chosen.ToArray());
            Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault.Uid).Count);
        }

        [Fact]
        public async Task CopiesOfAHeldReKeyArrivingTogether_ShareOneCheckOfTheHeldOnesProof()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var here = Signers.Take(3).ToList();
            await ToNextEpoch(here, leaving: Signers.Skip(3));
            var valid = RekeyTx(vault.Uid, Ceremony(vault.Uid, here, 2, here[0].Address).Proof);
            Assert.True((await TransactionValidatorService.VerifyTX(valid)).Item1);
            await Hold(valid);

            var copies = Enumerable.Range(1, 8).Select(i => BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, valid.Data, valid.Timestamp - i)).ToList();
            // Each check is slowed so that every copy arrives while the first is still checking the held one.
            var (results, checks) = await CountingChecks(
                () => Task.WhenAll(copies.Select(c => Task.Run(() => TransactionValidatorService.VerifyTX(c)))), slowBy: 50);

            Assert.All(results, r => Assert.Contains("A re-key of this vault is already in the mempool", r.Item2));
            Assert.InRange(checks, 0, here.Count);
        }

        /// <summary>
        /// Copies that arrive together right after the tip moves all find the held re-key's verdicts are for the old tip.
        /// The renewal is held up here so that every copy reaches it while the first is renewing: they renew once and share
        /// one check of the held proof.
        /// </summary>
        [Fact]
        public async Task CopiesOfAHeldReKeyArrivingTogetherAfterTheTipMoves_RenewItsVerdictsOnce_AndShareOneCheck()
        {
            var prior = BtcAttestTxValidator.BeforeHeldRekeyVerdictsRenewedForTests;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 100_000);
                var here = Signers.Take(3).ToList();
                await ToNextEpoch(here, leaving: Signers.Skip(3));
                var valid = RekeyTx(vault.Uid, Ceremony(vault.Uid, here, 2, here[0].Address).Proof);
                Assert.True((await TransactionValidatorService.VerifyTX(valid)).Item1);
                await Hold(valid);
                await Apply(Tip + 1); // the tip moves: the held re-key's verdicts are renewed by the next copy that asks

                var renewals = 0;
                BtcAttestTxValidator.BeforeHeldRekeyVerdictsRenewedForTests = () =>
                {
                    System.Threading.Interlocked.Increment(ref renewals);
                    System.Threading.Thread.Sleep(200);
                };
                var copies = Enumerable.Range(1, 8).Select(i => BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, valid.Data, valid.Timestamp - i)).ToList();
                var (results, checks) = await CountingChecks(
                    () => Task.WhenAll(copies.Select(c => Task.Run(() => TransactionValidatorService.VerifyTX(c)))), slowBy: 20);

                Assert.All(results, r => Assert.Contains("A re-key of this vault is already in the mempool", r.Item2));
                Assert.Equal(1, renewals);
                Assert.InRange(checks, 1, here.Count);
            }
            finally { BtcAttestTxValidator.BeforeHeldRekeyVerdictsRenewedForTests = prior; }
        }
    }
}
