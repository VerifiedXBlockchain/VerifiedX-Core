using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>Where a node asks a seat for its signature when the registry lists no address for it (BaseSignerSetPolicy.AddressToAskAt).</summary>
    public partial class SeatRollCallTests
    {
        /// <summary>Answers no request, and keeps the host each went to.</summary>
        private sealed class HostsAsked : HttpMessageHandler
        {
            public readonly ConcurrentBag<string> Hosts = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Hosts.Add(request.RequestUri!.Host);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }

        /// <summary>
        /// All ten seats vote, and for 1,000 blocks none carried a heartbeat of six of them, so the registry does not list those. The set in force was taken
        /// before the seats named an address, so an election has none for them either, and this node's directory knows one of the six, at a newer address.
        /// For a Bitcoin report, a burn on Base and an election each seat is asked for its signature all the same: where the registry has no address for
        /// it at the directory's, else at the last it named on chain.
        /// </summary>
        [Fact]
        public async Task SeatsTheRegistryDoesNotList_AreAskedForTheirSignatures_AtTheirLastAddressOnChain()
        {
            await NetworkWithCommittee();
            Globals.SeatChangePointBlocks = 2_400;                                                 // the first set stays in force to block 3,000
            await Apply(Globals.LastBlock.Height + 1, _seats.Select((s, i) => Life(s, ip: AddressOf(i))).ToArray());
            await RunCommittee(1_650, _ => _seats, Honest);
            await Apply(1_651, _seats.Skip(5).Take(4).Select((s, i) => Life(s, ip: AddressOf(5 + i))).ToArray());
            await RunCommittee(1_790, _ => _seats, Honest);
            var (tip, me) = (Globals.LastBlock.Height, _seats[5]);
            Assert.Equal(_seats.Skip(5).Take(4).Select(s => s.Address).ToHashSet(), VBTCValidatorRegistry.GetActiveValidatorsAt(tip).Select(v => v.ValidatorAddress).ToHashSet());
            string At(int seat) => seat == 0 ? "198.51.100.7" : AddressOf(seat);
            List<string> Of(IEnumerable<int> seats) => seats.Select(At).OrderBy(ip => ip, StringComparer.Ordinal).ToList();
            List<string> Sorted(IEnumerable<string> ips) => ips.OrderBy(ip => ip, StringComparer.Ordinal).ToList();
            var (directory, handler, get) = (Globals.NetworkValidators, NodeHttp.PeerHandlerForTests, VreeService.HttpGet);
            var asked = new HostsAsked();
            var elected = new ConcurrentBag<string>();
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = "0" + me.Key.secret.ToString("x"), IsValidating = true });
            try
            {
                Globals.NetworkValidators = new(new[] { KeyValuePair.Create(_seats[0].Address, new NetworkValidator { Address = _seats[0].Address, IPAddress = "::ffff:" + At(0) }) });
                NodeHttp.PeerHandlerForTests = asked;
                VreeService.HttpGet = (ip, _) => { elected.Add(ip); return Task.FromResult<string?>(null); };

                var members = ValidatorSeats.SetInForceAt(tip + 1)!.Members.ToHashSet();
                Assert.Equal(Of(Enumerable.Range(0, 10)), Sorted(BtcReportService.SignatureExchangePeers(members, tip).Select(p => p.IPAddress.Replace("::ffff:", ""))));

                foreach (var seat in _seats.Where(s => s != me))
                    Assert.Equal("the seat's route did not answer the ask", (await BurnAttestations.AskSeat(seat.Address, new BurnAttestations.Claim(), 1)).Refusal);
                Assert.Equal(Of(Enumerable.Range(0, 10).Where(i => i != 5)), Sorted(asked.Hosts));

                Elect();
                var view = VreeService.CurrentView()!;
                Assert.Equal(_seats[9].Address, Assert.Single(view.Epoch.Electors, e => string.IsNullOrEmpty(e.Value.IPAddress)).Key);
                await VreeService.CollectRungAsync(view, 0, me.Address);
                Assert.Equal(Of(new[] { 6, 7, 8, 9 }), Sorted(elected));
            }
            finally { (Globals.NetworkValidators, NodeHttp.PeerHandlerForTests, VreeService.HttpGet) = (directory, handler, get); }
        }

        /// <summary>
        /// A seat asked to leave before the roll call's first change point, so neither its row nor a set keeps an address of it, and its last one is looked
        /// up in the blocks. It is asked there, unless the text it had put there is no address: nothing is sent to that.
        /// </summary>
        [Theory]
        [InlineData("7.7.8.10", "7.7.8.10")]
        [InlineData("::ffff:7.7.8.10", "7.7.8.10")]
        [InlineData("7.7.8.10:1/x?", null)]
        [InlineData("seat.example", null)]
        public async Task ASeatThatAskedToLeaveBeforeTheRollCall_IsAskedAtTheAddressFoundInTheBlocks(string announced, string? askedAt)
        {
            await Network(10, 1_000);
            var leaves = _seats[9];
            await Apply(602, Life(leaves, ip: announced));
            await Through(1_099);
            await Apply(1_100, Signed(leaves, TransactionType.VBTC_V2_VALIDATOR_EXIT, JObject.FromObject(new { ValidatorAddress = leaves.Address }).ToString()));
            ValidatorSeats.RequestLeave(leaves.Address, 1_100, toS3C: false);                      // as the bonds do, which are off here
            await Through(1_202);
            var row = ValidatorSeats.Row(leaves.Address)!;
            Assert.Null(row.LastIPAddress);
            Assert.Equal(new[] { leaves.Address }, BaseSignerSetPolicy.ToFind(new[] { row }));
            var elector = new VBTCValidator { ValidatorAddress = leaves.Address, IPAddress = "" };
            Assert.Null(VreeService.ContactIp(elector));
            BaseSignerSetPolicy.FindAddresses(new[] { leaves.Address });
            Assert.Equal(askedAt, VreeService.ContactIp(elector));
        }
    }
}
