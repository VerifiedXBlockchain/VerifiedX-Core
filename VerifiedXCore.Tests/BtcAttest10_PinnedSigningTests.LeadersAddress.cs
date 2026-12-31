using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A watched vault's signing session whose start came from another address first: the leader's own start is answered as the
    /// same session, and its address is then counted in the session's record while the table of signature checks is full.
    /// </summary>
    public partial class BtcAttest10_PinnedSigningTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TableFull_ALeadersAddress_IsKeptFromItsOwnStartOn_ForASessionAlreadyOpen(bool ledByTheRequester)
        {
            const string leaderIp = "203.0.113.50";
            var (priorSynced, priorMax) = (Globals.IsChainSynced, FrostSignatureChecks.MaxSources);
            Globals.IsChainSynced = true;
            FrostSignatureChecks.Clear();
            FrostSignatureChecks.MaxSources = 100;
            string? open = null;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Report(_btc.Mine(Pay(vault.Script, 150_000)));
                var request = await Request(vault.Uid, 0.001M);
                var pinned = BtcTx.Parse(Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins).TxHex, Network.Main);
                var leader = ledByTheRequester ? Minter : Signers[2];
                string Sign(string message) => SignatureService.CreateSignature(message, leader.Key, leader.Pub);
                var start = Announce(vault.Uid, vault.Script, request.Hash, pinned, leader.Address);
                start.SignerAddresses = Signers.Select(s => s.Address).ToList();
                start.RequiredThreshold = 51;
                start.LeaderSignature = Sign($"{start.SessionId}.{leader.Address}.{start.Timestamp}");
                start.ContentSignature = Sign(FrostDkgLeaderAuth.SigningStartMessage(start));
                FrostSessionStorage.SigningSessions[open = start.SessionId] = new SigningSession
                {
                    SessionId = start.SessionId, LeaderAddress = leader.Address, StartTimestamp = TimeUtil.GetTime(), LeaderStartTimestamp = start.Timestamp,
                    LeaderStartSignature = start.LeaderSignature, MessageHash = start.MessageHash, SmartContractUID = vault.Uid,
                    StartContentSignature = start.ContentSignature, StartMessage = FrostDkgLeaderAuth.SigningStartMessage(start), LeaderRemoteIp = "192.0.2.9",
                };
                for (var n = 0; FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source($"net:made-up-{n}", Shared: false)) != null; n++) { }

                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                async Task<(int Status, string Body)> Post(string path, string body, string? round2Signature = null)
                {
                    var context = await server.SendAsync(c =>
                    {
                        c.Request.Method = "POST";
                        c.Request.Path = path;
                        c.Connection.RemoteIpAddress = IPAddress.Parse(leaderIp);
                        c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                        c.Request.ContentLength = Encoding.UTF8.GetByteCount(body);
                        c.Request.ContentType = "application/json";
                        if (round2Signature == null) return;
                        c.Request.Headers["X-Frost-Leader"] = leader.Address;
                        c.Request.Headers["X-Frost-Timestamp"] = start.Timestamp.ToString();
                        c.Request.Headers["X-Frost-Signature"] = start.LeaderSignature;
                        c.Request.Headers[FrostDkgLeaderAuth.SigningContentHeader] = round2Signature;
                    });
                    using var reader = new StreamReader(context.Response.Body);
                    return (context.Response.StatusCode, await reader.ReadToEndAsync());
                }

                var (started, startBody) = await Post("/frost/sign/start", JsonConvert.SerializeObject(start));
                Assert.True(started == StatusCodes.Status200OK && startBody.Contains("already started"), $"{started} {startBody}");
                var (round2, round2Body) = await Post($"/frost/sign/round2/{open}", "{}", Sign(FrostDkgLeaderAuth.SigningRound2Message(open, "{}")));
                Assert.True(round2 != StatusCodes.Status429TooManyRequests && round2 != StatusCodes.Status403Forbidden, $"{round2} {round2Body}");
            }
            finally
            {
                if (open != null) FrostSessionStorage.SigningSessions.TryRemove(open, out _);
                FrostSignatureChecks.MaxSources = priorMax;
                FrostSignatureChecks.Clear();
                Globals.IsChainSynced = priorSynced;
            }
        }
    }
}
