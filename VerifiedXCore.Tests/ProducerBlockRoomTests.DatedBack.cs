using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Real blocks dated far back, as a peer takes them (BlockValidatorService.ValidateBlock): valid by every rule of a block, and noted against the committee
    /// that makes them (TermEnd.LastBlocksDatedBack) long before a reserve's payment could settle by such a date.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private async Task ChainTakesDated(long time)
        {
            var block = NextBlock(null, null);
            block.Transactions[0].Timestamp = time;
            block.Transactions[0].Build();
            block.Timestamp = time;
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            var since = DateTime.UtcNow;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), string.Join(" | ", StepsSince(since)));
        }

        [Theory]
        [InlineData(21 * 3_600, true, true)]
        [InlineData(3_700, true, true)]
        [InlineData(3_500, true, false)]
        [InlineData(0, true, false)]
        [InlineData(21 * 3_600, false, false)]                                                     // a node that did not follow the chain in the hour before says nothing
        public async Task BlocksDatedFarBack_AreValid_AndAreHeldAgainstTheirCommittee(long back, bool followed, bool held)
        {
            await Start();
            var peers = Enumerable.Range(1, 5).Select(i => new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = 1 }).ToList();
            try
            {
                foreach (var p in peers) Globals.Nodes[p.NodeIP] = p;
                while (Tip < 6) await ChainTakesDated(Now);
                if (followed) for (var i = 0; i < 6; i++) VreeElection.NoteArrival(Tip - i, Now - 720 * i, Now - 720 * i);
                var stands = Globals.LastBlock.Timestamp = Now - back;
                var term = new CasterMembershipRecord { EffectiveFromHeight = Tip };
                for (var i = 0; i < TermEnd.SlowBlocks; i++)
                {
                    Assert.Null(TermEnd.ProofAgainst(Tip, term));
                    await ChainTakesDated(back == 0 ? Now : stands);
                }
                Assert.InRange(TermEnd.LastBlocksDatedBack(Tip)!.Value, back, back + 60);
                Assert.Equal(held, TermEnd.ProofAgainst(Tip, term) != null);
                await ChainTakesDated(Now);                                                        // one dated right ends it
                Assert.Null(TermEnd.ProofAgainst(Tip, term));
            }
            finally { foreach (var p in peers) Globals.Nodes.TryRemove(p.NodeIP, out _); }
        }
    }
}
