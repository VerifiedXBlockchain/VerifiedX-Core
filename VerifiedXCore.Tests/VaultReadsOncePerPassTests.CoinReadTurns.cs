using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Vaults that spent many coins lately, all of them asked in every block: what a block reads to tell how long their coins wait has an allowance of
    /// its own, each has its turn at a later block's start, and nobody else waits for them. Through blocks as a peer sends them, judged and applied.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private const int TurnsBudget = 1_500, TurnsAllowance = TurnsBudget / 2; // a vault that spent more than 3 coins waits for its turn

        /// <summary>A vault whose free coins, <paramref name="made"/> of 20,000 sats, were all made by a payment of <paramref name="spent"/> coins.</summary>
        private async Task<string> VaultThatSpent(int spent, int made)
        {
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            BtcAttest19_EscapeTests.SeedChange(vault.Uid, 1, spent, made);
            return vault.Uid;
        }

        private static async Task PeerBlock(IEnumerable<VfxTx> requests)
        {
            var (taken, why) = await InPeerBlock(NewKey(), requests.ToArray());
            Assert.True(taken, why);
        }

        private static async Task BeforeARetry(int blocks)
        {
            if (StateSnapshotService.RebuildCopy is { } copy) await copy.WaitAsync(TimeSpan.FromMinutes(2));
            while ((Tip + blocks) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
        }

        private static List<VaultWithdrawalRow> WaitingForTheirTurn() =>
            BtcAttestStore.WithdrawalsHeldByPinBudget().Where(w => w.WaitsForCoinReads == true)
                .OrderBy(w => BtcWithdrawals.HeldSince(w)).ThenBy(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Two vaults, or sixteen, that spent many coins ask in every block for more than their free coins pay, at the highest rates. The requests on another
        /// vault, which spent a few coins, are fixed in their block or the next ones, and the retry of all waiting rows comes to its end.
        /// </summary>
        [Theory]
        [InlineData(2, 1_600)]
        [InlineData(16, 1_600)]
        [InlineData(16, 60)]
        public async Task RequestsBesideVaultsThatSpentManyCoins_AreFixedWithinAFewBlocks_AndTheRetryComesToItsEnd(int large, int spent)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v < large; v++) vaults.Add(await VaultThatSpent(spent, 1));
                var other = await VaultThatSpent(3, 60);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                await BeforeARetry(2);
                Task Block(params VfxTx[] with) => PeerBlock(vaults.Select((v, i) => Request(v, 40_000, 60 - i)).Concat(with));
                for (var i = 0; i < 5; i++) await Block();

                var own = Enumerable.Range(0, 10).Select(_ => Request(other, 10_000, 5)).ToArray();
                await Block(own);
                var ended = false;
                for (var i = 0; i < 20; i++)
                {
                    if (i == 6) Assert.All(own, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, other).State));
                    ended |= BtcAttestStore.GetMeta()!.RetryPassAfter == null;
                    await Block();
                    Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 0, TurnsAllowance + spent + 1);
                }
                Assert.True(ended, "the retry of all waiting rows is still under way");
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// A request waits for its vault's only coin to be old enough. A vault that spent many coins asks in every block: the next retry of all waiting
        /// rows tries the first again all the same, once Bitcoin has moved on.
        /// </summary>
        [Fact]
        public async Task ARequestWhoseCoinWasTooYoung_IsTriedAgainByTheNextRetry_BesideAVaultThatSpentManyCoins()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var large = await VaultThatSpent(1_600, 1);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(other.Uid, other.Script);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                await BeforeARetry(2);
                Task Block(params VfxTx[] with) => PeerBlock(with.Prepend(Request(large, 40_000, 60)));
                for (var i = 0; i < 5; i++) await Block();
                var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
                BtcAttest19_EscapeTests.SeedCoins(other.Uid, BtcAttestStore.ScriptRowForVault(other.Uid)!.ScriptHex, 1, _ => 20_000,
                    (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, BtcAttestRules.Depth));
                var own = Request(other.Uid, 10_000, 5);
                await Block(own);
                Assert.Equal((VaultWithdrawalState.Waiting, false), (Row(own, other.Uid).State, BtcWithdrawals.HeldSince(Row(own, other.Uid)) != null));
                await MineAndReport(Pay(BtcAttestStore.ScriptRowForVault(large) is { } script ? NBitcoin.Script.FromHex(script.ScriptHex) : null!, 1_000));

                for (var i = 0; i < BtcAttestRules.TakeRetryBlocks + 5 && Row(own, other.Uid).State == VaultWithdrawalState.Waiting; i++) await Block();

                Assert.Equal(VaultWithdrawalState.Pinned, Row(own, other.Uid).State);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// Sixteen vaults, each of which takes a block's allowance alone, ask in one block, and in every block after it. A vault that spent as many and
        /// asks once after them has its turn when those before it have had theirs; no request made later is read before it but in the blocks that draw
        /// the order. A block reads one of them at most. An owner who cancels and asks again waits from then.
        /// </summary>
        [Fact]
        public async Task VaultsThatSpentManyCoins_HaveTheirTurns_TheLongestHeldFirst_WhateverIsAskedAfterThem()
        {
            const int large = 16, spent = 800;
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v <= large; v++) vaults.Add(await VaultThatSpent(spent, 40));
                var busy = vaults[^1];
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                await BeforeARetry(28);
                VfxTx[] OfTheOthers() => vaults.Take(large).Select(v => Request(v, 10_000, 60)).ToArray();
                async Task Block(params VfxTx[] requests)
                {
                    var (waiting, height) = (WaitingForTheirTurn(), Tip + 1);
                    await PeerBlock(requests);
                    Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, waiting.Count > 0 && height % BtcAttestRules.TakeRetryBlocks != 0 ? 1 + spent : 0, 1 + spent);
                    if (waiting.Count > 0 && height % BtcAttestRules.TakeRetryBlocks != 0 && height % 4 != 3)
                        Assert.NotEqual(BtcWithdrawals.PinBudgetWaitingReason, BtcAttestStore.Withdrawal(waiting[0].Ref)!.WaitingReason);
                }
                var first = OfTheOthers();
                await Block(first);
                var asked = Request(busy, 10_000, 5);
                await Block(asked);
                var since = Tip;
                Assert.Equal((true, since), (Row(asked, busy).WaitsForCoinReads, BtcWithdrawals.HeldSince(Row(asked, busy))));

                if ((Tip + 1) % 4 == 3) await Block();                                                          // the order is drawn in that one
                var last = WaitingForTheirTurn().Last(w => w.SmartContractUID != busy);
                var again = (Tx: first.Single(r => r.Hash == last.RequestHash), Vault: last.SmartContractUID);
                var newer = Request(again.Vault, 10_000, 61);
                await Block(Cancel(Minter, again.Vault, again.Tx.Hash), newer);
                Assert.True(BtcWithdrawals.HeldSince(Row(newer, again.Vault)) > since);

                while (Row(asked, busy).State == VaultWithdrawalState.Waiting && Tip - since < 40) await Block(OfTheOthers());

                Assert.Equal(VaultWithdrawalState.Pinned, Row(asked, busy).State);
                Assert.InRange(Tip - since, 1, large * 4 / 3 + 3);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// More vaults than a request's window has blocks, each with one coin spent more than it takes to wait for a turn, all held already: at the
        /// real budget they have their turns within a few blocks, and so has the one that asked last. A turn is counted by the coins, not by the vaults.
        /// </summary>
        [Fact]
        public async Task MoreVaultsThanAWindowHasBlocks_HaveTheirTurnsWithinAFewBlocks()
        {
            const int many = 400, spent = BtcWithdrawals.FewCoins + 1;
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var like = await CreateVault(Tip + 1, keyHolders: Signers);
            await BeforeARetry(20);
            var rows = new List<VaultWithdrawalRow>();
            for (var v = 0; v < many; v++)
            {
                var uid = $"{like.Uid[..32]}:{v}";
                var script = BtcAttestStore.ScriptRowForVault(like.Uid)!;
                (script.SmartContractUID, script.ScriptHex) = (uid, new NBitcoin.Key().PubKey.GetScriptPubKey(NBitcoin.ScriptPubKeyType.TaprootBIP86).ToHex());
                BtcAttestStore.SaveScript(script);
                BtcAttest19_EscapeTests.SeedChange(uid, 1, spent, 1);
                rows.Add(new VaultWithdrawalRow
                {
                    Ref = $"{uid}|held{v}", RequestHash = $"held{v}", SmartContractUID = uid, Requester = like.Uid, AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = Tip,
                    DestinationScriptHex = Elsewhere().ToHex(), State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason,
                    HeldSinceVfxHeight = v == many - 1 ? Tip : Tip - 1, WaitsForCoinReads = true,
                });
            }
            BtcAttestStore.SaveWithdrawals(rows, null);
            var since = Tip;
            while (WaitingForTheirTurn().Count > 0 && Tip - since < 15)
            {
                await Apply(Tip + 1);
                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 1 + spent, BtcWithdrawals.CoinReadsAllowance + spent + 1);
            }
            Assert.Empty(WaitingForTheirTurn());
            Assert.InRange(Tip - since, 2, 12);
        }

        /// <summary>
        /// Requests that no coin can pay yet come in with every block, more than the retry of all waiting rows has room to try in one: at the real budget on
        /// eight vaults of 2,050 young coins, and at a small one on twenty vaults that spent just as many coins as never wait for a turn. The retry holds what it
        /// has no room for and comes to its end. A request on another vault, whose coin was too young, is fixed by the next retry or a few blocks after.
        /// </summary>
        [Theory]
        [InlineData(8, 2_050, 0, 2, 0)]
        [InlineData(20, 0, 4, 5, 2_000)]
        public async Task ARetryWithMoreComingInThanItHasRoomFor_ComesToItsEnd_AndReachesTheOtherVaults(int vaults, int young, int spent, int each, int budget)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var asking = new List<string>();
                for (var v = 0; v < vaults; v++) asking.Add(await VaultThatSpent(Math.Max(1, spent), 1));
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(other.Uid, other.Script);
                await BeforeARetry(4);
                var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
                void Coins(string uid, int count, int depth) => BtcAttest19_EscapeTests.SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, count, _ => 50_000,
                    (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, depth), tag: "young");
                foreach (var uid in asking) if (young > 0) Coins(uid, young, BtcDepositMaturity.MostRequired);
                Coins(other.Uid, 1, BtcAttestRules.Depth);
                if (budget > 0) BtcWithdrawals.PinCoinReadBudgetForTests = budget;
                Task Block(params VfxTx[] with) => PeerBlock(asking.SelectMany(v => Enumerable.Range(0, each).Select(_ => Request(v, 40_000, 60))).Concat(with));
                var own = Request(other.Uid, 10_000, 5);
                await Block(own);
                while (BtcWithdrawals.HeldSince(Row(own, other.Uid)) != null) await Block();
                Assert.Equal(VaultWithdrawalState.Waiting, Row(own, other.Uid).State);
                await MineAndReport(Pay(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(asking[0])!.ScriptHex), 1_000));

                var since = Tip;
                while (Row(own, other.Uid).State == VaultWithdrawalState.Waiting && Tip - since < BtcAttestRules.TakeRetryBlocks + 20)
                    await Block();
                Assert.Equal(VaultWithdrawalState.Pinned, Row(own, other.Uid).State);
                Assert.InRange(Tip - since, 1, BtcAttestRules.TakeRetryBlocks + 20);
                while (Tip % BtcAttestRules.TakeRetryBlocks < 10) await Block();
                Assert.Null(BtcAttestStore.GetMeta()!.RetryPassAfter);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>A key written says nothing of a coin: what is kept of how long coins wait stays. The vault's young sats, which leave out those of a stranded key, are read again.</summary>
        [Fact]
        public async Task AKeyWritten_LeavesWhatIsKeptOfHowLongCoinsWait_AndNotTheYoungSats()
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 1_000));
            var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
            BtcAttest19_EscapeTests.SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 1, _ => 20_000,
                (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, BtcAttestRules.Depth));
            using var scope = VaultFigureReads.Open();
            Assert.Equal(20_000, BtcDepositMaturity.YoungSats(vault.Uid));
            var (coins, reads) = (BtcAttestStore.CoinsVersion, VaultFigureReads.ReadsInScope);
            Assert.Equal((20_000, reads), (BtcDepositMaturity.YoungSats(vault.Uid), VaultFigureReads.ReadsInScope));
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            key.StrandedSinceVfxHeight = Tip;

            BtcAttestStore.SaveScript(key);

            Assert.Equal(coins, BtcAttestStore.CoinsVersion);
            Assert.Equal(0, BtcDepositMaturity.YoungSats(vault.Uid));
            BtcAttestStore.NoteScriptsWritten(); // a wipe, a restore, a rollback: every row may be another
            Assert.True(BtcAttestStore.CoinsVersion > coins);
        }
    }
}
