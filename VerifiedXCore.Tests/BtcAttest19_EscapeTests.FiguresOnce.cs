using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's young sats, backing and sweep fees are read once per vault for one operation while the store is not
    /// written: a block's owner debits each read them all again, and with many recent coins each read is slow. The
    /// verdicts are those of reading every time; a write in between reads them again.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task ABlocksOwnerDebits_ReadTheVaultsFiguresOnce_WithTheVerdictsOfReadingEachTime()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 150_000);
            for (var i = 0; i < 4; i++) await Deposit(vault.Script, 20_000);       // recent coins
            var transfers = Enumerable.Range(0, 8).Select(i => Transfer(vault.Uid, 0.00002M * (i + 1), _other)).ToList();
            var height = Tip + 1;

            async Task<(string[] Verdicts, long Reads)> Judge(bool memo)
            {
                VaultFigureReads.OffForTests = !memo;
                try
                {
                    using var scope = VaultFigureReads.Open();                     // as a block's validation opens it
                    var verdicts = new string[transfers.Count];
                    for (var i = 0; i < transfers.Count; i++)
                    {
                        var (ok, why) = await Verify(transfers[i], height);
                        verdicts[i] = ok ? "ok" : why;
                    }
                    return (verdicts, VaultFigureReads.ReadsInScope);
                }
                finally { VaultFigureReads.OffForTests = false; }
            }

            var each = await Judge(memo: false);
            var once = await Judge(memo: true);
            Assert.Equal(each.Verdicts, once.Verdicts);
            Assert.Contains("ok", once.Verdicts);
            Assert.True(each.Reads >= transfers.Count, $"{each.Reads} reads without the memo");
            Assert.True(once.Reads <= 3, $"{once.Reads} reads with it");               // each figure of the vault once

            // A write to the store in between: read again. The young sats read above are shared with a block's next step, so they are let go first.
            VaultFigureReads.ForgetJudgedForTests();
            using (VaultFigureReads.Open())
            {
                var young = BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(1, VaultFigureReads.ReadsInScope);
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(2, VaultFigureReads.ReadsInScope);
            }
        }

        /// <summary>
        /// An owner debit sent to a node is judged on its own (admission), each with a scope of its own: every one, refused
        /// ones included, walked the vault's recent coins again. Admissions now take what an earlier admission read while the
        /// store was not written, with the verdicts of reading each time; a write reads again, and a block's judgment always
        /// reads within its own operation.
        /// </summary>
        [Fact]
        public async Task OwnerDebitAdmissions_ReadTheVaultsFiguresOnceAcrossAdmissions_UntilAWrite_AndABlockReadsItsOwn()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 150_000);
            for (var i = 0; i < 4; i++) await Deposit(vault.Script, 20_000);       // recent coins
            var transfers = Enumerable.Range(0, 8).Select(i => Transfer(vault.Uid, 0.00002M * (i + 1), _other)).ToList();

            async Task<(string[] Verdicts, long Reads)> Admit(bool memo)
            {
                VaultFigureReads.OffForTests = !memo;
                try
                {
                    var before = VaultFigureReads.ReadsForTests;
                    var verdicts = new string[transfers.Count];
                    for (var i = 0; i < transfers.Count; i++)
                    {
                        var (ok, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(transfers[i]);   // admission
                        verdicts[i] = ok ? "ok" : why;
                    }
                    return (verdicts, VaultFigureReads.ReadsForTests - before);
                }
                finally { VaultFigureReads.OffForTests = false; }
            }

            var each = await Admit(memo: false);
            var across = await Admit(memo: true);
            Assert.Equal(each.Verdicts, across.Verdicts);
            Assert.Contains("ok", across.Verdicts);
            Assert.True(across.Reads <= 3, $"{across.Reads} reads across eight admissions");   // each figure of the vault once
            Assert.Equal(0, (await Admit(memo: true)).Reads);                                   // and none again while unwritten

            BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!);                                  // a write: read again
            Assert.True((await Admit(memo: true)).Reads > 0);

            var beforeBlock = VaultFigureReads.ReadsForTests;
            await Verify(transfers[0], Tip + 1);                                                // a block's judgment reads its own
            Assert.True(VaultFigureReads.ReadsForTests > beforeBlock);
        }

        /// <summary>
        /// A vault's young sats are kept through a block's pins: a coin saved with nothing changed but its pins (unspent and
        /// pinned are both held) and a withdrawal row saved do not read them again, as each withdrawal a block fixed made it read
        /// every recent coin of the vault once more. Nor does a key saved, of this vault or another, but for its being stranded or not any
        /// more: only then do other coins count. Any other write does: a coin's value, a new coin, the meta.
        /// </summary>
        [Fact]
        public async Task AVaultsYoungSats_AreKeptThroughPinsAndKeysSaved_AndReadAgainOnAnyOtherWrite()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var coin = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000);
            // Credited, and needing more depth than its block has: young.
            var young0 = BtcAttestStore.Coin(coin.Outpoint)!;
            young0.CreditedAtVfxHeight = Tip;
            young0.RequiredDepthAtCredit = BtcDepositMaturity.MostRequired;
            BtcAttestStore.SaveCoin(young0, BtcAttestStore.Coin(coin.Outpoint));

            VaultCoinRow Copy(VaultCoinRow c) => BtcAttestStore.Coin(c.Outpoint)!;
            using (VaultFigureReads.Open())
            {
                var young = BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.True(young > 0);
                Assert.Equal(1, VaultFigureReads.ReadsInScope);

                // Pinned, released, and the withdrawal saved: kept.
                var before = Copy(coin);
                var pinned = Copy(coin);
                pinned.Status = VaultCoinStatus.Pinned;
                pinned.PinnedToRef = "a-withdrawal";
                BtcAttestStore.SaveCoin(pinned, before);
                var released = Copy(coin);
                released.Status = VaultCoinStatus.Unspent;
                released.PinnedToRef = null;
                BtcAttestStore.SaveCoin(released, Copy(coin));
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow { Ref = "a-withdrawal", SmartContractUID = vault.Uid, State = VaultWithdrawalState.Pinned });
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(1, VaultFigureReads.ReadsInScope);

                // A held coin's value changed: read again.
                var resized = Copy(coin);
                resized.ValueSats += 1;
                BtcAttestStore.SaveCoin(resized, Copy(coin));
                Assert.Equal(young + 1, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(2, VaultFigureReads.ReadsInScope);

                // Keys saved, this vault's and a new vault's: kept. The key under which the coin is held stranded, and not any more: read again each time.
                BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(vault.Uid)!);
                BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = "5120" + new string('7', 64), SmartContractUID = "another:1", CreatedAtVfxHeight = Tip });
                Assert.Equal(young + 1, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(2, VaultFigureReads.ReadsInScope);
                foreach (var (since, counts) in new[] { (Tip, 0L), (0L, young + 1) })
                {
                    var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                    key.StrandedSinceVfxHeight = since;
                    BtcAttestStore.SaveScript(key);
                    Assert.Equal(counts, BtcDepositMaturity.YoungSats(vault.Uid));
                }
                Assert.Equal(4, VaultFigureReads.ReadsInScope);

                // A coin spent (no longer held), the meta: each read again.
                var spent = Copy(coin);
                spent.Status = VaultCoinStatus.Spent;
                BtcAttestStore.SaveCoin(spent, Copy(coin));
                BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(5, VaultFigureReads.ReadsInScope);
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!);
                BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(6, VaultFigureReads.ReadsInScope);
            }
        }

        /// <summary>
        /// Withdrawals applied in one block on a vault of many free coins: each one reads the vault's free coins again (the
        /// one before it set some aside), and each read looked up every coin's key. A read now looks up each script's key
        /// once, so the lookups no longer grow with the coins times the withdrawals. Through the node's own block apply.
        /// </summary>
        [Fact]
        public async Task WithdrawalsInOneBlock_LookUpACoinsKeyOncePerScript_NotOncePerCoinForEachWithdrawal()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var deposit = await Deposit(vault.Script, 200_000);
            var model = BtcAttestStore.Coin(Outpoint(deposit, 0))!;
            const int coinCount = 2_000;
            var coins = Enumerable.Range(0, coinCount).Select(i =>
            {
                var c = BtcAttestStore.Coin(model.Outpoint)!;
                c.Outpoint = $"{i:x64}:7";
                c.ValueSats = 10_000;
                return c;
            }).ToList();
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(coins);
            BtcAttestStore.RebuildKeyCoins();
            BtcAttestStore.NoteWritten();
            Assert.True(BtcAttestStore.FreeCoinsOf(vault.Uid).Count >= coinCount);

            var requests = Enumerable.Range(0, 7).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToList();
            foreach (var r in requests) Assert.True((await Verify(r, Tip + 1)).Ok);
            var before = BtcAttestStore.ScriptRowOfCoinCallsForTests;
            await Apply(Tip + 1, requests.ToArray());
            var lookups = BtcAttestStore.ScriptRowOfCoinCallsForTests - before;

            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
            // Seven reads of over 2,000 coins looked up over 14,000 keys; now a few for each withdrawal.
            Assert.True(lookups < coinCount, $"{lookups} key lookups for 7 withdrawals over {coinCount} coins");
        }

        /// <summary>
        /// From VaultPinBudgetHeight the withdrawals a block tries to fix read a vault's free coins within a budget for the
        /// block: a vault's coins are counted when a pass first reads them and again after each fix. Once it is spent, the
        /// block's other requests keep waiting, with the reason, and the next block's start fixes them in turn, each block
        /// within its own budget, so a long queue on a vault of many coins is paid within blocks, not left to expire. Through
        /// the node's own block apply.
        /// </summary>
        [Fact]
        public async Task FromItsHeight_ABlocksTriesReadFreeCoinsWithinABudget_AndTheRestAreFixedByTheRetry()
        {
            var prior = (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var deposit = await Deposit(vault.Script, 200_000);
                var model = BtcAttestStore.Coin(Outpoint(deposit, 0))!;
                const int coinCount = 2_000;
                var coins = Enumerable.Range(0, coinCount).Select(i =>
                {
                    var c = BtcAttestStore.Coin(model.Outpoint)!;
                    c.Outpoint = $"{i:x64}:7";
                    c.ValueSats = 10_000;
                    return c;
                }).ToList();
                BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(coins);
                BtcAttestStore.RebuildKeyCoins();
                BtcAttestStore.NoteWritten();

                var requests = Enumerable.Range(0, 7).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToList();
                foreach (var r in requests) Assert.True((await Verify(r, Tip + 1)).Ok);
                Globals.VaultPinBudgetHeight = 0;
                BtcWithdrawals.PinCoinReadBudgetForTests = 3_000;   // a read and a half of this vault's coins
                await Apply(Tip + 1, requests.ToArray());

                int Pinned() => requests.Count(r => Row(r, vault.Uid).State == VaultWithdrawalState.Pinned);
                // The first try reads 2,001 coins and is fixed; the second reads them again, and then the budget is spent.
                Assert.Equal(2, Pinned());
                Assert.All(requests.Where(r => Row(r, vault.Uid).State != VaultWithdrawalState.Pinned),
                    r => Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(r, vault.Uid).WaitingReason));
                Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= 3_000 && BtcWithdrawals.PinBudgetUsedForTests < 3 * (coinCount + 1));

                // Each next block's start fixes two more of them, ahead of anything else, within that block's budget.
                Assert.Equal(5, BtcAttestStore.WithdrawalsHeldByPinBudget().Count);
                for (var block = 0; block < 3; block++)
                {
                    var before = Pinned();
                    await Apply(Tip + 1);
                    Assert.Equal(Math.Min(7, before + 2), Pinned());
                }
                Assert.Equal(7, Pinned());
                Assert.Empty(BtcAttestStore.WithdrawalsHeldByPinBudget());
                Assert.All(requests, r => Assert.Single(Assert.Single(Row(r, vault.Uid).Pins).Inputs));
            }
            finally { (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// The next block's start tries the held-back withdrawals themselves, not every waiting row of their vaults: a request
        /// that cannot be built (its fee leaves nothing to pay), ahead of them by its fee rate, would otherwise spend the
        /// block's budget on its own failed read every block and hold the payable ones back until they expired.
        /// </summary>
        [Fact]
        public async Task AnUnbuildableHigherFeeRequest_DoesNotHoldBackThePayableOnesTheBudgetHeld_FromTheNextBlock()
        {
            var prior = (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                // Sixty coins of 10,000 sats from one Bitcoin transaction, and no larger coin.
                await MineAndReport(Pay(null, Enumerable.Range(0, 60).Select(_ => (vault.Script, 10_000L)).ToArray()));

                // 0.0052 needs at least 53 of them: more than a transaction may spend (MaxInputs), so it cannot be built.
                var unbuildable = Request(vault.Uid, 0.0052M, feeRate: 20);
                var payable = Enumerable.Range(0, 3).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToList();
                var all = payable.Prepend(unbuildable).ToList();
                foreach (var r in all) { var (ok, why) = await Verify(r, Tip + 1); Assert.True(ok, why); }
                Globals.VaultPinBudgetHeight = 0;
                BtcWithdrawals.PinCoinReadBudgetForTests = 30;   // under one read of this vault's 60 coins: one try a block
                await Apply(Tip + 1, all.ToArray());

                // The block tries the higher fee rate first; its failed read spends the budget and the payable three are held back.
                Assert.Equal(VaultWithdrawalState.Waiting, Row(unbuildable, vault.Uid).State);
                Assert.NotEqual(BtcWithdrawals.PinBudgetWaitingReason, Row(unbuildable, vault.Uid).WaitingReason);
                Assert.All(payable, r => Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(r, vault.Uid).WaitingReason));

                // From the next block one payable request is fixed a block; the unbuildable one is not tried ahead of them.
                for (var block = 1; block <= 3; block++)
                {
                    if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) break;   // the retry of every row would try it first
                    await Apply(Tip + 1);
                    Assert.Equal(block, payable.Count(r => Row(r, vault.Uid).State == VaultWithdrawalState.Pinned));
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(unbuildable, vault.Uid).State);
                }
            }
            finally { (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }
    
        /// <summary>
        /// The order of held-back withdrawals at a block's start: every vault's first (its highest fee rate, then its oldest)
        /// before any vault's second, and so on, each vault keeping its own order; the vaults of a round in an order the height
        /// fixes, the same for the same height and turning from one height to the next, so each vault leads in some block.
        /// </summary>
        [Fact]
        public void HeldWithdrawals_AreTriedRoundByRound_EachVaultInItsOwnOrder_TheVaultsTurnedByTheHeight()
        {
            VaultWithdrawalRow Row(string vault, long feeRate, long requested) =>
                new() { SmartContractUID = vault, FeeRate = feeRate, RequestVfxHeight = requested, Ref = $"{vault}|{feeRate}|{requested}" };
            var rows = new System.Collections.Generic.List<VaultWithdrawalRow>
            {
                Row("vault-a", 10, 5), Row("vault-a", 30, 7), Row("vault-a", 20, 6), Row("vault-a", 30, 3),
                Row("vault-b", 5, 1), Row("vault-b", 50, 9),
                Row("vault-c", 1, 1),
            };
            for (long height = 100; height < 140; height++)
            {
                var order = BtcWithdrawals.HeldInTurn(rows, height).ToList();
                Assert.Equal(rows.Count, order.Count);
                Assert.Equal(order.Select(r => r.Ref), BtcWithdrawals.HeldInTurn(rows.AsEnumerable().Reverse(), height).Select(r => r.Ref));   // the same whatever the input order
                // Round by round: the first three are one of each vault, the next two vault-a's and vault-b's seconds.
                Assert.Equal(new[] { "vault-a", "vault-b", "vault-c" }, order.Take(3).Select(r => r.SmartContractUID).OrderBy(v => v));
                Assert.Equal(new[] { "vault-a", "vault-b" }, order.Skip(3).Take(2).Select(r => r.SmartContractUID).OrderBy(v => v));
                // Each vault in its own order: the highest fee rate first, the older of two at the same rate first.
                Assert.Equal(new[] { "vault-a|30|3", "vault-a|30|7", "vault-a|20|6", "vault-a|10|5" }, order.Where(r => r.SmartContractUID == "vault-a").Select(r => r.Ref));
                Assert.Equal(new[] { "vault-b|50|9", "vault-b|5|1" }, order.Where(r => r.SmartContractUID == "vault-b").Select(r => r.Ref));
            }
            var leaders = Enumerable.Range(100, 40).Select(h => BtcWithdrawals.HeldInTurn(rows, h).First().SmartContractUID).Distinct().ToList();
            Assert.Equal(3, leaders.Count);                                                  // every vault leads in some block
        }

        /// <summary>
        /// From HeldRowsTurnHeight a vault's own held-back withdrawals are turned by the height too, not tried highest fee rate
        /// first: still round by round across vaults, the same for the same height whatever the input order, and every
        /// withdrawal of a vault is its vault's first at some height. Below the height each vault keeps its fee order.
        /// </summary>
        [Fact]
        public void FromTheHeight_AVaultsHeldWithdrawals_AreTurnedByTheHeightToo()
        {
            var prior = Globals.HeldRowsTurnHeight;
            try
            {
                VaultWithdrawalRow Row(string vault, long feeRate, long requested) =>
                    new() { SmartContractUID = vault, FeeRate = feeRate, RequestVfxHeight = requested, Ref = $"{vault}|{feeRate}|{requested}" };
                var rows = new System.Collections.Generic.List<VaultWithdrawalRow>
                {
                    Row("vault-a", 5_000, 9), Row("vault-a", 10, 5), Row("vault-a", 20, 6), Row("vault-a", 30, 3),
                    Row("vault-b", 5, 1), Row("vault-b", 50, 9),
                };
                Globals.HeldRowsTurnHeight = 100;
                var firstOfA = new System.Collections.Generic.HashSet<string>();
                for (long height = 100; height < 160; height++)
                {
                    var order = BtcWithdrawals.HeldInTurn(rows, height).ToList();
                    Assert.Equal(order.Select(r => r.Ref), BtcWithdrawals.HeldInTurn(rows.AsEnumerable().Reverse(), height).Select(r => r.Ref));
                    Assert.Equal(new[] { "vault-a", "vault-b" }, order.Take(2).Select(r => r.SmartContractUID).OrderBy(v => v));   // round by round
                    firstOfA.Add(order.First(r => r.SmartContractUID == "vault-a").Ref);
                }
                Assert.Equal(4, firstOfA.Count);                                              // each of vault-a's leads it at some height
                Assert.Equal("vault-a|5000|9", BtcWithdrawals.HeldInTurn(rows, 99).First(r => r.SmartContractUID == "vault-a").Ref); // below: fee order
            }
            finally { Globals.HeldRowsTurnHeight = prior; }
        }

        /// <summary>
        /// Within one vault: its requester files, every block, an unbuildable request at the highest fee rate held behind the budget
        /// a first try spent, and cancels the last. Tried first in its vault in every block, its failed read spent the block's
        /// budget and the vault's payable held withdrawal was never tried until it expired. From the height it is paid within a
        /// few blocks. Through the node's own block apply.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnUnbuildableTopFeeRequestEveryBlock_DoesNotHoldItsOwnVaultsWithdrawalBack_FromTheHeight(bool rule)
        {
            var prior = (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests, Globals.HeldRowsTurnHeight);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 60).Select(_ => (vault.Script, 10_000L)).ToArray()));
                VerifiedXCore.Models.Transaction Cancel(VerifiedXCore.Models.Transaction request) => SignedBy(Minter, Minter.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    new { Function = "VBTCWithdrawalCancel()", ContractUID = vault.Uid, WithdrawalRequestHash = request.Hash, FailureProof = "" });
                VerifiedXCore.Models.Transaction Unbuildable() => Request(vault.Uid, 0.0052M, feeRate: 5_000);        // more coins than a transaction may spend

                var payable = Request(vault.Uid, 0.0001M, feeRate: 10);
                var held = Unbuildable();
                Globals.VaultPinBudgetHeight = 0;
                Globals.HeldRowsTurnHeight = rule ? 0 : long.MaxValue;
                BtcWithdrawals.PinCoinReadBudgetForTests = 30;                                // under one read of the vault's 60 coins
                await Apply(Tip + 1, Request(vault.Uid, 0.0001M, feeRate: 6_000), held, payable);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(held, vault.Uid).WaitingReason);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(payable, vault.Uid).WaitingReason);

                var paidAfter = 0;
                for (var block = 1; block <= 24 && paidAfter == 0; block++)
                {
                    var next = Unbuildable();
                    await Apply(Tip + 1, Cancel(held), next);
                    held = next;
                    if (Row(payable, vault.Uid).State == VaultWithdrawalState.Pinned) paidAfter = block;
                }
                Assert.Equal(rule, paidAfter > 0);
            }
            finally { (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests, Globals.HeldRowsTurnHeight) = prior; }
        }

        /// <summary>
        /// A block's start tries held-back withdrawals vault by vault, in an order the block's height turns. A requester whose
        /// vault's every try spends the block's budget (more coins than it) sends, every block, an unbuildable request at a higher
        /// fee rate behind one that spends the budget first, and cancels the last one to have its escrow back. Tried first by fee
        /// rate alone it held another vault's payable withdrawal back every block until it expired; now that one is paid
        /// within a few blocks. Through the node's own block apply.
        /// </summary>
        [Fact]
        public async Task AVaultsUnbuildableHigherFeeRequestEveryBlock_DoesNotHoldAnotherVaultsWithdrawalBack()
        {
            var prior = (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                var spender = await CreateVault(H1 + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 60).Select(_ => (spender.Script, 10_000L)).ToArray()));
                var honest = await CreateVault(Tip + 1, keyHolders: Signers);
                await Deposit(honest.Script, 200_000);
                VerifiedXCore.Models.Transaction Cancel(VerifiedXCore.Models.Transaction request) => SignedBy(Minter, Minter.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    new { Function = "VBTCWithdrawalCancel()", ContractUID = spender.Uid, WithdrawalRequestHash = request.Hash, FailureProof = "" });
                VerifiedXCore.Models.Transaction Unbuildable() => Request(spender.Uid, 0.0052M, feeRate: 20);           // more coins than a transaction may spend

                var payable = Request(honest.Uid, 0.0001M, feeRate: 10);
                var held = Unbuildable();
                Globals.VaultPinBudgetHeight = 0;
                BtcWithdrawals.PinCoinReadBudgetForTests = 30;                                // under one read of the spender's 60 coins
                // A small request on the spender's vault at the highest rate is tried first (a block tries its requests by fee
                // rate) and spends the block's budget: the unbuildable request and the honest vault's withdrawal are held.
                await Apply(Tip + 1, Request(spender.Uid, 0.0001M, feeRate: 30), held, payable);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(held, spender.Uid).WaitingReason);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(payable, honest.Uid).WaitingReason);

                // Every block the spender cancels its last request and sends another, held behind the budget its last one spent.
                var paidAfter = 0;
                for (var block = 1; block <= 24 && paidAfter == 0; block++)
                {
                    var next = Unbuildable();
                    await Apply(Tip + 1, Cancel(held), next);
                    held = next;
                    if (Row(payable, honest.Uid).State == VaultWithdrawalState.Pinned) paidAfter = block;
                }
                Assert.True(paidAfter > 0, "the honest vault's withdrawal was held back in every block");
            }
            finally { (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }
}
}
