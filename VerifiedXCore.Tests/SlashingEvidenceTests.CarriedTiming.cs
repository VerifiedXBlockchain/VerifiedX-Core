using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement of the block path: a block carries one election record (Block.MembershipRecord; a run carries no
    /// election), and judging it (VreeElection.JudgeCarried) verifies its signatures and shows each to the evidence watcher.
    /// Here the record ratifies with every signature it needs, and the store is full, all of it one other elector's texts:
    /// every signature's text takes the place of one of that elector's, the store's costliest case per text.
    ///
    /// The small case runs in the normal suite (the harness's electorate, a 512-row store). The large case, 512 electors (342
    /// signatures) against 36,864 rows (the store's ceiling), is a measurement and runs only when asked: set VFX_TIMING=1.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        [Fact]
        public Task JudgingACarriedRecord_InAFullStore_Small() => JudgeACarriedRecordInAFullStore(electors: 0, rows: 512, floor: 64);

        [Fact]
        public Task JudgingACarriedRecord_InAFullStore_512Electors_AtTheCeiling()
        {
            if (Environment.GetEnvironmentVariable("VFX_TIMING") != "1") return Task.CompletedTask;
            return JudgeACarriedRecordInAFullStore(electors: 512, rows: 36_864, floor: null);
        }

        /// <param name="electors">The electorate to make up with bonded validators (0: the harness's own).</param>
        /// <param name="rows">The store's rows, all of one elector, in epochs whose room adds up to the rows less the carried epoch's.</param>
        private async Task JudgeACarriedRecordInAFullStore(int electors, int rows, int? floor)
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
                var effective = Tip - 5;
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

                // The store: the heavy elector's rows, 64 to an epoch, their rooms adding up to the rows less the carried
                // epoch's room (the electorate at 8 rungs each), so that once the carried record's first text comes the store is full.
                var carriedRoom = (long)epoch.Electors.Count * EvidenceWatcher.ElectionTextsPerElector;
                var epochs = rows / 64;
                var roomLeft = rows - carriedRoom;
                var store = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
                var docs = new List<BsonDocument>(rows);
                for (var e = 0; e < epochs; e++)
                {
                    var cap = e == 0 ? roomLeft - roomLeft / epochs * (epochs - 1) : roomLeft / epochs;
                    for (var rung = 0; rung < 64; rung++)
                        docs.Add(new BsonDocument
                        {
                            ["_id"] = $"{heavy.Address}|timing|{e}|{rung}", ["Signer"] = heavy.Address, ["EffectiveFromHeight"] = effective, ["Record"] = "{}",
                            ["Signature"] = "x", ["Payload"] = "x", ["Rung"] = rung, ["Ratified"] = false, ["Judged"] = true, ["Epoch"] = Hash(50_000 + e), ["EpochCap"] = cap,
                        });
                }
                store.InsertBulk(docs);
                EvidenceWatcher.ForgetForTests();   // as after a restart or a prune: the store is counted again on the first text
                Assert.Equal(rows, EvidenceWatcher.ElectionTextsHeldForTests());

                var record = Passing(effective, 1, 0);
                var payload = CasterMembershipStore.CanonicalPayload(record);
                record.Signatures = signers.Select(v => new RecordSignature { SignerAddress = v.Address, Signature = SignatureService.CreateSignature(payload, v.Key, v.Pub) })
                    .OrderBy(x => x.SignerAddress, StringComparer.Ordinal).ToList();
                var block = BlockchainData.GetBlockByHeight(effective)!;
                block.MembershipRecord = record;
                VreeElection.ClearCachesForTests();

                VreeElection.CarriedVerdict verdict = default;
                await AsValidator(Signers[0], async () =>
                {
                    await Task.CompletedTask;
                    var clock = Stopwatch.StartNew();
                    verdict = VreeElection.JudgeCarried(block);
                    clock.Stop();
                    Console.WriteLine($"[timing] JudgeCarried: {epoch.Electors.Count} electors, {signers.Count} signatures, {rows} rows held: {clock.ElapsedMilliseconds} ms, verdict {verdict}");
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
