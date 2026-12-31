using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>The free coins that a sweep still fixed spends: none on any path a block takes.</summary>
        private static List<string> FreeCoinsOfFixedSweeps(string uid)
        {
            var swept = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Where(r => r.IsSweep).SelectMany(r => r.LiveCoins()).ToHashSet(StringComparer.Ordinal);
            return BtcAttestStore.FreeCoinsOf(uid).Select(c => c.Outpoint).Where(swept.Contains).ToList();
        }

        private static long FeesAsWalked(string uid, LiteDB.LiteDatabase? db = null)
        {
            var walked = BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1, useTotals: false);
            Assert.Equal(walked, BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1));
            return walked;
        }

        /// <summary>
        /// Bitcoin drops the block that settled a sweep, the one that spent one of its coins elsewhere, and the one that made its coins. A sweep that
        /// is fixed again holds its coins again, and one whose coins stay free is closed.
        /// </summary>
        [Fact]
        public async Task ARewind_NeverLeavesACoinFreeThatASweepStillFixedSpends()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var uid = vault.Uid;
            var before = await MineAndReport(Pay(vault.Script, 40_000_000));
            var deposit = Pay(null, (vault.Script, 300_000), (vault.Script, 200_000), (vault.Script, 100_000));
            await MineAndReport(deposit);
            ReplaceTheKey(uid);
            VaultWithdrawalRow Sweep() => Assert.Single(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned), r => r.IsSweep);
            async Task<long> Check(string step, bool holds)
            {
                Assert.True(FreeCoinsOfFixedSweeps(uid).Count == 0, step);
                var fixedNow = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Any(r => r.IsSweep);
                Assert.True(fixedNow == holds, step);
                return await Task.FromResult(FeesAsWalked(uid));
            }
            async Task UntilFixed()
            {
                for (var i = 0; i < 2 * BtcAttestRules.TakeRetryBlocks && !BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Any(r => r.IsSweep); i++)
                    await Apply(Tip + 1);
            }

            await UntilFixed();
            var sweep = Sweep();
            Assert.Equal(4, sweep.Pins.Single().Inputs.Count);
            var fixedFees = await Check("fixed", true);
            Assert.True(fixedFees > 0);

            // Settled, then fixed again on the same coins.
            var shared = Meta.TipHeight;
            await Confirm(sweep.Pins.Single());
            Assert.Equal(VaultWithdrawalState.Settled, BtcAttestStore.Withdrawal(sweep.Ref)!.State);
            await Check("settled", false);
            await Reorganise(shared);
            Assert.Equal(sweep.Ref, Sweep().Ref);
            Assert.All(sweep.Pins.Single().Inputs, o => Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Coin(o)!.Status));
            Assert.Equal(fixedFees, await Check("the settling block dropped", true));

            // One coin spent elsewhere closes the sweep for good; the rewind then frees that coin beside the others.
            shared = Meta.TipHeight;
            await MineAndReport(Pay(new[] { new NBitcoin.OutPoint(deposit, 0) }, (ScriptOf(BtcDest), 290_000)));
            Assert.Equal(VaultWithdrawalState.Void, BtcAttestStore.Withdrawal(sweep.Ref)!.State);
            await Check("a coin spent elsewhere", false);
            await Reorganise(shared);
            Assert.Equal(VaultWithdrawalState.Void, BtcAttestStore.Withdrawal(sweep.Ref)!.State);
            Assert.All(sweep.Pins.Single().Inputs, o => Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(o)!.Status));
            await Check("the spending block dropped", false);

            // The block that made three of the coins goes, with the next sweep fixed on them, and comes back.
            await UntilFixed();
            var second = Sweep();
            Assert.NotEqual(sweep.Ref, second.Ref);
            await Check("fixed again", true);
            await Reorganise(before);
            await Check("the deposit dropped", true);
            await MineAndReport(deposit);
            Assert.Equal(second.Ref, Sweep().Ref);
            Assert.All(second.Pins.Single().Inputs, o => Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Coin(o)!.Status));
            await Check("the deposit back", true);
        }

        /// <summary>
        /// A free coin that a fixed sweep spends is paid for with the sweep, and not a second time. No path of a block leaves one, so it is
        /// written here as the store writes any other change of a coin. The figure is the plain walk's before, while and after it is free, and costs the
        /// coins that changed, not those the key holds.
        /// </summary>
        [Theory]
        [InlineData(20, true, false)]
        [InlineData(20, false, false)]
        [InlineData(20, true, true)]
        [InlineData(20, false, true)]
        [InlineData(400, true, false)]
        [InlineData(400, false, false)]
        [InlineData(400, true, true)]
        [InlineData(400, false, true)]
        public async Task AFreeCoinOfAFixedSweep_IsNotChargedTwice_AndCostsOnlyWhatChanges(int coins, bool noted, bool withoutScript)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            FixedOnOneCoinEach(uid, 3, true, "swept", noted, sats: 90_000);
            SeedCoins(uid, script, coins, i => 5_000 + 100 * (i % 37), tag: "free");
            ReplaceTheKey(uid);
            var sweeps = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).OrderBy(r => r.Ref, StringComparer.Ordinal).ToList();
            var inputs = sweeps.Select(r => r.Pins.Single().Inputs.Single()).ToList();
            void Write(string outpoint, Action<VaultCoinRow> change)
            {
                var (next, was) = (BtcAttestStore.Coin(outpoint)!, BtcAttestStore.Coin(outpoint)!);
                change(next);
                BtcAttestStore.SaveCoin(next, was);
            }
            void Free(int sweep) => Write(inputs[sweep], c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Unspent, null));
            void Hold(int sweep) => Write(inputs[sweep], c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Pinned, sweeps[sweep].Ref));
            if (withoutScript) foreach (var input in inputs) Write(input, c => c.ScriptHex = null); // the vault's first key's

            long most = 0, figures = 0;
            long Fees()
            {
                var visited = BtcAttestStore.FreeCoinsVisitedForTests;
                var fees = BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1);
                most = Math.Max(most, BtcAttestStore.FreeCoinsVisitedForTests - visited);
                figures++;
                Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: false), fees);
                return fees;
            }
            var expected = FeesAsWalked(uid); // the key's coins are gone through here
            var ownFee = BtcWithdrawals.SweepFeeAtCeiling(1, 90_000);
            Assert.True(expected > 3 * ownFee);

            Free(0);
            Assert.Equal(expected, Fees());
            var others = BtcAttestStore.FreeCoinsOf(uid).Select(c => c.Outpoint).Where(o => o != inputs[0]).Take(4).ToList();
            Write(others[0], c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Pinned, "payment"));
            Assert.NotEqual(expected, Fees());
            Write(others[1], c => c.Status = VaultCoinStatus.Spent);
            Fees();
            Write(others[0], c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Unspent, null));
            Fees();
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = $"{77:x64}:0", SmartContractUID = uid, ScriptHex = script, Status = VaultCoinStatus.Unspent, ValueSats = 7_700, CreatedInHeight = 4_000 }, null);
            Fees();
            Write(others[1], c => c.Status = VaultCoinStatus.Unspent);
            Write($"{77:x64}:0", c => c.Status = VaultCoinStatus.Spent);
            Assert.Equal(expected, Fees());

            // A block's start notes what the sweeps' coins are worth while one of them is free.
            if (!noted)
                foreach (var row in sweeps)
                {
                    (row.CoinSats, row.CoinHeights, row.CoinsKeyScriptHex) = (new() { 90_000 }, new() { 3_000 }, script);
                    BtcAttestStore.SaveWithdrawal(row);
                    Assert.Equal(expected, Fees());
                }

            // Held again, then two of them free at once.
            Hold(0);
            Assert.Equal(expected, Fees());
            Free(1);
            Free(2);
            Assert.Equal(expected, Fees());
            Write(others[2], c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Pinned, "payment"));
            Fees();

            // The second sweep settles: its coin is spent, and it keeps nothing back. The third closes unpaid: its coin is as any other.
            Write(inputs[1], c => c.Status = VaultCoinStatus.Spent);
            Fees();
            sweeps[1].State = VaultWithdrawalState.Settled;
            BtcAttestStore.SaveWithdrawal(sweeps[1]);
            Fees();
            Write(others[2], c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Unspent, null));
            Assert.Equal(expected - ownFee, Fees());
            sweeps[2].State = VaultWithdrawalState.Void;
            BtcAttestStore.SaveWithdrawal(sweeps[2]);
            var closed = Fees();
            Write(inputs[2], c => c.Status = VaultCoinStatus.Spent);
            Assert.NotEqual(closed, Fees());
            Console.WriteLine($"{coins} free coins, sweeps {(noted ? "noted" : "not noted")}, coins {(withoutScript ? "without" : "with")} a script: {figures} figures went through at most {most} free coins each");
            Assert.InRange(most, 0, 8);
        }

        /// <summary>
        /// A free coin that a fixed sweep spends is written again under another script, or under none, once or a few times between two figures: whichever of
        /// the scripts comes first, and whether the writes stay or are taken back, the figure is the plain walk's, and the one of totals made anew.
        /// </summary>
        [Theory]
        [InlineData(20)]
        [InlineData(70)] // more than one sweep takes: the key's values count, not only its totals
        public async Task AFreeCoinOfAFixedSweep_WrittenUnderAnotherScript_CountsWhereItIsNow(int coins)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            string Script() => BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            var first = Script();
            FixedOnOneCoinEach(uid, 2, true, "swept", true, sats: 90_000);
            SeedCoins(uid, null, 5, i => 6_000 + i, tag: "early");
            SeedCoins(uid, first, coins, i => 5_000 + 100 * (i % 37), tag: "first");
            ReplaceTheKey(uid);
            var second = Script();
            SeedCoins(uid, second, coins, i => 7_000 + 100 * (i % 31), tag: "second");
            ReplaceTheKey(uid);
            var sweep = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).OrderBy(r => r.Ref, StringComparer.Ordinal).First();
            var input = sweep.LiveCoins().Single();
            const string held = "held", spent = "spent";
            var db = BtcAttestStore.Db;
            void Write(string? to)
            {
                var (next, was) = (BtcAttestStore.Coin(input)!, BtcAttestStore.Coin(input)!);
                (next.Status, next.PinnedToRef) = to == held ? (VaultCoinStatus.Pinned, sweep.Ref) : (to == spent ? VaultCoinStatus.Spent : VaultCoinStatus.Unspent, null);
                if (to is not (held or spent)) next.ScriptHex = to;
                BtcAttestStore.SaveCoin(next, was, db);
            }
            var places = new[] { null, first, second, held, spent };
            var paths = places.Select(p => new[] { p }).ToList();
            paths.AddRange(paths.ToList().SelectMany(p => places.Select(next => p.Append(next).ToArray())));
            if (coins == 20) paths.AddRange(paths.Where(p => p.Length == 2).ToList().SelectMany(p => places.Select(next => p.Append(next).ToArray())));

            var different = new HashSet<long>();
            foreach (var from in places)
            {
                Write(from);
                var before = FeesAsWalked(uid);
                different.Add(before);
                foreach (var path in paths)
                {
                    void Same(string when, long? expected = null)
                    {
                        var (walked, fees) = (BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1, useTotals: false), BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1));
                        Assert.True(walked == fees && walked == (expected ?? walked), $"{Name(from)} to {string.Join(", ", path.Select(Name))}, {when}: {fees}, by the plain walk {walked}");
                    }
                    string Name(string? place) => place == null ? "no script" : place == first ? "the first" : place == second ? "the second" : place;
                    Assert.True(db.BeginTrans());
                    foreach (var to in path) Write(to);
                    Same("before a rollback");
                    db.Rollback();
                    Same("after it", before);
                    foreach (var to in path) Write(to);
                    Same("written");
                    Write(from);
                    Same("written back", before);
                }
                BtcAttestStore.RebuildKeyCoins();
                Assert.Equal(before, FeesAsWalked(uid));
            }
            Assert.True(Assert.Single(different) > 0); // wherever it is, it is paid for with the sweep and once
        }
    }
}
