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
    /// From SweepAndStepAgreeHeight a re-key takes the 80% step only when its key leaves the vault better off under the seats'
    /// rooms rule (BtcVaultKeys.SteppedKeyImproves). With 60 seats (f = 20, spare 3) a key of 53 holders signing with 30 has a
    /// room of 3 and is due as it is made: replacing a key with room 2 by it gained nothing, and the vault re-keyed and swept
    /// again each time the step came round. Driven through block validation of the re-key.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task FromTheHeight_ASteppedReKey_ThatLeavesTheVaultNoBetterOff_NeedsNinetyPercent()
        {
            var prior = (Globals.BridgeVaultKeyFloorHeight, Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight,
                Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks);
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
                var fiftyThree = seats.Take(53).ToList();
                VfxTx Stepped() => RekeyTx(vault.Uid, Ceremony(vault.Uid, fiftyThree,
                    FrostDkgAttestation.CeremonyThreshold(53, FrostDkgAttestation.RekeyThresholdPercentAt(Tip + 1), vault.Uid), seats[0].Address).Proof);
                Assert.Equal(30, FrostDkgAttestation.CeremonyThreshold(53, FrostDkgAttestation.RekeyThresholdPercentAt(Tip + 1), vault.Uid));

                // The key it replaces has a room of 2; the stepped key's is 3, due as it is made.
                KeyWithGone(2);
                var (ok, why) = await Verify(Stepped(), Tip + 1);
                Assert.True(ok, why);                                                   // below the height: 48 of 60 suffice
                Globals.SweepAndStepAgreeHeight = Tip + 1;
                await Refused(Stepped(), "at least 54 of the 60 eligible validators are required");

                // A key with five holders gone (room -1): 53 gain it a spare, and the step holds.
                KeyWithGone(5);
                (ok, why) = await Verify(Stepped(), Tip + 1);
                Assert.True(ok, why);

                // Applied in a block whose earlier heartbeat brings back a silent holder of the old key: the rooms are judged as
                // the block before left the seats, so apply agrees with validation and the re-key takes effect.
                var silent = seats.Skip(55).Take(4).ToList();
                var old = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                old.Holders = seats.Take(51).Concat(silent).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                old.MinSigners = 31;                                                    // 4 silent: room 55 - 4 - 20 - 31 = 0
                BtcAttestStore.SaveScript(old);
                foreach (var s in silent)
                    Data.DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                        .Upsert(new ValidatorSeatRow { Address = s.Address, State = SeatState.Seat, LastSignOfLifeHeight = Tip - Globals.SeatWatchBlocks - 10 });
                Assert.True(BtcVaultKeys.SteppedKeyImproves(old, fiftyThree.Select(s => s.Address), Tip + 1));
                var rekey = Stepped();
                (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, Lifecycle(silent[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, Tip + 1), rekey);
                Assert.Equal(Tip, ValidatorSeats.Row(silent[0].Address)!.LastSignOfLifeHeight);   // the heartbeat was applied first
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1, current.Generation);
                Assert.Equal(53, current.Holders.Count);
            }
            finally
            {
                (Globals.BridgeVaultKeyFloorHeight, Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultKeyPairHeight,
                    Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks) = prior;
            }
        }
    }
}
