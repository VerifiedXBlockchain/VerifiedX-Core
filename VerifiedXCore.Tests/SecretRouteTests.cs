using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A password, private key, recovery phrase or restore code goes to the node in the body of a request and the API password in
    /// a header, never in the address, which proxies, browsers and monitoring write down. Through the hosts' own pipelines, with
    /// secrets made up here.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SecretRouteTests : IDisposable
    {
        private const string Pw = "made-up password 1";
        private const string Phrase = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
        private const string KeyHex = "1111111111111111111111111111111111111111111111111111111111111111";

        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"secret_routes_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly (string? Path, string? Validator, bool Enabled, bool Open, SecureString? Token, string? ApiPw, bool Always, DateTime? Until, bool Encrypted, SecureString Password, bool Hd) _prior =
            (Globals.CustomPath, Globals.ValidatorAddress, Startup.APIEnabled, Globals.OpenAPI, Globals.APIToken, Globals.APIPassword, Globals.AlwaysRequireAPIPassword, Globals.APIUnlockTime,
                Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.HDWallet);

        private readonly NBitcoin.Network _priorNetwork = Globals.BTCNetwork;

        public SecretRouteTests()
        {
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Startup.APIEnabled = true;
            (Globals.OpenAPI, Globals.APIToken, Globals.APIPassword, Globals.AlwaysRequireAPIPassword, Globals.APIUnlockTime) = (false, null, null, false, null);
            (Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.HDWallet) = (false, new SecureString(), false);
            Globals.BTCNetwork = NBitcoin.Network.TestNet; // set at node start
            Services.WalletEncryptionService.ResetPasswordChecks(); // a node has one wallet, this process one a test
            Globals.ReserveAccountUnlockKeys.Clear();
        }

        public void Dispose()
        {
            Globals.BTCNetwork = _priorNetwork;
            Services.WalletEncryptionService.ResetPasswordChecks();
            Globals.ReserveAccountUnlockKeys.Clear();
            (Globals.ValidatorAddress, Startup.APIEnabled, Globals.OpenAPI, Globals.APIToken, Globals.APIPassword, Globals.AlwaysRequireAPIPassword, Globals.APIUnlockTime) =
                (_prior.Validator, _prior.Enabled, _prior.Open, _prior.Token, _prior.ApiPw, _prior.Always, _prior.Until);
            (Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.HDWallet) = (_prior.Encrypted, _prior.Password, _prior.Hd);
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _prior.Path;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static TestServer Host<T>() where T : class => new(new WebHostBuilder().UseStartup<T>());

        private static async Task<(HttpStatusCode Status, string Text)> Ask(TestServer server, string method, string path, object? body = null, string from = "127.0.0.1", params (string Name, string Value)[] headers)
        {
            var answer = await server.SendAsync(c =>
            {
                c.Request.Method = method;
                c.Request.Path = PathString.FromUriComponent(path);
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                foreach (var (name, value) in headers)
                    if (name == "Host") c.Request.Host = new HostString(value); else c.Request.Headers[name] = value;
                if (body == null) return;
                var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body));
                (c.Request.ContentType, c.Request.ContentLength, c.Request.Body) = ("application/json", bytes.Length, new MemoryStream(bytes));
            });
            using var reader = new StreamReader(answer.Response.Body);
            return ((HttpStatusCode)answer.Response.StatusCode, await reader.ReadToEndAsync());
        }

        // ── Every route ────────────────────────────────────────────────────────────────────

        /// <summary>What a part of an address is called when it is a secret, and what a route is called that is given one under another name.</summary>
        private static readonly Regex SecretPart = new("pass|pwd|phrase|mnemonic|seed|secret|priv|restore|wif|key", RegexOptions.IgnoreCase);
        private static readonly Regex SecretAction = new("PrivateKey|PrivKey|Password|LockWallet|Unlock|Encrypt|Decrypt|Restore|Mnemonic|Seed|ProveOwnership", RegexOptions.IgnoreCase);

        /// <summary>Parts of an address that read like a secret and are none. Say why with a new one.</summary>
        private static readonly string[] NoSecret =
        {
            "BCV1.CreateBeacon isPrivate",                                          // whether the beacon is private
            "BTCV2.GetBitcoinAccount omitKeys", "BTCV2.GetBitcoinAccountList omitKeys", // whether the answer leaves keys out
            "SCV1.CompleteTransferSale keySign", "DSTV1.CompleteNFTPurchase keySign", // the sale's id, in its transaction for all to read
            "DSTV1.DeleteChatMessages key", "DSTV1.GetMostRecentChatMessages key",  // a shop's address or a chat's id
            "V1.GetPrivateKey address",                                             // whose key is exported: the key is in the answer
            "SCV1.ProveOwnership scUID",                                            // the contract of an account that takes no password
        };

        private static IEnumerable<RouteEndpoint> RoutesOf(TestServer server) => server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();

        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoRouteOfAnyHost_TakesASecretInItsAddress()
        {
            Globals.ValidatorAddress ??= "xSecretRouteValidator"; // the validator API maps its routes only on a validator
            var hosts = new Func<TestServer>[] { Host<Startup>, Host<StartupP2PCaster>, Host<Bitcoin.FROST.FrostStartup>, Host<Arbiter.ArbiterStartup>, Host<Beacon.BeaconStartup> };
            var (secrets, read) = (new SortedSet<string>(StringComparer.Ordinal), 0);
            foreach (var host in hosts)
            {
                using var server = host();
                var routes = RoutesOf(server).ToList();
                Assert.NotEmpty(routes);
                read += routes.Count;
                foreach (var route in routes)
                {
                    var action = route.Metadata.GetMetadata<ControllerActionDescriptor>();
                    var name = action != null ? $"{action.ControllerName}.{action.ActionName}" : route.RoutePattern.RawText!;
                    var inAddress = route.RoutePattern.Parameters.Select(p => p.Name)
                        .Concat(action?.Parameters.Where(p => p.BindingInfo?.BindingSource is { } from && (from == BindingSource.Query || from == BindingSource.Path)).Select(p => p.Name) ?? Array.Empty<string>());
                    foreach (var part in inAddress.Distinct().Where(part => SecretPart.IsMatch(part) || SecretAction.IsMatch(action?.ActionName ?? "")))
                        secrets.Add($"{name} {part}");
                }
            }
            Assert.True(read > 400, $"only {read} routes were found");
            var unknown = secrets.Except(NoSecret).ToList();
            Assert.True(unknown.Count == 0, "Take it in the body of a POST ([FromBody]), not in the address: " + string.Join(", ", unknown));
            Assert.True(NoSecret.All(secrets.Contains), "No longer there: " + string.Join(", ", NoSecret.Except(secrets)));
        }

        /// <summary>Given a key that can spend, and answering other machines all the same. Say why with a new one.</summary>
        private static readonly string[] KeyFromElsewhere =
        {
            // The raw shielded routes are for wallets that hold their own viewing key and can't prove a spend themselves.
            "PrivacyV1.GetShieldedNotesRaw", "PrivacyV1.GetRawUnshieldTxData", "PrivacyV1.GetRawPrivateTransferTxData",
        };

        /// <summary>A route whose body holds a key, seed, phrase or restore code answers on the node's own machine only.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryRouteThatIsGivenAKey_IsMarkedForThisMachineOnly()
        {
            using var server = Host<Startup>();
            var keys = new Regex("^(PrivateKey|PrivKey|WifKey|Mnemonic|RestoreCode|WalletSeed|WalletSeedHex|RecoveryPrivateKey|SpendingKey|ViewingKey|ViewingKeyBase64)$", RegexOptions.IgnoreCase);
            var actions = RoutesOf(server).Select(r => (Route: r, Action: r.Metadata.GetMetadata<ControllerActionDescriptor>())).Where(r => r.Action != null).ToList();
            var given = actions.Where(r => r.Action!.Parameters.Any(p => p.BindingInfo?.BindingSource == BindingSource.Body && p.ParameterType.GetProperties().Any(f => keys.IsMatch(f.Name))))
                .Select(r => $"{r.Action!.ControllerName}.{r.Action.ActionName}").Append("RSV1.RestoreReserveAddress").ToHashSet(); // (that one reads its body itself)
            var marked = actions.Where(r => r.Route.Metadata.GetMetadata<ThisMachineOnlyAttribute>() != null).Select(r => $"{r.Action!.ControllerName}.{r.Action.ActionName}").ToHashSet();
            Assert.True(given.IsSupersetOf(KeyFromElsewhere));
            given.ExceptWith(KeyFromElsewhere);
            Assert.True(given.SetEquals(marked), $"Mark with [ThisMachineOnly]: {string.Join(", ", given.Except(marked))}. Marked for nothing: {string.Join(", ", marked.Except(given))}");
            Assert.Equal(9, marked.Count);
        }

        /// <summary>What an old address answers names a route that is there, and every field of its body: those it can't do without first.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void WhatAnOldAddressIsTold_IsTrue()
        {
            using var server = Host<Startup>();
            var models = server.Services.GetRequiredService<IModelMetadataProvider>();
            static string Names(IEnumerable<string> names) => string.Join(", ", names.OrderBy(n => n, StringComparer.Ordinal));
            foreach (var (address, body) in MovedAddresses.Bodies)
            {
                var route = Assert.Single(RoutesOf(server), r => r.RoutePattern.RawText == address);
                Assert.Equal(new[] { "POST" }, route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
                var type = Assert.Single(route.Metadata.GetMetadata<ControllerActionDescriptor>()!.Parameters).ParameterType;
                var told = Regex.Replace(body, @" \(.*?\)", "").Split(". Optional: ");
                var needed = models.GetMetadataForType(type).Properties.Where(p => !p.ModelType.IsValueType && p.IsRequired).Select(p => p.PropertyName!).ToList(); // (a number or a yes/no has a value when it is left out)
                Assert.Equal((address, Names(needed)), (address, Names(told[0].Split(", "))));
                Assert.Equal((address, Names(type.GetProperties().Select(p => p.Name).Except(needed))), (address, Names(told.Skip(1).SelectMany(t => t.Split(", ")))));
            }
        }

        // ── The old form ───────────────────────────────────────────────────────────────────

        public static IEnumerable<object[]> OldAddresses() => new[]
        {
            "api/V1/UnlockWallet/S3cret", "api/V1/LockWallet/S3cret", "api/V1/GetEncryptedPassword/S3cret", "api/V1/GetEncryptedPassword/S3cret/with/slashes",
            "api/V1/GetEncryptWallet/S3cret", "api/V1/GetDecryptWallet/S3cret", "api/V1/GetRestoreHDWallet/S3cret%20words", "api/V1/ImportPrivateKey/S3cret", "api/V1/ImportPrivateKey/S3cret/true",
            "api/V1/CreateSignatureFromPrivateKey/S3cret/a message", "btcapi/BTCV2/ImportPrivateKey/S3cret", "btcapi/BTCV2/ImportPrivateKey/S3cret/1",
            "rsapi/RSV1/GetReserveAccountNFTAssets/uid:1/xRBXa/S3cret", "rsapi/RSV1/DecodeRestoreCode/S3cret", "rsapi/RSV1/PublishReserveAccount/xRBXa/S3cret",
            "rsapi/RSV1/CallBackReserveAccountTx/aa/S3cret", "rsapi/RSV1/RecoverReserveAccountTx/S3cret/xRBXa/S3cret", "rsapi/RSV1/UnlockReserveAccount/xRBXa/0/S3cret",
            "scapi/SCV1/ProveOwnership/uid:1/S3cret",
        }.Select(a => new object[] { a });

        [Theory]
        [MemberData(nameof(OldAddresses))]
        public async Task ASecretInTheAddress_IsRefused_AndToldWhereItGoes(string old)
        {
            using var server = Host<Startup>();
            var now = string.Join('/', old.Split('/').Take(3));
            foreach (var (method, path) in new[] { ("GET", "/" + old), ("GET", "/" + old.ToLowerInvariant() + "/"), ("HEAD", "/" + old), ("POST", "/" + old) })
            {
                var (status, text) = await Ask(server, method, path, method == "POST" ? new { } : null);
                Assert.Equal(HttpStatusCode.Gone, status);
                if (method == "HEAD") continue;
                Assert.Contains($"POST /{now} ", JObject.Parse(text).Value<string>("Message"));
                Assert.DoesNotContain("s3cret", text, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(0, Globals.EncryptPassword.Length);
            Assert.False(Globals.IsWalletEncrypted);

            // Told so as well while the API waits for its password, and not by a page of another site.
            Globals.APIUnlockTime = DateTime.UtcNow.AddMinutes(-1);
            Assert.Equal(HttpStatusCode.Gone, (await Ask(server, "GET", "/" + old)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "GET", "/" + old, headers: ("Origin", "https://other.example"))).Status);
        }

        // ── The new form ───────────────────────────────────────────────────────────────────

        [Fact]
        public async Task TheApiPassword_OpensAndClosesTheApi_FromTheBody()
        {
            using var server = Host<Startup>();
            (Globals.APIPassword, Globals.APIUnlockTime) = (Pw.ToEncrypt(), DateTime.UtcNow.AddMinutes(-1));
            Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "GET", "/api/V1/CheckStatus")).Status);

            Assert.Contains("Incorrect Password", (await Ask(server, "POST", "/api/V1/UnlockWallet", new { Password = "wrong" })).Text);
            foreach (var nothing in new object[] { new { }, new { Password = "" }, new { Password = (string?)null } })
                Assert.Equal(HttpStatusCode.BadRequest, (await Ask(server, "POST", "/api/V1/UnlockWallet", nothing)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "GET", "/api/V1/CheckStatus")).Status);

            Assert.Contains("Success", (await Ask(server, "POST", "/api/V1/UnlockWallet", new { password = Pw })).Text); // (names in any case)
            Globals.APIUnlockTime = DateTime.UtcNow.AddMinutes(5);
            Assert.Equal(HttpStatusCode.OK, (await Ask(server, "GET", "/api/V1/CheckStatus")).Status);

            Assert.Contains("Success", (await Ask(server, "POST", "/api/V1/LockWallet", new { Password = Pw })).Text);
            Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "GET", "/api/V1/CheckStatus")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "POST", "/api/V1/LockWallet", new { Password = Pw })).Status); // only UnlockWallet runs then
        }

        [Theory]
        [InlineData("SomePassword1234!")]
        [InlineData("50%41 off, w/ päßwörd ")]
        public async Task TheApiPasswordOfEveryRequest_IsReadFromTheHeader_AndNotFromTheAddress(string password)
        {
            using var server = Host<Startup>();
            (Globals.APIPassword, Globals.AlwaysRequireAPIPassword) = (password.ToEncrypt(), true);
            var encoded = Uri.EscapeDataString(password);

            Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "GET", "/api/V1/CheckStatus")).Status);
            foreach (var wrong in new[] { "", "wrong", "Fail", password + "x" })
                Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "GET", "/api/V1/CheckStatus", headers: ("apipassword", wrong))).Status);
            foreach (var right in new[] { password, encoded })
                Assert.Equal(HttpStatusCode.OK, (await Ask(server, "GET", "/api/V1/CheckStatus", headers: ("apipassword", right))).Status);

            foreach (var api in new[] { "api/V1/{0}/CheckStatus", "api/V1/{0}/GetAddressInfo/xAddr", "rsapi/RSV1/{0}/GetAllReserveAccounts", "vbtcapi/VBTC/{0}/GetContractList" })
            {
                var (status, text) = await Ask(server, "GET", "/" + string.Format(api, encoded));
                Assert.Equal(HttpStatusCode.Gone, status);
                Assert.Contains("apipassword header", text);
                Assert.DoesNotContain(encoded, text);
                Assert.DoesNotContain(password, text);
            }
            Assert.Equal(HttpStatusCode.NotFound, (await Ask(server, "GET", "/api/V1/GetAddressInfo/xAddr/NoSuchRoute")).Status); // an address that never was one
        }

        [Fact]
        public async Task AWallet_IsEncryptedAndOpened_WithThePasswordInTheBody()
        {
            using var server = Host<Startup>();
            var account = AccountData.CreateNewAccount();
            foreach (var nothing in new object[] { new { }, new { Password = "" } })
                Assert.Equal(HttpStatusCode.BadRequest, (await Ask(server, "POST", "/api/V1/GetEncryptWallet", nothing)).Status);
            Assert.Contains("nothing but spaces", (await Ask(server, "POST", "/api/V1/GetEncryptWallet", new { Password = "  " })).Text);
            Assert.False(Globals.IsWalletEncrypted); // never with an empty password

            Assert.Contains("Wallet Encrypted", (await Ask(server, "POST", "/api/V1/GetEncryptWallet", new { Password = Pw })).Text);
            Assert.True(Globals.IsWalletEncrypted);

            Globals.EncryptPassword = new SecureString();
            Assert.Contains("incorrect", (await Ask(server, "POST", "/api/V1/GetDecryptWallet", new { Password = "wrong" })).Text);
            Assert.Equal(0, Globals.EncryptPassword.Length);
            Assert.Contains("Success", (await Ask(server, "POST", "/api/V1/GetDecryptWallet", new { Password = Pw })).Text);
            Assert.Equal(Pw.Length, Globals.EncryptPassword.Length);

            (Globals.EncryptPassword, Globals.ValidatorAddress) = (new SecureString(), account.Address);
            Assert.Contains("Success", (await Ask(server, "POST", "/api/V1/GetEncryptedPassword", new { Password = Pw })).Text);
            Assert.Equal(Pw.Length, Globals.EncryptPassword.Length);
        }

        /// <summary>What the desktop wallet and scripts typed or sent, and what the node read from the address (taken from a run of both).</summary>
        [Theory]
        [InlineData("Summer#2024", "Summer")]
        [InlineData("Summer?2024", "Summer")]
        [InlineData("/Summer", "Summer")]
        [InlineData("./Summer", "Summer")]
        [InlineData("Summer/", "Summer")]
        [InlineData("Summer\\", "Summer")]
        [InlineData("Summer/#x", "Summer")]
        [InlineData("50%41off", "50Aoff")]
        [InlineData("50%off#1", "50%off")]
        [InlineData("100%defi", "100%DEfi")]
        [InlineData("%ab", "%AB")]
        [InlineData("%c3%a9", "é")]
        [InlineData("a b%2fc?d", "a b%2Fc")]
        [InlineData("a/b", "a%2Fb")]
        [InlineData("a/b", "a%2fb")]
        [InlineData("a#b/c", "a#b%2Fc")]
        [InlineData("my pass/1", "my+pass%2F1")]
        [InlineData("my pass/1", "my+pass%2f1")]
        [InlineData("100%defi#1", "100%defi")] // (curl and browsers leave the case alone)
        [InlineData("a%2fb#1", "a%2fb")]
        [InlineData("50%41#1", "50%41")]       // (an encoder that leaves # alone)
        public void WhatAnAddressMadeOfAPassword_IsKnown(string typed, string arrived) =>
            Assert.Contains(arrived, Services.WalletEncryptionService.AsAnAddressCarriedIt(typed));

        [Fact]
        public void OddPasswords_AreReadWithoutAnError()
        {
            Assert.Empty(Services.WalletEncryptionService.AsAnAddressCarriedIt(new string('#', 8193))); // longer than any address: nothing to read, and no memory spent on it
            foreach (var typed in new[] { "%", "#", "?", "/", "./", "%2F", "\0", "%00", "%2", new string('%', 8192), new string('/', 8191) + "x" })
                Assert.DoesNotContain(Services.WalletEncryptionService.AsAnAddressCarriedIt(typed).ToList(), p => p.Length == 0 || p == typed);
        }

        /// <summary>A wallet encrypted while the password travelled in the address holds what arrived there, and its owner knows what they typed.</summary>
        [Theory]
        [InlineData("Summer#2024", "Summer")]
        [InlineData("100%defi", "100%DEfi")]
        [InlineData("/Summer", "Summer")]
        [InlineData("a/b", "a%2Fb")]
        public async Task AWalletEncryptedThroughTheAddress_OpensWithWhatItsOwnerTypes(string typed, string arrived)
        {
            using var server = Host<Startup>();
            var account = AccountData.CreateNewAccount();
            Assert.Contains("Wallet Encrypted", (await Ask(server, "POST", "/api/V1/GetEncryptWallet", new { Password = arrived })).Text);
            Globals.ValidatorAddress = account.Address;
            foreach (var (route, password, opens) in new[] { ("GetDecryptWallet", "x" + typed, false), ("GetDecryptWallet", typed, true), ("GetEncryptedPassword", typed, true), ("GetEncryptedPassword", arrived, true) })
            {
                Globals.EncryptPassword = new SecureString();
                Assert.Contains(opens ? "Success" : "incorrect", (await Ask(server, "POST", "/api/V1/" + route, new { Password = password })).Text);
                Assert.Equal(opens ? arrived : "", Globals.EncryptPassword.ToUnsecureString()); // the one new keys are sealed with
            }
        }

        /// <summary>A password that was sent whole is asked for whole.</summary>
        [Fact]
        public async Task AWalletEncryptedWithTheWholePassword_DoesNotOpenWithAPartOfIt()
        {
            using var server = Host<Startup>();
            AccountData.CreateNewAccount();
            Assert.Contains("Wallet Encrypted", (await Ask(server, "POST", "/api/V1/GetEncryptWallet", new { Password = "Summer#2024" })).Text);
            foreach (var (password, opens) in new[] { ("Summer", false), ("#Summer", false), ("Summer#2025", false), ("Summer#2024", true) })
                Assert.Contains(opens ? "Success" : "incorrect", (await Ask(server, "POST", "/api/V1/GetDecryptWallet", new { Password = password })).Text);
        }

        /// <summary>A field that holds only spaces is a field that is missing.</summary>
        [Fact]
        public async Task ABlankField_IsRefusedByItsName()
        {
            using var server = Host<Startup>();
            foreach (var (path, body, field) in new (string, object, string)[]
            {
                ("/api/V1/ImportPrivateKey", new { PrivateKey = "  " }, "PrivateKey"),
                ("/api/V1/CreateSignatureFromPrivateKey", new { PrivateKey = "  ", Message = "m" }, "PrivateKey"),
                ("/api/V1/GetRestoreHDWallet", new { Mnemonic = "  " }, "Mnemonic"),
                ("/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = "  " }, "PrivateKey"),
                ("/rsapi/RSV1/DecodeRestoreCode", new { RestoreCode = "  " }, "RestoreCode"),
                ("/rsapi/RSV1/UnlockReserveAccount", new { Address = "  ", Password = Pw }, "Address"),
                ("/rsapi/RSV1/CallBackReserveAccountTx", new { Hash = "  ", Password = Pw }, "Hash"),
                ("/scapi/SCV1/ProveOwnership", new { SmartContractUID = "  " }, "SmartContractUID"),
            })
            {
                var (status, text) = await Ask(server, "POST", path, body);
                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Contains($"{field} is required.", text);
            }
        }

        [Fact]
        public async Task ABitcoinKey_IsNotImportedInAFormatThatIsNotKnown()
        {
            using var server = Host<Startup>();
            foreach (var format in new object[] { 99, -1, "9", "Nonsense" })
                Assert.Equal(HttpStatusCode.BadRequest, (await Ask(server, "POST", "/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = KeyHex, AddressFormat = format })).Status);
            Assert.Empty(Bitcoin.Models.BitcoinAccount.GetBitcoinAccounts() ?? new());
        }

        /// <summary>A key, phrase or restore code: taken from a program on this machine, refused to anyone else whatever they show.</summary>
        [Fact]
        public async Task AKey_IsTakenOnTheNodesOwnMachineOnly()
        {
            var info = ReserveAccount.CreateNewReserveAccount(Pw);
            var message = "a%2Fb / c ?";
            var shielded = Privacy.ShieldedHdDerivation.DeriveFromPrivateKey(KeyHex);
            var routes = new (string Path, object Body, string Answer)[]
            {
                ("/api/V1/CreateSignatureFromPrivateKey", new { PrivateKey = KeyHex, Message = message }, "."),
                ("/api/V1/ImportPrivateKey", new { PrivateKey = KeyHex, Scan = false }, "\"Address\""),
                ("/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = KeyHex, AddressFormat = 1 }, "New address has been imported"),
                ("/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = KeyHex.Replace('1', '2'), AddressFormat = "SegwitP2SH" }, "New address has been imported"),
                ("/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = new string('z', 52) }, "Incorrect key format"),
                ("/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = new string('z', 64) }, "Incorrect key format"),
                ("/btcapi/BTCV2/ImportPrivateKey", new { PrivateKey = new string('0', 64) }, "Incorrect key format"),
                ("/rsapi/RSV1/DecodeRestoreCode", new { info.RestoreCode }, info.PrivateKey),
                ("/rsapi/RSV1/DecodeRestoreCode", new { RestoreCode = "not a code" }, "Improper Restore Code"),
                ("/rsapi/RSV1/DecodeRestoreCode", new { RestoreCode = "one key".ToBase64() }, "Improper Restore Code"),
                ("/rsapi/RSV1/RecoverReserveAccountTx", new { info.RestoreCode, info.Address, Password = Pw }, "Could not find a state trei record"),
                ("/rsapi/RSV1/RestoreReserveAddress", new { info.RestoreCode, Password = Pw }, "Reserve Account Restored"),
                ("/privacyapi/PrivacyV1/GenerateShieldedAddress", new { WalletSeedHex = KeyHex }, "zfx_"),
                ("/privacyapi/PrivacyV1/ImportViewingKey", new { shielded.ZfxAddress, ViewingKeyBase64 = Convert.ToBase64String(shielded.ViewingKey32) }, "Imported view-only wallet"),
                ("/api/V1/GetRestoreHDWallet", new { Mnemonic = Phrase }, "Restored"),
            };
            using var server = Host<Startup>();
            (Globals.OpenAPI, Globals.APIToken) = (true, "operator-token".ToSecureString());
            var token = ("apitoken", "operator-token");
            foreach (var (path, body, answer) in routes)
            {
                // Another machine, a name that leads here, a page of another site, and a proxy on this machine that passes on someone else's request.
                foreach (var (from, header) in new[] { ("203.0.113.7", ("X", "1")), ("::ffff:10.0.0.4", ("X", "1")), ("127.0.0.1", ("Host", "node.example:7292")), ("127.0.0.1", ("X-Forwarded-For", "203.0.113.7")), ("127.0.0.1", ("X-Real-IP", "203.0.113.7")), ("127.0.0.1", ("Forwarded", "for=203.0.113.7")) })
                {
                    var refused = await Ask(server, "POST", path, body, from, token, header);
                    Assert.Equal((HttpStatusCode.Forbidden, OperatorRoutes.KeysStayHere), (refused.Status, JObject.Parse(refused.Text).Value<string>("Message")));
                }
                Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "POST", path, body, headers: new[] { token, ("Origin", "https://other.example") })).Status);
                Assert.Equal(HttpStatusCode.Forbidden, (await Ask(server, "POST", path, body)).Status); // being here does not stand for the token

                var taken = await Ask(server, "POST", path, body, headers: token);
                Assert.True(taken.Status == HttpStatusCode.OK && taken.Text.Contains(answer), $"{path}: {(int)taken.Status} {taken.Text}");
                if (path.EndsWith("CreateSignatureFromPrivateKey")) // the message is signed as it was sent
                    Assert.True(SignatureOf(message, taken.Text));
                if (!path.EndsWith("RestoreReserveAddress") && !path.StartsWith("/privacyapi")) // (those look at the body themselves)
                    Assert.Equal(HttpStatusCode.BadRequest, (await Ask(server, "POST", path, new { }, headers: token)).Status);
            }
            // A route that is given no key is asked from elsewhere as before.
            Assert.Equal(HttpStatusCode.OK, (await Ask(server, "GET", "/api/V1/CheckStatus", null, "203.0.113.7", token)).Status);
            Assert.Contains("Reserve Account has been unlocked", (await Ask(server, "POST", "/rsapi/RSV1/UnlockReserveAccount", new { info.Address, Password = Pw }, "203.0.113.7", token)).Text);
        }

        private static bool SignatureOf(string message, string signature)
        {
            var account = AccountData.RestoreAccount(KeyHex, false, true).Result;
            return Services.SignatureService.VerifySignature(account.Address, message, signature);
        }

        [Fact]
        public async Task AReserveAccountsRoutes_TakeThePasswordFromTheBody()
        {
            var info = ReserveAccount.CreateNewReserveAccount(Pw);
            using var server = Host<Startup>();
            Assert.Contains("must have a balance of 5 VFX", (await Ask(server, "POST", "/rsapi/RSV1/PublishReserveAccount", new { info.Address, Password = Pw })).Text);
            Assert.Contains("Could not find a Reserve TX with the hash: aa", (await Ask(server, "POST", "/rsapi/RSV1/CallBackReserveAccountTx", new { Hash = "aa", Password = Pw })).Text);
            Assert.Contains("Did not find an active Asset Queue", (await Ask(server, "POST", "/rsapi/RSV1/GetReserveAccountNFTAssets", new { SmartContractUID = "uid:1", info.Address, Password = Pw })).Text);
            foreach (var route in new[] { "PublishReserveAccount", "CallBackReserveAccountTx", "GetReserveAccountNFTAssets", "UnlockReserveAccount" })
                Assert.Equal(HttpStatusCode.BadRequest, (await Ask(server, "POST", "/rsapi/RSV1/" + route, new { info.Address, Hash = "aa", SmartContractUID = "uid:1" })).Status);
        }

        /// <summary>A wrong password is an answer: the route went on signing without a key, and never came back.</summary>
        [Fact]
        public async Task AReserveAccountProvesWhatItOwns_WithThePasswordInTheBody()
        {
            var info = ReserveAccount.CreateNewReserveAccount(Pw);
            var account = AccountData.CreateNewAccount();
            foreach (var (uid, owner) in new[] { ("reserve:1", info.Address), ("plain:1", account.Address) })
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = "", MinterAddress = owner, OwnerAddress = owner });
            using var server = Host<Startup>();
            Task<(HttpStatusCode, string Text)> Prove(object body) => Ask(server, "POST", "/scapi/SCV1/ProveOwnership", body).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Contains("Password is not correct", (await Prove(new { SmartContractUID = "reserve:1", Password = "wrong" })).Text);
            Assert.Contains("Password cannot be empty", (await Prove(new { SmartContractUID = "reserve:1" })).Text);
            Assert.Contains($"{info.Address}<>", JObject.Parse((await Prove(new { SmartContractUID = "reserve:1", Password = Pw })).Text).Value<string>("OwnershipScript"));
            Assert.Contains($"{account.Address}<>", JObject.Parse((await Prove(new { SmartContractUID = "plain:1" })).Text).Value<string>("OwnershipScript"));
            // The contract's id alone is no secret: that GET goes on.
            Assert.Contains($"{account.Address}<>", (await Ask(server, "GET", "/scapi/SCV1/ProveOwnership/plain:1")).Text);
        }

        /// <summary>The API's own description page shows the new form, with the header when every request needs the password.</summary>
        [Fact]
        public async Task TheApisDescription_ShowsTheNewForm()
        {
            (Globals.APIPassword, Globals.AlwaysRequireAPIPassword) = (Pw.ToEncrypt(), true);
            using var server = Host<Startup>();
            var (status, text) = await Ask(server, "GET", "/swagger/v1/swagger.json");
            Assert.Equal(HttpStatusCode.OK, status);
            var paths = (JObject)JObject.Parse(text)["paths"]!;
            Assert.NotNull(paths["/api/V1/UnlockWallet"]!["post"]!["requestBody"]);
            Assert.Contains("apipassword", paths["/api/V1/GetWalletInfo"]!["get"]!["parameters"]!.Select(p => p.Value<string>("name")));
            Assert.DoesNotContain("{password}", text);
            Assert.DoesNotContain("somePassword", text);
        }

        /// <summary>The browser wallet asks for the API password in a box of its own; it told its user to type it into the address bar.</summary>
        [Fact]
        public void TheBrowserWallet_NamesNoAddressWithASecret()
        {
            var page = BrowserWalletServices.BrowserUIService.GetHtml();
            Assert.DoesNotContain("{password}", page);
            Assert.Contains("fetch('/api/V1/UnlockWallet',{method:'POST'", page);
            Assert.Contains("id='unlock-pwd' type='password'", page);
            Assert.Contains("If it asks for an API token", page); // a node may refuse the page for more than its password
        }
    }
}
