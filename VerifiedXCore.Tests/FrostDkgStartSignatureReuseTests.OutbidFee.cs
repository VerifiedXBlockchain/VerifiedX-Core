using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>
        /// The coordinator against this node's own FROST server, every place there held by leaders that paid the priority fee and hold far more
        /// than the owner: whether the owner paid it before or not, the ceremony pays nothing, and names the fee that wins a place there. Begun
        /// again with that fee it pays it once, and its start is taken.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnOwnerOutbidAtAValidatorItNeeds_IsToldTheFee_AndGetsThePlaceWithIt(bool paidBefore)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x") });
            using var room = new FewPlaces(owner.Address) { Paid = paidBefore ? 1M : 0M };
            FrostSessionStorage.TicketFeesForTests = a => a == owner.Address ? room.Paid : 1M;
            foreach (var held in EveryPlaceTaken())
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = held.LeaderAddress!, Balance = 1_000_000M, Nonce = 0 });
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();
            var fullIp = validators.Single(v => v.ValidatorAddress == Globals.ValidatorAddress).IPAddress;
            var answers = new List<(HttpStatusCode Status, string Body)>();
            var prior = FrostMPCService.SigningHttpForTests;
            var priorRetry = FrostMPCService.AskedAgainAfter;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(async request =>
            {
                HttpResponseMessage Answer(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
                var path = request.RequestUri!.AbsolutePath;
                // Every other validator joins, and gives no commitment: the ceremony is not run further than its start.
                if (request.RequestUri.Host != fullIp) return path == "/frost/dkg/start" ? Answer(HttpStatusCode.OK, "{\"Success\":true}") : Answer(HttpStatusCode.NotFound, "{}");
                var (status, body) = await SendFrom(server, StartedFrom, request.Method.Method, path, body: request.Content == null ? null : await request.Content.ReadAsStringAsync());
                if (path == "/frost/dkg/start") answers.Add((status, body));
                return Answer(status, body);
            })) { Timeout = TimeSpan.FromSeconds(30) };
            var paid = 0M;
            async Task<FrostMPCService.FrostDkgRun> Create(decimal? priorityFee) => await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, validators, 51,
                participantShortfall: n => n >= validators.Count ? null : $"Only {n} validator(s) are reachable",
                payPriorityFee: () => { paid += priorityFee ?? 1M; room.Paid += priorityFee ?? 1M; return Task.FromResult(true); }, priorityFee: priorityFee);
            try
            {
                // The in-process validator answers from fixture state. Only the pause between retries is simulated.
                FrostMPCService.AskedAgainAfter = TimeSpan.FromMilliseconds(50);
                var run = await Create(null);
                Assert.Null(run.Result);
                Assert.Equal((0M, (decimal?)1.01M), (paid, run.PriorityFeeThatWins));
                Assert.All(answers, a => Assert.Equal((HttpStatusCode.TooManyRequests, !paidBefore), (a.Status, a.Body.Contains(DkgPriorityFee.Marker))));

                room.Paid = 0M;                                                                  // what it paid before counts no more
                answers.Clear();
                await Create(run.PriorityFeeThatWins);
                Assert.Equal(1.01M, paid);
                Assert.Equal(HttpStatusCode.TooManyRequests, answers[0].Status);
                Assert.Contains(answers, a => a.Status == HttpStatusCode.OK);
            }
            finally
            {
                FrostMPCService.AskedAgainAfter = priorRetry;
                FrostMPCService.SigningHttpForTests = prior;
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }
    }
}
