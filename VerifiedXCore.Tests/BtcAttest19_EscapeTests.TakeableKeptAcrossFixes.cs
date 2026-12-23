using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The coins a withdrawal paying more may take from withdrawals that stopped moving are kept across a plain fix in a pass,
    /// less the coins the fix spends, instead of being read again for the next request, for every vault the pass has read
    /// them for. Three blocks show it changes nothing: one that mixes plain fixes, takeovers, requests nothing can pay and
    /// requests the block's read budget holds back; one of thirty takeovers in a row; and one whose requests on a vault of
    /// stopped coins come in turn with plain fixes on another vault. Every time a kept list is used it is compared with a
    /// fresh read; then the same blocks
    /// are applied again from an empty state with nothing kept across fixes, and every table, the budget spent in each block
    /// and the requests held back come out the same.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Theory]
        [InlineData("mixed", false)]
        [InlineData("thirty takeovers", false)]
        [InlineData("two vaults", false)]
        [InlineData("mixed", true)]
        [InlineData("thirty takeovers", true)]
        [InlineData("two vaults", true)]
        public async Task TheTakeableCoinsKeptAcrossFixes_AreWhatAReadGives_AndTheBlocksEndTheSameWithoutKeepingThem(string scenario, bool inValueOrder)
        {
            var chainOfTakeovers = scenario == "thirty takeovers";
            var mixed = scenario == "mixed";
            var heldBackFrom = inValueOrder ? 1_200 : 12;     // from Globals.CoinsInValueOrderHeight the budget counts more than coins
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.CheckKeptTakeableForTests,
                BtcWithdrawals.KeepTakeableAcrossFixesOffForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 40;      // stopped within the first epoch, so the blocks replay as applied
                Globals.VaultPinBudgetHeight = 0;
                if (inValueOrder) Globals.CoinsInValueOrderHeight = 0;
                BtcWithdrawals.CheckKeptTakeableForTests = true;
                BtcWithdrawals.KeptTakeableMismatchesForTests.Clear();
                BtcWithdrawals.KeptAcrossFixChecksForTests = 0;
                var keptBefore = BtcWithdrawals.TakeableKeptAcrossFixes;

                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                // A large coin held by a withdrawal paying more than any request below: the owner's balance, never theirs to take.
                await Deposit(vault.Script, 5_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));
                // Coins of 30,000 sats, each held by its own withdrawal at 1 sat/vB, all fixed in one block.
                var stoppedCount = chainOfTakeovers ? 30 : 6;
                await MineAndReport(Pay(null, Enumerable.Range(0, stoppedCount).Select(_ => (vault.Script, 30_000L)).ToArray()));
                var stopping = Enumerable.Range(0, stoppedCount).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 1)).ToArray();
                await VerifiedAndApplied(Tip + 1, stopping);
                Assert.All(stopping, r => Assert.Single(Assert.Single(Row(r, vault.Uid).Pins).Inputs));
                // Free coins of 12,000 sats for plain fixes: on the same vault, or on another one.
                var other = mixed || chainOfTakeovers ? vault : await CreateVault(Tip + 1, keyHolders: Signers);
                if (!chainOfTakeovers)
                    await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (other.Script, 12_000L)).ToArray()));
                await AdvanceTo(Row(stopping[0], vault.Uid).Pins[0].PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks - 1);

                // In turn by fee rate. Mixed: a request nothing can pay (more than every coin together), a plain fix (one free
                // coin pays it), a takeover (more than the free coins, two stopped coins pay it), and so on.
                // Two vaults: requests nothing can pay on the first, in turn with plain fixes on the other, then a takeover.
                (VfxTx Tx, string Vault)[] asked;
                if (chainOfTakeovers)
                    asked = Enumerable.Range(0, stoppedCount).Select(_ => (Request(vault.Uid, 0.0001M, feeRate: 4), vault.Uid)).ToArray();
                else
                {
                    var rate = 30;
                    asked = (mixed ? "U P U T P U T P U T U P P" : "U P U P U P U P T U").Split(' ')
                        .Select(kind =>
                        {
                            var on = kind == "P" ? other.Uid : vault.Uid;
                            return (Request(on, kind switch { "U" => 0.004M, "P" => 0.0001M, _ => 0.0005M }, feeRate: rate--), on);
                        }).ToArray();
                }
                var block = asked.Select(a => a.Tx).ToArray();
                var height = Tip + 1;
                // A small read budget for the mixed block's tries (and every block after it), so that some are held back.
                if (mixed) BtcWithdrawals.PinCoinReadBudgetForTests = heldBackFrom;
                var readsBefore = BtcWithdrawals.PinnedSetReads;
                await VerifiedAndApplied(height, block);
                var live = new KeptRun(BtcWithdrawals.PinnedSetReads - readsBefore, BtcWithdrawals.PinBudgetUsedForTests, BtcAttestStore.WithdrawalsHeldByPinBudget().Count);
                await Apply(height + 1);   // the next block's start tries what the budget held back
                live = live with { BudgetNextBlock = BtcWithdrawals.PinBudgetUsedForTests };

                // What the blocks did: takeovers, and for the mixed block plain fixes, requests that wait and requests held back.
                var rows = asked.Select(a => Row(a.Tx, a.Vault)).ToList();
                var takers = rows.Where(r => r.State == VaultWithdrawalState.Pinned
                    && r.Pins.Single().Inputs.Any(i => BtcAttestStore.Coin(i)!.AlsoPinnedTo?.Contains(r.Ref) == true)).ToList();
                Assert.NotEmpty(takers);
                if (chainOfTakeovers)
                {
                    Assert.Equal(stoppedCount, takers.Count);
                    Assert.Equal(1, live.PinnedSetReads);      // read once for thirty takeovers, not once after each of them
                }
                else if (!mixed)
                {
                    // The first vault's stopped coins were read once: kept across the four fixes on the other vault and its own
                    // takeover, instead of read again after each.
                    Assert.Single(takers);
                    Assert.Equal(4, rows.Count(r => r.SmartContractUID == other.Uid && r.State == VaultWithdrawalState.Pinned));
                    Assert.Equal(5, rows.Count(r => r.State == VaultWithdrawalState.Waiting));
                    Assert.Equal(1, live.PinnedSetReads);
                }
                else
                {
                    Assert.Contains(rows, r => r.State == VaultWithdrawalState.Pinned && !takers.Contains(r));
                    Assert.Contains(rows, r => r.State == VaultWithdrawalState.Waiting && r.WaitingReason != BtcWithdrawals.PinBudgetWaitingReason);
                    Assert.True(live.Held > 0, "the block's read budget held nothing back");
                }
                // Kept across fixes, and every kept list used equalled a fresh read.
                Assert.True(BtcWithdrawals.TakeableKeptAcrossFixes > keptBefore);
                Assert.True(BtcWithdrawals.KeptAcrossFixChecksForTests > 0);
                Assert.True(BtcWithdrawals.KeptTakeableMismatchesForTests.Count == 0, string.Join("\n\n", BtcWithdrawals.KeptTakeableMismatchesForTests.Take(2)));

                // The same blocks from an empty state, nothing kept across fixes.
                var tables = KeptAcrossFixesTables();
                var blocks = AppliedBlocks.ToList();
                BlockRollbackUtility.WipeChainDerivedState();
                SeedAccounts();
                foreach (var who in new[] { _holder, _other })
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = who.Address, Balance = 100M, Nonce = 0 });
                StateWriteContext.Clear();
                Globals.LastBlock = new Block { Height = H1 - 2 };
                BtcWithdrawals.KeepTakeableAcrossFixesOffForTests = true;
                var keptBeforeReplay = BtcWithdrawals.TakeableKeptAcrossFixes;
                var replayed = new KeptRun(0, 0, 0);
                foreach (var b in blocks)
                {
                    BtcWithdrawals.PinCoinReadBudgetForTests = mixed && b.Height >= height ? heldBackFrom : null; // as it was applied
                    var reads = BtcWithdrawals.PinnedSetReads;
                    Assert.True(await StateData.UpdateTreis(b), $"block {b.Height} did not apply again");
                    Globals.LastBlock = b;
                    if (b.Height == height)
                        replayed = new KeptRun(BtcWithdrawals.PinnedSetReads - reads, BtcWithdrawals.PinBudgetUsedForTests, BtcAttestStore.WithdrawalsHeldByPinBudget().Count);
                    if (b.Height == height + 1) replayed = replayed with { BudgetNextBlock = BtcWithdrawals.PinBudgetUsedForTests };
                }
                Assert.Equal(keptBeforeReplay, BtcWithdrawals.TakeableKeptAcrossFixes);
                Assert.Equal(live.Budget, replayed.Budget);
                Assert.Equal(live.Held, replayed.Held);
                Assert.Equal(live.BudgetNextBlock, replayed.BudgetNextBlock);
                if (chainOfTakeovers) Assert.Equal(stoppedCount, replayed.PinnedSetReads);   // read again after every takeover
                else if (!mixed) Assert.Equal(6, replayed.PinnedSetReads);                  // after each fix, on either vault
                else Assert.True(replayed.PinnedSetReads > live.PinnedSetReads, $"{replayed.PinnedSetReads} reads without keeping, {live.PinnedSetReads} with");

                var again = KeptAcrossFixesTables();
                Assert.Equal(tables.Keys.OrderBy(k => k), again.Keys.OrderBy(k => k));
                foreach (var (table, before) in tables)
                {
                    var after = again[table];
                    var onlyKept = before.Except(after).Take(3).ToList();
                    var onlyRead = after.Except(before).Take(3).ToList();
                    Assert.True(onlyKept.Count == 0 && onlyRead.Count == 0 && before.Count == after.Count,
                        $"{table}: {before.Count} rows kept across fixes, {after.Count} read again.\nOnly kept:\n  {string.Join("\n  ", onlyKept)}\nOnly read again:\n  {string.Join("\n  ", onlyRead)}");
                }
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.CheckKeptTakeableForTests,
                    BtcWithdrawals.KeepTakeableAcrossFixesOffForTests) = prior;
                BtcWithdrawals.KeptTakeableMismatchesForTests.Clear();
            }
        }

        private sealed record KeptRun(long PinnedSetReads, long Budget, int Held, long BudgetNextBlock = 0);

        private static async Task VerifiedAndApplied(long height, VfxTx[] txs)
        {
            foreach (var tx in txs)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }
            await Apply(height, txs);
        }

        /// <summary>Every row of the attestation tables, the withdrawal and bridge tables, the contracts' state and the accounts.</summary>
        private static Dictionary<string, List<string>> KeptAcrossFixesTables()
        {
            var tables = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            // Left out: a row number the database hands out (it keeps counting after a wipe), and the wall-clock time a node
            // noted when it recorded a consumed burn. Neither is read by any rule.
            void Add(string label, LiteDB.LiteDatabase db, IEnumerable<string> collections, bool numbered = false, params string[] notCompared)
            {
                foreach (var name in collections.OrderBy(n => n, StringComparer.Ordinal))
                    tables[$"{label}/{name}"] = db.GetCollection(name).FindAll().Select(d =>
                    {
                        if (numbered && d["_id"].IsNumber) d.Remove("_id");
                        foreach (var field in notCompared) d.Remove(field);
                        return LiteDB.JsonSerializer.Serialize(d);
                    }).OrderBy(t => t, StringComparer.Ordinal).ToList();
            }
            Add("attestation", DbContext.DB_BtcAttest, BtcAttestStore.AllCollections);
            Add("withdrawals and bridge", DbContext.DB_VBTCWithdrawalRequests, new[]
            {
                DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS, VBTCBridgeLockState.CollectionName, VBTCBridgeBtcExitState.CollectionName, VBTCBridgeRefundState.CollectionName,
            }, numbered: true);
            Add("withdrawals and bridge", DbContext.DB_VBTCWithdrawalRequests, new[] { VBTCBridgeConsumedBurn.CollectionName }, numbered: true, "Timestamp");
            Add("contract state", DbContext.DB_SmartContractStateTrei, DbContext.DB_SmartContractStateTrei.GetCollectionNames(), numbered: true);
            tables["accounts"] = StateData.GetAccountStateTrei().FindAll().Select(a => $"{a.Key} {a.Balance} {a.Nonce}").OrderBy(t => t, StringComparer.Ordinal).ToList();
            return tables;
        }
    }
}
