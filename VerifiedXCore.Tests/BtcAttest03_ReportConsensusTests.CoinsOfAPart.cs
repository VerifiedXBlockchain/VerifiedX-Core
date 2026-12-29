using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin transaction can pay a vault in each of its outputs, so a report is cut into parts by the vault coins it writes too, not by
    /// its text alone. Where a part ends is the builder's choice: every node takes parts cut either way.
    /// </summary>
    public partial class BtcAttest03_ReportConsensusTests
    {
        /// <summary>Transactions that pay a vault in 100 outputs each: one more of them than a part takes.</summary>
        private static BtcTx[] MorePaymentsThanAPartTakes(NBitcoin.Script script) =>
            Enumerable.Range(0, BtcAttestRules.PartCoinBudget / 100 + 1).Select(i => PayManyTimes(script, 100, 1_000 + 200 * i)).ToArray();

        private static BtcTx PayManyTimes(NBitcoin.Script script, int outputs, long sats) =>
            Pay(null, Enumerable.Range(0, outputs).Select(o => (script, sats + o)).ToArray());

        /// <summary>The parts of what is left of a Bitcoin block, as the validators build them now.</summary>
        private List<BtcReport> PartsLeft(long at) =>
            Meta.PendingNextPart == 0 ? ForwardParts(at) : BtcBlockScanner.BuildForwardRest(_btc.Block(at), at, Meta.PendingLastPosition, Meta.PendingNextPart, 0);

        /// <summary>The same events cut by text and count alone, as a build before this one cuts them.</summary>
        private static List<BtcReport> CutByTextAlone(List<BtcReport> parts)
        {
            var old = BtcBlockScanner.SplitSlowly(parts.SelectMany(p => p.Events).ToList(), first => new BtcReport
            {
                Scope = parts[0].Scope, BlockHeight = parts[0].BlockHeight, BlockHash = parts[0].BlockHash, Headers = first ? parts[0].Headers.ToList() : new List<string>(),
                CoinbaseBranch = parts[0].CoinbaseBranch, SignerEpoch = parts[0].SignerEpoch, CoinbaseTxHex = parts[0].CoinbaseTxHex,
                CoinbaseState = parts[0].CoinbaseState, CoinbaseTailHex = parts[0].CoinbaseTailHex, CoinbaseBytes = parts[0].CoinbaseBytes,
            });
            for (var i = 0; i < old.Count; i++) (old[i].Part, old[i].Final) = (parts[0].Part + i, i == old.Count - 1);
            return old;
        }

        /// <summary>
        /// All of the block fits in one part's text, and a build before this one reports it so, which every node takes. Now a part ends at the
        /// budget of coins, and one transaction past it by itself is a part of its own. After such a part, the rest is taken cut either way.
        /// </summary>
        [Fact]
        public async Task ABlockWithManyVaultOutputs_IsReportedInPartsThatEachWriteNoMoreThanTheBudget()
        {
            await Start();
            GiveBackLocksOracle.Stop(); // it reads the stores again for every coin; no lock is given back here
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(MorePaymentsThanAPartTakes(vault.Script).Append(PayManyTimes(vault.Script, BtcAttestRules.PartCoinBudget + 100, 10_000)).ToArray());
            _btc.MineEmpty(3);

            var parts = PartsLeft(at);
            Assert.Equal(new[] { 15, 1, 1 }, parts.Select(p => p.Events.Count));
            await Accepted(Signed(Assert.Single(CutByTextAlone(parts))), H1 + 2);
            await Accepted(Signed(parts[0]), H1 + 2);
            await Apply(H1 + 2, Signed(parts[0]));
            Assert.Equal(BtcAttestRules.PartCoinBudget, BtcAttestStore.CoinsOf(vault.Uid).Count);

            var rest = PartsLeft(at);
            Assert.Equal(new[] { 1, 1 }, rest.Select(p => p.Events.Count));
            await Accepted(Signed(Assert.Single(CutByTextAlone(rest))), H1 + 3);
            await Apply(H1 + 3, Signed(rest[0]));
            Assert.Equal(BtcAttestRules.PartCoinBudget + 100, BtcAttestStore.CoinsOf(vault.Uid).Count);
            var last = Assert.Single(PartsLeft(at));
            Assert.True(last.Final);
            await Accepted(Signed(last), H1 + 4);
        }

        /// <summary>A part mined by validators of a build that cuts by text alone: the rest follows it, and each coin of the block is recorded once.</summary>
        [Fact]
        public async Task APartCutByTextAlone_IsFollowedByTheRestOfItsBlock()
        {
            await Start();
            GiveBackLocksOracle.Stop(); // as above
            var vault = await CreateVault(H1 + 1);
            // The last transaction does not fit in the text of the others: 2,500 outputs, one of them the vault's.
            var elsewhere = Elsewhere();
            var large = Pay(null, Enumerable.Range(0, 2_500).Select(o => (o == 0 ? vault.Script : elsewhere, 1_000L)).ToArray());
            var at = _btc.Mine(MorePaymentsThanAPartTakes(vault.Script).Append(large).ToArray());
            _btc.MineEmpty(3);

            var byText = CutByTextAlone(PartsLeft(at));
            Assert.Equal(new[] { 16, 1 }, byText.Select(p => p.Events.Count));
            await Apply(H1 + 2, Signed(byText[0]));
            Assert.Equal(BtcAttestRules.PartCoinBudget + 100, BtcAttestStore.CoinsOf(vault.Uid).Count);

            var last = Signed(Assert.Single(PartsLeft(at)));
            await Accepted(last, H1 + 3);
            await Apply(H1 + 3, last);
            Assert.Equal((at, 0), (Meta.EventsThroughHeight, Meta.PendingNextPart));
            Assert.Equal(BtcAttestRules.PartCoinBudget + 101, BtcAttestStore.CoinsOf(vault.Uid).Count);
            Assert.Equal(_btc.Block(at).Transactions.SelectMany(t => t.Outputs).Where(o => o.ScriptPubKey == vault.Script).Sum(o => o.Value.Satoshi), BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Empty(BtcBlockScanner.VaultsWithUnrecordedEvents(_btc.Block(at), at));
        }

        /// <summary>A backfill is one report: what does not fit in it is still unrecorded afterwards, and the block's next backfill brings it in.</summary>
        [Fact]
        public async Task ABackfillOfManyVaultOutputs_TakesNoMoreThanTheBudgetEither_AndTheNextTakesTheRest()
        {
            await Start();
            GiveBackLocksOracle.Stop(); // as above
            var other = await CreateVault(H1 + 1);
            var address = NewTaprootAddress();
            var at = _btc.Mine(MorePaymentsThanAPartTakes(ScriptOf(address)).Append(Pay(other.Script, 5_000)).ToArray());
            _btc.MineEmpty(3);
            await Apply(H1 + 2, Signed(Forward(at)));
            var vault = await CreateVault(H1 + 3, address);

            var height = H1 + 4;
            foreach (var coins in new[] { BtcAttestRules.PartCoinBudget, BtcAttestRules.PartCoinBudget + 100 })
            {
                Assert.Equal(new[] { vault.Uid }, BtcBlockScanner.VaultsWithUnrecordedEvents(_btc.Block(at), at));
                var backfill = Signed(Assert.Single(BtcBlockScanner.BuildBackfill(_btc.Block(at), at, vault.Uid, 0)));
                await Accepted(backfill, height);
                await Apply(height++, backfill);
                Assert.Equal(coins, BtcAttestStore.CoinsOf(vault.Uid).Count);
            }
            Assert.Empty(BtcBlockScanner.VaultsWithUnrecordedEvents(_btc.Block(at), at));
        }
    }
}
