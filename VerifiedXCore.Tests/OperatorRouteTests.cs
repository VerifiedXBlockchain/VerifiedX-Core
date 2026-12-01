using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The operator's routes on the signing server and on the validator API checked only that the connection came from
    /// this machine. A web page open in a browser on the machine connects from it too, and so does a page whose own name
    /// resolves to it, so such a page could clear a validator's signing records or start a full rescan. A route marked
    /// as the operator's now also needs a Host that names this machine and no sign of another site's page (the wallet
    /// API's rule), and the routes that change something answer POST only. Through the hosts' own pipelines.
    /// </summary>
    [Collection("DbContextSequential")]
    public class OperatorRouteTests : IDisposable
    {
        private const string Vault = "sc-operator-route-vault";
        private const string Reference = "aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11aa11";
        private const string Txid = "bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22bb22";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string? _priorValidator = Globals.ValidatorAddress;

        public OperatorRouteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"operator_routes_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorAddress ??= "xOperatorRouteValidator"; // the validator API maps its routes only on a validator
        }

        public void Dispose()
        {
            Globals.ValidatorAddress = _priorValidator;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static async Task<HttpStatusCode> Send<TStartup>(string method, string path, string from = "127.0.0.1",
            string? host = null, string? origin = null, string? secFetchSite = null) where TStartup : class
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<TStartup>());
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = method;
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                if (host != null) c.Request.Host = new HostString(host);
                if (origin != null) c.Request.Headers["Origin"] = origin;
                if (secFetchSite != null) c.Request.Headers["Sec-Fetch-Site"] = secFetchSite;
            });
            return (HttpStatusCode)context.Response.StatusCode;
        }

        private static bool Recorded() => FrostSignedWithdrawalEvidence.Get(Vault, Reference) != null;

        [Fact]
        public async Task TheSigningServersOperatorRoute_IsNotRunForAPageOpenOnTheMachine()
        {
            Assert.True(FrostSignedWithdrawalEvidence.Record(Vault, Reference, Txid, new[] { Txid + ":0" }));
            var clear = $"/frost/evidence/clear/{Vault}/{Reference}";

            // A page whose own name resolves to this machine: the connection is local, the Host is the page's.
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("POST", clear, host: "rebound.example:7295"));
            // A page of another site posting to this machine: the browser says where the request comes from.
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("POST", clear, host: "localhost:7295", origin: "https://other.example"));
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("POST", clear, host: "127.0.0.1:7295", origin: "null"));
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("POST", clear, host: "localhost:7295", secFetchSite: "cross-site"));
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("POST", clear, host: "localhost:7295", secFetchSite: "same-site")); // another port of this machine
            // Another machine, whatever it says.
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("POST", clear, from: "203.0.113.7", host: "localhost:7295"));
            Assert.True(Recorded(), "a request that is not the operator's cleared a signing record");

            // The same holds for a route that only reads.
            Assert.Equal(HttpStatusCode.Forbidden, await Send<FrostStartup>("GET", "/frost/keystore", host: "rebound.example:7295"));
            Assert.Equal(HttpStatusCode.OK, await Send<FrostStartup>("GET", "/frost/keystore", host: "localhost:7295"));

            // The operator at the machine, with a command-line client: as before.
            Assert.Equal(HttpStatusCode.OK, await Send<FrostStartup>("POST", clear, host: "localhost:7295"));
            Assert.False(Recorded());
            Assert.True(FrostSignedWithdrawalEvidence.Record(Vault, Reference, Txid, new[] { Txid + ":0" }));
            Assert.Equal(HttpStatusCode.OK, await Send<FrostStartup>("POST", clear, from: "::1", host: "[::1]:7295"));
            Assert.False(Recorded());
        }

        /// <summary>The same server answers its peers, which name it by whatever address they reach it at: their routes are not held to the rule.</summary>
        [Fact]
        public async Task APeersRoute_IsAnsweredWhateverHostItNames()
        {
            Assert.Equal(HttpStatusCode.OK, await Send<FrostStartup>("GET", "/health", from: "203.0.113.7", host: "validator.example:7295", origin: "https://other.example"));
            Assert.Equal(HttpStatusCode.OK, await Send<StartupP2PCaster>("GET", "/valapi/validator/GetMembershipRecord/0", from: "203.0.113.7", host: "validator.example:7294"));
        }

        [Fact]
        public async Task TheValidatorApisOperatorRoute_IsNotRunForAPageOpenOnTheMachine_AndAChangeTakesAPost()
        {
            const string clear = "/valapi/validator/ClearAttestationGuard";
            Assert.Equal(HttpStatusCode.Forbidden, await Send<StartupP2PCaster>("POST", clear, host: "rebound.example:7294"));
            Assert.Equal(HttpStatusCode.Forbidden, await Send<StartupP2PCaster>("POST", clear, host: "localhost:7294", origin: "https://other.example"));
            Assert.Equal(HttpStatusCode.Forbidden, await Send<StartupP2PCaster>("POST", clear, host: "localhost:7294", secFetchSite: "cross-site"));
            Assert.Equal(HttpStatusCode.Forbidden, await Send<StartupP2PCaster>("POST", clear, from: "203.0.113.7", host: "localhost:7294"));
            Assert.Equal(HttpStatusCode.OK, await Send<StartupP2PCaster>("POST", clear, host: "localhost:7294"));

            // A route that changes something is not reached by a GET, which a page can make a browser send with an image tag.
            foreach (var route in new[] { "ClearMembershipRecord", "ClearAttestationGuard", "BootstrapResetForce", "VreeMaintenanceHold/60" })
                Assert.Equal(HttpStatusCode.MethodNotAllowed, await Send<StartupP2PCaster>("GET", "/valapi/validator/" + route, host: "localhost:7294"));
        }
    }
}
