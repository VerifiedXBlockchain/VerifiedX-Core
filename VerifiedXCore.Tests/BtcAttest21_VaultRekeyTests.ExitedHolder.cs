using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key's holder that stops validating still has to sign for it while it holds coins: a replaced key's sweep needs
    /// the holders that made it, and a key is replaced because they left. The holder's node finds its share by the
    /// address it is filed under, not by its validator address, which is emptied when it stops; leaders ask it at the
    /// address they last saw it at, which is kept after the in-memory list of validators forgets it; and its share can
    /// still be backed up and recovered.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task AHolderThatExits_IsStillAskedForItsShare_AfterTheNodeListForgetsIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var request = await Mine(Request(vault.Uid, 0.001M));
            var pin = Assert.Single(Row(request, vault.Uid).Pins);
            var gone = Signers[3];
            var addresses = Signers.Select(s => s.Address).ToList();
            var me = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).First(a => a != gone.Address);
            var asked = new List<string[]>();
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced, BtcWithdrawalSigner.Reachable, BtcWithdrawalSigner.SignedCopyOnBitcoin, BtcWithdrawalSigner.SignAndBroadcast);
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                asked.Add(signers.Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToArray());
                return Task.FromResult((false, "", "", "not signed", (FrostCeremonyOutcome?)null));
            };
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, Math.Max(Tip, pin.PinnedAtVfxHeight + 10 * BtcWithdrawalSigner.TurnBlocks)); }

                // Every holder is active: each is asked where it registered.
                await Tick();
                Assert.Equal(addresses.OrderBy(a => a, StringComparer.Ordinal), Assert.Single(asked));

                // One exits, and this node's list of validators no longer has it.
                await ToNextEpoch(Signers.Take(3), leaving: new[] { gone });
                VBTCValidatorRegistry.InvalidateCache();
                Assert.DoesNotContain(VBTCValidatorRegistry.GetActiveValidators(), v => v.ValidatorAddress == gone.Address);
                Globals.NetworkValidators.TryRemove(gone.Address, out _);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);

                // It still holds its share of the key the coins are under: it is still asked, where it was last seen.
                await Tick();
                Assert.Equal(2, asked.Count);
                Assert.Contains(gone.Address, asked[1]);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, BtcWithdrawalSigner.Reachable, BtcWithdrawalSigner.SignedCopyOnBitcoin, BtcWithdrawalSigner.SignAndBroadcast) = prior;
                BtcWithdrawalSigner.CeremonyForTests = null;
                BtcWithdrawalSigner.ForgetAttempts();
                BtcWithdrawalSigner.ForgetWithheld();
            }
        }

        [Fact]
        public async Task ANodeThatStopsValidating_StillServesItsShareAsItsHolder_AndAfterARestart()
        {
            var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
            var gone = Signers[3];
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = vault, ValidatorAddress = gone.Address, KeyPackage = $"kp|{vault}|{gone.Address}", PubkeyPackage = "pkp|" + vault,
                GroupPublicKey = old.GroupKeyHex, CreatedTimestamp = TimeUtil.GetTime(),
            }));
            var priorValidator = Globals.ValidatorAddress;
            FrostHolderIdentity.ForgetForTests();
            Globals.ValidatorAddress = gone.Address;
            try
            {
                // It stops validating: its validator address is emptied, its share stays filed under it.
                await P2PValidatorClient.DisconnectValidators();
                Assert.Equal("", Globals.ValidatorAddress);
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);

                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var answer = await server.CreateClient().GetAsync($"/frost/key/pubkey/{vault}");
                var body = await answer.Content.ReadAsStringAsync();
                Assert.True(answer.StatusCode == HttpStatusCode.OK, body);
                Assert.Equal("pkp|" + vault, JObject.Parse(body)["PubkeyPackage"]!.ToString());

                // After a restart nothing is remembered: the one address its shares are filed under is its own, and as
                // that address holds a share of a key with coins, startup runs the signing server for it.
                FrostHolderIdentity.ForgetForTests();
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);
                Assert.True(FrostHolderIdentity.HoldsLiveKey(FrostHolderIdentity.Current));
                Assert.Equal(gone.Address, FrostHolderIdentity.For(vault, null));
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                FrostHolderIdentity.ForgetForTests();
            }
        }

        [Fact]
        public async Task AHolderThatExited_WithCoinsStillUnderItsKey_CanStillBackUpAndRecoverItsShare()
        {
            var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
            var gone = Signers[3];
            var peer = Signers[0];
            FrostHolderIdentity.ForgetForTests();
            VBTCValidatorRegistry.InvalidateCache();
            Assert.DoesNotContain(VBTCValidatorRegistry.GetActiveValidators(), v => v.ValidatorAddress == gone.Address);
            Assert.True(FrostHolderIdentity.HoldsLiveKey(gone.Address));
            var stranger = NewKey();
            Assert.False(FrostHolderIdentity.HoldsLiveKey(stranger.Address));

            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.FrostFFIAvailable);
            Globals.ValidatorAddress = peer.Address;
            Globals.IsChainSynced = true;
            Globals.FrostFFIAvailable = true;
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var client = server.CreateClient();
                async Task<(HttpStatusCode Code, string Body)> Post(string route, object request)
                {
                    var r = await client.PostAsync(route, new StringContent(JsonConvert.SerializeObject(request), Encoding.UTF8, "application/json"));
                    return (r.StatusCode, await r.Content.ReadAsStringAsync());
                }
                object Store(V owner)
                {
                    var timestamp = TimeUtil.GetTime();
                    var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("backup of " + vault));
                    var hash = new string('a', 64);
                    var message = FrostKeyBackupService.BuildStoreSignMessage(owner.Address, vault, timestamp, 1, old.GroupKeyHex, hash, blob);
                    return new
                    {
                        OwnerAddress = owner.Address, SmartContractUID = vault, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = old.GroupKeyHex,
                        Version = 1, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, owner.Key, owner.Pub),
                    };
                }
                object Recover(V requester)
                {
                    var timestamp = TimeUtil.GetTime();
                    var message = FrostKeyBackupService.BuildRecoverySignMessage(requester.Address, peer.Address, timestamp);
                    return new { RequesterAddress = requester.Address, PeerAddress = peer.Address, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, requester.Key, requester.Pub) };
                }

                var stored = await Post("/frost/backup/store", Store(gone));
                Assert.True(stored.Code == HttpStatusCode.OK, stored.Body);
                var recovered = await Post("/frost/backup/recover", Recover(gone));
                Assert.True(recovered.Code == HttpStatusCode.OK, recovered.Body);
                Assert.Equal(vault, JObject.Parse(recovered.Body)["Backups"]!.Single()["SmartContractUID"]!.ToString());

                // One that is neither a validator nor a holder of a key with coins is still refused.
                Assert.Equal(HttpStatusCode.Forbidden, (await Post("/frost/backup/store", Store(stranger))).Code);
                Assert.Equal(HttpStatusCode.Forbidden, (await Post("/frost/backup/recover", Recover(stranger))).Code);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.FrostFFIAvailable) = prior;
                FrostHolderIdentity.ForgetForTests();
            }
        }
    }
}
