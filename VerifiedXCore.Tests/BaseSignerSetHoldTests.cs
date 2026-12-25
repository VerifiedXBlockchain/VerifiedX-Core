using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The V6 Base list is P and the seats that left P whose bond still holds the stake. From SlashBurnHeight a seat whose
    /// exit point was still locked there is held through the evidence window, so it stays on the list that much longer, and
    /// the key it last gave is looked up over that hold. A seat freed before the gate goes as before. For P of three to 512.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseSignerSetHoldTests : IDisposable
    {
        private const long Gate = 10_000;
        private const long ChangePoint = 15_000;
        private const long Tip = 15_050;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long, long, long, long, long) _prior =
            (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatSignOfLifeBlocks, Globals.SlashBurnHeight, Globals.SigningRecordBlocks);

        public BaseSignerSetHoldTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"basehold_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.SeatPopulationHeight = 0;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatSignOfLifeBlocks = 100;
            Globals.SlashBurnHeight = Gate;
            Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;
            VBTCValidatorRegistry.InvalidateCache();
        }

        public void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatSignOfLifeBlocks, Globals.SlashBurnHeight, Globals.SigningRecordBlocks) = _prior;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private sealed record Seat(string Pub, string Address);

        private static Seat NewSeat()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Seat(pub, AccountData.GetHumanAddress(pub));
        }

        /// <summary>A block at <paramref name="height"/> carrying a heartbeat from each seat, with its key.</summary>
        private static void Heartbeats(long height, IEnumerable<Seat> seats) =>
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = height, Hash = $"hb{height}-{Guid.NewGuid():N}",
                Transactions = seats.Select(s => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = s.Address, ToAddress = s.Address, Hash = $"t{height}{s.Address}",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = s.Address, IPAddress = "10.0.0.1", FrostPublicKey = s.Pub }),
                }).ToList(),
            });

        /// <summary>A seat that left P at <paramref name="exitPoint"/>, its bond's exit recorded there.</summary>
        private static void LeftAt(Seat seat, long exitPoint)
        {
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                .Upsert(new ValidatorSeatRow { Address = seat.Address, State = SeatState.Out, ExitPointHeight = exitPoint });
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                .Upsert(new ValidatorBondRow { Address = seat.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = exitPoint });
        }

        private static string Base(Seat s) => BaseSignerSetPolicy.BaseAddressOf(s.Pub).ToLowerInvariant();

        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(512)]
        public void ASeatLeftAfterTheGate_StaysOnTheBaseListThroughItsHold_AndOneFreedBeforeItGoes(int n)
        {
            var p = Enumerable.Range(0, n).Select(_ => NewSeat()).ToList();
            var (held, freed) = (NewSeat(), NewSeat());
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = ChangePoint, Members = p.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = n });
            LeftAt(held, Gate);                    // its exit point is the gate: held 14,500 blocks
            LeftAt(freed, Gate - 1_200);           // freed by the gate's own block: stays free
            Heartbeats(Gate - 50, new[] { held });
            Heartbeats(Gate - 1_250, new[] { freed });
            Heartbeats(Tip - 50, p);

            // Its last key was given long before the old window (sign of life + change point + 1,200 blocks) began.
            Assert.True(Gate - 50 < Tip - (Globals.SeatSignOfLifeBlocks + Globals.SeatChangePointBlocks + ValidatorBond.ExitWaitBlocks));
            Assert.Equal(held.Pub, BaseSignerSetPolicy.SeatContactsV6(Tip)[held.Address].PublicKey);
            var target = BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!;
            Assert.Equal(p.Append(held).Select(Base).OrderBy(a => a, StringComparer.Ordinal), target);
            Assert.DoesNotContain(Base(freed), target);

            // Below the gate the hold is 1,200 blocks: the seat that left is off the list, as before.
            Globals.SlashBurnHeight = long.MaxValue;
            VBTCValidatorRegistry.InvalidateCache();
            Assert.False(BaseSignerSetPolicy.SeatContactsV6(Tip).ContainsKey(held.Address));
            Assert.Equal(p.Select(Base).OrderBy(a => a, StringComparer.Ordinal), BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!);
        }

        /// <summary>
        /// From the Base list rule the target is P: a seat that left, by an exit whose bond still holds or by turning S3C (whose
        /// bond never records an exit), is off it at its exit point. Counted on the list, departed addresses gave a coalition
        /// under a third of P the contract's veto. Below the rule both stay, as before.
        /// </summary>
        [Fact]
        public void FromTheRule_ADepartedOrS3CSeat_IsOffTheTarget()
        {
            var prior = Globals.BaseListReferenceRuleHeight;
            try
            {
                var p = Enumerable.Range(0, 10).Select(_ => NewSeat()).ToList();
                var (held, s3c) = (NewSeat(), NewSeat());
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = ChangePoint, Members = p.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 12 });
                LeftAt(held, ChangePoint - 100);
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = s3c.Address, State = SeatState.Out, ExitPointHeight = ChangePoint - 100, IsS3C = true });
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = s3c.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                Heartbeats(Tip - 50, p.Append(held).Append(s3c));

                Globals.BaseListReferenceRuleHeight = long.MaxValue;
                var before = BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!;
                Assert.Contains(Base(held), before);
                Assert.Contains(Base(s3c), before);

                Globals.BaseListReferenceRuleHeight = ChangePoint;
                Assert.Equal(p.Select(Base).OrderBy(a => a, StringComparer.Ordinal), BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!);
                // Both go with the next change.
                Assert.Equal(new[] { Base(held), Base(s3c) }.OrderBy(a => a, StringComparer.Ordinal),
                    BaseSignerSetPolicy.ChangeTo(ChangePoint, p.Select(Base), before, "seed", null, BaseSignerSetPolicy.SeatContactsV6(Tip)).Remove);
            }
            finally { Globals.BaseListReferenceRuleHeight = prior; }
        }

        /// <summary>
        /// One attestation outage suspended seven of ten seats and left three. From the Base list rule the seats the outage
        /// suspended stay on the target (a silent seat does not), a change keeps at least two thirds of the reference on the
        /// contract (the removals made then drawn by the seed), and a pending removal below that floor is cancelled. Below the
        /// rule the change took seven off at once and left the three to mint alone. Seats that are only suspended, not gone,
        /// are off the target and stay on the contract.
        /// </summary>
        [Fact]
        public void FromTheRule_AnOutageCannotShrinkTheBaseListBelowTwoThirdsOfTheReference()
        {
            var (priorRule, priorV6, priorLast) = (Globals.BaseListReferenceRuleHeight, Globals.BaseBridgeV6Height, Globals.LastBlock);
            try
            {
                Globals.BaseBridgeV6Height = 1;
                Globals.LastBlock = new Block { Height = Tip };
                var p = Enumerable.Range(0, 3).Select(_ => NewSeat()).ToList();
                var outage = Enumerable.Range(0, 4).Select(_ => NewSeat()).ToList();
                var silent = Enumerable.Range(0, 3).Select(_ => NewSeat()).ToList();
                var all = p.Concat(outage).Concat(silent).ToList();
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = ChangePoint, Members = p.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 10 });
                void All(SeatState state)
                {
                    foreach (var s in outage.Concat(silent))
                        DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                            .Upsert(new ValidatorSeatRow { Address = s.Address, State = state, SuspendedAtHeight = ChangePoint });
                }
                All(SeatState.Suspended);
                foreach (var s in outage) VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.NoteSuspended(s.Address, ChangePoint);
                Heartbeats(Tip - 50, all);
                var contract = all.Select(Base).ToList();

                Globals.BaseListReferenceRuleHeight = long.MaxValue;
                var before = BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!;
                Assert.Equal(3, before.Count);
                Assert.Equal(7, BaseSignerSetPolicy.ChangeTo(ChangePoint, before, contract, "seed").Remove.Count);

                Globals.BaseListReferenceRuleHeight = ChangePoint;
                var target = BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!;
                Assert.Equal(p.Concat(outage).Select(Base).OrderBy(a => a, StringComparer.Ordinal), target);
                Assert.Equal(7, BaseSignerSetPolicy.FloorV6(ChangePoint));
                Assert.True(BaseSignerSetPolicy.ChangeTo(ChangePoint, target, contract, "seed").Empty);

                // Were all seven gone, the floor still keeps seven, and the seed decides which go.
                All(SeatState.Out);
                var three = p.Select(Base).ToList();
                var draws = Enumerable.Range(0, 10).Select(i => BaseSignerSetPolicy.ChangeTo(ChangePoint, three, contract, $"seed-{i}").Remove).ToList();
                Assert.All(draws, d => Assert.Equal(3, d.Count));
                Assert.True(draws.Select(d => string.Join(",", d)).Distinct().Count() > 1);
                All(SeatState.Suspended);

                // A seat the outage suspended that sends nothing for longer than the usual key window keeps its place on the target.
                var priorExit = Globals.SeatSuspendedExitBlocks;
                try
                {
                    Globals.SeatSuspendedExitBlocks = 50_000;
                    var quiet = NewSeat();
                    DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                        .Upsert(new ValidatorSeatRow { Address = quiet.Address, State = SeatState.Suspended, SuspendedAtHeight = ChangePoint });
                    VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.NoteSuspended(quiet.Address, ChangePoint);
                    Heartbeats(Tip - 5_000, new[] { quiet });
                    VBTCValidatorRegistry.InvalidateCache();
                    Assert.Contains(Base(quiet), BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!);
                }
                finally { Globals.SeatSuspendedExitBlocks = priorExit; }

                // A pending removal that would leave six is cancelled; one that leaves seven is not.
                var tooMany = new BaseBridgeService.PendingRemoval(silent.Concat(outage.Take(1)).Select(Base).ToList(), Array.Empty<string>(), 1) { Nonce = 1 };
                var enough = new BaseBridgeService.PendingRemoval(silent.Select(Base).ToList(), Array.Empty<string>(), 1) { Nonce = 1 };
                Assert.NotNull(BaseValidatorSyncService.LiveTargetOf(tooMany, Tip, 1, contract));
                Assert.Null(BaseValidatorSyncService.LiveTargetOf(enough, Tip, 1, contract));

                // Beside a standing validator change that removes another seat, the removal that leaves seven by itself would
                // leave six once both run: cancelled. A change that removes the same seats takes nothing more off.
                Assert.NotNull(BaseValidatorSyncService.LiveTargetOf(enough, Tip, 1, contract, new[] { Base(outage[0]) }));
                Assert.Null(BaseValidatorSyncService.LiveTargetOf(enough, Tip, 1, contract, new[] { Base(silent[0]) }));
                // One that the change adds makes up for the seat it removes; but the removal may run first, and must leave seven by itself.
                Assert.Null(BaseValidatorSyncService.LiveTargetOf(enough, Tip, 1, contract, new[] { Base(outage[0]) }, 1));
                Assert.NotNull(BaseValidatorSyncService.LiveTargetOf(enough, Tip, 1, contract.Where(v => v != Base(outage[0])).ToList(), Array.Empty<string>(), 5));
            }
            finally
            {
                (Globals.BaseListReferenceRuleHeight, Globals.BaseBridgeV6Height, Globals.LastBlock) = (priorRule, priorV6, priorLast);
            }
        }

        /// <summary>
        /// Three seats kept signing and an outage suspended seven. The seven come back together: each is queued as returning
        /// (its outage record cleared), and only one a change point re-enters P. From the rule they stay on the target while
        /// the reference counts them, so no change takes them off the contract; taken off, the list fell to the floor of seven
        /// around the three, who then held a third of it. Below the rule they were off.
        /// </summary>
        [Fact]
        public void FromTheRule_SeatsReturningFromAnOutage_StayOnTheBaseList()
        {
            var (priorRule, priorV6, priorLast) = (Globals.BaseListReferenceRuleHeight, Globals.BaseBridgeV6Height, Globals.LastBlock);
            try
            {
                Globals.BaseBridgeV6Height = 1;
                Globals.LastBlock = new Block { Height = Tip };
                var signing = Enumerable.Range(0, 3).Select(_ => NewSeat()).ToList();
                var back = Enumerable.Range(0, 7).Select(_ => NewSeat()).ToList();
                var reentered = back[0];
                var all = signing.Concat(back).ToList();
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                {
                    ChangePointHeight = ChangePoint, Reference = 10,
                    Members = signing.Append(reentered).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(),
                });
                foreach (var s in back.Skip(1))
                    DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                        .Upsert(new ValidatorSeatRow { Address = s.Address, State = SeatState.Queued, Returning = true, QueuedAtHeight = ChangePoint });
                // A seat queued as a new join (not returning), and an S3C one returning, are not held on the list.
                var (fresh, s3c) = (NewSeat(), NewSeat());
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = fresh.Address, State = SeatState.Queued, QueuedAtHeight = ChangePoint });
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = s3c.Address, State = SeatState.Queued, Returning = true, IsS3C = true, QueuedAtHeight = ChangePoint });
                Heartbeats(Tip - 50, all.Append(fresh).Append(s3c));
                var contract = all.Select(Base).ToList();

                Globals.BaseListReferenceRuleHeight = ChangePoint;
                var target = BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!;
                Assert.Equal(all.Select(Base).OrderBy(a => a, StringComparer.Ordinal), target);
                Assert.Empty(BaseSignerSetPolicy.ChangeTo(ChangePoint, target, contract, "seed").Remove);

                Globals.BaseListReferenceRuleHeight = long.MaxValue;
                Assert.Equal(signing.Append(reentered).Select(Base).OrderBy(a => a, StringComparer.Ordinal), BaseSignerSetPolicy.TargetV6(ChangePoint, Tip + 1)!);
            }
            finally
            {
                (Globals.BaseListReferenceRuleHeight, Globals.BaseBridgeV6Height, Globals.LastBlock) = (priorRule, priorV6, priorLast);
            }
        }
    }
}
