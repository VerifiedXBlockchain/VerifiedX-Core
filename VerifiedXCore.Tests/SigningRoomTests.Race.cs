using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Starts that arrive together all passed the room's check before any of them was kept: the route loads the key and
    /// makes the nonce between that check and putting the session in. A session is now kept only if its room still has
    /// the place, judged one start at a time as it is put in.
    /// </summary>
    public partial class SigningRoomTests
    {
        private static SigningSession OpenSession(string leader, string hash) => new()
        {
            SessionId = Guid.NewGuid().ToString("N"), LeaderAddress = leader, MessageHash = hash, SmartContractUID = "race-vault", VaultUID = "race-vault",
            StartTimestamp = Now, LeaderStartTimestamp = Now, NonceSecret = new byte[] { (byte)'n', 0 },
        };

        [Fact]
        public void SessionsKeptTogether_AreHeldToTheLeadersRoom()
        {
            var kept = new ConcurrentBag<string>();
            var refused = new ConcurrentBag<string>();
            Parallel.For(0, 150, new ParallelOptions { MaxDegreeOfParallelism = 16 }, n =>
            {
                var session = OpenSession("race-leader", $"hash-{n}");
                if (FrostSessionStorage.TryKeepSigningSession(session, out var idTaken) is { } why) { Assert.False(idTaken); refused.Add(why); }
                else kept.Add(session.SessionId);
            });
            Assert.Equal(FrostSessionStorage.MAX_SIGNING_SESSIONS_PER_LEADER, kept.Count);
            Assert.Equal(FrostSessionStorage.MAX_SIGNING_SESSIONS_PER_LEADER, FrostSessionStorage.SigningSessions.Count);
            Assert.All(refused, why => Assert.Contains("signing sessions open here", why));
        }

        [Fact]
        public void ASessionWhoseIdIsTaken_IsNotKeptAndLeavesTheOtherAlone()
        {
            var first = OpenSession("leader-a", "hash-a");
            Assert.Null(FrostSessionStorage.TryKeepSigningSession(first, out _));
            var copy = OpenSession("leader-b", "hash-b");
            copy.SessionId = first.SessionId;
            Assert.NotNull(FrostSessionStorage.TryKeepSigningSession(copy, out var idTaken));
            Assert.True(idTaken);
            Assert.Same(first, FrostSessionStorage.SigningSessions[first.SessionId]);
        }

        [Fact]
        public async Task ConcurrentStartsOfOneHolder_OnAWatchedVault_KeepOneSessionForTheInput()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var starts = Enumerable.Range(0, 40).Select(_ => StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, Signers[0])).ToList();
            var answers = await Task.WhenAll(starts.Select(Post));
            Assert.Contains(answers, a => a.Code == HttpStatusCode.OK);
            // A newer start of the leader may replace an older one for the input; never more than its place are held.
            Assert.Equal(FrostSessionStorage.MAX_SIGNING_SESSIONS_PER_LEADER_AND_HASH, Places().Count(s => s.LeaderAddress == Signers[0].Address));
        }
    }
}
