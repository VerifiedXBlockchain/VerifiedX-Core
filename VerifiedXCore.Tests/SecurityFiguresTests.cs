using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The security figures route (trust model of 3 December 2026, section 7): the bonded stake, the Bitcoin locked for
    /// vBTC.b, and every public vault address with its Bitcoin, threshold and holders, read from chain state. Driven through
    /// the controller.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SecurityFiguresTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorBond = Globals.ValidatorBondHeight;

        public SecurityFiguresTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"secfig_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorBondHeight = 100;
            Globals.LastBlock = new Block { Height = 2_000 };
        }

        public void Dispose()
        {
            Globals.ValidatorBondHeight = _priorBond;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Bond(string address, long exitHeight = 0, bool released = false) =>
            BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Insert(new ValidatorBondRow
            {
                Address = address, BondedAtHeight = 150, FundedSinceHeight = 200, ExitHeight = exitHeight, Released = released,
            });

        private static void Key(string uid, string script, int generation, bool retired, int holders, int threshold) =>
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = uid, DepositAddress = "bc1q" + script, Generation = generation,
                Holders = Enumerable.Range(0, holders).Select(i => $"xHolder{i:D3}").ToList(), MinSigners = threshold,
                RetiredAtVfxHeight = retired ? 900 : 0,
            });

        private static void Coin(string outpoint, string script, long sats, VaultCoinStatus status) =>
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Insert(new VaultCoinRow
            {
                Outpoint = outpoint, SmartContractUID = "v1", ValueSats = sats, Status = status, ScriptHex = script, CreatedInHeight = 1,
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BondReads_EndBeforeLookingUpWhoStillHoldsAKey(bool figures)
        {
            StoreRoom store = null!;
            using var counts = CountedAttestStore.Install((engine, mapper) =>
            {
                var writes = new StoreRoom.CollectionRevision(BtcAttestStore.Scripts);
                store = new StoreRoom(engine, writes);
                var db = new LiteDB.LiteDatabase(store, mapper);
                BtcVaultKeys.KeyHolderIndex.Watch(db, writes);
                return db;
            });
            const long exit = 500;
            const long tip = exit + 50_000;
            var previousGate = Globals.KeyShareHoldHeight;
            var previousOpen = StoreRoom.OpenForTests;
            try
            {
                Globals.KeyShareHoldHeight = 1;
                Globals.LastBlock = new Block { Height = tip };
                Bond("xHolder000", exit);
                Bond("xNoKey", exit - 1);
                Bond("xActive");
                Key("v1", "aa", 0, retired: false, holders: 2, threshold: 2);

                var roomsAtKeyRead = new List<int>();
                StoreRoom.OpenForTests = name =>
                {
                    if (name == BtcAttestStore.Scripts) roomsAtKeyRead.Add(store.NowForTests.Rooms);
                };
                using (StoreRoom.ForARequest("bond reads"))
                {
                    if (figures)
                    {
                        var result = VerifiedXCore.Bitcoin.Services.SecurityFigures.Compute();
                        Assert.Equal(2, result.Bonds);
                        Assert.Equal(2 * ValidatorService.ValidatorRequiredAmount(), result.BondedVfx);
                    }
                    else Assert.Equal(50_001, ValidatorBond.LongestWaitAt(tip));
                }
                Assert.NotEmpty(roomsAtKeyRead);
                Assert.All(roomsAtKeyRead, rooms => Assert.Equal(1, rooms));
            }
            finally
            {
                StoreRoom.OpenForTests = previousOpen;
                Globals.KeyShareHoldHeight = previousGate;
            }
        }

        [Fact]
        public async Task TheRoute_ShowsTheBondedStake_TheLockedBitcoin_AndEveryPublicVaultAddress()
        {
            Bond("xA"); Bond("xB"); Bond("xC", exitHeight: 950);            // in its exit wait (to 2,150): still bonded
            Bond("xD", exitHeight: 10);                                      // unlocked at 1,210
            Bond("xE", released: true);                                      // held nothing
            BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Insert(new ValidatorBondRow { Address = "#seeded", BondedAtHeight = 100 });

            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "l1", AmountSats = 300_000, UnlockedAmountSats = 100_000 });
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "l2", AmountSats = 50_000, IsUnlocked = true });

            Key("v1", "aa", 0, retired: true, holders: 90, threshold: 50);
            Key("v1", "bb", 1, retired: false, holders: 146, threshold: 81);
            Coin("t1:0", "aa", 40_000, VaultCoinStatus.Unspent);             // left at the retired address
            Coin("t2:0", "bb", 500_000, VaultCoinStatus.Unspent);
            Coin("t3:0", "bb", 20_000, VaultCoinStatus.Pinned);              // pinned: still in the vault
            Coin("t4:0", "bb", 70_000, VaultCoinStatus.Spent);               // gone

            var json = JObject.Parse(await new VBTCController().GetSecurityFigures());
            Assert.True(json["Success"]!.Value<bool>(), json.ToString());
            var f = json["Figures"]!;
            Assert.Equal(2_000, f["AsOfHeight"]!.Value<long>());
            Assert.Equal(3, f["Bonds"]!.Value<int>());
            Assert.Equal(15_000M, f["BondedVfx"]!.Value<decimal>());
            Assert.Equal(200_000, f["BridgeLockedSats"]!.Value<long>());
            Assert.Equal(560_000, f["PublicVaultSats"]!.Value<long>());
            Assert.Equal(40_000, f["RetiredAddressSats"]!.Value<long>());

            var addresses = f["PublicVaultAddresses"]!.ToObject<List<JObject>>()!;
            Assert.Equal(2, addresses.Count);
            var current = addresses.Single(a => a["Generation"]!.Value<int>() == 1);
            Assert.Equal(146, current["Holders"]!.Value<int>());
            Assert.Equal(81, current["Threshold"]!.Value<int>());
            Assert.Equal(520_000, current["BitcoinSats"]!.Value<long>());
            Assert.True(addresses.Single(a => a["Generation"]!.Value<int>() == 0)["Retired"]!.Value<bool>());
        }

        /// <summary>A coin with no script recorded is at its vault's first script (BtcAttestStore.ScriptRowOfCoin), and counts there.</summary>
        [Fact]
        public async Task ACoinWithNoScriptRecorded_CountsAtItsVaultsFirstAddress()
        {
            Key("v1", "aa", 0, retired: true, holders: 90, threshold: 50);
            Key("v1", "bb", 1, retired: false, holders: 146, threshold: 81);
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Insert(new VaultCoinRow
            {
                Outpoint = "old:0", SmartContractUID = "v1", ValueSats = 12_345, Status = VaultCoinStatus.Unspent, ScriptHex = null, CreatedInHeight = 1,
            });
            var expected = BtcAttestStore.ScriptRowOfCoin(new VaultCoinRow { SmartContractUID = "v1" })!.ScriptHex;
            var f = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;
            Assert.Equal(12_345, f["PublicVaultSats"]!.Value<long>());
            var at = f["PublicVaultAddresses"]!.ToObject<List<JObject>>()!.Single(a => a["BitcoinSats"]!.Value<long>() > 0);
            Assert.Equal("bc1q" + expected, at["DepositAddress"]!.Value<string>());
        }

        /// <summary>While a block is validated and applied the figures are not read: they would mix two states.</summary>
        [Fact]
        public async Task WhileABlockIsApplied_TheFiguresWait_AndAnswerBusyPastTheirWait()
        {
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                Assert.Null(await VerifiedXCore.Bitcoin.Services.SecurityFigures.ComputeAsync(TimeSpan.FromMilliseconds(50)));
            }
            finally
            {
                BlockValidatorService.ValidateBlockSemaphore.Release();
            }
            Assert.NotNull(await VerifiedXCore.Bitcoin.Services.SecurityFigures.ComputeAsync(TimeSpan.FromMilliseconds(50)));
        }

        /// <summary>
        /// The figures are read once a tip, without the block lock, and served from that read: while the next block is
        /// validated and applied the route still answers, with the tip's figures. They are the figures a direct computation
        /// gives at that height.
        /// </summary>
        [Fact]
        public async Task TheRouteAnswersWhileABlockIsApplied_WithTheFiguresOfItsTip()
        {
            Bond("xA"); Bond("xB");
            Key("v1", "bb", 1, retired: false, holders: 5, threshold: 3);
            Coin("t1:0", "bb", 77_000, VaultCoinStatus.Unspent);
            Globals.LastBlock = new Block { Height = 2_000, Hash = $"fig-{Guid.NewGuid():N}" };
            var reads = 0;
            VerifiedXCore.Bitcoin.Services.SecurityFigures.AfterOperatorsReadForTests = () => reads++;
            try
            {
                var first = JObject.Parse(await new VBTCController().GetSecurityFigures());
                Assert.True(first["Success"]!.Value<bool>(), first.ToString());
                var direct = JObject.FromObject(VerifiedXCore.Bitcoin.Services.SecurityFigures.Compute());
                var served = (JObject)first["Figures"]!.DeepClone();
                served.Remove("Operators"); direct.Remove("Operators");
                Assert.True(JToken.DeepEquals(direct, served), $"route {served} direct {direct}");

                // The next block is in hand as block application has it: made the tip, then its state applied under the lock.
                var tipBefore = Globals.LastBlock;
                await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
                try
                {
                    Globals.LastBlock = new Block { Height = 2_001, Hash = $"fig-{Guid.NewGuid():N}", PrevHash = tipBefore.Hash };
                    Coin("t2:0", "bb", 3_000, VaultCoinStatus.Unspent);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var during = JObject.Parse(await new VBTCController().GetSecurityFigures());
                    Assert.True(during["Success"]!.Value<bool>(), during.ToString());
                    Assert.True(watch.ElapsedMilliseconds < 2_000, $"{watch.ElapsedMilliseconds} ms");
                    Assert.True(JToken.DeepEquals(first["Figures"], during["Figures"]));   // the tip before it, as its state is
                    Assert.Equal(2_000, during["Figures"]!["AsOfHeight"]!.Value<long>());
                }
                finally
                {
                    BlockValidatorService.ValidateBlockSemaphore.Release();
                }
                Assert.Equal(1, reads);                                            // one read for the tip

                var next = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;   // the block landed
                Assert.Equal(2, reads);
                Assert.Equal(2_001, next["AsOfHeight"]!.Value<long>());
                Assert.Equal(80_000, next["PublicVaultSats"]!.Value<long>());
            }
            finally
            {
                VerifiedXCore.Bitcoin.Services.SecurityFigures.AfterOperatorsReadForTests = null;
            }
        }

        /// <summary>
        /// From SeatPopulationHeight the route also shows the seats: N, the reference and the ceremony stop, each seat's age,
        /// the join and leave queues in their order, suspended seats, the bonded stake outside P, how many of each key's holders
        /// are seats, and from SeatRolesHeight the vBTC.b ceiling and any excess over it.
        /// </summary>
        [Fact]
        public async Task FromTheSeatHeights_TheRouteShowsTheSeatsTheirQueuesAndTheCeiling()
        {
            var prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);
            try
            {
                Globals.SeatPopulationHeight = 100;
                Globals.SeatRolesHeight = 100;
                Globals.SeatChangePointBlocks = 100;
                foreach (var a in new[] { "xA", "xB", "xC", "xQ1", "xQ2", "xL", "xS" }) Bond(a);
                BtcAttestStore.Db.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = 2_000, Members = new List<string> { "xA", "xB", "xC", "xL" }, Reference = 5 });
                var seats = BtcAttestStore.Db.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
                foreach (var a in new[] { "xA", "xB", "xC" }) seats.Upsert(new ValidatorSeatRow { Address = a, State = SeatState.Seat, AgedAtHeight = 500 });
                seats.Upsert(new ValidatorSeatRow { Address = "xL", State = SeatState.Seat, AgedAtHeight = 500, LeaveRequestedAtHeight = 1_950 });
                seats.Upsert(new ValidatorSeatRow { Address = "xQ2", State = SeatState.Queued, AgedAtHeight = 1_900 });
                seats.Upsert(new ValidatorSeatRow { Address = "xQ1", State = SeatState.Queued, AgedAtHeight = 1_800 });
                seats.Upsert(new ValidatorSeatRow { Address = "xS", State = SeatState.Suspended, AgedAtHeight = 500, LeaveRequestedAtHeight = 1_990 });
                Key("v1", "bb", 1, retired: false, holders: 3, threshold: 2);   // holders xHolder000..002: none are seats
                VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "big", AmountSats = 500_000_000 });

                var f = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;
                var p = f["Seats"]!;
                Assert.Equal(2_000, p["ChangePointHeight"]!.Value<long>());
                Assert.Equal(4, p["N"]!.Value<int>());
                Assert.Equal(5, p["Reference"]!.Value<int>());
                Assert.True(p["CeremoniesStopped"]!.Value<bool>());         // 4 x 10 = 40 is below 9 x 5 = 45
                Assert.Equal(15_000M, p["BondedVfxOutsideP"]!.Value<decimal>()); // xQ1, xQ2, xS
                Assert.Equal(new[] { "xQ1", "xQ2" }, p["JoinQueue"]!.Select(e => e["Address"]!.Value<string>()));
                Assert.Equal(1, p["JoinQueue"]![0]!["Place"]!.Value<int>());
                // The suspended seat asked later but leaves first, at the next change point and outside the pace: no number.
                Assert.Equal(new[] { "xS", "xL" }, p["LeaveQueue"]!.Select(e => e["Address"]!.Value<string>()));
                Assert.True(p["LeaveQueue"]![0]!["LeavesAtNextChangePoint"]!.Value<bool>());
                Assert.Equal(JTokenType.Null, p["LeaveQueue"]![0]!["Place"]!.Type);
                Assert.Equal(1, p["LeaveQueue"]![1]!["Place"]!.Value<int>());
                Assert.Equal(500, p["Seats"]![0]!["AgedAtHeight"]!.Value<long>());
                Assert.Equal("xS", p["Suspended"]![0]!["Address"]!.Value<string>());
                Assert.Equal(2_001 - 200, p["Seats"]![0]!["AgeBlocks"]!.Value<long>());
                Assert.Equal(0, f["PublicVaultAddresses"]![0]!["HoldersInP"]!.Value<int>());
                Assert.Equal(400_000_000, f["BridgeCeilingSats"]!.Value<long>());
                Assert.Equal(100_000_000, f["BridgeExcessSats"]!.Value<long>());
            }
            finally
            {
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = prior;
            }
        }

        /// <summary>
        /// From UnsweptResponseHeight a key not yet swept that a holder who left still has a share of is named in the figures
        /// and the node's feed 150,000 blocks after that holder's exit, with the Bitcoin under it; from 204,000 it is marked
        /// published. A retired key that is swept is not named; nor is anything below the height.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AKeyADepartedHolderStillHasAShareOf_IsNamedAndThenPublished(bool responds)
        {
            var prior = Globals.UnsweptResponseHeight;
            try
            {
                Globals.UnsweptResponseHeight = responds ? 0 : long.MaxValue;
                Bond("xHolder000", exitHeight: 5_000);                          // left at 5,000
                Key("v1", "aa", 0, retired: true, holders: 5, threshold: 3);     // retired, swept
                Key("v1", "bb", 1, retired: false, holders: 5, threshold: 3);    // current
                // Saved as block application saves coins (BtcAttestStore.SaveCoin indexes an unspent coin by its vault).
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "t1:0", SmartContractUID = "v1", ValueSats = 77_000, Status = VaultCoinStatus.Unspent, ScriptHex = "bb", CreatedInHeight = 1 }, null);
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "t0:0", SmartContractUID = "v1", ValueSats = 9_000, Status = VaultCoinStatus.Spent, ScriptHex = "aa", CreatedInHeight = 1 }, null);

                Globals.LastBlock = new Block { Height = 5_000 + 150_000 - 2, Hash = $"fig-{Guid.NewGuid():N}" };
                var before = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;
                if (responds) Assert.Empty(before["KeysHeldPastExit"]!);
                else Assert.Equal(JTokenType.Null, before["KeysHeldPastExit"]!.Type);

                Globals.LastBlock = new Block { Height = 5_000 + 150_000, Hash = $"fig-{Guid.NewGuid():N}" };
                var at = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;
                var events = SeatNotices.Events(0, Globals.LastBlock.Height);
                if (!responds)
                {
                    Assert.Equal(JTokenType.Null, at["KeysHeldPastExit"]!.Type);
                    Assert.DoesNotContain(events, e => e.Kind == SeatNotices.KeyHeldPastExit);
                    return;
                }
                var key = Assert.Single(at["KeysHeldPastExit"]!);
                Assert.Equal("bb", key["ScriptHex"]!.Value<string>());
                Assert.Equal("xHolder000", key["Holder"]!.Value<string>());
                Assert.Equal(77_000, key["BitcoinSats"]!.Value<long>());
                Assert.False(key["Published"]!.Value<bool>());
                var told = Assert.Single(events, e => e.Kind == SeatNotices.KeyHeldPastExit);
                Assert.Equal((5_000 + 150_000L, "bc1qbb", 5_000L), (told.Height, told.Address, told.At));

                // The block is committed (the feed keeps the step it reached); then the key's coin is swept and the key
                // replaced: the notice stays on the feed for a reader who had not read it yet.
                Globals.LastBlock.Transactions = new List<Transaction>();
                BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                SeatNotices.AfterCommit(Globals.LastBlock.Height);
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "t1:0", SmartContractUID = "v1", ValueSats = 77_000, Status = VaultCoinStatus.Spent, ScriptHex = "bb", CreatedInHeight = 1 },
                    BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindById("t1:0"));
                var bb = BtcAttestStore.ScriptRow("bb")!;
                bb.RetiredAtVfxHeight = 155_001;
                BtcAttestStore.SaveScript(bb);
                Globals.LastBlock = new Block { Height = 5_000 + 150_010, Hash = $"fig-{Guid.NewGuid():N}" };
                Assert.Empty(JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!["KeysHeldPastExit"]!);
                Assert.Single(SeatNotices.Events(5_000 + 150_000 - 1, Globals.LastBlock.Height), e => e.Kind == SeatNotices.KeyHeldPastExit);
                // A fork replaced the block that reached it (and swept first): the kept notice is not given.
                var blocks = BlockchainData.GetBlocks();
                blocks.DeleteMany(b => b.Height == 5_000 + 150_000);
                blocks.InsertSafe(new Block { Height = 5_000 + 150_000, Hash = $"fork-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
                Assert.DoesNotContain(SeatNotices.Events(5_000 + 150_000 - 1, Globals.LastBlock.Height), e => e.Kind == SeatNotices.KeyHeldPastExit);
                bb.RetiredAtVfxHeight = 0;                                   // back to the unswept key for the publish step
                BtcAttestStore.SaveScript(bb);
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "t1:0", SmartContractUID = "v1", ValueSats = 77_000, Status = VaultCoinStatus.Unspent, ScriptHex = "bb", CreatedInHeight = 1 },
                    BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindById("t1:0"));

                Globals.LastBlock = new Block { Height = 5_000 + 204_000, Hash = $"fig-{Guid.NewGuid():N}" };
                var later = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;
                Assert.True(Assert.Single(later["KeysHeldPastExit"]!)["Published"]!.Value<bool>());
                Assert.Contains(SeatNotices.Events(0, Globals.LastBlock.Height), e => e.Kind == SeatNotices.KeyPublished && e.Height == 5_000 + 204_000);
            }
            finally { Globals.UnsweptResponseHeight = prior; }
        }

        [Fact]
        public async Task WithNothingOnChain_TheRouteAnswersWithZeros()
        {
            var json = JObject.Parse(await new VBTCController().GetSecurityFigures());
            Assert.True(json["Success"]!.Value<bool>(), json.ToString());
            Assert.Equal(0, json["Figures"]!["Bonds"]!.Value<int>());
            Assert.Empty(json["Figures"]!["PublicVaultAddresses"]!);
            Assert.Equal(JTokenType.Null, json["Figures"]!["Seats"]!.Type);  // before the seats are kept
        }
    }
}
