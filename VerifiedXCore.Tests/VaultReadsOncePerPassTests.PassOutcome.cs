using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A large vault's pass in many small parts gives what one part of no limit gives: the same rows settled by the same payments, the
    /// same rows marked, the same payments claimed. Random vaults: kept payments at random heights, some paying a row (one each), others
    /// to its address out of its range, others elsewhere; new payments come while the pass runs; one run restarts the node halfway, one
    /// has a part's writes taken back halfway.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        public static IEnumerable<object[]> PassOutcomeSeeds() => Enumerable.Range(1, 12).Select(s => new object[] { s });

        private async Task<string> PassOutcome(int seed, long? units, long? work, int restartAt, int rollbackAt = -1)
        {
            (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
            (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.TurnWorkForTests, BtcWithdrawals.PassRowsForTests) = (1, units, work, 8);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            // Its vBTC with the requester, its coin spent elsewhere: no request can be fixed on coins, so each is matched to the kept payments
            // whenever it is tried, and settled only by one that pays it.
            await MineAndReport(Pay(vault.Script, 100_000_000));
            await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.9M, Signers[0]));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            await MineAndReport(Spending(coin, (Elsewhere(), 100_000_000 - 1_000)));
            while (Tip < 70 || Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
            var rng = new Random(seed);
            string NewAddress() => new NBitcoin.Key().PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, NBitcoin.Network.Main).ToString();
            string Address() => "0014" + string.Concat(Enumerable.Range(0, 20).Select(_ => rng.Next(256).ToString("x2")));
            var count = 0;
            void Kept(long height, params (string Script, long Sats)[] outputs)
            {
                VerifiedXCore.Data.StateWriteContext.SetHeight(height);
                try
                {
                    var n = count++;
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{n}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                        Inputs = new List<string> { new string('a', 64) + ":" + n }, InputSats = outputs.Sum(o => o.Sats) + 1_000, BitcoinHeight = 1 + rng.Next(5), SeenAtVfxHeight = height,
                        Outputs = outputs.Select(o => new BtcTxOutput { ScriptHex = o.Script, Sats = o.Sats }).ToList(),
                    });
                }
                finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
            }
            // Requests held (the block's budget spent), each to an address of its own; the same for every run of a seed.
            var requests = Enumerable.Range(0, 6 + rng.Next(8)).Select(i => RequestTo(Signers[0], vault.Uid, 20_000 + 1_000 * rng.Next(20) + 50 * i, 5, NewAddress())).ToList();
            BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
            await ValidThenApply(Tip + 1, requests.ToArray());
            BtcWithdrawals.PinBudgetStartsUsedForTests = null;
            var rows = requests.Select(r => Row(r, vault.Uid)).ToList();
            // For some a payment that pays it (what it owes less the fee), for others one to its address under its range; others elsewhere.
            foreach (var row in rows)
            {
                var kind = rng.Next(3);
                if (kind == 0) Kept(Tip - 1 - rng.Next(60), (row.DestinationScriptHex!, row.AmountSats - 1_100));
                if (kind == 1) Kept(Tip - 1 - rng.Next(60), (row.DestinationScriptHex!, row.AmountSats / 3), (Address(), 5_000));
                for (var k = rng.Next(4); k > 0; k--) Kept(Tip - 1 - rng.Next(60), (Address(), 2_000 + rng.Next(9_000)));
            }
            var late = rows.Where((r, i) => i % 4 == 3).ToList(); // paid by payments that come while the pass runs
            var passed30th = false;
            for (var block = 0; block < 150; block++)
            {
                if (block == 3) foreach (var row in late) Kept(Tip, (row.DestinationScriptHex!, row.AmountSats - 1_100));
                if (block == rollbackAt)
                {
                    // A part's writes taken back before its block is applied (as a block that fails is): the pass goes on as if it never ran.
                    BtcAttestStore.Db.BeginTrans();
                    BtcWithdrawals.RunLargeVaultTurn(Tip + 1, null);
                    VerifiedXCore.Data.DbContext.Rollback("test", "a part's writes taken back");
                }
                if (block == restartAt)
                {
                    // A node restarted: nothing it kept in memory, its sums of the kept payments built again.
                    KeptPaymentsCache.ForgetAll();
                    BtcAttestStore.RebuildPaymentSizes();
                }
                await Apply(Tip + 1);
                // Done once no row is in the turns and every waiting row was tried again since the last payments came (a 30th block).
                if (block > 3 && BtcAttestStore.FirstInTurns(1).Count == 0) passed30th |= Tip % BtcAttestRules.TakeRetryBlocks == 0;
                if (passed30th && Tip % BtcAttestRules.TakeRetryBlocks == 1) break;
            }
            // Each row's state, the payment that settled it and its mark; each payment's claiming row: by their places, the same in every run.
            var payments = BtcAttestStore.PaymentsOf(vault.Uid).Where(p => p.TxHex == "").OrderBy(p => p.SeenAtVfxHeight).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
            var placeOf = Enumerable.Range(0, count).ToDictionary(n => NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{n}")).ToString(), n => n);
            return string.Join("\n", rows.Select((r, i) => (Row: BtcAttestStore.Withdrawal(r.Ref)!, i)).Select(x =>
                       $"{x.i}|{x.Row.State}|{(x.Row.SettledTxid is { } t && placeOf.TryGetValue(t, out var n) ? n : -1)}|{(x.Row.MatchMark is { } m ? $"{m.Pass > 0}{m.Void}" : "-")}"))
                   + "\n" + string.Join(",", payments.OrderBy(p => placeOf[p.Txid]).Select(p => p.ClaimedByRef == null ? "-" : rows.FindIndex(r => r.Ref == p.ClaimedByRef).ToString()));
        }

        [Theory]
        [MemberData(nameof(PassOutcomeSeeds))]
        public async Task APassInSmallParts_EndsAsOnePartOfNoLimit_AlsoRestartedOrRolledBackHalfway(int seed)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var whole = await PassOutcome(seed, long.MaxValue / 4, long.MaxValue / 4, -1);
                var parts = await PassOutcome(seed, 4, 30, -1);
                var restarted = await PassOutcome(seed, 4, 30, 2);
                var rolledBack = await PassOutcome(seed, 4, 30, -1, rollbackAt: 2);
                Assert.Contains("Settled", whole);
                Assert.Equal(whole, parts);
                Assert.Equal(whole, restarted);
                Assert.Equal(whole, rolledBack);
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.TurnWorkForTests, BtcWithdrawals.PassRowsForTests) = (null, null, null, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
