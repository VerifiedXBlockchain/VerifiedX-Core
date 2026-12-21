using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement of the block path. A block carries one election record (Block.MembershipRecord; a run carries no
    /// election), and judging it (VreeElection.JudgeCarried) verifies its signatures and shows each to the evidence watcher.
    /// The record here ratifies with every signature it needs (342 at 512 electors), and the store is full, all of it one
    /// other elector's texts. Two cases:
    /// <list type="bullet">
    /// <item>No signer's text is held: every signature's text takes the place of one of that elector's.</item>
    /// <item>Every signer's lone text is already held (kept on an undecided reading, holding no room, as on a restarted
    /// node): every signature runs the ratify path, and the epoch's room rises.</item>
    /// </list>
    /// The large cases use rows of a realistic size (each row's record names 256 casters, SlashingEvidence.MaxRecordCasters).
    /// The carried record itself is the harness's election record, the size its committee gives.
    ///
    /// The small cases run in the normal suite (the harness's electorate, a 512-row store). The large cases, 512 electors
    /// against 36,864 rows (the store's ceiling), are a measurement and run only when asked: set VFX_TIMING=1.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        [Fact]
        public Task JudgingACarriedRecord_InAFullStore_Small() => JudgeACarriedRecordInAFullStore(electors: 0, rows: 512, floor: 64, heldFirst: false);

        [Fact]
        public Task JudgingACarriedRecord_WhoseSignersTextsAreHeld_Small() => JudgeACarriedRecordInAFullStore(electors: 0, rows: 512, floor: 64, heldFirst: true);

        [Fact]
        public Task JudgingACarriedRecord_InAFullStore_512Electors_AtTheCeiling()
        {
            if (Environment.GetEnvironmentVariable("VFX_TIMING") != "1") return Task.CompletedTask;
            return JudgeACarriedRecordInAFullStore(electors: 512, rows: 36_864, floor: null, heldFirst: false, realisticRows: true);
        }

        [Fact]
        public Task JudgingACarriedRecord_WhoseSignersTextsAreHeld_512Electors_AtTheCeiling()
        {
            if (Environment.GetEnvironmentVariable("VFX_TIMING") != "1") return Task.CompletedTask;
            return JudgeACarriedRecordInAFullStore(electors: 512, rows: 36_864, floor: null, heldFirst: true, realisticRows: true);
        }

        /// <param name="electors">The electorate to make up with bonded validators (0: the harness's own).</param>
        /// <param name="rows">The store's rows, all of one elector, in epochs whose room adds up to the rows less the carried epoch's.</param>
        /// <param name="heldFirst">Every signer's lone text for the record is kept first, on a restarted node, at a block the chain moved through.</param>
        /// <param name="realisticRows">The heavy elector's rows hold a record naming 256 casters (otherwise a stub).</param>
        private async Task JudgeACarriedRecordInAFullStore(int electors, int rows, int? floor, bool heldFirst, bool realisticRows = false)
        {
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            var own = VrfSeed.ActiveAt;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(new[] { 1L, 400L }).Concat(Ordinary(4)));
                ElectionsFrom(start + 10);
                // At the short stall's block, or (texts held first) at one the chain moved through, so each lone text is undecided.
                var effective = heldFirst ? start + 14 : Tip - 5;
                var extra = new List<V>();
                if (electors > 0)
                {
                    VrfSeed.ActiveAt = h => own(h).Concat(extra.Select((v, i) => new VerifiedXCore.Bitcoin.Models.VBTCValidator
                        { ValidatorAddress = v.Address, IPAddress = $"10.{1 + i / 250}.{1 + i % 250}.1", RegistrationBlockHeight = 1, IsActive = true })).ToList();
                    for (var round = 0; round < 8; round++)
                    {
                        VreeElection.ClearCachesForTests();
                        var short_ = electors - EpochOf(effective).Electors.Count;
                        if (short_ <= 0) break;
                        var more = Enumerable.Range(0, short_).Select(_ => NewKey()).ToList();
                        foreach (var v in more) Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1 });
                        extra.AddRange(more);
                    }
                    VreeElection.ClearCachesForTests();
                }
                var epoch = EpochOf(effective);
                if (electors > 0) Assert.Equal(electors, epoch.Electors.Count);
                var all = Signers.Concat(Casters).Concat(extra).Where(v => epoch.Electors.ContainsKey(v.Address)).GroupBy(v => v.Address).Select(g => g.First()).ToList();
                var heavy = all.Last();
                var signers = all.Where(v => v.Address != heavy.Address && v.Address != Signers[0].Address).Take(epoch.RatifyNeeded).ToList();
                Assert.Equal(epoch.RatifyNeeded, signers.Count);
                var unsigned = Passing(effective, 1, 0);

                // The store: the heavy elector's rows, 64 to an epoch, their rooms adding up to the rows less the carried
                // epoch's room (the electorate at 8 rungs each), so that once the carried record's room is held the store is full.
                var carriedRoom = (long)epoch.Electors.Count * EvidenceWatcher.ElectionTextsPerElector;
                var epochs = rows / 64;
                var roomLeft = rows - carriedRoom;
                var body = "{}";
                if (realisticRows)
                {
                    var big = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(unsigned))!;
                    big.Signatures = new List<RecordSignature>();
                    big.Casters = Enumerable.Range(0, SlashingEvidence.MaxRecordCasters)
                        .Select(i => new CasterInfo { Address = "x" + Hash(90_000 + i)[..33], PeerIP = $"10.{i / 250}.{i % 250}.7", PublicKey = "04" + Hash(91_000 + i) + Hash(92_000 + i) }).ToList();
                    body = JsonConvert.SerializeObject(big);
                }
                var store = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
                var docs = new List<BsonDocument>(4_096);
                for (var e = 0; e < epochs; e++)
                {
                    var cap = e == 0 ? roomLeft - roomLeft / epochs * (epochs - 1) : roomLeft / epochs;
                    for (var rung = 0; rung < 64; rung++)
                    {
                        docs.Add(new BsonDocument
                        {
                            ["_id"] = $"{heavy.Address}|timing|{e}|{rung}", ["Signer"] = heavy.Address, ["EffectiveFromHeight"] = effective, ["Record"] = body,
                            ["Signature"] = "x", ["Payload"] = "x", ["Rung"] = rung, ["Ratified"] = false, ["Judged"] = true, ["Epoch"] = Hash(50_000 + e), ["EpochCap"] = cap,
                        });
                        if (docs.Count == docs.Capacity) { store.InsertBulk(docs); docs.Clear(); }
                    }
                }
                if (docs.Count > 0) store.InsertBulk(docs);
                EvidenceWatcher.ForgetForTests();   // as after a restart: the store is counted again on the first text
                Assert.Equal(rows, EvidenceWatcher.ElectionTextsHeldForTests());

                var payload = CasterMembershipStore.CanonicalPayload(unsigned);
                var signatures = signers.Select(v => new RecordSignature { SignerAddress = v.Address, Signature = SignatureService.CreateSignature(payload, v.Key, v.Pub) })
                    .OrderBy(x => x.SignerAddress, StringComparer.Ordinal).ToList();
                var prev = MembershipChain.ChainBefore(effective)!.Last();
                long setupMs = 0;
                VreeElection.CarriedVerdict verdict = default;
                await AsValidator(Signers[0], async () =>
                {
                    await Task.CompletedTask;
                    if (heldFirst)
                    {
                        // A restarted node, and each signer's lone text seen first (as from a copy of the record stripped of signatures).
                        StartupService.SetLastBlock();
                        var setup = Stopwatch.StartNew();
                        foreach (var s in signatures)
                        {
                            var lone = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(unsigned))!;
                            lone.Signatures = new List<RecordSignature> { s };
                            VreeElection.ContentRefusal(epoch, prev, lone);
                        }
                        setup.Stop();
                        setupMs = setup.ElapsedMilliseconds;
                        Assert.All(signers, v => Assert.Equal(1, DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection).Count(Query.EQ("Signer", v.Address))));
                    }
                    var record = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(unsigned))!;
                    record.Signatures = signatures;
                    var block = BlockchainData.GetBlockByHeight(effective)!;
                    block.MembershipRecord = record;
                    VreeElection.ClearCachesForTests();
                    var before = EvidenceWatcher.ElectionRowsReadForTests;
                    var clock = Stopwatch.StartNew();
                    verdict = VreeElection.JudgeCarried(block);
                    clock.Stop();
                    Console.WriteLine($"[timing] JudgeCarried{(heldFirst ? " (every signer's lone text held)" : " (first text after a restart: the store counted from every row)")}: {epoch.Electors.Count} electors, {signers.Count} signatures, "
                        + $"{rows} rows held{(realisticRows ? $" of {body.Length:N0} bytes" : "")}: {clock.ElapsedMilliseconds} ms, {EvidenceWatcher.ElectionRowsReadForTests - before} rows read whole, verdict {verdict}"
                        + (heldFirst ? $"; seeing the lone texts first took {setupMs} ms" : ""));
                    if (!heldFirst)
                    {
                        // The same with the store's count held (any block but the first after a restart): another rung's record.
                        var next = Passing(effective, 2, 0);
                        var nextPayload = CasterMembershipStore.CanonicalPayload(next);
                        next.Signatures = signers.Select(v => new RecordSignature { SignerAddress = v.Address, Signature = SignatureService.CreateSignature(nextPayload, v.Key, v.Pub) })
                            .OrderBy(x => x.SignerAddress, StringComparer.Ordinal).ToList();
                        block.MembershipRecord = next;
                        VreeElection.ClearCachesForTests();
                        before = EvidenceWatcher.ElectionRowsReadForTests;
                        clock.Restart();
                        var nextVerdict = VreeElection.JudgeCarried(block);
                        clock.Stop();
                        Assert.Equal(VreeElection.CarriedVerdict.Valid, nextVerdict);
                        Console.WriteLine($"[timing] JudgeCarried (the store's count held): {epoch.Electors.Count} electors, {signers.Count} signatures, {rows} rows held: "
                            + $"{clock.ElapsedMilliseconds} ms, {EvidenceWatcher.ElectionRowsReadForTests - before} rows read whole, verdict {nextVerdict}");
                    }
                });
                Assert.Equal(VreeElection.CarriedVerdict.Valid, verdict);
                Assert.Equal(rows, EvidenceWatcher.ElectionTextsHeldForTests());
                Assert.Equal(signers.Count, signers.Count(v => DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection).Exists(Query.EQ("Signer", v.Address))));
            }
            finally
            {
                VrfSeed.ActiveAt = own;
                VreeElection.ClearCachesForTests();
                EvidenceWatcher.ElectionTextsFloorForTests = null;
                restore();
            }
        }
    }
}
