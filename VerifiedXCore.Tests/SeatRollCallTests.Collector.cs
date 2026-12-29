using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A later rung of an election can be any of many records, by the members it replaces, and an elector signs one of them. Its one collector says which: nobody else
    /// gets a signature, and what a dishonest collector has ratified holds up nobody.
    /// </summary>
    public partial class SeatRollCallTests
    {
        private Seat SeatAt(List<string> ranked, int rank) => _seats[Place(ranked, rank)];

        /// <summary>The signature by which this seat asks for signatures on this record.</summary>
        private static string AskedBy(Seat seat, CasterMembershipRecord record, long height = 700) =>
            SignatureService.CreateSignature(VreeService.AskMessage(height, record.RecordHash), seat.Key, seat.Pub);

        /// <summary>This rung with these members replaced, signed by ten electors: a record they ratified.</summary>
        private CasterMembershipRecord RatifiedRung(int rung, IEnumerable<string>? replaced = null)
        {
            var record = VreeService.CurrentView()!.Build(rung, replaced?.ToList() ?? new List<string>());
            var payload = CasterMembershipStore.CanonicalPayload(record);
            record.Signatures = Outside.OrderBy(s => s.Address, StringComparer.Ordinal).Take(10).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
            return record;
        }

        /// <summary>
        /// The first five are down, or were elected and never begin. Before each turn of the loop somebody asks every elector for its signature on every rung that is open, each
        /// with another list of replaced members, all found down: without a signature on the request, with one of its own, with one of an elector whose rung it is not, and
        /// with the collector's for another record. It gets none, and the next five are elected as soon as they are without it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheNextFiveAreElected_WhileSomebodyAsksEveryElectorFirst(bool off)
        {
            var ranked = await StoppedCommittee();
            var from = 610L;
            if (off) _off.UnionWith(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)));
            else
            {
                Assert.Equal(ranked.Take(5).OrderBy(a => a), Seated((await NextElected(610, 610))!.Value.Record));
                foreach (var at in new[] { 810, 1_110 }) Assert.Null(await NextElected(at, at));
                from = 1_230;
            }
            var lists = Enumerable.Range(1, 5).Select(n => string.Join(",", ranked.Take(n))).ToArray();
            var refusals = new List<string>();
            (CasterMembershipRecord Record, long At)? next = null;
            for (var stood = from; next == null && stood <= from + 180; stood += 20)
            {
                StoodFor(stood);
                foreach (var i in Enumerable.Range(5, 15).Except(_off))
                    await At(i, async () =>
                    {
                        var view = VreeService.CurrentView()!;
                        await SurveyAndSay(view);
                        foreach (var rung in Enumerable.Range(1, view.TimestampRung + 1))
                        {
                            var list = lists[(i + rung) % lists.Length];
                            var (record, other) = (view.Build(rung, list.Split(',')), view.Build(rung + 1, list.Split(',')));
                            var collector = _seats.Single(s => s.Address == view.CollectorOf(rung));
                            var elsewhere = _seats.Single(s => s.Address == view.CollectorOf(rung + 1));
                            foreach (var asked in new[] { null, "", "x.y", AskedBy(_seats[0], record), AskedBy(elsewhere, record), AskedBy(collector, other), AskedBy(collector, record, 699) })
                            {
                                var answer = Answered<VreeSignatureAnswer>(Api().GetElectionSignature(700, rung, list, asked));
                                Assert.Equal("", answer.Signature);
                                refusals.Add(answer.Refusal);
                            }
                        }
                    });
                next = await NextElected(stood, stood);
            }
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(next!.Value.Record));
            Assert.InRange(next.Value.At, from, from + 60);
            Assert.NotEmpty(refusals);
            Assert.All(refusals, refusal => Assert.StartsWith("rule 10", refusal));

            async Task SurveyAndSay(VreeElection.ElectionView view) => await OverHttp(Array.Empty<int>(), _ => VreeService.RunSurveyAsync(view));
        }

        /// <summary>
        /// An elector signs a later rung for the rung's collector, whatever others asked before, and gives the same signature again to anyone. Not another record of the rung,
        /// even for its collector: two would be proof against the elector.
        /// </summary>
        [Fact]
        public async Task AnElectorSignsALaterRung_ForItsCollector_AndOneRecordOnly()
        {
            var ranked = await StoppedCommittee();
            _off.UnionWith(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)));
            await OverHttp(Array.Empty<int>(), async _ => await At(Place(ranked, 7), async () =>
            {
                var view = VreeService.CurrentView()!;
                await VreeService.RunSurveyAsync(view);
                var (one, two) = (view.Build(5, ranked.Take(5).ToList()), view.Build(5, ranked.Take(4).ToList()));
                var collector = _seats.Single(s => s.Address == view.CollectorOf(5));
                VreeSignatureAnswer Asks(CasterMembershipRecord record, string? asked) =>
                    Answered<VreeSignatureAnswer>(Api().GetElectionSignature(700, 5, string.Join(",", record.Replaced), asked));

                var refused = Asks(two, null);
                Assert.StartsWith("rule 10", refused.Refusal);
                Assert.Equal(ranked.Take(5).OrderBy(a => a, StringComparer.Ordinal), refused.Down);    // this it tells anyone
                var signed = Asks(one, AskedBy(collector, one));
                Assert.True(SignatureService.VerifySignature(ranked[7], CasterMembershipStore.CanonicalPayload(one), signed.Signature), signed.Refusal);
                Assert.Equal(signed.Signature, Asks(one, null).Signature);
                Assert.StartsWith("rule 7", Asks(two, AskedBy(collector, two)).Refusal);
            }));
        }

        /// <summary>
        /// The first five were elected and never begin. When a rung is one of theirs to collect, that one has a rung ratified that replaces only the first of them, and so seats four
        /// of them and one more. They cannot begin, so no elector waits for them: the next five are elected with the next rung.
        /// </summary>
        [Fact]
        public async Task ThoseThatNeverBegan_ElectedAgainWithOneMore_HoldNobodyUp()
        {
            var ranked = await StoppedCommittee();
            Assert.Equal(ranked.Take(5).OrderBy(a => a), Seated((await NextElected(610, 610))!.Value.Record));
            foreach (var at in new[] { 810, 1_110 }) Assert.Null(await NextElected(at, at));

            StoodFor(1_225);
            var collector = Place(ranked, 4);
            CasterMembershipRecord? again = null;
            await OverHttp(Array.Empty<int>(), async host =>
            {
                foreach (var i in Enumerable.Range(5, 15)) await At(i, () => VreeService.RunSurveyAsync(VreeService.CurrentView()!));
                await At(collector, async () =>
                {
                    var view = VreeService.CurrentView()!;
                    Assert.Equal((15, ranked[4]), (view.ClockRung, view.CollectorOf(15)));
                    await VreeService.CollectRungAsync(view, 15, ranked[4], ranked.Take(1).ToList());
                    again = CasterMembershipStore.GetCurrent();
                });
                await Deliver(host, _ => true);
            });
            Assert.Equal((15, true), (again!.Rung, Seated(again).SequenceEqual(ranked.Skip(1).Take(5).OrderBy(a => a))));
            foreach (var i in Enumerable.Range(5, 15))
                await At(i, () =>
                {
                    Assert.True(VreeElection.SawRecord(again));
                    Assert.False(VreeElection.WithinRatifiedHold(CasterMembershipStore.HeldElection(), again.EpochHash, Utilities.TimeUtil.GetTime()));
                    return Task.CompletedTask;
                });

            var next = await NextElected(1_245, 1_425);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(next!.Value.Record));
            Assert.InRange(next.Value.At, 1_245, 1_325);
        }

        /// <summary>
        /// The first five were elected and never begin. When their time is up every elector is shown a rung that seats one of them and four others. It waits for those if the rung may just have
        /// been ratified, and not if it was collected long ago and kept back since: whoever keeps some could show the next each time the electors have waited for one.
        /// </summary>
        [Theory]
        [InlineData(15, true)]
        [InlineData(13, true)]
        [InlineData(12, false)]
        [InlineData(1, false)]
        public async Task ARungKeptBack_HoldsNobodyUp_WhenItIsShown(int rung, bool holds)
        {
            var ranked = await StoppedCommittee();
            Assert.Equal(ranked.Take(5).OrderBy(a => a), Seated((await NextElected(610, 610))!.Value.Record));
            foreach (var at in new[] { 810, 1_110 }) Assert.Null(await NextElected(at, at));

            StoodFor(1_225);
            var shown = RatifiedRung(rung, ranked.Skip(1).Take(4));
            await OverHttp(Array.Empty<int>(), async host =>
            {
                foreach (var i in Enumerable.Range(5, 15))
                {
                    await At(i, () => VreeService.RunSurveyAsync(VreeService.CurrentView()!));
                    _announced.Enqueue((i, Newtonsoft.Json.JsonConvert.SerializeObject(shown)));
                }
                await Deliver(host, _ => true);
            });
            var next = await NextElected(1_245, 1_365);
            Assert.Equal(!holds, next != null);
            if (!holds) Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(next!.Value.Record));
        }
    }
}
