using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The electors as nodes of their own, each with the records it holds and with what it has seen ratified: whether they find a committee
    /// that never begins rests on what each of them was told, and on the records its members signed and no block carries.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>What one elector's node holds: its records, its last survey, what it has seen ratified, and when it took the seeds' reset and signed rung 0.</summary>
        private sealed class OwnNode
        {
            public List<CasterMembershipRecord> Records = new();
            public object? Survey;
            public object? Reset;
            public object? Signed;
            public List<CasterMembershipStore.ElectionSignMark>? Marks;
            public Dictionary<string, List<DictionaryEntry>> Seen = new();
        }

        private readonly Dictionary<int, OwnNode> _own = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int Seat, string Json)> _announced = new();
        private long _stood;
        /// <summary>How long the chain had stood when the node of a seat started again: its own clock counts from there.</summary>
        private readonly Dictionary<int, long> _startedAgain = new();
        private int _sent;
        private readonly HashSet<int> _off = new();
        private Func<int, bool> _casts = _ => true;
        /// <summary>What a seat's node answers to a path and its query instead of what it would; null where it answers as it would.</summary>
        private Func<int, string, string, HttpResponseMessage?>? _answers;

        private static readonly FieldInfo ResetHere = typeof(VreeElection).GetField("_resetTaken", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly FieldInfo ReachedHere = typeof(VreeElection).GetField("_reached", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly FieldInfo SignedHere = typeof(VreeElection).GetField("_firstRungSigned", BindingFlags.NonPublic | BindingFlags.Static)!;
        /// <summary>Whether each node also has its own marks of what it signed. Else they share them, as they sign the same.</summary>
        private bool _ownMarks;
        private static LiteDB.ILiteCollection<CasterMembershipStore.ElectionSignMark> MarksHere() => DbContext.DB_Config!.GetCollection<CasterMembershipStore.ElectionSignMark>("rsrv_vree_signed");
        private static IDictionary SeenHere(string name) => (IDictionary)typeof(VreeElection).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        /// <summary>This node saw the election at this time.</summary>
        private static void SeenRatified(CasterMembershipRecord record, long at)
        {
            SeenHere("_ratifiedSeen")[record.EpochHash.ToLowerInvariant()] = at;
            var rung = SeenHere("_ratifiedNoted")[record.RecordHash.ToLowerInvariant()]!;
            rung.GetType().GetProperty("At")!.SetValue(rung, at);
        }

        private OwnNode Here() => new()
        {
            Records = CasterMembershipStore.GetSince(-1), Survey = VreeField("_survey").GetValue(null), Reset = ResetHere.GetValue(null), Signed = SignedHere.GetValue(null),
            Marks = _ownMarks ? MarksHere().FindAll().ToList() : null,
            Seen = new[] { "_ratifiedSeen", "_ratifiedNoted", "_toPassOn" }.ToDictionary(n => n, n => SeenHere(n).Keys.Cast<object>().Select(k => new DictionaryEntry(k, SeenHere(n)[k])).ToList()),
        };

        private static void Become(OwnNode node)
        {
            if (node.Marks != null)
            {
                MarksHere().DeleteAll();
                foreach (var mark in node.Marks) MarksHere().Insert(mark.Id, mark);
            }
            if (!CasterMembershipStore.GetSince(-1).Select(r => r.RecordHash).SequenceEqual(node.Records.Select(r => r.RecordHash)))
            {
                var rows = DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership");
                DbContext.DB_Config.BeginTrans();
                rows.DeleteAll();
                foreach (var r in node.Records) rows.Insert(r.RecordSeq, r);
                DbContext.DB_Config.Commit();
                CasterMembershipStore.InvalidateCache();
            }
            VreeField("_survey").SetValue(null, node.Survey);
            ResetHere.SetValue(null, node.Reset);
            SignedHere.SetValue(null, node.Signed);
            ((IDictionary)VreeField("_collected").GetValue(null)!).Clear();                          // what another node was told
            foreach (var (name, entries) in node.Seen)
            {
                SeenHere(name).Clear();
                foreach (var e in entries) SeenHere(name)[e.Key] = e.Value;
            }
        }

        /// <summary>Runs <paramref name="act"/> on the node of this seat, which keeps what it did there.</summary>
        private async Task At(int seat, Func<Task> act)
        {
            var (other, key, address) = (Here(), VreeService.LocalKey, Globals.ValidatorAddress);
            var s = _seats[seat];
            Become(_own[seat]);
            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (s.Address, s.Key, s.Pub), s.Address);
            var (added, reached) = (Globals.LastBlockAddedTimestamp, ReachedHere.GetValue(null));
            if (_startedAgain.TryGetValue(seat, out var since))
            {
                ReachedHere.SetValue(null, null);
                Globals.LastBlockAddedTimestamp = Globals.LastBlock.Timestamp + since;
            }
            try
            {
                await act();
                _own[seat] = Here();
            }
            finally
            {
                Become(other);
                (VreeService.LocalKey, Globals.ValidatorAddress) = (key, address);
                if (_startedAgain.ContainsKey(seat))
                {
                    ReachedHere.SetValue(null, reached);
                    Globals.LastBlockAddedTimestamp = added;
                }
            }
        }

        /// <summary>
        /// The seats' nodes over HTTP, through the validator API's host. All say that they cast at this tip (or what <see cref="_casts"/> gives), and that is all the silent ones say. An
        /// announced record waits in <see cref="_announced"/>, so nothing changes a node while another one is at work.
        /// </summary>
        private sealed class OwnNodes : DelegatingHandler
        {
            private readonly SeatRollCallTests _net;
            private readonly HashSet<int> _silent;
            private readonly SemaphoreSlim _one = new(1);
            public OwnNodes(SeatRollCallTests net, HttpMessageHandler host, HashSet<int> silent) : base(host) => (_net, _silent) = (net, silent);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var seat = Enumerable.Range(0, _net._seats.Count).First(i => AddressOf(i) == request.RequestUri!.Host);
                var path = request.RequestUri!.AbsolutePath.Replace("/valapi/validator/", "");
                if (_net._off.Contains(seat)) throw new HttpRequestException("off");
                if (_net._answers?.Invoke(seat, path, request.RequestUri.Query) is { } instead) return instead;
                HttpResponseMessage Says(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
                if (path == "AnnounceMembershipRecord")
                {
                    Interlocked.Increment(ref _net._sent);
                    _net._announced.Enqueue((seat, await request.Content!.ReadAsStringAsync(cancel)));
                    return Says("Appended");
                }
                if (path == "Health")
                {
                    var elected = _net._own.TryGetValue(seat, out var own) ? own.Records.LastOrDefault(r => VreeElection.ElectionNotStarted(r, Globals.LastBlock.Height)) : null;
                    return Says(JsonConvert.SerializeObject(new { Globals.LastBlock.Height, TipHash = Globals.LastBlock.Hash, Casting = _net._casts(seat), ElectionHeld = elected?.RecordHash ?? "" }));
                }
                if (_silent.Contains(seat)) throw new HttpRequestException("no answer");
                if (path.StartsWith("GetMembershipRecord/"))
                {
                    var held = _net._own.TryGetValue(seat, out var node) ? node.Records : new();
                    return Says(JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = held.Count == 0 ? -1 : held.Max(r => r.RecordSeq), Records = held.Where(r => r.RecordSeq > long.Parse(path[20..])).ToList() }));
                }
                if (!path.StartsWith("GetElectionSignature/")) return Says("0");
                await _one.WaitAsync(cancel);
                try
                {
                    HttpResponseMessage? reply = null;
                    await _net.At(seat, async () => reply = await base.SendAsync(request, cancel));
                    return reply!;
                }
                finally { _one.Release(); }
            }
        }

        /// <summary>Every seat starts from what this node holds, and the tip has stood for <paramref name="stood"/> seconds.</summary>
        private void EachItsOwn(long stood)
        {
            for (var i = 0; i < _seats.Count; i++) _own[i] = Here();
            StoodFor(stood);
        }

        /// <summary>What the electors asked each other for a rung, and the marks each gave, are this much longer ago. Both are kept by node.</summary>
        private static void AskedEarlier(long seconds)
        {
            foreach (var views in ((IDictionary)VreeField("_electorViews").GetValue(null)!).Values) views!.GetType().GetField("At")!.SetValue(views, (long)views.GetType().GetField("At")!.GetValue(views)! - seconds);
            var marks = (System.Collections.Concurrent.ConcurrentDictionary<string, (long At, string Mark)>)VreeField("_marks").GetValue(null)!;
            foreach (var (rung, last) in marks.ToArray()) marks[rung] = (last.At - seconds, last.Mark);
        }

        private void StoodFor(long seconds)
        {
            var later = seconds - _stood;
            AskedEarlier(later);
            foreach (var seen in _own.Values.Select(n => n.Seen))
            {
                seen["_ratifiedSeen"] = seen["_ratifiedSeen"].Select(e => new DictionaryEntry(e.Key, (long)e.Value! - later)).ToList();
                foreach (var rung in seen["_ratifiedNoted"].Select(e => e.Value!)) rung.GetType().GetProperty("At")!.SetValue(rung, (long)rung.GetType().GetProperty("At")!.GetValue(rung)! - later);
            }
            foreach (var taken in _own.Values.Select(n => n.Reset).Where(t => t != null).Distinct())
            {
                foreach (var at in new[] { "First", "Last" }.Select(name => taken!.GetType().GetProperty(name)!)) at.SetValue(taken, (long)at.GetValue(taken)! - later);
                if (taken!.GetType().GetProperty("Again") is { } again && again.GetValue(taken) is ValueTuple<string, long> since) again.SetValue(taken, (since.Item1, since.Item2 - later));
            }
            foreach (var signed in _own.Values.Select(n => n.Signed).Where(s => s != null).Distinct()) signed!.GetType().GetProperty("At")!.SetValue(signed, (long)signed.GetType().GetProperty("At")!.GetValue(signed)! - later);
            Globals.LastBlock.Timestamp = TimeUtil.GetTime() - seconds;
            Stands(seconds);
            _stood = seconds;
        }

        /// <summary>
        /// Every elector surveys and takes its turn of the loop, every twenty seconds of the stall from <paramref name="from"/> to <paramref name="to"/>, until
        /// one of them has another rung ratified, whether it has a place in it or not. It tells those <paramref name="told"/> lets it tell; what a node passes on in a survey gets to
        /// everyone. Those of <paramref name="silent"/> do nothing, and those of <see cref="_off"/> do not answer either. The record and when it was, null without one.
        /// </summary>
        private async Task<(CasterMembershipRecord Record, long At)?> NextElected(long from, long to, Func<int, bool>? told = null, params int[] silent)
        {
            var known = _own.Values.SelectMany(n => n.Records.Select(r => r.RecordHash).Concat(n.Seen["_ratifiedNoted"].Select(e => (string)e.Key))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            (CasterMembershipRecord, long)? next = null;
            await OverHttp(silent, async host =>
            {
                TurnOf(9, second: 200);                                                              // all stand on one block: no turns
                for (var stood = from; stood <= to && next == null; stood += 20)
                {
                    StoodFor(stood);
                    CasterMembershipRecord? elected = null;
                    var active = Enumerable.Range(5, _seats.Count - 5).Except(silent).Except(_off).ToList();
                    foreach (var i in active) await At(i, () => VreeService.RunSurveyAsync(VreeService.CurrentView()!));
                    await Deliver(host, _ => true);
                    foreach (var i in active.TakeWhile(_ => elected == null))
                        await At(i, async () =>
                        {
                            await VreeService.TickAsync();
                            elected = CasterMembershipStore.GetSince(-1).Concat(_announced.Select(a => JsonConvert.DeserializeObject<CasterMembershipRecord>(a.Json)!))
                                .FirstOrDefault(r => VreeElection.IsElectionRecord(r) && !known.Contains(r.RecordHash));
                        });
                    await Deliver(host, told ?? (_ => true));
                    if (elected != null) next = (elected, stood);
                }
            });
            return next;
        }

        /// <summary>Runs <paramref name="act"/> while the seats' nodes talk to each other over HTTP, all but those of <paramref name="silent"/>.</summary>
        private async Task OverHttp(int[] silent, Func<Microsoft.AspNetCore.TestHost.TestServer, Task> act)
        {
            using var host = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            using var nodes = new OwnNodes(this, host.CreateHandler(), silent.ToHashSet());
            var (handler, factory, get) = (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, VreeService.HttpGet);
            (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, VreeService.HttpGet) = (nodes, new ClientsOf(nodes), _priorVree.Item2);
            try { await act(host); }
            finally { (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, VreeService.HttpGet) = (handler, factory, get); }
        }

        /// <summary>The records announced meanwhile get to the nodes of the seats of <paramref name="to"/>, over HTTP; the others lose them.</summary>
        private async Task Deliver(Microsoft.AspNetCore.TestHost.TestServer host, Func<int, bool> to)
        {
            var once = new HashSet<(int, string)>();
            while (_announced.TryDequeue(out var a))
                if (once.Add(a) && to(a.Seat))
                    await At(a.Seat, async () =>
                    {
                        using var content = new StringContent(a.Json, Encoding.UTF8, "application/json");
                        using var client = host.CreateClient();
                        using var reply = await client.PostAsync("/valapi/validator/AnnounceMembershipRecord", content);
                    });
        }

        /// <summary>A record <paramref name="signers"/> signed on top of <paramref name="below"/>.</summary>
        private static CasterMembershipRecord SignedOver(CasterMembershipRecord below, string changeType, long effective, IEnumerable<Seat> signers, int without = 0)
        {
            var record = new CasterMembershipRecord
            {
                RecordSeq = below.RecordSeq + 1, EffectiveFromHeight = effective, PrevRecordHash = below.RecordHash, ChangeType = changeType, SchemeVersion = VreeElection.SchemeVersionV1,
                HoldSeconds = changeType == VreeElection.MaintenanceHoldChangeType ? VreeElection.MaxHoldSeconds : 0, Casters = below.Casters.Take(below.Casters.Count - without).ToList(),
                ChangedAddress = without > 0 ? below.Casters[^1].Address : "",
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            var payload = CasterMembershipStore.CanonicalPayload(record);
            record.Signatures = signers.Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
            return record;
        }

        private IEnumerable<CasterMembershipRecord?> HeldBy(IEnumerable<int> seats, long seq) => seats.Select(i => _own[i].Records.FirstOrDefault(r => r.RecordSeq == seq));

        /// <summary>
        /// The network with its committee stopped at 700 for ten minutes (or <paramref name="stood"/> seconds), after it signed <paramref name="pending"/> that no block carries, and each
        /// elector a node of its own. The candidates in rank order.
        /// </summary>
        private Task<List<string>> StoppedCommittee(params string[] pending) => StoppedCommittee(15, 610, pending);

        private async Task<List<string>> StoppedCommittee(int electors, long stood, params string[] pending)
        {
            await NetworkThatEndsTerms(seats: electors + 5);
            Globals.VreeRungReplaceHeight = Globals.MembershipUncarriedReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest);
            for (var i = 0; i < pending.Length; i++) Pending(pending[i], 701 + i, holdSeconds: 60);
            TipMade(stood);
            Stands(stood);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            Assert.Equal(electors, ranked.Count);
            EachItsOwn(stood);
            return ranked;
        }

        private int Place(List<string> ranked, int rank) => _seats.FindIndex(s => s.Address == ranked[rank]);
        private static IEnumerable<string> Seated(CasterMembershipRecord record) => record.Casters.Select(c => c.Address).OrderBy(a => a);

        /// <summary>
        /// Those elected never begin. Nobody is elected meanwhile, nor they again. Ten minutes after the electors saw them elected others are: that record and
        /// when it was.
        /// </summary>
        private async Task<(CasterMembershipRecord Record, long At)> ReplacedAfter((CasterMembershipRecord Record, long At) elected)
        {
            foreach (var at in new[] { 200, 500 })                                                     // the clock runs on while the test does
                Assert.Null(await NextElected(elected.At + at, elected.At + at));
            var next = await NextElected(elected.At + 610, elected.At + 700);
            Assert.True(next != null, $"nobody replaced those elected at {elected.At}");
            Assert.NotEqual(Seated(elected.Record), Seated(next!.Value.Record));
            return next.Value;
        }

        /// <summary>
        /// Two elected committees in a row say that they are casting and never begin. After each the electors ratify the next five of the ranking, whatever the
        /// first committee signed before it stopped that no block carries. The members of neither come back.
        /// </summary>
        [Theory]
        [InlineData()]
        [InlineData(VreeElection.MaintenanceHoldChangeType)]
        [InlineData("Demotion")]
        [InlineData("Demotion", "Demotion")]
        public async Task ElectedCommitteesThatNeverBegin_AreReplaced_ByElectorsWithRecordsOfTheirOwn(params string[] pending)
        {
            var ranked = await StoppedCommittee(pending);
            var elected = (await NextElected(610, 610))!.Value;
            for (var turn = 0; ; turn++)
            {
                Assert.Equal(ranked.Skip(turn * 5).Take(5).OrderBy(a => a), Seated(elected.Record));
                if (turn == 2) break;
                elected = await ReplacedAfter(elected);
            }
            CasterMembershipRecord record = elected.Record;
            await At(Place(ranked, 2), async () =>
            {
                var (taken, step) = await Takes(RealBlock(MembersOf(record), record));
                Assert.True(taken, step);
            });
        }

        /// <summary>
        /// The first five are elected, and three of them sign more records on top of their election without beginning, holds of an hour among them: every elector
        /// takes those. The next five are elected all the same. Meanwhile an elector acknowledges the tip to the ones elected, as they need it to begin.
        /// </summary>
        [Theory]
        [InlineData("Demotion", 1)]
        [InlineData(VreeElection.MaintenanceHoldChangeType, 1)]
        [InlineData(VreeElection.MaintenanceHoldChangeType, 66)]
        public async Task WhatAnElectedCommitteeSignsBeforeItBegins_KeepsNobodyFromReplacingIt(string signed, int times)
        {
            var ranked = await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value;
            var over = new List<CasterMembershipRecord> { elected.Record };
            for (var i = 0; i < times; i++) over.Add(SignedOver(over[^1], signed, 702 + i, MembersOf(elected.Record).Take(3), without: signed == "Demotion" ? 1 : 0));
            using (var host = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>()))
            {
                foreach (var record in over.Skip(1))
                    foreach (var seat in times > 1 ? new[] { Place(ranked, 7) } : Enumerable.Range(5, 15)) _announced.Enqueue((seat, JsonConvert.SerializeObject(record)));
                await Deliver(host, _ => true);
            }
            Assert.Equal(over[^1].RecordHash, _own[Place(ranked, 7)].Records[^1].RecordHash);
            if (times > 1) foreach (var seat in Enumerable.Range(5, 15)) _own[seat].Records = _own[Place(ranked, 7)].Records.ToList();
            await At(Place(ranked, 7), () => { Assert.Equal(elected.Record.RecordHash, CasterMembershipStore.HeldElection()!.RecordHash); return Task.CompletedTask; }); // what the seeds' reset takes the place of
            await At(Place(ranked, 7), async () =>
            {
                VreeField("_lastSignedUnix").SetValue(null, TimeUtil.GetTime());
                var probe = ProbeOf(Office, Globals.LastBlock);
                probe.Prober = elected.Record.Casters[0].Address;
                var answer = await VreeService.AnswerProbeAsync(probe, null);
                Assert.Equal((true, ""), (answer.Ack, answer.Reason));
            });
            var next = await ReplacedAfter(elected);
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(next.Record));
        }

        /// <summary>
        /// The one that collects an election tells it to five electors only, none with a place in it, and says nothing any more. Those five sign nothing for a while,
        /// so the other members cannot collect it either. A minute later they hold it and every elector knows of it, also those that hold records of the last
        /// committee no block carries, or an earlier election that never began.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(false, "Demotion")]
        [InlineData(false, "Demotion", "Demotion")]
        [InlineData(true)]
        public async Task AnElectionToldToAFewElectors_GetsToAllOfThem(bool later, params string[] pending)
        {
            var ranked = await StoppedCommittee(pending);
            var five = Enumerable.Range(10, 5).Select(rank => Place(ranked, rank)).ToHashSet();
            var (record, at) = (await NextElected(610, 610, told: seat => later || five.Contains(seat)))!.Value;
            if (later)
            {
                Assert.Null(await NextElected(630, 630));
                (record, at) = (await NextElected(1_290, 1_290, told: five.Contains))!.Value;
            }
            var collector = record.Rung > 0 ? Place(ranked, ranked.IndexOf(VreeElection.CollectorOf(ranked, record.Rung)!))
                : _own.Single(n => !five.Contains(n.Key) && n.Value.Records.Any(r => r.RecordHash == record.RecordHash)).Key;
            Assert.DoesNotContain(collector, five);
            Assert.Null(await NextElected(at + 20, at + 60, silent: collector));
            var others = Enumerable.Range(5, 15).Where(i => i != collector).ToList();
            var members = MembersOf(record).Select(s => _seats.IndexOf(s)).Where(i => i != collector).ToList();
            Assert.All(HeldBy(later ? members : others, record.RecordSeq), held => Assert.Equal(Seated(record), Seated(held!)));       // it may have collected two rungs at once
            Assert.All(others, i => Assert.Contains(record.RecordHash.ToLowerInvariant(), _own[i].Seen["_ratifiedNoted"].Select(e => (string)e.Key)));
        }

        /// <summary>
        /// An elector that was off when the election was announced learns of it at its next survey, from the few electors it asks: also when it holds two records
        /// no block carries, and when it holds none and the last committee answers it with its own, or two rungs of the election were ratified meanwhile.
        /// </summary>
        [Theory]
        [InlineData("holds two of them")]
        [InlineData("is told the committee's by its members")]
        [InlineData("is told two rungs")]
        public async Task AnElectorThatWasOff_LearnsOfTheElection(string elector)
        {
            var ranked = await StoppedCommittee(elector == "holds two of them" ? new[] { "Demotion", "Demotion" } : Array.Empty<string>());
            var off = Place(ranked, 12);
            var before = _own[off];
            var elected = (await NextElected(610, 610))!.Value;
            Assert.Null(await NextElected(elected.At + 20, elected.At + 40));                        // everyone else has it, and nobody passes it on any more
            if (elector == "is told the committee's by its members")
                foreach (var i in Enumerable.Range(0, 5)) _own[i].Records = before.Records.Append(SignedOver(before.Records[^1], "Demotion", 701, Office, without: 1)).ToList();
            if (elector == "is told two rungs")
            {
                var (rung, replaced) = (VreeService.CurrentView()!.Build(5, ranked.Take(5).ToList()), ranked.Take(5).ToList());
                Assert.Equal(replaced, rung.Replaced);
                var payload = CasterMembershipStore.CanonicalPayload(rung);
                rung.Signatures = Outside.OrderBy(s => s.Address, StringComparer.Ordinal).Take(10).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
                foreach (var rank in Enumerable.Range(5, 5)) _own[Place(ranked, rank)].Records = before.Records.Append(rung).ToList();
            }
            _own[off] = before;
            Assert.Null(await NextElected(elected.At + 60, elected.At + 60));
            var held = _own[off].Records.Single(r => r.RecordSeq == elected.Record.RecordSeq);
            Assert.Equal((VreeElection.EmergencyElectionChangeType, elected.Record.EpochHash), (held.ChangeType, held.EpochHash));
            Assert.Equal(elector == "is told two rungs" ? 2 : 1, _own[off].Seen["_ratifiedNoted"].Count);
            if (elector != "is told two rungs") Assert.Equal(elected.Record.RecordHash, _own[off].Records[^1].RecordHash);
        }

        /// <summary>
        /// The next committee was elected for the end of the term, and three of its members signed a demotion over that before it takes over. The committee in office
        /// stops just before. The electors elect another there, and its members hold that election.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACommitteeThatStopsBeforeTheHandover_IsReplaced_WhateverTheNextOneSigned(bool signed)
        {
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Globals.MembershipUncarriedReplaceHeight = Start;
            DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow { TermStartHeight = 1_200, CommittedAtHeight = 1, BitcoinHeight = 1, Seed = Hex(77), SeedFixedAtHeight = 1_140 });
            await RunCommittee(1_150, _ => _seats, Honest);
            TipMade(12);
            await Turn(new(), Array.Empty<Block>(), signs: true);
            var next = CasterMembershipStore.GetCurrent()!;
            Assert.Equal((VreeElection.ScheduledRotationChangeType, 1_212L), (next.ChangeType, next.EffectiveFromHeight));
            if (signed) Assert.True(CasterMembershipStore.TryAppend(SignedOver(next, "Demotion", 1_213, MembersOf(next).Take(3), without: 1), out var why), why);
            await RunCommittee(1_160, _ => _seats, Honest);
            TipMade(610);
            Stands(610);
            EachItsOwn(610);
            var elected = await NextElected(610, 700);
            Assert.Equal((VreeElection.EmergencyElectionChangeType, 1_161L, next.RecordSeq), (elected?.Record.ChangeType, elected?.Record.EffectiveFromHeight ?? 0, elected?.Record.RecordSeq ?? 0));
            await NextElected(elected!.Value.At + 20, elected.Value.At + 40);
            var members = MembersOf(elected.Value.Record).Select(s => _seats.IndexOf(s)).ToList();
            Assert.All(HeldBy(members, next.RecordSeq), held => Assert.Equal(elected.Value.Record.RecordHash, held!.RecordHash));
        }

        /// <summary>
        /// The electors ratified an election, and then the committee's own next block came after all. Neither that election nor what its members signed over it
        /// keeps the next election out, when that committee stops for good. The caster list is the committee's again meanwhile.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task AnElectionTheChainWentOnWithout_KeepsNoLaterOneOut(bool member, bool signedOver)
        {
            await NetworkThatEndsTerms(seats: 20);
            Globals.VreeRungReplaceHeight = Globals.MembershipUncarriedReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest);
            var (first, refused) = ElectedAtTheTip(Outside, 700);
            Assert.True(first != null, string.Join(" | ", refused));
            var self = Outside.First(s => MembersOf(first!).Contains(s) == member);
            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (self.Address, self.Key, self.Pub), self.Address);
            Assert.True(CasterMembershipStore.TryAppend(first!, out var why), why);
            if (signedOver) Assert.True(CasterMembershipStore.TryAppend(SignedOver(first!, VreeElection.MaintenanceHoldChangeType, 702, MembersOf(first!).Take(3)), out why), why);
            CasterMembershipService.ReconcileBlockCastersToRecord(first!);

            var (taken, step) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 650));
            Assert.True(taken, step);
            Assert.Equal(Office.Select(s => s.Address).OrderBy(a => a), Globals.BlockCasters.Select(c => c.ValidatorAddress!).OrderBy(a => a));
            var (next, none) = ElectedAtTheTip(Outside, 700);
            Assert.True(next != null, string.Join(" | ", none));
            Assert.Equal(first!.RecordSeq, next!.RecordSeq);
            Assert.True(CasterMembershipStore.TryAppend(next, out why), why);
            Assert.Equal(next.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }
    }
}
