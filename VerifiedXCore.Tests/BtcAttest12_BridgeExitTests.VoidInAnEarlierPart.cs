using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A voided exit part waits until the spend that voided it is buried before it is fixed again on other coins, so that
    /// a reorganisation cannot bring back its earlier transaction after a second one was made. The wait started at the
    /// events-through height read when the part was voided. A report split in several parts moves that height only with
    /// its last part, so a spend in an earlier part started the wait at the block reported before, up to a whole wait early.
    /// From ExitReopenFromVoidingBlockHeight the wait starts at the voiding spend's own block.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorReopenFromVoidingBlock = Globals.ExitReopenFromVoidingBlockHeight;

        /// <summary>A transaction whose hex fills most of a report part: one output that matters, many that do not.</summary>
        private static BtcTx Bulky(OutPoint[]? spends, NBitcoin.Script script, long sats) =>
            Pay(spends, Enumerable.Range(0, 2_500).Select(_ => (Elsewhere(), 330L)).Prepend((script, sats)).ToArray());

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AVoidingSpendInAnEarlierPartOfASplitReport_StartsTheWaitAtItsOwnBlock(bool fromTheHeight)
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = 5;
            Globals.ExitReopenFromVoidingBlockHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var other = await CreateVault(H1 + 2);
                await Deposit(vault.Script, 1_000_000);
                var otherDeposit = await Deposit(other.Script, 1_000_000);
                await Deposit(other.Script, 1_000_000);                                   // a spare coin it could be fixed on
                var lockId = await Lock(vault.Uid, 0.004M);
                var otherLock = await Lock(other.Uid, 0.004M);
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
                await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);
                var reportedBefore = BtcAttestStore.GetMeta()!.EventsThroughHeight;

                _btc.MineEmpty(10);                                                        // Bitcoin blocks with no vault event
                var at = _btc.Mine(Bulky(new[] { new OutPoint(otherDeposit, 0) }, Elsewhere(), 20_000), Bulky(null, other.Script, 50_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var meta = BtcAttestStore.GetMeta()!;
                var parts = BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(meta.TipHeight + 1, at + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1));
                Assert.Equal(2, parts.Count);

                var first = Signed(parts[0]);                                              // the voiding spend
                Assert.True((await Verify(first, Tip + 1)).Ok);
                await Apply(Tip + 1, first);
                var part = Part(burn, other.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                Assert.Equal(fromTheHeight ? at : reportedBefore, part.ReopenedAtBitcoinHeight);

                var second = Signed(parts[1]);                                             // the rest of the block: events-through moves to it
                Assert.True((await Verify(second, Tip + 1)).Ok);
                await Apply(Tip + 1, second);
                Assert.Equal(at, BtcAttestStore.GetMeta()!.EventsThroughHeight);
                // Counted from the voiding block, the spend is not buried yet and the part waits. Counted from the block
                // reported before, the wait was over already and the part was fixed again on the spare coin.
                Assert.Equal(fromTheHeight ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Pinned, Part(burn, other.Uid).State);
            }
            finally { Globals.ExitReopenFromVoidingBlockHeight = _priorReopenFromVoidingBlock; }
        }
    }
}
