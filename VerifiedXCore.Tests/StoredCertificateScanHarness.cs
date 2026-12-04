using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whether the blocks a node stores carry a certificate that holds: for every stored block from CERT_SCAN_FROM, the
    /// certificate names the block and carries a quorum of valid attestations from the block's committee (the election a
    /// block carries, else the stored membership record in force at its height). This is what a syncing node would be
    /// asked of each downloaded block if the download exemption ended at that height.
    ///
    /// Inert unless CERT_SCAN_DB names a database folder. Reads the block store and the membership records only, each
    /// opened READ-ONLY and never disposed (disposing a read-only database with a write-ahead log tries to checkpoint it).
    /// CERT_SCAN_OUT names the report folder (default: the database folder); CERT_SCAN_TESTNET=1 for a testnet or devnet store.
    /// </summary>
    public class StoredCertificateScanHarness
    {
        [Fact]
        public void Run()
        {
            var dbDir = Environment.GetEnvironmentVariable("CERT_SCAN_DB");
            if (string.IsNullOrWhiteSpace(dbDir)) return;
            var outDir = Environment.GetEnvironmentVariable("CERT_SCAN_OUT");
            if (string.IsNullOrWhiteSpace(outDir)) outDir = dbDir;
            Directory.CreateDirectory(outDir);
            var from = long.Parse(Environment.GetEnvironmentVariable("CERT_SCAN_FROM") ?? "0", CultureInfo.InvariantCulture);

            // A signer's address is rebuilt from its key with the network's prefix: the testnet's for a testnet or devnet store
            // (CERT_SCAN_TESTNET=1). Nothing else of the process is changed, and the prefix is put back however the scan ends.
            var priorPrefix = Globals.AddressPrefix;
            try
            {
                if (Environment.GetEnvironmentVariable("CERT_SCAN_TESTNET") == "1") Globals.AddressPrefix = 0x89;
                Scan(dbDir, outDir, from);
            }
            finally
            {
                Globals.AddressPrefix = priorPrefix;
            }
        }

        private static void Scan(string dbDir, string outDir, long from)
        {
            var mapper = new BsonMapper(null, LegacyTypeNameBinder.Instance) { TrimWhitespace = false };
            mapper.RegisterType<DateTime>(
                value => value.ToString("o", CultureInfo.InvariantCulture),
                bson => DateTime.ParseExact(bson, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            mapper.RegisterType<DateTimeOffset>(
                value => value.ToString("o", CultureInfo.InvariantCulture),
                bson => DateTimeOffset.ParseExact(bson, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            LiteDatabase Open(string name)
            {
                var path = Path.Combine(dbDir, name);
                Assert.True(File.Exists(path), $"Database not found: {path}");
                return new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Direct, ReadOnly = true }, mapper);
            }

            var records = Open(DbContext.RSRV_DB_CONFIG).GetCollection<CasterMembershipRecord>("rsrv_caster_membership")
                .FindAll().OrderBy(r => r.RecordSeq).ToList();
            CasterMembershipRecord? HeldFor(long height) => records.LastOrDefault(r => r.EffectiveFromHeight <= height);

            var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
            var failures = new List<string>();
            var byRecord = new SortedDictionary<long, (long Blocks, long Ok, long MinHeight, long MaxHeight)>();
            long blocks = 0, first = -1, last = -1;
            void Count(string key) => counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;

            var blockCol = Open(DbContext.RSRV_DB_NAME).GetCollection<Block>(DbContext.RSRV_BLOCKS);
            foreach (var block in blockCol.Query().Where(b => b.Height >= from).OrderBy(b => b.Height).ToEnumerable())
            {
                blocks++;
                if (first < 0) first = block.Height;
                last = block.Height;

                var carried = block.MembershipRecord is { } mr && MembershipChain.IsCarriedType(mr.ChangeType) ? mr : null;
                var record = carried ?? HeldFor(block.Height);
                var verdict = Judge(block, record, out var detail);
                Count(verdict);
                if (verdict != "ok" && failures.Count < 500)
                    failures.Add($"{block.Height} {block.Hash} {verdict}{detail}");

                var seq = record?.RecordSeq ?? -1;
                var r = byRecord.TryGetValue(seq, out var x) ? x : (0, 0, long.MaxValue, long.MinValue);
                byRecord[seq] = (r.Blocks + 1, r.Ok + (verdict == "ok" ? 1 : 0), Math.Min(r.MinHeight, block.Height), Math.Max(r.MaxHeight, block.Height));
            }

            var report = new List<string>
            {
                $"blocks {first}..{last}: {blocks} stored (from {from}); membership records held: {records.Count} (seq {records.FirstOrDefault()?.RecordSeq}..{records.LastOrDefault()?.RecordSeq})",
                "verdicts:",
            };
            report.AddRange(counts.Select(c => $"  {c.Key}: {c.Value}"));
            report.Add("by committee record (seq: blocks, ok, heights):");
            report.AddRange(byRecord.Select(b => $"  {b.Key}: {b.Value.Blocks}, {b.Value.Ok}, {b.Value.MinHeight}..{b.Value.MaxHeight}"));
            report.Add($"first {failures.Count} blocks that do not hold:");
            report.AddRange(failures.Select(f => "  " + f));
            File.WriteAllLines(Path.Combine(outDir, "stored-certificate-scan.txt"), report);
        }

        /// <summary>As ConsensusCertificateVerifier.VerifyOrNotRequired judges a block, with the committee given.</summary>
        private static string Judge(Block block, CasterMembershipRecord? record, out string detail)
        {
            detail = "";
            var cert = block.ConsensusCertificate;
            if (cert == null) return "no certificate";
            if (cert.BlockHeight != block.Height
                || ConsensusMessageFormatter.NormalizeHash(cert.BlockHash) != ConsensusMessageFormatter.NormalizeHash(block.Hash)
                || cert.WinnerAddress != block.Validator
                || ConsensusMessageFormatter.NormalizeHash(cert.PrevHash) != ConsensusMessageFormatter.NormalizeHash(block.PrevHash))
                return "certificate for another block";
            if (record == null) return "no committee record";
            var committee = record.Casters.Where(c => !string.IsNullOrEmpty(c.Address)).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            if (committee.Count == 0) return "empty committee";
            var need = ConsensusQuorum.Required(committee.Count);
            var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestations(cert.Attestations, committee,
                ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash), committee.Count, counted);
            detail = $" ({counted.Count} of {committee.Count} valid, {need} needed, {cert.Attestations?.Count ?? 0} entries, record {record.RecordSeq})";
            return counted.Count >= need ? "ok" : "short of quorum";
        }
    }
}
