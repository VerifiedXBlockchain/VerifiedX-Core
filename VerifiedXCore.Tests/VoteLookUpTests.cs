using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The look-up for a vote of an address on a topic reads the votes under the voter's address and gives the answer that a read of all votes gives.
    /// (On a vote's way into a block: ProducerBlockRoomTests.VoteLookUp; after a rollback and a rebuild: ProbationWhileRunningTests.VoteIndex.)
    /// </summary>
    [Collection("DbContextSequential")]
    public class VoteLookUpTests : IDisposable
    {
        private const string Voter = "RAbcdefghijkmnopqrstuvwxyz12345678", Topic = "0123456789abcdef0123456789abcdef";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private BridgeStoreReads? _votes;

        public VoteLookUpTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vlu_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        internal static Vote AVote(string? address, string? topic) => new() { Address = address!, TopicUID = topic!, VoteType = VoteType.Yes, TransactionHash = "hash", BlockHeight = 5 };

        internal static void VotesOfOthers(int votes) => Vote.GetVotes()!.InsertBulk(Enumerable.Range(0, votes).Select(_ => AVote("R" + Guid.NewGuid().ToString("N"), Topic)));

        internal static bool Indexed() =>
            DbContext.DB_Vote.GetCollection("$indexes").FindAll().Any(i => i["collection"].AsString == DbContext.RSRV_VOTE && i["name"].AsString == Vote.VoterIndexName);

        /// <summary>Each query of the votes goes by the voter's address: the votes of others are not read.</summary>
        internal static void AllByTheVoter(IReadOnlyCollection<BridgeStoreReads.Read> reads) => Assert.True(
            reads.Count > 0 && reads.All(r => r.Mode.StartsWith($"INDEX SEEK({Vote.VoterIndexName} ", StringComparison.Ordinal)), string.Join(Environment.NewLine, reads));

        private static bool HasVoted(string? address, string? topic, bool exactly = false) =>
            Vote.CheckSpecificAddressVoteOnTopic(address!, topic!, exactly ? Globals.VoteIsTopicVoteHeight : Globals.VoteIsTopicVoteHeight - 1);

        [Fact]
        public void EveryLookUp_ReadsTheVotersOwnVotes()
        {
            VotesOfOthers(300);
            var reads = BridgeStoreReads.OpenVotes();
            foreach (var (name, run) in new (string, Action)[]
            {
                ("none yet", () => Assert.False(HasVoted(Voter, Topic))),
                ("saved", () => Assert.True(Vote.SaveVote(AVote(Voter, Topic)))),
                ("saved again", () => Assert.False(Vote.SaveVote(AVote(Voter, Topic)))),
                ("has voted", () => Assert.True(HasVoted(Voter, Topic))),
                ("has voted, exactly", () => Assert.True(HasVoted(Voter, Topic, exactly: true))),
                ("on another topic", () => Assert.False(HasVoted(Voter, "another"))),
                ("an address too long for a key", () => Assert.False(HasVoted(new string('l', 2_000), Topic))),
            })
            {
                var of = reads.During(run);
                Assert.True(of.Count == 1, $"{name}: {of.Count} queries");
                AllByTheVoter(of);
            }
        }

        /// <summary>From Globals.VoteIsTopicVoteHeight the votes under the key that odd addresses share are asked for only for an odd address, however many they are.</summary>
        [Fact]
        public void FromTheHeight_TheVotesOfOddAddresses_AreReadForNoOtherAddress()
        {
            var (long_, odd) = (new string('l', 2_000), Voter + "\u200D");
            Vote.GetVotes()!.InsertBulk(Enumerable.Range(0, 300).Select(i => AVote(i % 2 == 0 ? long_ : odd, "topic" + i)));
            var height = Globals.VoteIsTopicVoteHeight;
            Vote AtTheHeight(string address) { var vote = AVote(address, Topic); vote.BlockHeight = height; return vote; }
            string Keys(Action run)
            {
                var read = Assert.Single(_votes!.During(run));
                Assert.StartsWith($"INDEX SEEK({Vote.VoterIndexName} IN ", read.Mode);
                return read.Mode[$"INDEX SEEK({Vote.VoterIndexName} IN ".Length..^1];
            }
            _votes = BridgeStoreReads.OpenVotes();
            var (own, shared, both) = ($"[\"{Voter}\"]", "[\"\"]", $"[\"{Voter}\",\"\"]");

            Assert.Equal(own, Keys(() => Assert.False(HasVoted(Voter, Topic, exactly: true))));
            Assert.Equal(own, Keys(() => Assert.True(Vote.SaveVote(AtTheHeight(Voter)))));
            Assert.Equal(own, Keys(() => Assert.True(HasVoted(Voter, Topic, exactly: true))));
            Assert.Equal(own, Keys(() => Assert.False(Vote.SaveVote(AtTheHeight(Voter)))));
            Assert.Equal(shared, Keys(() => Assert.True(HasVoted(odd, "topic1", exactly: true))));
            Assert.Equal(shared, Keys(() => Assert.True(HasVoted(long_, "topic0", exactly: true))));
            Assert.Equal(both, Keys(() => Assert.True(HasVoted(Voter, Topic)))); // below it a vote under an odd spelling can be the same to the database
        }

        /// <summary>
        /// Short texts of letters, characters the database passes over and halves of characters, which the store keeps as another text: a node
        /// that stored the votes with the index there, one that made it later and one without it give one answer.
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        public void OddAddresses_HaveOneAnswer_WheneverTheIndexWasMade(int seed)
        {
            const string characters = "aBcZ09\uD800\uDBFF\uDC00\uDFFF\uFFFD\u200D\u180F\u0001\u00E9\u4E16|-";
            var random = new Random(seed);
            var texts = Enumerable.Range(0, 120).Select(_ => "R" + string.Concat(Enumerable.Range(0, random.Next(1, 5)).Select(_ => characters[random.Next(characters.Length)])))
                .Append(Voter).Distinct().ToList();
            Vote.GetVotes()!.InsertBulk(texts.Where((_, i) => i % 2 == 0).Select(address => AVote(address, Topic)));
            List<bool> Answers() => texts.SelectMany(address => new[] { HasVoted(address, Topic), HasVoted(address, Topic, exactly: true) }).ToList();

            var storedWithTheIndex = Answers();
            Assert.True(Vote.GetVotes()!.DropIndex(Vote.VoterIndexName));
            var without = Answers();
            Vote.EnsureIndexes(DbContext.DB_Vote);
            Assert.True(Indexed());
            var madeLater = Answers();

            string Where(List<bool> answers) => string.Join(", ", texts.SelectMany(a => new[] { a, a + " exactly" }).Where((_, i) => answers[i] != without[i]).Select(Told));
            Assert.Equal(("", ""), (Where(storedWithTheIndex), Where(madeLater)));
            Assert.Contains(true, without);
            Assert.Contains(false, without);
        }

        /// <summary>
        /// One vote kept and one asked for, in every pair of these spellings: some are the same to the database, some only nearly, and some
        /// stand under the key that odd addresses share. The answer is that of a read of all votes, below Globals.VoteIsTopicVoteHeight and from it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)] // on a node that could not make the index
        public void ALookUp_AnswersAsAReadOfAllVotes(bool indexed)
        {
            var votes = Vote.GetVotes()!;
            if (!indexed) Assert.True(votes.DropIndex(Vote.VoterIndexName));
            var longest = new string('n', 200);
            var addresses = new[]
            {
                Voter, Voter.ToLowerInvariant(), Voter + "\u180F", Voter + "\u0001", Voter + "\u200D", " " + Voter, Voter[..^1], "", null, "|", Voter + "\n", Voter + "\uD800", "\uDC00" + Voter,
                longest, longest.ToUpperInvariant(), longest + "\u180F", longest + "\u0001", longest + "\u200D", longest + "n", longest[..^1] + "\u180F",
                new string('\u20AC', 200), new string('l', 2_000), Voter + new string('\u200D', 400),
            };
            var topics = new[] { Topic, Topic.ToUpperInvariant() + "\u200D", new string('t', 2_000), null };
            var (wrong, found, foundAcross) = (new List<string>(), 0, 0);
            foreach (var kept in addresses)
                foreach (var keptTopic in topics)
                {
                    votes.DeleteAll();
                    votes.Insert(AVote(kept, keptTopic));
                    votes.Insert(AVote("RAnother", Topic));
                    Assert.Equal(2, votes.Count());
                    foreach (var asked in addresses)
                        foreach (var topic in topics)
                        {
                            var all = votes.Find(x => x.Address == asked && x.TopicUID == topic).ToList();
                            foreach (var exactly in new[] { false, true })
                            {
                                var expected = exactly ? all.Any(x => x.Address == asked) : all.Count > 0;
                                if (expected) found++;
                                if (expected && Plain(kept) != Plain(asked)) foundAcross++;
                                if (HasVoted(asked, topic, exactly) != expected) wrong.Add($"kept {Told(kept)} on {Told(keptTopic)}, asked {Told(asked)} on {Told(topic)}, exactly {exactly}: {expected} by a read of all");
                            }
                        }
                }
            Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong.Take(20)));
            Assert.True(found > 0);
            // Where this machine's text tables take the marks for nothing, some of the pairs are one address under two keys.
            if (DbContext.DB_Vote.Collation.Compare(longest, longest + "\u200D") == 0) Assert.True(foundAcross > 0);
        }

        private static bool Plain(string? address) => address is { Length: > 0 and <= 200 } && address.All(c => c < 128 && char.IsLetterOrDigit(c));

        private static string Told(string? text) => text == null ? "null" : $"'{string.Concat(text.Take(36).Select(c => c is > ' ' and < '\u007F' ? c.ToString() : $"<{(int)c:X4}>"))}' ({text.Length})";

        /// <summary>A vote is stored whatever the length of its address and its topic's id, and found again.</summary>
        [Theory]
        [InlineData(200, 32)]
        [InlineData(201, 32)]
        [InlineData(2_000, 32)]
        [InlineData(34, 2_000)]
        [InlineData(2_000, 2_000)]
        public void AVoteWithLongTexts_IsStored(int address, int topic)
        {
            var (who, on) = (new string('\u4e16', address), new string('\u4e16', topic));
            Assert.True(Vote.SaveVote(AVote(who, on)));
            Assert.Equal((who, on), Vote.GetVotes()!.FindAll().Select(v => (v.Address, v.TopicUID)).Single());
            Assert.True(HasVoted(who, on, exactly: true));
            Assert.False(Vote.SaveVote(AVote(who, on)));
            Assert.Single(Vote.GetVotes()!.FindAll());
        }

        /// <summary>The votes of a node that ran an earlier build are indexed when its database is opened, one with a long address among them; and the store of a new chain is indexed too.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TheStoreIsIndexed_WhereverItIsOpened(bool newChain)
        {
            Assert.True(Vote.GetVotes()!.DropIndex(Vote.VoterIndexName)); // as that build left it
            var longAddress = new string('l', 3_000);
            var kept = new[] { Voter, longAddress };
            foreach (var address in kept) Vote.GetVotes()!.Insert(AVote(address, Topic));
            VotesOfOthers(300);

            if (newChain)
            {
                DbContext.MigrateDbNewChainRef(); // its votes are none of the old chain's
                Assert.Empty(Vote.GetVotes()!.FindAll());
                foreach (var address in kept) Assert.True(Vote.SaveVote(AVote(address, Topic)));
            }
            else
            {
                DbContext.CloseDB();
                DbContext.Initialize();
                Assert.Equal(302, Vote.GetVotes()!.Count());
            }
            Assert.True(Indexed());
            var reads = BridgeStoreReads.OpenVotes();
            foreach (var address in kept) AllByTheVoter(reads.During(() => Assert.True(HasVoted(address, Topic))));
        }
    }
}
