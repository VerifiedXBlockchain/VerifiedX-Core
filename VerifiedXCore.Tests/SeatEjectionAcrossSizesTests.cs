using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The ejection at a change point across the sizes P takes, 3 to ValidatorSeats.MaxSeats: from SlashBurnHeight the seats
    /// slashed since the last change point are out of P there, beside a paced exit, and the reference is
    /// previous - LeavesAt(n) + new seats - ejected, floored at those counted. The bridge ceiling, which reads P, follows from
    /// the block after the change point. Below the gate the tables written are byte for byte those of a chain with no slash.
    ///
    /// P is taken at change point 100 from rows written here (bonds funded at 50, seats since 100); block 200, the next change
    /// point, is applied with StateData.UpdateTreis as a node applies it. Slashes are at 160.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SeatEjectionAcrossSizesTests : IDisposable
    {
        private const long First = 100;
        private const long Next = 200;
        private const long SlashedAt = 160;

        private readonly List<string> _roots = new();
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (long, long, long, long, long) _priorHeights = (Globals.ValidatorBondHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatAnchorHeight, Globals.SlashBurnHeight);
        private readonly (long, long) _priorOther = (Globals.VaultBurnRuleHeight, Globals.BitcoinAttestationRecordHeight);
        private readonly (long, long, long, long, long, long, long) _priorSeats = (Globals.SeatAgeBlocks, Globals.SeatChangePointBlocks, Globals.SeatJoinWindowBlocks,
            Globals.SeatLeaveWindowBlocks, Globals.SeatSignOfLifeBlocks, Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks);

        public SeatEjectionAcrossSizesTests()
        {
            Globals.ValidatorBondHeight = 1;
            Globals.VaultBurnRuleHeight = long.MaxValue;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            Globals.SeatPopulationHeight = First;
            Globals.SeatRolesHeight = First;
            Globals.SeatAnchorHeight = 60;
            Globals.SeatAgeBlocks = 10;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatJoinWindowBlocks = 100;       // one change point: a tenth of N may join at each
            Globals.SeatLeaveWindowBlocks = 100;      // one change point: a hundredth of N, at least one, leaves at each
            Globals.SeatSignOfLifeBlocks = 1_000;
            Globals.SeatSuspendBlocks = 1_000;
            Globals.SeatSuspendedExitBlocks = 1_000;
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            (Globals.ValidatorBondHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatAnchorHeight, Globals.SlashBurnHeight) = _priorHeights;
            (Globals.VaultBurnRuleHeight, Globals.BitcoinAttestationRecordHeight) = _priorOther;
            (Globals.SeatAgeBlocks, Globals.SeatChangePointBlocks, Globals.SeatJoinWindowBlocks, Globals.SeatLeaveWindowBlocks,
                Globals.SeatSignOfLifeBlocks, Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = _priorSeats;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            foreach (var root in _roots) { try { Directory.Delete(root, recursive: true); } catch { } }
        }

        private static string Seat(int i) => $"xSeat{i:D4}";

        /// <summary>A fresh chain state: <paramref name="seats"/> seats in force from change point 100, and the bonds and rows behind them.</summary>
        private void FreshState(int seats, IEnumerable<string>? queued = null)
        {
            try { DbContext.CloseDB(); } catch { }
            var root = Path.Combine(Path.GetTempPath(), $"seateject_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(root);
            _roots.Add(root);
            Globals.CustomPath = root;
            DbContext.Initialize();

            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            bonds.Upsert(new ValidatorBondRow { Address = "#seeded", BondedAtHeight = 1, FundedSinceHeight = 2 });
            rows.Upsert(new ValidatorSeatRow { Address = "#seeded", EnteredAtHeight = First });
            var members = Enumerable.Range(0, seats).Select(Seat).ToList();
            foreach (var a in members)
            {
                bonds.Upsert(new ValidatorBondRow { Address = a, BondedAtHeight = 40, FundedSinceHeight = 50, LastModifiedHeight = 50 });
                rows.Upsert(new ValidatorSeatRow { Address = a, State = SeatState.Seat, AgedAtHeight = 60, BondFundedSinceHeight = 50, EnteredAtHeight = First, LastSignOfLifeHeight = 150, LastModifiedHeight = First });
            }
            foreach (var a in queued ?? Enumerable.Empty<string>())
            {
                bonds.Upsert(new ValidatorBondRow { Address = a, BondedAtHeight = 40, FundedSinceHeight = 50, LastModifiedHeight = 50 });
                rows.Upsert(new ValidatorSeatRow { Address = a, State = SeatState.Queued, AgedAtHeight = 60, BondFundedSinceHeight = 50, QueuedAtHeight = First, LastSignOfLifeHeight = 150, LastModifiedHeight = First });
            }
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = First, Members = members.OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = seats, LastModifiedHeight = First });
            Globals.LastBlock = new Block { Height = SlashedAt };
        }

        private static void Slash(string address) => ValidatorBond.MarkSlashed(address, SlashedAt, null);

        private static void AskToLeave(string address) => ValidatorSeats.RequestLeave(address, 120, toS3C: false);

        private static async Task ApplyChangePoint()
        {
            var block = new Block { Height = Next, Hash = $"b{Next}-{Guid.NewGuid():N}", StateRoot = "root" + Next, Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        /// <summary>The seat tables as the change point left them, serialized as the store keeps them.</summary>
        private static string SeatTables() =>
            string.Join("\n", DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).FindAll().OrderBy(r => r.Address, StringComparer.Ordinal)
                    .Select(r => JsonSerializer.Serialize(BsonMapper.Global.ToDocument(r)))
                .Concat(DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).FindAll().OrderBy(r => r.ChangePointHeight)
                    .Select(r => JsonSerializer.Serialize(BsonMapper.Global.ToDocument(r)))));

        [Theory]
        [InlineData(3, 1)]
        [InlineData(4, 2)]
        [InlineData(10, 1)]
        [InlineData(10, 3)]
        [InlineData(52, 1)]
        [InlineData(100, 5)]
        [InlineData(300, 4)]
        [InlineData(511, 1)]
        [InlineData(512, 1)]
        [InlineData(512, 60)]
        public async Task TheSeatsSlashedSinceTheLastChangePoint_AreOutOfP_AndTheReferenceDropsByThemOutsideThePace(int n, int slashed)
        {
            Globals.SlashBurnHeight = 150;
            FreshState(n);
            var leaving = Seat(n - 1);
            AskToLeave(leaving);
            var ejected = Enumerable.Range(0, slashed).Select(Seat).ToList();
            ejected.ForEach(Slash);

            // Between the slash and the change point: still in P, and in the bridge ceiling (a stated limit).
            Assert.All(ejected, a => Assert.True(ValidatorSeats.IsSeatAt(a, Next)));
            Assert.Equal(n * BridgeLockCeiling.SatsPerSeat, BridgeLockCeiling.CeilingSats(Next));

            await ApplyChangePoint();
            var set = ValidatorSeats.SetAt(Next)!;
            var stay = n - slashed - 1;
            Assert.Equal(stay, set.Members.Count);
            Assert.All(ejected, a => Assert.DoesNotContain(a, set.Members));
            Assert.All(ejected, a => Assert.Equal(SeatState.Out, ValidatorSeats.Row(a)!.State));
            Assert.DoesNotContain(leaving, set.Members);
            Assert.Equal(Next, ValidatorBond.Row(leaving)!.ExitHeight);           // the paced exit is served as before
            var expected = Math.Max(stay, n - ValidatorSeats.LeavesAt(n) - slashed);
            Assert.Equal(expected, set.Reference);
            if (ValidatorSeats.LeavesAt(n) == 1) Assert.Equal(n - 1 - slashed, set.Reference);   // the paced exit and every ejection: all off at once
            Assert.False(ValidatorSeats.CeremoniesStoppedAt(Next + 1));

            // From the block after the change point, P's other roles read it without the ejected.
            Assert.Equal(stay * BridgeLockCeiling.SatsPerSeat, BridgeLockCeiling.CeilingSats(Next + 1));
            Assert.All(ejected, a => Assert.False(ValidatorSeats.IsSeatAt(a, Next + 1)));
        }

        /// <summary>
        /// A full P (ValidatorSeats.MaxSeats) takes a join only as a seat leaves: an ejection is such a leave, so the queue's head
        /// enters at the same change point, and the reference stays at the full count.
        /// </summary>
        [Fact]
        public async Task AtMaxSeats_AnEjectionFreesASeat_ForTheQueuesHead()
        {
            Globals.SlashBurnHeight = 150;
            var max = ValidatorSeats.MaxSeats;
            Assert.Equal(512, max);
            var head = "xQueued0001";
            FreshState(max, queued: new[] { head });
            Slash(Seat(7));

            await ApplyChangePoint();
            var set = ValidatorSeats.SetAt(Next)!;
            Assert.Equal(max, set.Members.Count);
            Assert.Contains(head, set.Members);
            Assert.DoesNotContain(Seat(7), set.Members);
            Assert.Equal(max, set.Reference);

            // Below the gate the full P stays as it was and the head keeps waiting.
            Globals.SlashBurnHeight = long.MaxValue;
            FreshState(max, queued: new[] { head });
            Slash(Seat(7));
            await ApplyChangePoint();
            Assert.Contains(Seat(7), ValidatorSeats.SetAt(Next)!.Members);
            Assert.Equal(SeatState.Queued, ValidatorSeats.Row(head)!.State);
        }

        /// <summary>Below SlashBurnHeight a slash mark is never read: the change point writes exactly what a chain with no slash writes.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(512)]
        public async Task BelowTheGate_TheChangePointWritesTheSameBytes_AsWithNoSlash(int n)
        {
            Globals.SlashBurnHeight = long.MaxValue;
            FreshState(n, queued: new[] { "xQueued0001" });
            AskToLeave(Seat(n - 1));
            await ApplyChangePoint();
            var clean = SeatTables();

            FreshState(n, queued: new[] { "xQueued0001" });
            AskToLeave(Seat(n - 1));
            Slash(Seat(0));
            Slash("xQueued0001");
            await ApplyChangePoint();
            Assert.Equal(clean, SeatTables());
            var set = ValidatorSeats.SetAt(Next)!;
            Assert.Equal(n, set.Members.Count);                                    // the paced exit out, the queue's head in
            Assert.Contains(Seat(0), set.Members);
            Assert.Contains("xQueued0001", set.Members);
        }
    }
}
