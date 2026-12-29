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

        /// <summary>Ordinary records over the committee's first, all of one term, each in effect a block after the one before; stored by this node.</summary>
        private static void OwnRecordsUpTo(int count)
        {
            var genesis = CasterMembershipStore.GetCurrent()!;
            var signatures = genesis.Casters.Select(c => new RecordSignature { SignerAddress = c.Address, Signature = new string('s', 180) }).ToList();
            var stored = DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership");
            DbContext.DB_Config.BeginTrans();
            for (long seq = 1; seq < count; seq++)
                stored.Insert(seq, new CasterMembershipRecord
                {
                    RecordSeq = seq, EffectiveFromHeight = genesis.EffectiveFromHeight + seq, ChangeType = "Promotion", RecordHash = Hex(seq), PrevRecordHash = Hex(seq - 1), Casters = genesis.Casters, Signatures = signatures,
                });
            DbContext.DB_Config.Commit();
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>
        /// Probes that nobody signed each name another height that the membership chain does not judge: it has not started, or it started above
        /// them. Who may attest there is in the records this node holds itself, and they are all of one term. The first probe has them read
        /// once; no other reads any of them, until there is a new one.
        /// </summary>
        [Theory]
        [InlineData(100, false)]
        [InlineData(100, true)]
        [InlineData(1000, false)]
        public async Task ProbesOfMadeUpHeights_ReadNoRecordOfThisNodeAgain(int records, bool chainStarted)
        {
            await StalledSince62(Heard.NoVotes);
            OwnRecordsUpTo(records);
            var tip = Globals.LastBlock.Height;
            var prior = (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash);
            try
            {
                if (chainStarted)
                {
                    var (anchor, first) = (CasterMembershipStore.GetCurrent()!, BlockchainData.GetBlockByHeight(tip - 10)!);
                    (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = (first.Height, anchor.RecordHash);
                    DbContext.DB.GetCollection<MembershipChain.ChainRow>(MembershipRows).Upsert(new MembershipChain.ChainRow { Id = first.Height, BlockHash = first.Hash, IsRun = true, Records = new List<CasterMembershipRecord> { anchor } });
                    MembershipChain.ResetForTests();
                    Assert.True(MembershipChain.ActiveAt(first.Height + 1));
                    Assert.False(MembershipChain.ActiveAt(first.Height));
                }
                var reads = BridgeStoreReads.OpenOwnCommitteeRecords();
                async Task<List<BridgeStoreReads.Read>> Probed(string what, IEnumerable<VreeProbe> probes)
                {
                    var read = await reads.DuringAsync(async () => { foreach (var probe in probes) Assert.Equal(probe.Validator != "nobody", Answered<VreeProbeAnswer>(await Api().ProbeTip(probe)).Ack); });
                    _output.WriteLine($"{records} own records, {(chainStarted ? "the chain started above them" : "no chain")}, {what}: {read.Count} queries, {read.Sum(r => r.Records)} records");
                    return read;
                }
                var newest = CasterMembershipStore.GetCurrent()!.EffectiveFromHeight;
                var madeUp = Enumerable.Range(0, 60).Select(i => Start + i).Concat(new[] { newest - 2, newest - 1, newest, newest + 1, tip - 10, tip + 1, 5_000_000, long.MaxValue }).ToList();

                var once = await Probed("the first height", new[] { Unsigned(newest - 3) });
                Assert.InRange(once.Count, 1, 3);
                Assert.InRange(once.Sum(r => r.Records), records, records + 2);
                Assert.Empty(await Probed($"{madeUp.Count} other heights", madeUp.Select(Unsigned)));

                PutInOffice(Office, records, newest + 1, "Promotion");
                var next = await Probed("once there is another record", new[] { Unsigned(newest - 3) });
                Assert.InRange(next.Sum(r => r.Records), records + 1, records + 3);
                Assert.Empty(await Probed("other heights then", madeUp.Select(Unsigned)));
                Assert.Empty(await Probed("the tip's own probe", new[] { ProbeOf(Office, Globals.LastBlock) }));
            }
            finally
            {
                (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = prior;
                MembershipChain.ResetForTests();
            }
        }
    }
}
