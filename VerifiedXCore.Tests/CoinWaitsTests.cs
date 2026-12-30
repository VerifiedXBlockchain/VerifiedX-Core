using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How long a vault's coins wait before its owner can spend them (BtcDepositMaturity.Reading): a coin a vault made waits for every coin
    /// its transaction spent, and those for the coins theirs spent. What a vault spent is read once for all of its coins that ask.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CoinWaitsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly long _priorWithin = Globals.VaultMadeWithinInputsHeight;

        public CoinWaitsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"coin_waits_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            Globals.VaultMadeWithinInputsHeight = _priorWithin;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Id(string of) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(of))).ToLowerInvariant();

        private static void Save(IEnumerable<VaultCoinRow> coins)
        {
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(coins);
            BtcAttestStore.NoteWritten();
        }

        private static VaultCoinRow Coin(string txid, int output, string vault, long height, int depth, bool vaultMade = false) => new()
        {
            Outpoint = $"{txid}:{output}", SmartContractUID = vault, FreeOf = vault, Status = VaultCoinStatus.Unspent, ValueSats = 10_000,
            CreatedInHeight = height, CreditedAtVfxHeight = 1, RequiredDepthAtCredit = depth, VaultMade = vaultMade,
        };

        private static void Spend(VaultCoinRow coin, string txid, long height) =>
            (coin.SpentByTxid, coin.SpentInHeight, coin.Status, coin.FreeOf) = (txid, height, VaultCoinStatus.Spent, null);

        /// <summary>The rule as its words have it: a coin's own depth, and for one its vault made no sooner than each coin of the vault that its transaction spent.</summary>
        private static long ByTheRule(VaultCoinRow coin, ILookup<string, VaultCoinRow> spentBy)
        {
            if (coin.CreditedAtVfxHeight == 0) return 0;
            var from = coin.CreatedInHeight + BtcDepositMaturity.RequiredDepth(coin);
            if (coin.VaultMade || coin.CreditedAtVfxHeight >= Globals.VaultMadeWithinInputsHeight)
                foreach (var input in spentBy[coin.Outpoint[..coin.Outpoint.IndexOf(':')]].Where(c => c.SmartContractUID == coin.SmartContractUID && c.SpentInHeight == coin.CreatedInHeight))
                    from = Math.Max(from, ByTheRule(input, spentBy));
            return from;
        }

        /// <summary>
        /// Payments drawn at random: over several vaults at once, of change made earlier or in the same block, beside deposits of every
        /// depth and coins credited before there was a wait. Each coin waits as long as the rule says, whichever is asked first and
        /// whether one reading serves all or each has its own, and a reading reads each vault's coins at most once. Asked only whether it
        /// can be spent at a height, a reading leaves out what no longer holds anything back then, and answers the same.
        /// </summary>
        [Theory]
        [InlineData(long.MaxValue)]
        [InlineData(5)]
        public void EachCoinWaitsAsLongAsTheCoinsItsPaymentSpent_ReadOnceForAll(long depositsWaitToo)
        {
            Globals.VaultMadeWithinInputsHeight = depositsWaitToo;
            var (waitedForInputs, leftOut) = (0, 0);
            for (var seed = 0; seed < 12; seed++)
            {
                var rnd = new Random(seed);
                var vaults = Enumerable.Range(0, 3).Select(i => $"vault{seed}-{i}:1").ToArray();
                var (coins, free) = (new List<VaultCoinRow>(), new List<VaultCoinRow>());
                long height = 4_000;
                for (var n = 0; n < 160; n++)
                {
                    height += rnd.Next(4) == 0 ? rnd.Next(rnd.Next(10) == 0 ? 60 : 6) : 0;
                    var txid = Id($"{seed}-{n}");
                    var spent = free.Where(c => rnd.Next(4) == 0).Take(rnd.Next(5)).ToList();
                    foreach (var coin in spent) { Spend(coin, txid, height); free.Remove(coin); }
                    var from = spent.Select(c => c.SmartContractUID).Distinct().ToList();
                    for (var output = 0; output < 1 + rnd.Next(3); output++)
                    {
                        var made = from.Count > 0 && rnd.Next(5) != 0;
                        var coin = Coin(txid, output, made ? from[rnd.Next(from.Count)] : vaults[rnd.Next(3)], height, made ? BtcAttestRules.Depth : new[] { 6, 6, 12, 36, 144, 0 }[rnd.Next(6)], made);
                        coin.CreditedAtVfxHeight = rnd.Next(12) == 0 ? 0 : 1 + rnd.Next(10);
                        coins.Add(coin);
                        free.Add(coin);
                    }
                }
                Save(coins);
                var spentBy = coins.Where(c => c.SpentByTxid != null).ToLookup(c => c.SpentByTxid!, StringComparer.Ordinal);
                var read = new List<string>();
                var shared = new BtcDepositMaturity.Reading(null, (vault, count) => { read.Add(vault); Assert.Equal(coins.Count(c => c.SpentByTxid != null && c.SmartContractUID == vault), count); });
                var atHeights = new BtcDepositMaturity.Reading(null, (vault, count) => leftOut += count < coins.Count(c => c.SpentByTxid != null && c.SmartContractUID == vault) ? 1 : 0);
                foreach (var coin in coins.OrderBy(_ => rnd.Next()))
                {
                    var expected = ByTheRule(coin, spentBy);
                    if (expected > coin.CreatedInHeight + BtcDepositMaturity.RequiredDepth(coin)) waitedForInputs++;
                    Assert.Equal(expected, shared.SpendableFrom(coin));
                    Assert.Equal(expected, BtcDepositMaturity.SpendableFrom(coin));
                    foreach (var at in new[] { expected - 1, expected, coin.CreatedInHeight + BtcAttestRules.Depth, coin.CreatedInHeight + BtcDepositMaturity.MostRequired })
                    {
                        var meta = new AttestationMetaRow { EventsThroughHeight = at - BtcAttestRules.Depth };
                        Assert.Equal(coin.CreditedAtVfxHeight == 0 || at >= expected, shared.Mature(coin, meta));
                        if (seed < 2) Assert.Equal(coin.CreditedAtVfxHeight == 0 || at >= expected, BtcDepositMaturity.Mature(coin, meta));
                        Assert.Equal(coin.CreditedAtVfxHeight == 0 || at >= expected, atHeights.Mature(coin, meta));
                    }
                }
                Assert.Equal(read.Count, read.Distinct(StringComparer.Ordinal).Count());
            }
            Assert.True(waitedForInputs > 100, $"{waitedForInputs} coins waited for what their payment spent");
            Assert.True(leftOut > 0, "nothing was left out");
        }

        /// <summary>Change spent on many times over within the blocks that count is followed back without a call inside a call for each time.</summary>
        [Fact]
        public void ChangeSpentOnManyTimes_IsFollowedBackToTheDeposit()
        {
            const int times = 6_000;
            var deposit = Coin(Id("deposit"), 0, "vault:1", 4_000, 144);
            var coins = new List<VaultCoinRow> { deposit };
            for (var n = 0; n < times; n++)
            {
                var txid = Id("spend" + n);
                Spend(coins[^1], txid, 4_010 + n / 100);
                coins.Add(Coin(txid, 0, "vault:1", 4_010 + n / 100, BtcAttestRules.Depth, vaultMade: true));
            }
            Save(coins);
            long found = 0;
            var thread = new Thread(() => found = BtcDepositMaturity.SpendableFrom(coins[^1]), 512 * 1024);
            thread.Start();
            thread.Join();
            Assert.Equal(4_000 + 144, found);
        }
    }
}
