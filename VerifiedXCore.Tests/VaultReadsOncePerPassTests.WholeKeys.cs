using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The orders a consensus step reads only the start of are whole keys, the same on every node: rows of a large vault held in one block
    /// (more of them than a pass takes) start the same passes, are matched and settled in the same blocks, and leave the same state, whatever
    /// order the store holds them in, also after a snapshot restore. Rows tied on their numbers, written below the height (no tag), are
    /// taken by their refs in ordinal order, whatever order the store's collation gives refs of punctuation and letters.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>Every row of the attestation store, each as text, in one order: what two nodes must hold alike.</summary>
        private static string AttestState() => string.Join("\n", BtcAttestStore.AllCollections
            .SelectMany(c => DbContext.DB_BtcAttest.GetCollection(c).FindAll().Select(d => c + " " + LiteDB.JsonSerializer.Serialize(d)))
            .OrderBy(t => t, StringComparer.Ordinal));

        /// <summary>The store's withdrawal rows written again, the last first: the same rows, held in the other order.</summary>
        private static void WithdrawalRowsInTheOtherOrder()
        {
            var rows = DbContext.DB_BtcAttest.GetCollection(BtcAttestStore.Withdrawals);
            var all = rows.FindAll().ToList();
            rows.DeleteAll();
            foreach (var doc in Enumerable.Reverse(all)) rows.Insert(doc);
        }

        /// <summary>
        /// A pass's payments start at the window's first block: those last written before it (seen before it too) are not walked, and the
        /// payments given are the same.
        /// </summary>
        [Fact]
        public async Task APassesPayments_StartAtTheWindowsFirstBlock_TheSamePaymentsGiven()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            void At(long height, int n)
            {
                StateWriteContext.SetHeight(height);
                try
                {
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|window|{n}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                        Inputs = new List<string> { new string('c', 64) + ":" + n }, InputSats = 10_000, BitcoinHeight = 1, SeenAtVfxHeight = height,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = "0014" + new string('d', 40), Sats = 9_000 } },
                    });
                }
                finally { StateWriteContext.Clear(); }
            }
            for (var n = 0; n < 40; n++) At(5 + n, n);   // before the window
            for (var n = 40; n < 46; n++) At(60 + n, n); // in it
            var walked = BtcAttestStore.EachPaymentChangedAfter(vault.Uid, 0, null, 50).ToList();
            Assert.Equal(6, walked.Count);
            Assert.All(walked, w => Assert.NotNull(w.Row));
        }

        /// <summary>
        /// The payments written since a mark, more than a mark may read: what reading them counts is the same whatever order the store holds
        /// them in (one more than the most), though how far the read went before it stopped is not.
        /// </summary>
        [Fact]
        public async Task TooManyPaymentsSinceAMark_CountTheSame_WhateverOrderTheStoreHoldsThem()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            StateWriteContext.SetHeight(Tip);
            for (var n = 0; n < 12; n++)
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|since|{n}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                    Inputs = new List<string> { new string('c', 64) + ":" + n }, InputSats = 100_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                    Outputs = Enumerable.Range(0, n % 4 == 0 ? 400 : 1).Select(o => new BtcTxOutput { ScriptHex = "0014" + new string('d', 40), Sats = 600 + o }).ToList(),
                });
            StateWriteContext.Clear();
            long Counted()
            {
                KeptPaymentsCache.ForgetAll();
                Assert.Null(KeptPaymentsCache.ChangedSince(vault.Uid, Tip - 1, 0, 20, null, out var units));
                return units;
            }
            var asWritten = Counted();
            var payments = DbContext.DB_BtcAttest.GetCollection(BtcAttestStore.Payments);
            var all = payments.FindAll().ToList();
            payments.DeleteAll();
            foreach (var doc in Enumerable.Reverse(all)) payments.Insert(doc);
            Assert.Equal(asWritten, Counted());
            Assert.Equal(21, asWritten);
        }

        [Fact]
        public async Task TiedHeldRowsOfALargeVault_StartTheSamePasses_WhateverOrderTheStoreHoldsThem_AlsoAfterASnapshotRestore()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PassRowsForTests, BtcWithdrawals.TurnUnitsForTests) = (1, 4, 8); // four payments a part
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 100_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.9M, Signers[0]));
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
                await MineAndReport(Spending(coin, (Elsewhere(), 100_000_000 - 1_000))); // no coins: its rows are settled by kept payments only
                string NewAddress() => new NBitcoin.Key().PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, NBitcoin.Network.Main).ToString();
                var requests = Enumerable.Range(0, 24).Select(i => RequestTo(Signers[0], vault.Uid, 20_000 + 1_000 * i, 5, NewAddress())).ToList();
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Tip + 1, requests.ToArray()); // all held in one block: tied on since when they are held
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var rows = requests.Select(r => Row(r, vault.Uid)).ToList();
                Assert.All(rows, r => Assert.Equal(rows[0].HeldSinceVfxHeight, r.HeldSinceVfxHeight));
                // Kept payments for every third row, and others for no row, written in the last block: parts take several blocks.
                StateWriteContext.SetHeight(Tip);
                for (var n = 0; n < rows.Count + 6; n++)
                {
                    var paid = n < rows.Count && n % 3 == 0 ? rows[n] : null;
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|tied|{n}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                        Inputs = new List<string> { new string('c', 64) + ":" + n }, InputSats = (paid?.AmountSats ?? 9_000) - 100, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = paid?.DestinationScriptHex ?? "0014" + new string('d', 40), Sats = (paid?.AmountSats ?? 9_000) - 1_100 } },
                    });
                }
                StateWriteContext.Clear();

                await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().First(x => x.Height == Tip);
                var from = AppliedBlocks.Count;
                var asWritten = new List<string>();
                var passes = new List<string>();
                for (var b = 0; b < 24; b++)
                {
                    await Apply(Tip + 1);
                    asWritten.Add(AttestState());
                    passes.Add(string.Join(",", rows.Select((r, i) => (Now: BtcAttestStore.Withdrawal(r.Ref)!, At: i)).Where(r => r.Now.MatchMark is { Pass: > 0 }).Select(r => r.At)));
                }
                Assert.True(rows.Count(r => BtcAttestStore.Withdrawal(r.Ref)!.State == VaultWithdrawalState.Settled) > 0, "nothing settled");
                Assert.Contains(passes, p => p.Split(',').Length == 4); // a pass took four of the 24 tied rows

                // The same blocks on a node that restored the snapshot and holds the withdrawal rows in the other order.
                var blocks = AppliedBlocks.Skip(from).ToList();
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                WithdrawalRowsInTheOtherOrder();
                KeptPaymentsCache.ForgetAll();
                Globals.LastBlock = AppliedBlocks[from - 1];
                for (var b = 0; b < blocks.Count; b++)
                {
                    Assert.True(await StateData.UpdateTreis(blocks[b]), $"block {blocks[b].Height} did not apply again");
                    Globals.LastBlock = blocks[b];
                    var now = AttestState();
                    if (now == asWritten[b]) continue;
                    var mine = asWritten[b].Split('\n').Except(now.Split('\n')).Take(2);
                    var other = now.Split('\n').Except(asWritten[b].Split('\n')).Take(2);
                    Assert.True(false, $"block {b + 1} of {blocks.Count} differs (passes as written: {string.Join(" / ", passes)}):\n  {string.Join("\n  ", mine)}\nagainst\n  {string.Join("\n  ", other)}");
                }
            }
            finally { (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PassRowsForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null, null, null); RestoreMatchHeights(prior); }
        }
    }
}
