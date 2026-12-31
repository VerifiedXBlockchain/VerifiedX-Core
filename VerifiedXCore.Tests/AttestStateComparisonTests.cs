using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    internal static class AttestStateComparison
    {
        public static string Serialize(string collection, BsonDocument row)
        {
            if (collection != BtcAttestStore.KeyCoins) return JsonSerializer.Serialize(row);

            // The marks of the free coins and of the list of a vault's keys come from a process counter and change on a rebuild.
            var copy = new BsonDocument(row);
            copy.Remove(nameof(BtcAttestStore.KeyCoinRow.FreeMark));
            copy.Remove(nameof(BtcAttestStore.SweptRow.KeysMark));
            return JsonSerializer.Serialize(copy);
        }
    }

    public class AttestStateComparisonTests
    {
        [Fact]
        public void OnlyTheFreeMarkOfAKeyCoinRow_IsLeftOutOfTheComparison()
        {
            var mapper = new BsonMapper { SerializeNullValues = true };
            var row = mapper.ToDocument(new BtcAttestStore.KeyCoinRow { FreeMark = 7 });
            const string mark = nameof(BtcAttestStore.KeyCoinRow.FreeMark);
            var expected = AttestStateComparison.Serialize(BtcAttestStore.KeyCoins, row);
            Assert.True(row.ContainsKey(mark));
            Assert.Equal(JsonSerializer.Serialize(row), AttestStateComparison.Serialize(BtcAttestStore.Coins, row));

            foreach (var field in row.Keys)
            {
                var changed = new BsonDocument(row) { [field] = "changed" };
                var actual = AttestStateComparison.Serialize(BtcAttestStore.KeyCoins, changed);
                if (field == mark) Assert.Equal(expected, actual);
                else Assert.NotEqual(expected, actual);
            }
        }
    }
}
