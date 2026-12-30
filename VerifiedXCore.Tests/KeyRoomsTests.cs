using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SeatRolesHeight a public vault's key is due when its theft room or signing room, judged against the seats, is at
    /// or under the spare (trust model of 3 December 2026, section 5.3): holders that are not seats, and seats silent past
    /// the watch, count as gone. Keys off the 90/55 pair move to it one at a time, least room first. Driven through
    /// BtcVaultKeys.CheckHealth, the step block application runs every HealthCheckBlocks.
    ///
    /// Sixty seats: b = 19, f = 20. A change point every 100 blocks and a re-key budget of 200 give a spare of 3 (two leaves
    /// and a third of two joins, rounded up).
    /// </summary>
    [Collection("DbContextSequential")]
    public class KeyRoomsTests : IDisposable
    {
        private const long At = 1_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long, long, long, long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
            Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.PairMoveLastBlocks);
        private readonly List<string> _seats = Enumerable.Range(0, 60).Select(i => $"xSeat{i:D3}").ToList();

        public KeyRoomsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"keyrooms_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.SeatPopulationHeight = 0;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatRolesHeight = 100;
            Globals.SeatWatchBlocks = 500;
            Globals.RekeyBudgetBlocks = 200;
            Globals.PairMoveLastBlocks = 100_000;

            // Every seat is active in the registry (the healthy-holder rule then finds nothing), and has a recent sign of life.
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = 950, Hash = "h950",
                Transactions = _seats.Select((a, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = a, ToAddress = a, Hash = "r" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = a, IPAddress = "10.0.0.1", FrostPublicKey = "", IsS3C = false }),
                }).ToList(),
            });
            // A set at every change point the tests read from, as the chain stores one at each.
            for (var cp = 900; cp <= 1_500; cp += 100)
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = cp, Members = _seats.OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 60 });
            foreach (var a in _seats)
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = a, State = SeatState.Seat, LastSignOfLifeHeight = 950 });
        }

        public void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.PairMoveLastBlocks) = _prior;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Key(string uid, string script, List<string> holders, int threshold, bool isS3C = false)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData(uid, "xMinter", "bc1q" + script, isS3C: isS3C, snapshot: holders),
            });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = uid, DepositAddress = "bc1q" + script, Generation = 0, KeyUID = uid,
                Holders = holders, MinSigners = threshold, CreatedAtVfxHeight = 500,
            });
        }

        private static long DueSince(string script) => BtcAttestStore.ScriptRow(script)!.RekeyDueSinceVfxHeight;

        [Fact]
        public void TheSpareAndBounds_AreWhatThePlanComputes()
        {
            var rooms = BtcVaultKeys.SeatRooms.For(At, null)!;
            Assert.Equal(60, rooms.N);
            Assert.Equal(19, rooms.B);
            Assert.Equal(20, rooms.F);
            Assert.Equal(3, rooms.Spare);
        }

        [Fact]
        public void AKeyWithRoomAboveTheSpare_IsNotDue_AndOneHolderGone_MakesItDue()
        {
            var holders = _seats.Take(55).ToList();
            var t = FrostDkgAttestation.PairThreshold(55);            // 31: theft room 11, signing room 4
            Assert.Equal(31, t);
            Key("ok:1", "aa", holders, t);
            Key("gone:1", "bb", _seats.Take(54).Append("xNotASeat").ToList(), t); // one holder outside P: signing room 3
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(0, DueSince("aa"));
            Assert.Equal(At, DueSince("bb"));
        }

        [Fact]
        public void ASeatSilentPastTheWatch_CountsAsGone()
        {
            var holders = _seats.Take(55).ToList();
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                .Upsert(new ValidatorSeatRow { Address = holders[0], State = SeatState.Seat, LastSignOfLifeHeight = 100 }); // 900 blocks silent
            Key("silent:1", "cc", holders, FrostDkgAttestation.PairThreshold(55));
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(At, DueSince("cc"));
        }

        /// <summary>
        /// From KeyHoldersBySeatHeight the sets say whom the seats did not hear from: a seat blocks carried nothing of past the watch
        /// is gone only when it is one of them. A heartbeat in the block being judged does not change that block's answer; from
        /// the next block it is back.
        /// </summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void ASeatSilentPastTheWatch_IsGone_OnlyWhenTheSeatsDidNotHearFromItEither(bool setsSay, bool named)
        {
            var prior = Globals.SweepAndStepAgreeHeight;
            try
            {
                Globals.SweepAndStepAgreeHeight = 1;
                var holders = _seats.Take(55).ToList();
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = holders[0], State = SeatState.Seat, LastSignOfLifeHeight = 100 });
                var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
                foreach (var set in sets.FindAll().ToList())
                {
                    set.SilentMembers = !setsSay ? null : named ? new List<string> { holders[0] } : new List<string>();
                    sets.Update(set);
                }
                var gone = !setsSay || named;
                Key("silent:1", "cc", holders, FrostDkgAttestation.PairThreshold(55));
                BtcVaultKeys.CheckHealth(At);
                Assert.Equal(gone ? At : 0, DueSince("cc"));

                int Gone(long height) => BtcVaultKeys.SeatRooms.For(height, null, asBeforeBlock: true)!.Gone(holders);
                Assert.Equal(gone ? 1 : 0, Gone(At + 50));
                ValidatorSeats.NoteSignOfLife(holders[0], At + 50);
                Assert.Equal(gone ? 1 : 0, Gone(At + 50));
                Assert.Equal(0, Gone(At + 51));
            }
            finally { Globals.SweepAndStepAgreeHeight = prior; }
        }

        [Fact]
        public void KeysOffThePair_MoveToIt_OneAtATime_LeastRoomFirst()
        {
            Key("d:1", "dd", _seats.Take(55).ToList(), 29);           // 51% of 55: room 6
            Key("e:1", "ee", _seats.Take(58).ToList(), 30);           // 51% of 58: room 8
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(At, DueSince("dd"));
            Assert.Equal(0, DueSince("ee"));                           // waits while another key off the pair is due

            BtcVaultKeys.CheckHealth(At + 100);
            Assert.Equal(At, DueSince("dd"));                          // still due at the next check: picked, due until replaced
            Assert.Equal(0, DueSince("ee"));
            BtcVaultKeys.CheckHealth(At + 200);
            Assert.Equal(At, DueSince("dd"));
            Assert.Equal(0, DueSince("ee"));

            var d = BtcAttestStore.ScriptRow("dd")!;                    // d's re-key done: its key is retired
            d.RetiredAtVfxHeight = At + 250;
            BtcAttestStore.SaveScript(d);
            BtcVaultKeys.CheckHealth(At + 300);
            Assert.Equal(At + 300, DueSince("ee"));
        }

        /// <summary>
        /// From Globals.KeyClassRecordedHeight the count goes through a bounded number of keys a block. A count that takes them all in
        /// its first block moves keys off the pair one at a time, least room first, as below the height.
        /// </summary>
        [Fact]
        public void FromTheHeight_ACountOfEveryKeyInOneBlock_MovesKeysOffThePairAsBefore()
        {
            var prior = Globals.KeyClassRecordedHeight;
            try
            {
                Globals.KeyClassRecordedHeight = 1;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                Key("d:1", "dd", _seats.Take(55).ToList(), 29);
                Key("e:1", "ee", _seats.Take(58).ToList(), 30);
                BtcVaultKeys.CountHealthSlice(At);
                Assert.Equal((At, 0L), (DueSince("dd"), DueSince("ee")));
                BtcVaultKeys.CountHealthSlice(At + 100);
                BtcVaultKeys.CountHealthSlice(At + 200);
                Assert.Equal((At, 0L), (DueSince("dd"), DueSince("ee")));
                var d = BtcAttestStore.ScriptRow("dd")!;
                d.RetiredAtVfxHeight = At + 250;
                BtcAttestStore.SaveScript(d);
                BtcVaultKeys.CountHealthSlice(At + 300);
                Assert.Equal(At + 300, DueSince("ee"));
            }
            finally { Globals.KeyClassRecordedHeight = prior; }
        }

        /// <summary>
        /// From Globals.KeyClassRecordedHeight a key recorded before it (no class on its row) whose vault a count reads for its class, here
        /// for the pick of the key off the pair, keeps the class from that block: each such vault is read once, and no later count, nor
        /// the first after a start, reads it or runs its code again. What the keys are judged does not change.
        /// </summary>
        [Fact]
        public void FromTheHeight_AKeyRecordedBeforeIt_KeepsItsVaultsClass_ReadOnce_AndNotAgainAfterAStart()
        {
            var prior = Globals.KeyClassRecordedHeight;
            var priorHook = VBTCChainView.ShorteningForTests;
            var runs = 0;
            try
            {
                for (var i = 0; i < 6; i++)
                    Key($"v{i}:1", $"{(char)('a' + i)}{(char)('a' + i)}", _seats.Take(55).ToList(), 29, isS3C: i % 2 == 0); // all off the pair
                Assert.All(BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll(), k => Assert.Null(k.S3C));
                Globals.KeyClassRecordedHeight = 1;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                VBTCChainView.ShorteningForTests = () => System.Threading.Interlocked.Increment(ref runs);
                long Reads(long height, bool started = false)
                {
                    if (started)
                        foreach (var kept in new[] { typeof(VBTCChainView), typeof(VBTCService) }.SelectMany(t => t.GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                                     .Where(f => f.FieldType.Name.StartsWith("ConcurrentDictionary") || f.FieldType.Name.StartsWith("TwoGenerationCache")))
                            kept.FieldType.GetMethod("Clear")!.Invoke(kept.GetValue(null), null);
                    runs = 0;
                    var before = BtcVaultKeys.HealthVaultReadsForTests;
                    BtcVaultKeys.CountHealthSlice(height);
                    return BtcVaultKeys.HealthVaultReadsForTests - before;
                }
                Assert.Equal(6, Reads(At, started: true));
                Assert.Equal(6, runs);
                for (var i = 0; i < 6; i++)
                {
                    var row = BtcAttestStore.ScriptRow($"{(char)('a' + i)}{(char)('a' + i)}")!;
                    Assert.Equal(i % 2 == 0, row.S3C);
                }
                var dueAfterFirst = new[] { "aa", "bb", "cc", "dd", "ee", "ff" }.Select(DueSince).ToList();
                Assert.Equal(0, Reads(At + 100));
                Assert.Equal((0L, 0), (Reads(At + 200, started: true), runs));
                Assert.Equal(dueAfterFirst.Select(d => d > 0), new[] { "aa", "bb", "cc", "dd", "ee", "ff" }.Select(s => DueSince(s) > 0));
                Assert.All(new[] { "aa", "cc", "ee" }, s => Assert.Equal(0, DueSince(s)));   // S3C keys are never due by the rooms
            }
            finally
            {
                VBTCChainView.ShorteningForTests = priorHook;
                Globals.KeyClassRecordedHeight = prior;
            }
        }

        /// <summary>
        /// A count over several blocks picks the key off the pair the count before found, as its blocks left the keys: still one key
        /// off the pair due at a time (a key it made due holds the next pick back), the first such count picking none.
        /// </summary>
        [Fact]
        public void FromTheHeight_ACountOverSeveralBlocks_StillMovesOneKeyOffThePairAtATime()
        {
            var prior = (Globals.KeyClassRecordedHeight, BtcVaultKeys.HealthRowsPerBlockForTests);
            try
            {
                Globals.KeyClassRecordedHeight = 1;
                BtcVaultKeys.HealthRowsPerBlockForTests = 1;
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                Key("d:1", "dd", _seats.Take(55).ToList(), 29);           // room 6
                Key("e:1", "ee", _seats.Take(58).ToList(), 30);           // room 8
                Key("f:1", "ff", _seats.Take(59).ToList(), 30);           // room 9
                int DueOffThePair() => new[] { "aa", "dd", "ee", "ff" }.Count(s => BtcAttestStore.ScriptRow(s) is { RetiredAtVfxHeight: 0, RekeyDueSinceVfxHeight: > 0 });
                void CountFrom(long start)
                {
                    var h = start;
                    do
                    {
                        BtcVaultKeys.CountHealthSlice(h++);
                        Assert.InRange(DueOffThePair(), 0, 1);
                    }
                    while (BtcAttestStore.GetMeta()!.Health!.Since != 0);     // one key a block, to the last
                }
                CountFrom(At);
                Assert.Equal(0, DueOffThePair());                          // the first such count has no pick of its own
                Key("a:1", "aa", _seats.Take(56).ToList(), 30);           // room 6, as dd's, and first by script: the next least room
                CountFrom(At + 100);                                       // dd, the pick of the count before, in the block that counts it
                Assert.Equal((0L, At + 101, 0L, 0L), (DueSince("aa"), DueSince("dd"), DueSince("ee"), DueSince("ff")));
                CountFrom(At + 200);                                       // dd is due: nothing else is picked
                Assert.Equal((0L, 0L, 0L), (DueSince("aa"), DueSince("ee"), DueSince("ff")));

                var d = BtcAttestStore.ScriptRow("dd")!;                    // dd's re-key done
                d.RetiredAtVfxHeight = At + 250;
                BtcAttestStore.SaveScript(d);
                CountFrom(At + 300);                                       // the count at 200 found dd due: no pick yet
                Assert.Equal(0L, DueSince("aa"));
                CountFrom(At + 400);                                       // aa, least room of the rest, in the block that counts it
                Assert.Equal((At + 400, 0L, 0L), (DueSince("aa"), DueSince("ee"), DueSince("ff")));
            }
            finally { (Globals.KeyClassRecordedHeight, BtcVaultKeys.HealthRowsPerBlockForTests) = prior; }
        }

        /// <summary>
        /// From StaggerMoveOnHeight a picked key whose re-key has not come through within a full re-key budget no longer
        /// holds the others back: the pick moves on to the next key, and the first stays due. Inside the budget the move is
        /// still one at a time.
        /// </summary>
        [Fact]
        public void FromTheHeight_AStuckPick_NoLongerBlocksTheNextKey_AndStaysDue()
        {
            var prior = Globals.StaggerMoveOnHeight;
            try
            {
                Globals.StaggerMoveOnHeight = At;
                Key("d:1", "dd", _seats.Take(55).ToList(), 29);           // 51% of 55: room 6, picked first
                Key("e:1", "ee", _seats.Take(58).ToList(), 30);           // 51% of 58: room 8
                Key("f:1", "ff", _seats.Take(59).ToList(), 30);           // 51% of 59: room 9
                BtcVaultKeys.CheckHealth(At);
                Assert.Equal(At, DueSince("dd"));
                Assert.Equal(0, DueSince("ee"));

                BtcVaultKeys.CheckHealth(At + 100);                        // half the budget: still one at a time
                Assert.Equal(0, DueSince("ee"));

                BtcVaultKeys.CheckHealth(At + Globals.RekeyBudgetBlocks);  // dd's re-key is stuck a full budget
                Assert.Equal(At, DueSince("dd"));                          // still due
                Assert.Equal(At + Globals.RekeyBudgetBlocks, DueSince("ee"));
                Assert.Equal(0, DueSince("ff"));                           // ee is inside its budget: ff waits

                BtcVaultKeys.CheckHealth(At + 2 * Globals.RekeyBudgetBlocks);
                Assert.Equal(At + 2 * Globals.RekeyBudgetBlocks, DueSince("ff"));
                Assert.Equal(At, DueSince("dd"));
                Assert.Equal(At + Globals.RekeyBudgetBlocks, DueSince("ee"));
            }
            finally { Globals.StaggerMoveOnHeight = prior; }
        }

        /// <summary>Below StaggerMoveOnHeight a stuck pick holds the others back however long it is due, as before.</summary>
        [Fact]
        public void BelowTheHeight_AStuckPick_StillHoldsTheNextKeyBack()
        {
            Assert.Equal(long.MaxValue, Globals.StaggerMoveOnHeight);
            Key("d:1", "dd", _seats.Take(55).ToList(), 29);
            Key("e:1", "ee", _seats.Take(58).ToList(), 30);
            BtcVaultKeys.CheckHealth(At);
            BtcVaultKeys.CheckHealth(At + 2 * Globals.RekeyBudgetBlocks);   // two budgets (the seats still within their watch)
            Assert.Equal(At, DueSince("dd"));
            Assert.Equal(0, DueSince("ee"));
        }

        /// <summary>
        /// From UnsweptResponseHeight a due key that a holder who left still has a share of, 150,000 blocks after its exit, is
        /// re-keyed first, ahead of another due key the loop would take before it; below the height the usual order holds.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_TheReKeyOfAKeyHeldPastAnExit_GoesFirst(bool responds)
        {
            var prior = (Globals.UnsweptResponseHeight, BtcVaultKeyService.LeadRekey, BtcVaultKeyService.Eligible);
            try
            {
                Globals.UnsweptResponseHeight = responds ? 0 : long.MaxValue;
                Key("first:1", "aa", _seats.Take(55).ToList(), 31);          // taken first by script, all else equal
                Key("gone:1", "zz", _seats.Skip(5).Take(54).Append("xLeft").ToList(), 31);
                foreach (var script in new[] { "aa", "zz" })
                {
                    var row = BtcAttestStore.ScriptRow(script)!;
                    row.RekeyDueSinceVfxHeight = At;
                    BtcAttestStore.SaveScript(row);
                }
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = "xLeft", BondedAtHeight = 10, FundedSinceHeight = 20, ExitHeight = 500 });
                var led = new List<string>();
                BtcVaultKeyService.LeadRekey = (vault, key, me) => { led.Add(vault); return Task.FromResult((true, "stub")); };
                BtcVaultKeyService.Eligible = _ => new List<string> { _seats[0] };
                BtcVaultKeyService.ForgetAttempts();

                await BtcVaultKeyService.TickAsync(_seats[0], 500 + BtcVaultKeys.UnsweptResponseBlocks);
                Assert.Equal(new[] { responds ? "gone:1" : "first:1" }, led);
            }
            finally
            {
                (Globals.UnsweptResponseHeight, BtcVaultKeyService.LeadRekey, BtcVaultKeyService.Eligible) = prior;
                BtcVaultKeyService.ForgetAttempts();
            }
        }

        /// <summary>
        /// From MigrateFirstHeight a seat that asked to leave counts as gone in every current key it holds, and each such key
        /// is due though it has room to spare: it is replaced without the seat. A key it does not hold is left. Below the
        /// height the same keys are not due.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void FromTheHeight_EveryKeyALeavingSeatHolds_FallsDue(bool migrateFirst)
        {
            var prior = Globals.MigrateFirstHeight;
            try
            {
                Globals.MigrateFirstHeight = migrateFirst ? At - 100 : long.MaxValue;
                var leaving = _seats[0];
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = leaving, State = SeatState.Seat, LastSignOfLifeHeight = 950, LeaveRequestedAtHeight = 960 });
                var t = FrostDkgAttestation.PairThreshold(55);            // room 4, above the spare of 3
                Key("held:1", "aa", _seats.Take(55).ToList(), t);
                Key("free:1", "bb", _seats.Skip(1).Take(55).ToList(), t);
                BtcVaultKeys.CheckHealth(At);
                Assert.Equal(migrateFirst ? At : 0, DueSince("aa"));
                Assert.Equal(0, DueSince("bb"));
                Assert.Equal(migrateFirst ? 54 : 55, BtcAttestStore.ScriptRow("aa")!.HealthyHolders);
            }
            finally { Globals.MigrateFirstHeight = prior; }
        }

        /// <summary>
        /// With the key floor and the pair in force, keys below the floor (51% keys, under the pair's 55%) still move one at a
        /// time: the floor no longer makes them all due at once once the rooms judge the keys.
        /// </summary>
        [Fact]
        public void WithTheFloorAndThePairInForce_KeysBelowTheFloor_StillMoveOneAtATime()
        {
            var prior = (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight);
            Globals.BridgeVaultKeyFloorHeight = 1;
            Globals.VaultKeyPairHeight = 1;
            try
            {
                Key("d:1", "dd", _seats.Take(55).ToList(), 29);       // below the floor (31): room 6, over the spare
                Key("e:1", "ee", _seats.Take(58).ToList(), 30);       // below the floor (32): room 8
                Assert.True(BtcVaultKeys.BelowFloor(BtcAttestStore.ScriptRow("dd")!, 55, 29, At));
                BtcVaultKeys.CheckHealth(At);
                Assert.Equal(At, DueSince("dd"));
                Assert.Equal(0, DueSince("ee"));
                BtcVaultKeys.CheckHealth(At + 100);
                Assert.Equal(At, DueSince("dd"));
                Assert.Equal(0, DueSince("ee"));

                // Below the roles height the floor rule decides as before: every key below it is due.
                Globals.SeatRolesHeight = At + 1_000;
                Key("f:1", "f1", _seats.Take(58).ToList(), 30);
                BtcVaultKeys.CheckHealth(At + 200);
                Assert.True(DueSince("ee") > 0);
                Assert.True(DueSince("f1") > 0);
            }
            finally { (Globals.BridgeVaultKeyFloorHeight, Globals.VaultKeyPairHeight) = prior; }
        }

        [Fact]
        public void KeysStillOffThePairAtTheLastDate_AreAllDue()
        {
            Globals.PairMoveLastBlocks = 500;
            Key("d:1", "dd", _seats.Take(55).ToList(), 29);
            Key("e:1", "ee", _seats.Take(58).ToList(), 30);
            BtcVaultKeys.CheckHealth(Globals.SeatRolesHeight + 500);
            Assert.True(DueSince("dd") > 0);
            Assert.True(DueSince("ee") > 0);
        }

        [Fact]
        public void AnS3CVaultsKey_IsNotJudgedByTheRooms()
        {
            Key("s3c:1", "ff", _seats.Take(54).Append("xOwnersValidator").ToList(), 29, isS3C: true);
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(0, DueSince("ff"));
        }

        [Fact]
        public void BelowFiftyTwoSeats_NoRoomIsClaimed_AndTheHealthyHolderRuleAloneDecides()
        {
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = 900, Members = _seats.Take(51).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 51 });
            Assert.Null(BtcVaultKeys.SeatRooms.For(At, null));
            Key("small:1", "gg", _seats.Take(50).ToList(), FrostDkgAttestation.PairThreshold(50));
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(0, DueSince("gg"));
        }

        /// <summary>
        /// A key the 80% step makes, 53 of the 60 seats signing with 30, has a room of 3, the spare: it is due as it is made.
        /// So a stepped re-key holds only when it leaves the vault better off (BtcVaultKeys.SteppedKeyImproves): its key is not
        /// due as made, or has at least a spare more room than the key it replaces.
        /// </summary>
        [Fact]
        public void AKeyFromTheStep_IsDueAsItIsMade_SoTheStepHoldsOnlyWhenItGainsASpareOfRoom()
        {
            var prior = Globals.VaultKeyPairHeight;
            try
            {
                Globals.VaultKeyPairHeight = 1;
                Key("step:1", "ss", _seats.Take(53).ToList(), FrostDkgAttestation.PairThreshold(53));
                BtcVaultKeys.CheckHealth(At);
                Assert.Equal(At, DueSince("ss"));

                VaultDepositScriptRow Replaced(string script, int gone)
                {
                    Key("old:" + script, script, _seats.Take(55 - gone).Concat(Enumerable.Range(0, gone).Select(i => $"xGone{i}")).ToList(), 31);
                    return BtcAttestStore.ScriptRow(script)!;
                }
                var stepped = _seats.Take(53).ToList();
                Assert.False(BtcVaultKeys.SteppedKeyImproves(Replaced("r2", 2), stepped, At));   // room 2 -> 3
                Assert.False(BtcVaultKeys.SteppedKeyImproves(Replaced("r0", 0), stepped, At));   // room 4 -> 3
                Assert.True(BtcVaultKeys.SteppedKeyImproves(Replaced("r5", 5), stepped, At));    // room -1 -> 3: a spare gained
                Assert.True(BtcVaultKeys.SteppedKeyImproves(Replaced("r2b", 2), _seats.Take(55), At)); // room 4: not due as made
            }
            finally { Globals.VaultKeyPairHeight = prior; }
        }

        /// <summary>
        /// A seat's sign of life as the block found it is kept on its row from SweepAndStepAgreeHeight. Below it the row is
        /// stored as before, with no new field, so the checkpoint commitment over seat rows reads alike on older binaries.
        /// </summary>
        [Fact]
        public void ASeatsEarlierSignOfLife_IsKeptFromTheHeight_AndBelowItTheRowIsStoredAsBefore()
        {
            var prior = Globals.SweepAndStepAgreeHeight;
            try
            {
                var seat = _seats[0];
                Globals.SweepAndStepAgreeHeight = long.MaxValue;
                ValidatorSeats.NoteSignOfLife(seat, 960);
                var raw = DbContext.DB_BtcAttest.GetCollection(ValidatorSeats.Collection).FindById(seat);
                Assert.False(raw.ContainsKey(nameof(ValidatorSeatRow.PriorSignOfLifeHeight)));
                Assert.Equal(960, ValidatorSeats.SignOfLifeBefore(ValidatorSeats.Row(seat)!, 961));

                Globals.SweepAndStepAgreeHeight = 970;
                ValidatorSeats.NoteSignOfLife(seat, 970);
                var row = ValidatorSeats.Row(seat)!;
                Assert.Equal(970, row.LastSignOfLifeHeight);
                Assert.Equal(960, row.PriorSignOfLifeHeight);
                Assert.Equal(960, ValidatorSeats.SignOfLifeBefore(row, 970));      // the block that raised it reads the earlier one
                Assert.Equal(970, ValidatorSeats.SignOfLifeBefore(row, 971));
                ValidatorSeats.NoteSignOfLife(seat, 970);                           // a second sign in the same block keeps it
                Assert.Equal(960, ValidatorSeats.Row(seat)!.PriorSignOfLifeHeight);
            }
            finally { Globals.SweepAndStepAgreeHeight = prior; }
        }

        /// <summary>
        /// For every P from the rooms floor to the most seats, a key made by the 80% step alone (every seat that may refuse
        /// stayed out) has a room of at least 1 at the pair's threshold (the rooms rule is the 90/55 pair's: a 67% key off the
        /// pair is due as it is made, and moves to the pair). So from
        /// CeremonyLivenessHeight, where any gain is enough, the step is allowed by the time the key it replaces is down to
        /// room 0: those who stay out cannot hold it until the old key is below nothing.
        /// </summary>
        [Fact]
        public void AKeyMadeAtTheStep_HasRoom_ForEverySeatCount()
        {
            for (var n = BtcVaultKeys.SeatRooms.RoomsFloorSeats; n <= FrostDkgAttestation.MaxParticipants; n++)
            {
                var seats = Enumerable.Range(0, n).Select(i => $"xP{i:D3}").ToList();
                var rooms = BtcVaultKeys.SeatRooms.OfSeats(seats);
                var holders = seats.Take(FrostDkgAttestation.SteppedRekeyParticipants(n)).ToList();
                Assert.True(rooms.Room(holders, FrostDkgAttestation.PairThreshold(holders.Count)) >= 1, $"{n} seats");
            }
        }

        /// <summary>
        /// Every seat that was suspended comes back at one change point (Globals.SeatReturnsUnpacedHeight). A key made while they
        /// were away, with as few seats in P as ceremonies are allowed and as few holders as they take, keeps room for theft and
        /// for signing at every size.
        /// </summary>
        [Fact]
        public void AKeyMadeWhileSeatsWereAway_KeepsRoom_WhenAllOfThemComeBackAtOnce()
        {
            for (var n = BtcVaultKeys.SeatRooms.RoomsFloorSeats; n <= FrostDkgAttestation.MaxParticipants; n++)
            {
                var seats = Enumerable.Range(0, n).Select(i => $"xP{i:D3}").ToList();
                var inP = (n * 9 + 9) / 10;                               // fewer, and ceremonies are stopped
                var holders = seats.Take(FrostDkgAttestation.PairParticipants(inP)).ToList();
                Assert.True(BtcVaultKeys.SeatRooms.OfSeats(seats).Room(holders, FrostDkgAttestation.PairThreshold(holders.Count)) >= 1, $"{n} seats");
            }
        }
    }
}
