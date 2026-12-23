using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The whole run with a real key of five holders that signs with three, and the real library: a holder gives a share that is
    /// not its own, the aggregation names it, and the run goes on at once in a new session without it.
    /// </summary>
    public partial class FrostSigningRunTests
    {
        /// <summary>The holders of a real key, answering over HTTP. The first that is sent a commitment set gives another holder's share, whenever it is asked.</summary>
        private sealed class RealHolders : HttpMessageHandler
        {
            private readonly Dictionary<string, string> _keyPackages;
            private readonly Dictionary<string, string> _hashes = new();
            private readonly Dictionary<(string Session, string Holder), (string Commitment, byte[] Secret)> _nonces = new();
            public readonly Dictionary<string, string> AddressOf = new();
            public readonly List<(string Session, string Holder)> Started = new();
            public string? Cheater;
            public RealHolders(Dictionary<string, string> keyPackages, IEnumerable<VBTCValidator> holders)
            {
                _keyPackages = keyPackages;
                foreach (var h in holders) AddressOf[h.IPAddress] = h.ValidatorAddress;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                var sent = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                object body = new { Success = true };
                lock (_nonces)
                {
                    if (path == "/frost/sign/start")
                    {
                        var start = JObject.Parse(sent);
                        string Of(string name) => start.GetValue(name, StringComparison.OrdinalIgnoreCase)!.Value<string>()!;
                        _hashes[Of("SessionId")] = Of("MessageHash");
                        Started.Add((Of("SessionId"), me));
                    }
                    else if (path.StartsWith("/frost/sign/round1/"))
                    {
                        if (!_nonces.TryGetValue((session, me), out var made))
                        {
                            var (commitment, secret, e) = FrostNative.SignRound1Nonces(_keyPackages[me]);
                            Assert.Equal(FrostNative.SUCCESS, e);
                            _nonces[(session, me)] = made = (commitment, secret);
                        }
                        body = new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = made.Commitment } };
                    }
                    else if (path.StartsWith("/frost/sign/round2/"))
                    {
                        var set = JsonConvert.DeserializeObject<Dictionary<string, string>>(sent)!;
                        Cheater ??= me;
                        var signer = me == Cheater ? set.Keys.First(a => a != me) : me;
                        var ids = FrostMPCService.BuildAddressToFrostIdentifierMap(FrostAggregateParticipantOrderTests.DkgParticipants);
                        var view = new JObject();
                        foreach (var (address, commitment) in set) view[ids[address]] = JToken.Parse(commitment);
                        var (share, e) = FrostNative.SignRound2Signature(_keyPackages[signer], _nonces[(session, signer)].Secret.ToArray(), view.ToString(Formatting.None), _hashes[session]);
                        Assert.Equal(FrostNative.SUCCESS, e);
                        body = new { Success = true, ShareGenerated = true, SignatureShare = share, SessionId = session };
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task AHolderThatGivesAnothersShare_IsNamedByTheLibrary_AndTheSameRunSignsWithoutIt()
        {
            const string keyUid = "fedcba9876543210fedcba9876543210:1700000001";
            var (keyPackages, pubkeyPackage) = FrostAggregateParticipantOrderTests.RealDkg();
            var groupKey = FrostMPCService.GroupKeyOf(pubkeyPackage)!;
            var script = new TaprootPubKey(Convert.FromHexString(groupKey)[^32..]).ScriptPubKey;
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script.ToHex(), SmartContractUID = "vault", Generation = 2, KeyUID = keyUid, MinSigners = 3,
                Holders = FrostAggregateParticipantOrderTests.DkgParticipants.ToList(), GroupKeyHex = groupKey,
            });
            var leader = FrostAggregateParticipantOrderTests.DkgParticipants[0];
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = keyUid, ValidatorAddress = leader, KeyPackage = keyPackages[leader], PubkeyPackage = pubkeyPackage, GroupPublicKey = groupKey,
                ParticipantOrderJson = JsonConvert.SerializeObject(FrostAggregateParticipantOrderTests.DkgParticipants),
                CreatedTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(),
            }));
            var holders = Holders(FrostAggregateParticipantOrderTests.DkgParticipants.ToArray());
            var handler = new RealHolders(keyPackages, holders);
            var coin = new Coin(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0), new TxOut(Money.Satoshis(50_000), script));
            var tx = Network.Main.CreateTransaction();
            tx.Inputs.Add(new TxIn(coin.Outpoint));
            tx.Outputs.Add(Money.Satoshis(49_000), new Key().PubKey.Hash.ScriptPubKey);
            var sessions = new List<(FrostCeremonyFailureCode Code, string[] Named)>();
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            Globals.FrostFFIAvailable = true;
            var priorValidator = Globals.ValidatorAddress;
            Globals.ValidatorAddress = leader;
            try
            {
                var result = await BitcoinTransactionService.SignTransactionWithFROST(tx, new List<Coin> { coin }, keyUid, holders, 51, coordinatorAddress: "xLeader",
                    onSession: s => sessions.Add((s.FailureCode, s.InvalidShareHolders.ToArray())));

                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal(new[] { FrostCeremonyFailureCode.Round2InvalidShares, FrostCeremonyFailureCode.None }, sessions.Select(s => s.Code));
                Assert.Equal(new[] { handler.Cheater! }, sessions[0].Named);
                var started = handler.Started.GroupBy(s => s.Session).Select(g => g.Select(s => s.Holder).ToList()).ToList();
                Assert.Equal(2, started.Count);
                Assert.Contains(handler.Cheater, started[0]);
                Assert.DoesNotContain(handler.Cheater, started[1]);
                var signed = Transaction.Parse(result.SignedTxHex, Network.Main);
                Assert.Null(signed.CreateValidator(new[] { coin.TxOut }).ValidateInput(0).Error);       // the second session's signature spends the coin
            }
            finally { Globals.ValidatorAddress = priorValidator; }
        }
    }
}
