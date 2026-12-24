using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class SeatRollCallTests
    {
        // ── Seats that are away ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Two of ten seats go away for good. Named by six of the ten they are suspended at the first change point after the silence
        /// time, by five they are not: that is half, not more. A heartbeat brings one back, as before.
        /// </summary>
        [Theory]
        [InlineData(6, true)]
        [InlineData(5, false)]
        public async Task ASeatThatIsAway_IsSuspended_OnceMoreThanHalfSayTheyDidNotHearFromIt(int naming, bool suspended)
        {
            await Network(10, Start);
            var (here, away) = (_seats.Take(8).ToList(), _seats.Skip(8).ToList());
            for (var cp = 1_200L; cp <= 3_000; cp += Term)
            {
                Assert.Equal(10, Seated(_seats));                                                 // named before its time is up: still a seat
                await Through(cp - 101);
                await Apply(cp - 100, here.Select((s, i) => Life(s, rollCall: i < naming ? Naming(away, cp) : null)).ToArray());
            }
            await Through(3_000);
            Assert.Equal(suspended ? 0 : 2, Seated(away));
            Assert.Equal(8, Seated(here));
            if (!suspended) return;
            Assert.False(ValidatorSeats.Row(away[0].Address)!.SuspendedForFinality);
            Assert.Equal(10, ValidatorSeats.SetAt(3_000)!.Reference);
            await Apply(3_001, here.Append(away[0]).Select(s => Life(s)).ToArray());
            await Through(3_600);
            Assert.Equal(SeatState.Seat, StateOf(away[0]));
            Assert.Equal(SeatState.Suspended, StateOf(away[1]));
        }

        /// <summary>
        /// The reference counts the suspended seats, so having some suspended brings a group no nearer to the rest: with four of
        /// ten away and suspended, five of the six left are still only half of the reference.
        /// </summary>
        [Fact]
        public async Task SeatsAlreadySuspended_StillCountInWhatAMajorityIs()
        {
            await Network(10, Start);
            foreach (var s in _seats.Take(4)) { var r = SeatRows.FindById(s.Address); (r.State, r.SuspendedAtHeight) = (SeatState.Suspended, 700); SeatRows.Update(r); }
            await Apply(1_100, _seats.Skip(4).Select(s => Life(s)).ToArray());
            await Apply(1_200);
            Assert.Equal((6, 10), (ValidatorSeats.SetAt(1_200)!.Members.Count, ValidatorSeats.SetAt(1_200)!.Reference));
            var victim = _seats[9];
            var row = SeatRows.FindById(victim.Address);
            row.LastSignOfLifeHeight = 1;
            SeatRows.Update(row);
            Globals.SeatSuspendBlocks = 700;
            await Apply(1_700, _seats.Skip(4).Take(5).Select(s => Life(s, rollCall: Naming(new[] { victim }, 1_800))).ToArray());
            await Apply(1_800);
            Assert.Equal(SeatState.Seat, StateOf(victim));
        }

        /// <summary>
        /// In a finality outage a seat that came into P after the last final checkpoint is no voter yet: it cannot vote, so it is
        /// not suspended for it, whoever names it. Before the rule it was.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatThatCannotVoteYet_IsNotSuspendedForNotVoting(bool rule)
        {
            await Network(10, rule ? Start : long.MaxValue);
            var back = _seats[9];
            var set = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).FindById(Start);
            set.Members.Remove(back.Address);                                                     // out of P when the last final checkpoint was taken
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Update(set);
            await Carry(60, 61, _seats.Take(5));                                                  // too few of the nine voters: finality stalls
            async Task Next(long changePoint)
            {
                await Through(changePoint - 101);
                await Apply(changePoint - 100, _seats.Take(8).Select(s => Life(s, rollCall: Naming(_seats.Skip(8), changePoint))).Concat(_seats.Skip(8).Select(s => Life(s))).ToArray());
                await Through(changePoint);
                Assert.NotNull(Finality.OutageSince(changePoint));
            }
            await Next(1_200);
            Assert.Equal(SeatState.Suspended, StateOf(_seats[8]));                                 // a voter that did not vote
            Assert.Equal(rule ? SeatState.Seat : SeatState.Suspended, StateOf(back));
            if (!rule) return;
            Assert.Contains(back.Address, ValidatorSeats.SetInForceAt(1_800)!.Members);            // in the set now, so named too
            await Next(1_800);
            Assert.Equal(SeatState.Seat, StateOf(back));
        }

        // ── What a heartbeat says ───────────────────────────────────────────────────────────────────────────

        /// <summary>The last heartbeat before the change point is what a seat says, also when it names nobody.</summary>
        [Fact]
        public async Task ALaterHeartbeat_ReplacesWhatTheEarlierOneSaid()
        {
            await Network(10, Start);
            await Apply(1_000, Life(_seats[0], rollCall: Naming(_seats.Skip(8), 1_200)));
            var row = ValidatorSeats.Row(_seats[0].Address)!;
            Assert.Equal(1_200, row.RollCallFor);
            Assert.NotNull(row.RollCallSilent);
            await Apply(1_100, Life(_seats[0]));
            row = ValidatorSeats.Row(_seats[0].Address)!;
            Assert.Null(row.RollCallFor);
            Assert.Null(row.RollCallSilent);
            Assert.Null(row.RollCallNotVoting);
        }

        /// <summary>
        /// A roll call is read only in its window, from a member of the set in force, for that change point, and in one spelling; any
        /// other says nothing. The heartbeat that carries it is valid either way (TransactionValidatorService.VerifyTX), and
        /// still a sign of life.
        /// </summary>
        [Fact]
        public async Task ARollCallThatDoesNotHaveTheShape_NamesNobody_AndItsHeartbeatStillCounts()
        {
            await Network(10, Start);
            await Through(950);
            var good = Naming(_seats.Skip(8), 1_200);
            var bits = good.Value<string>("Silent")!;
            Assert.Equal(4, bits.Length);                                                          // ten seats: two bytes, six bits unused
            string Data(JToken? field) => Life(_seats[0], rollCall: field).Data;
            JObject With(string name, JToken? value) { var f = (JObject)good.DeepClone(); f[name] = value; return f; }

            Assert.Equal(new SeatRollCall.Statement(1_200, bits, bits), SeatRollCall.Read(_seats[0].Address, Data(good), 1_000));
            Assert.Equal(new SeatRollCall.Statement(1_200, bits, null), SeatRollCall.Read(_seats[0].Address, Data(new JObject { ["ChangePoint"] = 1_200, ["Silent"] = bits }), 1_000));
            Assert.NotNull(SeatRollCall.Read(_seats[0].Address, Data(good), 900));                  // the window is 300 blocks ...
            Assert.Null(SeatRollCall.Read(_seats[0].Address, Data(good), 899));
            Assert.Null(SeatRollCall.Read(_seats[0].Address, Data(good), 1_200));                   // ... up to the change point
            Assert.Null(SeatRollCall.Read(NewSeat().Address, Data(good), 1_000));                   // not a seat
            var bad = new JToken?[]
            {
                null, "text", new JArray(), new JObject(), With("ChangePoint", 1_800), With("ChangePoint", "1200"), With("ChangePoint", 1_200.0), With("ChangePoint", JToken.Parse("99999999999999999999999")),
                With("Silent", bits + "00"), With("Silent", bits[..2]), With("Silent", ""), With("Silent", "FF01"), With("Silent", "0004"), With("Silent", "zz00"), With("Silent", 5), With("Silent", JValue.CreateNull()),
                With("NotVoting", "0080"), new JObject { ["ChangePoint"] = 1_200 },
            };
            foreach (var field in bad) Assert.Null(SeatRollCall.Read(_seats[0].Address, Data(field), 1_000));
            Assert.Null(SeatRollCall.Read(_seats[0].Address, "not json", 1_000));
            Assert.Null(SeatRollCall.Read(_seats[0].Address, null, 1_000));

            var account = StateData.GetSpecificAccountStateTrei(_seats[0].Address)!;                 // written with its registration
            account.Balance = 50_000M;
            StateData.GetAccountStateTrei().UpdateSafe(account);
            foreach (var field in bad.Append(good).ToList())
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(Life(_seats[0], rollCall: field), false, true, false, null, false, 1_000);
                Assert.True(ok, $"{field}: {why}");
            }
            await Apply(1_000, Life(_seats[0], rollCall: With("Silent", "FF01")));
            Assert.Equal(1_000, ValidatorSeats.Row(_seats[0].Address)!.LastSignOfLifeHeight);
            Assert.Null(ValidatorSeats.Row(_seats[0].Address)!.RollCallFor);
        }

        /// <summary>Below the height nothing is read or kept, and the rows and sets are stored without the new fields.</summary>
        [Fact]
        public async Task BelowTheHeight_NothingIsReadOrKept()
        {
            await Network(10, 1_201);
            await Apply(1_100, _seats.Select(s => Life(s, rollCall: Naming(_seats.Skip(8), 1_200))).ToArray());
            await Apply(1_200);
            var names = new[] { nameof(ValidatorSeatRow.LastIPAddress), nameof(ValidatorSeatRow.RollCallFor), nameof(ValidatorSeatRow.RollCallSilent), nameof(ValidatorSeatRow.RollCallNotVoting), nameof(SeatSetRow.MemberAddresses) };
            foreach (var collection in new[] { ValidatorSeats.Collection, ValidatorSeats.SetsCollection })
                foreach (var doc in DbContext.DB_BtcAttest.GetCollection(collection).FindAll())
                    Assert.DoesNotContain(doc.Keys, names.Contains);
        }

        // ── The draw and the producers ──────────────────────────────────────────────────────────────────────

        private static VreeElection.ElectionEpoch Draw(long lapse)
        {
            var opens = lapse - Globals.CommitteeSeedDeadlineBlocks;
            DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow { TermStartHeight = lapse, CommittedAtHeight = 1, BitcoinHeight = 1, Seed = Hex(1_000_000 + lapse), SeedFixedAtHeight = opens });
            VreeElection.ClearCachesForTests();
            return VreeElection.EpochForRotation(new CasterMembershipRecord { ChangeType = VreeElection.DrawnTermChangeType, RecordSeq = 1, EffectiveFromHeight = lapse - Term, LapseHeight = lapse },
                new CasterMembershipRecord { RecordSeq = 1, EffectiveFromHeight = lapse - Term })!;
        }

        /// <summary>
        /// Every seat of the first set taken from the height has the address it last announced before it, read from the blocks; later
        /// ones follow what blocks carry. A seat whose heartbeats are left out is a candidate at the address the set keeps, and
        /// one that moved since is a candidate at the newer one.
        /// </summary>
        [Fact]
        public async Task ASeatStaysACandidate_AtTheLastAddressItAnnounced()
        {
            await Network(10, 1_200);                                                              // registered at block 601, below the height
            await Apply(1_100, Life(_seats[1], ip: "9.9.9.9"));
            await Through(1_200);
            var set = ValidatorSeats.SetAt(1_200)!;
            string Kept(SeatSetRow row, Seat s) => row.MemberAddresses![row.Members.IndexOf(s.Address)];
            Assert.Equal("8.8.8.8", Kept(set, _seats[0]));
            Assert.Equal("9.9.9.9", Kept(set, _seats[1]));

            await Apply(1_300, Life(_seats[2], ip: "1.1.1.1"));
            await Through(1_800);
            Assert.Equal("1.1.1.1", Kept(ValidatorSeats.SetAt(1_800)!, _seats[2]));
            await Apply(1_900, Life(_seats[3], ip: "4.4.4.4"));
            await Through(2_400 - 60);
            var next = Draw(2_400);
            Assert.Equal(10, next.Ranked.Count);
            Assert.Equal("8.8.8.8", next.Electors[_seats[0].Address].IPAddress);                   // last in a block at 601: over 1,000 blocks ago
            Assert.Equal("9.9.9.9", next.Electors[_seats[1].Address].IPAddress);
            Assert.Equal("4.4.4.4", next.Electors[_seats[3].Address].IPAddress);                   // after the set was taken

            Globals.SeatRollCallHeight = long.MaxValue;                                            // as it was: only those lately in blocks
            Assert.True(Draw(2_400).Ranked.Count < 10);
        }

        /// <summary>
        /// A seat with no address on chain is in P but no candidate, and the draw goes on without it: here one that asked to leave
        /// before the first set from the height and waits its turn, so the registry lists it no more. One that announces its
        /// address as a number has the address the registry reads.
        /// </summary>
        [Fact]
        public async Task ASeatWithNoAddress_IsNoCandidate_AndTheDrawGoesOn()
        {
            await Network(10, 1_200);
            Globals.VrfSeedHeight = 1_100;                                                         // the epoch from 1,100 is anchored at 1,000: before they left
            await Through(1_099);
            await Apply(1_100, _seats.Take(2).Select(s => Signed(s, TransactionType.VBTC_V2_VALIDATOR_EXIT, JsonConvert.SerializeObject(new { ValidatorAddress = s.Address })))
                .Append(Life(_seats[2], ip: 134744072)).ToArray());
            foreach (var s in _seats.Take(2)) ValidatorSeats.RequestLeave(s.Address, 1_100, toS3C: false);
            await Through(1_200);
            var waits = _seats.Take(2).Single(s => StateOf(s) == SeatState.Seat);                  // one leaves at a time
            var set = ValidatorSeats.SetAt(1_200)!;
            Assert.Null(set.MemberAddresses![set.Members.IndexOf(waits.Address)]);
            Assert.Equal("134744072", ValidatorSeats.Row(_seats[2].Address)!.LastIPAddress);       // read from the registry
            await Through(1_299);
            await Apply(1_300, _seats.Skip(2).Select(s => Life(s, ip: s == _seats[2] ? 16843009 : null)).ToArray());
            Assert.Equal("16843009", ValidatorSeats.Row(_seats[2].Address)!.LastIPAddress);
            await Through(1_740);
            Assert.Equal(9, Draw(1_800).Electors.Count);
            VreeElection.ClearCachesForTests();
            Assert.Equal(9, VreeElection.EpochForStall(1_740, Hex(1_740), new HashSet<string>())!.Electors.Count);
        }

        /// <summary>
        /// Blocks carried a seat's votes and none of its heartbeats for longer than a sign of life counts for: in P by its votes, it is a
        /// candidate at the address it announced before that. The blocks are read back to the first of those the first seats were read
        /// from; one in the queue since then, that a vote brings into P, has its address too.
        /// </summary>
        [Fact]
        public async Task ASeatInPByItsVotesAlone_IsACandidate_AtTheAddressItAnnouncedLongBefore()
        {
            var counts = Globals.SeatSignOfLifeBlocks;
            try
            {
                await Network(10, 3_000);
                Globals.SeatSignOfLifeBlocks = 500;                                                // the first seats' heartbeats: from block 100
                var (never, queued) = (NewSeat(), NewSeat());
                foreach (var (s, h) in new[] { (never, 99L), (queued, 100L) })
                {
                    DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = s.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                    BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = Hex(h), Transactions = new List<Transaction> { Life(s, ip: "7.7.7.7") } });
                }
                await Apply(700, Life(_seats[1], ip: "9.9.9.9"));
                await Apply(701, Life(_seats[1], ip: ""));
                long source = 60;
                foreach (var target in new long[] { 90, 91, 120, 121, 150, 151, 180, 181, 210, 211, 240, 241, 270, 271 })
                {
                    await Carry(source, target, _seats);
                    source = target;
                }
                await Through(2_999);
                Assert.All(_seats, s => Assert.True(ValidatorSeats.Row(s.Address) is { State: SeatState.Seat, LastIPAddress: null, LastSignOfLifeHeight: > 2_700 }));
                SeatRows.Upsert(new ValidatorSeatRow { Address = never.Address, State = SeatState.Seat, EnteredAtHeight = 2_400, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = 2_900 });
                SeatRows.Upsert(new ValidatorSeatRow { Address = queued.Address, State = SeatState.Queued, QueuedAtHeight = 600, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = 100 });
                await Apply(3_000);
                var set = ValidatorSeats.SetAt(3_000)!;
                string? Kept(Seat s) => set.MemberAddresses![set.Members.IndexOf(s.Address)];
                Assert.Equal("8.8.8.8", Kept(_seats[0]));
                Assert.Equal(SeatState.Queued, StateOf(queued));
                Assert.Equal("9.9.9.9", Kept(_seats[1]));                                          // its newest that names one
                Assert.Null(Kept(never));                                                          // before those blocks
                await Through(3_540);
                Assert.Equal(_seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), Draw(3_600).Ranked.OrderBy(a => a, StringComparer.Ordinal));

                ValidatorSeats.NoteSignOfLife(queued.Address, 3_550);                              // as a carried vote does (Finality.Apply)
                await Through(3_600);
                set = ValidatorSeats.SetAt(3_600)!;
                Assert.Equal("7.7.7.7", Kept(queued));
            }
            finally { Globals.SeatSignOfLifeBlocks = counts; }
        }

        /// <summary>
        /// The change point that takes the first set suspends a seat that is away and named, and the block there carries a vote of it: a
        /// sign of life that brings it back into P without a heartbeat, a candidate at the address it announced before.
        /// </summary>
        [Fact]
        public async Task ASeatSuspendedAtTheFirstSet_AndBackByAVoteInThatBlock_IsACandidate()
        {
            var counts = Globals.SeatSignOfLifeBlocks;
            try
            {
                await Network(10, 2_650);
                Globals.SeatSignOfLifeBlocks = Globals.SeatSuspendBlocks;                          // as on mainnet and testnet
                var (here, away) = (_seats.Take(9).ToList(), _seats[9]);
                long source = 60;
                foreach (var target in new long[] { 116, 117, 176, 177, 236, 237 })
                {
                    await Carry(source, target, here);
                    source = target;
                }
                await Through(2_799);
                await Apply(2_800, here.Select(s => Life(s, rollCall: Naming(new[] { away }, 3_000))).ToArray());
                foreach (var target in new long[] { 296, 297 })
                {
                    await Carry(source, target, here);
                    source = target;
                }
                await Through(2_999);
                await Apply(3_000, VotesTx(new[] { Vote(away, source, 298) }, 3_000));
                Assert.True(ValidatorSeats.Row(away.Address) is { State: SeatState.Suspended, SuspendedAtHeight: 3_000, LastSignOfLifeHeight: 3_000 });
                await Through(3_600);
                Assert.Equal(SeatState.Seat, StateOf(away));
                var set = ValidatorSeats.SetAt(3_600)!;
                Assert.Equal("8.8.8.8", set.MemberAddresses![set.Members.IndexOf(away.Address)]);
                await Through(4_140);
                Assert.Contains(away.Address, Draw(4_200).Ranked);
            }
            finally { Globals.SeatSignOfLifeBlocks = counts; }
        }

        /// <summary>
        /// One that is not in P yet when the first set is taken has the address it announced before the height too, though it sends no
        /// heartbeat before it enters: whether it waited in the queue then, or its stake was not aged yet.
        /// </summary>
        [Theory]
        [InlineData(SeatState.Queued)]
        [InlineData(SeatState.Out)]
        public async Task ASeatThatEntersAfterTheFirstSet_KeepsTheAddressItAnnouncedBefore(SeatState then)
        {
            var age = Globals.SeatAgeBlocks;
            try
            {
                await Network(10, 1_200);
                if (then == SeatState.Out) Globals.SeatAgeBlocks = 1_500;
                await Through(1_199);
                var two = _seats.Take(then == SeatState.Queued ? 2 : 1).ToList();                  // one enters at a time: of two in the queue one waits on
                foreach (var s in two)
                {
                    var row = SeatRows.FindById(s.Address);
                    (row.State, row.QueuedAtHeight, row.LastSignOfLifeHeight) = (then, 1_190, 1_190);
                    SeatRows.Update(row);
                }
                await Apply(1_200);
                var waits = two.Single(s => StateOf(s) == then);
                await Through(1_800);
                Assert.Equal(SeatState.Seat, StateOf(waits));
                var set = ValidatorSeats.SetAt(Globals.LastBlock.Height)!;
                Assert.Equal("8.8.8.8", set.MemberAddresses![set.Members.IndexOf(waits.Address)]);
            }
            finally { Globals.SeatAgeBlocks = age; }
        }

        /// <summary>From the height a seat in force at the epoch's anchor may produce, whatever blocks carried before it; a block below the height is judged as before, also in one epoch.</summary>
        [Fact]
        public async Task ASeatMayProduce_WhateverBlocksCarriedBeforeTheAnchor()
        {
            await Network(10, 3_000);
            await Through(1_800);
            Globals.VrfSeedHeight = 1_800;                                                         // anchored at 1,700; the seats registered at 601
            foreach (var s in _seats)
            {
                Assert.Equal(VrfSeed.IneligibleReason, VrfSeed.Ineligibility(s.Address, 2_999));
                Assert.Null(VrfSeed.Ineligibility(s.Address, 3_000));
                Assert.Equal(VrfSeed.IneligibleReason, VrfSeed.Ineligibility(s.Address, 2_999));
            }
            Assert.Equal(VrfSeed.IneligibleReason, VrfSeed.Ineligibility(NewSeat().Address, 3_000));

            // Asked while the seats cannot be read (the state is being restored), what it says is not kept.
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var kept = sets.FindAll().ToList();
            VrfSeed.ClearCacheForTests();
            sets.DeleteAll();
            Assert.Equal(VrfSeed.IneligibleReason, VrfSeed.Ineligibility(_seats[0].Address, 3_000));
            foreach (var row in kept) sets.Upsert(row);
            Assert.Null(VrfSeed.Ineligibility(_seats[0].Address, 3_000));
        }

        /// <summary>The producers of an epoch are read once, also those of one anchored at the seats' first change point, where no set is in force yet.</summary>
        [Theory]
        [InlineData(700)]
        [InlineData(800)]
        public async Task TheProducersOfAnEpoch_AreReadOnce(long epochStart)
        {
            await Network(10, Start);
            await Through(860);
            Globals.VrfSeedHeight = epochStart;                                                    // anchored 100 blocks before
            VrfSeed.ClearCacheForTests();
            var prior = VrfSeed.ActiveAt;
            var reads = 0;
            VrfSeed.ActiveAt = h => { reads++; return prior(h); };
            try { foreach (var s in _seats) VrfSeed.Ineligibility(s.Address, epochStart + 50); }
            finally { VrfSeed.ActiveAt = prior; }
            Assert.Equal(1, reads);
        }
    }
}
