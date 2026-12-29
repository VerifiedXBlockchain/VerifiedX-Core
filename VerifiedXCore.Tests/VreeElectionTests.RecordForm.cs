using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VreeElectionTests
    {
        private CasterMembershipRecord HoldOver(CasterMembershipRecord prev, long effective, string epochHash = "")
        {
            var hold = Ordinary(prev.RecordSeq + 1, effective, prev.RecordHash, _committee, VreeElection.MaintenanceHoldChangeType);
            (hold.HoldSeconds, hold.SchemeVersion, hold.EpochHash) = (600, VreeElection.SchemeVersionV1, epochHash);
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            return Signed(hold, _committee.Take(3));
        }

        /// <summary>
        /// A probe goes with the records its validator lacks. The committee signed two holds, and somebody added millions of
        /// characters beside what they signed: each still fits in one message to a validator, and the two in one probe do not.
        /// Every caster's probe reaches every validator's port, inside what that port reads, and every validator
        /// acknowledges, whether the copies came in now or an earlier build stored them.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RecordsSomebodyAddedTo_DoNotKeepValidatorsFromAcknowledgingTheirCasters(bool storedByAnEarlierBuild)
        {
            const int portReads = 5 * 1024 * 1024; // ValidatorService.CasterApiKestrel
            var tip = CertifiedTipOf(_committee, H, 5);
            var prev = _head;
            for (var i = 1; i <= 2; i++)
            {
                var hold = HoldOver(prev, H + i);
                prev = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(hold))!;
                hold.Replaced = Enumerable.Range(0, 2_000).Select(_ => new string('r', 1_600)).ToList();
                Assert.InRange(JsonConvert.SerializeObject(hold).Length, portReads / 2, portReads);
                if (storedByAnEarlierBuild) Store(hold);
                else Assert.True(CasterMembershipStore.TryAppend(hold, out var why), why);
            }

            using var host = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>()) { PreserveExecutionContext = true };
            var (read, records) = (0, new List<int>());
            VreeService.HttpPost = async (ip, path, json) =>
            {
                if (path != "ProbeTip" || !_byIp.TryGetValue(ip, out var member)) return null;
                _who.Value = member;
                lock (records) records.Add(JsonConvert.DeserializeObject<VreeProbe>(json)!.Records!.Count);
                if (Encoding.UTF8.GetByteCount(json) > portReads) return null;
                using var client = host.CreateClient();
                using var reply = await client.PostAsync("/valapi/validator/ProbeTip", new StringContent(json, Encoding.UTF8, "application/json"));
                if (reply.StatusCode != HttpStatusCode.OK) return null;
                System.Threading.Interlocked.Increment(ref read);
                return await reply.Content.ReadAsStringAsync();
            };
            Globals.IsBlockCaster = true;
            foreach (var caster in _committee.Take(3))
            {
                VreeService.ResetForTests();
                Globals.ValidatorAddress = caster.Address;
                await VreeService.ProbeOnceAsync(tip, CommitteeSet(), caster.Address, TimeUtil.GetTime() - VreeElection.ReachWindowSeconds - 1);
                await VreeService.ProbeOnceAsync(tip, CommitteeSet(), caster.Address, TimeUtil.GetTime());
                Assert.Equal(12, VreeService.Status().AckCount);
                Assert.Null(VreeService.StandDownReason(H + 1));
            }
            Assert.Equal(2 * 3 * 12, read);
            Assert.Contains(2, records); // the first probe took both along
        }

        /// <summary>A probe holds to what the validator's port reads whatever the records are: those that do not fit are left for the validator to pull.</summary>
        [Fact]
        public void TheRecordsOfAProbe_EndWhereTheyNoLongerFit_AndHoldNoLongText()
        {
            var records = new List<CasterMembershipRecord> { HoldOver(_head, H + 1) };
            for (var i = 2; i <= 6; i++) records.Add(HoldOver(records[^1], H + i));
            var one = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(records[0]));
            Assert.Equal(records, MembershipRecordForm.Fitting(records, VreeService.MaxProbeRecordBytes));
            Assert.Equal(records.Take(3), MembershipRecordForm.Fitting(records, 3 * one + one / 2));
            records[2] = HoldOver(records[1], H + 3, new string('e', 1_000));
            Assert.Equal(records.Where((_, i) => i != 2), MembershipRecordForm.Fitting(records, VreeService.MaxProbeRecordBytes));
        }

        /// <summary>An election is kept and passed on byte for byte as its electors ratified it, also when it came with longer spellings of their signatures.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(20_000)]
        public void ARatifiedElection_IsKeptAsItWasSigned(int ones)
        {
            var honest = Ratified(0);
            var passed = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(honest))!;
            foreach (var s in passed.Signatures) s.Signature = MembershipRecordFormTests.Lengthened(s.Signature, ones);
            Assert.True(CasterMembershipStore.TryAppend(passed, out var why), why);
            var kept = CasterMembershipStore.GetSince(_head.RecordSeq).Single();
            Assert.Equal(honest.RecordHash, CasterMembershipStore.ComputeRecordHash(kept));
            Assert.Equal(honest.Signatures.Select(s => (s.SignerAddress, s.Signature)), kept.Signatures.Select(s => (s.SignerAddress, s.Signature)));
            Assert.Equal((honest.EpochHash, honest.Rung, honest.LapseHeight, honest.SchemeVersion), (kept.EpochHash, kept.Rung, kept.LapseHeight, kept.SchemeVersion));
            Assert.Equal(honest.Replaced ?? new List<string>(), kept.Replaced ?? new List<string>());
        }

        /// <summary>A node that is past an election takes it from a peer because its own block carries it. It keeps the signatures on the block, whatever the peer's copy came with.</summary>
        [Fact]
        public void AnElectionThisNodesChainHasPassed_IsKeptWithTheSignaturesOnItsBlock()
        {
            var honest = Ratified(0);
            StallAt(H + 3, 5);
            _blocks[H + 1] = new Block { Height = H + 1, Hash = "b", MembershipRecord = honest };
            var passed = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(honest))!;
            passed.Signatures.InsertRange(0, Enumerable.Range(0, 300).Select(i => new RecordSignature { SignerAddress = $"xOther{i}", Signature = honest.Signatures[0].Signature }));

            Assert.True(CasterMembershipStore.TryAppend(passed, out var why, fromSync: true), why);

            var kept = CasterMembershipStore.GetSince(_head.RecordSeq).Single();
            Assert.Equal(honest.RecordHash, CasterMembershipStore.ComputeRecordHash(kept));
            Assert.Equal(honest.Signatures.Select(s => (s.SignerAddress, s.Signature)), kept.Signatures.Select(s => (s.SignerAddress, s.Signature)));
        }
    }
}
