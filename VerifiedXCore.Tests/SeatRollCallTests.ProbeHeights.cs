using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class SeatRollCallTests
    {
        private const string MembershipRows = "rsrv_membership_chain";

        /// <summary>The first <paramref name="carrying"/> blocks after the membership chain's height each carried a record, from the anchor on.</summary>
        private void MembershipCarriedBy(int carrying)
        {
            var record = CasterMembershipStore.GetCurrent()!;
            (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = (Start + 1, record.RecordHash);
            var rows = DbContext.DB.GetCollection<MembershipChain.ChainRow>(MembershipRows);
            for (var i = 1; i <= carrying; i++)
            {
                var block = BlockchainData.GetBlockByHeight(Start + i)!;
                rows.Upsert(new MembershipChain.ChainRow { Id = block.Height, BlockHash = block.Hash, IsRun = true, Records = new List<CasterMembershipRecord> { record } });
                PutInOffice(Office, i, block.Height + 1, "Promotion");
                record = CasterMembershipStore.GetCurrent()!;
            }
            MembershipChain.ResetForTests();
        }

        /// <summary>A probe nobody signed, of a block that does not exist: its certificate repeats the probe's own fields.</summary>
        private VreeProbe Unsigned(long height) => new()
        {
            Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), Validator = "nobody", Version = 4, Prober = Office[0].Address,
            Certificate = new ConsensusCertificate { BlockHeight = height, BlockHash = Hex(height), WinnerAddress = "nobody", PrevHash = Hex(height - 1), Attestations = new List<CasterAttestation>() },
        };

        /// <summary>
        /// Probes that nobody signed each name another height, above the tip and below it, once some blocks have carried committee records.
        /// Who may attest at such a height is read from what the tip's rows gave: no block is read again for them, nor any of the rows. The
        /// next block costs its own row at most, and the tip's real probe is acknowledged as before.
        /// </summary>
        [Theory]
        [InlineData(20)]
        [InlineData(100)]
        public async Task ProbesOfMadeUpHeights_ReadNoBlockAgain(int carrying)
        {
            await StalledSince62(Heard.NoVotes);
            var prior = (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash);
            try
            {
                MembershipCarriedBy(carrying);
                var reads = BridgeStoreReads.OpenBlocks(MembershipRows);
                async Task<List<BridgeStoreReads.Read>> Probed(string what, params VreeProbe[] probes)
                {
                    var read = await reads.DuringAsync(async () => { foreach (var probe in probes) Assert.Equal(probe.Validator != "nobody", Answered<VreeProbeAnswer>(await Api().ProbeTip(probe)).Ack); });
                    _output.WriteLine($"{carrying} blocks carried records, {what}: {read.Count(r => r.Collection == DbContext.RSRV_BLOCKS)} blocks read, {read.Where(r => r.Collection == MembershipRows).Sum(r => r.Records)} rows");
                    return read;
                }
                var tip = Globals.LastBlock.Height;
                var first = await Probed("the first height", Unsigned(5_000_000));
                Assert.Equal(carrying, first.Count(r => r.Collection == DbContext.RSRV_BLOCKS));
                Assert.All(first.Where(r => r.Collection == DbContext.RSRV_BLOCKS), r => Assert.NotEqual("$", r.Fields)); // the hash alone

                var madeUp = Enumerable.Range(1, 40).Select(i => 5_000_000L + i).Concat(Enumerable.Range(1, 5).Select(i => tip + i))
                    .Concat(Enumerable.Range(0, 60).Select(i => tip - i)).Concat(new[] { long.MaxValue }).ToList();
                var others = await Probed($"{madeUp.Count} other heights", madeUp.Select(Unsigned).ToArray());
                Assert.DoesNotContain(others, r => r.Collection == DbContext.RSRV_BLOCKS || r.Records > 0);

                await Apply(tip + 1);
                var next = await Probed("other heights at the next block", madeUp.Select(h => Unsigned(h == long.MaxValue ? h : h + 100)).ToArray());
                Assert.DoesNotContain(next, r => r.Collection == DbContext.RSRV_BLOCKS || r.Records > 0);
                await Probed("the tip's own probe", ProbeOf(Office, Globals.LastBlock));
            }
            finally
            {
                (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = prior;
                MembershipChain.ResetForTests();
            }
        }
    }
}
