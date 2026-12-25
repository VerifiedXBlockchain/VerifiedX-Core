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
        /// heartbeat of ten of the sixty seats. The fifty others are enough by number, but a key of theirs has less room than the one it
        /// replaces and is refused. All sixty answer, so all sixty make it, led by one of the ten. Where a key of the others does (59 of them),
        /// they are asked alone: validators of an earlier version refuse a start that names the last. Where it does no more as one of them
        /// fails (51 of 52), all are asked after all, that one once more too.
        /// </summary>
        [Theory]
        [InlineData(50, false, new[] { 60 })]
        [InlineData(59, false, new[] { 59 })]
        [InlineData(52, true, new[] { 52, 51, 60, 59 })]
        public async Task AReKeyThatTakesTheStep_IsMadeByAllSeatsThatAnswer_ListedOrNot(int listed, bool oneFails, int[] expected)
        {
            var prior = (Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
                Globals.RekeyBudgetBlocks, Globals.CeremonyLivenessHeight, Globals.ValidatorAddress);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Apply(H1 + 10 + FrostDkgAttestation.RekeyStepAfterBlocks);
                var seats = Enumerable.Range(0, 60).Select(_ => NewKey()).ToList();
                string IpOf(V s) => $"45.33.{seats.IndexOf(s) + 1}.7";
                void Heartbeats(long height, IEnumerable<V> of) => BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = height, Hash = $"h{height}-{Guid.NewGuid():N}",
                    Transactions = of.Select(s => SignedBy(s, s.Address, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, new { ValidatorAddress = s.Address, IPAddress = IpOf(s), FrostPublicKey = s.Pub, IsS3C = false })).ToList(),
                });
                Heartbeats(Tip - 1_500, seats);
                Heartbeats(Tip - 100, seats.Take(listed));
                foreach (var s in seats)
                {
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = s.Address, Balance = 5_000M, Nonce = 0 });
                    DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                        .Upsert(new ValidatorSeatRow { Address = s.Address, State = SeatState.Seat, LastSignOfLifeHeight = Tip - 1_500, LastIPAddress = IpOf(s) });
                }
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = Tip, Members = seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 60 });
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks) = (Tip, Tip + 1, 100_000, 200);
                (Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight, Globals.CeremonyLivenessHeight) = (1, 1, 1, 1);
                Globals.LastBlock.Hash = "tip" + Guid.NewGuid().ToString("N");
                Globals.IsChainSynced = true;
                VBTCValidatorRegistry.InvalidateCache();
                BaseSignerSetPolicy.ForgetContacts();

                // 55 holders signing with 31, one of whom is no seat: a room of 3. Fifty give 50 - 20 - 28 = 2, sixty 60 - 20 - 33 = 7.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = seats.Take(54).Append(NewKey()).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                (key.MinSigners, key.RekeyDueSinceVfxHeight) = (31, Tip - FrostDkgAttestation.RekeyStepAfterBlocks);
                BtcAttestStore.SaveScript(key);
                Assert.False(BtcVaultKeys.RekeySteppedDown(key, seats.Take(50).Select(s => s.Address), Tip + 1));
                Assert.Equal(listed > 50, BtcVaultKeys.RekeySteppedDown(key, seats.Take(listed).Select(s => s.Address), Tip + 1));
                if (oneFails) Assert.False(BtcVaultKeys.RekeySteppedDown(key, seats.Take(listed).Skip(1).Select(s => s.Address), Tip + 1));
                Assert.True(BtcVaultKeys.RekeySteppedDown(key, seats.Select(s => s.Address), Tip + 1));

                var me = seats[59];
                Globals.ValidatorAddress = me.Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = "0" + me.Key.secret.ToString("x"), Balance = 5_000M });
                var asked = new List<int>();
                using var reachable = new FrostDkgCreationRoomTests.Reachable();
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    asked.Add(participants.Count);
                    if (oneFails && participants.Any(p => p.ValidatorAddress == seats[0].Address))
                    {
                        var failed = new FrostMPCService.DkgAttempt { Error = "one did not join" };
                        failed.Failed[seats[0].Address] = "refused the DKG start (HTTP 403)";
                        return Task.FromResult(failed);
                    }
                    var (threshold, canonical) = (FrostDkgAttestation.PairThreshold(participants.Count), FrostDkgAttestation.Canonical(participants.Select(p => p.ValidatorAddress)));
                    var groupKey = Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
                    var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
                    var package = FrostDkgAttestation.KeyPackageHash("package of " + uid);
                    var message = FrostDkgAttestation.Message(uid, groupKey, address, me.Address, threshold, canonical, vault.Uid, package);
                    var words = seats.Where(s => canonical.Contains(s.Address)).Select(s => new FrostDkgAttestation.Attestation { ValidatorAddress = s.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, s.Key, s.Pub) });
                    return Task.FromResult(new FrostMPCService.DkgAttempt
                    {
                        Result = new FrostDKGResult { SmartContractUID = uid, GroupPublicKey = groupKey, TaprootAddress = address, ParticipantAddresses = canonical, DKGProof = FrostDkgAttestation.BuildProof(uid, groupKey, address, me.Address, threshold, canonical, words, package) },
                    });
                };

                Assert.Equal(new[] { vault.Uid }, await BtcVaultKeyService.TickAsync(me.Address, Tip));

                Assert.Equal(expected, asked);
                await Apply(Tip + 1, TransactionData.GetPool().FindAll().Single(t => t.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY));
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal((1, expected[^1]), (current.Generation, current.Holders.Count));
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                VBTCValidatorRegistry.InvalidateCache();
                BaseSignerSetPolicy.ForgetContacts();
                (Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
                    Globals.RekeyBudgetBlocks, Globals.CeremonyLivenessHeight, Globals.ValidatorAddress) = prior;
            }
        }
    }
}
