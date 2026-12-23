using System;
using System.Collections.Concurrent;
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
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Finished input signatures outlive the run and the leader that made them: kept on disk, so a restarted node does not
    /// sign them again, and passed between leaders through the key's holders. Each is used only when it signs its input
    /// over its own coin, so a wrong one costs only a signing.
    /// </summary>
    public partial class FrostSigningRunTests
    {
        private const string GroupKey = "2222222222222222222222222222222222222222222222222222222222222222"; // the recorded key's, as kept under

        private static List<string> SighashesOf(Transaction tx, List<Coin> coins) =>
            FrostKeptSignatures.Sighashes(tx, tx.Inputs.Select(i => coins.First(c => c.Outpoint == i.PrevOut).TxOut).ToArray());

        private static List<PinnedWithdrawalCoin> PrevoutsOf(Transaction tx, List<Coin> coins) =>
            tx.Inputs.Select(i => PinnedWithdrawalCoin.FromCoin(coins.First(c => c.Outpoint == i.PrevOut))).ToList();

        [Fact]
        public async Task InputsSignedBeforeARestart_AreReadFromDisk_AndNotSignedAgain()
        {
            var (tx, coins) = TwoInputs();
            var calls = new List<int>();
            var failSecond = true;
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                calls.Add(input);
                return Task.FromResult(input == 1 && failSecond
                    ? FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "too few", inputIndex: input)
                    : Signed(sighash, input));
            };
            Assert.False((await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51)).Success);

            FrostSignatureStore.ForgetInMemoryForTests(); // the node restarts
            failSecond = false;
            calls.Clear();
            var second = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal(new[] { 1 }, calls);
        }

        [Fact]
        public async Task AKeptSignatureThatDoesNotSignItsInput_IsNotUsed_AndTheInputIsSigned()
        {
            var (tx, coins) = TwoInputs();
            var sighashes = SighashesOf(tx, coins);
            FrostSignatureStore.Keep(GroupKey, sighashes[0], RealSignature(sighashes[1])); // another input's signature
            var calls = new List<int>();
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) => { calls.Add(input); return Task.FromResult(Signed(sighash, input)); };

            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(new[] { 0, 1 }, calls);
            Assert.Equal(RealSignature(sighashes[0]), Convert.ToHexString(Transaction.Parse(result.SignedTxHex, Network.Main).Inputs[0].WitScript.Pushes.First()).ToLowerInvariant());
        }

        /// <summary>
        /// A leader that holds input 1 signed sends it with its start; the holders hand back input 0, signed by an earlier
        /// leader. The run takes it, ends the session, and asks no holder for a nonce or a share.
        /// </summary>
        [Fact]
        public async Task ALeader_TakesTheInputsTheHoldersHandBack_AndSendsTheOnesItHolds()
        {
            var (tx, coins) = TwoInputs();
            var sighashes = SighashesOf(tx, coins);
            FrostSignatureStore.Keep(GroupKey, sighashes[1], RealSignature(sighashes[1]));
            var handler = new HandsBack(new[] { new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[0]) } });
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            Globals.FrostFFIAvailable = true;

            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.True(result.Success, result.ErrorMessage);
            var signed = Transaction.Parse(result.SignedTxHex, Network.Main);
            for (var i = 0; i < 2; i++)
                Assert.Equal(RealSignature(sighashes[i]), Convert.ToHexString(signed.Inputs[i].WitScript.Pushes.First()).ToLowerInvariant());
            Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/frost/sign/round"));
            var start = JsonConvert.DeserializeObject<FrostSigningStartRequest>(handler.Starts.First())!;
            Assert.Equal(new[] { 1 }, start.KeptSignatures!.Select(k => k.InputIndex));
            Assert.True(FrostSignatureStore.TryGet(GroupKey, sighashes[0], out _)); // kept for its next run too
        }

        [Fact]
        public async Task ALeader_KeepsNoHandedBackSignatureThatDoesNotSignItsInput()
        {
            var (tx, coins) = TwoInputs();
            var sighashes = SighashesOf(tx, coins);
            var handler = new HandsBack(new[]
            {
                new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[1]) },
                new KeptInputSignature { InputIndex = 1, Signature = new string('f', 128) },
            });
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            Globals.FrostFFIAvailable = true;

            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.False(result.Success); // nothing here answers a nonce: the run goes on to Round 1, and fails there
            Assert.Contains(handler.Paths, p => p.StartsWith("/frost/sign/round1/"));
            Assert.False(FrostSignatureStore.TryGet(GroupKey, sighashes[0], out _));
            Assert.False(FrostSignatureStore.TryGet(GroupKey, sighashes[1], out _));
        }

        /// <summary>
        /// One holder hands back a wrong signature for an input and the others the right one: the leader tries each holder's
        /// answer until one signs the input, so the input is taken whichever answer is read first. The wrong one arrives last
        /// here; run several times, since the answers are kept in no set order.
        /// </summary>
        [Fact]
        public async Task ALeader_TakesARightHandedBackSignature_ThoughAnotherHolderHandsBackAWrongOne()
        {
            Globals.FrostFFIAvailable = true;
            for (var run = 0; run < 12; run++)
            {
                var (tx, coins) = TwoInputs();
                var sighashes = SighashesOf(tx, coins);
                FrostSignatureStore.Keep(GroupKey, sighashes[1], RealSignature(sighashes[1]));
                var wrong = new[] { new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[1]) } };
                var right = new[] { new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[0]) } };
                var handler = new HandsBack(host => host == "10.0.0.1" ? wrong : right, lateHost: "10.0.0.1");
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);

                var result = await BitcoinTransactionService.SignTransactionWithFROST(tx.Clone(), coins, KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                Assert.True(result.Success, $"run {run}: {result.ErrorMessage}");
                Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/frost/sign/round"));
                Assert.True(FrostSignatureStore.TryGet(GroupKey, sighashes[0], out var kept));
                Assert.Equal(RealSignature(sighashes[0]), kept);
            }
        }

        /// <summary>
        /// Each holder's first signature for an input is the only one of its tried: a holder that names an input many times
        /// costs no more checks than one that names it once.
        /// </summary>
        [Fact]
        public void HandedBackSignatures_AreTriedOncePerHolderAndInput()
        {
            var (tx, coins) = TwoInputs();
            var sighashes = SighashesOf(tx, coins);
            var prevouts = PrevoutsOf(tx, coins);
            var wrongThenRight = new[]
            {
                new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[1]) },
                new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[0]) },
            };

            Assert.Equal(0, FrostKeptSignatures.TakeValidFromEach("onekey", tx.ToHex(), prevouts, new[] { wrongThenRight }));
            Assert.False(FrostSignatureStore.TryGet("onekey", sighashes[0], out _));

            // The same right signature from a second holder is taken.
            Assert.Equal(1, FrostKeptSignatures.TakeValidFromEach("onekey", tx.ToHex(), prevouts, new[] { wrongThenRight, wrongThenRight.Skip(1) }));
            Assert.True(FrostSignatureStore.TryGet("onekey", sighashes[0], out _));
        }

        /// <summary>What a holder runs on a start it has authorized: it keeps only what signs its input, and answers what it holds.</summary>
        [Fact]
        public void AHolder_KeepsOnlyHandedSignaturesThatSignTheirInput_AndAnswersWhatItHolds()
        {
            var (tx, coins) = TwoInputs();
            var sighashes = SighashesOf(tx, coins);
            var prevouts = PrevoutsOf(tx, coins);

            var kept = FrostKeptSignatures.TakeValid("holderskey", tx.ToHex(), prevouts, new[]
            {
                new KeptInputSignature { InputIndex = 0, Signature = RealSignature(sighashes[0]) },
                new KeptInputSignature { InputIndex = 1, Signature = RealSignature(sighashes[0]) }, // input 0's, named as 1
                new KeptInputSignature { InputIndex = 7, Signature = RealSignature(sighashes[1]) }, // no such input
                new KeptInputSignature { InputIndex = 1, Signature = "zz" },
            });

            Assert.Equal(1, kept);
            var held = FrostKeptSignatures.Held("holderskey", tx.ToHex(), prevouts)!;
            Assert.Equal(new[] { 0 }, held.Select(h => h.InputIndex));
            Assert.Null(FrostKeptSignatures.Held("anotherkey", tx.ToHex(), prevouts));
            // Prevouts that are not the transaction's own coins: nothing is checked against them, nothing kept.
            var wrong = PrevoutsOf(tx, coins);
            wrong[1] = new PinnedWithdrawalCoin { TxId = new uint256(RandomUtils.GetBytes(32)).ToString(), Vout = 0, ValueSats = 1, ScriptPubKeyHex = VaultScript.ToHex() };
            Assert.Equal(0, FrostKeptSignatures.TakeValid("thirdkey", tx.ToHex(), wrong, new[] { new KeptInputSignature { InputIndex = 1, Signature = RealSignature(sighashes[1]) } }));
        }

        /// <summary>A start answer naming a signature for every input of a large transaction is read whole.</summary>
        [Fact]
        public void AStartAnswerWithManyKeptSignatures_IsReadWhole()
        {
            var pairs = Enumerable.Range(0, 600).Select(i => new KeptInputSignature { InputIndex = i, Signature = new string('a', 128) }).ToList();
            var answer = JsonConvert.SerializeObject(new { Success = true, NonceGenerated = true, KeptSignatures = pairs });

            var read = VerifiedXCore.Utilities.BoundedJson.Parse(answer, FrostKeptSignatures.StartAnswerShape);

            Assert.Equal(600, ((JArray)read["KeptSignatures"]!).Count);
        }

        /// <summary>Holders that answer a start with the signatures given, and nothing else.</summary>
        private sealed class HandsBack : HttpMessageHandler
        {
            private readonly Func<string, KeptInputSignature[]> _pairs;
            public readonly ConcurrentQueue<string> Paths = new();
            public readonly ConcurrentQueue<string> Starts = new();
            public HandsBack(KeptInputSignature[] pairs) => _pairs = _ => pairs;
            /// <summary>Each holder (by its host) answers the signatures <paramref name="byHost"/> gives it.</summary>
            public HandsBack(Func<string, KeptInputSignature[]> byHost, string? lateHost = null) { _pairs = byHost; _lateHost = lateHost; }
            private readonly string? _lateHost;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.AbsolutePath;
                Paths.Enqueue(path);
                object body = new { Success = false };
                if (path == "/frost/sign/start")
                {
                    Starts.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                    if (request.RequestUri!.Host == _lateHost) await Task.Delay(300, ct); // answers after the others
                    body = new { Success = true, NonceGenerated = true, KeptSignatures = _pairs(request.RequestUri!.Host) };
                }
                else if (path == "/frost/sign/abort") body = new { Success = true };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }
    }
}
