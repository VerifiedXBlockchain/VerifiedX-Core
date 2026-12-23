using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The key each coin held by a stopped withdrawal is under is looked up once each time the vault's pinned withdrawals
    /// are read, not by every request that may take the coins: requests that wait, all facing the same coins, look up no
    /// more keys than one request, in the block that holds them, at the 30-block retry, on a Bitcoin report that touches the
    /// vault and on a Bitcoin rewind that does. A request that pays enough still takes the same coins, and the ones that
    /// cannot replace their transactions still wait.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Theory]
        [InlineData("the block that holds them")]
        [InlineData("the 30-block retry")]
        [InlineData("a Bitcoin report")]
        [InlineData("a Bitcoin rewind")]
        public async Task RequestsFacingCoinsOfStoppedWithdrawals_LookUpTheCoinsKeysOncePerRead_AndTakeTheSameCoins(string route)
        {
            const int smallCoins = 40, waiting = 30;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            // A large coin held by a withdrawal paying more than any request below: the owner's balance, never theirs to take.
            await Deposit(vault.Script, 1_000_000);
            await Mine(Request(vault.Uid, 0.001M, feeRate: 100));
            // Forty coins of 1,000 sats, twenty held by each of two withdrawals at 1 sat/vB.
            var smalls = Pay(null, Enumerable.Range(0, smallCoins).Select(_ => (vault.Script, 1_000L)).ToArray());
            await MineAndReport(smalls);
            var first = await Mine(Request(vault.Uid, 0.0002M, feeRate: 1));
            var second = await Mine(Request(vault.Uid, 0.0002M, feeRate: 1));
            Assert.Equal(20, Row(first, vault.Uid).Pins.Single().Inputs.Count);
            Assert.Equal(20, Row(second, vault.Uid).Pins.Single().Inputs.Count);
            Assert.Empty(BtcAttestStore.FreeCoinsOf(vault.Uid));
            var smallOutpoints = Enumerable.Range(0, smallCoins).Select(i => Outpoint(smalls, i)).ToList();
            var byRule = smallOutpoints.OrderBy(o => o, System.StringComparer.Ordinal).ToList(); // equal values and age: by outpoint
            Assert.Equal(byRule.Take(20), Row(first, vault.Uid).Pins.Single().Inputs);

            // Both have stopped moving. One block: a request at 3 sat/vB, which can replace the first's transaction, and thirty
            // at 2 sat/vB, which cannot.
            await AdvanceTo(Row(second, vault.Uid).Pins.Single().PinnedAtVfxHeight + Stuck - 1);
            var taker = Request(vault.Uid, 0.0001M, feeRate: 3);
            var cheap = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 2)).ToArray();
            var block = cheap.Prepend(taker).ToArray();
            var height = Tip + 1;
            foreach (var tx in block)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }
            var keysBefore = BtcAttestStore.ScriptRowOfCoinCallsForTests;
            var readsBefore = BtcWithdrawals.PinnedSetReads;
            await Apply(height, block);
            var keyLookups = BtcAttestStore.ScriptRowOfCoinCallsForTests - keysBefore;
            var pinnedSetReads = BtcWithdrawals.PinnedSetReads - readsBefore;

            // The taker is fixed on the ten largest coins it may take, by the coin rule (the first's, in outpoint order).
            var taken = Row(taker, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, taken.State);
            Assert.Equal(byRule.Take(10), taken.Pins.Single().Inputs);
            Assert.All(byRule.Take(10), o => Assert.Equal(new[] { taken.Ref }, BtcAttestStore.Coin(o)!.AlsoPinnedTo));
            // The others wait: the free coins cannot pay them, and their fee cannot replace the first's transaction.
            foreach (var request in cheap)
            {
                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Empty(row.Pins);
            }
            Assert.All(byRule.Skip(10), o => Assert.Null(BtcAttestStore.Coin(o)!.AlsoPinnedTo));

            if (route == "the block that holds them")
            {
                // The vault's pinned withdrawals were read once, for the taker; the thirty after it used that read less the coins
                // it took. The coins' one key was looked up once in that read, not once per coin for each of the 31 requests.
                Assert.Equal(1, pinnedSetReads);
                Assert.Equal(pinnedSetReads, keyLookups);
                await AssertBacked(vault.Uid, _holder);
                return;
            }

            // The thirty waiting requests are tried again, facing the thirty coins the taker left.
            async Task NotARetryBlockNext()
            {
                if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            }
            Func<Task> retried;
            if (route == "the 30-block retry")
            {
                var retryHeight = (Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks;
                await AdvanceTo(retryHeight - 1);
                retried = () => Apply(retryHeight);
            }
            else if (route == "a Bitcoin report")
            {
                await NotARetryBlockNext();
                retried = () => MineAndReport(Pay(vault.Script, 9_000));   // a free coin too small to pay any of them alone
            }
            else
            {
                await NotARetryBlockNext();
                var deposited = await MineAndReport(Pay(vault.Script, 9_000));
                await NotARetryBlockNext();
                retried = () => Reorganise(deposited - 1);                  // the coin goes again
            }
            keysBefore = BtcAttestStore.ScriptRowOfCoinCallsForTests;
            readsBefore = BtcWithdrawals.PinnedSetReads;
            await retried();
            keyLookups = BtcAttestStore.ScriptRowOfCoinCallsForTests - keysBefore;
            pinnedSetReads = BtcWithdrawals.PinnedSetReads - readsBefore;
            Assert.All(cheap, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
            Assert.Equal(byRule.Take(10), Row(taker, vault.Uid).Pins.Single().Inputs);
            Assert.All(byRule.Skip(10), o => Assert.Null(BtcAttestStore.Coin(o)!.AlsoPinnedTo));
            // Read once in the pass, and the coins' key once in that read; on the report, also the deposited coin's key, once,
            // when the vault's free coins are read. Before, every one of the thirty looked up every coin's key again.
            Assert.Equal(1, pinnedSetReads);
            Assert.Equal(pinnedSetReads + (route == "a Bitcoin report" ? 1 : 0), keyLookups);
            await AssertBacked(vault.Uid, _holder);
        }
    }
}
