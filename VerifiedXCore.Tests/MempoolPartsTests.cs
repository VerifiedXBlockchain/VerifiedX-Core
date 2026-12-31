using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Lane = VerifiedXCore.Utilities.MempoolSizeUtility.Lane;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Who makes room in a full pool (MempoolParts), from the rows alone: which part each kind of transaction waits in, that a part
    /// within its share always finds room, and that within a part the kind with the most waiting makes room first, and of it the sender with the most.
    /// </summary>
    public class MempoolPartsTests
    {
        private static readonly (long Places, long Bytes) Most = (Globals.MaxMempoolEntries, Globals.MaxMempoolSizeBytes);
        private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private int _made;

        private MempoolParts.Row Row(TransactionType type, string from, TransactionRating rating = TransactionRating.A, long bytes = 700, string? function = null, int? at = null, int places = 1)
        {
            var n = ++_made;
            var tx = new Transaction
            {
                Id = new LiteDB.ObjectId(n, 0, 0, 0), Hash = $"t{n}", FromAddress = from, ToAddress = "xTo", TransactionType = type, TransactionRating = rating,
                Data = function == null ? null : JsonConvert.SerializeObject(new { Function = function, Hash = $"p{n}" }),
            };
            return MempoolParts.RowOf(tx, bytes, Start.AddSeconds(at ?? n), places);
        }

        private static (long Places, long Bytes) Held(IEnumerable<MempoolParts.Row> rows) => (rows.Sum(x => x.Takes[0]), rows.Sum(x => x.Takes[1]));

        private static List<string>? Goes(List<MempoolParts.Row> pool, MempoolParts.Row asks, (long, long)? most = null) =>
            new MempoolParts(MempoolParts.ByArrival(pool)).MakeRoom(asks, Held(pool), most ?? Most)?.Select(x => x.Hash).ToList();

        /// <summary>The same from rows of its own: what a pool followed step by step noted on those it has is neither used nor put right.</summary>
        private static List<string>? GoesAnew(List<MempoolParts.Row> pool, MempoolParts.Row asks, (long, long)? most = null) =>
            Goes(pool.Select(x => new MempoolParts.Row { Tx = x.Tx, Part = x.Part, Kind = x.Kind, Rating = x.Rating, Sender = x.Sender, ArrivedAt = x.ArrivedAt, Takes = x.Takes }).ToList(), asks, most);

        private static List<MempoolParts.Row> Of(List<MempoolParts.Row> pool, IEnumerable<string> hashes)
        {
            var named = hashes.ToHashSet();
            return pool.Where(x => named.Contains(x.Tx.Hash)).ToList();
        }

        /// <summary>A new kind of transaction is given its part here, on purpose: this fails until it is.</summary>
        [Fact]
        public void EveryKindOfTransaction_WaitsInTheOnePartMeantForIt()
        {
            var priority = new[]
            {
                // What the chain runs on, and what a deadline ends.
                TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_EXIT,
                TransactionType.VBTC_V2_BTC_REPORT, TransactionType.VBTC_V2_BTC_REORG, TransactionType.VBTC_V2_BTC_STALLED_REPORT, TransactionType.VBTC_V2_VAULT_REKEY,
                TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.VBTC_V2_BURN_ATTESTATION, TransactionType.FINALITY_VOTES, TransactionType.VALIDATOR_EVIDENCE,
                TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL,
                // A withdrawal and an exit to Bitcoin, from the request to the end.
                TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE, TransactionType.VBTC_V2_COIN_PIN,
                TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_WITHDRAWAL_VOTE,
                TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE,
                TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND,
            };
            var rest = new[]
            {
                TransactionType.NODE, TransactionType.NFT_MINT, TransactionType.NFT_TX, TransactionType.NFT_BURN, TransactionType.NFT_SALE, TransactionType.ADNR,
                TransactionType.DSTR, TransactionType.VOTE_TOPIC, TransactionType.VOTE, TransactionType.RESERVE, TransactionType.SC_MINT, TransactionType.SC_TX,
                TransactionType.SC_BURN, TransactionType.FTKN_MINT, TransactionType.FTKN_TX, TransactionType.FTKN_BURN, TransactionType.TKNZ_MINT, TransactionType.TKNZ_TX,
                TransactionType.TKNZ_BURN, TransactionType.TKNZ_WD_ARB, TransactionType.TKNZ_WD_OWNER, TransactionType.VBTC_V2_CONTRACT_CREATE, TransactionType.VBTC_V2_TRANSFER,
                TransactionType.VFX_SHIELD, TransactionType.VFX_UNSHIELD, TransactionType.VFX_PRIVATE_TRANSFER, TransactionType.VBTC_V2_SHIELD, TransactionType.VBTC_V2_UNSHIELD,
                TransactionType.VBTC_V2_PRIVATE_TRANSFER, TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_BRIDGE_UNLOCK, TransactionType.VBTC_V2_S3C_VAULT_MOVE,
            };
            foreach (var type in Enum.GetValues<TransactionType>())
            {
                var expected = type == TransactionType.TX ? Lane.Payments : priority.Contains(type) ? Lane.Priority : rest.Contains(type) ? Lane.Rest : (Lane?)null;
                Assert.True(expected != null, $"{type} has no part of the pool: choose one in MempoolParts.PartOf, and name it here.");
                Assert.Equal((type, expected), (type, MempoolParts.PartOf(new Transaction { TransactionType = type, FromAddress = "x", ToAddress = "y" })));
            }
            // A reserve's calls that a deadline ends wait in the priority part, its others do not.
            Assert.Equal(Lane.Priority, Row(TransactionType.RESERVE, "xR", function: "Recover()").Part);
            Assert.Equal(Lane.Priority, Row(TransactionType.RESERVE, "xR", function: "CallBack()").Part);
            Assert.Equal(Lane.Rest, Row(TransactionType.RESERVE, "xR", function: "Register()").Part);
        }

        [Theory]
        [InlineData(TransactionType.SC_TX, true)]
        [InlineData(TransactionType.SC_TX, false)]
        [InlineData(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, true)]
        [InlineData(TransactionType.TX, false)]
        public void AKindThatFillsThePool_MakesRoomForEachOther_AndKeepsItsOwnPart(TransactionType fills, bool byBytes)
        {
            var (rows, bytes) = byBytes ? (1_750, 29_900L) : (Globals.MaxMempoolEntries, 700L);
            var pool = Enumerable.Range(0, rows).Select(i => Row(fills, $"x{i}", bytes: bytes)).ToList();
            var part = MempoolParts.PartOf(new Transaction { TransactionType = fills });
            var of = byBytes ? 1 : 0;
            var limit = byBytes ? Most.Bytes : Most.Places;
            foreach (var (type, rating) in new[] { (TransactionType.TX, TransactionRating.D), (TransactionType.VBTC_V2_COIN_PIN, TransactionRating.A), (TransactionType.FTKN_TX, TransactionRating.F) })
            {
                if (MempoolParts.PartOf(new Transaction { TransactionType = type }) == part) continue;
                // One after another until the kind has its whole part: none is refused, and those that filled the pool keep theirs.
                var share = MempoolSizeUtility.PartOf(limit, MempoolParts.PartOf(new Transaction { TransactionType = type })) / (byBytes ? bytes : 1);
                var waiting = pool.ToList();
                for (var i = 0L; i < share; i += 97) // in steps: each asks for the places of 97
                {
                    var asks = Row(type, $"y{i}", rating, bytes * 97, places: 97);
                    if (i + 97 > share) break;
                    var (places, size) = Held(waiting);
                    if (places + 97 > Most.Places || size + bytes * 97 > Most.Bytes)
                    {
                        var goes = Goes(waiting, asks);
                        Assert.NotNull(goes);
                        Assert.All(Of(waiting, goes!), x => Assert.Equal(part, x.Part));
                        var gone = goes!.ToHashSet();
                        waiting.RemoveAll(x => gone.Contains(x.Tx.Hash));
                    }
                    waiting.Add(asks);
                }
                Assert.True(waiting.Where(x => x.Part == part).Sum(x => x.Takes[of]) >= MempoolSizeUtility.PartOf(limit, part), $"{fills} was left less than its part by {type}");
            }
        }

        /// <summary>
        /// Random pools and arrivals: one whose kind is within its part always gets in, what enters fits, none is taken from a part that
        /// had no more than its share except by its own kind, and one refused takes nothing from anybody.
        /// </summary>
        [Fact]
        public void WhateverWaits_AKindWithinItsPartGetsIn_AndNoOthersPartIsTaken()
        {
            var types = new[] { TransactionType.TX, TransactionType.SC_TX, TransactionType.VBTC_V2_COIN_PIN, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.FTKN_TX, TransactionType.FINALITY_VOTES };
            for (var seed = 0; seed < 300; seed++)
            {
                var random = new Random(seed);
                (long Places, long Bytes) most = (random.Next(8, 60), random.Next(200, 3_000));
                var pool = new List<MempoolParts.Row>();
                for (var i = 0; i < 150; i++)
                {
                    var asks = Row(types[random.Next(types.Length)], $"x{random.Next(12)}", (TransactionRating)random.Next(1, 7), random.Next(1, random.Next(4) == 0 ? 120 : 40));
                    var (places, bytes) = Held(pool);
                    if (places + 1 <= most.Places && bytes + asks.Takes[1] <= most.Bytes) { pool.Add(asks); continue; }

                    long Used(Lane part, int of) => pool.Where(x => x.Part == part).Sum(x => x.Takes[of]);
                    long Share(Lane part, int of) => MempoolSizeUtility.PartOf(of == 0 ? most.Places : most.Bytes, part);
                    var within = Enumerable.Range(0, 2).All(of => Used(asks.Part, of) + asks.Takes[of] <= Share(asks.Part, of));
                    var goes = Goes(pool, asks, most);
                    Assert.True(goes != null || !within, $"seed {seed}, arrival {i}: refused though its kind is within its part");
                    if (goes == null) continue;

                    Assert.Equal(goes.Count, goes.Distinct().Count());
                    var gone = Of(pool, goes);
                    foreach (var part in MempoolSizeUtility.Lanes.Where(x => x != asks.Part && gone.Any(g => g.Part == x)))
                        Assert.True(Enumerable.Range(0, 2).Any(of => Used(part, of) - gone.Where(x => x.Part == part).Sum(x => x.Takes[of]) + gone.Where(x => x.Part == part).Max(x => x.Takes[of]) > Share(part, of)),
                            $"seed {seed}, arrival {i}: {part} gave more than it had above its share");
                    pool.RemoveAll(gone.Contains);
                    pool.Add(asks);
                    (places, bytes) = Held(pool);
                    Assert.True(places <= most.Places && bytes <= most.Bytes, $"seed {seed}, arrival {i}: over the limit");
                }
            }
        }

        /// <summary>A pool followed through what enters and leaves it chooses the same as one read anew.</summary>
        [Fact]
        public void APoolFollowedStepByStep_ChoosesAsOneReadAnew()
        {
            var types = new[] { TransactionType.TX, TransactionType.SC_TX, TransactionType.VBTC_V2_COIN_PIN, TransactionType.FTKN_TX, TransactionType.FINALITY_VOTES };
            var (entered, refused) = (0, 0);
            for (var seed = 0; seed < 100; seed++)
            {
                var random = new Random(seed);
                (long, long) most = (random.Next(10, 60), random.Next(300, 2_000));
                var pool = new List<MempoolParts.Row>();
                var followed = new MempoolParts(pool);
                for (var i = 0; i < 200; i++)
                {
                    MempoolParts.Row Asks(int n) => Row(types[n % types.Length], $"x{n % 7}", (TransactionRating)(1 + n % 3), 1 + n % 41, at: 1_000 + i);
                    var asked = random.Next(100_000);
                    var goes = followed.MakeRoom(Asks(asked), Held(pool), most)?.Select(x => x.Hash).ToList();
                    var anew = GoesAnew(pool, Asks(asked), most);
                    Assert.True(goes == null ? anew == null : anew != null && goes.SequenceEqual(anew), $"seed {seed}, step {i}");
                    if (goes == null) refused++;
                    var gone = goes ?? (random.Next(3) == 0 ? pool.Where(_ => random.Next(10) == 0).Select(x => x.Tx.Hash).ToList() : new List<string>()); // others leave as blocks take them
                    Assert.Equal(gone.OrderBy(x => x), followed.Leave(gone.ToHashSet()).Select(x => x.Tx.Hash).OrderBy(x => x));
                    pool.RemoveAll(x => gone.Contains(x.Tx.Hash));
                    if (goes == null) continue;
                    entered++;
                    // One in eight is the node's own, which has no arrival noted: it counts as earlier than those of others, and as later than the node's own put in before it.
                    var asks = Row(types[asked % types.Length], $"x{asked % 7}", (TransactionRating)(1 + asked % 3), 1 + asked % 41, at: random.Next(8) != 0 ? 1_000 + i : 0);
                    followed.Enter(asks);
                    pool.Add(asks);
                }
            }
            Assert.True(entered > 5_000 && refused > 2_000, $"{entered} entered, {refused} refused");
        }

        /// <summary>
        /// One that needs the room of hundreds, whose going changes how much thousands behind them have waiting: those are put in order once, when it is next
        /// asked who goes, and not moved one by one. One sender's are followed as they leave. Who goes next is the same as in a pool read anew.
        /// </summary>
        [Fact]
        public void WhereThousandsWouldMove_TheyArePutInOrderOnce_AndTheSameGoNext()
        {
            // 67 senders of 150 payments each: the first half of them small and rated D, the later ones large and rated A.
            var pool = Enumerable.Range(0, 10_050).Select(i => Row(TransactionType.TX, $"x{i % 67}", i < 5_025 ? TransactionRating.D : TransactionRating.A, i < 5_025 ? 700 : 9_800)).ToList();
            var (parts, most) = (new MempoolParts(pool), Held(pool));
            int MovedAsTheyLeave(List<string> goes)
            {
                var gone = goes.ToHashSet();
                pool.RemoveAll(x => gone.Contains(x.Tx.Hash));
                var loads = pool.Select(x => x.Load).ToList();
                Assert.Equal(goes.Count, parts.Leave(gone).Count);
                return pool.Where((x, i) => !ReferenceEquals(x.Load, loads[i])).Count();
            }
            for (var i = 0; i < 5; i++)
            {
                var asks = Row(TransactionType.VBTC_V2_CONTRACT_CREATE, $"xCreator{i}", bytes: 250_000);
                var goes = parts.MakeRoom(asks, Held(pool), most)!;
                Assert.InRange(goes.Count, 300, 400);
                Assert.Equal(GoesAnew(pool, asks, most), goes.Select(x => x.Hash));
                Assert.InRange(MovedAsTheyLeave(goes.Select(x => x.Hash).ToList()), 0, 200);
                parts.Enter(asks);
                pool.Add(asks);
            }

            // One sender's first leaves, as a block takes it: its others, and no more, are moved at once.
            var next = Row(TransactionType.VBTC_V2_CONTRACT_CREATE, "xNext", bytes: 250_000);
            Assert.NotNull(parts.MakeRoom(next, Held(pool), most));
            var first = pool.First(x => x.Sender == "x3");
            Assert.Equal(pool.Count(x => x.Sender == "x3") - 1, MovedAsTheyLeave(new List<string> { first.Tx.Hash }));
            Assert.Equal(GoesAnew(pool, next, most), parts.MakeRoom(next, Held(pool), most)!.Select(x => x.Hash));
        }

        /// <summary>
        /// Those that lost their place ask again, over and over: a pool full by places settles instead of the same ones taking each other's
        /// place for ever. (By bytes, those of different sizes at the edges of the parts may go on doing so, at most one entering for each that asks.)
        /// </summary>
        [Fact]
        public void ThoseThatMadeRoom_AskingAgain_DoNotTakeEachOthersPlaceForEver()
        {
            var types = new[] { TransactionType.TX, TransactionType.SC_TX, TransactionType.VBTC_V2_COIN_PIN, TransactionType.FTKN_TX, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST };
            for (var seed = 0; seed < 200; seed++)
            {
                var random = new Random(seed);
                var asking = Enumerable.Range(0, 90).Select(i => Row(types[random.Next(types.Length)], $"x{random.Next(15)}", (TransactionRating)random.Next(1, 7), bytes: 1)).ToList();
                var (pool, rounds, changed) = (new List<MempoolParts.Row>(), 0, true);
                while (changed)
                {
                    Assert.True(++rounds < 60, $"seed {seed}: still changing");
                    changed = false;
                    foreach (var one in asking.ToList())
                    {
                        // It comes anew: a waiting transaction's arrival is when it last came in.
                        var asks = Row(one.Tx.TransactionType, one.Tx.FromAddress, one.Rating, one.Takes[1]);
                        if (Goes(pool, asks, (30, 1_000)) is not { } goes) continue;
                        var gone = Of(pool, goes);
                        pool.RemoveAll(gone.Contains);
                        pool.Add(asks);
                        asking.Remove(one);
                        asking.AddRange(gone);
                        changed = true;
                    }
                }
            }
        }

        /// <summary>
        /// Each part has just its share, and the priority part is full of calls anyone may make, one of each sender: what the validators and
        /// casters send, withdrawals, exits, evidence and an owner's Recover() still get in, each for one of those calls. More of
        /// the calls themselves do not.
        /// </summary>
        [Fact]
        public void APriorityPartFullOfWhatAnyoneCanSend_TakesEveryOtherPriorityKind_OneForOne()
        {
            var pool = Enumerable.Range(0, 2_500).Select(i => Row(TransactionType.RESERVE, $"xR{i}", function: "CallBack()"))
                .Concat(Enumerable.Range(0, 5_000).Select(i => Row(TransactionType.TX, $"xP{i}")))
                .Concat(Enumerable.Range(0, 2_500).Select(i => Row(TransactionType.SC_TX, $"xC{i}"))).ToList();
            var parts = new MempoolParts(MempoolParts.ByArrival(pool));
            var kinds = Enum.GetValues<TransactionType>().Where(x => MempoolParts.PartOf(new Transaction { TransactionType = x, FromAddress = "x", ToAddress = "y" }) == Lane.Priority)
                .Select(x => Row(x, "xNew")).Append(Row(TransactionType.RESERVE, "xOwner", function: "Recover()")).ToList();
            Assert.True(kinds.Count > 20);
            foreach (var asks in kinds)
            {
                var gone = Of(pool, parts.MakeRoom(asks, Held(pool), Most)?.Select(x => x.Hash) ?? Array.Empty<string>());
                Assert.True(gone.Count == 1, $"{asks.Kind} took the place of {gone.Count}");
                Assert.Equal("CallBack()", gone[0].Kind.Call);
            }
            Assert.Null(Goes(pool, Row(TransactionType.RESERVE, "xNew", function: "CallBack()")));
        }

        /// <summary>
        /// A block takes a few payment bookings, so one vault's may wait by the thousand. Each stands for its vault, which has no other sender: another
        /// vault's gets in for the latest of theirs, by places and by bytes, and theirs come back for none of it.
        /// </summary>
        [Theory]
        [InlineData(6_000L)]
        [InlineData(28_000L)]
        public void APriorityPartFullOfOneVaultsBookings_TakesAnotherVaults(long bytes)
        {
            MempoolParts.Row Books(string vault, int at)
            {
                var n = ++_made;
                return MempoolParts.RowOf(new Transaction
                {
                    Id = new LiteDB.ObjectId(n, 0, 0, 0), Hash = $"t{n}", FromAddress = "Btc_Attestation", ToAddress = "Btc_Attestation", TransactionType = TransactionType.VBTC_V2_PAYMENT_BOOKED,
                    TransactionRating = TransactionRating.A, Data = JsonConvert.SerializeObject(new { V = 2, ContractUID = vault, Txid = $"p{n}" }),
                }, bytes, Start.AddSeconds(at));
            }
            var pool = Enumerable.Range(0, 10_000).Select(i => i % 4 == 0 ? Books("many", i) : i % 4 < 3 ? Row(TransactionType.TX, $"xP{i}", bytes: bytes, at: i) : Row(TransactionType.SC_TX, $"xC{i}", bytes: bytes, at: i))
                .TakeWhile((x, i) => (i + 1L) * bytes <= Most.Bytes).ToList();
            var gone = Of(pool, Goes(pool, Books("other", 20_000)) ?? new List<string>());
            Assert.Equal(pool.Last(x => x.Sender == "many").Tx.Hash, Assert.Single(gone).Tx.Hash);
            pool.Remove(gone[0]);
            pool.Add(Books("other", 20_001));
            Assert.Null(Goes(pool, Books("many", 20_002)));
            // And past another vault's few, one that has none waiting.
            pool.Remove(pool.Last(x => x.Sender == "many"));
            pool.Add(Books("other", 20_003));
            Assert.Equal("many", Assert.Single(Of(pool, Goes(pool, Books("third", 20_004)) ?? new List<string>())).Sender);
        }

        /// <summary>The same by bytes: what is larger than an ordinary transaction (a report, a vault's new key) gets in past many small ones.</summary>
        [Fact]
        public void APriorityPartFullByBytes_TakesLargeAttestations()
        {
            var pool = Enumerable.Range(0, 468).Select(i => Row(TransactionType.RESERVE, $"xR{i}", function: "CallBack()", bytes: 28_000))
                .Concat(Enumerable.Range(0, 936).Select(i => Row(TransactionType.TX, $"xP{i}", bytes: 28_000)))
                .Concat(Enumerable.Range(0, 468).Select(i => Row(TransactionType.SC_TX, $"xC{i}", bytes: 28_000))).ToList();
            foreach (var (type, bytes) in new[] { (TransactionType.VBTC_V2_BTC_REPORT, 120_000L), (TransactionType.VBTC_V2_VAULT_REKEY, 390_000L), (TransactionType.VBTC_V2_PAYMENT_BOOKED, 90_000L), (TransactionType.FINALITY_VOTES, 40_000L) })
            {
                var gone = Of(pool, Goes(pool, Row(type, "Attestation", bytes: bytes)) ?? new List<string>());
                Assert.InRange(gone.Sum(x => x.Takes[1]), bytes - (Most.Bytes - Held(pool).Bytes), bytes + 28_000);
                Assert.All(gone, x => Assert.Equal("CallBack()", x.Kind.Call));
            }
        }

        [Fact]
        public void ACastersExits_StayWhileCallsAnyoneMayMakeKeepComing()
        {
            var exits = Enumerable.Range(0, 40).Select(_ => Row(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, "xCaster")).ToList();
            var pool = exits.Concat(Enumerable.Range(0, 2_460).Select(i => Row(TransactionType.RESERVE, $"xR{i / 2}", function: "CallBack()")))
                .Concat(Enumerable.Range(0, 5_000).Select(i => Row(TransactionType.TX, $"xP{i}")))
                .Concat(Enumerable.Range(0, 2_500).Select(i => Row(TransactionType.SC_TX, $"xC{i}"))).ToList();
            var gone = Of(pool, Goes(pool, Row(TransactionType.RESERVE, "xNew", function: "CallBack()"))!);
            Assert.Equal("CallBack()", Assert.Single(gone).Kind.Call);
            Assert.Equal(2, gone[0].Load[0]);
        }

        /// <summary>Calls to contracts from as many senders as there are places leave room for the other kinds that wait beside them.</summary>
        [Fact]
        public void APartFullOfContractCalls_TakesBridgeLocksVaultCreationsAndOtherKinds()
        {
            var pool = Enumerable.Range(0, Globals.MaxMempoolEntries).Select(i => Row(TransactionType.SC_TX, $"x{i}")).ToList();
            var parts = new MempoolParts(MempoolParts.ByArrival(pool));
            foreach (var type in new[] { TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_CONTRACT_CREATE, TransactionType.VBTC_V2_TRANSFER, TransactionType.VFX_UNSHIELD, TransactionType.ADNR, TransactionType.SC_MINT })
                Assert.Single(parts.MakeRoom(Row(type, "xNew"), Held(pool), Most)!);
            Assert.Null(parts.MakeRoom(Row(TransactionType.SC_TX, "xNew"), Held(pool), Most));
            Assert.Null(parts.MakeRoom(Row(TransactionType.VBTC_V2_BRIDGE_LOCK, "xNew", TransactionRating.B), Held(pool), Most)); // rated below those that wait
        }

        /// <summary>Bytes count like places: a small call gets in past a few senders of large ones, and so does a vault's creation.</summary>
        [Fact]
        public void ByBytes_TheSenderWithTheMostMakesRoomFirst_AndOfTwoLargeCreationsTheFirstStays()
        {
            // 70 senders of 25 calls of 29,940 bytes each, one of 26: all but 4 KB of the pool.
            var pool = Enumerable.Range(0, 1_751).Select(i => Row(TransactionType.SC_TX, $"x{i % 70}", bytes: 29_940)).ToList();
            var mint = Goes(pool, Row(TransactionType.SC_MINT, "xMinter", bytes: 9_000));
            Assert.NotNull(mint);
            Assert.Equal(26 * 29_940, Assert.Single(Of(pool, mint!)).Load[1]);

            var creations = Enumerable.Range(0, 131).Select(i => Row(TransactionType.VBTC_V2_CONTRACT_CREATE, $"x{i}", bytes: 400_000)).ToList();
            Assert.Null(Goes(creations, Row(TransactionType.VBTC_V2_CONTRACT_CREATE, "xCreator", bytes: 390_000))); // the one that came first stays, though it is larger
            Assert.NotNull(Goes(pool, Row(TransactionType.VBTC_V2_CONTRACT_CREATE, "xCreator", bytes: 400_000)));
            Assert.Null(Goes(pool, Row(TransactionType.SC_TX, "x3", bytes: 29_940))); // of a sender with as much as any
        }

        [Fact]
        public void WithinOnePart_AWorseRatingGoesFirst_ThenTheOneWithTheMostWaiting_ThenTheLatest()
        {
            var most = (20L, 1_000_000L);
            var payments = Enumerable.Range(0, 16).Select(i => Row(TransactionType.TX, $"x{i}", TransactionRating.C)).ToList();
            var second = Row(TransactionType.TX, "x0", TransactionRating.C);
            var worse = Row(TransactionType.TX, "x20", TransactionRating.D, at: 0);
            var better = Row(TransactionType.TX, "x0", TransactionRating.B);
            var latest = Row(TransactionType.TX, "x21", TransactionRating.C);
            var pool = payments.Append(second).Append(worse).Append(better).Append(latest).ToList();

            Assert.Equal(new[] { worse.Tx.Hash }, Goes(pool, Row(TransactionType.TX, "xNew", TransactionRating.C), most));
            pool.Remove(worse);
            pool.Add(Row(TransactionType.TX, "x22", TransactionRating.B));
            Assert.Equal(new[] { second.Tx.Hash }, Goes(pool, Row(TransactionType.TX, "xNew", TransactionRating.C), most));
            pool.Remove(second);
            pool.Add(Row(TransactionType.TX, "x23", TransactionRating.B));
            Assert.Null(Goes(pool, Row(TransactionType.TX, "xNew", TransactionRating.C), most));
            Assert.Equal(new[] { latest.Tx.Hash }, Goes(pool, Row(TransactionType.TX, "xNew", TransactionRating.B), most));
        }

        [Fact]
        public void TheCleanup_TakesFromThePartsAboveTheirShareOfWhatIsLeft()
        {
            // 9,000 calls and 1,000 payments of the lowest rating: down to 8,000, the payments are within their half and stay.
            var pool = Enumerable.Range(0, 9_000).Select(i => Row(TransactionType.SC_TX, $"x{i}"))
                .Concat(Enumerable.Range(0, 1_000).Select(i => Row(TransactionType.TX, $"y{i}", TransactionRating.F))).ToList();
            var goes = new MempoolParts(MempoolParts.ByArrival(pool)).Excess((8_000, Most.Bytes)).Select(x => x.Hash).ToList();
            Assert.Equal(2_000, goes.Count);
            Assert.All(Of(pool, goes), x => Assert.Equal(Lane.Rest, x.Part));
            Assert.Empty(new MempoolParts(MempoolParts.ByArrival(pool)).Excess(Most));
        }
    }
}
