using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A paying exit on vaults that spent many coins lately: it waits as a whole for the turn of its vaults (BtcWithdrawals.TurnsForCoinReads). Through UpdateTreis.</summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// The block of the retry reads no such vault. An exit on two of them mined in it is held, both parts, and the next block fixes both. Before
        /// the height its own block fixes it.
        /// </summary>
        [Theory]
        [InlineData(true, 200)]
        [InlineData(true, BtcWithdrawals.FewCoins)]
        [InlineData(false, 200)]
        public async Task AnExitOnVaultsThatSpentManyCoins_InABlockOfTheRetry_IsFixedByTheNextBlock(bool from, int spent)
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.WithdrawalMatchBudgetHeight)), "waits").At(from ? 1 : long.MaxValue, nameof(Globals.CoinWaitsCountedHeight));
            await Start();
            var vaults = Enumerable.Range(0, 2).Select(_ => WatchedVaultWithALock()).ToList();
            foreach (var (vault, _) in vaults) BtcAttest19_EscapeTests.SeedChange(vault, payments: 1, spent, made: 2, sats: 100_000);
            await AdvanceTo(Looks(Tip + 1) - 1);

            var burn = await AnExitOn(vaults);

            var held = from && spent > BtcWithdrawals.FewCoins;
            Assert.All(vaults, v => Assert.Equal((held ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Pinned, held ? true : (bool?)null, held ? Tip : (long?)null),
                (Part(burn, v.Vault).State, Part(burn, v.Vault).WaitsForCoinReads, Part(burn, v.Vault).HeldSinceVfxHeight)));
            if (!held) return;
            await Apply(Tip + 1);
            Assert.All(vaults, v => Assert.Equal((VaultWithdrawalState.Pinned, (bool?)null), (Part(burn, v.Vault).State, Part(burn, v.Vault).WaitsForCoinReads)));
            Assert.Equal(2 * (1 + spent), BtcWithdrawals.CoinWaitsReadForTests);
        }

        /// <summary>
        /// The coins of three waiting exits have come in, and the retry of all waiting rows has room to try one of them: it holds the other two, each with
        /// both its parts, and the next blocks fix them.
        /// </summary>
        [Fact]
        public async Task ExitsTheRetryHasNoRoomFor_AreHeldWhole_AndFixedByTheNextBlocks()
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.WithdrawalMatchBudgetHeight)), "waits");
            try
            {
                await Start();
                var exits = new List<(string Burn, List<(string Vault, string LockId)> Vaults)>();
                for (var e = 0; e < 3; e++)
                {
                    var vaults = Enumerable.Range(0, 2).Select(_ => WatchedVaultWithALock()).ToList();
                    exits.Add((await AnExitOn(vaults), vaults));
                }
                IEnumerable<VaultWithdrawalRow> Parts() => exits.SelectMany(e => e.Vaults.Select(v => Part(e.Burn, v.Vault)));
                Assert.All(Parts(), p => Assert.Equal((VaultWithdrawalState.Waiting, (long?)null), (p.State, p.HeldSinceVfxHeight)));
                foreach (var (vault, _) in exits.SelectMany(e => e.Vaults))
                    BtcAttest19_EscapeTests.SeedCoins(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, 1, _ => 100_000);
                await AdvanceTo(Looks(Tip + 1) - 1);
                BtcWithdrawals.PinCoinReadBudgetForTests = 200;

                await Apply(Tip + 1);

                Assert.Equal((2, 4), (Parts().Count(p => p.State == VaultWithdrawalState.Pinned), Parts().Count(p => p.State == VaultWithdrawalState.Waiting && p.HeldSinceVfxHeight == Tip)));
                for (var i = 0; i < 4 && Parts().Any(p => p.State == VaultWithdrawalState.Waiting); i++) await Apply(Tip + 1);
                Assert.All(Parts(), p => Assert.Equal(VaultWithdrawalState.Pinned, p.State));
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        private static Heights TurnRules() =>
            BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.WithdrawalMatchBudgetHeight), nameof(Globals.DepositMaturityHeight), nameof(Globals.VaultMadeWithinInputsHeight)), "waits");

        /// <summary>As a Bitcoin spend of its coins leaves an exit's parts (VoidExitPart): waiting, to be fixed again once that spend is buried.</summary>
        private static void Voided(string burn, IEnumerable<(string Vault, string LockId)> vaults, bool buried)
        {
            foreach (var (vault, _) in vaults)
            {
                var part = Part(burn, vault);
                Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                part.ReopenedAtBitcoinHeight = BtcAttestStore.GetMeta()!.EventsThroughHeight - (buried ? BtcAttestRules.ExitReopenBurialBlocks : 0);
                BtcAttestStore.SaveWithdrawal(part);
            }
        }

        private static void Spent(string vault, int coins, int made = 1, long sats = 1_000) => BtcAttest19_EscapeTests.SeedChange(vault, 1, coins, made, sats);

        /// <summary>
        /// Exits whose coins were spent come due all at once, each on the same vault that spent a block's allowance and on two others. A request on another vault
        /// that spent many coins has its turn and is fixed within two blocks all the same, and the exits, which no vault can pay any more, are all failed, one a block at least
        /// (looked at to the end for 28 of them, for the first blocks of 378).
        /// </summary>
        [Theory]
        [InlineData(8, 29)]
        [InlineData(28, 6)]
        public async Task ExitsThatComeDueTogether_LeaveARequestItsTurn_AndAreFailed(int others, int blocks)
        {
            using var heights = TurnRules();
            const int few = BtcWithdrawals.FewCoins + 1;
            await Start();
            var busy = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(busy.Script, 5_000_000);
            await Mine(Request(busy.Uid, 0.001M, feeRate: 100)); // holds its only large coin
            var large = WatchedVaultWithALock(1M);
            var small = Enumerable.Range(0, others).Select(_ => WatchedVaultWithALock(1M)).ToList();
            var exits = new List<(string Burn, List<(string Vault, string LockId)> On)>();
            for (var a = 0; a < others; a++)
                for (var b = a + 1; b < others; b++)
                {
                    var on = new List<(string, string)> { large, small[a], small[b] };
                    exits.Add((await AnExitOn(on), on));
                    Voided(exits[^1].Burn, on, buried: false);
                }
            await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 5);
            while ((Tip + 12) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
            foreach (var (vault, _) in small) Spent(vault, few);
            Spent(busy.Uid, few, made: 60, sats: 20_000);
            Spent(large.Vault, BtcWithdrawals.CoinReadsAllowance);
            foreach (var (burn, on) in exits) Voided(burn, on, buried: true);
            var request = await Mine(Request(busy.Uid, 0.0001M));

            for (var i = 1; i <= blocks; i++) // and, of 28, the block of the retry among them
            {
                await Apply(Tip + 1);
                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 0, 1 + BtcWithdrawals.CoinReadsAllowance + (others + 1) * (1 + few));
                if (i == 2) Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(request, busy.Uid).State);
            }

            Assert.InRange(exits.Count(e => Record(e.Burn).IsFailedRecord), Math.Min(blocks - 1, exits.Count), exits.Count);
            if (blocks < exits.Count) return;
            Assert.All(exits.SelectMany(e => e.On.Select(v => Part(e.Burn, v.Vault))), p => Assert.Equal(VaultWithdrawalState.Void, p.State));
            Assert.Equal(0, VBTCBridgeLockState.GetByLockId(large.LockId)!.UnlockedAmountSats);
        }

        /// <summary>
        /// Many exits, each on a vault of its own that spent just more than a few coins and all on the same one that spent a block's allowance, at the real budget.
        /// Each takes a block's allowance at its turn. The exits have a round of their own, so a request on another such vault waits two blocks at most, not for all of them.
        /// </summary>
        [Theory]
        [InlineData(40)]
        [InlineData(374)]
        public async Task ExitsThatShareAVaultThatSpentManyCoins_DoNotKeepARequestFromItsTurn(int many)
        {
            using var heights = TurnRules();
            const int few = BtcWithdrawals.FewCoins + 1;
            await Start();
            var busy = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(busy.Script, 5_000_000);
            await Mine(Request(busy.Uid, 0.001M, feeRate: 100)); // holds its only large coin
            Spent(busy.Uid, few, made: 60, sats: 20_000);
            var large = WatchedVaultWithALock(1M);
            BtcAttest19_EscapeTests.SeedCoins(large.Vault, BtcAttestStore.ScriptRowForVault(large.Vault)!.ScriptHex, many, _ => 100_000, tag: "held");
            var own = Enumerable.Range(0, many).Select(_ => WatchedVaultWithALock(1M)).ToList();
            foreach (var (vault, _) in own)
            {
                BtcAttest19_EscapeTests.SeedCoins(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, 1, _ => 100_000, tag: "held");
                Spent(vault, few);
            }
            Spent(large.Vault, BtcWithdrawals.CoinReadsAllowance, sats: 1_000_000); // its largest coin, too young to be spent: every search looks at it
            while ((Tip + 14) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
            var exits = own.Select(v => (Burn: NewBurn(), v.Vault, v.LockId)).ToList();
            foreach (var some in exits.Chunk(40)) await Apply(Tip + 1, some.Select(e => Exit(e.Burn, BtcDest, (large.LockId, large.Vault, 0.0003M), (e.LockId, e.Vault, 0.0003M))).ToArray());
            var meta = BtcAttestStore.GetMeta()!;
            meta.CoinTurnsAfter = BtcAttestStore.OrderTagOf(busy.Uid); // as if its vault had had its turn: it is the last in its round
            BtcAttestStore.SaveMeta(meta, placeOnly: true);
            int Fixed() => exits.Count(e => Part(e.Burn, e.Vault).State == VaultWithdrawalState.Pinned);
            var before = Fixed();
            var request = await Mine(Request(busy.Uid, 0.0001M));

            for (var i = 1; i <= 6; i++)
            {
                await Apply(Tip + 1);
                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 0, BtcWithdrawals.CoinReadsAllowance + 3 * (1 + few));
                if (i == 2) Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(request, busy.Uid).State);
            }

            Assert.InRange(Fixed(), before + 4, many - 1); // one in most blocks: they still wait for each other
        }

        /// <summary>Payments of <paramref name="vault"/> the chain has seen and no withdrawal is matched to: every row tried on the vault is compared with them first.</summary>
        private static void KeptPayments(string vault, int payments)
        {
            for (var i = 0; i < payments; i++)
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = Hash64(), SmartContractUID = vault, TxHex = "00", BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                    Inputs = new List<string> { Hash64() + ":0" }, InputSats = 2_000,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = "51", Sats = 1_000 } },
                });
        }

        /// <summary>
        /// Exits on one vault come due together, and the vault has so many kept payments that comparing the exits with them takes its share of a block. They are all fixed, or
        /// all failed when no coin can pay them, in a few blocks, and so is a request on the vault. With <paramref name="beside"/>, older exits are due too, each on a vault of
        /// its own and all on one that spent a block's allowance: the first of them takes the reads before the turns. The request and the exits that can be paid do not
        /// wait for them; an exit no coin can pay is failed before the turns, so after those older ones.
        /// </summary>
        [Theory]
        [InlineData(75, 75, false, 0)]
        [InlineData(60, 100, true, 0)]
        [InlineData(60, 100, false, 0)]
        [InlineData(75, 75, false, 60)]
        [InlineData(60, 100, true, 60)]
        public async Task ExitsDueOnAVaultWithKeptPayments_AreDecided_AndARequestOnItIsFixed(int due, int payments, bool payable, int beside)
        {
            using var heights = TurnRules();
            const int few = BtcWithdrawals.FewCoins + 1;
            await Start();
            var busy = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(busy.Script, 5_000_000);
            await Mine(Request(busy.Uid, 0.001M, feeRate: 100)); // holds its only large coin
            var id = Guid.NewGuid().ToString("N");
            Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VerifiedXCore.Models.Transaction { FromAddress = "xHolder", Hash = Hash64() }, busy.Uid, id, 1M, 100_000_000, "0xa"));
            var large = WatchedVaultWithALock(1M);
            var own = Enumerable.Range(0, beside).Select(_ => WatchedVaultWithALock(1M)).ToList();
            var older = own.Select(v => (Burn: NewBurn(), On: new[] { large, v })).ToList();
            if (beside > 0) await Apply(Tip + 1, older.Select(e => Exit(e.Burn, BtcDest, e.On.Select(v => (v.LockId, v.Vault, 0.0003M)).ToArray())).ToArray());
            var exits = Enumerable.Range(0, due).Select(_ => (Burn: NewBurn(), On: new[] { (Vault: busy.Uid, LockId: id) })).ToList();
            await Apply(Tip + 1, exits.Select(e => Exit(e.Burn, BtcDest, (id, busy.Uid, 0.0003M))).ToArray());
            foreach (var (burn, on) in older.Concat(exits)) Voided(burn, on, buried: false);
            await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 5);
            while ((Tip + 28) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
            foreach (var (vault, _) in own) Spent(vault, few);
            Spent(busy.Uid, few);
            Spent(large.Vault, BtcWithdrawals.CoinReadsAllowance);
            BtcAttest19_EscapeTests.SeedCoins(busy.Uid, BtcAttestStore.ScriptRowForVault(busy.Uid)!.ScriptHex, payable ? due + 20 : 1, _ => payable ? 200_000 : 15_000, tag: "free");
            KeptPayments(busy.Uid, payments);
            foreach (var (burn, on) in older.Concat(exits)) Voided(burn, on, buried: true);
            var request = await Mine(Request(busy.Uid, payable ? 0.0005M : 0.0001M, feeRate: 5));

            for (var i = 0; i < 6; i++) await Apply(Tip + 1);

            Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(request, busy.Uid).State);
            if (payable || beside == 0) Assert.All(exits, e => Assert.Equal(payable ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Void, Part(e.Burn, busy.Uid).State));
        }

        /// <summary>
        /// A paying exit's unpaid part, on a vault that spent many coins, is refunded by the block of the retry it is due in, with others' exits waiting on a vault that spent
        /// a few coins and on one that spent a block's allowance as without them.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheRefundOfAnUnpaidPart_IsNotHeldUpByOthersExits(bool others)
        {
            using var heights = TurnRules();
            await Start();
            var (paid, unpaid) = (WatchedVaultWithALock(), WatchedVaultWithALock());
            var (few, large) = (WatchedVaultWithALock(1M), WatchedVaultWithALock(1M));
            var burn = await AnExitOn(new[] { paid, unpaid });
            Paid(Part(burn, paid.Vault));
            await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS - 40);
            Spent(unpaid.Vault, BtcWithdrawals.FewCoins + 1);
            Spent(few.Vault, 1);
            Spent(large.Vault, BtcWithdrawals.CoinReadsAllowance);
            if (others)
            {
                await AnExitOn(new[] { few });
                await AnExitOn(new[] { few, large });
            }

            for (var look = 0; look < 2; look++) // the end of the window is past at the second
            {
                await AdvanceTo(Looks(Tip + 1));
                for (var i = 0; i < 6; i++) await Apply(Tip + 1);
            }

            Assert.Equal(VaultWithdrawalState.Void, Part(burn, unpaid.Vault).State);
        }
    }
}
