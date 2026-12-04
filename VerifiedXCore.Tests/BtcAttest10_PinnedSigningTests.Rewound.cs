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
    /// ChainSecurity #507 (VerifiedX-Issues#661): a rewind deeper than the chain's own reorg bound (a fork resolution that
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
