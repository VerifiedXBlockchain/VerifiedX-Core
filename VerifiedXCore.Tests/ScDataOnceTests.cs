using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Block validation compares each contract Transfer() or Burn() with its sender's other transactions. Each
    /// transaction's Data is parsed once for the block, and what is kept is what a fresh parse gives.
    /// </summary>
    public class ScDataOnceTests
    {
        private static Transaction Tx(string? data) => new() { Data = data, FromAddress = "xSender", TransactionType = TransactionType.NFT_TX };

        public static IEnumerable<object?[]> Shapes() => new[]
        {
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":\"Burn()\",\"ContractUID\":\"abc:1\",\"Extra\":[1,2,3]}]",
            "[{\"Function\":\"Transfer()\"}]",
            "[{\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":7,\"ContractUID\":8}]",
            "[{\"Function\":{\"a\":1},\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":{\"a\":1}}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\",\"ContractUID\":\"abc:2\"}]",
            "[null]",
            "[[1]]",
            "[" + new string('[', 70) + new string(']', 70) + "]",
            "[\"text\"]",
            "[7]",
            "[]",
            "{\"Function\":\"TokenTransfer()\",\"ContractUID\":\"abc:1\",\"TokenTicker\":\"T\",\"Amount\":5.5}",
            "{\"Function\":\"TransferCoinMulti()\",\"ContractUID\":\"abc:1\"}",
            "{\"Function\":\"TokenBurn()\"}",
            "{\"Function\":[1],\"ContractUID\":\"abc:1\"}",
            "{}",
            "\"text\"",
            "7",
            "not json",
            "",
            null,
        }.Select(d => new object?[] { d });

        [Theory]
        [MemberData(nameof(Shapes))]
        public void KeptReading_IsTheFreshReading(string? data)
        {
            var tx = Tx(data);
            var once = new TransactionUtility.ScDataOnce();
            var fresh = TransactionUtility.GetSCTXFunctionAndUID(tx);

            for (var i = 0; i < 3; i++)
            {
                var kept = once.Info(tx);
                Assert.Equal((fresh.Item1, fresh.Item2, fresh.Item3, fresh.Item4), (kept.Item1, kept.Item2, kept.Item3, kept.Item4));
                Assert.Equal(fresh.Item5?.ToString(Formatting.None), kept.Item5?.ToString(Formatting.None));
                // The array a sibling's check read again is the one the reading already holds.
                if (kept.Item2)
                    Assert.Equal(JsonConvert.DeserializeObject<JArray>(tx.Data)!.ToString(Formatting.None), kept.Item5!.ToString(Formatting.None));
            }
            Assert.Equal(1, once.Reads);
        }

        [Theory]
        [MemberData(nameof(Shapes))]
        public void KeptObject_IsTheFreshParse_AndAnUnreadableDataThrowsEachTime(string? data)
        {
            var tx = Tx(data);
            var once = new TransactionUtility.ScDataOnce();
            var fresh = Record.Exception(() => JObject.Parse(tx.Data));

            for (var i = 0; i < 2; i++)
            {
                var kept = Record.Exception(() => once.Object(tx));
                Assert.Equal(fresh?.GetType(), kept?.GetType());
                if (fresh == null)
                    Assert.Equal(JObject.Parse(tx.Data).ToString(Formatting.None), once.Object(tx).ToString(Formatting.None));
            }
        }

        [Fact]
        public void OneSendersManyCalls_AreEachReadOnce_HoweverManyPairsCompareThem()
        {
            var txs = Enumerable.Range(0, 300).Select(i => Tx($"[{{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:{i}\"}}]")).ToList();
            var once = new TransactionUtility.ScDataOnce();

            var sameContract = 0;
            foreach (var tx in txs)
                foreach (var other in txs.Where(o => !ReferenceEquals(o, tx)))
                {
                    var info = once.Info(other);
                    if (info.Item2 && (string?)info.Item5![0]["ContractUID"] == (string?)once.Info(tx).Item5![0]["ContractUID"])
                        sameContract++;
                }

            Assert.Equal(0, sameContract);
            Assert.Equal(txs.Count, once.Reads); // 300 parses for 89,700 pairs
        }

        [Fact]
        public void TwoTransactionsWithTheSameData_AreKeptApart()
        {
            var a = Tx("[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\"}]");
            var b = Tx(a.Data);
            var once = new TransactionUtility.ScDataOnce();

            Assert.NotSame(once.Info(a).Item5, once.Info(b).Item5);
            Assert.Equal(2, once.Reads);
        }
    }
}
