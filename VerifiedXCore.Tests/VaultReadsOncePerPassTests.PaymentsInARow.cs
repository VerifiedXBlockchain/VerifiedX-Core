using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault that pays one coin back to itself again and again: each payment spends what the last one made, and its coins wait for all of
    /// them. Through a block as a peer sends it, judged and applied, and through the admission of single transactions.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>The heights these blocks run under, from the first block on, and what they were put back after.</summary>
        private sealed class RulesOfCoinsThatWait : IDisposable
        {
            private readonly (long, long, long, long, long, long, long) _prior = Now;
            private readonly long _priorLedger = Globals.VaultLedgerHeight;
            private static (long, long, long, long, long, long, long) Now
            {
                get => (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultMadeWithinInputsHeight);
                set => (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultMadeWithinInputsHeight) = value;
            }
            public RulesOfCoinsThatWait()
            {
                Now = (1, 1, 1, 1, 1, 1, 1);
                Globals.VaultLedgerHeight = H1 + 1; // the block that moves every ledger to a table of its own
            }
            public void Dispose() => (Now, Globals.VaultLedgerHeight) = (_prior, _priorLedger);
        }

        /// <summary>
        /// A vault whose coin it has paid back to itself <paramref name="payments"/> times, 25 in each Bitcoin block, the last time into
        /// <paramref name="ends"/> coins. The first deposit and the last payment are real reports; the payments between are the row the last
        /// one spent, copied and linked as reports leave them.
        /// </summary>
        private async Task<string> VaultThatPaidItself(int payments, int ends = 50, long sats = 40_000)
        {
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(vault.Script, ends * sats + 10_000));
            var spent = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            await MineAndReport(Spending(spent, Enumerable.Range(0, ends).Select(_ => (vault.Script, sats)).ToArray()));
            spent = BtcAttestStore.Coin(spent.Outpoint)!;
            Assert.Equal(VaultCoinStatus.Spent, spent.Status);
            Assert.All(BtcAttestStore.FreeCoinsOf(vault.Uid), c => Assert.True(c.VaultMade));
            var (by, height) = (spent.Outpoint[..spent.Outpoint.LastIndexOf(':')], spent.CreatedInHeight);
            var earlier = new List<VaultCoinRow>();
            for (var i = 1; i < payments; i++)
            {
                var coin = LiteDB.BsonMapper.Global.ToObject<VaultCoinRow>(LiteDB.BsonMapper.Global.ToDocument(spent));
                var txid = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}-{i}"))).ToLowerInvariant();
                (coin.Outpoint, coin.SpentByTxid, coin.SpentInHeight) = (txid + ":0", by, height);
                if (i % 25 == 0) height--;
                (coin.CreatedInHeight, by) = (height, txid);
                earlier.Add(coin);
            }
            if (earlier.Count > 0) BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(earlier);
            BtcAttestStore.NoteWritten();
            if (StateSnapshotService.RebuildCopy is { } copy) await copy.WaitAsync(TimeSpan.FromMinutes(2));
            return vault.Uid;
        }

        private VfxTx OwnersTransfer(string vault)
        {
            var to = NewKey().Address;
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = to, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = to, Amount = 0.0001M }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        private static long BitcoinNow => BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;

        /// <summary>The coins the vault spent in the Bitcoin blocks that can still hold one of its coins back.</summary>
        private static int SpentOfLate(string vault) => BtcAttestStore.CoinsOfVaultSpentAbove(vault, BitcoinNow - BtcDepositMaturity.MostRequired).Count;

        private static async Task OutsideARetryBlock() { if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1); }

        /// <summary>
        /// A transfer of the owner, a request and ten of each, in blocks as a peer sends them, on a vault that paid itself any number of
        /// times: each block reads what the vault spent of late once for its owner's figure and once for its requests, in as many reads of
        /// the store as after a single payment. The requests' share of it is counted once.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(500)]
        [InlineData(1_500)]
        [InlineData(5_000)]
        public async Task BlocksOnAVaultThatPaidItselfManyTimes_ReadWhatItSpentOnce(int payments)
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var vault = await VaultThatPaidItself(payments);
            Assert.True(VaultLedgerStore.MovedInThisState());
            var spent = SpentOfLate(vault);
            Assert.InRange(spent, Math.Min(payments, 138 * 25 - 50), payments + 1);
            using var counts = CountedAttestStore.Install();
            async Task<long> Block(params VfxTx[] txs)
            {
                await OutsideARetryBlock();
                counts.Reset();
                var (taken, why) = await InPeerBlock(NewKey(), txs);
                Assert.True(taken, why);
                return counts.Documents(BtcAttestStore.Coins);
            }
            VfxTx[] Of(int count, Func<VfxTx> one) => Enumerable.Range(0, count).Select(_ => one()).ToArray();
            foreach (var count in new[] { 1, 10 })
            {
                Assert.InRange(await Block(Of(count, () => OwnersTransfer(vault))), spent, 2 * spent + 150); // each coin of late once as made, once as spent
                Assert.InRange(counts.Queries(BtcAttestStore.Coins), 1, 20);

                var requests = Of(count, () => Request(vault, 10_000, 2));
                Assert.InRange(await Block(requests), spent, 3 * (spent + 50) + 100 * (count + 1));                   // each request looks at the 50 largest coins too
                Assert.InRange(counts.Queries(BtcAttestStore.Coins), 1, 20 + 4 * count);
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault).State));
                Assert.Equal(1 + spent, BtcWithdrawals.CoinWaitsReadForTests);
            }
        }

        /// <summary>
        /// Transactions sent to a node one by one: the first reads what the vault spent of late, once. The others find its answer, also
        /// after a block with a transfer, which says nothing of a coin. A coin written is read.
        /// </summary>
        [Theory]
        [InlineData(500)]
        [InlineData(5_000)]
        public async Task TransactionsSentOnAVaultThatPaidItselfManyTimes_ReadWhatItSpentOnceForAll(int payments)
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var vault = await VaultThatPaidItself(payments);
            var spent = SpentOfLate(vault);
            using var counts = CountedAttestStore.Install();
            async Task<long> Admitted(VfxTx tx)
            {
                counts.Reset();
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, why);
                return counts.Documents(BtcAttestStore.Coins);
            }
            Assert.InRange(await Admitted(OwnersTransfer(vault)), spent, 2 * spent + 150);
            Assert.InRange(counts.Queries(BtcAttestStore.Coins), 1, 10);
            for (var i = 0; i < 3; i++) Assert.Equal((0, 0), (await Admitted(OwnersTransfer(vault)), await Admitted(Request(vault, 10_000, 2))));

            await OutsideARetryBlock();
            var (taken, why) = await InPeerBlock(NewKey(), OwnersTransfer(vault));
            Assert.True(taken, why);
            Assert.Equal((0, 0), (await Admitted(OwnersTransfer(vault)), await Admitted(Request(vault, 10_000, 2))));

            await MineAndReport(Pay(Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 30_000));
            Assert.InRange(await Admitted(OwnersTransfer(vault)), SpentOfLate(vault), 2 * spent + 150);
        }

        /// <summary>
        /// The deposit that five hundred payments go back to waits longer than any of them. The coins at the end wait as long as it does, for
        /// the owner's figure and for a request, and not a block longer.
        /// </summary>
        [Fact]
        public async Task CoinsAtTheEndOfManyPayments_WaitForTheDepositTheyComeFrom()
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var vault = await VaultThatPaidItself(500);
            var script = Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            var first = BtcAttestStore.CoinsOfVaultSpentAbove(vault, 0).Single(c => BtcAttestStore.CoinsSpentBy(c.Outpoint[..^2]).Count == 0);
            Assert.Equal(0M, BtcAttestBalance.YoungBtc(vault));
            var spendable = BitcoinNow + 2 * (1 + BtcAttestRules.Depth);                               // once two more blocks are reported, each buried
            Assert.InRange(spendable - first.CreatedInHeight, 20, BtcDepositMaturity.MostRequired);
            first.RequiredDepthAtCredit = (int)(spendable - first.CreatedInHeight);
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Update(first);
            BtcAttestStore.NoteWritten();
            Assert.Equal(50 * 0.0004M, BtcAttestBalance.YoungBtc(vault));
            var request = Request(vault, 10_000, 2);
            await OutsideARetryBlock();
            var (taken, why) = await InPeerBlock(NewKey(), request);
            Assert.True(taken, why);
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault).State);

            await MineAndReport(Pay(script, 1_000));                                                    // too small to pay it
            Assert.True(BitcoinNow < spendable);
            Assert.Equal((VaultWithdrawalState.Waiting, 50 * 0.0004M), (Row(request, vault).State, BtcAttestBalance.YoungBtc(vault)));
            await MineAndReport(Pay(script, 1_000));
            Assert.Equal(spendable, BitcoinNow);
            Assert.Equal((VaultWithdrawalState.Pinned, 0M), (Row(request, vault).State, BtcAttestBalance.YoungBtc(vault)));
        }

        /// <summary>
        /// What tells how long one vault's coins wait takes more than a block's whole budget to read. Another vault's request is fixed in the
        /// block it comes in all the same, and so is one of its own at least; those it leaves waiting are fixed by the blocks after.
        /// </summary>
        [Fact]
        public async Task AVaultWithMorePaymentsThanABlocksBudget_IsPaid_AndHoldsNobodyBack()
        {
            using var rules = new RulesOfCoinsThatWait();
            var prior = BtcWithdrawals.PinCoinReadBudgetForTests;
            try
            {
                await Start();
                var other = await VaultThatPaidItself(1);
                var many = await VaultThatPaidItself(1_600);
                BtcWithdrawals.PinCoinReadBudgetForTests = 1_500;
                var (own, another) = (Enumerable.Range(0, 3).Select(_ => Request(many, 10_000, 2)).ToList(), Request(other, 10_000, 2));
                await OutsideARetryBlock();
                var (taken, why) = await InPeerBlock(NewKey(), own.Append(another).ToArray());
                Assert.True(taken, why);
                Assert.True(BtcWithdrawals.CoinWaitsReadForTests > SpentOfLate(many));
                Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests, 1, 1_500);
                int Fixed() => own.Count(r => Row(r, many).State == VaultWithdrawalState.Pinned);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(another, other).State);
                Assert.InRange(Fixed(), 1, 3);

                var more = Enumerable.Range(0, 9).Select(_ => Request(many, 10_000, 2)).ToArray();
                own.AddRange(more);
                await OutsideARetryBlock();
                another = Request(other, 10_000, 2);
                (taken, why) = await InPeerBlock(NewKey(), more.Append(another).ToArray());
                Assert.True(taken, why);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(another, other).State);
                Assert.InRange(Fixed(), 2, own.Count - 1);
                for (var block = 0; block < own.Count && Fixed() < own.Count; block++)
                {
                    var before = Fixed();
                    await Apply(Tip + 1);
                    Assert.True(Fixed() > before || Tip % BtcAttestRules.TakeRetryBlocks == 0, "a block fixed none of them"); // held rows have no turn in that one
                }
                Assert.Equal(own.Count, Fixed());
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = prior; }
        }
    }
}
