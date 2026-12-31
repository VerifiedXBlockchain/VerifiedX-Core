using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A topic's audit (VOV1/GetAuditTopic) recounts its votes from the blocks between its creation and the end of voting. It
    /// moved to the next height only when the block at the current one was found, so a height this node did not hold kept
    /// it spinning for ever, a core per call. It now passes over a missing height and stops at the end of voting or the tip.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TopicAuditTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private const long Start = 1_800_000_000;

        public TopicAuditTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"topic_audit_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Transaction VoteTx(string topicUid, VoteType type, int n) => new()
        {
            Hash = "vote-" + n, TransactionType = TransactionType.VOTE,
            Data = JsonConvert.SerializeObject(new { Function = "TopicVote()", Vote = new { TopicUID = topicUid, Address = "xVoter" + n, VoteType = type } }),
        };

        [Fact]
        public async Task AnAuditPassesOverAHeightThisNodeDoesNotHold_AndCountsEveryVoteBeforeTheEnd()
        {
            var uid = Guid.NewGuid().ToString("N");
            // Blocks 20 to 26, a minute apart; 23 is not held. Votes in 21, 24 and 25 (yes, yes, no), and one in 26, after
            // voting ended.
            for (long h = 20; h <= 26; h++)
            {
                if (h == 23) continue;
                var txs = new List<Transaction>();
                if (h == 21) txs.Add(VoteTx(uid, VoteType.Yes, 1));
                if (h == 24) txs.Add(VoteTx(uid, VoteType.Yes, 2));
                if (h == 25) txs.Add(VoteTx(uid, VoteType.No, 3));
                if (h == 26) txs.Add(VoteTx(uid, VoteType.Yes, 4));
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = "b" + h, Timestamp = Start + (h - 20) * 60, Transactions = txs });
            }
            Globals.LastBlock = new Block { Height = 26, Timestamp = Start + 6 * 60 };
            TopicTrei.SaveTopic(new TopicTrei
            {
                TopicUID = uid, TopicName = "t", TopicDescription = "d", TopicOwnerAddress = "xOwner", TopicOwnerSignature = "s", BlockHeight = 20,
                VotingEndDate = DateTimeOffset.FromUnixTimeSeconds(Start + 5 * 60 + 30).UtcDateTime,
            });

            var audit = Task.Run(() => TopicTrei.AuditTopic(uid));                            // it never awaits: run it beside the test
            Assert.Same(audit, await Task.WhenAny(audit, Task.Delay(TimeSpan.FromSeconds(10))));

            var topic = TopicTrei.GetSpecificTopic(uid)!;
            Assert.Equal((2, 1), (topic.VoteYes, topic.VoteNo));
        }

        [Fact]
        public async Task AnAuditOfATopicPastTheTip_EndsAtTheTip()
        {
            var uid = Guid.NewGuid().ToString("N");
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 5, Hash = "b5", Timestamp = Start, Transactions = new List<Transaction> { VoteTx(uid, VoteType.Yes, 1) } });
            Globals.LastBlock = new Block { Height = 5, Timestamp = Start };
            TopicTrei.SaveTopic(new TopicTrei
            {
                TopicUID = uid, TopicName = "t", TopicDescription = "d", TopicOwnerAddress = "xOwner", TopicOwnerSignature = "s", BlockHeight = 3,
                VotingEndDate = DateTimeOffset.FromUnixTimeSeconds(Start + 86_400).UtcDateTime,     // voting still open
            });

            var audit = Task.Run(() => TopicTrei.AuditTopic(uid));                            // it never awaits: run it beside the test
            Assert.Same(audit, await Task.WhenAny(audit, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.Equal(1, TopicTrei.GetSpecificTopic(uid)!.VoteYes);
        }
    }
}
