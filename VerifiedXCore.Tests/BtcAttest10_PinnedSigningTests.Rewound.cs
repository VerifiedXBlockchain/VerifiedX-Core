using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A rewind deeper than the chain's own reorg bound (a fork resolution that
    /// restores a snapshot, a stall recovery, an operator's rollback) takes a watched vault's withdrawal request and its pin
    /// away, while a signing session opened for them lives on. Round 2 used to check neither for a watched vault, and a
    /// node not at the network's height was not held back for one, so holders gave their shares for a withdrawal that no
    /// longer existed on VFX. A share is now given only while the payment and the transaction fixed for it are in state.
    /// </summary>
    public partial class BtcAttest10_PinnedSigningTests
    {
        /// <summary>What a rewind past the pin's block leaves: no request row, no withdrawal row with its pin.</summary>
        private static void RewindAway(string requestHash, string vaultUid)
        {
            VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!.DeleteMany(r => r.TransactionHash == requestHash);
            BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Delete(BtcWithdrawals.RefOf(requestHash, vaultUid));
        }

        [Fact]
        public async Task AWatchedVaultsWithdrawal_RewoundAwayAfterItsSessionOpened_GetsNoShare()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins);
            var pinned = BtcTx.Parse(pin.TxHex, Network.Main);
            await Apply(pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks);
            var (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address));
            Assert.True(signs, why);
            Assert.Null(FrostSigningAuthorization.WatchedPaymentNoLongerPinned(request.Hash, vault.Uid, pin.Txid));
            // Another transaction than the one fixed is no share's either.
            Assert.NotNull(FrostSigningAuthorization.WatchedPaymentNoLongerPinned(request.Hash, vault.Uid, new string('a', 64)));

            // The pin alone gone (its withdrawal row rewound, the request row not yet): no share.
            BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Delete(BtcWithdrawals.RefOf(request.Hash, vault.Uid));
            Assert.Contains("not recorded for the vault in state", FrostSigningAuthorization.WatchedPaymentNoLongerPinned(request.Hash, vault.Uid, pin.Txid));
            // Both gone.
            RewindAway(request.Hash, vault.Uid);
            Assert.Contains("no longer recorded", FrostSigningAuthorization.WatchedPaymentNoLongerPinned(request.Hash, vault.Uid, pin.Txid));
        }

        /// <summary>Through the route: a session open for the withdrawal, then the rewind, then Round 2.</summary>
        [Fact]
        public async Task RoundTwo_ForAWatchedVaultsWithdrawalRewoundAway_IsRefusedBeforeTheNonceIsUsed()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins);
            await Apply(pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks);
            var leader = Signers[2];
            var sessionId = System.Guid.NewGuid().ToString();
            var timestamp = TimeUtil.GetTime();
            var leaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{sessionId}.{leader.Address}.{timestamp}", leader.Key, leader.Pub);
            var priorValidator = Globals.ValidatorAddress;
            Globals.ValidatorAddress = Signers[0].Address;
            FrostSessionStorage.SigningSessions.TryAdd(sessionId, new SigningSession
            {
                SessionId = sessionId, LeaderAddress = leader.Address, StartTimestamp = TimeUtil.GetTime(), LeaderStartTimestamp = timestamp,
                SmartContractUID = vault.Uid, WithdrawalRequestHash = request.Hash, BtcTxId = pin.Txid, MyKeyPackage = "{}",
            });
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var client = server.CreateClient();
                async Task<(System.Net.HttpStatusCode Code, string Body)> Round2()
                {
                    const string nonces = "{}";
                    var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/frost/sign/round2/{sessionId}")
                    { Content = new System.Net.Http.StringContent(nonces, System.Text.Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation("X-Frost-Leader", leader.Address);
                    req.Headers.TryAddWithoutValidation("X-Frost-Timestamp", timestamp.ToString());
                    req.Headers.TryAddWithoutValidation("X-Frost-Signature", leaderSignature);
                    req.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.SigningContentHeader,
                        VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningRound2Message(sessionId, nonces), leader.Key, leader.Pub));
                    var r = await client.SendAsync(req);
                    return (r.StatusCode, await r.Content.ReadAsStringAsync());
                }

                // The pin alone gone (the request row still there): the pin check refuses, before the nonce is used.
                BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Delete(BtcWithdrawals.RefOf(request.Hash, vault.Uid));
                Assert.NotNull(VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid));
                var unpinned = await Round2();
                Assert.True(unpinned.Code == System.Net.HttpStatusCode.Conflict, unpinned.Body);
                Assert.Contains("not recorded for the vault in state", unpinned.Body);
                Assert.False(FrostSessionStorage.SigningSessions[sessionId].NonceConsumed);

                RewindAway(request.Hash, vault.Uid);
                var refused = await Round2();
                Assert.True(refused.Code == System.Net.HttpStatusCode.Conflict, refused.Body);
                // The withdrawal check refuses the missing row first; the pin check stands behind it (shown above).
                Assert.Contains("not found", refused.Body);
                Assert.False(FrostSessionStorage.SigningSessions[sessionId].NonceConsumed);
            }
            finally
            {
                FrostSessionStorage.SigningSessions.TryRemove(sessionId, out _);
                Globals.ValidatorAddress = priorValidator;
            }
        }

        /// <summary>
        /// A restore that begins after Round 2 has made its checks marks the records of what it takes away, and this signing's may be written after it read them: a record that
        /// nothing says was signed on a chain that was left. No share leaves then, whether the restore still runs, has ended or has failed; with none, it does. Through the route, with a real key.
        /// </summary>
        [Theory]
        [InlineData("no restore")]
        [InlineData("one runs")]
        [InlineData("one ended")]
        [InlineData("one failed")]
        public async Task RoundTwo_WhileARestoreBegins_GivesNoShare(string restore)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins);
            await Apply(pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks);
            var (leader, sighash) = (Signers[2], new string('a', 64));
            var (keys, _) = FrostAggregateParticipantOrderTests.RealDkg();
            var holders = FrostAggregateParticipantOrderTests.DkgParticipants;
            var commitments = holders.Take(3).ToDictionary(h => h, h => FrostNative.SignRound1Nonces(keys[h]));
            var session = new SigningSession
            {
                SessionId = System.Guid.NewGuid().ToString(), LeaderAddress = leader.Address, StartTimestamp = TimeUtil.GetTime(), LeaderStartTimestamp = TimeUtil.GetTime(),
                SmartContractUID = vault.Uid, WithdrawalRequestHash = request.Hash, BtcTxId = pin.Txid, TxInputOutpoints = pin.Inputs, MessageHash = sighash, MyKeyPackage = keys[holders[0]],
                NonceSecret = commitments[holders[0]].Item2, SignerAddresses = holders.Take(3).ToList(), StoredParticipantOrder = holders.ToList(), RequiredThreshold = 51,
            };
            session.Round1Nonces.TryAdd(holders[0], commitments[holders[0]].Item1);
            VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.RecordSigningStarted(vault.Uid, request.Hash, session.SessionId, 0, sighash, transactionScope: FrostSigningAuthorization.SigningScope(vault.Uid, pin.Txid));
            var prior = (Globals.ValidatorAddress, Globals.FrostFFIAvailable, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, Globals.LastBlock.Timestamp);
            (Globals.ValidatorAddress, Globals.FrostFFIAvailable, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, Globals.LastBlock.Timestamp) = (holders[0], true, true, false, false, TimeUtil.GetTime());
            FrostSessionStorage.SigningSessions.TryAdd(session.SessionId, session);
            FrostSignedWithdrawalEvidence.BeforeRecordForTests = () =>
            {
                if (restore == "one runs") SnapshotRestoreUtility.SetRestoreRunningForTests(true);
                if (restore == "one ended") RewindAway(request.Hash, vault.Uid);
                if (restore != "one failed") return;
                BlockRollbackUtility.WipeChainDerivedState();
                SnapshotRestoreUtility.SetStateDestroyedForTests();
            };
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var nonces = JsonConvert.SerializeObject(commitments.ToDictionary(c => c.Key, c => c.Value.Item1));
                var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/frost/sign/round2/{session.SessionId}")
                { Content = new System.Net.Http.StringContent(nonces, System.Text.Encoding.UTF8, "application/json") };
                req.Headers.TryAddWithoutValidation("X-Frost-Leader", leader.Address);
                req.Headers.TryAddWithoutValidation("X-Frost-Timestamp", session.LeaderStartTimestamp.ToString());
                req.Headers.TryAddWithoutValidation("X-Frost-Signature", VerifiedXCore.Services.SignatureService.CreateSignature($"{session.SessionId}.{leader.Address}.{session.LeaderStartTimestamp}", leader.Key, leader.Pub));
                req.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.SigningContentHeader,
                    VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningRound2Message(session.SessionId, nonces), leader.Key, leader.Pub));
                var answer = await server.CreateClient().SendAsync(req);
                var body = await answer.Content.ReadAsStringAsync();

                Assert.True(answer.StatusCode == (restore == "no restore" ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Conflict), body);
                Assert.Equal(pin.Txid, Assert.Single(FrostSignedWithdrawalEvidence.AllFor(request.Hash)).BtcTxId);
                Assert.Equal(restore == "no restore", body.Contains("SignatureShare"));
                Assert.Equal(restore == "no restore", session.Round2Shares.Count == 1);              // nor may it be fetched later
            }
            finally
            {
                FrostSignedWithdrawalEvidence.BeforeRecordForTests = null;
                SnapshotRestoreUtility.SetRestoreRunningForTests(false);
                SnapshotRestoreUtility.ClearStateDestroyed();
                FrostSessionStorage.SigningSessions.TryRemove(session.SessionId, out _);
                (Globals.ValidatorAddress, Globals.FrostFFIAvailable, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, Globals.LastBlock.Timestamp) = prior;
            }
        }

        /// <summary>A watched vault's signer that is not at the network's height gives no share either.</summary>
        [Fact]
        public async Task AWatchedVaultsSigner_NotAtTheNetworksHeight_GivesNoShare()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            try
            {
                Globals.IsChainSynced = false;
                Assert.Contains("chain not synced", FrostSigningAuthorization.NotAtNetworkHeightToSign(vault.Uid));
                Globals.IsChainSynced = true;
                Globals.IsResyncing = true;
                Assert.Contains("resyncing", FrostSigningAuthorization.NotAtNetworkHeightToSign(vault.Uid));
            }
            finally
            {
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
            }
        }
    }
}
