using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key's holder that has stopped validating may lead a signing run for it (the sweep of a replaced key). It holds
    /// the key's public package in its own record of the key, filed under the address it validated as: it aggregates with
    /// that one, as a validating holder does, and asks the other holders for the package only when it holds none.
    /// Through FrostMPCService.CoordinateSigningCeremony against holders answering over HTTP.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>The key's holders answering a signing run over HTTP; asked for the key's public package, they give <see cref="Package"/>.</summary>
        private sealed class HoldersOfTheKey : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new();
            public string? Package;
            /// <summary>By holder: what that one gives instead.</summary>
            public readonly Dictionary<string, string> PackageFrom = new();
            public readonly ConcurrentQueue<(string Holder, string Path, string Body)> Seen = new();
            private readonly string _commitment = FrostSigningMalformedCommitmentTests.Commitment();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                Seen.Enqueue((me, path, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct)));
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/key/pubkey/") && (PackageFrom.TryGetValue(me, out var package) || (package = Package) != null))
                    body = new { Success = true, PubkeyPackage = package };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = _commitment } };
                else if (path.StartsWith("/frost/sign/round2/"))
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                else if (path.StartsWith("/frost/sign/share/"))
                    body = new { Success = true, SessionId = session, Shares = new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }

            public List<VBTCValidator> Validators(IEnumerable<string> addresses)
            {
                var list = new List<VBTCValidator>();
                foreach (var address in addresses)
                {
                    var ip = $"10.0.0.{AddressOf.Count + 1}";
                    AddressOf[ip] = address;
                    list.Add(new VBTCValidator { ValidatorAddress = address, IPAddress = ip, IsActive = true });
                }
                return list;
            }

            public bool AskedForThePackage => Seen.Any(s => s.Path.StartsWith("/frost/key/pubkey/"));
            public bool GaveShares => Seen.Any(s => s.Path.StartsWith("/frost/sign/round2/"));
            public string LeaderNamed => JObject.Parse(Seen.First(s => s.Path == "/frost/sign/start").Body).GetValue("LeaderAddress", StringComparison.OrdinalIgnoreCase)!.ToString();
        }

        /// <summary>This node's own address: its key is in its wallet, validating or not.</summary>
        private string Own(string address)
        {
            var v = Signers.Append(Unfunded).First(s => s.Address == address);
            VerifiedXCore.Data.AccountData.GetAccounts().InsertSafe(new VerifiedXCore.Models.Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
            return address;
        }

        /// <summary>A public key package carrying <paramref name="groupKey"/>, as a ceremony's result carries the key it made.</summary>
        private static string PackageOfGroupKey(string groupKey, string shares = "one-holder") =>
            JsonConvert.SerializeObject(new { header = new { version = 0, ciphersuite = "FROST-secp256k1-SHA256-TR-v1" }, verifying_shares = new Dictionary<string, string> { [shares] = "02" + new string('a', 64) }, verifying_key = groupKey });

        private static void FileRecord(string filedUnder, string holder, string? groupKey, string package) =>
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = filedUnder, ValidatorAddress = holder, KeyPackage = $"kp|{filedUnder}|{holder}", PubkeyPackage = package,
                GroupPublicKey = groupKey ?? "", CreatedTimestamp = TimeUtil.GetTime(),
            }));

        /// <summary>
        /// The operator's list of the shares this validator holds says what each is of: a contract's own key, a later key of a vault, which holds its
        /// Bitcoin now, or one under an id that nothing on chain here has. Only the last may be of no use, and it does not say that it is.
        /// </summary>
        [Fact]
        public async Task TheReportOfTheShares_SaysWhichVaultsLaterKeyAShareIsOf()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var first = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Apply(Tip + 1, RekeyTx(vault.Uid, ceremony.Proof));
            var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal((ceremony.KeyUid, 0L), (BtcVaultKeys.KeyUidOf(current), current.RetiredAtVfxHeight));          // the key that holds the vault's Bitcoin now
            var nowhere = FrostDkgAttestation.NewContractUid();
            FileRecord(vault.Uid, Signers[0].Address, first.GroupKeyHex, "package");
            FileRecord(ceremony.KeyUid, Signers[0].Address, current.GroupKeyHex, "package");
            FileRecord(nowhere, Signers[0].Address, "02" + new string('7', 64), "package");
            string Of(string filedUnder) => FrostKeyShareBinding.Report(Signers[0].Address).Keys.Single(k => k.FiledUnder == filedUnder).Status;
            Assert.StartsWith("filed under its contract", Of(vault.Uid));
            Assert.StartsWith($"filed under a later key of vault {vault.Uid}", Of(ceremony.KeyUid));
            Assert.StartsWith("filed under an id that no contract and no vault's key has on chain here", Of(nowhere));
        }

        /// <summary>
        /// This node leads a signing run for a key as the sweep of its coins does: named by the UID its holders file its
        /// shares under, with its holders to ask. <paramref name="validatingAs"/> is the node's validator address, empty
        /// for one that has stopped validating.
        /// </summary>
        private async Task<(FrostCeremonyOutcome Outcome, HoldersOfTheKey Holders)> LeadARunFor(VaultDepositScriptRow key, string validatingAs, string? packageTheHoldersGive = null, string? ceremonyId = null,
            string? packageTheFirstHolderGives = null)
        {
            var holders = new HoldersOfTheKey { Package = packageTheHoldersGive };
            var validators = holders.Validators(BtcVaultKeys.Holders(key));
            if (packageTheFirstHolderGives != null) holders.PackageFrom[validators[0].ValidatorAddress] = packageTheFirstHolderGives;
            var prior = (Globals.ValidatorAddress, Globals.FrostFFIAvailable, FrostMPCService.SigningHttpForTests, FrostMPCService.SigningGrace, FrostMPCService.SharePollDeadline);
            Globals.ValidatorAddress = validatingAs;
            Globals.FrostFFIAvailable = true;
            FrostMPCService.SigningHttpForTests = new HttpClient(holders);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);
            FrostMPCService.SharePollDeadline = TimeSpan.FromSeconds(1);
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            try
            {
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), BtcVaultKeys.KeyUidOf(key), validators, 51, ceremonyId);
                Assert.True(holders.GaveShares, outcome.Describe());                          // the run came to aggregate
                return (outcome, holders);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.FrostFFIAvailable, FrostMPCService.SigningHttpForTests, FrostMPCService.SigningGrace, FrostMPCService.SharePollDeadline) = prior;
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }

        private async Task<(VaultDepositScriptRow Retired, VaultDepositScriptRow Current)> ARetiredKeyAndTheCurrentOne()
        {
            var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
            var current = BtcAttestStore.ScriptRowsForVault(vault).Last(r => r.RetiredAtVfxHeight == 0);
            Assert.True(current.Generation > 0);
            Assert.NotEqual(BtcVaultKeys.KeyUidOf(old), BtcVaultKeys.KeyUidOf(current));       // a later key's shares are filed under its own UID
            return (old, current);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AHolderThatStoppedValidating_LeadingARun_AggregatesWithThePackageInItsOwnRecord_AndAsksNoPeer(bool ofARetiredKey)
        {
            var (retired, current) = await ARetiredKeyAndTheCurrentOne();
            var key = ofARetiredKey ? retired : current;
            var me = Own(BtcVaultKeys.Holders(key)[^1]);
            FileRecord(BtcVaultKeys.KeyUidOf(key), me, key.GroupKeyHex, "the-package-in-its-own-record");

            // The holders would give another: it is not asked for.
            var (outcome, holders) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: "a-package-a-peer-gives");

            Assert.False(holders.AskedForThePackage);
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
        }

        /// <summary>A record still filed under the ceremony that made the key, or found only by the key itself, is the holder's own too.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AHolderThatStoppedValidating_FindsItsRecord_FiledUnderTheCeremony_OrByTheGroupKey(bool byTheGroupKey)
        {
            var (retired, _) = await ARetiredKeyAndTheCurrentOne();
            var me = Own(BtcVaultKeys.Holders(retired)[^1]);
            const string ceremony = "the-ceremony-that-made-the-key";
            var groupKey = FrostDkgGuard.ResolveOnChainGroupPublicKey(BtcVaultKeys.KeyUidOf(retired));
            Assert.False(string.IsNullOrEmpty(groupKey));
            FileRecord(byTheGroupKey ? "another-id-the-record-was-left-under" : ceremony, me, byTheGroupKey ? groupKey : null, "the-package-in-its-own-record");

            var (outcome, holders) = await LeadARunFor(retired, validatingAs: "", ceremonyId: byTheGroupKey ? null : ceremony);

            Assert.False(holders.AskedForThePackage);
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
        }

        [Fact]
        public async Task AHolderThatStoppedValidating_LeadsAsTheAddressItsShareIsFiledUnder()
        {
            var (retired, _) = await ARetiredKeyAndTheCurrentOne();
            var me = Own(BtcVaultKeys.Holders(retired)[^1]);
            Assert.NotEqual(me, BtcVaultKeys.Holders(retired)[0]);
            FileRecord(BtcVaultKeys.KeyUidOf(retired), me, retired.GroupKeyHex, "the-package-in-its-own-record");

            var (_, holders) = await LeadARunFor(retired, validatingAs: "");

            Assert.Equal(me, holders.LeaderNamed);
        }

        [Fact]
        public async Task AValidatingHolder_LeadingARun_UsesItsOwnRecord_AndLeadsAsItsValidatorAddress_AsBefore()
        {
            var (retired, _) = await ARetiredKeyAndTheCurrentOne();
            var me = Own(BtcVaultKeys.Holders(retired)[^1]);
            FileRecord(BtcVaultKeys.KeyUidOf(retired), me, retired.GroupKeyHex, "the-package-in-its-own-record");

            var (outcome, holders) = await LeadARunFor(retired, validatingAs: me, packageTheHoldersGive: "a-package-a-peer-gives");

            Assert.False(holders.AskedForThePackage);
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            Assert.Equal(me, holders.LeaderNamed);
        }

        /// <summary>A node with no record of the key asks its holders, validating or not; with none of them giving a package there is none.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANodeHoldingNoRecordOfTheKey_StillAsksItsHoldersForThePackage(bool validating)
        {
            var (retired, _) = await ARetiredKeyAndTheCurrentOne();
            // It holds a record of another key only.
            FileRecord("another-vault:1", Unfunded.Address, "02" + new string('c', 64), "the-package-of-another-key");
            var validatingAs = validating ? Own(Unfunded.Address) : "";

            var (outcome, holders) = await LeadARunFor(retired, validatingAs, packageTheHoldersGive: "a-package-a-peer-gives");
            Assert.True(holders.AskedForThePackage);
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            Assert.Equal(validating ? Unfunded.Address : BtcVaultKeys.Holders(retired)[0], holders.LeaderNamed);

            (outcome, holders) = await LeadARunFor(retired, validatingAs);
            Assert.True(holders.AskedForThePackage);
            Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
        }

        /// <summary>A vault whose proof names the public key package its first key's holders attested, since moved to a later key.</summary>
        private async Task<(VaultDepositScriptRow Retired, VaultDepositScriptRow Current)> AReKeyedVaultWhoseProofNamesItsFirstKeysPackage(string package)
        {
            await Start();
            var uid = FrostDkgAttestation.NewContractUid();
            var proof = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new FrostDkgAttestation.Proof
            {
                ContractUID = uid, Threshold = 3, Participants = Signers.Select(s => s.Address).ToList(),
                PublicKeyPackageHash = FrostDkgAttestation.KeyPackageHash(package),
            })));
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress(), snapshot: Signers.Select(s => s.Address), dkgProof: proof);
            var tx = new VerifiedXCore.Models.Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = VerifiedXCore.Models.TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            await Apply(H1 + 1, tx);
            Assert.Equal(FrostDkgAttestation.KeyPackageHash(package), FrostMPCService.AttestedPackageHash(uid));   // while it is the vault's key

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            await Apply(Tip + 1, RekeyTx(uid, Ceremony(uid, stillHere, 2, Signers[0].Address).Proof));
            var rows = BtcAttestStore.ScriptRowsForVault(uid);
            var current = rows.Last(r => r.RetiredAtVfxHeight == 0);
            Assert.True(rows[0].RetiredAtVfxHeight > 0 && rows[0].Generation == 0 && current.Generation == 1);
            Assert.Equal(uid, BtcVaultKeys.KeyUidOf(rows[0]));
            // This node's own record of the vault, as its owner's node holds it: no public package in it.
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = Minter.Address, DepositAddress = "" });
            return (rows[0], current);
        }

        /// <summary>
        /// A vault's proof names the package of the key it was created with. A run for that key is matched against it
        /// after the vault has moved to a later key too: a package that is not that one is not used, whoever gives it.
        /// </summary>
        [Fact]
        public async Task ARunForARetiredFirstKey_TakesOnlyThePackageTheVaultsProofNames()
        {
            const string package = "the-package-the-first-keys-holders-attested";
            var (retired, _) = await AReKeyedVaultWhoseProofNamesItsFirstKeysPackage(package);
            var vault = retired.SmartContractUID;
            Assert.Equal(FrostDkgAttestation.KeyPackageHash(package), FrostMPCService.AttestedPackageHash(BtcVaultKeys.KeyUidOf(retired)));

            // Only another package is given: there is none, and none is kept.
            var (outcome, holders) = await LeadARunFor(retired, validatingAs: "", packageTheHoldersGive: "a-package-of-another-key");
            Assert.True(holders.AskedForThePackage);
            Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            Assert.True(string.IsNullOrEmpty(VBTCContractV2.GetContract(vault)!.FrostPubkeyPackage));

            // The first holder in the list gives another, the rest the attested one: the attested one is taken.
            (outcome, holders) = await LeadARunFor(retired, validatingAs: "", packageTheHoldersGive: package, packageTheFirstHolderGives: "a-package-of-another-key");
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            Assert.Equal(package, VBTCContractV2.GetContract(vault)!.FrostPubkeyPackage);
        }

        /// <summary>The vault's proof does not name a later key's package: a run for a later key is as before, and is not given the first key's.</summary>
        [Fact]
        public async Task ARunForALaterKey_IsNotMatchedAgainstTheVaultsProof_NorGivenTheFirstKeysPackage()
        {
            const string package = "the-package-the-first-keys-holders-attested";
            var (retired, current) = await AReKeyedVaultWhoseProofNamesItsFirstKeysPackage(package);
            Assert.Null(FrostMPCService.AttestedPackageHash(BtcVaultKeys.KeyUidOf(current)));

            // The first key's package is in this node's record of the vault, taken in a run for that key.
            await LeadARunFor(retired, validatingAs: "", packageTheHoldersGive: package);
            Assert.Equal(package, VBTCContractV2.GetContract(retired.SmartContractUID)!.FrostPubkeyPackage);

            // A run for the later key asks that key's holders, and takes a package of that key from them.
            var (outcome, holders) = await LeadARunFor(current, validatingAs: "", packageTheHoldersGive: PackageOfGroupKey(current.GroupKeyHex!));
            Assert.True(holders.AskedForThePackage);
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);

            // With none of them giving one there is none: the first key's is not used in its place.
            (outcome, holders) = await LeadARunFor(current, validatingAs: "");
            Assert.True(holders.AskedForThePackage);
            Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
        }

        /// <summary>Counts every request a signing run would send to a holder.</summary>
        private sealed class NoHolderIsAsked : HttpMessageHandler
        {
            public int Requests;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":true}", Encoding.UTF8, "application/json") });
            }
        }

        /// <summary>
        /// A vault that has moved to a later key is one the chain watches: its withdrawals are paid by its keys' holders
        /// from what the chain pins. Completing one from a wallet starts no signing run, for the vault or for a key of it;
        /// the caller is told where the withdrawal stands.
        /// </summary>
        [Fact]
        public async Task CompletingAWithdrawal_OfAVaultThatMovedToALaterKey_StartsNoSigningRun()
        {
            var (vault, _, _) = await ReKeyedWithCoinsUnderTheOldKey();
            var laterKey = BtcVaultKeys.KeyUidOf(BtcAttestStore.ScriptRowsForVault(vault).Last(r => r.RetiredAtVfxHeight == 0));
            Assert.NotEqual(vault, laterKey);
            var request = await Mine(Request(vault, 0.001M));
            var holders = new NoHolderIsAsked();
            var prior = (Globals.FrostFFIAvailable, FrostMPCService.SigningHttpForTests);
            Globals.FrostFFIAvailable = true;
            FrostMPCService.SigningHttpForTests = new HttpClient(holders);
            try
            {
                var stands = await VBTCService.CompleteWithdrawal(vault, request.Hash);
                Assert.False(stands.Success);
                Assert.Null(stands.Ceremony);
                Assert.True(BtcVaultView.IsInTheChainsHands(stands.ErrorMessage), stands.ErrorMessage);

                // Named by the later key's own UID, which is no vault: nothing to complete.
                var byKey = await VBTCService.CompleteWithdrawal(laterKey, request.Hash);
                Assert.False(byKey.Success);
                Assert.Null(byKey.Ceremony);
                Assert.Contains("contract not found", byKey.ErrorMessage);

                Assert.Equal(0, holders.Requests);
            }
            finally { (Globals.FrostFFIAvailable, FrostMPCService.SigningHttpForTests) = prior; }
        }
    }
}
