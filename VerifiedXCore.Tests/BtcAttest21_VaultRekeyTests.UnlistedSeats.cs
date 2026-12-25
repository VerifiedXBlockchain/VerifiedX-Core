using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// A key due for three days may be replaced by 80% of the seats, if that leaves the vault better off. No recent block carries a
        /// heartbeat of eight or ten of the sixty seats, and one of these leads. Where the other seats hear from them all sixty are asked, so the new key
        /// has the most room there is, also once one that a block does list fails. Where they do not, the others make it alone.
        /// </summary>
        [Theory]
        [InlineData(50, false, false, new[] { 60 })]
        [InlineData(52, false, true, new[] { 60, 59 })]
        [InlineData(52, true, false, new[] { 52 })]
        public Task AReKeyThatTakesTheStep_IsMadeByAllSeatsThatTheOthersHear(int listed, bool silent, bool oneFails, int[] expected) =>
            WithSixtySeats(listed, silent, dueFor: FrostDkgAttestation.RekeyStepAfterBlocks, async (vault, seats, asked) =>
            {
                // 55 holders signing with 31, one of whom is no seat: a room of 3. Fifty give 50 - 20 - 28 = 2, sixty 60 - 20 - 33 = 7.
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(listed > 50, BtcVaultKeys.RekeySteppedDown(key, seats.Take(listed).Select(s => s.Address), Tip + 1));
                // With eight of the sixty silent for too long a key of all sixty is worse than the old one.
                Assert.Equal(!silent, BtcVaultKeys.RekeySteppedDown(key, seats.Select(s => s.Address), Tip + 1));

                Assert.Equal(new[] { vault }, await Lead(vault, seats, silent ? seats[0] : seats[59]));

                Assert.Equal(expected, asked);
                await Apply(Tip + 1, TransactionData.GetPool().FindAll().Single(t => t.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY));
                var current = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal((1, expected[^1]), (current.Generation, current.Holders.Count));
            }, attempt => oneFails ? new[] { (0, "refused the DKG start (HTTP 403)", false) } : Array.Empty<(int, string, bool)>());

        /// <summary>
        /// Four of the sixty seats have been silent for longer than a key waits for a holder, the others said so, and they answer a leader all the same. A
        /// key with them has less room than one needs, and was due again at the next look at the keys, time after time. The re-key goes on
        /// without them while three of the others have no room for it at first, and its key is not due. With eight so silent the others are too few:
        /// the key stays due, and no ceremony makes another that is due at once.
        /// </summary>
        [Theory]
        [InlineData(56, new[] { 56, 56 })]
        [InlineData(52, new int[0])]
        public Task AReKeyIsMadeWithoutSeatsTheOthersDoNotHear_AndItsKeyIsNotDueAgain(int listed, int[] expected) =>
            WithSixtySeats(listed, silent: true, dueFor: 100, async (vault, seats, asked) =>
            {
                await Lead(vault, seats, seats[0]);

                Assert.Equal(expected, asked);
                var rekey = TransactionData.GetPool().FindAll().SingleOrDefault(t => t.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY);
                Assert.Equal(expected.Length > 0, rekey != null);
                if (rekey == null) return;
                await Apply(Tip + 1, rekey);
                await Apply((Tip / BtcVaultKeys.HealthCheckBlocks + 1) * BtcVaultKeys.HealthCheckBlocks);
                var current = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal((1, 56, 56, 0L), (current.Generation, current.Holders.Count, current.HealthyHolders, current.RekeyDueSinceVfxHeight));
            }, attempt => attempt == 1 ? new[] { (0, "refused the DKG start (HTTP 429)", true), (1, "refused the DKG start (HTTP 429)", true), (2, "refused the DKG start (HTTP 429)", true) } : Array.Empty<(int, string, bool)>());

        private static Task<List<string>> Lead(string vault, List<V> seats, V me)
        {
            Assert.Contains(me.Address, BtcVaultKeyService.Eligible(Tip));
            Globals.ValidatorAddress = me.Address;
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = "0" + me.Key.secret.ToString("x"), Balance = 5_000M });
            // Whose turn it is goes by the block the key fell due in: one shortly before that gives it to this one. The chain is three days past
            // the step, so there are over 21,000 blocks to find one in, each with a chance of one in the number of seats.
            var key = BtcAttestStore.ScriptRowForVault(vault)!;
            var eligible = BtcVaultKeyService.Eligible(Tip);
            while (BtcVaultKeyService.TurnHolder(key, Tip, eligible) != me.Address)
                Assert.True(--key.RekeyDueSinceVfxHeight > 0, "no block gives this seat the turn");
            BtcAttestStore.SaveScript(key);
            return BtcVaultKeyService.TickAsync(me.Address, Tip);
        }

        /// <summary>
        /// Sixty seats, of which the last recent block carries the heartbeats of the <paramref name="listed"/> first. The seats did not hear from the others
        /// either if these are <paramref name="silent"/>. A vault's key is due for <paramref name="dueFor"/> blocks. The network answers a
        /// leader with what <paramref name="failing"/> says of an attempt: which seat fails, why, and whether for want of room.
        /// </summary>
        private async Task WithSixtySeats(int listed, bool silent, long dueFor, Func<string, List<V>, List<int>, Task> test, Func<int, (int Seat, string Why, bool NoRoom)[]> failing)
        {
            var prior = (Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
                Globals.RekeyBudgetBlocks, Globals.CeremonyLivenessHeight, Globals.ValidatorAddress, Globals.KeyHoldersBySeatHeight, Globals.VbtcV2DkgAttestationHeight, Globals.IsChainSynced);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Apply(H1 + 10 + 2 * FrostDkgAttestation.RekeyStepAfterBlocks);
                var seats = Enumerable.Range(0, 60).Select(_ => NewKey()).ToList();
                string IpOf(V s) => $"45.33.{seats.IndexOf(s) + 1}.7";
                void Heartbeats(long height, IEnumerable<V> of) => BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = height, Hash = $"h{height}-{Guid.NewGuid():N}",
                    Transactions = of.Select(s => SignedBy(s, s.Address, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, new { ValidatorAddress = s.Address, IPAddress = IpOf(s), FrostPublicKey = s.Pub, IsS3C = false })).ToList(),
                });
                var last = Tip - (silent ? Globals.SeatWatchBlocks + 800 : 1_500);
                Heartbeats(last, seats);
                Heartbeats(Tip - 100, seats.Take(listed));
                foreach (var s in seats)
                {
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = s.Address, Balance = 5_000M, Nonce = 0 });
                    DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow
                    {
                        Address = s.Address, State = SeatState.Seat, LastSignOfLifeHeight = seats.IndexOf(s) < listed ? Tip - 100 : last, LastIPAddress = IpOf(s),
                    });
                }
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                {
                    ChangePointHeight = Tip, Members = seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 60,
                    SilentMembers = silent ? seats.Skip(listed).Select(s => s.Address).ToList() : new List<string>(),
                });
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks) = (Tip, Tip + 1, 100_000, 200);
                (Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight, Globals.CeremonyLivenessHeight) = (1, 1, 1, 1);
                (Globals.KeyHoldersBySeatHeight, Globals.VbtcV2DkgAttestationHeight) = (1, 1);
                Globals.LastBlock.Hash = "tip" + Guid.NewGuid().ToString("N");
                Globals.IsChainSynced = true;
                VBTCValidatorRegistry.InvalidateCache();
                BaseSignerSetPolicy.ForgetContacts();

                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = seats.Take(54).Append(NewKey()).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                (key.MinSigners, key.RekeyDueSinceVfxHeight) = (31, Tip - dueFor);
                BtcAttestStore.SaveScript(key);

                var asked = new List<int>();
                using var reachable = new FrostDkgCreationRoomTests.Reachable();
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    asked.Add(participants.Count);
                    var failed = new FrostMPCService.DkgAttempt { Error = "some did not join" };
                    foreach (var (seat, why, noRoom) in failing(asked.Count))
                    {
                        if (participants.All(p => p.ValidatorAddress != seats[seat].Address)) continue;
                        failed.Failed[seats[seat].Address] = why;
                        if (noRoom) failed.Busy.Add(seats[seat].Address);
                    }
                    if (failed.Failed.Count > 0) return Task.FromResult(failed);
                    var leader = Globals.ValidatorAddress;
                    var (threshold, canonical) = (FrostDkgAttestation.PairThreshold(participants.Count), FrostDkgAttestation.Canonical(participants.Select(p => p.ValidatorAddress)));
                    var groupKey = Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
                    var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
                    var package = FrostDkgAttestation.KeyPackageHash("package of " + uid);
                    var message = FrostDkgAttestation.Message(uid, groupKey, address, leader, threshold, canonical, vault.Uid, package);
                    var words = seats.Where(s => canonical.Contains(s.Address)).Select(s => new FrostDkgAttestation.Attestation { ValidatorAddress = s.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, s.Key, s.Pub) });
                    return Task.FromResult(new FrostMPCService.DkgAttempt
                    {
                        Result = new FrostDKGResult { SmartContractUID = uid, GroupPublicKey = groupKey, TaprootAddress = address, ParticipantAddresses = canonical, DKGProof = FrostDkgAttestation.BuildProof(uid, groupKey, address, leader, threshold, canonical, words, package) },
                    });
                };
                await test(vault.Uid, seats, asked);
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                VBTCValidatorRegistry.InvalidateCache();
                BaseSignerSetPolicy.ForgetContacts();
                (Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
                    Globals.RekeyBudgetBlocks, Globals.CeremonyLivenessHeight, Globals.ValidatorAddress, Globals.KeyHoldersBySeatHeight, Globals.VbtcV2DkgAttestationHeight, Globals.IsChainSynced) = prior;
            }
        }
    }
}
