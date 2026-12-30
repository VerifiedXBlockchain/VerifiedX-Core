using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a node keeps in memory of the large vaults' matching is never an answer the store would not give now: the same blocks give the
    /// same rows on the thread that applied the block before and on a new one (as after a restart), and an answer read in a block that was
    /// then taken back is not given again.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>A thread of its own that runs each piece of work given to it.</summary>
        private sealed class OwnThread : IDisposable
        {
            private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new();
            public OwnThread() { new System.Threading.Thread(() => { foreach (var w in _work.GetConsumingEnumerable()) w(); }) { IsBackground = true }.Start(); }
            public void Run(Func<Task> work)
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _work.Add(() => { try { work().GetAwaiter().GetResult(); done.SetResult(true); } catch (Exception ex) { done.SetException(ex); } });
                done.Task.GetAwaiter().GetResult();
            }
            public void Dispose() => _work.CompleteAdding();
        }

        private static string AnyAddress() => new NBitcoin.Key().PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, NBitcoin.Network.Main).ToString();

        private static void KeptAtHeight(string vault, int n, long height, string script, long sats)
        {
            StateWriteContext.SetHeight(height);
            try
            {
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault}|memory|{n}")).ToString(), SmartContractUID = vault, TxHex = "",
                    Inputs = new List<string> { new string('a', 64) + ":" + n }, InputSats = sats + 1_000, BitcoinHeight = 1, SeenAtVfxHeight = height,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = script, Sats = sats } },
                });
            }
            finally { StateWriteContext.Clear(); }
        }

        /// <summary>
        /// A held row leads its vault into the turns and its pass runs; a second is held; a report pays the first in the block before a 30th.
        /// Then 40 blocks, on the same thread or each on a new one, and after each whether a cancel of the second would be valid.
        /// </summary>
        private List<string> TurnsOnThreads(bool newThreadEachBlock)
        {
            var log = new List<string>();
            using var first = new OwnThread();
            string uid = "";
            VfxTx r1 = null!, r2 = null!;
            first.Run(async () =>
            {
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                uid = vault.Uid;
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (vault.Script, 25_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.5M, Signers[0]));
                for (var n = 0; n < 12; n++) KeptAtHeight(vault.Uid, n, Tip, "0014" + new string('b', 40), 5_000 + n);
                while (Tip % 30 != 24) await Apply(Tip + 1);
                var to = AnyAddress();
                r1 = RequestTo(Signers[0], uid, 10_000_000, 5, to);
                r2 = RequestTo(Signers[0], uid, 5_000_000, 5, AnyAddress());
                await ValidThenApply(Tip + 1, r1);           // 25: held, leads its vault into the turns
                await Apply(Tip + 1); await Apply(Tip + 1);  // 26, 27: its pass runs, one payment a part
                await ValidThenApply(Tip + 1, r2);           // 28: held, not in the pass
                var coin = BtcAttestStore.FreeCoinsOf(uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).First();
                await MineAndReport(Spending(coin, (ScriptOf(to), 10_000_000 - 1_000), (vault.Script, coin.ValueSats - 10_000_000))); // 29: a report pays the first
            });
            var thread = first;
            for (var b = 0; b < 40; b++)
            {
                using var fresh = newThreadEachBlock ? new OwnThread() : null;
                (fresh ?? thread).Run(async () =>
                {
                    await Apply(Tip + 1);
                    var row = Row(r2, uid);
                    var (ok, why) = await Verify(Cancel(Signers[0], uid, r2.Hash), Tip + 1);
                    log.Add($"+{b}: {row.State} turn {row.TurnKey != null} pass {row.MatchMark?.Pass > 0} pins {row.Pins.Count} cancel {(ok ? "valid" : "refused: " + why)}");
                });
            }
            return log;
        }

        [Fact]
        public async Task TheSameBlocks_GiveTheSameRows_OnTheThreadOfTheBlockBefore_AndOnANewThreadEachBlock()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = (1, 1);
                var same = TurnsOnThreads(false);
                var fresh = TurnsOnThreads(true);
                var at = Enumerable.Range(0, same.Count).FirstOrDefault(i => same[i] != fresh[i], -1);
                Assert.True(at < 0, $"first difference at block +{at}\none thread:\n{string.Join("\n", same.Take(at + 3))}\na new thread each block:\n{string.Join("\n", fresh.Take(at + 3))}");
            }
            finally { (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = (null, null); RestoreMatchHeights(prior); }
        }

        /// <summary>
        /// Whether a vault is large, asked in a block whose writes are then taken back (DbContext.Rollback), and asked again at that height:
        /// the answer is the store's after the rollback, not the one kept from before it.
        /// </summary>
        [Fact]
        public async Task WhetherAVaultIsLarge_AskedInABlockThatIsTakenBack_IsAskedOfTheStoreAgain()
        {
            var prior = DevnetMatchHeights();
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 3;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var height = Tip + 1;
                Assert.False(BtcWithdrawals.IsLargeVault(vault.Uid, height, null));
                BtcAttestStore.Db.BeginTrans();
                for (var n = 0; n < 5; n++) KeptAtHeight(vault.Uid, n, Tip, "0014" + new string('e', 40), 5_000 + n);
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, height, null));
                DbContext.Rollback("test", "a block's writes taken back");
                Assert.False(BtcWithdrawals.IsLargeVault(vault.Uid, height, null));
            }
            finally { BtcWithdrawals.LargeVaultUnitsForTests = null; RestoreMatchHeights(prior); }
        }
    }
}
