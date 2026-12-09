using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A ban reaches every server: the FROST server drops a banned address's request before any route reads it, as the
    /// API and P2P servers do. Before, the FROST server never looked at the ban list, so an address banned for a forged
    /// round-data read went on calling the FROST routes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBanListTests
    {
        private static async Task<HttpStatusCode?> Post(TestServer server, string from)
        {
            try
            {
                var context = await server.SendAsync(c =>
                {
                    c.Request.Method = "POST";
                    c.Request.Path = "/frost/backup/check";
                    c.Request.ContentType = "application/json";
                    c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("[]"));
                    c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                });
                return context.RequestAborted.IsCancellationRequested ? null : (HttpStatusCode)context.Response.StatusCode;
            }
            catch (Exception) { return null; }   // dropped: the server aborted the request
        }

        [Fact]
        public async Task TheFrostServer_DropsABannedAddressBeforeAnyRoute_AndAnswersOthers()
        {
            var (prior, priorFfi) = (Globals.BannedIPs, Globals.FrostFFIAvailable);
            Globals.FrostFFIAvailable = true;
            Globals.BannedIPs = new ConcurrentDictionary<string, Peers>();
            Globals.BannedIPs["203.0.113.9"] = new Peers { PeerIP = "203.0.113.9" };
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                Assert.Null(await Post(server, "203.0.113.9"));                              // banned: no route answers
                Assert.NotNull(await Post(server, "203.0.113.10"));                          // another address is answered
            }
            finally { (Globals.BannedIPs, Globals.FrostFFIAvailable) = (prior, priorFfi); }
        }
    }
}
