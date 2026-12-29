using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A share restored from peers is this validator's share of the key the chain records: a copy that opens and names the
    /// right group key is not enough. What does not check out is not restored, takes no held share's place and is not sent
    /// on as the new backup, and a good copy another peer holds is still restored. Run as a node runs it: the recovery
    /// asks its peers, or the operator's route does, and what goes out to peers is what they receive.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FrostShareRecoveryCheckTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly HttpClient _priorHttp = FrostKeyBackupService.BackupHttpForTests;
        private readonly string _me;
        private readonly string _storedKey;
        private readonly Network _network = new();
        private static readonly string[] Others = { "xHolder1", "xHolder2", "xHolder3", "xHolder4" };

        /// <summary>The other holders' nodes: they take every backup sent to them, and give the public key package they hold when asked.</summary>
        private sealed class Network : HttpMessageHandler
        {
            /// <summary>The backups sent to peers.</summary>
            public readonly ConcurrentQueue<(string Uid, string Blob)> Stored = new();
            /// <summary>What each holder answers for its public key package, by its network address; one not listed does not answer.</summary>
            public readonly ConcurrentDictionary<string, string> Packages = new();
            /// <summary>Given, what every holder answers for each key.</summary>
            public Func<string, string?>? PackageOf;
            /// <summary>How long each holder takes to answer for a package.</summary>
            public TimeSpan Delay;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/frost/backup/store")
                {
                    var body = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Stored.Enqueue(((string)body["SmartContractUID"]!, (string)body["EncryptedBlob"]!));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":true}") };
                }
                if (path.StartsWith("/frost/key/pubkey/") && PackageOf != null && PackageOf(Uri.UnescapeDataString(path.Substring("/frost/key/pubkey/".Length))) == null)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path.StartsWith("/frost/key/pubkey/") && (PackageOf?.Invoke(Uri.UnescapeDataString(path.Substring("/frost/key/pubkey/".Length))) ?? Packages.GetValueOrDefault(request.RequestUri.Host)) is { } package)
                {
                    await Task.Delay(Delay, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, PubkeyPackage = package })) };
                }
                throw new HttpRequestException("no answer");
            }
        }

        public FrostShareRecoveryCheckTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sharecheck_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(pub);
            _storedKey = "00" + Convert.ToHexString(key.secret.ToByteArray(isUnsigned: true, isBigEndian: true)).ToLowerInvariant();
            AccountData.GetAccounts().InsertSafe(new Account { Address = _me, PublicKey = pub, PrivateKey = _storedKey });
            Globals.ValidatorAddress = _me;
            Globals.IsChainSynced = true;
            // This validator and the other holders are active validators: the operator's route asks those.
            var tip = new Block
            {
                Height = 50, Hash = "h50-" + Guid.NewGuid().ToString("N"),
                Transactions = Others.Append(_me).Select((a, i) => new VfxTx
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = a, ToAddress = a, Hash = "reg-" + a,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = a, IPAddress = AddressOf(a), FrostPublicKey = pub, IsS3C = false }),
                }).ToList(),
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;
            VBTCValidatorRegistry.InvalidateCache();
            FrostKeyBackupService.BackupHttpForTests = new HttpClient(_network);
        }

        public void Dispose()
        {
            FrostKeyBackupService.FetchFromPeerForTests = null;
            FrostKeyBackupService.BackupHttpForTests = _priorHttp;
            Globals.ValidatorAddress = _priorValidator!;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string AddressOf(string holder) => "10.0.0." + (Array.IndexOf(Others, holder) + 2);

        private static int _made;
        private TestVaultKey NewKey(string? uid = null) => TestVaultKey.Deal(uid ?? $"{Guid.NewGuid():N}:{1_700_000_000 + Interlocked.Increment(ref _made)}", Others.Append(_me));

        /// <summary>A copy of <paramref name="share"/> as a peer returns it: in the form before the marker, or in the current one.</summary>
        private FrostKeyBackupService.BackupRecoveryItem CopyOf(FrostValidatorKeyStore share, bool earlierForm = true)
        {
            if (earlierForm) return FrostBackupKeySpellingTests.WrittenBeforeThisBuild(_storedKey, share.SmartContractUID, share, markedForm: false);
            var (blob, hash) = FrostKeyBackupService.EncryptKeyPackage(_me, share.SmartContractUID, share);
            return new() { SmartContractUID = share.SmartContractUID, EncryptedBlob = blob!, PlaintextHash = hash! };
        }

        /// <summary>The holders' nodes answer a recovery with these copies, one after another in this order; one given null does not answer.</summary>
        private static void PeersReturn(params FrostKeyBackupService.BackupRecoveryItem?[] copies)
        {
            var turns = copies.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            var asked = new ConcurrentDictionary<string, int>();
            FrostKeyBackupService.FetchFromPeerForTests = async peer =>
            {
                var place = Array.IndexOf(Others, peer.ValidatorAddress);
                // The first time, each answers after the one before it.
                if (asked.AddOrUpdate(peer.ValidatorAddress, 1, (_, n) => n + 1) == 1 && place > 0) await turns[place - 1].Task.WaitAsync(TimeSpan.FromSeconds(20));
                if (place < turns.Length) _ = Task.Delay(50).ContinueWith(_ => turns[place].TrySetResult());
                return copies[place] is { } copy ? new() { copy } : null;
            };
        }

        /// <summary>Recovers from the peers: as the node does by itself, or through the operator's route.</summary>
        private async Task<int> Recover(bool operatorRoute, bool onlyMissing = false)
        {
            if (!operatorRoute)
                return (await FrostKeyBackupService.RecoverKeysFromPeers(_me, Others.Select(a => new VBTCValidator { ValidatorAddress = a, IPAddress = AddressOf(a), IsActive = true }).ToList(), onlyMissing)).Restored;
            var http = new DefaultHttpContext();
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
            var answer = await new ValidatorController { ControllerContext = new ControllerContext { HttpContext = http } }.FrostKeyRecover();
            return (int)JObject.Parse((string)((OkObjectResult)answer.Result!).Value!)["recoveredKeyPackages"]!;
        }

        /// <summary>The shares sent to peers as this validator's backup of <paramref name="uid"/>, once what was queued has gone out.</summary>
        private async Task<List<string>> SharesSentToPeers(string uid)
        {
            await Task.Delay(400);
            return _network.Stored.Where(s => s.Uid == uid).Select(s => FrostKeyBackupService.DecryptKeyPackage(_me, uid, s.Blob)!.KeyPackage).Distinct().ToList();
        }

        /// <summary>This validator's record with something in it changed by whoever holds the copy; the group key stays the vault's.</summary>
        private FrostValidatorKeyStore Altered(TestVaultKey key, string how)
        {
            var share = key.Share(_me);
            var package = JObject.Parse(share.KeyPackage);
            switch (how)
            {
                case "one digit of the share":
                    var digits = ((string)package["signing_share"]!).ToCharArray();
                    digits[40] = digits[40] == '0' ? '1' : '0';
                    package["signing_share"] = new string(digits);
                    break;
                case "another holder's share": return With(key.Share(Others[1]).KeyPackage, share.PubkeyPackage);
                case "a share made up with a package that lists it": return key.ForgedFor(_me);
                case "the opposite group key": package["verifying_key"] = "03" + key.GroupKey.Substring(2); break; // (dealt keys have 02)
                case "more signers needed": package["min_signers"] = key.Threshold + 1; break;
                case "a member the library does not know": package["note"] = "x"; break;
                case "the share under another place": package["identifier"] = "0000000000000000000000000000000000000000000000000000000000000009"; break;
                default: throw new ArgumentException(how);
            }
            return With(package.ToString(Formatting.None), share.PubkeyPackage);

            FrostValidatorKeyStore With(string keyPackage, string pubkeyPackage) { share.KeyPackage = keyPackage; share.PubkeyPackage = pubkeyPackage; return share; }
        }

        public static IEnumerable<object[]> Alterations =>
            from how in new[] { "one digit of the share", "another holder's share", "a share made up with a package that lists it", "the opposite group key", "more signers needed", "a member the library does not know", "the share under another place" }
            from operatorRoute in new[] { false, true }
            select new object[] { how, operatorRoute };

        [Theory]
        [MemberData(nameof(Alterations))]
        public async Task An_altered_backup_that_names_the_right_group_key_is_not_restored_and_not_sent_to_peers(string how, bool operatorRoute)
        {
            var key = NewKey().OnChain();
            var altered = CopyOf(Altered(key, how));
            PeersReturn(altered, altered, altered, altered);

            Assert.Equal(0, await Recover(operatorRoute));

            Assert.Null(FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me));
            Assert.Empty(await SharesSentToPeers(key.Uid));
        }

        [Theory]
        [MemberData(nameof(Alterations))]
        public async Task An_altered_backup_does_not_take_the_place_of_a_held_share(string how, bool operatorRoute)
        {
            var key = NewKey().OnChain();
            var held = key.Share(_me);
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(held));
            var altered = CopyOf(Altered(key, how));
            PeersReturn(altered, altered, altered, altered);

            Assert.Equal(0, await Recover(operatorRoute));

            var kept = FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!;
            Assert.Equal(held.KeyPackage, kept.KeyPackage);
            Assert.Equal(held.PubkeyPackage, kept.PubkeyPackage);
            Assert.Equal(new[] { held.KeyPackage }, await SharesSentToPeers(key.Uid)); // its own backup, from the save above
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task A_good_copy_from_another_peer_is_restored_whichever_comes_first(bool alteredFirst, bool operatorRoute)
        {
            var key = NewKey().OnChain();
            var good = CopyOf(key.Share(_me));
            var forged = CopyOf(key.ForgedFor(_me));
            if (alteredFirst) PeersReturn(forged, forged, forged, good); else PeersReturn(good, forged, forged, forged);

            Assert.Equal(1, await Recover(operatorRoute));

            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
            Assert.Equal(new[] { key.Share(_me).KeyPackage }, await SharesSentToPeers(key.Uid));
        }

        /// <summary>The holders' nodes answer for their public key package with these, one each in order; one given null does not answer.</summary>
        private void HoldersHave(params string?[] packages)
        {
            for (var i = 0; i < Others.Length; i++)
                if (i < packages.Length && packages[i] is { } package) _network.Packages[AddressOf(Others[i])] = package;
                else _network.Packages.TryRemove(AddressOf(Others[i]), out _);
        }

        /// <summary>Ways the chain records a key, and whether it has the hash of the key's public package.</summary>
        public static IEnumerable<object[]> KeysOnChain =>
            from chain in new[] { "attested", "completion proof", "attested without the hash", "completion proof of another package", "later key", "later key without the hash", "filed under its ceremony" }
            from earlierForm in new[] { true, false }
            select new object[] { chain, earlierForm };

        /// <summary>A key recorded on chain that way, and this validator's record of it, filed as its holders file it.</summary>
        private (TestVaultKey Key, FrostValidatorKeyStore Share) Recorded(string chain)
        {
            FrostKeyShareBinding.ResetForTests();
            var key = NewKey();
            switch (chain)
            {
                case "attested": return (key.OnChain(), key.Share(_me));
                case "completion proof": return (key.OnChain(TestVaultKey.ProofOf.CompletionHash), key.Share(_me));
                case "attested without the hash": return (key.OnChain(TestVaultKey.ProofOf.AttestedWithoutHash), key.Share(_me));
                case "completion proof of another package": return (key.OnChain(TestVaultKey.ProofOf.CompletionHash, TestVaultKey.HashOf("another")), key.Share(_me));
                case "later key":
                case "later key without the hash":
                    return (key.AsLaterKeyOf(NewKey().OnChain(), withHash: chain == "later key"), key.Share(_me));
                default: return (key.OnChain(TestVaultKey.ProofOf.CompletionHash), key.Share(_me, filedUnder: Guid.NewGuid().ToString()));
            }
        }

        [Theory]
        [MemberData(nameof(KeysOnChain))]
        public async Task An_honest_backup_of_either_form_is_restored_however_the_chain_records_its_key(string chain, bool earlierForm)
        {
            var (key, share) = Recorded(chain);
            var copy = CopyOf(share, earlierForm);
            PeersReturn(copy, copy, copy, copy);
            HoldersHave(key.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage); // one does not answer

            Assert.Equal(1, await Recover(operatorRoute: false));

            // Under the vault's own id, also a copy that came under the id of its ceremony.
            var restored = Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages());
            Assert.Equal(key.Uid, restored.SmartContractUID);
            Assert.Equal((share.KeyPackage, share.PubkeyPackage, share.GroupPublicKey, share.ParticipantOrderJson), (restored.KeyPackage, restored.PubkeyPackage, restored.GroupPublicKey, restored.ParticipantOrderJson));
            Assert.True(restored.RestoredFromPeersAt > 0);
        }

        [Theory]
        [MemberData(nameof(KeysOnChain))]
        public async Task A_forged_backup_is_not_restored_and_the_good_copy_is_however_the_chain_records_the_key(string chain, bool earlierForm)
        {
            var (key, share) = Recorded(chain);
            var forgedShare = key.ForgedFor(_me);
            forgedShare.SmartContractUID = share.SmartContractUID;
            var forged = CopyOf(forgedShare, earlierForm);
            // Its maker is a holder too, and answers with the package it made.
            HoldersHave(forgedShare.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage);
            PeersReturn(forged, forged, forged, forged);
            Assert.Equal(0, await Recover(operatorRoute: false));
            Assert.Empty(FrostValidatorKeyStore.GetAllKeyPackages());

            PeersReturn(forged, forged, forged, CopyOf(share, earlierForm));
            Assert.Equal(1, await Recover(operatorRoute: false));
            Assert.Equal(share.KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
            Assert.Equal(new[] { share.KeyPackage }, await SharesSentToPeers(key.Uid));
        }

        /// <summary>
        /// The chain has no hash of this key's package: fewer than most of its other holders say nothing, whether they agree on a
        /// made-up package or do not answer. The copy waits, and a held share stays.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Half_of_the_other_holders_confirm_no_copy(bool shareIsHeld)
        {
            var key = NewKey().OnChain(TestVaultKey.ProofOf.AttestedWithoutHash);
            if (shareIsHeld) Assert.True(FrostValidatorKeyStore.SaveKeyPackage(key.Share(_me)));
            var forgedShare = key.ForgedFor(_me);
            var forged = CopyOf(forgedShare);
            PeersReturn(forged, forged, null, null);
            HoldersHave(forgedShare.PubkeyPackage, forgedShare.PubkeyPackage);
            var peers = Others.Select(a => new VBTCValidator { ValidatorAddress = a, IPAddress = AddressOf(a), IsActive = true }).ToList();

            var result = await FrostKeyBackupService.RecoverKeysFromPeers(_me, peers);
            Assert.Equal(0, result.Restored);
            Assert.Equal(new[] { key.Uid }, result.Unconfirmed);
            Assert.Equal(shareIsHeld ? key.Share(_me).KeyPackage : null, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)?.KeyPackage);

            // The honest copy waits the same way until one holder more answers.
            PeersReturn(forged, CopyOf(key.Share(_me)), null, null);
            HoldersHave(forgedShare.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage);
            Assert.Equal(new[] { key.Uid }, (await FrostKeyBackupService.RecoverKeysFromPeers(_me, peers)).Unconfirmed);
            HoldersHave(forgedShare.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage);
            result = await FrostKeyBackupService.RecoverKeysFromPeers(_me, peers);
            if (!shareIsHeld) Assert.Equal(new[] { key.Uid }, result.RestoredContracts);
            Assert.Empty(result.Unconfirmed);
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        }

        /// <summary>The holders' answers are what their own nodes give at their route.</summary>
        [Fact]
        public async Task A_holders_node_gives_the_package_the_check_asks_for()
        {
            var key = NewKey().OnChain(TestVaultKey.ProofOf.AttestedWithoutHash);
            var copy = CopyOf(key.Share(_me));
            PeersReturn(copy, copy, copy, copy);
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(key.Share(Others[0]))); // this process is the holders' node as well
            Globals.ValidatorAddress = Others[0];
            using var node = new Microsoft.AspNetCore.TestHost.TestServer(new Microsoft.AspNetCore.Hosting.WebHostBuilder().UseStartup<FrostStartup>());
            FrostKeyBackupService.BackupHttpForTests = node.CreateClient();

            Assert.Equal(1, await Recover(operatorRoute: false));
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        }

        /// <summary>A key with no vault on chain yet has nothing to be checked against: its copy waits, and takes nobody's place meanwhile.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_backup_of_a_key_that_is_not_on_chain_yet_is_restored_once_it_is(bool operatorRoute)
        {
            var key = NewKey();
            var good = CopyOf(key.Share(_me));
            var ofAnotherKey = CopyOf(NewKey(key.Uid).Share(_me));
            PeersReturn(ofAnotherKey, good, good, good);

            Assert.Equal(0, await Recover(operatorRoute));
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me));

            key.OnChain();
            Assert.Equal(1, await Recover(operatorRoute));
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        }

        /// <summary>What a recovery that asks its peers twice says is still to be checked joins both askings, less what was restored.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Both_askings_count_for_what_is_still_to_be_checked(bool restoredByTheSecond)
        {
            var key = NewKey();
            var copy = CopyOf(key.Share(_me));
            var asked = 0;
            // One holder answers with the copy, the others not at all: every one is asked once more.
            FrostKeyBackupService.FetchFromPeerForTests = peer =>
            {
                if (peer.ValidatorAddress != Others[0]) return Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(null);
                if (++asked == 1) return Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(new() { copy });
                if (restoredByTheSecond) key.OnChain();
                return Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(restoredByTheSecond ? new() { copy } : new());
            };
            var result = await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_me, Others.Select(a => new VBTCValidator { ValidatorAddress = a, IPAddress = AddressOf(a), IsActive = true }).ToList(), onlyMissing: true);
            Assert.Equal(2, asked);
            Assert.Equal(restoredByTheSecond ? new[] { key.Uid } : Array.Empty<string>(), result.RestoredContracts);
            Assert.Equal(restoredByTheSecond ? Array.Empty<string>() : new[] { key.Uid }, result.Unconfirmed);
        }

        /// <summary>
        /// The id of a key that is not on chain yet belongs to that key: a copy that names an older vault's group key, and holds this
        /// validator's real share of it, does not take the place its own share will need.
        /// </summary>
        [Fact]
        public async Task A_share_of_an_older_vault_is_not_filed_under_an_id_that_is_a_vaults_to_be()
        {
            FrostKeyShareBinding.ResetForTests();
            var older = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var misfiled = CopyOf(older.Share(_me, filedUnder: NewKey().Uid));
            PeersReturn(misfiled, misfiled, misfiled, misfiled);
            Assert.Equal(0, await Recover(operatorRoute: false));
            Assert.Empty(FrostValidatorKeyStore.GetAllKeyPackages());
        }

        /// <summary>
        /// A copy under one vault's ceremony id that holds this validator's real share of another vault is restored for that other
        /// vault: the copy of the first one, from another peer, is restored too, whichever came first.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task A_share_of_another_older_vault_under_a_ceremonys_id_does_not_block_that_ceremonys_own(bool chainHasTheHash, bool misfiledFirst)
        {
            FrostKeyShareBinding.ResetForTests();
            var (one, two) = (NewKey(), NewKey());
            foreach (var key in new[] { one, two }) key.OnChain(TestVaultKey.ProofOf.CompletionHash, chainHasTheHash ? null : TestVaultKey.HashOf("another"));
            _network.PackageOf = uid => uid == one.Uid ? one.PubkeyPackage : two.PubkeyPackage;
            var ceremony = Guid.NewGuid().ToString();
            var own = CopyOf(one.Share(_me, filedUnder: ceremony));
            var misfiled = CopyOf(two.Share(_me, filedUnder: ceremony));
            if (misfiledFirst) PeersReturn(misfiled, misfiled, misfiled, own); else PeersReturn(own, misfiled, misfiled, misfiled);

            Assert.Equal(2, await Recover(operatorRoute: false));
            Assert.Equal(one.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(one.Uid, _me)!.KeyPackage);
            Assert.Equal(two.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(two.Uid, _me)!.KeyPackage);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage(ceremony, _me));
        }

        /// <summary>
        /// A key that two contracts carry: its share stays under its ceremony's id, used for neither until an operator binds it,
        /// whichever of the two is older. A recovery after that puts it under the vault it was bound to.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task A_share_of_a_key_that_two_contracts_carry_waits_for_the_operator(bool copyIsOlder, bool chainHasTheHash)
        {
            FrostKeyShareBinding.ResetForTests();
            var key = NewKey();
            var copy = key.CopiedBy(NewKey().Uid);
            foreach (var contract in copyIsOlder ? new[] { copy, key } : new[] { key, copy })
                contract.OnChain(TestVaultKey.ProofOf.CompletionHash, chainHasTheHash ? null : TestVaultKey.HashOf("another"));
            var first = copyIsOlder ? copy.Uid : key.Uid;
            var ceremony = Guid.NewGuid().ToString();
            // The other holders' shares are under the ceremony's id as well: they have none under the contract.
            _network.PackageOf = uid => uid == ceremony ? key.PubkeyPackage : null;
            var forged = key.ForgedFor(_me);
            forged.SmartContractUID = ceremony;
            var good = CopyOf(key.Share(_me, filedUnder: ceremony));
            PeersReturn(CopyOf(forged), good, good, good);

            Assert.Equal(1, await Recover(operatorRoute: false));
            var record = Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages());
            Assert.Equal((ceremony, key.Share(_me).KeyPackage), (record.SmartContractUID, record.KeyPackage));
            Assert.False(FrostDkgGuard.MayAdoptKeyRecord(record.SmartContractUID, copy.Uid, record.GroupPublicKey, out _));
            Assert.Equal((0, 1), (FrostKeyShareBinding.BindSessionShares().Bound, FrostKeyShareBinding.Report().Ambiguous));

            // It is not missing now, neither before nor after an operator binds it, and stays where it was bound.
            Assert.Equal(0, await Recover(operatorRoute: false, onlyMissing: true));
            Assert.True(FrostKeyShareBinding.BindByOperator(record.Id, first).Ok);
            Assert.Equal(0, await Recover(operatorRoute: false, onlyMissing: true));
            await Recover(operatorRoute: true);
            record = Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages());
            Assert.Equal((first, key.Share(_me).KeyPackage), (record.SmartContractUID, record.KeyPackage));
        }

        /// <summary>A share this node has under a ceremony's id says nothing of another key whose copy a peer returns under that id.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_share_held_under_a_ceremonys_id_does_not_block_another_keys(bool restoredInThisRun)
        {
            FrostKeyShareBinding.ResetForTests();
            var (one, two) = (NewKey(), NewKey());
            foreach (var contract in new[] { one, two, two.CopiedBy(NewKey().Uid) }) contract.OnChain(TestVaultKey.ProofOf.CompletionHash);
            var ceremony = Guid.NewGuid().ToString();
            var other = two.Share(_me, filedUnder: ceremony);
            if (!restoredInThisRun) Assert.True(FrostValidatorKeyStore.SaveKeyPackage(other));
            var own = CopyOf(one.Share(_me, filedUnder: ceremony));
            PeersReturn(CopyOf(other), own, own, own);

            Assert.Equal(restoredInThisRun ? 2 : 1, await Recover(operatorRoute: false, onlyMissing: true));
            Assert.Equal(one.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(one.Uid, _me)!.KeyPackage);
            Assert.Equal(two.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(ceremony, _me)!.KeyPackage);
        }

        /// <summary>
        /// A share still under its ceremony's id is held: the recovery of missing shares makes no second record of it, and the
        /// operator's route puts the checked share in the place of a wrong one there.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_share_still_under_its_ceremonys_id_is_not_missing(bool heldShareIsWrong)
        {
            FrostKeyShareBinding.ResetForTests();
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var share = key.Share(_me, filedUnder: Guid.NewGuid().ToString());
            var held = heldShareIsWrong ? key.ForgedFor(_me) : key.Share(_me);
            held.SmartContractUID = share.SmartContractUID;
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(held));
            var copy = CopyOf(share);
            PeersReturn(copy, copy, copy, copy);
            Assert.Equal(0, await Recover(operatorRoute: false, onlyMissing: true));
            Assert.Equal(1, await Recover(operatorRoute: true));
            var record = Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages());
            Assert.Equal((share.SmartContractUID, share.KeyPackage), (record.SmartContractUID, record.KeyPackage));
        }

        /// <summary>A wrong record that spells the group key in another way is of the same key: the checked share takes its place.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_operators_route_replaces_a_wrong_record_that_spells_the_key_its_own_way(bool underItsCeremony)
        {
            FrostKeyShareBinding.ResetForTests();
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var good = key.Share(_me, filedUnder: underItsCeremony ? Guid.NewGuid().ToString() : key.Uid);
            var wrong = key.ForgedFor(_me);
            (wrong.SmartContractUID, wrong.GroupPublicKey) = (good.SmartContractUID, "0x" + key.GroupKey.Substring(2));
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(wrong));
            var copy = CopyOf(good);
            PeersReturn(copy, copy, copy, copy);
            Assert.Equal(1, await Recover(operatorRoute: true));
            var record = Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages());
            Assert.Equal((good.SmartContractUID, good.KeyPackage, key.GroupKey), (record.SmartContractUID, record.KeyPackage, record.GroupPublicKey));
        }

        /// <summary>Copies of two keys under one ceremony's id are asked about apart: the first does not decide for the second.</summary>
        [Fact]
        public async Task Copies_of_two_keys_under_one_ceremonys_id_are_asked_about_apart()
        {
            FrostKeyShareBinding.ResetForTests();
            var (one, two) = (NewKey(), NewKey());
            foreach (var contract in new[] { one, one.CopiedBy(NewKey().Uid), two, two.CopiedBy(NewKey().Uid) })
                contract.OnChain(TestVaultKey.ProofOf.CompletionHash, TestVaultKey.HashOf("another"));
            var ceremony = Guid.NewGuid().ToString();
            _network.PackageOf = uid => uid == ceremony ? one.PubkeyPackage : uid == two.Uid ? two.PubkeyPackage : null;
            var forged = two.ForgedFor(_me);
            forged.SmartContractUID = ceremony;
            var good = CopyOf(one.Share(_me, filedUnder: ceremony));
            PeersReturn(CopyOf(forged), good, good, good);
            Assert.Equal(1, await Recover(operatorRoute: false, onlyMissing: true));
            Assert.Equal(one.Share(_me).KeyPackage, Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages()).KeyPackage);
        }

        /// <summary>The holders are asked under every id a copy of the key came under, whichever came first.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_first_copy_does_not_decide_which_id_the_holders_are_asked_under(bool firstIsTheVaultsOwn)
        {
            FrostKeyShareBinding.ResetForTests();
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash, TestVaultKey.HashOf("another"));
            var ceremony = Guid.NewGuid().ToString();
            _network.PackageOf = uid => uid == ceremony ? key.PubkeyPackage : null;
            var first = key.ForgedFor(_me);
            if (!firstIsTheVaultsOwn) first.SmartContractUID = Guid.NewGuid().ToString();
            var good = CopyOf(key.Share(_me, filedUnder: ceremony));
            PeersReturn(CopyOf(first), good, good, good);
            Assert.Equal(1, await Recover(operatorRoute: false, onlyMissing: true));
            var record = Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages());
            Assert.Equal((key.Uid, key.Share(_me).KeyPackage), (record.SmartContractUID, record.KeyPackage));
        }

        /// <summary>A vault whose code cannot be read, and that the chain watches: its key's row names the key and its holders, who are asked.</summary>
        [Fact]
        public async Task A_share_of_a_watched_vault_whose_code_cannot_be_read_is_checked_by_its_keys_row()
        {
            var key = NewKey();
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts).Upsert(new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow
            {
                ScriptHex = "5120" + key.GroupKey.Substring(2), SmartContractUID = key.Uid, DepositAddress = "tb1p", Generation = 0, KeyUID = key.Uid, Holders = key.Holders, GroupKeyHex = key.GroupKey,
            });
            Assert.Null(VBTCChainView.GetVault(key.Uid));
            var good = CopyOf(key.Share(_me));
            PeersReturn(CopyOf(key.ForgedFor(_me)), good, good, good);
            HoldersHave(key.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage);
            Assert.Equal(1, await Recover(operatorRoute: false));
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        }

        /// <summary>The holders of several keys are asked at once: one key whose holders are slow does not hold up the next.</summary>
        [Fact]
        public async Task The_holders_of_several_keys_are_asked_at_once()
        {
            var keys = Enumerable.Range(0, 4).Select(_ => NewKey().OnChain(TestVaultKey.ProofOf.AttestedWithoutHash)).ToDictionary(k => k.Uid);
            var copies = keys.Values.Select(k => CopyOf(k.Share(_me))).ToList();
            FrostKeyBackupService.FetchFromPeerForTests = _ => Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(copies);
            _network.PackageOf = uid => keys[uid].PubkeyPackage;
            _network.Delay = TimeSpan.FromSeconds(1.5);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(4, await Recover(operatorRoute: false));
            Assert.True(clock.ElapsedMilliseconds < 4_500, $"took {clock.ElapsedMilliseconds} ms");
        }

        /// <summary>
        /// A share still filed under its ceremony's id joins its vault when another share is there already, as before: nothing is
        /// written over, and the record this node has had longest is the one used.
        /// </summary>
        [Fact]
        public void A_share_under_its_ceremonys_id_is_still_bound_to_a_vault_that_has_another_record()
        {
            FrostKeyShareBinding.ResetForTests();
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var ceremony = Guid.NewGuid().ToString();
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(key.Share(_me, filedUnder: ceremony)));
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(key.ForgedFor(_me)));
            var bound = FrostKeyShareBinding.BindSessionShares();
            Assert.Equal((1, 0), (bound.Bound, bound.Failed));
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        }

        /// <summary>A wrong record that was restored before shares were checked: the operator's route puts the right one in its place.</summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task The_operators_route_replaces_a_wrong_held_record_with_the_checked_one(bool chainHasTheHash, bool onlyThePackageIsWrong)
        {
            var key = NewKey().OnChain(chainHasTheHash ? TestVaultKey.ProofOf.AttestedHash : TestVaultKey.ProofOf.AttestedWithoutHash);
            var wrong = key.ForgedFor(_me);
            if (onlyThePackageIsWrong) wrong.KeyPackage = key.Share(_me).KeyPackage;
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(wrong));
            var good = CopyOf(key.Share(_me));
            PeersReturn(good, good, good, good);
            HoldersHave(key.PubkeyPackage, key.PubkeyPackage, key.PubkeyPackage);

            Assert.Equal(1, await Recover(operatorRoute: true));
            var held = FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!;
            Assert.Equal((key.Share(_me).KeyPackage, key.PubkeyPackage), (held.KeyPackage, held.PubkeyPackage));
        }

        /// <summary>The fields a signing finds the share and its place by are the chain's, whatever a copy says in them.</summary>
        [Fact]
        public async Task The_group_key_and_the_holders_order_of_a_restored_record_are_the_chains()
        {
            var key = NewKey().OnChain();
            var share = key.Share(_me);
            (share.GroupPublicKey, share.ParticipantOrderJson) = ("0x" + key.GroupKey.Substring(2).ToUpperInvariant(), JsonConvert.SerializeObject(Enumerable.Reverse(key.Holders)));
            var copy = CopyOf(share);
            PeersReturn(copy, copy, copy, copy);

            Assert.Equal(1, await Recover(operatorRoute: false));
            var restored = FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!;
            Assert.Equal((key.GroupKey, JsonConvert.SerializeObject(key.Holders)), (restored.GroupPublicKey, restored.ParticipantOrderJson));
        }

        /// <summary>The packages a real key ceremony makes pass, each holder's as its own and as no other's.</summary>
        [Fact]
        public void Every_holders_share_of_a_real_ceremony_passes_as_its_own_only()
        {
            var (shares, package) = FrostAggregateParticipantOrderTests.RealDkg();
            var key = new FrostShareCheck.ChainKey("vault", FrostMPCService.GroupKeyOf(package)!, shares.Keys.OrderBy(a => a, StringComparer.Ordinal).ToList(), null, false);
            foreach (var holder in key.Holders)
                foreach (var of in key.Holders)
                {
                    var refusal = FrostShareCheck.Refusal(key, holder, shares[of], package);
                    if (of == holder) Assert.Null(refusal); else Assert.NotNull(refusal);
                }
            Assert.Null(FrostShareCheck.Refusal(key, key.Holders[0], shares[key.Holders[0]], null));

            // The group key's first byte is part of what is signed: with the other one the share's signature is refused.
            var mine = JObject.Parse(shares[key.Holders[0]]);
            var named = (string)mine["verifying_key"]!;
            mine["verifying_key"] = (named.StartsWith("02") ? "03" : "02") + named.Substring(2);
            Assert.NotNull(FrostShareCheck.Refusal(key, key.Holders[0], mine.ToString(Formatting.None), package));
        }

        /// <summary>A copy is judged quickly enough for a key with as many holders as a ceremony takes.</summary>
        [Fact]
        public void A_share_of_a_key_with_the_most_holders_is_checked_quickly()
        {
            var holders = Enumerable.Range(0, FrostDkgAttestation.MaxParticipants).Select(i => $"xHolder{i:D4}").ToList();
            var dealt = TestVaultKey.Deal("vault", holders);
            var key = new FrostShareCheck.ChainKey("vault", dealt.GroupKey, holders, null, false);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.Null(FrostShareCheck.Refusal(key, holders[300], dealt.Share(holders[300]).KeyPackage, dealt.PubkeyPackage));
            Assert.True(clock.ElapsedMilliseconds < 3_000, $"took {clock.ElapsedMilliseconds} ms");
        }
    }
}
