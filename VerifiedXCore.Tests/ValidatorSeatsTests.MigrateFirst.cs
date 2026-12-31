using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A seat that asks to leave migrates first (trust model of 3 December 2026, section 7; Globals.MigrateFirstHeight): its
    /// exit point is served at the pace only once it holds no share of a key not yet swept, or MigrateFirstMaxBlocks after it
    /// asked; meanwhile it takes part in no new key. Blocks are applied with StateData.UpdateTreis.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        /// <summary>A vault key held by these seats: current, or retired at <paramref name="retiredAt"/>.</summary>
        private static VaultDepositScriptRow HeldKey(string script, IEnumerable<V> holders, long retiredAt = 0)
        {
            var key = new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = "vMigrate", KeyUID = "vMigrate-" + script, DepositAddress = "bc1q" + script,
                Holders = holders.Select(v => v.Address).ToList(), MinSigners = 2, CreatedAtVfxHeight = 500, RetiredAtVfxHeight = retiredAt,
            };
            BtcAttestStore.SaveScript(key);
            return key;
        }

        private static void CoinUnder(string outpoint, string script, VaultCoinStatus status) =>
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = outpoint, SmartContractUID = "vMigrate", ValueSats = 50_000, Status = status, ScriptHex = script, CreatedInHeight = 1 },
                BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindById(outpoint));

        /// <summary>
        /// From the height a seat holding a share of a current key waits: the next request takes the change point's place.
        /// Its key replaced, it still waits while coins are left under the retired key; once they are swept it is served.
        /// While it waits it is not eligible for a new key.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ASeatThatAsksToLeave_IsServedOnceItsKeysAreSwept_AndTakesNoNewKey()
        {
            var prior = (Globals.MigrateFirstHeight, Globals.SeatRolesHeight);
            try
            {
                Globals.MigrateFirstHeight = Seats;
                Globals.SeatLeaveWindowBlocks = 100;                   // one served a change point at this size
                await EightSeats();
                var (holder, other) = (_old[0], _old[1]);
                var keyHolders = new[] { _old[0], _old[2], _old[3], _old[4] };   // not the other seat that asks to leave
                HeldKey("aa", keyHolders);
                await Apply(640, Heartbeats(_old.Take(8).Where(v => v != holder)).Append(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                await Apply(650, LifecycleTx(other, TransactionType.VBTC_V2_VALIDATOR_EXIT));

                // Not a participant in a new key from the block after its request.
                Globals.SeatRolesHeight = Seats;
                var eligible = ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(650), 651).Select(v => v.ValidatorAddress).ToList();
                Assert.DoesNotContain(holder.Address, eligible);
                Assert.DoesNotContain(other.Address, eligible);
                Assert.Contains(_old[2].Address, eligible);
                Globals.SeatRolesHeight = prior.SeatRolesHeight;

                await Apply(700, Heartbeats(_old.Take(8)));
                Assert.Contains(holder.Address, Members(700));            // holds a share of a current key: waits
                Assert.DoesNotContain(other.Address, Members(700));       // asked later, holds nothing: served in its place
                // Served at 700, its request is cleared, yet the set in force for block 700 still holds it: it is leaving for
                // that block after apply as validation saw it before, and from the next block it is out of the set.
                Assert.Contains(other.Address, ValidatorSeats.Leaving(700));
                Assert.DoesNotContain(other.Address, ValidatorSeats.Leaving(701));
                Assert.Equal(0, ValidatorBond.Row(holder.Address)!.ExitHeight);

                // The key is replaced without it; Bitcoin is still under the retired key.
                HeldKey("aa", keyHolders, retiredAt: 750);
                HeldKey("bb", _old.Skip(2).Take(4));
                CoinUnder("t1:0", "aa", VaultCoinStatus.Unspent);
                await Apply(800, Heartbeats(_old.Take(8)));
                Assert.Contains(holder.Address, Members(800));

                CoinUnder("t1:0", "aa", VaultCoinStatus.Spent);           // swept
                await Apply(900, Heartbeats(_old.Take(8)));
                Assert.DoesNotContain(holder.Address, Members(900));
                Assert.Equal(900, ValidatorSeats.Row(holder.Address)!.ExitPointHeight);
                Assert.Equal(900, ValidatorBond.Row(holder.Address)!.ExitHeight);
            }
            finally
            {
                (Globals.MigrateFirstHeight, Globals.SeatRolesHeight) = prior;
            }
        }

        /// <summary>
        /// A single satoshi under a retired key keeps its holder waiting as any coin does: free, pinned, or recorded without a script,
        /// which lies under the vault's first key. Once that is another key, one the seat has no share of, the seat is served.
        /// </summary>
        [Theory]
        [InlineData("free")]
        [InlineData("pinned")]
        [InlineData("without a script")]
        public async Task FromTheHeight_ASeatWaitsForWhateverIsLeftUnderItsRetiredKey(string left)
        {
            var prior = Globals.MigrateFirstHeight;
            try
            {
                Globals.MigrateFirstHeight = Seats;
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var holder = _old[0];
                VaultDepositScriptRow KeyOf(string script, int generation, IEnumerable<V> holders, long retiredAt, string? siblingOf = null)
                {
                    var key = HeldKey(script, holders, retiredAt);
                    (key.Generation, key.SiblingOfScriptHex) = (generation, siblingOf);
                    BtcAttestStore.SaveScript(key);
                    return key;
                }
                KeyOf("aa", 1, _old.Take(4), 600);
                KeyOf("bb", 2, _old.Skip(2).Take(4), 0);
                var coin = new VaultCoinRow { Outpoint = "t1:0", SmartContractUID = "vMigrate", ValueSats = 1, ScriptHex = left == "without a script" ? null : "aa",
                    Status = left == "pinned" ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent, CreatedInHeight = 1 };
                BtcAttestStore.SaveCoin(coin, null);
                await Apply(640, Heartbeats(_old.Take(8).Where(v => v != holder)).Append(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                await Apply(700, Heartbeats(_old.Take(8)));
                Assert.Contains(holder.Address, Members(700));

                if (left == "without a script") KeyOf("cc", 1, _old.Skip(2).Take(4), 600, siblingOf: "dd"); // made on another branch: before "aa"
                else BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "t1:0", SmartContractUID = "vMigrate", ValueSats = 1, ScriptHex = "aa", Status = VaultCoinStatus.Spent, CreatedInHeight = 1 }, coin);
                await Apply(800, Heartbeats(_old.Take(8)));
                Assert.DoesNotContain(holder.Address, Members(800));
                Assert.Equal(800, ValidatorBond.Row(holder.Address)!.ExitHeight);
            }
            finally { Globals.MigrateFirstHeight = prior; }
        }

        /// <summary>A change point where a seat waits to leave reads no key that is not one of the seat's.</summary>
        [Fact]
        public async Task AWaitingSeatsChangePoint_ReadsNoOtherVaultsKeys()
        {
            var prior = Globals.MigrateFirstHeight;
            try
            {
                Globals.MigrateFirstHeight = Seats;
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var holder = _old[0];
                HeldKey("aa", new[] { _old[0], _old[2], _old[3], _old[4] }, retiredAt: 600);
                HeldKey("bb", _old.Skip(2).Take(4));
                CoinUnder("t1:0", "aa", VaultCoinStatus.Unspent);
                for (var i = 0; i < 50; i++)
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = "cc" + i.ToString("x2"), SmartContractUID = "vOther" + i, KeyUID = "vOther" + i, Holders = _old.Skip(1).Take(4).Select(v => v.Address).ToList(),
                        MinSigners = 2, CreatedAtVfxHeight = 500,
                    });
                var counts = CountedAttestStore.Install(VerifiedXCore.Data.DbContext.OpenAttestation);
                await Apply(700, Heartbeats(_old.Take(8)));               // nobody asks to leave
                BtcVaultKeys.FirstBlockNotListing(holder.Address, 1, 10); // the index, built or brought up to date
                counts.Reset();
                await Apply(800, Heartbeats(_old.Take(8)));
                var nobodyAsks = counts.Documents(BtcAttestStore.Scripts);
                await Apply(840, LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_EXIT));
                counts.Reset();
                await Apply(900, Heartbeats(_old.Take(8)));
                Assert.Contains(holder.Address, Members(900));            // coins are left under its retired key
                Assert.InRange(counts.Documents(BtcAttestStore.Scripts) - nobodyAsks, 0, 5);
                CoinUnder("t1:0", "aa", VaultCoinStatus.Spent);
                await Apply(1000, Heartbeats(_old.Take(8)));
                Assert.DoesNotContain(holder.Address, Members(1000));     // swept: served
            }
            finally { Globals.MigrateFirstHeight = prior; }
        }

        /// <summary>A seat whose keys are never migrated (ceremonies refused or stalled) is served MigrateFirstMaxBlocks after it asked.</summary>
        [Fact]
        public async Task FromTheHeight_ASeatStillHoldingAKey_IsServedOnceTheMigrationTimeHasRunOut()
        {
            var prior = Globals.MigrateFirstHeight;
            try
            {
                Globals.MigrateFirstHeight = Seats;
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var holder = _old[0];
                HeldKey("aa", _old.Take(4));
                await Apply(640, Heartbeats(_old.Take(8).Where(v => v != holder)).Append(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());

                var lastWait = ValidatorSeats.ChangePointAtOrBelow(640 + ValidatorSeats.MigrateFirstMaxBlocks - 1);
                await Apply(lastWait - 50, Heartbeats(_old.Take(8)));     // signs of life before the change point (none suspended)
                await Apply(lastWait, Heartbeats(_old.Take(8)));
                Assert.Contains(holder.Address, Members(lastWait));

                var served = lastWait + Globals.SeatChangePointBlocks;
                await Apply(served - 50, Heartbeats(_old.Take(8)));
                await Apply(served, Heartbeats(_old.Take(8)));
                Assert.DoesNotContain(holder.Address, Members(served));
                Assert.Equal(served, ValidatorBond.Row(holder.Address)!.ExitHeight);
            }
            finally
            {
                Globals.MigrateFirstHeight = prior;
            }
        }

        /// <summary>
        /// From the height a suspended seat's request is still served at the next change point, holding a key or not: held
        /// back it would stay in the reference and could keep the ceremonies that move its keys stopped. Its keys fall due
        /// without it all the same.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ASuspendedSeatsRequest_IsServedAtOnce_AndItsKeysFallDueWithoutIt()
        {
            var prior = Globals.MigrateFirstHeight;
            try
            {
                Globals.MigrateFirstHeight = Seats;
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var silent = _old[7];
                HeldKey("aa", new[] { _old[0], _old[1], silent });
                await Apply(850, Heartbeats(_old.Take(7)));
                await Apply(900);                                         // _old[7] suspended
                Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(silent.Address)!.State);
                await Apply(950, LifecycleTx(silent, TransactionType.VBTC_V2_VALIDATOR_EXIT));
                Assert.Contains(silent.Address, ValidatorSeats.Leaving(951));    // its keys move without it

                await Apply(1_000, Heartbeats(_old.Take(7)));
                Assert.Equal(1_000, ValidatorBond.Row(silent.Address)!.ExitHeight);
                Assert.Equal(1_000, ValidatorSeats.Row(silent.Address)!.ExitPointHeight);
            }
            finally
            {
                Globals.MigrateFirstHeight = prior;
            }
        }

        /// <summary>Below the height a seat's request is served at its turn whatever keys it holds, as before.</summary>
        [Fact]
        public async Task BelowTheHeight_ASeatHoldingAKey_IsServedAtItsTurn()
        {
            Assert.Equal(long.MaxValue, Globals.MigrateFirstHeight);
            Globals.SeatLeaveWindowBlocks = 100;
            await EightSeats();
            var holder = _old[0];
            HeldKey("aa", _old.Take(4));
            await Apply(640, Heartbeats(_old.Take(8).Where(v => v != holder)).Append(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
            await Apply(700, Heartbeats(_old.Take(8)));
            Assert.DoesNotContain(holder.Address, Members(700));
            Assert.Equal(700, ValidatorBond.Row(holder.Address)!.ExitHeight);
        }
    }
}
