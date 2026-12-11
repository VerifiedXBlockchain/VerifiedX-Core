using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The key-share hold (trust model of 3 December 2026, section 7, step 5; Globals.KeyShareHoldHeight): from the gate an
    /// exited bond stays locked while a vault's current key lists its address among the key's holders, and for at least
    /// 29,400 blocks after its exit point; it is released 204,000 blocks after the exit point whatever is unswept. The
    /// evidence-window hold (14,500) stays the floor, and the longer applies. The keys are read as of each block's parent: a
    /// key retired by a block still lists the address for that block. Exits are mined with UpdateTreis and sends judged with
    /// VerifyTX at block heights; vault keys are chain-state rows written inside the block that records or retires them.
    /// </summary>
    public partial class ValidatorBondTests
    {
        private const long Gate = 250;
        private const long ExitAt = 300;

        private sealed class KeyShareGates : IDisposable
        {
            private readonly (long Burn, long KeyShare, long Record) _prior = (Globals.SlashBurnHeight, Globals.KeyShareHoldHeight, Globals.SigningRecordBlocks);
            public KeyShareGates(long burn, long keyShare)
            {
                Globals.SlashBurnHeight = burn;
                Globals.KeyShareHoldHeight = keyShare;
                Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;
            }
            public void Dispose()
            {
                (Globals.SlashBurnHeight, Globals.KeyShareHoldHeight, Globals.SigningRecordBlocks) = _prior;
                StateData.BlockStartStepForTests = null;
            }
        }

        /// <summary>A vault key recorded by the block at <paramref name="createdAt"/>, held by these validators, current or retired at <paramref name="retiredAt"/>.</summary>
        private static void Key(string script, IEnumerable<V> holders, long createdAt, long retiredAt = 0, string vault = "vKeyHold") =>
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = vault, KeyUID = vault + "-" + script, DepositAddress = "bc1q" + script, Generation = 0,
                Holders = holders.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), MinSigners = 2,
                CreatedAtVfxHeight = createdAt, RetiredAtVfxHeight = retiredAt,
            });

        /// <summary>The key's retirement, as a re-key's block writes it.</summary>
        private static void Retire(string script, long at)
        {
            var key = BtcAttestStore.ScriptRow(script)!;
            key.RetiredAtVfxHeight = at;
            BtcAttestStore.SaveScript(key);
        }

        /// <summary>Writes run inside the block-start step of the blocks they are keyed by, on every apply of that block (a replay too).</summary>
        private static void InBlocks(Dictionary<long, Action> writes) =>
            StateData.BlockStartStepForTests = h => { if (writes.TryGetValue(h, out var write)) write(); };

        private static ValidatorBondRow BondOf(V v) => ValidatorBond.Row(v.Address)!;

        [Fact]
        public void TheKeyShareHold_IsAtLeast29400_AtMost204000_AndNeverBelowTheEvidenceWindowHold()
        {
            using var gates = new KeyShareGates(Gate, Gate);
            Assert.Equal(29_400, ValidatorBond.LeastWaitAfter(ExitAt));
            Assert.Equal(204_000, ValidatorBond.MostWaitAfter(ExitAt));
            // The longer of the two holds applies: an evidence window longer than 29,400 blocks keeps its own hold.
            Globals.SigningRecordBlocks = 40_000;
            Assert.Equal(40_100, ValidatorBond.LeastWaitAfter(ExitAt));
            Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;

            // It applies to every bond still locked at the gate under the evidence-window hold; a bond freed by then stays free.
            Globals.KeyShareHoldHeight = 20_000;
            Assert.False(ValidatorBond.KeyShareHoldApplies(20_000 - 14_500));
            Assert.Equal(14_500, ValidatorBond.LeastWaitAfter(20_000 - 14_500));
            Assert.True(ValidatorBond.KeyShareHoldApplies(20_000 - 14_499));
            Assert.Equal(29_400, ValidatorBond.LeastWaitAfter(20_000 - 14_499));
            Assert.True(ValidatorBond.KeyShareHoldApplies(25_000));

            // Unset: as before, whatever the height.
            Globals.KeyShareHoldHeight = long.MaxValue;
            Assert.False(ValidatorBond.KeyShareHoldApplies(long.MaxValue / 2));
            Assert.Equal(14_500, ValidatorBond.LeastWaitAfter(ExitAt));
            Assert.Equal(14_500, ValidatorBond.MostWaitAfter(ExitAt));
        }

        /// <summary>
        /// An exited bond whose address holds a share of a vault's current key stays locked past the evidence-window hold and
        /// past 29,400 blocks, until the block after the one that retires the key (a re-key); a bond that holds no share
        /// unlocks at the longer of the two holds.
        /// </summary>
        [Fact]
        public async Task AKeyHoldersExitedBond_StaysLockedUntilItsKeyIsRetired_AndOneHoldingNoShareUnlocksAt29400()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var (holder, plain) = (_old[1], _old[2]);
            const long retiredAt = 40_000;
            InBlocks(new Dictionary<long, Action>
            {
                [220] = () => Key("aa01", new[] { holder, _old[3], _old[4] }, createdAt: 220),
                [retiredAt] = () => { Retire("aa01", retiredAt); Key("aa02", new[] { _old[3], _old[4], _old[5] }, createdAt: retiredAt); },
            });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder), ExitOf(plain));

            // While the key is current the stake is held, and the latest it unlocks is 204,000 blocks after the exit.
            Assert.Equal(ExitAt + 204_000, ValidatorBond.UnlockHeight(BondOf(holder)));
            foreach (var at in new[] { ExitAt + 14_499, ExitAt + 14_500, ExitAt + 29_399, ExitAt + 29_400, retiredAt - 1 })
                Assert.False((await Verify(Send(holder, _friend, 5_000M), at)).Ok, $"sent at {at}");
            var (_, heldWhy) = await Verify(Send(holder, _friend, 5_000M), ExitAt + 29_400);
            Assert.Contains($"stays bonded until block {ExitAt + 204_000} at the latest (from block {ExitAt + 29_400}, once no vault's current key lists it among its holders)", heldWhy);
            var (again, againWhy) = await Verify(ExitOf(holder), ExitAt + 29_400);
            Assert.False(again);
            Assert.Contains($"its stake unlocks at block {ExitAt + 204_000} at the latest", againWhy);
            var (back, backWhy) = await Verify(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_REGISTER), ExitAt + 29_400);
            Assert.False(back);
            Assert.Contains("it can register again from block", backWhy);

            // The key is replaced without it: the re-key's own block is still judged with the key current, the next is not.
            await Apply(retiredAt);
            var row = BondOf(holder);
            Assert.Equal(retiredAt + 1, ValidatorBond.UnlockHeight(row));
            Assert.False((await Verify(Send(holder, _friend, 5_000M), retiredAt)).Ok);
            var (freed, freedWhy) = await Verify(Send(holder, _friend, 5_000M), retiredAt + 1);
            Assert.True(freed, freedWhy);
            Assert.True(ValidatorBond.Holds(row, retiredAt));
            Assert.False(ValidatorBond.Holds(row, retiredAt + 1));
            Assert.True(ValidatorBond.HeldAt(row, retiredAt));
            Assert.False(ValidatorBond.HeldAt(row, retiredAt + 1));
            Assert.Equal(Stake, ValidatorBond.LockedAmount(holder.Address, retiredAt));
            Assert.Equal(0M, ValidatorBond.LockedAmount(holder.Address, retiredAt + 1));

            // No share: the longer of the evidence-window hold and 29,400.
            Assert.Equal(ExitAt + 29_400, ValidatorBond.UnlockHeight(BondOf(plain)));
            Assert.False((await Verify(Send(plain, _friend, 5_000M), ExitAt + 14_500)).Ok);
            Assert.False((await Verify(Send(plain, _friend, 5_000M), ExitAt + 29_399)).Ok);
            Assert.True((await Verify(Send(plain, _friend, 5_000M), ExitAt + 29_400)).Ok);
        }

        /// <summary>A key retired soon after the exit does not release the stake before 29,400 blocks.</summary>
        [Fact]
        public async Task AKeyRetiredEarly_DoesNotReleaseTheStakeBefore29400()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            InBlocks(new Dictionary<long, Action>
            {
                [220] = () => Key("ab01", new[] { holder, _old[3], _old[4] }, createdAt: 220),
                [ExitAt + 10] = () => Retire("ab01", ExitAt + 10),
            });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder));
            await Apply(ExitAt + 10);
            Assert.Equal(ExitAt + 29_400, ValidatorBond.UnlockHeight(BondOf(holder)));
            Assert.False((await Verify(Send(holder, _friend, 5_000M), ExitAt + 29_399)).Ok);
            Assert.True((await Verify(Send(holder, _friend, 5_000M), ExitAt + 29_400)).Ok);
        }

        /// <summary>A key never replaced: the stake is released 204,000 blocks after the exit point, and the address may register again.</summary>
        [Fact]
        public async Task AKeyNeverSwept_ReleasesTheStake204000BlocksAfterTheExitPoint()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            InBlocks(new Dictionary<long, Action> { [220] = () => Key("ac01", new[] { holder, _old[3], _old[4] }, createdAt: 220) });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder));
            var row = BondOf(holder);
            Assert.False((await Verify(Send(holder, _friend, 5_000M), ExitAt + 203_999)).Ok);
            Assert.True(ValidatorBond.Holds(row, ExitAt + 203_999));
            var (freed, freedWhy) = await Verify(Send(holder, _friend, 5_000M), ExitAt + 204_000);
            Assert.True(freed, freedWhy);
            Assert.False(ValidatorBond.Holds(row, ExitAt + 204_000));
            Assert.Null(ValidatorBond.InExitWaitRefusal(holder.Address, ExitAt + 204_000));
            var (register, registerWhy) = await Verify(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_REGISTER), ExitAt + 204_000);
            Assert.True(register, registerWhy);
        }

        /// <summary>
        /// Below the gate every read is as before, keys or none: the stake unlocks 14,500 blocks after the exit (1,200 below the
        /// burn height), and a bond freed by the gate stays free. Below the gate's own height a bond it holds reads as before.
        /// </summary>
        [Fact]
        public async Task BelowTheGate_AKeyHoldersStakeUnlocksAsBefore()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, long.MaxValue);
            var (holder, later) = (_old[1], _old[2]);
            InBlocks(new Dictionary<long, Action> { [220] = () => Key("ad01", new[] { holder, later, _old[3] }, createdAt: 220) });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder));
            Assert.Equal(ExitAt + 14_500, ValidatorBond.UnlockHeight(BondOf(holder)));
            var (held, heldWhy) = await Verify(Send(holder, _friend, 5_000M), ExitAt + 14_499);
            Assert.False(held);
            Assert.Contains($"stays bonded until block {ExitAt + 14_500}. It can send", heldWhy);
            Assert.True((await Verify(Send(holder, _friend, 5_000M), ExitAt + 14_500)).Ok);
            Assert.Contains("it unlocks 14500 blocks after the exit is mined", (await Verify(Send(later, _friend, 5_000M), ExitAt)).Why);

            // A gate after the hold ended leaves this bond free.
            Globals.KeyShareHoldHeight = ExitAt + 14_500;
            Assert.Equal(ExitAt + 14_500, ValidatorBond.UnlockHeight(BondOf(holder)));
            Assert.True((await Verify(Send(holder, _friend, 5_000M), ExitAt + 14_500)).Ok);

            // A gate inside the hold holds it; every block below the gate reads as it did without the gate.
            Globals.KeyShareHoldHeight = ExitAt + 14_499;
            Assert.Equal(ExitAt + 204_000, ValidatorBond.UnlockHeight(BondOf(holder)));
            Assert.Contains("it unlocks at least 29400 blocks (up to 204000 while a vault's current key lists it among its holders) after the exit is mined",
                (await Verify(Send(later, _friend, 5_000M), ExitAt + 14_499)).Why);
            var row = BondOf(holder);
            var withGate = new[] { ExitAt, ExitAt + 1, ExitAt + 14_498 }.Select(h => (ValidatorBond.Holds(row, h), ValidatorBond.HeldAt(row, h), ValidatorBond.LockedAmount(holder.Address, h))).ToList();
            Globals.KeyShareHoldHeight = long.MaxValue;
            var without = new[] { ExitAt, ExitAt + 1, ExitAt + 14_498 }.Select(h => (ValidatorBond.Holds(row, h), ValidatorBond.HeldAt(row, h), ValidatorBond.LockedAmount(holder.Address, h))).ToList();
            Assert.Equal(without, withGate);
        }

        /// <summary>
        /// The answer for a block is fixed by its parent: a later key listing the address, or its registering again once free,
        /// does not move the unlock of the exit before. The span the exit closed keeps reading held up to the retirement.
        /// </summary>
        [Fact]
        public async Task ALaterKeyOrBond_DoesNotChangeTheHoldOfAnEarlierExit()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            const long retiredAt = 40_000;
            InBlocks(new Dictionary<long, Action>
            {
                [220] = () => Key("ae01", new[] { holder, _old[3], _old[4] }, createdAt: 220),
                [retiredAt] = () => Retire("ae01", retiredAt),
                [retiredAt + 100] = () => Key("ae02", new[] { holder, _old[3], _old[4] }, createdAt: retiredAt + 100),
            });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder));
            await Apply(retiredAt);
            Assert.True((await Verify(LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_REGISTER), retiredAt + 1)).Ok);
            await Apply(retiredAt + 1, LifecycleTx(holder, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(retiredAt + 100);

            var row = BondOf(holder);
            Assert.Equal(retiredAt + 1, row.BondedAtHeight);
            var span = Assert.Single(row.ClosedSpans);
            Assert.Equal(ExitAt, span.ExitHeight);
            Assert.Equal(retiredAt + 1, ValidatorBond.UnlockAt(holder.Address, ExitAt, out var atTheLatest));
            Assert.False(atTheLatest);
            Assert.True(ValidatorBond.HeldAt(row, ExitAt + 29_400));
            Assert.True(ValidatorBond.HeldAt(row, retiredAt));
            Assert.True(ValidatorBond.HeldAt(row, retiredAt + 1));                         // the new bond
            Assert.True(ValidatorBond.Holds(row, retiredAt + 200));
            Assert.Equal(0, ValidatorBond.UnlockHeight(row));
        }

        /// <summary>
        /// A snapshot restore that replays the retiring block, and a full rebuild from the chain, read the hold as the node that
        /// applied the blocks did: the keys and the bonds are chain state, stamped by the blocks that wrote them.
        /// </summary>
        [Fact]
        public async Task ARestoreAndARebuild_ReadTheSameHold()
        {
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            const long retiredAt = 40_000;
            InBlocks(new Dictionary<long, Action>
            {
                // The balances the rule's first look reads, written by a block so a rebuild from the chain has them too.
                [Rule] = () => { foreach (var v in _old) Fund(v, Stake + 10M); },
                [220] = () => Key("af01", new[] { holder, _old[3], _old[4] }, createdAt: 220),
                [retiredAt] = () => Retire("af01", retiredAt),
            });
            var heights = new[] { ExitAt + 14_500, ExitAt + 29_400, retiredAt - 1, retiredAt, retiredAt + 1, ExitAt + 204_000 };
            (long Unlock, bool[] Holds, bool[] HeldAt, decimal[] Locked) Read()
            {
                var row = BondOf(holder);
                return (ValidatorBond.UnlockHeight(row), heights.Select(h => ValidatorBond.Holds(row, h)).ToArray(),
                    heights.Select(h => ValidatorBond.HeldAt(row, h)).ToArray(), heights.Select(h => ValidatorBond.LockedAmount(holder.Address, h)).ToArray());
            }
            try
            {
                await StartTheRule();
                await Apply(220);
                await Apply(ExitAt, ExitOf(holder));
                await Apply(retiredAt - 1);
                Assert.Equal(ExitAt + 204_000, ValidatorBond.UnlockHeight(BondOf(holder)));
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
                await Apply(retiredAt);
                var applied = Read();
                Assert.Equal(retiredAt + 1, applied.Unlock);
                Assert.Equal(new[] { true, true, true, true, false, false }, applied.Holds);
                KeyHolderIndexOracle.AssertMatchesTheScan();

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(retiredAt));
                var restored = Read();
                KeyHolderIndexOracle.AssertMatchesTheScan();
                Assert.Equal(applied.Unlock, restored.Unlock);
                Assert.Equal(applied.Holds, restored.Holds);
                Assert.Equal(applied.HeldAt, restored.HeldAt);
                Assert.Equal(applied.Locked, restored.Locked);

                Assert.True(await BlockRollbackUtility.ResetTreis());
                var rebuilt = Read();
                KeyHolderIndexOracle.AssertMatchesTheScan();
                Assert.Equal(applied.Unlock, rebuilt.Unlock);
                Assert.Equal(applied.Holds, rebuilt.Holds);
                Assert.Equal(applied.HeldAt, rebuilt.HeldAt);
                Assert.Equal(applied.Locked, rebuilt.Locked);
            }
            finally
            {
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
            }
        }

        /// <summary>
        /// Keys that follow one another without a gap hold the stake as one: a re-key that retires one key listing the address
        /// and records another listing it in the same block, then another vault's key recorded before that one is retired,
        /// hold it to the block after the last retirement. A key recorded after a gap does not reach back over it.
        /// </summary>
        [Fact]
        public async Task ChainedKeysListingTheAddress_HoldTheStakeUntilTheLastIsRetired()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            const long k1Retired = 40_000, k3Created = 55_000, k2Retired = 60_000, k3Retired = 70_000;
            InBlocks(new Dictionary<long, Action>
            {
                [220] = () => Key("ba01", new[] { holder, _old[3], _old[4] }, createdAt: 220),
                // K1 -> K2 in one re-key's block, the address in both.
                [k1Retired] = () => { Retire("ba01", k1Retired); Key("ba02", new[] { holder, _old[3], _old[5] }, createdAt: k1Retired); },
                [k3Created] = () => Key("bb01", new[] { holder, _old[6], _old[7] }, createdAt: k3Created, vault: "vKeyHoldOther"),
                [k2Retired] = () => { Retire("ba02", k2Retired); Key("ba03", new[] { _old[3], _old[5], _old[6] }, createdAt: k2Retired); },
                [k3Retired] = () => Retire("bb01", k3Retired),
                // After the stake is free: a new key listing it does not take it back.
                [k3Retired + 5] = () => Key("ba04", new[] { holder, _old[3], _old[5] }, createdAt: k3Retired + 5),
            });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder));

            await Apply(k1Retired);
            Assert.Equal(ExitAt + 204_000, ValidatorBond.UnlockHeight(BondOf(holder)));      // K2 lists it, not retired
            Assert.False((await Verify(Send(holder, _friend, 5_000M), k1Retired + 1)).Ok);  // not freed between K1 and K2
            await Apply(k3Created);
            await Apply(k2Retired);
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(ExitAt + 204_000, ValidatorBond.UnlockHeight(BondOf(holder)));      // the other vault's key still lists it
            Assert.False((await Verify(Send(holder, _friend, 5_000M), k2Retired + 1)).Ok);
            await Apply(k3Retired);
            Assert.Equal(k3Retired + 1, ValidatorBond.UnlockHeight(BondOf(holder)));
            Assert.False((await Verify(Send(holder, _friend, 5_000M), k3Retired)).Ok);
            Assert.True((await Verify(Send(holder, _friend, 5_000M), k3Retired + 1)).Ok);

            await Apply(k3Retired + 5);
            KeyHolderIndexOracle.AssertMatchesTheScan();
            var row = BondOf(holder);
            Assert.Equal(k3Retired + 1, ValidatorBond.UnlockHeight(row));
            Assert.False(ValidatorBond.Holds(row, k3Retired + 6));
            Assert.True((await Verify(Send(holder, _friend, 5_000M), k3Retired + 6)).Ok);
        }

        /// <summary>
        /// A rollback of the re-key's block takes the retirement back with it (the fast rollback finds Bitcoin attestation
        /// state written above its target and restores a snapshot instead): the stake reads held at the latest again. The
        /// same block replayed gives the same unlock, and the same reads at every height, as the first apply.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RollingBackTheReKeysBlock_AndReplayingIt_GivesTheSameUnlock(bool fast)
        {
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            const long retiredAt = 40_000;
            InBlocks(new Dictionary<long, Action>
            {
                [220] = () => Key("bc01", new[] { holder, _old[3], _old[4] }, createdAt: 220),
                [retiredAt] = () => { Retire("bc01", retiredAt); Key("bc02", new[] { _old[3], _old[4], _old[5] }, createdAt: retiredAt); },
            });
            var heights = new[] { ExitAt + 29_400, retiredAt - 1, retiredAt, retiredAt + 1, ExitAt + 204_000 };
            (long Unlock, bool[] Holds, bool[] HeldAt, decimal[] Locked) Read()
            {
                var row = BondOf(holder);
                return (ValidatorBond.UnlockHeight(row), heights.Select(h => ValidatorBond.Holds(row, h)).ToArray(),
                    heights.Select(h => ValidatorBond.HeldAt(row, h)).ToArray(), heights.Select(h => ValidatorBond.LockedAmount(holder.Address, h)).ToArray());
            }
            try
            {
                await StartTheRule();
                await Apply(220);
                await Apply(ExitAt, ExitOf(holder));
                await Apply(retiredAt - 1);
                var before = Read();
                Assert.Equal(ExitAt + 204_000, before.Unlock);
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);

                await Apply(retiredAt);
                var applied = Read();
                Assert.Equal(retiredAt + 1, applied.Unlock);
                Assert.Equal(new[] { true, true, true, false, false }, applied.Holds);
                KeyHolderIndexOracle.AssertMatchesTheScan();
                Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(new[] { Globals.LastBlock }, retiredAt - 1));

                Assert.True(fast ? await BlockRollbackUtility.RollbackBlocksFast(1) : await BlockRollbackUtility.RollbackBlocks(1));
                Assert.Equal(retiredAt - 1, Tip);
                Assert.Equal(0, BtcAttestStore.ScriptRow("bc01")!.RetiredAtVfxHeight);
                Assert.Null(BtcAttestStore.ScriptRow("bc02"));
                var rolledBack = Read();
                KeyHolderIndexOracle.AssertMatchesTheScan();
                Assert.Equal(before.Unlock, rolledBack.Unlock);
                Assert.Equal(before.Holds, rolledBack.Holds);
                Assert.Equal(before.HeldAt, rolledBack.HeldAt);
                Assert.Equal(before.Locked, rolledBack.Locked);
                Assert.False((await Verify(Send(holder, _friend, 5_000M), retiredAt + 1)).Ok);

                await Apply(retiredAt);
                var replayed = Read();
                KeyHolderIndexOracle.AssertMatchesTheScan();
                Assert.Equal(applied.Unlock, replayed.Unlock);
                Assert.Equal(applied.Holds, replayed.Holds);
                Assert.Equal(applied.HeldAt, replayed.HeldAt);
                Assert.Equal(applied.Locked, replayed.Locked);
                Assert.True((await Verify(Send(holder, _friend, 5_000M), retiredAt + 1)).Ok);
            }
            finally
            {
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
            }
        }

        /// <summary>
        /// The burn reads the stake through the longer hold: a key holder's exited bond still holds its stake for evidence
        /// mined past the evidence-window hold, and one with no share does not past its own. A burn ends the hold whatever
        /// keys list the address.
        /// </summary>
        [Fact]
        public async Task TheBurnReadsTheStakeThroughTheLongerHold_AndABurnEndsIt()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var (holder, plain) = (_old[1], _old[2]);
            InBlocks(new Dictionary<long, Action> { [220] = () => Key("b001", new[] { holder, _old[3], _old[4] }, createdAt: 220) });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder), ExitOf(plain));
            Assert.Equal(Stake, ValidatorBond.StakeHeldAt(holder.Address, ExitAt + 100_000, null));
            Assert.Equal(0M, ValidatorBond.StakeHeldAt(plain.Address, ExitAt + 29_400, null));
            Globals.KeyShareHoldHeight = long.MaxValue;
            Assert.Equal(0M, ValidatorBond.StakeHeldAt(holder.Address, ExitAt + 14_500, null));
            Globals.KeyShareHoldHeight = Gate;

            // Slashed: nothing is held from the block after, though the key still lists the address.
            var row = BondOf(holder);
            row.SlashedAtHeight = ExitAt + 20_000;
            Assert.True(ValidatorBond.Holds(row, ExitAt + 20_000));
            Assert.False(ValidatorBond.Holds(row, ExitAt + 20_001));
        }

        /// <summary>The Base list's contacts reach back over the oldest exit still held, and over the evidence-window hold below the gate.</summary>
        [Fact]
        public async Task TheLongestWait_CoversTheOldestExitStillHeld()
        {
            await StartTheRule();
            using var gates = new KeyShareGates(Gate, Gate);
            var holder = _old[1];
            InBlocks(new Dictionary<long, Action> { [220] = () => Key("c001", new[] { holder, _old[3], _old[4] }, createdAt: 220) });
            await Apply(220);
            await Apply(ExitAt, ExitOf(holder));
            Assert.Equal(14_500, ValidatorBond.LongestWaitAt(ExitAt + 10));
            Assert.Equal(50_001, ValidatorBond.LongestWaitAt(ExitAt + 50_000));
            Assert.Equal(14_500, ValidatorBond.LongestWaitAt(ExitAt + 204_000));          // released
            Globals.KeyShareHoldHeight = long.MaxValue;
            Assert.Equal(14_500, ValidatorBond.LongestWaitAt(ExitAt + 50_000));
        }
    }
}
