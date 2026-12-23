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
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// #665: a signing ceremony took every holder that answered Round 1 into the commitment set, so one Round 2 miss failed
    /// it even with more than enough shares; a run signed its inputs one ceremony after another and threw away the ones
    /// already signed when a later input failed. For a key the chain records, exactly as many as it signs with now go on to
    /// Round 2 (rotating with the session); a run opens a new session at once without a holder that withheld; and inputs
    /// already signed are kept for the next run of the same transaction.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FrostSigningRunTests : IDisposable
    {
        private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"signrun_{Guid.NewGuid():N}") + System.IO.Path.DirectorySeparatorChar;
        private readonly string? _priorPath = Globals.CustomPath;
        private readonly HttpClient _priorHttp = FrostMPCService.SigningHttpForTests;
        private readonly bool _priorFfi = Globals.FrostFFIAvailable;
        private const string KeyUid = "0123456789abcdef0123456789abcdef:1700000000";

        public FrostSigningRunTests()
        {
            System.IO.Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            VerifiedXCore.Data.DbContext.Initialize();
            FrostSignatureStore.Clear();
            // A later key of a vault, recorded by the chain: signs with two of its four holders.
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = "5120" + new string('1', 64), SmartContractUID = "vault", Generation = 1, KeyUID = KeyUid, MinSigners = 2,
                Holders = new List<string> { "xA", "xB", "xC", "xD" }, GroupKeyHex = new string('2', 64),
            });
        }

        public void Dispose()
        {
            BitcoinTransactionService.CeremonyForTests = null;
            FrostMPCService.SigningHttpForTests = _priorHttp;
            Globals.FrostFFIAvailable = _priorFfi;
            FrostSignatureStore.Clear();
            try { VerifiedXCore.Data.DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorPath;
            try { System.IO.Directory.Delete(_root, recursive: true); } catch { }
        }

        private static List<VBTCValidator> Holders(params string[] addresses) =>
            addresses.Select((a, i) => new VBTCValidator { ValidatorAddress = a, IPAddress = $"10.0.0.{i + 1}", IsActive = true }).ToList();

        /// <summary>The key the test coins are paid to, so a signature made here signs their inputs (a kept one is checked before use).</summary>
        private static readonly Key VaultKey = new Key();
        private static readonly Script VaultScript = VaultKey.PubKey.GetTaprootFullPubKey().ScriptPubKey;

        /// <summary>The signature of an input with sighash <paramref name="sighashHex"/> over a coin paid to <see cref="VaultScript"/>.</summary>
        // One per sighash: a Schnorr signature draws fresh randomness, so two of the same input differ.
        private static string RealSignature(string sighashHex) => Signatures.GetOrAdd(sighashHex, h =>
            Convert.ToHexString(VaultKey.SignTaprootKeySpend(new uint256(Convert.FromHexString(h)), TaprootSigHash.Default).ToBytes()).ToLowerInvariant());
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Signatures = new(StringComparer.Ordinal);

        private static (Transaction Tx, List<Coin> Coins) TwoInputs()
        {
            var script = VaultScript;
            var coins = Enumerable.Range(0, 2).Select(i => new Coin(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0), new TxOut(Money.Satoshis(50_000), script))).ToList();
            var tx = Network.Main.CreateTransaction();
            foreach (var c in coins) tx.Inputs.Add(new TxIn(c.Outpoint));
            tx.Outputs.Add(Money.Satoshis(90_000), new Key().PubKey.Hash.ScriptPubKey);
            return (tx, coins);
        }

        private static FrostCeremonyOutcome Signed(string sighash, int input) =>
            FrostCeremonyOutcome.Ok(new FrostSigningResult { SchnorrSignature = RealSignature(sighash), MessageHash = sighash, SignatureValid = true }, "s", input);

        [Fact]
        public async Task AHolderThatWithholds_IsLeftOutOfANewSessionAtOnce_AndTheRunGoesOn()
        {
            var calls = new List<(int Input, string[] Asked)>();
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                calls.Add((input, asked.Select(v => v.ValidatorAddress).ToArray()));
                if (input == 1 && asked.Any(v => v.ValidatorAddress == "xW"))
                {
                    var withheld = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2SharesWithheld, "s", "withheld", inputIndex: input);
                    withheld.Withholders = new List<string> { "xW" };
                    return Task.FromResult(withheld);
                }
                return Task.FromResult(Signed(sighash, input));
            };
            var (tx, coins) = TwoInputs();
            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx, coins, KeyUid, Holders("xA", "xW", "xC", "xD"), 51);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(new[] { 0, 1, 1 }, calls.Select(c => c.Input));
            Assert.Contains("xW", calls[1].Asked);
            Assert.DoesNotContain("xW", calls[2].Asked);                                     // the same run, a new session without it
        }

        /// <summary>
        /// A holder whose share does not verify is left out of a new session in the same run, as one that gave none is, and a run
        /// that then fails names each for what it did. The run ends there when the rest are fewer than the key signs with (two).
        /// </summary>
        [Fact]
        public async Task AHolderWhoseShareDoesNotVerify_IsLeftOutOfANewSessionAtOnce_WhileTheRestAreEnough()
        {
            var asks = new List<string>();
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                asks.Add(string.Join(",", asked.Select(v => v.ValidatorAddress)));
                var bad = asks.Count != 2;
                var outcome = FrostCeremonyOutcome.Fail(bad ? FrostCeremonyFailureCode.Round2InvalidShares : FrostCeremonyFailureCode.Round2SharesWithheld, "s", "failed", inputIndex: input);
                (bad ? outcome.InvalidShareHolders : outcome.Withholders).Add(asked[0].ValidatorAddress);
                return Task.FromResult(outcome);
            };
            var (tx, coins) = TwoInputs();
            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx, coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.False(result.Success);
            Assert.Equal(new[] { "xA,xB,xC,xD", "xB,xC,xD", "xC,xD" }, asks);                // without xC one holder would be left
            Assert.Equal(new[] { "xA", "xC" }, result.Ceremony!.InvalidShareHolders);
            Assert.Equal(new[] { "xB" }, result.Ceremony.Withholders);
        }

        [Fact]
        public async Task InputsAlreadySigned_AreKeptForTheNextRunOfTheSameTransaction()
        {
            var (tx, coins) = TwoInputs();
            var calls = new List<int>();
            var failSecond = true;
            string? signedFirst = null;
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                calls.Add(input);
                if (input == 0) signedFirst = RealSignature(sighash);
                return Task.FromResult(input == 1 && failSecond
                    ? FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "too few", inputIndex: input)
                    : Signed(sighash, input));
            };
            var first = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);
            Assert.False(first.Success);
            Assert.Equal(new[] { 0, 1 }, calls);

            failSecond = false;
            calls.Clear();
            var second = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);
            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal(new[] { 1 }, calls);                                                // input 0 is not signed again
            var signed = Transaction.Parse(second.SignedTxHex, Network.Main);
            Assert.Equal(signedFirst, Convert.ToHexString(signed.Inputs[0].WitScript.Pushes.First()).ToLowerInvariant());
        }

        /// <summary>Four holders answer Round 1 for a key that signs with two: Round 2 goes to two of them, with only their commitments.</summary>
        private sealed class Committers : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public readonly Dictionary<string, string> Round2Bodies = new();
            private readonly Dictionary<string, string> _own;
            public Committers() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = _own[me] } };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    var sent = await request.Content!.ReadAsStringAsync(ct);
                    lock (Round2Bodies) Round2Bodies[me] = sent;
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task ForAKeyTheChainRecords_ExactlyAsManyAsItSignsWith_GoOnToRound2()
        {
            var handler = new Committers();
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            Globals.FrostFFIAvailable = true;
            await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.Equal(2, handler.Round2Bodies.Count);
            foreach (var sent in handler.Round2Bodies.Values)
                Assert.Equal(handler.Round2Bodies.Keys.OrderBy(a => a, StringComparer.Ordinal),
                    JsonConvert.DeserializeObject<Dictionary<string, string>>(sent)!.Keys.OrderBy(a => a, StringComparer.Ordinal));
        }
    }
}
