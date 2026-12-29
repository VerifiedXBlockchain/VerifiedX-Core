using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        public async Task DifferentMarks_ShareTheKeyReads_AndFinishTheSameAcrossARestart(bool smallShare, bool crowdedScript, bool otherVaults)
        {
            var prior = DevnetMatchHeights();
            var large = BtcWithdrawals.LargeVaultUnitsForTests;
            var spent = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var vault = (await VaultOfKeys(1)).Uid;
                var marks = new List<(int Count, string Stamp)>();
                for (var i = 0; i < 8; i++)
                {
                    marks.Add(BtcWithdrawals.KeyRowsOf(vault));
                    await AddKey(vault);
                }
                var all = BtcWithdrawals.KeyRowsOf(vault);
                Assert.Equal(9, all.Count);
                var last = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
                await MineAndReport(Pay(NBitcoin.Script.FromHex(last), 100_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault, 0.5M, Signers[0]));
                // One kept payment for the last script is seen from every prefix. The others miss.
                KeptAtHeight(vault, 1, Tip, last, 4_000);
                KeptAtHeight(vault, 2, Tip, "0014" + new string('d', 40), 5_000);
                if (crowdedScript)
                    for (var n = 3; n <= 5; n++) KeptAtHeight(vault, n, Tip, otherVaults ? OutputKey(n) : last, 4_000 + n);
                // The other vaults' links sort first. Their misses alone exhaust the small part.
                if (otherVaults) LinkedPayments(vault, last, 40, 0);
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var requests = marks.Select((_, i) => RequestTo(Signers[0], vault, 100_000 + i * 1_000, 5, AnyAddress())).ToArray();
                await ValidThenApply(Next(retry: false), requests);
                var height = Tip;
                var refs = requests.Select(r => Row(r, vault).Ref).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                // Feed a pass the actual marks from successive rekeys. Each row has already seen the same payments.
                StateWriteContext.SetHeight(height);
                try
                {
                    for (var i = 0; i < refs.Length; i++)
                    {
                        var row = BtcAttestStore.Withdrawal(refs[i])!;
                        Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                        // In the crowded case only the last reference needs a new script. Its
                        // payment cursor comes first, so it gets the first part's allowance.
                        var ahead = crowdedScript && i < refs.Length - 1;
                        var prefix = ahead ? all : marks[i];
                        row.MatchMark = new MatchMark
                        {
                            Pass = height, Height = height, Since = height, Covered = true, ShortSats = long.MaxValue,
                            KeyRows = prefix.Count, KeyStamp = prefix.Stamp, UptoHeight = ahead ? height : height - 1, UptoId = "z"
                        };
                        row.TurnKey = BtcAttestStore.TurnKeyOf(height, row);
                        BtcAttestStore.SaveWithdrawal(row, null, reasonOnly: true);
                    }
                }
                finally { StateWriteContext.Clear(); }

                if (smallShare) BtcWithdrawals.PinCoinReadBudgetForTests = 25;
                var counts = CountedAttestStore.Install();
                List<string> Run(bool restart)
                {
                    var history = new List<string>();
                    var previous = refs.Select(r => BtcAttestStore.Withdrawal(r)!.MatchMark!).ToArray();
                    for (var part = 1; part <= 32; part++)
                    {
                        if (restart && (part == 2 || crowdedScript && part == 3))
                        {
                            BtcWithdrawals.ForgetNodeMemoryForTests();
                            counts = CountedAttestStore.Install();
                            BtcAttestStore.RebuildPaymentSizes();
                        }
                        counts.Reset();
                        StateWriteContext.SetHeight(height + part);
                        try { BtcWithdrawals.RunLargeVaultTurn(height + part, null); }
                        finally { StateWriteContext.Clear(); }
                        Assert.Equal((long)all.Count, counts.Documents(BtcAttestStore.Scripts));
                        Assert.InRange(counts.KeyPaymentQueries, 0L, (long)marks.Count);
                        Assert.Equal(counts.KeyPaymentQueries, (long)counts.DistinctScripts);
                        var rows = refs.Select(r => BtcAttestStore.Withdrawal(r)!).ToList();
                        for (var i = 0; i < rows.Count; i++)
                        {
                            var old = previous[i];
                            var now = rows[i].MatchMark!;
                            Assert.True(now.KeyRows >= old.KeyRows);
                            Assert.True(now.UptoHeight > old.UptoHeight || now.UptoHeight == old.UptoHeight
                                && string.CompareOrdinal(now.UptoId, old.UptoId) >= 0);
                            previous[i] = now;
                        }
                        if (part == 1 && crowdedScript)
                        {
                            Assert.Equal(1L, counts.KeyPaymentQueries);
                            if (otherVaults) Assert.Equal(40L + 1, counts.Documents(KeyLinks));
                            Assert.Equal(all.Count, rows.Last().MatchMark!.KeyRows);
                            Assert.Equal(height - 1, rows.Last().MatchMark!.UptoHeight);
                            Assert.Equal(0L, Newtonsoft.Json.Linq.JObject.FromObject(rows.Last().MatchMark!)["RecheckHeight"]?.ToObject<long>());
                            Assert.All(rows, row => Assert.True(row.MatchMark!.Pass > 0));
                        }
                        if (part == 2 && crowdedScript)
                        {
                            // Resume the same key set through the ordered payment index, without repeating the links.
                            Assert.Equal(0L, counts.KeyPaymentQueries);
                            Assert.Equal(all, (rows.Last().MatchMark!.KeyRows, rows.Last().MatchMark!.KeyStamp));
                            var resumed = Newtonsoft.Json.Linq.JObject.FromObject(rows.Last().MatchMark!);
                            Assert.True(resumed["RecheckHeight"]?.ToObject<long?>() > 0);
                            Assert.False(string.IsNullOrEmpty(resumed["RecheckId"]?.ToObject<string>()));
                        }
                        if (part == 1 && !smallShare)
                        {
                            Assert.Equal((long)marks.Count, counts.KeyPaymentQueries);
                            // Each mark pays for the last script's payment, even on a shared lookup.
                            var units = 1 + all.Count / BtcWithdrawals.KeyRowsPerUnit + marks.Count + 2 * marks.Count;
                            Assert.True(BtcWithdrawals.PartCountedForTests >= units / BtcWithdrawals.PartUnitsPerCharge);
                        }
                        if (smallShare)
                        {
                            Assert.InRange(BtcWithdrawals.PartCountedForTests, 0L, 5L);
                            Assert.All(rows, r => Assert.True(r.MatchMark!.UptoHeight >= height - 1));
                        }
                        history.Add(Newtonsoft.Json.JsonConvert.SerializeObject(rows.Select(r =>
                            new { r.Ref, r.State, r.TurnKey, r.MatchMark, r.SettledTxid, r.ShortfallShareSats })));
                        if (rows.Any(r => r.MatchMark!.Pass > 0)) continue;
                        Assert.All(rows, r =>
                        {
                            Assert.Null(r.TurnKey);
                            Assert.False(r.MatchMark!.Void);
                            Assert.Null(Newtonsoft.Json.Linq.JObject.FromObject(r.MatchMark)["RecheckHeight"]?.ToObject<long?>());
                            Assert.Equal(all, (r.MatchMark.KeyRows, r.MatchMark.KeyStamp));
                        });
                        Assert.Empty(BtcAttestStore.FirstInTurns(1));
                        return history;
                    }
                    throw new InvalidOperationException("A pass did not finish.");
                }

                Assert.True(BtcAttestStore.Db.BeginTrans());
                List<string> warm;
                try { warm = Run(false); }
                finally { DbContext.Rollback("test", "replay the same pass with a restart"); }
                Assert.Equal(refs.Length, BtcAttestStore.PassRowsOf(vault).Count);
                Assert.Equal(smallShare, warm.Count > 1);
                Assert.Equal(warm, Run(true));
            }
            finally
            {
                BtcWithdrawals.LargeVaultUnitsForTests = large;
                BtcWithdrawals.PinBudgetStartsUsedForTests = spent;
                RestoreMatchHeights(prior);
            }
        }
    }
}
