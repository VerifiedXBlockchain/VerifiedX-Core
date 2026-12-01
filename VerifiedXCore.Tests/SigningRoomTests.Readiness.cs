using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin transaction a validator helps sign is final, and what it signs for is read from its own chain, which is
    /// not: a rewind onto the majority's branch takes the record with it while the signature stays. A signer of a vault
    /// the chain watches gave its share whatever state its node was in (not synced, stalled, holding another chain than
    /// most of its peers). It now opens a signing session only when it would also sign a mint on Base. A session already
    /// open still gets its share, because a share refused at Round 2 fails the whole ceremony. Through
    /// <c>/frost/sign/start</c> and Round 2.
    /// </summary>
    public partial class SigningRoomTests
    {
        private static void SetForkDetection(string property, string value) =>
            typeof(ForkDetectionService).GetProperty(property)!.GetSetMethod(nonPublic: true)!.Invoke(null, new object[] { value });

        [Fact]
        public async Task ASignerOfAWatchedVault_OpensNoSession_WhileItsNodeIsNotReadyToSign_AndStillGivesTheShareOfOneAlreadyOpen()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(vault.Script, coins: 1, sats: 150_000);
            var (request, pinned) = await Withdraw(vault.Uid, 0.001M);
            HoldShare(vault.Uid);
            Serve();
            var leader = Signers[0];
            var (priorSync, priorFork) = (ForkDetectionService.SyncState, ForkDetectionService.ForkStatusText);
            try
            {
                async Task Refused(string because)
                {
                    var start = StartOf(vault.Uid, vault.Script, request.Hash, pinned, leader);
                    var (code, body) = await Post(start);
                    Assert.True(code == HttpStatusCode.Conflict, $"{(int)code} {body}");
                    Assert.Contains(because, body);
                    Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(start.SessionId));
                }

                Globals.IsChainSynced = false;
                await Refused("not at the network's height");
                Globals.IsChainSynced = true;

                SetForkDetection(nameof(ForkDetectionService.SyncState), "Stalled");
                await Refused("chain is stalled");
                SetForkDetection(nameof(ForkDetectionService.SyncState), "Healthy");

                SetForkDetection(nameof(ForkDetectionService.ForkStatusText), "Resolving");
                await Refused("holds another chain");
                SetForkDetection(nameof(ForkDetectionService.ForkStatusText), priorFork);

                // Ready again: the session is opened. Its share is given even if the node stalls before Round 2.
                var open = await Taken(StartOf(vault.Uid, vault.Script, request.Hash, pinned, leader));
                SetForkDetection(nameof(ForkDetectionService.SyncState), "Stalled");
                await ShareGiven(open, leader);
            }
            finally
            {
                Globals.IsChainSynced = true;
                SetForkDetection(nameof(ForkDetectionService.SyncState), priorSync);
                SetForkDetection(nameof(ForkDetectionService.ForkStatusText), priorFork);
            }
        }
    }
}
