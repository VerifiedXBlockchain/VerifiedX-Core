using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault re-keyed twice with withdrawals fixed under each of its keys (fixed before each re-key, so two are under replaced keys),
    /// all stopped moving: the plan of sweeps of its replaced keys reads its fixed withdrawals once for every key whose coins a sweep may
    /// take, not once per key.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASweepPlanOfKeysWithStoppedWithdrawalsUnderEach_ReadsThePinnedWithdrawalsOnce(bool coinsInValueOrder)
        {
            const int coinsEach = 10;
            var (priorStuck, priorValue) = (BtcAttestRules.StuckPinBlocksOverride, Globals.CoinsInValueOrderHeight);
            BtcAttestRules.StuckPinBlocksOverride = 40;
            Globals.CoinsInValueOrderHeight = coinsInValueOrder ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 2_000);
                var stopped = new List<VfxTx>();
                IEnumerable<V> reporters = Signers.Take(3);
                // A report signed by validators of its epoch (a holder that left signs none).
                async Task ReportBy(long bitcoinHeight)
                {
                    _btc.MineEmpty(BtcAttestRules.Depth);
                    var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
                    var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1)));
                    var tx = Signed(report, reporters);
                    var (ok, why) = await Verify(tx, Tip + 1);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, tx);
                }
                async Task StoppedUnderTheCurrentKey()
                {
                    var script = Script.FromHex(BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex);
                    await ReportBy(_btc.Mine(Pay(null, Enumerable.Range(0, coinsEach).Select(_ => (script, 1_200L)).ToArray())));
                    var request = await Mine(Request(vault.Uid, coinsEach * 1_200 / 100_000_000M, feeRate: 1));
                    var pin = Assert.Single(Row(request, vault.Uid).Pins);
                    Assert.All(pin.Inputs, o => Assert.Equal(script.ToHex(), BtcAttestStore.Coin(o)!.ScriptHex));
                    stopped.Add(request);
                }
                await StoppedUnderTheCurrentKey();
                // Holders leave; the key is due and replaced, the withdrawal fixed under it still pinned.
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, stillHere[0].Address).Proof));
                await StoppedUnderTheCurrentKey();
                // A third validator comes, the key's third holder leaves: due again (a ceremony takes at least three).
                var newcomer = NewKey();
                VerifiedXCore.Data.StateData.GetAccountStateTrei().Insert(new VerifiedXCore.Models.AccountStateTrei { Key = newcomer.Address, Balance = 5_000M, Nonce = 0 });
                stillHere = Signers.Take(2).Append(newcomer).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(2).Take(1));
                reporters = stillHere;
                await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, stillHere[0].Address).Proof));
                await StoppedUnderTheCurrentKey();
                var keys = BtcAttestStore.ScriptRowsForVault(vault.Uid);
                Assert.Equal(3, keys.Count);
                Assert.Equal(2, stopped.Take(2).Select(r => BtcAttestStore.Coin(Row(r, vault.Uid).Pins.Single().Inputs[0])!.ScriptHex).Distinct().Count(k => keys.Take(2).Any(o => o.ScriptHex == k)));

                await AdvanceTo(Tip + BtcAttestRules.StuckPinBlocks + 1);
                if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                // A coin worth moving on each replaced key: the report's plan may sweep each key, with the stopped withdrawal on it.
                var counts = CountedAttestStore.Install();
                var reads = BtcWithdrawals.PinnedSetReads;
                await ReportBy(_btc.Mine(Pay(null, keys.Take(2).Select(k => (Script.FromHex(k.ScriptHex), 50_000L)).ToArray())));
                var pinnedSetReads = BtcWithdrawals.PinnedSetReads - reads;
                var withdrawalRows = counts.Documents(BtcAttestStore.Withdrawals);
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sweep-reads.log"), $"value order {coinsInValueOrder}: {pinnedSetReads} pinned set reads, {withdrawalRows} withdrawal rows, sweeps {BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count(w => w.IsSweep)}\n");
                if (coinsInValueOrder)
                {
                    // Read once for the plan: with every key reading them again, 2 reads of the pinned set and 20 withdrawal rows.
                    Assert.True(pinnedSetReads <= 1, $"{pinnedSetReads} reads of the pinned set");
                    Assert.True(withdrawalRows < 2 * stopped.Count * (keys.Count - 1) + 1, $"{withdrawalRows} withdrawal rows read by the report");
                }
                else Assert.True(pinnedSetReads <= keys.Count - 1, $"{pinnedSetReads} reads of the pinned set"); // below the height each key's own, as before
            }
            finally { (BtcAttestRules.StuckPinBlocksOverride, Globals.CoinsInValueOrderHeight) = (priorStuck, priorValue); }
        }
    }
}
