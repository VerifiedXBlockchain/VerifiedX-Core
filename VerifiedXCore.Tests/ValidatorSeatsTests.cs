using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The seats (trust model of 3 December 2026, section 4.1): one population of bonded, aged, public validator addresses,
    /// taken at fixed change points and stored. The first seats are the bonds funded by a block already mined when the rule
    /// was published; every later seat enters through a paced join queue. A heartbeat is a sign of life, not a seat.
    ///
    /// Blocks are applied with StateData.UpdateTreis, as a node applies them. A short clock: bonds from block 200, seats
    /// from block 600, a change point every 100 blocks, an age of 300 blocks, a sign of life within 200.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class ValidatorSeatsTests : IDisposable
    {
        private const long BondRule = 200;
        private const long Grandfather = 180;
        private const long Anchor = 250;
        private const long Seats = 600;
        private const decimal Stake = 5_000M;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorBond = Globals.ValidatorBondHeight;
        private readonly long _priorGrandfather = Globals.ValidatorBondGrandfatherHeight;
        private readonly long _priorBurnRule = Globals.VaultBurnRuleHeight;
        private readonly long _priorRecord = Globals.BitcoinAttestationRecordHeight;
        private readonly long _priorSeats = Globals.SeatPopulationHeight;
        private readonly long _priorAnchor = Globals.SeatAnchorHeight;
        private readonly long _priorSeatRolesForAnchor = Globals.SeatRolesHeight;
        private readonly long _priorAnchorAge = Globals.SeatAnchorAgeHeight;
        private readonly long _priorAge = Globals.SeatAgeBlocks;
        private readonly long _priorPoint = Globals.SeatChangePointBlocks;
        private readonly long _priorWindow = Globals.SeatJoinWindowBlocks;
        private readonly long _priorLife = Globals.SeatSignOfLifeBlocks;
        private readonly long _priorSuspend = Globals.SeatSuspendBlocks;
        private readonly long _priorSuspendedExit = Globals.SeatSuspendedExitBlocks;
        private readonly long _priorLeaveWindow = Globals.SeatLeaveWindowBlocks;

        private sealed record V(PrivateKey Key, string Pub, string Address);
        private readonly List<V> _old = Enumerable.Range(0, 10).Select(_ => NewKey()).ToList(); // validators from before the bonds
        private readonly List<V> _late = Enumerable.Range(0, 2).Select(_ => NewKey()).ToList(); // registered after the anchor

        public ValidatorSeatsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"valseat_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorBondHeight = BondRule;
            Globals.ValidatorBondGrandfatherHeight = Grandfather;
            Globals.VaultBurnRuleHeight = long.MaxValue;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            Globals.SeatPopulationHeight = Seats;
            Globals.SeatAnchorHeight = Anchor;
            Globals.SeatAnchorAgeHeight = long.MaxValue;
            Globals.SeatAgeBlocks = 300;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatJoinWindowBlocks = 1_000;   // ten change points: a tenth of N is N / 100 a change point
            Globals.SeatSignOfLifeBlocks = 200;
            Globals.LastBlock = new Block { Height = 148 };

            long h = 150;
            foreach (var v in _old) Mine(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER, h++);
            foreach (var v in _old.Concat(_late)) Fund(v, Stake + 10M);
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.ValidatorBondHeight = _priorBond;
            Globals.ValidatorBondGrandfatherHeight = _priorGrandfather;
            Globals.VaultBurnRuleHeight = _priorBurnRule;
            Globals.BitcoinAttestationRecordHeight = _priorRecord;
            Globals.SeatPopulationHeight = _priorSeats;
            Globals.SeatAnchorHeight = _priorAnchor;
            Globals.SeatAnchorAgeHeight = _priorAnchorAge;
            Globals.SeatRolesHeight = _priorSeatRolesForAnchor;
            Globals.SeatAgeBlocks = _priorAge;
            Globals.SeatChangePointBlocks = _priorPoint;
            Globals.SeatJoinWindowBlocks = _priorWindow;
            Globals.SeatSignOfLifeBlocks = _priorLife;
            Globals.SeatSuspendBlocks = _priorSuspend;
            Globals.SeatSuspendedExitBlocks = _priorSuspendedExit;
            Globals.SeatLeaveWindowBlocks = _priorLeaveWindow;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static V NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static void Fund(V who, decimal balance) =>
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = who.Address, Balance = balance, Nonce = 0 });

        private static Transaction LifecycleTx(V v, TransactionType type, bool isS3C = false)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0, TransactionType = type,
                Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "8.8.8.8", FrostPublicKey = v.Pub, IsS3C = isS3C }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        /// <summary>A registration, heartbeat or exit in a block of the chain (what the validator registry reads), not applied.</summary>
        private static void Mine(V v, TransactionType type, long height, bool isS3C = false) =>
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = height, Hash = $"h{height}-{Guid.NewGuid():N}", Transactions = new List<Transaction> { LifecycleTx(v, type, isS3C) } });

        /// <summary>Mines a block and applies it to state.</summary>
        private static async Task Apply(long height, params Transaction[] txs)
        {
            var block = new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", StateRoot = "root" + height, Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        private static List<string> Members(long changePoint) => ValidatorSeats.SetAt(changePoint)?.Members ?? new List<string>();

        /// <summary>
        /// The bonds start at 200 and their stakes are looked at in 201 (the validators from before the bonds count as aged
        /// there). Two more validators register at 300 and are seen funded at 400, after the anchor.
        /// </summary>
        private async Task BondEveryone()
        {
            await Apply(BondRule);
            await Apply(BondRule + 1);
            await Apply(300, _late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
            await Apply(400);
            Assert.Equal(400, ValidatorBond.Row(_late[0].Address)!.FundedSinceHeight);
        }

        [Fact]
        public async Task TheFirstSeats_AreTheBondsFundedByTheAnchor_AgedPublicAndSeenRecently()
        {
            await BondEveryone();
            // Seen in the 200 blocks before the seats start: eight public validators and one S3C. _old[9] is not seen.
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            Mine(_old[8], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++, isS3C: true);
            Mine(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);

            // Before the rule nothing is kept.
            await Apply(Seats - 1);
            Assert.Null(ValidatorSeats.SetAt(Seats - 1));
            Assert.Null(ValidatorSeats.Row(_old[0].Address));

            await Apply(Seats);
            var first = Members(Seats);
            Assert.Equal(_old.Take(8).Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal), first);
            Assert.DoesNotContain(_old[8].Address, first);   // S3C: outside P
            Assert.DoesNotContain(_old[9].Address, first);   // no sign of life before the start
            Assert.DoesNotContain(_late[0].Address, first);  // funded after the anchor: it enters through the queue
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(_late[0].Address)!.State); // and not yet aged at 600 (aged at 700)
            Assert.Null(ValidatorSeats.Row(_old[9].Address));
            Assert.True(ValidatorSeats.Row(_old[8].Address)!.IsS3C);

            // Stamped with the block that wrote it: snapshots and the rollback guard see it.
            Assert.Equal(Seats, ValidatorSeats.SetAt(Seats)!.LastModifiedHeight);
            Assert.True(BtcAttestStore.ChangedAbove(Seats - 1));

            // The set taken at 600 governs the blocks after it, not block 600 itself (judged before it was applied).
            Assert.Null(ValidatorSeats.SetInForceAt(Seats));
            Assert.True(ValidatorSeats.IsSeatAt(_old[0].Address, Seats + 1));
            Assert.True(ValidatorSeats.IsSeatAt(_old[0].Address, Seats + 100));
            Assert.False(ValidatorSeats.IsSeatAt(_late[0].Address, Seats + 1));

            // Only change points take a set.
            await Apply(Seats + 50);
            Assert.Null(ValidatorSeats.SetAt(Seats + 50));
        }

        [Fact]
        public async Task LaterSeats_EnterThroughTheQueue_InTheOrderTheyAged_AtThePace_AndOnlyWithASignOfLife()
        {
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            Assert.Equal(8, Members(Seats).Count);

            // Both late validators send a heartbeat (a sign of life). They are aged from 700.
            await Apply(650, _late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
            Assert.Equal(650, ValidatorSeats.Row(_late[0].Address)!.LastSignOfLifeHeight);

            // At 700 both queue; one seat enters a change point at this size (a tenth of 8 is less than one seat).
            Assert.Equal(1, ValidatorSeats.JoinsAt(8));
            await Apply(700);
            var ordered = _late.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Contains(ordered[0], Members(700));
            Assert.DoesNotContain(ordered[1], Members(700));
            Assert.Equal(SeatState.Queued, ValidatorSeats.Row(ordered[1])!.State);
            Assert.Equal(700, ValidatorSeats.Row(ordered[1])!.AgedAtHeight);

            // The second enters at the next change point.
            await Apply(800);
            Assert.Contains(ordered[1], Members(800));
            Assert.Equal(10, Members(800).Count);
        }

        /// <summary>
        /// The ceiling is the most holders a key may have: a ceremony takes every reachable seat, so with all of P online
        /// every seat is in it, and it must still fit.
        /// </summary>
        [Fact]
        public void TheSeatCeiling_LetsAllOfPTakePartInOneCeremony()
        {
            Assert.Equal(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants, ValidatorSeats.MaxSeats);
        }

        /// <summary>A full P takes nobody from the queue; a seat that leaves makes room, and the queue's head takes it.</summary>
        [Fact]
        public async Task AFullP_TakesAJoinOnlyAsASeatLeaves()
        {
            var prior = ValidatorSeats.MaxSeats;
            Globals.SeatLeaveWindowBlocks = 100;
            try
            {
                ValidatorSeats.MaxSeats = 8;
                await EightSeats();
                await Apply(650, _late.Take(1).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).Concat(Heartbeats(_old.Take(8))).ToArray());
                await Apply(700);
                Assert.Equal(SeatState.Queued, ValidatorSeats.Row(_late[0].Address)!.State);   // full: it waits
                Assert.Equal(8, Members(700).Count);

                await Apply(750, Heartbeats(_old.Take(8)).Append(LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT))
                    .Append(LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                await Apply(800);                                                              // the exit is served; the head enters
                Assert.DoesNotContain(_old[0].Address, Members(800));
                Assert.Contains(_late[0].Address, Members(800));
                Assert.Equal(8, Members(800).Count);
            }
            finally { ValidatorSeats.MaxSeats = prior; }
        }

        /// <summary>
        /// While the Base list keeps a seat from outside P (here one a finality outage suspended), a new seat waits in the
        /// queue from the height: taking the kept seat's place in P put one more address on the list than the reference
        /// counts. Once the kept seat is back in P the new one enters. Below the height it enters at once, as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANewSeat_WaitsWhileTheBaseListKeepsASeatFromOutsideP_FromTheHeight(bool rule)
        {
            var prior = Globals.KeptSeatsHoldJoinsHeight;
            try
            {
                Globals.KeptSeatsHoldJoinsHeight = rule ? Seats : long.MaxValue;
                await EightSeats();
                await Apply(650, _late.Take(1).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).Concat(Heartbeats(_old.Take(8))).ToArray());
                // _old[7] suspended by a finality outage after its last sign of life: the Base list keeps it.
                var kept = ValidatorSeats.Row(_old[7].Address)!;
                kept.State = SeatState.Suspended;
                kept.SuspendedForFinality = true;
                kept.SuspendedAtHeight = 680;
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(kept);
                Assert.True(ValidatorSeats.KeptOnBaseListOutsideP(kept, 700));

                await Apply(700, Heartbeats(_old.Take(7)).Append(LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
                Assert.Equal(rule ? SeatState.Queued : SeatState.Seat, ValidatorSeats.Row(_late[0].Address)!.State);

                // The kept seat comes back into P: the new one enters.
                var h = 750L;
                for (; ValidatorSeats.Row(_late[0].Address)!.State != SeatState.Seat && h <= 1_000; h += 50)
                    await Apply(h, Heartbeats(_old.Take(8)).Append(LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_late[0].Address)!.State);
                if (rule) Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_old[7].Address)!.State);   // it entered after the kept seat came back
            }
            finally { Globals.KeptSeatsHoldJoinsHeight = prior; }
        }

        /// <summary>
        /// A seat suspended for its own silence while an attestation-outage record of an earlier suspension is still kept for its
        /// address: below the height the record made the Base list keep it, and every new seat waited. From the height the record
        /// speaks only for the suspension it was written at, so the new seat enters; a record of the suspension the seat is in
        /// still keeps it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnOutageRecordOfAnEarlierSuspension_HoldsNoNewSeat_FromTheHeight(bool rule)
        {
            var prior = (Globals.KeptSeatsHoldJoinsHeight, Globals.OutageRowsBoundHeight);
            try
            {
                Globals.KeptSeatsHoldJoinsHeight = Seats;
                Globals.OutageRowsBoundHeight = rule ? Seats : long.MaxValue;
                await EightSeats();
                await Apply(650, _late.Take(1).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).Concat(Heartbeats(_old.Take(8))).ToArray());
                var silent = ValidatorSeats.Row(_old[7].Address)!;
                silent.State = SeatState.Suspended;                            // for its own silence, at 680
                silent.SuspendedForFinality = false;
                silent.SuspendedAtHeight = 680;
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(silent);
                VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.NoteSuspended(silent.Address, 100, DbContext.DB_BtcAttest); // left by an earlier outage
                Assert.Equal(!rule, ValidatorSeats.KeptOnBaseListOutsideP(silent, 700));

                await Apply(700, Heartbeats(_old.Take(7)).Append(LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
                Assert.Equal(rule ? SeatState.Seat : SeatState.Queued, ValidatorSeats.Row(_late[0].Address)!.State);

                // A record of the suspension it is in keeps it, from the height as before it.
                VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.NoteSuspended(silent.Address, 680, DbContext.DB_BtcAttest);
                Assert.True(ValidatorSeats.KeptOnBaseListOutsideP(ValidatorSeats.Row(_old[7].Address)!, 750));
            }
            finally { (Globals.KeptSeatsHoldJoinsHeight, Globals.OutageRowsBoundHeight) = prior; }
        }

        /// <summary>
        /// A new seat queued ahead of a kept seat that comes back at the same change point (an older bond, aged first) is not
        /// passed over for it: the returning seat is taken first, and with it back the new one enters at that change point.
        /// </summary>
        [Fact]
        public async Task ANewSeatAheadOfAReturningKeptSeat_EntersAtTheSameChangePoint()
        {
            var prior = (Globals.KeptSeatsHoldJoinsHeight, ValidatorSeats.MaxSeats);
            try
            {
                Globals.KeptSeatsHoldJoinsHeight = Seats;
                ValidatorSeats.MaxSeats = 8;
                await EightSeats();
                await Apply(650, _late.Take(1).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).Concat(Heartbeats(_old.Take(8))).ToArray());
                await Apply(700);                                              // P is full: the newcomer queues
                Assert.Equal(SeatState.Queued, ValidatorSeats.Row(_late[0].Address)!.State);
                ValidatorSeats.MaxSeats = prior.MaxSeats;

                var seats = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
                var kept = ValidatorSeats.Row(_old[7].Address)!;
                kept.State = SeatState.Queued;                                 // on its way back from a finality outage: kept on the Base list
                kept.Returning = true;
                kept.SuspendedForFinality = true;
                kept.AgedAtHeight = 600;
                seats.Upsert(kept);
                var newcomer = ValidatorSeats.Row(_late[0].Address)!;
                newcomer.AgedAtHeight = 1;                                     // aged before the returning seat: it sorts ahead of it
                seats.Upsert(newcomer);
                Assert.True(newcomer.AgedAtHeight < kept.AgedAtHeight);

                await Apply(750, Heartbeats(_old.Take(8)).Append(LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
                await Apply(800, Heartbeats(_old.Take(8)).Append(LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_old[7].Address)!.State);
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_late[0].Address)!.State);   // at the same change point
            }
            finally { (Globals.KeptSeatsHoldJoinsHeight, ValidatorSeats.MaxSeats) = prior; }
        }

        /// <summary>
        /// The first P is seeded with at most the ceiling: the longest aged first, then by address. The eight validators from
        /// before the bonds count as aged at the first look; two that registered after the grandfather height wait the full
        /// time, so they come last, and between them the lower address wins. The rest queue, and a full P takes none.
        /// </summary>
        [Fact]
        public async Task TheFirstP_IsSeededWithAtMostTheCeiling_LongestAgedFirst()
        {
            var prior = ValidatorSeats.MaxSeats;
            try
            {
                // Both below every old address: a seed by address alone would take them before an older validator.
                var lowestOld = _old.Take(8).Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).First();
                var newer = new List<V>();
                while (newer.Count < 2) { var k = NewKey(); if (string.CompareOrdinal(k.Address, lowestOld) < 0) newer.Add(k); }
                newer = newer.OrderBy(v => v.Address, StringComparer.Ordinal).ToList();
                foreach (var v in newer) { Fund(v, Stake + 10M); Mine(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER, Grandfather + 10 + newer.IndexOf(v)); }
                ValidatorSeats.MaxSeats = 9;
                await BondEveryone();
                Assert.True(ValidatorBond.Row(newer[0].Address)!.FundedSinceHeight > ValidatorBond.Row(_old[0].Address)!.FundedSinceHeight);
                long h = 560;
                foreach (var v in _old.Take(8).Concat(newer)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
                await Apply(Seats);

                var expected = _old.Take(8).Select(v => v.Address).Append(newer[0].Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                Assert.Equal(expected, Members(Seats));                                        // the eight oldest, then the lower address
                Assert.NotEqual(SeatState.Seat, ValidatorSeats.Row(newer[1].Address)!.State);

                await Apply(650, Heartbeats(_old.Take(8).Concat(newer)));
                await Apply(700);
                Assert.Equal(expected, Members(700));                                          // full: nobody enters
                Assert.Equal(SeatState.Queued, ValidatorSeats.Row(newer[1].Address)!.State);
            }
            finally { ValidatorSeats.MaxSeats = prior; }
        }

        [Fact]
        public async Task AnAgedBond_WithNoSignOfLifeInTheWindow_DoesNotQueue()
        {
            await BondEveryone();
            await Apply(Seats);
            // A heartbeat at 650, then nothing: by 900 it is more than 200 blocks old.
            await Apply(650, LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            await Apply(900);
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(_late[0].Address)!.State);
            Assert.DoesNotContain(_late[0].Address, Members(900));
            // A new heartbeat brings it in.
            await Apply(950, LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            await Apply(1_000);
            Assert.Contains(_late[0].Address, Members(1_000));
        }

        [Fact]
        public async Task ASeatThatExitsOrDeclaresS3C_LeavesFromAChangePoint_OneAChangePointAtThisSize()
        {
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            Assert.Contains(_old[0].Address, Members(Seats));
            Assert.Contains(_old[1].Address, Members(Seats));

            await Apply(650, LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_EXIT), LifecycleTx(_old[1], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C: true));
            // Still seats for the rest of the change point's term ...
            Assert.True(ValidatorSeats.IsSeatAt(_old[0].Address, 700));
            await Apply(700);
            // ... then out at the leave pace, one a change point at this size, in request order (same block: by address).
            var first = new[] { _old[0].Address, _old[1].Address }.OrderBy(a => a, StringComparer.Ordinal).First();
            var second = first == _old[0].Address ? _old[1].Address : _old[0].Address;
            Assert.DoesNotContain(first, Members(700));
            Assert.Contains(second, Members(700));
            await Apply(800);
            Assert.DoesNotContain(second, Members(800));
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(_old[1].Address)!.State);
            Assert.True(ValidatorSeats.Row(_old[1].Address)!.IsS3C);
        }

        [Fact]
        public async Task AHeartbeat_DoesNotDecideWhoIsASeat()
        {
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            // No heartbeat from anybody for 500 blocks: every seat is still a seat.
            await Apply(1_100);
            Assert.Equal(Members(Seats), Members(1_100));
        }

        [Fact]
        public async Task ANodeWhoseSeatsStartedAtAnotherBlock_IsToldItsStateWasBuiltUnderOtherSettings()
        {
            await BondEveryone();
            await Apply(Seats);
            Assert.Null(ValidatorSeats.BuiltUnderOtherSettings(Seats));
            Assert.Null(BtcAttestStore.BuiltUnderOtherSettings(Seats));

            Globals.SeatPopulationHeight = Seats + 100;   // a release that starts them later
            Assert.Contains("this release starts them at", ValidatorSeats.BuiltUnderOtherSettings(Seats));
            Assert.NotNull(BtcAttestStore.BuiltUnderOtherSettings(Seats + 200));
            Globals.SeatPopulationHeight = Seats;
        }

        [Fact]
        public void TheSeatTables_AreWipedSnapshottedAndRolledBackWithTheOtherChainTables()
        {
            Assert.Contains(ValidatorSeats.Collection, BtcAttestStore.AllCollections);
            Assert.Contains(ValidatorSeats.SetsCollection, BtcAttestStore.AllCollections);
        }

        /// <summary>
        /// A seat belongs to the bond it was taken with. From the seats' height a seat's exit is a paced request and a
        /// heartbeat in the wait is refused, but a bond can still be replaced between two change points (on the real clock a
        /// full exit, its 1,200-block wait and a new registration fit inside one 7,200-block term). Here the new span is
        /// written directly: seen at the next change point with another funded start, the address is out, and queues again
        /// once the new bond is aged.
        /// </summary>
        [Fact]
        public async Task ASeatWhoseBondRestartsBetweenChangePoints_IsOut_AndQueuesAgainWhenTheNewBondIsAged()
        {
            var priorPathAudit = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = 1;
            try
            {
                await BondEveryone();
                long h = 560;
                foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
                await Apply(Seats);
                Assert.Contains(_old[0].Address, Members(Seats));

                // A new bond span for _old[0], as a full exit, wait and new registration would leave it, seen funded at 700.
                var bonds = Data.DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var bond = ValidatorBond.Row(_old[0].Address)!;
                bond.FundedSinceHeight = 0;
                bonds.Update(bond);
                await Apply(700);   // the bond is seen funded here (a new span), before the seats' step
                Assert.Equal(700, ValidatorBond.Row(_old[0].Address)!.FundedSinceHeight);
                Assert.DoesNotContain(_old[0].Address, Members(700));
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(_old[0].Address)!.State);

                // Aged at 1,000 for a seat: queued then, with a fresh sign of life, and entering at the pace.
                await Apply(950, LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                await Apply(1_000);
                Assert.Contains(_old[0].Address, Members(1_000));
                Assert.Equal(1_000, ValidatorSeats.Row(_old[0].Address)!.AgedAtHeight);
            }
            finally
            {
                Globals.PathAuditRulesHeight = priorPathAudit;
            }
        }

        /// <summary>
        /// The first set is the anchor's seats alone. Aged bonds funded after the anchor queue at the start and enter from the
        /// next change point, at the pace; none sits in the first set.
        /// </summary>
        [Fact]
        public async Task TheFirstSet_TakesNobodyFromTheQueue()
        {
            Globals.SeatAnchorHeight = -1_000_000; // before every bond: nobody is seated at the start
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(3)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            Assert.Empty(Members(Seats));
            Assert.All(_old.Take(3), v => Assert.Equal(SeatState.Queued, ValidatorSeats.Row(v.Address)!.State));

            await Apply(700);
            Assert.Single(Members(700));      // one a change point at this size
        }

        /// <summary>
        /// A sign of life is a registration or heartbeat in the SeatSignOfLifeBlocks blocks before the change point: one a
        /// block older does not count, for the first seats as for the queue.
        /// </summary>
        [Fact]
        public async Task ASignOfLife_IsOneInTheWindowBeforeTheChangePoint_NotOneBlockOlder()
        {
            // BondEveryone without its own block 400: that block carries _old[1]'s heartbeat (one block per height).
            await Apply(BondRule);
            await Apply(BondRule + 1);
            await Apply(300, _late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
            Mine(_old[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, Seats - 200 - 1);
            await Apply(Seats - 200, LifecycleTx(_old[1], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            await Apply(Seats);
            Assert.DoesNotContain(_old[0].Address, Members(Seats));
            Assert.Contains(_old[1].Address, Members(Seats));
        }

        // ── Suspension and the ceremony stop ─────────────────────────────────────────────────────────────

        /// <summary>Eight seats from the start (heartbeats at 560-567), suspended after 300 blocks of silence, an exit 200 after that.</summary>
        private async Task EightSeats()
        {
            Globals.SeatSuspendBlocks = 300;
            Globals.SeatSuspendedExitBlocks = 200;
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            Assert.Equal(8, Members(Seats).Count);
            Assert.Equal(8, ValidatorSeats.SetAt(Seats)!.Reference);
        }

        private static Transaction[] Heartbeats(IEnumerable<V> who) => who.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray();

        [Fact]
        public async Task ASilentSeat_IsSuspended_NothingIsBurned_AndTheReferenceKeepsItSoCeremoniesStop()
        {
            await EightSeats();
            var silent = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900);
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(silent.Address)!.State);
            Assert.DoesNotContain(silent.Address, Members(900));
            Assert.Equal(7, Members(900).Count);
            Assert.Equal(8, ValidatorSeats.SetAt(900)!.Reference);          // a suspension does not lower it
            Assert.Equal(0, ValidatorBond.Row(silent.Address)!.ExitHeight); // nothing burned, nothing exited
            Assert.False(ValidatorSeats.CeremoniesStoppedAt(900));          // judged on the set before
            Assert.True(ValidatorSeats.CeremoniesStoppedAt(901));           // 7 is below 90% of 8
        }

        [Fact]
        public async Task ASuspendedSeat_ComesBackThroughTheQueue_OnASignOfLife()
        {
            await EightSeats();
            var silent = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900);
            await Apply(950, Heartbeats(new[] { silent }));
            await Apply(1_000);
            Assert.Contains(silent.Address, Members(1_000));
            Assert.Equal(8, ValidatorSeats.SetAt(1_000)!.Reference);
            Assert.False(ValidatorSeats.CeremoniesStoppedAt(1_001));
        }

        /// <summary>
        /// A heartbeat mined in the block that suspends the seat is a sign of life after the suspension: the suspension is
        /// judged at the block's start, before its transactions, so the seat comes back at the next change point.
        /// </summary>
        [Fact]
        public async Task AHeartbeatInTheSuspendingBlock_BringsTheSeatBack()
        {
            await EightSeats();
            var silent = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900, Heartbeats(new[] { silent }));
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(silent.Address)!.State);
            Assert.Equal(900, ValidatorSeats.Row(silent.Address)!.LastSignOfLifeHeight);
            await Apply(1_000);
            Assert.Contains(silent.Address, Members(1_000));
        }

        [Fact]
        public async Task ASuspendedSeat_SilentPastTheExitTime_IsAnExit_AndOnlyThenLowersTheReference()
        {
            await EightSeats();
            var silent = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900);
            await Apply(1_000);
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(silent.Address)!.State);
            Assert.Equal(8, ValidatorSeats.SetAt(1_000)!.Reference);
            await Apply(1_050, Heartbeats(_old.Take(7)));
            await Apply(1_100);
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(silent.Address)!.State);
            Assert.Equal(7, ValidatorSeats.SetAt(1_100)!.Reference);
            Assert.False(ValidatorSeats.CeremoniesStoppedAt(1_101));
        }

        [Fact]
        public async Task ASuspendedSeatWhoseBondExits_LeavesTheReference()
        {
            await EightSeats();
            var silent = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900);
            await Apply(950, LifecycleTx(silent, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            await Apply(1_000);
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(silent.Address)!.State);
            Assert.Equal(7, ValidatorSeats.SetAt(1_000)!.Reference);
        }

        /// <summary>
        /// A committee that leaves heartbeats out of blocks can suspend seats, but cannot shrink the reference by doing so:
        /// with more than a tenth of the seats suspended, ceremonies stop instead of going on among those left.
        /// </summary>
        [Fact]
        public async Task SeatsSuspendedTogether_StopCeremonies_RatherThanThinThem()
        {
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(5)));
            await Apply(900);
            Assert.Equal(5, Members(900).Count);
            Assert.Equal(8, ValidatorSeats.SetAt(900)!.Reference);
            Assert.True(ValidatorSeats.CeremoniesStoppedAt(901));
        }

        // ── Leaving ──────────────────────────────────────────────────────────────────────────────────────

        private static Task<(bool, string)> Verify(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);

        [Fact]
        public async Task ASeatsExit_IsARequestServedAtThePace_AndItsStakeUnlocksFromItsExitPoint()
        {
            Globals.SeatLeaveWindowBlocks = 100;                     // one change point: N / 100 a change point, at least one
            await EightSeats();
            var (first, second) = (_old[0], _old[1]);
            await Apply(640, LifecycleTx(second, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            await Apply(650, LifecycleTx(first, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            Assert.Equal(0, ValidatorBond.Row(second.Address)!.ExitHeight);   // still a full seat, still bonded
            Assert.True(ValidatorSeats.IsSeatAt(second.Address, 700));

            await Apply(700, Heartbeats(_old.Take(8)));
            Assert.DoesNotContain(second.Address, Members(700));              // asked first: served first
            Assert.Contains(first.Address, Members(700));                     // one a change point at this size
            Assert.Equal(700, ValidatorBond.Row(second.Address)!.ExitHeight);
            Assert.Equal(700 + ValidatorBond.ExitWaitBlocks, ValidatorBond.UnlockHeight(ValidatorBond.Row(second.Address)!));
            Assert.Equal(700, ValidatorSeats.Row(second.Address)!.ExitPointHeight);
            Assert.Equal(7, ValidatorSeats.SetAt(700)!.Reference);            // an exit by request lowers the reference

            await Apply(800);
            Assert.DoesNotContain(first.Address, Members(800));
            Assert.Equal(800, ValidatorBond.Row(first.Address)!.ExitHeight);
        }

        [Fact]
        public async Task AnExitRequest_CannotBeRepeatedOrWithdrawn()
        {
            await EightSeats();
            var v = _old[0];
            await Apply(650, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            var (again, why) = await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT), 651);
            Assert.False(again);
            Assert.Contains("cannot be repeated or withdrawn", why);

            // A heartbeat before the exit point is a seat's ordinary sign of life: it changes nothing.
            await Apply(660, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.Equal(650, ValidatorSeats.Row(v.Address)!.LeaveRequestedAtHeight);

            await Apply(700);
            Assert.Equal(700, ValidatorBond.Row(v.Address)!.ExitHeight);
            // In the wait a heartbeat or a registration is refused, and applied it would not undo the exit.
            var (hb, hbWhy) = await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), 750);
            Assert.False(hb);
            Assert.Contains("cannot be withdrawn", hbWhy);
            Assert.False((await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER), 750)).Item1);
            await Apply(750, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.Equal(700, ValidatorBond.Row(v.Address)!.ExitHeight);
        }

        [Fact]
        public async Task ASuspendedSeatsExit_IsServedAtTheNextChangePoint_Unpaced()
        {
            Globals.SeatLeaveWindowBlocks = 100;
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(5)));
            await Apply(900);                                         // _old[5.._7] suspended
            await Apply(950, _old.Skip(5).Take(3).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
            await Apply(1_000, Heartbeats(_old.Take(5)));
            Assert.All(_old.Skip(5).Take(3), v => Assert.Equal(1_000, ValidatorBond.Row(v.Address)!.ExitHeight));

            // Served at once, but the reference falls only at the pace (one a change point at this size): an exit after a
            // silence does not take the seats round the ceremony stop.
            Assert.Equal(7, ValidatorSeats.SetAt(1_000)!.Reference);
            Assert.True(ValidatorSeats.CeremoniesStoppedAt(1_001));
            await Apply(1_050, Heartbeats(_old.Take(5)));
            await Apply(1_100);
            Assert.Equal(6, ValidatorSeats.SetAt(1_100)!.Reference);
            Assert.True(ValidatorSeats.CeremoniesStoppedAt(1_101));
            await Apply(1_200);
            Assert.Equal(5, ValidatorSeats.SetAt(1_200)!.Reference);
            Assert.False(ValidatorSeats.CeremoniesStoppedAt(1_201));
        }

        /// <summary>
        /// Once the pace's joins are taken, a stale returning seat further back in the queue is still suspended again at that
        /// change point, not left queued until it reaches the head.
        /// </summary>
        [Fact]
        public async Task AStaleReturningSeatBehindTheJoins_IsSuspendedAgainAtOnce()
        {
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(4)));
            await Apply(900);                                         // _old[4.._7] suspended
            await Apply(950, Heartbeats(_old.Take(8)));
            await Apply(1_000);                                       // all four back in the queue; one enters
            await Apply(1_050, Heartbeats(_old.Take(4)));
            await Apply(1_100);                                       // a second enters
            var waiting = _old.Skip(4).Take(4).Select(v => ValidatorSeats.Row(v.Address)!).Where(r => r.State == SeatState.Queued)
                .OrderBy(r => r.AgedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal).ToList();
            Assert.Equal(2, waiting.Count);
            var (head, behind) = (_old.Single(v => v.Address == waiting[0].Address), waiting[1].Address);
            await Apply(1_150, Heartbeats(_old.Take(4).Append(head)));
            await Apply(1_200);                                       // the head enters; the one behind is 250 blocks stale
            Assert.Equal(SeatState.Seat, ValidatorSeats.Row(head.Address)!.State);
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(behind)!.State);
            Assert.Equal(1_200, ValidatorSeats.Row(behind)!.SuspendedAtHeight);
        }

        /// <summary>
        /// A seat that joins while exits still wait their turn in the reference raises it: the join is counted at once and
        /// only the pace's one exit leaves, so the ceremony stop holds as it would without the join.
        /// </summary>
        [Fact]
        public async Task AJoin_WhileExitsWaitTheirTurn_DoesNotLowerTheReference()
        {
            Globals.SeatLeaveWindowBlocks = 100;
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(5)));
            await Apply(900);                                         // _old[5.._7] suspended
            await Apply(950, _old.Skip(5).Take(3).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT))
                .Concat(Heartbeats(_old.Take(5))).Concat(_late.Take(1).Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT))).ToArray());
            await Apply(1_000);                                       // the exits served; the late validator queues and enters
            Assert.Contains(_late[0].Address, Members(1_000));
            Assert.Equal(6, Members(1_000).Count);
            Assert.Equal(8, ValidatorSeats.SetAt(1_000)!.Reference);   // 8 less one exit, plus the join
            Assert.True(ValidatorSeats.CeremoniesStoppedAt(1_001));
        }

        /// <summary>
        /// Seats that leave all at once by any path (here a long silence, the bond kept) leave the reference one a change point
        /// at this size, not together.
        /// </summary>
        [Fact]
        public async Task SeatsSilentPastTheExitTimeTogether_LeaveTheReferenceAtThePace()
        {
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(5)));
            await Apply(900);                                         // _old[5.._7] suspended
            await Apply(1_000, Heartbeats(_old.Take(5)));
            await Apply(1_050, Heartbeats(_old.Take(5)));
            await Apply(1_100);                                       // silent 200 past their suspension: out
            Assert.All(_old.Skip(5).Take(3), v => Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State));
            Assert.Equal(7, ValidatorSeats.SetAt(1_100)!.Reference);
            await Apply(1_200, Heartbeats(_old.Take(5)));
            Assert.Equal(6, ValidatorSeats.SetAt(1_200)!.Reference);
        }

        /// <summary>
        /// A queued validator enters only with a sign of life recent enough that the next change point would not suspend it:
        /// a stale one is passed over (and the next in the queue taken), and enters once it shows life again.
        /// </summary>
        [Fact]
        public async Task AStaleQueuedValidator_IsPassedOver_AndEntersOnASignOfLife()
        {
            await EightSeats();
            Globals.SeatSuspendBlocks = 250;                          // admitted with a sign of life at most 150 blocks old
            await Apply(640, _late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).Concat(Heartbeats(_old.Take(8))).ToArray());
            await Apply(700);
            var ordered = _late.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Contains(ordered[0], Members(700));
            await Apply(800);                                         // its sign of life is 160 blocks old
            Assert.DoesNotContain(ordered[1], Members(800));
            Assert.Equal(SeatState.Queued, ValidatorSeats.Row(ordered[1])!.State);
            Assert.Equal(9, ValidatorSeats.SetAt(800)!.Reference);    // a queued join is not in the reference
            await Apply(850, Heartbeats(_old.Take(8)).Concat(_late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT))).ToArray());
            await Apply(900);
            Assert.Contains(ordered[1], Members(900));
        }

        /// <summary>
        /// A returning seat that goes silent again while it waits in the queue is not admitted: it is suspended again from
        /// that change point, stays there (it does not go back to the queue on its old sign of life), and its silence counts
        /// to an exit from there.
        /// </summary>
        [Fact]
        public async Task AStaleReturningSeat_IsSuspendedAgain_NotAdmitted()
        {
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(5)));
            await Apply(900);                                         // _old[5.._7] suspended
            await Apply(950, Heartbeats(_old.Take(8)));
            await Apply(1_000);                                       // all three return to the queue; one enters
            await Apply(1_050, Heartbeats(_old.Take(5)));
            await Apply(1_100);                                       // the second enters (its sign of life is 150 old)
            var returning = _old.Skip(5).Take(3).Select(v => ValidatorSeats.Row(v.Address)!)
                .OrderBy(r => r.AgedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal).ToList();
            Assert.Equal(SeatState.Seat, returning[0].State);
            Assert.Equal(SeatState.Seat, returning[1].State);
            Assert.Equal(SeatState.Queued, returning[2].State);
            await Apply(1_150, Heartbeats(_old.Take(5)));
            await Apply(1_200);                                       // the third's sign of life is 250 old: not admitted
            var third = ValidatorSeats.Row(returning[2].Address)!;
            Assert.Equal(SeatState.Suspended, third.State);
            Assert.Equal(1_200, third.SuspendedAtHeight);
            Assert.Equal(8, ValidatorSeats.SetAt(1_200)!.Reference);  // still counted: a suspension does not lower it
            await Apply(1_250, Heartbeats(_old.Take(5)));
            await Apply(1_300);
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(returning[2].Address)!.State);
        }

        [Fact]
        public async Task ASeatThatDeclaresS3C_LeavesAtThePace_KeepsItsBond_AndComesBackPublicOnlyOnceAgedAgain()
        {
            await EightSeats();
            var v = _old[0];
            await Apply(650, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C: true));
            Assert.False(ValidatorSeats.Row(v.Address)!.IsS3C);       // a full public seat until its exit point
            Assert.True(ValidatorSeats.IsSeatAt(v.Address, 700));
            await Apply(700, Heartbeats(_old.Take(8).Skip(1)));
            Assert.DoesNotContain(v.Address, Members(700));
            Assert.True(ValidatorSeats.Row(v.Address)!.IsS3C);
            Assert.Equal(0, ValidatorBond.Row(v.Address)!.ExitHeight); // the bond stays: it goes on as an S3C validator

            // Public again at 750: its age starts again, so it is aged for a seat from 1,050 (age 300), not before.
            await Apply(750, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C: false));
            await Apply(800, Heartbeats(_old.Take(8)));
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State);
            await Apply(1_000, Heartbeats(_old.Take(8)));
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State);
            await Apply(1_100, Heartbeats(_old.Take(8)));
            Assert.Contains(v.Address, Members(1_100));
        }

        [Fact]
        public async Task AnExitFromAnAddressThatIsNotASeat_TakesEffectAtOnce()
        {
            await BondEveryone();
            await Apply(Seats);
            await Apply(650, LifecycleTx(_late[0], TransactionType.VBTC_V2_VALIDATOR_EXIT));
            Assert.Equal(650, ValidatorBond.Row(_late[0].Address)!.ExitHeight);
        }

        /// <summary>Two exits from one seat in one block: the first opens the request, the second changes nothing.</summary>
        [Fact]
        public async Task TwoExitsInOneBlock_OpenOneRequest_AndRecordNoExitOfTheirOwn()
        {
            Globals.SeatLeaveWindowBlocks = 100;
            await EightSeats();
            var v = _old[0];
            await Apply(650, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT), LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            Assert.Equal(0, ValidatorBond.Row(v.Address)!.ExitHeight);
            Assert.Equal(650, ValidatorSeats.Row(v.Address)!.LeaveRequestedAtHeight);
            await Apply(700, Heartbeats(_old.Take(8)));
            Assert.Equal(700, ValidatorBond.Row(v.Address)!.ExitHeight);
        }

        /// <summary>A suspended seat's exit request is served even at the change point where its long silence would end it.</summary>
        [Fact]
        public async Task ASuspendedSeatsRequest_IsServedEvenWhenItsSilenceRunsOutAtTheSameChangePoint()
        {
            await EightSeats();                                      // suspend after 300, an exit 200 after that
            var silent = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900);                                         // suspended at 900; its silence runs out at 1,100
            await Apply(1_050, Heartbeats(_old.Take(7)).Append(LifecycleTx(silent, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
            await Apply(1_000 + 100);
            Assert.Equal(1_100, ValidatorBond.Row(silent.Address)!.ExitHeight);   // the mined exit starts its wait
            Assert.Equal(1_100, ValidatorSeats.Row(silent.Address)!.ExitPointHeight);
        }

        /// <summary>A queued validator that declares S3C and public again between change points queues anew, aged from its return.</summary>
        [Fact]
        public async Task AQueuedValidatorThatTurnsS3CAndBack_QueuesAgain_AgedFromItsReturn()
        {
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            await Apply(650, _late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
            await Apply(700);                                         // both late validators queued; one enters
            var waiting = _late.Single(v => ValidatorSeats.Row(v.Address)!.State == SeatState.Queued);
            await Apply(720, LifecycleTx(waiting, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C: true));
            await Apply(740, LifecycleTx(waiting, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C: false));
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(waiting.Address)!.State);
            await Apply(800);
            Assert.DoesNotContain(waiting.Address, Members(800));    // public again at 740: aged for a seat from 1,040
            await Apply(1_000, LifecycleTx(waiting, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.DoesNotContain(waiting.Address, Members(1_000));
            await Apply(1_100);
            Assert.Contains(waiting.Address, Members(1_100));
        }

        [Fact]
        public void OnTheRealClock_AtMostAHundredthOfTheSeats_LeaveByRequestADay()
        {
            Globals.SeatChangePointBlocks = 7_200;
            Globals.SeatLeaveWindowBlocks = 7_200;
            for (var n = 3; n <= 600; n++) Assert.Equal(Math.Max(1, n / 100), ValidatorSeats.LeavesAt(n));
        }

        // ── The join pace, in integers, on the real clock ───────────────────────────────────────────────

        [Fact]
        public void OnTheRealClock_ATenthOfTheSeatsAtMost_JoinInAnyThirtyDays()
        {
            Globals.SeatChangePointBlocks = 7_200;
            Globals.SeatJoinWindowBlocks = 204_000;
            // 204,000 blocks hold 29 change points at most (28 and a third).
            Assert.Equal(29, ValidatorSeats.ChangePointsPerJoinWindow);
            for (var n = 3; n <= 600; n++)
            {
                var each = ValidatorSeats.JoinsAt(n);
                Assert.Equal(Math.Max(1, n / 290), each);
                // A full window at this size admits a tenth of N or less; below 290 seats the floor of one a change point
                // is what admits, and that is all that is claimed for a set that small.
                if (n >= 290) Assert.True(29 * each <= n / 10, $"N = {n}: {29 * each} joins in a window");
                else Assert.Equal(1, each);
            }
        }

        [Fact]
        public void TheChangePoints_AreTheStartAndEveryIntervalAfterIt()
        {
            Assert.False(ValidatorSeats.IsChangePoint(Seats - 1));
            Assert.True(ValidatorSeats.IsChangePoint(Seats));
            Assert.False(ValidatorSeats.IsChangePoint(Seats + 1));
            Assert.True(ValidatorSeats.IsChangePoint(Seats + 100));
            Assert.Equal(-1, ValidatorSeats.ChangePointAtOrBelow(Seats - 1));
            Assert.Equal(Seats, ValidatorSeats.ChangePointAtOrBelow(Seats + 99));
            Assert.Equal(Seats + 100, ValidatorSeats.ChangePointAtOrBelow(Seats + 100));
        }
    }
}
