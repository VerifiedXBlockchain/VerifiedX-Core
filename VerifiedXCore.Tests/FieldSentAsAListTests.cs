using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A field that should be a text was read from parsed JSON as the token's own text. For a list sent in the text's
    /// place that is the list written out indented, hundreds of times as long as what was sent, and only a later check
    /// on that text refused it. Such a field is now written out no further than the field may be long. What is refused
    /// and what is taken stays as it was.
    /// </summary>
    public class FieldSentAsAListTests
    {
        /// <summary>Lists nested as deep as a parser reads them, the innermost holding as many empty lists as fill <paramref name="chars"/>.</summary>
        private static string Nested(int chars, int depth = 56)
        {
            var inner = string.Join(",", Enumerable.Repeat("[]", Math.Max(1, (chars - 2 * depth) / 3)));
            return new string('[', depth) + inner + new string(']', depth);
        }

        private static long Allocated(Action act)
        {
            act(); // what the first call sets up once is not counted
            var before = GC.GetAllocatedBytesForCurrentThread();
            act();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        [Fact]
        public void AValue_AndAListShorterThanTheLimit_ReadAsTheyAlwaysDid()
        {
            foreach (var json in new[] { "\"plain\"", "\"\"", "12", "1.50", "true", "null", "[]", "{}", "[1]", "{\"a\":[1,{\"b\":\"c\"}]}", "\"caf\\u00e9\"" })
            {
                var token = JToken.Parse(json);
                Assert.Equal(token.ToString(), BoundedJson.TextOf(token, 4096));
            }
            Assert.Null(BoundedJson.TextOf(null, 16));
            // A value is never cut: only a list or an object written out is.
            var longText = new string('a', 10_000);
            Assert.Equal(longText, BoundedJson.TextOf(new JValue(longText), 16));
        }

        [Fact]
        public void AListLongerThanTheLimit_IsWrittenOnlyThatFar_AndReadsAsLonger()
        {
            var token = JToken.Parse(Nested(16_000));
            var whole = token.ToString();
            Assert.True(whole.Length > 500_000, $"the whole text is {whole.Length} characters");

            var read = BoundedJson.TextOf(token, 512)!;

            Assert.Equal(513, read.Length);
            Assert.Equal(whole.Substring(0, 513), read);
            Assert.True(Allocated(() => BoundedJson.TextOf(token, 512)) < 64 * 1024);
        }

        private static Transaction Adnr(string nameJson) => new()
        {
            TransactionType = TransactionType.ADNR, FromAddress = "xOwner", ToAddress = "Adnr_Base",
            Data = "{\"Function\":\"AdnrCreate()\",\"Name\":" + nameJson + "}",
        };

        private static Transaction TokenCall(string function, string field, string valueJson) => new()
        {
            TransactionType = TransactionType.FTKN_TX, FromAddress = "xOwner", ToAddress = "Token_Base",
            Data = "{\"Function\":\"" + function + "\",\"ContractUID\":\"uid:1\",\"" + field + "\":" + valueJson + "}",
        };

        /// <summary>The plain-ASCII rule's verdict as it was read before: from each field's whole text.</summary>
        private static bool WasRefused(Transaction tx, params string[] fields)
        {
            var j = JObject.Parse(tx.Data);
            return fields.Select(f => j[f]?.ToString()).Any(s => s != null && !s.All(c => c >= 0x20 && c <= 0x7E));
        }

        public static IEnumerable<object[]> FieldValues() => new[]
        {
            "\"name.vfx\"", "\"n\\u00e4me.vfx\"", "\"\"", "12", "true", "null", "[]", "{}", "[1]", "[[]]", "{\"a\":1}", "[\"plain\"]",
            "new Date(1)", "new " + new string('A', 2_000) + "(1)", "new " + new string('A', 2_000) + "()",
        }.Select(v => new object[] { v });

        [Theory]
        [MemberData(nameof(FieldValues))]
        public void ThePlainAsciiRule_RefusesAndPassesWhatItDid(string valueJson)
        {
            var rule = Globals.PathAuditRulesHeight;
            var adnr = Adnr(valueJson);
            Assert.Equal(WasRefused(adnr, "Name"), LedgerIntegrityRules.IdentifiersArePlainAscii(adnr, rule) != null);
            var vote = TokenCall("TokenVoteTopicCast()", "TopicUID", valueJson);
            Assert.Equal(WasRefused(vote, "TopicUID"), LedgerIntegrityRules.IdentifiersArePlainAscii(vote, rule) != null);
            var transfer = TokenCall("TokenTransfer()", "ToAddress", valueJson);
            Assert.Equal(WasRefused(transfer, "ToAddress"), LedgerIntegrityRules.IdentifiersArePlainAscii(transfer, rule) != null);
        }

        [Fact]
        public void ANameSentAsNestedLists_IsRefusedAsBefore_WithoutBeingWrittenOutWhole()
        {
            var rule = Globals.PathAuditRulesHeight;
            var name = Adnr(Nested(30_000));
            var topic = TokenCall("TokenVoteTopicCast()", "TopicUID", Nested(30_000));
            Assert.True(JObject.Parse(name.Data)["Name"]!.ToString().Length > 1_000_000);

            Assert.NotNull(LedgerIntegrityRules.IdentifiersArePlainAscii(name, rule));
            Assert.NotNull(LedgerIntegrityRules.IdentifiersArePlainAscii(topic, rule));

            // Beyond reading the Data itself, the rule holds no more than a few times the Data's own length.
            foreach (var tx in new[] { name, topic })
            {
                var parse = Allocated(() => JObject.Parse(tx.Data));
                var judged = Allocated(() => LedgerIntegrityRules.IdentifiersArePlainAscii(tx, rule));
                Assert.True(judged - parse < 512 * 1024, $"the rule allocated {judged - parse} bytes beyond the parse");
            }
        }

        [Fact]
        public void ABanSentAsNestedLists_IsRefusedAsTooLong_WithoutBeingWrittenOutWhole()
        {
            var rule = Globals.PathAuditRulesHeight;
            var ban = TokenCall("TokenBanAddress()", "BanAddress", Nested(30_000));

            Assert.Contains("at most", LedgerIntegrityRules.TokenDocumentLimits(ban, rule));

            var parse = Allocated(() => JObject.Parse(ban.Data));
            var judged = Allocated(() => LedgerIntegrityRules.TokenDocumentLimits(ban, rule));
            Assert.True(judged - parse < 512 * 1024, $"the rule allocated {judged - parse} bytes beyond the parse");

            // A ban of an address's length is judged as before.
            Assert.Null(LedgerIntegrityRules.TokenDocumentLimits(TokenCall("TokenBanAddress()", "BanAddress", "\"xSomeAddress\""), rule - 1));
        }

        [Fact]
        public void AShareBatchEntrySentAsNestedLists_IsPassedOver_WithoutBeingWrittenOutWhole()
        {
            var participants = new List<string> { "xDealerA", "xDealerB" };
            // Wide enough that, written out indented, it is many times the longest entry a recipient opens.
            var nested = new JObject { ["xDealerA"] = JToken.Parse(Nested(160_000)) };
            Assert.False(FrostStartup.BatchCarriesShareFor(nested, "id-1", participants));
            var allocated = Allocated(() => FrostStartup.BatchCarriesShareFor(nested, "id-1", participants));
            Assert.True(allocated < 8L * FrostDkgBlame.MaxDealerEntryLength, $"allocated {allocated} bytes");
            Assert.True(nested["xDealerA"]!.ToString().Length > 8 * FrostDkgBlame.MaxDealerEntryLength);

            // A dealer's entry as the leader relays it (a text) is opened as before.
            var asText = new JObject { ["xDealerA"] = "{\"id-1\":\"sealed-share\"}" };
            Assert.True(FrostStartup.BatchCarriesShareFor(asText, "id-1", participants));
            Assert.False(FrostStartup.BatchCarriesShareFor(asText, "id-2", participants));
        }

        /// <summary>
        /// A leader relays each dealer's shares as the text the dealer made. An entry sent as an object, however well it
        /// reads as a dealer's shares and however much shorter than an entry may be, is passed over without being written
        /// out to be read again.
        /// </summary>
        [Fact]
        public void AShareBatchEntrySentAsAnObject_IsPassedOver_WithoutBeingWrittenOut()
        {
            var participants = new List<string> { "xDealerA", "xDealerB" };
            var asObject = new JObject { ["xDealerB"] = new JObject { ["id-1"] = "sealed-share" } };
            Assert.False(FrostStartup.BatchCarriesShareFor(asObject, "id-1", participants));

            // Many short keys: written out indented, just within the longest entry a recipient opens.
            var wide = new JObject();
            for (var i = 0; wide.ToString().Length < FrostDkgBlame.MaxDealerEntryLength - 64; i++) wide[$"k{i}"] = new JArray(new JArray(), new JArray());
            Assert.True(wide.ToString().Length <= FrostDkgBlame.MaxDealerEntryLength);
            var batch = new JObject { ["xDealerA"] = wide, ["xDealerB"] = "{\"id-1\":\"sealed-share\"}" };
            Assert.True(FrostStartup.BatchCarriesShareFor(batch, "id-1", participants)); // the text entry still carries the share
            var allocated = Allocated(() => FrostStartup.BatchCarriesShareFor(batch, "id-1", participants));
            Assert.True(allocated < 64 * 1024, $"allocated {allocated} bytes");
        }

        /// <summary>A signer's answer whose signature is nested lists is no signature, and is not written out whole to find that out.</summary>
        [Fact]
        public async Task ASignersAnswerWithListsForItsSignature_IsNotCounted_WithoutBeingWrittenOutWhole()
        {
            var answer = "{\"success\":true,\"signature\":" + Nested(NodeHttp.MaxPeerReplyBytes - 64) + "}";
            Assert.True(answer.Length <= NodeHttp.MaxPeerReplyBytes);
            var whole = JObject.Parse(answer)["signature"]!.ToString().Length;
            Assert.True(whole > 500_000, $"the whole text is {whole} characters");

            var prior = NodeHttp.PeerHandlerForTests;
            NodeHttp.PeerHandlerForTests = new FixedAnswer(answer);
            try
            {
                var signers = new[] { new UserBridgeMintService.ContractSigner("0x" + new string('1', 40), "203.0.113.7", "xSigner", true, false) };
                async Task<Dictionary<string, string>> Ask()
                {
                    var signatures = new Dictionary<string, string>();
                    await UserBridgeMintService.AskSignersAsync(signers, "{}", new byte[32], typed: true, signatures, _ => false, "lock-1");
                    return signatures;
                }
                Assert.Empty(await Ask());

                var before = GC.GetTotalAllocatedBytes(precise: true);
                Assert.Empty(await Ask());
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                Assert.True(allocated < 3L * whole, $"one answer allocated {allocated} bytes; its signature written out is {whole} characters");
            }
            finally { NodeHttp.PeerHandlerForTests = prior; }
        }

        private sealed class FixedAnswer : HttpMessageHandler
        {
            private readonly string _body;
            public FixedAnswer(string body) => _body = body;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body) });
        }
    }
}
