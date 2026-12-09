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
    public class ValidatorSeatsTests : IDisposable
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
        private readonly long _priorAge = Globals.SeatAgeBlocks;
        private readonly long _priorPoint = Globals.SeatChangePointBlocks;
        private readonly long _priorWindow = Globals.SeatJoinWindowBlocks;
        private readonly long _priorLife = Globals.SeatSignOfLifeBlocks;
        private readonly long _priorSuspend = Globals.SeatSuspendBlocks;
        private readonly long _priorSuspendedExit = Globals.SeatSuspendedExitBlocks;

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
            Globals.SeatAgeBlocks = _priorAge;
            Globals.SeatChangePointBlocks = _priorPoint;
            Globals.SeatJoinWindowBlocks = _priorWindow;
            Globals.SeatSignOfLifeBlocks = _priorLife;
            Globals.SeatSuspendBlocks = _priorSuspend;
            Globals.SeatSuspendedExitBlocks = _priorSuspendedExit;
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
        public async Task ASeatWhoseBondExits_OrThatDeclaresS3C_IsOutOfPAtTheNextChangePoint()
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
            // ... and out from the next.
            Assert.DoesNotContain(_old[0].Address, Members(700));
            Assert.DoesNotContain(_old[1].Address, Members(700));
            Assert.False(ValidatorSeats.IsSeatAt(_old[0].Address, 701));
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(_old[1].Address)!.State);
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
        /// A seat belongs to the bond it was taken with. A seat that exits and sends a heartbeat inside its exit wait has its
        /// bond resumed with the age started again (from the path-audit rules); seen funded again before the next change
        /// point, it is a new bond, not aged for a seat: it is out, and queues again once the new bond is aged.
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

                await Apply(650, LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_EXIT));
                await Apply(660, LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                await Apply(700);   // the bond is seen funded again here (a new span), before the seats' step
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
