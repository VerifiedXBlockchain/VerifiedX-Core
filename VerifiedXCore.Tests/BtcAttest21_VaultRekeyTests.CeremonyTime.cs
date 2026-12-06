using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From RekeyCeremonyTimeHeight a re-key's ceremony time (the end of its new key's UID) must read as a number and
    /// not lie ahead of the re-key transaction's own time. Below the height a block keeps the earlier verdict: a time
    /// too large to read, or one far ahead, is not judged.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>A due vault and the three validators still there to hold its next key.</summary>
        private async Task<(string Vault, List<V> Here)> DueVault()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var here = Signers.Take(3).ToList();
            await ToNextEpoch(here, leaving: Signers.Skip(3));
            Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);
            return (vault.Uid, here);
        }

        /// <summary>A re-key whose ceremony, complete and attested, ran under the vault's fixed next-key UID ending in <paramref name="uidTail"/>.</summary>
        private static VfxTx RekeyWithUidTail(string vault, List<V> participants, string uidTail, long? txTimestamp = null)
        {
            var keyUid = BtcVaultKeys.NextKeyHex(BtcAttestStore.ScriptRowForVault(vault)!) + ":" + uidTail;
            var groupKey = Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var leader = participants[0].Address;
            var canonical = FrostDkgAttestation.Canonical(participants.Select(p => p.Address));
            var keyPackageHash = FrostDkgAttestation.KeyPackageHash("pkp|" + keyUid);
            var message = FrostDkgAttestation.Message(keyUid, groupKey, address, leader, 2, canonical, vault, keyPackageHash);
            var proof = FrostDkgAttestation.BuildProof(keyUid, groupKey, address, leader, 2, canonical,
                participants.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }), keyPackageHash);
            return BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, new BtcRekey { ContractUID = vault, DKGProof = proof }.ToCanonicalJson(), txTimestamp);
        }

        private static string Tail(long time) => $"{time}123456"; // a time and six digits, as a ceremony's UID ends

        private const string UnreadableTail = "99999999999999999999123456"; // twenty digits of time: more than a number holds
        private const string UnreadableReason = "carries no ceremony time that can be read";
        private const string AheadReason = "ceremony time is later than its re-key";

        [Fact]
        public async Task FromTheHeight_AReKeyWhoseCeremonyTimeCannotBeRead_IsRefused_InValidationAndAtAdmission()
        {
            var prior = Globals.RekeyCeremonyTimeHeight;
            try
            {
                var (vault, here) = await DueVault();
                var rekey = RekeyWithUidTail(vault, here, UnreadableTail);

                Globals.RekeyCeremonyTimeHeight = Tip + 2;
                Assert.True((await Verify(rekey, Tip + 1)).Ok);                     // the block below the height: as before

                Globals.RekeyCeremonyTimeHeight = Tip + 1;
                await Refused(rekey, UnreadableReason);                             // block validation at the height
                var (admitted, why) = await TransactionValidatorService.VerifyTX(rekey); // the mempool, for the next block
                Assert.False(admitted);
                Assert.Contains(UnreadableReason, why);
            }
            finally { Globals.RekeyCeremonyTimeHeight = prior; }
        }

        [Fact]
        public async Task FromTheHeight_AReKeyWhoseCeremonyTimeLiesAhead_IsRefused_AndOneWithinTheSkewIsNot()
        {
            var prior = Globals.RekeyCeremonyTimeHeight;
            try
            {
                var (vault, here) = await DueVault();
                var now = TimeUtil.GetTime();
                var farAhead = RekeyWithUidTail(vault, here, Tail(now + 86_400), now);
                var justAhead = RekeyWithUidTail(vault, here, Tail(now + Globals.MaxFutureSkewSeconds + 1), now);
                var tenDigits = RekeyWithUidTail(vault, here, "9999999999", now);  // ten digits are all time: the year 2286
                var atTheSkew = RekeyWithUidTail(vault, here, Tail(now + Globals.MaxFutureSkewSeconds), now);
                var ordinary = RekeyWithUidTail(vault, here, Tail(now - 30), now);

                Globals.RekeyCeremonyTimeHeight = Tip + 2;
                foreach (var tx in new[] { farAhead, justAhead, tenDigits, atTheSkew, ordinary })
                    Assert.True((await Verify(tx, Tip + 1)).Ok);                    // below the height: as before

                Globals.RekeyCeremonyTimeHeight = Tip + 1;
                await Refused(farAhead, AheadReason);
                await Refused(justAhead, AheadReason);
                await Refused(tenDigits, AheadReason);
                var (skewOk, skewWhy) = await Verify(atTheSkew, Tip + 1);
                Assert.True(skewOk, skewWhy);
                var (ok, why) = await Verify(ordinary, Tip + 1);
                Assert.True(ok, why);
                Assert.True((await TransactionValidatorService.VerifyTX(ordinary)).Item1);

                // A ceremony as the node runs one (BtcVaultKeys.NewKeyUid) passes too, and is applied.
                var asRun = RekeyTx(vault, Ceremony(vault, here, 2, here[0].Address).Proof);
                var (runOk, runWhy) = await Verify(asRun, Tip + 1);
                Assert.True(runOk, runWhy);
                await Apply(Tip + 1, asRun);
                Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault).Count);
            }
            finally { Globals.RekeyCeremonyTimeHeight = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockCarryingAReKeyWithAnUnreadableCeremonyTime_GivesTheVaultItsKeyOnlyBelowTheHeight(bool fromTheHeight)
        {
            var prior = Globals.RekeyCeremonyTimeHeight;
            try
            {
                var (vault, here) = await DueVault();
                var rekey = RekeyWithUidTail(vault, here, UnreadableTail);
                Globals.RekeyCeremonyTimeHeight = fromTheHeight ? Tip + 1 : Tip + 2;

                await Apply(Tip + 1, rekey);

                Assert.Equal(fromTheHeight ? 1 : 2, BtcAttestStore.ScriptRowsForVault(vault).Count);
            }
            finally { Globals.RekeyCeremonyTimeHeight = prior; }
        }
        /// <summary>
        /// The mempool's look for a re-key already held asked only the first half of a re-key's rules: one admitted below
        /// RekeyCeremonyTimeHeight whose ceremony time lies ahead, still held at the height, kept every valid re-key of the
        /// vault out at admission. It now asks the whole question, as admission and blocks do.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AHeldReKeyThatTheCeremonyTimeRefuses_DoesNotKeepAValidOneOut()
        {
            var prior = Globals.RekeyCeremonyTimeHeight;
            try
            {
                var (vault, here) = await DueVault();
                var now = TimeUtil.GetTime();
                var farAhead = RekeyWithUidTail(vault, here, Tail(now + 86_400), now);
                var ordinary = RekeyWithUidTail(vault, here, Tail(now - 30), now);

                Globals.RekeyCeremonyTimeHeight = Tip + 2;
                Assert.True((await TransactionValidatorService.VerifyTX(farAhead)).Item1); // admitted below the height
                VerifiedXCore.Data.TransactionData.GetPool().InsertSafe(farAhead);
                Assert.True(BtcAttestTxValidator.RekeyInMempool(vault, Tip + 1));

                Globals.RekeyCeremonyTimeHeight = Tip + 1;                               // the height is reached, still held
                Assert.False(BtcAttestTxValidator.RekeyInMempool(vault, Tip + 1));
                var (admitted, why) = await TransactionValidatorService.VerifyTX(ordinary);
                Assert.True(admitted, why);
            }
            finally
            {
                Globals.RekeyCeremonyTimeHeight = prior;
                VerifiedXCore.Data.TransactionData.GetPool().DeleteAll();
            }
        }
    }
}
