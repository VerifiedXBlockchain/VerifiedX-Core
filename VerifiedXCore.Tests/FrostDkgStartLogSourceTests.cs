using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A log keeps only so many lines a minute from one place in the code, and anyone can have a key ceremony start
    /// refused. The lines of a start that was taken are logged from a place of their own, so a minute of refused starts
    /// does not hold them back. Driven through POST /frost/dkg/start.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgStartLogSourceTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly List<string> _opened = new();

        public FrostDkgStartLogSourceTests() : base(realMainnetRules: false)
        {
            FrostSessionStorage.ForgetDkgStarts();
        }

        public override void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            Globals.IsChainSynced = _priorSynced;
            Globals.ValidatorAddress = _priorValidator;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            base.Dispose();
        }

        /// <summary>This node is Signers[1], at the tip.</summary>
        private async Task<HttpClient> Participant()
        {
            await Start();
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[1].Address;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            return server.CreateClient();
        }

        private static string SignedBy(V signer, string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, signer.Key, signer.Pub);

        /// <summary>A start as the leader's own node sends it, for the participants given.</summary>
        private FrostDKGStartRequest LeadersStart(IEnumerable<V> participants, V leader)
        {
            var timestamp = TimeUtil.GetTime();
            var sessionId = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N"), LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = SignedBy(leader, $"{sessionId}.{leader.Address}.{timestamp}"),
                ParticipantAddresses = participants.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
            start.BodySignature = SignedBy(leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        private async Task<(HttpStatusCode Status, string Body)> Post(HttpClient client, FrostDKGStartRequest start)
        {
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode) _opened.Add(start.SessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private static ConcurrentQueue<(string Text, string FileName)> LogQueued() =>
            (ConcurrentQueue<(string Text, string FileName)>)typeof(LogUtility)
                .GetField("FileQueue", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        [Fact]
        public async Task TheLineOfAStartThatWasTaken_IsWritten_HoweverManyStartsWereRefusedThatMinute()
        {
            var client = await Participant();
            var clock = LogFile.Clock;
            long now = 90 * 60_000;
            LogFile.Clock = () => now;
            LogQueued().Clear(); // nothing drains it in tests
            try
            {
                // A leader whose account holds nothing on chain: each of its starts is refused, and the refusal logged.
                var unknown = NewKey();
                for (var i = 0; i < LogFile.MaxLinesPerSourceAMinute + 10; i++)
                    Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(client, LeadersStart(Signers, unknown))).Status);

                var start = LeadersStart(Signers, Signers[0]);
                var (status, body) = await Post(client, start);
                Assert.True(status == HttpStatusCode.OK, body);

                var queued = LogQueued().Select(e => e.Text).ToList();
                // The refusals used their place's minute up...
                Assert.Equal(LogFile.MaxLinesPerSourceAMinute, queued.Count(t => t.Contains("[FrostStartup.DKGStart] : [FROST] DKG start refused")));
                Assert.Contains(queued, t => t.Contains("[FrostStartup.DKGStart] : more than"));
                // ...and the line of the start that was taken is there all the same.
                Assert.Single(queued, t => t.Contains($"[FrostStartup.DKGStart.Started] : [FROST] DKG ceremony started with real FROST crypto. Session: {start.SessionId},"));
            }
            finally
            {
                LogQueued().Clear();
                LogFile.Clock = clock;
            }
        }
    }
}
