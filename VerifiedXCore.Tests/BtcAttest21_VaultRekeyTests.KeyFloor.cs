using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeVaultKeyFloorHeight a vault backs vBTC.b only while its key is as strong as the bridge's own rule: it
    /// signs with the re-key count of its holders and has not thinned out. A public key made at a bare majority falls due
    /// for replacement, takes no new bridge lock meanwhile, and its re-key takes a creation's 90% of the eligible validators.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private VfxTx LockTx(string vault) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
            new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = Guid.NewGuid().ToString("N"), Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x000000000000000000000000000000000000dEaD" });

        private const string TakesNoLock = "takes no bridge lock until it has a new key";

        [Fact]
        public async Task FromTheKeyFloor_AKeyBelowTheRekeyCount_IsDue_TakesNoBridgeLock_AndItsReKeyTakesACreationsParticipation()
        {
            var prior = Globals.BridgeVaultKeyFloorHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 300_000);

                // A key of five holders that signs with three, as a 51% creation made it; the fifth holder has gone.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = Signers.Select(s => s.Address).Append(NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                key.MinSigners = 3;
                BtcAttestStore.SaveScript(key);
                Assert.Equal(4, FrostDkgAttestation.RekeyThreshold(5));

                // Before the height: four of five count, three sign, one to spare. Not due, and a lock is not refused for its key.
                await ToNextEpoch(Signers);
                key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(4, key.HealthyHolders);
                Assert.Equal(0, key.RekeyDueSinceVfxHeight);
                var (_, before) = await Verify(LockTx(vault.Uid), Tip + 1);
                Assert.DoesNotContain(TakesNoLock, before ?? "");

                // From the height: a lock is refused at once, and the next count finds the key due.
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await Refused(LockTx(vault.Uid), "fewer than the 4 a vault backing vBTC.b needs");
                await ToNextEpoch(Signers);
                key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(Tip, key.RekeyDueSinceVfxHeight);
                Assert.Null(BtcVaultKeys.CannotSignRefusal(vault.Uid));                 // it still signs: withdrawals go on

                // Its re-key takes a creation's share of the eligible validators, not 67%: three of the four are too few.
                await Refused(RekeyTx(vault.Uid, Ceremony(vault.Uid, Signers.Take(3), FrostDkgAttestation.RekeyThreshold(3), Signers[0].Address).Proof),
                    "at least 4 of the 4 eligible validators are required");
                var ceremony = Ceremony(vault.Uid, Signers, FrostDkgAttestation.RekeyThreshold(4), Signers[0].Address);
                var rekey = RekeyTx(vault.Uid, ceremony.Proof);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);

                // The new key has the count, is not due, and the vault takes locks again as far as its key goes.
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1, current.Generation);
                Assert.Equal(FrostDkgAttestation.RekeyThreshold(4), current.MinSigners);
                Assert.Null(BtcVaultKeys.BridgeLockKeyRefusal(vault.Uid, Tip + 1));
                await ToNextEpoch(Signers);
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
            }
            finally { Globals.BridgeVaultKeyFloorHeight = prior; }
        }

        /// <summary>
        /// From VaultKeyPairHeight the floor a key backing vBTC.b must sign with is the pair's 55%, not the re-key's 67%: a
        /// key of five that signs with three is refused a lock under the floor alone and not under the pair. A re-key from
        /// the height signs at the pair's count, and a proof naming any other count is refused for the 55%.
        /// </summary>
        [Fact]
        public async Task FromTheVaultKeyPair_AKeyAt55PercentBacksTheBridge_AndARekeySignsAtThePairsCount()
        {
            var (priorFloor, priorPair) = (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 300_000);

                // A key of five holders that signs with three: 55% of five is three, 67% is four. The fifth holder has gone.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = Signers.Select(s => s.Address).Append(NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                key.MinSigners = 3;
                BtcAttestStore.SaveScript(key);
                Assert.Equal((3, 4), (FrostDkgAttestation.PairThreshold(5), FrostDkgAttestation.RekeyThreshold(5)));

                // Under the floor alone it is below the count, and the next count finds it due.
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await Refused(LockTx(vault.Uid), "fewer than the 4 a vault backing vBTC.b needs");
                // Under the pair its count is enough.
                Globals.VaultKeyPairHeight = Tip + 1;
                Assert.Null(BtcVaultKeys.BridgeLockKeyRefusal(vault.Uid, Tip + 1));
                var (_, underPair) = await Verify(LockTx(vault.Uid), Tip + 1);
                Assert.DoesNotContain(TakesNoLock, underPair ?? "");

                // A re-key from the height: due once a second holder is gone, it signs at the pair's count of its four.
                await ToNextEpoch(Signers.Take(3), leaving: Signers.Skip(3));
                Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);
                Assert.Null(BtcVaultKeys.RekeyCeremonyRefusal(vault.Uid, FrostDkgAttestation.PairThresholdPercent));
                Assert.Contains("uses a threshold of 55%", BtcVaultKeys.RekeyCeremonyRefusal(vault.Uid, FrostDkgAttestation.RekeyThresholdPercent));
                var participants = Signers.Take(3).ToList();
                var pair = FrostDkgAttestation.PairThreshold(participants.Count);
                await Refused(RekeyTx(vault.Uid, Ceremony(vault.Uid, participants, participants.Count, Signers[0].Address).Proof),
                    $"signs with {pair} of its {participants.Count} holders (55%); this one names {participants.Count}");
                var rekey = RekeyTx(vault.Uid, Ceremony(vault.Uid, participants, pair, Signers[0].Address).Proof);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                Assert.Equal(pair, BtcAttestStore.ScriptRowForVault(vault.Uid)!.MinSigners);
            }
            finally { (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight) = (priorFloor, priorPair); }
        }

        /// <summary>
        /// The vault's key made ten holders strong, signing with seven (the pair's count of ten is six, and ten running spare
        /// two): the four signers and six more validators, registered on chain. Returns the ten.
        /// </summary>
        private List<V> TenHoldersSigningWithSeven(string vault)
        {
            var holders = Signers.Concat(Enumerable.Range(0, 6).Select(_ => NewKey())).ToList();
            var h = Tip + 1;
            foreach (var v in holders.Skip(Signers.Count))
            {
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = $"h{h}-{Guid.NewGuid():N}",
                    Transactions = new System.Collections.Generic.List<VfxTx> { Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER, h) } });
                h++;
            }
            var key = BtcAttestStore.ScriptRowForVault(vault)!;
            key.Holders = holders.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            key.MinSigners = 7;
            BtcAttestStore.SaveScript(key);
            Assert.Equal(6, FrostDkgAttestation.PairThreshold(10));
            Assert.Equal(2, BtcVaultKeys.SpareBeforeRekey(10, 7));
            return holders;
        }

        /// <summary>
        /// The above-pair rule waits for the pair (a re-key before it is made at 67%, which would be above the pair again),
        /// and leaves an S3C vault's key, its owner's matter, alone: neither is due while all its holders run.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AKeyAboveThePair_IsNotDue_WhileThePairIsNotLive_OrWhenItIsAnS3CVaults(bool s3c)
        {
            var (priorPair, priorAbove) = (Globals.VaultKeyPairHeight, Globals.KeyAbovePairHeight);
            try
            {
                await Start();
                var vault = s3c ? await CreateS3CVault(H1 + 1) : (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
                var holders = TenHoldersSigningWithSeven(vault);
                Globals.KeyAbovePairHeight = Tip + 1;
                Globals.VaultKeyPairHeight = s3c ? Tip + 1 : long.MaxValue;              // the S3C case has the pair live
                await ToNextEpoch(holders);
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(10, key.HealthyHolders);
                Assert.Equal(0, key.RekeyDueSinceVfxHeight);
            }
            finally { (Globals.VaultKeyPairHeight, Globals.KeyAbovePairHeight) = (priorPair, priorAbove); }
        }

        /// <summary>
        /// The pair made only keys after it sign at 55%: a public key re-keyed at 67% before it, or made at a creator's higher
        /// count, kept a count that fewer than a third of its holders can block, and nothing made it due while its holders
        /// ran. From KeyAbovePairHeight, with the pair live, such a key is due; its re-key at the pair's count is not.
        /// Ten holders signing with seven (the pair's count of ten is six), every one running.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_APublicKeyAboveThePair_IsDue_AndItsReKeyAtThePairIsNot(bool fromTheHeight)
        {
            var (priorPair, priorAbove) = (Globals.VaultKeyPairHeight, Globals.KeyAbovePairHeight);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var holders = TenHoldersSigningWithSeven(vault.Uid);

                Globals.VaultKeyPairHeight = Tip + 1;
                Globals.KeyAbovePairHeight = fromTheHeight ? Tip + 1 : long.MaxValue;
                await ToNextEpoch(holders);
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(10, key.HealthyHolders);
                Assert.Equal(fromTheHeight ? Tip : 0, key.RekeyDueSinceVfxHeight);
                if (!fromTheHeight) return;

                // Its re-key, by the validators eligible for a ceremony, at the pair's count of them: not due again.
                var pair = FrostDkgAttestation.PairThreshold(Signers.Count);
                var rekey = RekeyTx(vault.Uid, Ceremony(vault.Uid, Signers, pair, Signers[0].Address).Proof);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                Assert.Equal(pair, BtcAttestStore.ScriptRowForVault(vault.Uid)!.MinSigners);
                await ToNextEpoch(holders);
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
            }
            finally { (Globals.VaultKeyPairHeight, Globals.KeyAbovePairHeight) = (priorPair, priorAbove); }
        }

        /// <summary>A key at the count whose holders have thinned past what it can spare is due, and takes no lock until replaced.</summary>
        [Fact]
        public async Task FromTheKeyFloor_ADueKeyTakesNoBridgeLock()
        {
            var prior = Globals.BridgeVaultKeyFloorHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 300_000);
                await ToNextEpoch(Signers.Take(3), leaving: Signers.Skip(3));            // three of four: due, still signs
                Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);

                var (_, before) = await Verify(LockTx(vault.Uid), Tip + 1);
                Assert.DoesNotContain(TakesNoLock, before ?? "");                       // before the height a due key took locks
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await Refused(LockTx(vault.Uid), "has been due for replacement since block");
            }
            finally { Globals.BridgeVaultKeyFloorHeight = prior; }
        }
        /// <summary>
        /// From RekeyFloorStepHeight a key due for three days is re-keyed with 80% of the eligible validators, not a
        /// creation's 90%: with five eligible, four suffice once the key has been due that long, and three never do. Without
        /// the height, or before the three days, all five are needed, so a tenth of the validators that stay out of every
        /// ceremony stopped the re-key for good.
        /// </summary>
        [Fact]
        public async Task FromTheStepHeight_AKeyDueForThreeDays_IsReKeyedWith80PercentOfTheEligible()
        {
            var (priorFloor, priorStep) = (Globals.BridgeVaultKeyFloorHeight, Globals.RekeyFloorStepHeight);
            try
            {
                // A fifth validator, registered and funded as the four are, so that the eligible count tells 80% from 90%.
                var fifth = NewKey();
                AccountData.GetAccounts().InsertSafe(new Account { Address = fifth.Address, PublicKey = fifth.Pub, PrivateKey = "0" + fifth.Key.secret.ToString("x") });
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = 20, Hash = $"h20-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { Lifecycle(fifth, TransactionType.VBTC_V2_VALIDATOR_REGISTER, 20) } });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = fifth.Address, Balance = 5_000M, Nonce = 0 });
                var five = Signers.Append(fifth).ToList();
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);

                // A key of five holders that signs with three, below the re-key count of four: due from the floor.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = Signers.Select(s => s.Address).Append(NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                key.MinSigners = 3;
                BtcAttestStore.SaveScript(key);
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await ToNextEpoch(five);
                var dueSince = BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight;
                Assert.Equal(Tip, dueSince);
                VfxTx Rekey(IEnumerable<V> participants) =>
                    RekeyTx(vault.Uid, Ceremony(vault.Uid, participants, FrostDkgAttestation.RekeyThreshold(participants.Count()), Signers[0].Address).Proof);

                // Three days on, without the height: all five are still needed.
                await Apply(dueSince + FrostDkgAttestation.RekeyStepAfterBlocks);
                await ToNextEpoch(five);
                Assert.Equal(dueSince, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
                await Refused(Rekey(Signers), "at least 5 of the 5 eligible validators are required");

                // From the height: four of the five, and never three.
                Globals.RekeyFloorStepHeight = Tip + 1;
                Assert.True(FrostDkgAttestation.RekeyStepsDown(Tip + 1, dueSince));
                await Refused(Rekey(Signers.Take(3)), "at least 4 of the 5 eligible validators are required");
                var rekey = Rekey(Signers);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1, current.Generation);
                Assert.Equal(4, current.Holders.Count);
            }
            finally { (Globals.BridgeVaultKeyFloorHeight, Globals.RekeyFloorStepHeight) = (priorFloor, priorStep); }
        }

        /// <summary>The step: only from the height, only once the key has been due for three days, and to 80% (never lower).</summary>
        [Fact]
        public void TheReKeyStep_StartsAfterThreeDaysDue_FromItsHeight_AndStopsAt80Percent()
        {
            var prior = Globals.RekeyFloorStepHeight;
            try
            {
                Globals.RekeyFloorStepHeight = 1_000;
                Assert.True(FrostDkgAttestation.RekeyStepsDown(1_000 + 21_600, 1_000));
                Assert.False(FrostDkgAttestation.RekeyStepsDown(1_000 + 21_599, 1_000));
                Assert.False(FrostDkgAttestation.RekeyStepsDown(50_000, 0));                          // not due
                Assert.False(FrostDkgAttestation.RekeyStepsDown(999, 1));                             // before the height
                Assert.Equal(0.8, FrostDkgAttestation.RekeyParticipation(30_000, 1_000));
                Assert.Equal((4, 5, 9, 10, 80), (FrostDkgAttestation.SteppedRekeyParticipants(5), FrostDkgAttestation.PairParticipants(5),
                    FrostDkgAttestation.SteppedRekeyParticipants(11), FrostDkgAttestation.PairParticipants(11), FrostDkgAttestation.SteppedRekeyParticipants(100)));
                Assert.Equal(3, FrostDkgAttestation.SteppedRekeyParticipants(2));                     // at least three
            }
            finally { Globals.RekeyFloorStepHeight = prior; }
        }

        /// <summary>
        /// The step with the pair live, as devnet runs: a re-key judged under the pair (90% of the eligible, 55% of the holders)
        /// needs only 80% of the eligible once its key has been due for three days, and the new key still signs with the
        /// pair's 55% of its holders.
        /// </summary>
        [Fact]
        public async Task UnderThePair_TheStepLowersOnlyTheParticipation_AndTheNewKeySignsAtThePairsCount()
        {
            var (priorFloor, priorPair, priorStep) = (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight, Globals.RekeyFloorStepHeight);
            try
            {
                var fifth = NewKey();
                AccountData.GetAccounts().InsertSafe(new Account { Address = fifth.Address, PublicKey = fifth.Pub, PrivateKey = "0" + fifth.Key.secret.ToString("x") });
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = 20, Hash = $"h20-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { Lifecycle(fifth, TransactionType.VBTC_V2_VALIDATOR_REGISTER, 20) } });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = fifth.Address, Balance = 5_000M, Nonce = 0 });
                var five = Signers.Append(fifth).ToList();
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);

                // A key of six holders at the pair's count (four), two of them gone: four count, with one to spare it is due.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = Signers.Select(s => s.Address).Concat(new[] { NewKey().Address, NewKey().Address }).OrderBy(a => a, StringComparer.Ordinal).ToList();
                key.MinSigners = FrostDkgAttestation.PairThreshold(6);
                BtcAttestStore.SaveScript(key);
                (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight) = (Tip + 1, Tip + 1);
                await ToNextEpoch(five);
                var dueSince = BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight;
                Assert.Equal(Tip, dueSince);
                VfxTx Rekey(IEnumerable<V> participants) =>
                    RekeyTx(vault.Uid, Ceremony(vault.Uid, participants, FrostDkgAttestation.PairThreshold(participants.Count()), Signers[0].Address).Proof);

                // Three days on: under the pair alone all five are needed; from the step height four, signing with the pair's three.
                await Apply(dueSince + FrostDkgAttestation.RekeyStepAfterBlocks);
                await ToNextEpoch(five);
                await Refused(Rekey(Signers), "at least 5 of the 5 eligible validators are required");
                Globals.RekeyFloorStepHeight = Tip + 1;
                await Refused(Rekey(Signers.Take(3)), "at least 4 of the 5 eligible validators are required");
                var participants = Signers.ToList();
                var rekey = Rekey(participants);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1, current.Generation);
                Assert.Equal(FrostDkgAttestation.PairThreshold(4), current.MinSigners);
                Assert.Equal(4, current.Holders.Count);
            }
            finally { (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight, Globals.RekeyFloorStepHeight) = (priorFloor, priorPair, priorStep); }
        }

    }
}
