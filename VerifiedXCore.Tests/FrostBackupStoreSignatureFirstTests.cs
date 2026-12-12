using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A peer's key backup store request is judged by its owner's signature before the node reads the contract it names:
    /// reading a contract's snapshot runs the contract's body, so a request without its owner's signature is refused
    /// before any contract runs. A signed request still has the contract's snapshot checked, and is stored. Requests go
    /// through the node's real route.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupStoreSignatureFirstTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly PrivateKey _ownerKey = new("secp256k1");
        private readonly string _ownerPub;
        private readonly string _owner;
        private const string Me = "xThisNodeValidator000000000000000";
        private const string Vault = "vault-store-order:1";
        private const string VaultElsewhere = "vault-store-order:2";
        private static readonly string GroupKey = "02" + new string('b', 64);
        private int _contractRuns;

        public FrostBackupStoreSignatureFirstTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"storeorder_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _ownerPub = "04" + Convert.ToHexString(_ownerKey.publicKey().toString()).ToLowerInvariant();
            _owner = AccountData.GetHumanAddress(_ownerPub);

            // The owner is an active validator: its REGISTER is in the last block.
            var tip = new Block
            {
                Height = 40, Hash = "h40-" + Guid.NewGuid().ToString("N"),
                Transactions = new List<VfxTx> { new VfxTx
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = _owner, ToAddress = _owner, Hash = "reg-owner",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = _owner, IPAddress = "10.0.7.1", FrostPublicKey = _ownerPub, IsS3C = false }),
                } },
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Me;
            VBTCValidatorRegistry.InvalidateCache();

            // A vault on chain whose snapshot holds the owner and this node.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Vault,
                ContractData = VbtcTestContracts.VaultContractData(Vault, _owner, "bc1qfixture", GroupKey, snapshot: new[] { _owner, Me }),
            });
            // And one whose snapshot holds the owner and another validator, not this node.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = VaultElsewhere,
                ContractData = VbtcTestContracts.VaultContractData(VaultElsewhere, _owner, "bc1qfixture2", GroupKey, snapshot: new[] { _owner, "xAnotherValidator00000000000000" }),
            });
            SmartContractMain.DecompileForTests = _ => Interlocked.Increment(ref _contractRuns);
            FrostPeerKeyBackup.ForgetStoreRequests();
        }

        public void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A store request signed by its owner, by another key, or carrying a signature that is no signature at all.</summary>
        public enum Signer { Owner, AnotherKey, Malformed }

        private Task<(HttpStatusCode Status, string Body)> StoreAsync(bool signedByOwner, string vault = Vault) =>
            StoreAsync(signedByOwner ? Signer.Owner : Signer.Malformed, vault);

        private async Task<(HttpStatusCode Status, string Body)> StoreAsync(Signer signer, string vault = Vault)
        {
            var timestamp = TimeUtil.GetTime();
            var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(new byte[200]);
            var hash = new string('a', 64);
            var message = FrostKeyBackupService.BuildStoreSignMessage(_owner, vault, timestamp, 1, GroupKey, hash, blob);
            var other = new PrivateKey("secp256k1");
            var signature = signer switch
            {
                Signer.Owner => SignatureService.CreateSignature(message, _ownerKey, _ownerPub),
                // A well-formed signature over the same message by another key, with that key's public key.
                Signer.AnotherKey => SignatureService.CreateSignature(message, other, "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant()),
                _ => "not-a-signature",
            };
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var body = JsonConvert.SerializeObject(new
            {
                OwnerAddress = _owner, SmartContractUID = vault, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = GroupKey,
                Version = 1, Timestamp = timestamp, Signature = signature,
            });
            var answer = await server.CreateClient().PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData(Signer.AnotherKey)]
        [InlineData(Signer.Malformed)]
        public async Task A_store_request_without_its_owners_signature_is_refused_before_any_contract_runs(Signer signer)
        {
            var (status, body) = await StoreAsync(signer);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("Invalid signature", body);
            Assert.Equal(0, _contractRuns);
            Assert.Null(FrostPeerKeyBackup.GetBackup(_owner, Vault));
        }

        [Fact]
        public async Task A_store_request_signed_by_its_owner_has_the_contracts_snapshot_checked_and_is_stored()
        {
            var (status, body) = await StoreAsync(signedByOwner: true);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("\"Success\":true", body);
            Assert.NotNull(FrostPeerKeyBackup.GetBackup(_owner, Vault));

            // The snapshot is still read for a signed request: a vault this node holds no share of is refused.
            var (elsewhere, elsewhereBody) = await StoreAsync(signedByOwner: true, VaultElsewhere);
            Assert.Equal(HttpStatusCode.Forbidden, elsewhere);
            Assert.Contains("not in the contract's DKG snapshot", elsewhereBody);
            Assert.Null(FrostPeerKeyBackup.GetBackup(_owner, VaultElsewhere));
        }

        /// <summary>A store request its owner signed, as one body: the same text can be sent to any node, any number of times.</summary>
        private string OwnerSignedBody(string vault, long timestamp)
        {
            var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(new byte[200]);
            var hash = new string('a', 64);
            var message = FrostKeyBackupService.BuildStoreSignMessage(_owner, vault, timestamp, 1, GroupKey, hash, blob);
            return JsonConvert.SerializeObject(new
            {
                OwnerAddress = _owner, SmartContractUID = vault, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = GroupKey,
                Version = 1, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, _ownerKey, _ownerPub),
            });
        }

        private static async Task<(HttpStatusCode Status, string Body)> PostAsync(string body)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var answer = await server.CreateClient().PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task A_signed_store_request_sent_again_is_refused_before_any_contract_runs()
        {
            var now = TimeUtil.GetTime();
            var request = OwnerSignedBody(Vault, now);
            var (first, firstBody) = await PostAsync(request);
            Assert.Equal(HttpStatusCode.OK, first);
            Assert.Contains("\"Success\":true", firstBody);
            var runs = _contractRuns;
            Assert.True(runs > 0);

            // The same signed request again, within its window: refused, and no contract runs for it.
            var (again, againBody) = await PostAsync(request);
            Assert.Equal(HttpStatusCode.Conflict, again);
            Assert.Contains("already received", againBody);
            Assert.Equal(runs, _contractRuns);

            // A request for a vault the node holds no share of, sent again: the second costs nothing either.
            var elsewhere = OwnerSignedBody(VaultElsewhere, now);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(elsewhere)).Status);
            runs = _contractRuns;
            Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(elsewhere)).Status);
            Assert.Equal(runs, _contractRuns);

            // The owner's next request (signed anew) is taken as before.
            var (next, nextBody) = await PostAsync(OwnerSignedBody(Vault, now + 1));
            Assert.Equal(HttpStatusCode.OK, next);
            Assert.Contains("\"Success\":true", nextBody);
        }

        [Fact]
        public async Task An_owner_past_its_store_requests_for_the_minute_is_refused_before_any_contract_runs()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<(HttpStatusCode Status, string Body)> Send(string body)
            {
                var answer = await client.PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"));
                return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
            }

            // As many requests as an owner may send in a minute, each signed anew: every one reads its contract and is stored.
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostPeerKeyBackup.StoreRequestsPerOwnerAMinute; i++)
            {
                var (status, body) = await Send(OwnerSignedBody(Vault, now - 120 + i));
                Assert.True(status == HttpStatusCode.OK, $"request {i}: {(int)status} {body}");
            }
            var runs = _contractRuns;
            Assert.True(runs >= FrostPeerKeyBackup.StoreRequestsPerOwnerAMinute);

            // The next ones, also signed anew, for this vault and for another: refused, and no contract runs for them.
            var (over, overBody) = await Send(OwnerSignedBody(Vault, now + 121));
            Assert.Equal(HttpStatusCode.TooManyRequests, over);
            Assert.Contains("Too many store requests", overBody);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(OwnerSignedBody(VaultElsewhere, now + 122))).Status);
            Assert.Equal(runs, _contractRuns);

            // A request without the owner's signature uses none of the owner's count, and another owner has its own.
            Assert.True(FrostPeerKeyBackup.TakeStoreRequest("xAnotherOwner", now));
        }

        [Fact]
        public async Task A_store_request_refused_for_its_owners_count_is_stored_when_sent_again_in_the_next_minute()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<(HttpStatusCode Status, string Body)> Send(string body)
            {
                var answer = await client.PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"));
                return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
            }

            var now = TimeUtil.GetTime();
            var taken = new List<string>();
            for (var i = 0; i < FrostPeerKeyBackup.StoreRequestsPerOwnerAMinute; i++)
            {
                taken.Add(OwnerSignedBody(Vault, now - 120 + i));
                Assert.Equal(HttpStatusCode.OK, (await Send(taken[i])).Status);
            }
            var late = OwnerSignedBody(Vault, now + 121);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(late)).Status);

            // The owner's next minute. Requests already taken, sent again by anyone, are refused as before and use none
            // of the owner's count for it.
            FrostPeerKeyBackup.AgeCountsForTests(60);
            var runs = _contractRuns;
            foreach (var body in taken)
                Assert.Equal(HttpStatusCode.Conflict, (await Send(body)).Status);
            Assert.Equal(runs, _contractRuns);

            // The request that was told to come back is the same body, and is stored now.
            var (status, text) = await Send(late);
            Assert.True(status == HttpStatusCode.OK, $"{(int)status} {text}");
            Assert.Contains("\"Success\":true", text);
            Assert.True(_contractRuns > runs);
            // And every other request of the minute is still the owner's to make.
            for (var i = 1; i < FrostPeerKeyBackup.StoreRequestsPerOwnerAMinute; i++)
                Assert.True(FrostPeerKeyBackup.TakeStoreRequest(_owner, TimeUtil.GetTime()));
        }

        [Fact]
        public void An_owners_store_requests_are_counted_by_the_minute()
        {
            const long start = 1_000_000;
            for (var i = 0; i < FrostPeerKeyBackup.StoreRequestsPerOwnerAMinute; i++)
                Assert.True(FrostPeerKeyBackup.TakeStoreRequest("xOwnerA", start + i % 60));
            Assert.False(FrostPeerKeyBackup.TakeStoreRequest("xOwnerA", start + 59));
            Assert.True(FrostPeerKeyBackup.TakeStoreRequest("xOwnerB", start + 59));   // each owner has its own count

            // An owner sending every backup it holds again, two a second for as long as it takes, is never refused.
            for (var second = 0; second < 600; second++)
                for (var i = 0; i < 2; i++)
                    Assert.True(FrostPeerKeyBackup.TakeStoreRequest("xOwnerC", start + second));

            // The next minute is a new count.
            Assert.True(FrostPeerKeyBackup.TakeStoreRequest("xOwnerA", start + 60));
        }
    }
}
