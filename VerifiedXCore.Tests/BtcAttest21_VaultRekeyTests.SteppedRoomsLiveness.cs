using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Services;
using Xunit;
using VerifiedXCore.Models;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CeremonyLivenessHeight the 80% step needs only a gain in room over the key it replaces, not a whole spare more:
    /// those who stay out of the ceremony set the new key's room, so the spare let under a fifth of the seats hold the step
    /// until the old key was rooms below nothing. A key no better is still refused. Driven through block validation and apply.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task FromTheLivenessHeight_ASteppedReKey_ThatGainsAnyRoom_TakesTheStep()
        {
            var prior = (Globals.BridgeVaultKeyFloorHeight, Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight,
                Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks, Globals.CeremonyLivenessHeight);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                // Due from the key floor (five holders signing with three), and three days on.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = Signers.Select(s => s.Address).Append(NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                key.MinSigners = 3;
                BtcAttestStore.SaveScript(key);
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await ToNextEpoch(Signers);
                var dueSince = BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight;
                Assert.Equal(Tip, dueSince);
                await Apply(dueSince + FrostDkgAttestation.RekeyStepAfterBlocks);
                Globals.RekeyFloorStepHeight = 1;
                Globals.VaultKeyPairHeight = 1;

                // Sixty seats from here on, each with a key of its own; they are who a public ceremony may include.
                var seats = Enumerable.Range(0, 60).Select(_ => NewKey()).ToList();
                Globals.SeatPopulationHeight = Tip;
                Globals.SeatChangePointBlocks = 100;
                Globals.RekeyBudgetBlocks = 200;
                Globals.SeatRolesHeight = Tip + 1;
                Data.DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = Tip, Members = seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 60 });
                foreach (var s in seats)
                    Data.DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                        .Upsert(new ValidatorSeatRow { Address = s.Address, State = SeatState.Seat, LastSignOfLifeHeight = Tip });
                var rooms = BtcVaultKeys.SeatRooms.For(Tip + 1, null)!;
                Assert.Equal((60, 20, 3), (rooms.N, rooms.F, rooms.Spare));

                void KeyWithGone(int gone)
                {
                    // 55 holders signing with 31, of whom `gone` are not seats: signing room 55 - gone - 20 - 31.
                    var k = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                    k.Holders = seats.Take(55 - gone).Select(s => s.Address).Concat(Enumerable.Range(0, gone).Select(_ => NewKey().Address))
                        .OrderBy(a => a, StringComparer.Ordinal).ToList();
                    k.MinSigners = 31;
                    BtcAttestStore.SaveScript(k);
                }
                var fortyEight = seats.Take(48).ToList();
                Assert.Equal(48, FrostDkgAttestation.SteppedRekeyParticipants(60));
                VfxTx Stepped() => RekeyTx(vault.Uid, Ceremony(vault.Uid, fortyEight,
                    FrostDkgAttestation.CeremonyThreshold(48, FrostDkgAttestation.RekeyThresholdPercentAt(Tip + 1), vault.Uid), seats[0].Address).Proof);
                Assert.Equal(27, FrostDkgAttestation.CeremonyThreshold(48, FrostDkgAttestation.RekeyThresholdPercentAt(Tip + 1), vault.Uid));
                Globals.SweepAndStepAgreeHeight = Tip + 1;

                // Twelve seats stay out: the stepped key's room is 48 - 20 - 27 = 1. The key it replaces has room 0.
                KeyWithGone(4);
                await Refused(Stepped(), "at least 54 of the 60 eligible validators are required");   // below: a whole spare more
                Globals.CeremonyLivenessHeight = Tip + 1;

                // From the height a key no better (room 1 for room 1) is still refused: no re-key and sweep for nothing.
                KeyWithGone(3);
                Assert.False(BtcVaultKeys.RekeySteppedDown(BtcAttestStore.ScriptRowForVault(vault.Uid)!, fortyEight.Select(s => s.Address), Tip + 1));
                await Refused(Stepped(), "at least 54 of the 60 eligible validators are required");

                // Any gain is enough: the leader's pre-check and block validation agree, and the re-key applies.
                KeyWithGone(4);
                Assert.True(BtcVaultKeys.RekeySteppedDown(BtcAttestStore.ScriptRowForVault(vault.Uid)!, fortyEight.Select(s => s.Address), Tip + 1));
                var rekey = Stepped();
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1, current.Generation);
                Assert.Equal(48, current.Holders.Count);
            }
            finally
            {
                (Globals.BridgeVaultKeyFloorHeight, Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight,
                    Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks, Globals.CeremonyLivenessHeight) = prior;
            }
        }
    }
}
