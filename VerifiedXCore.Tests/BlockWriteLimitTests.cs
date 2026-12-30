using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The count of what a block makes the nodes write (Services.BlockWriteLimit), from Globals.BlockWriteLimitHeight: what each kind
    /// of transaction counts for, a block over the limit is not valid, and a producer fills its block to it with room kept for
    /// recoveries, withdrawals and what the bridge pays out.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockWriteLimitTests : IDisposable
    {
        private const long Gate = 5_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLast = Globals.LastBlock;
        private readonly (long, long, long) _prior = (Globals.BlockWriteLimitHeight, Globals.BlockTransactionCapHeight, Globals.CoinsInValueOrderHeight);

        public BlockWriteLimitTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"writelimit_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Gate - 1 };
            (Globals.BlockWriteLimitHeight, Globals.BlockTransactionCapHeight, Globals.CoinsInValueOrderHeight) = (Gate, 1, 1);
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            (Globals.BlockWriteLimitHeight, Globals.BlockTransactionCapHeight, Globals.CoinsInValueOrderHeight) = _prior;
            Globals.LastBlock = _priorLast;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));

        private static int _made;
        private static Transaction Tx(TransactionType type, string from, object? data = null, long nonce = 0, string? to = null, decimal amount = 0M) => new()
        {
            Hash = $"t{++_made}", TransactionType = type, FromAddress = from, ToAddress = to ?? from, Nonce = nonce, Amount = amount, Timestamp = 1_700_000_000 + _made, TransactionRating = TransactionRating.A,
            Data = data == null ? null : data as string ?? JsonConvert.SerializeObject(data),
        };
        private static Transaction Pay(string from, long nonce = 0) => Tx(TransactionType.TX, from, nonce: nonce, to: "to" + from, amount: 1M);
        private static readonly Transaction Coinbase = new() { Hash = "coinbase", FromAddress = "Coinbase_BlkRwd", ToAddress = "R", TransactionType = TransactionType.TX };

        private static long UnitsOf(params Transaction[] txs) { var rows = new BlockWriteLimit.RowSizes(Gate); return txs.Sum(rows.UnitsOf); }
        private static bool Over(IEnumerable<Transaction> txs, long height = Gate) => LedgerIntegrityRules.OverTransactionCap(txs.Prepend(Coinbase).ToList(), height);

        // ── The tables ────────────────────────────────────────────────────────────────────────

        [Fact]
        public void EveryKindOfTransaction_HasItsPlaceInTheTable() =>
            Assert.Equal(Enum.GetValues<TransactionType>().OrderBy(t => t), BlockWriteLimit.Types.Keys.OrderBy(t => t));

        /// <summary>Every function a contract call or a sale is dispatched by, as the apply names them, has its own cost: a new one without counts as if it wrote hardly anything.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryFunctionTheApplyDispatches_HasItsPlaceInTheTable()
        {
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", "Data", "StateData.cs"));
            var from = source.IndexOf("case \"Mint()\":", StringComparison.Ordinal);
            var sales = source.IndexOf("tx.TransactionType == TransactionType.NFT_SALE", from, StringComparison.Ordinal);
            var end = source.IndexOf("tx.TransactionType == TransactionType.ADNR", sales, StringComparison.Ordinal);
            Assert.True(from > 0 && sales > from && end > sales);
            var dispatched = Regex.Matches(source[from..end], "case \"([A-Za-z0-9_]+\\(\\))\":").Select(m => m.Groups[1].Value).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();
            Assert.True(dispatched.Count > 20);
            Assert.Equal(dispatched, BlockWriteLimit.Functions.Keys.OrderBy(f => f, StringComparer.Ordinal));
        }

        /// <summary>Data nobody checked yet, of any shape: a count, never an exception, and the least of its kind at least.</summary>
        [Fact]
        public void WhateverItsDataHolds_ATransactionIsCounted()
        {
            var texts = new[]
            {
                null, "", " ", "null", "1", "\"x\"", "[]", "[1]", "[null]", "[[1]]", "{}", "{", "/* */", "/* */[{\"Function\":\"Burn()\"}]", "[{\"Function\":5,\"ContractUID\":7}]", "{\"Function\":{\"a\":1},\"ContractUID\":{\"b\":[2]},\"Hash\":[1]}",
                "{\"Events\":[1,null,\"a\",[2],{\"Spends\":3,\"TxHex\":[4]},{\"Spends\":[1],\"TxHex\":\"zz\"}],\"Headers\":{\"a\":1}}", "{\"Function\":\"CallBack()\",\"Hash\":\"" + new string('h', 5_000) + "\"}",
                "{\"Function\":\"TokenTransfer()\",\"ContractUID\":\"" + new string('u', 5_000) + "\",\"ToAddress\":{\"x\":1}}", "[{\"Function\":\"TokenTransfer()\",\"ToAddress\":12.5}]", new string('[', 60) + new string(']', 60), new string('[', 5_000),
                "{\"ContractUID\":null,\"ContractUID\":\"a\",\"SCUID\":\"\\u0000\"}", "{\"Inputs\":[1,2,3],\"Votes\":[[],{}]}",
            };
            foreach (var type in Enum.GetValues<TransactionType>())
                foreach (var data in texts)
                    foreach (var from in new[] { "Rsender", "xRBXsender", null, "", new string('a', 5_000) })
                    {
                        var tx = Tx(type, "x", data);
                        (tx.FromAddress, tx.ToAddress) = (from!, from!);
                        Assert.InRange(UnitsOf(tx), 0, 10_000);
                        Assert.InRange(UnitsOf(tx, tx), 0, 20_000);
                        LedgerIntegrityRules.OverTransactionCap(new List<Transaction> { tx, tx }, Gate);
                        BlockWriteLimit.Within(new List<Transaction> { tx, tx }, Gate);
                        BlockWriteLimit.WithinPool(new List<Transaction> { tx, tx }, Gate);
                    }
        }

        // ── The size of what is there ─────────────────────────────────────────────────────────

        private static List<TokenAccount> Tokens(int count, string name = "T") => Enumerable.Range(0, count).Select(i => TokenAccount.CreateTokenAccount($"{i:x32}:1700000000", name, "T", 1M, 2, 1)).ToList();

        [Fact]
        public void ALargeRow_CountsForMore_AndForWhatTheBlockAddsToIt()
        {
            var accounts = StateData.GetAccountStateTrei();
            accounts.InsertSafe(new AccountStateTrei { Key = "full", Balance = 1M, Nonce = 0, TokenAccounts = Tokens(1_000) });
            Assert.Equal(2, UnitsOf(Tx(TransactionType.TX, "a", to: "b")));
            var each = 1_000 / BlockWriteLimit.LargeRowEntries;
            Assert.InRange(UnitsOf(Tx(TransactionType.TX, "a", to: "full")), 2 + each, 2 + each + 10);
            Assert.InRange(UnitsOf(Tx(TransactionType.TX, "full", to: "full")), 2 * (1 + each), 2 * (1 + each + 10));

            const string uid = "00000000000000000000000000000001:1700000000";
            object Topic(int size) => new[] { new { Function = "TokenVoteTopicCreate()", ContractUID = uid, FromAddress = "a", TokenVoteTopic = new { TopicDescription = new string('d', size) } } };
            SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "a", ContractData = new string('c', BlockWriteLimit.LargeRowBytes * 5), Nonce = 0, TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = "a" } });
            var pause = Tx(TransactionType.FTKN_TX, "a", new[] { new { Function = "TokenPause()", ContractUID = uid, FromAddress = "a", Pause = true } });
            Assert.Equal(1 + BlockWriteLimit.ContractRow + 5, UnitsOf(pause));
            // Twenty topics later in the same block the row holds them too.
            var topics = Enumerable.Range(0, 100).Select(i => Tx(TransactionType.FTKN_TX, "a", Topic(1_200), i)).ToArray();
            var rows = new BlockWriteLimit.RowSizes(Gate);
            var (first, last) = (rows.UnitsOf(topics[0]), topics.Skip(1).Select(rows.UnitsOf).ToList()[^1]);
            Assert.Equal(1 + BlockWriteLimit.ContractRow + 5, first);
            Assert.InRange(last, first + 5, first + 9);
            // Counted from the texts, so alike on every node, however its database lays the row out.
            Assert.Equal(UnitsOf(pause), UnitsOf(Tx(TransactionType.SC_TX, "a", pause.Data)));
        }

        [Fact]
        public void AVaultsBurn_CountsItsHolders()
        {
            const string uid = "00000000000000000000000000000002:1700000000";
            SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "a", ContractData = "x", Nonce = 0, LedgerMoved = true, LedgerHolders = 1_234 });
            Assert.Equal(1 + 4 + BlockWriteLimit.ContractRow + 1_234, UnitsOf(Tx(TransactionType.NFT_BURN, "a", new[] { new { Function = "Burn()", ContractUID = uid } })));
        }

        // ── A block ───────────────────────────────────────────────────────────────────────────

        [Fact]
        public void AFullBlockOfPayments_IsTheLimit_AndOneWithMoreIsRefusedFromTheHeight()
        {
            var full = Enumerable.Range(0, Globals.MaxTransactionsPerBlock - 1).Select(i => Pay("p" + i)).ToList();
            Assert.Equal(BlockWriteLimit.MaxUnits - 2, UnitsOf(full.ToArray()));                      // (the block's own reward is the last)
            Assert.False(Over(full));
            // As many, one of them a transfer over 25 vaults.
            var more = full.Skip(1).Append(Vaults("v", 25)).ToList();
            Assert.True(Over(more));
            Assert.False(Over(more, Gate - 1));
            Assert.False(Over(more.Skip(75).ToList()));                                               // two units each make room for it
        }

        private static Transaction Vaults(string from, int vaults, long nonce = 0) => Tx(TransactionType.VBTC_V2_TRANSFER, from,
            new { Function = VBTCService.MultiTransferFunction, Inputs = Enumerable.Range(0, vaults).Select(v => new { SCUID = $"{v:x32}:1700000000", Amount = 0.001M }) }, nonce, to: "to" + from);

        /// <summary>One alone is valid whatever it writes: its own rules allow it, and no block would ever take it.</summary>
        [Fact]
        public void OneTransactionAlone_IsNeverTooMany()
        {
            const string uid = "00000000000000000000000000000003:1700000000";
            SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "a", ContractData = "x", Nonce = 0, LedgerMoved = true, LedgerHolders = 10_000 });
            var burn = Tx(TransactionType.NFT_BURN, "a", new[] { new { Function = "Burn()", ContractUID = uid } });
            Assert.False(Over(new[] { burn }));
            Assert.True(Over(new[] { burn, Pay("p") }));
            var kept = BlockWriteLimit.Within(new List<Transaction> { burn, Pay("a", 1) }, Gate);      // its sender's next waits with nobody else there
            Assert.Same(burn, Assert.Single(kept));
            Assert.Single(BlockWriteLimit.Within(new List<Transaction> { Vaults("v", 25), burn }, Gate), t => t.TransactionType == TransactionType.VBTC_V2_TRANSFER);
        }

        private static Transaction LargestReport() => Tx(TransactionType.VBTC_V2_BTC_REPORT, "Bitcoin", new { Headers = new string[144], Events = Enumerable.Range(0, 2_000).Select(_ => new { TxHex = new string('a', 120), Spends = new[] { 0 } }) });

        /// <summary>What the validators report is counted and never refused for it; everybody else's has half of the block at least.</summary>
        [Fact]
        public void WhatTheChainMakesItself_IsNeverTooMany_AndLeavesHalfTheBlock()
        {
            var report = LargestReport();
            Assert.True(UnitsOf(report) > BlockWriteLimit.MaxUnits);
            Assert.False(Over(new[] { report, Tx(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, "v") }));
            var half = Enumerable.Range(0, BlockWriteLimit.MaxUnits / 4).Select(i => Pay("p" + i)).ToList();
            Assert.False(Over(half.Prepend(report)));
            Assert.True(Over(half.Append(Pay("q")).Prepend(report)));
            Assert.Equal(half.Count + 1, BlockWriteLimit.Within(half.Append(Pay("q")).Append(Pay("r")).Prepend(report).ToList(), Gate).Count);
        }

        // ── What a producer takes ─────────────────────────────────────────────────────────────

        private static List<Transaction> Produced(IEnumerable<Transaction> pool)
        {
            var sized = MempoolSizeUtility.SizeMempoolDown(pool.ToList());
            var kept = LedgerIntegrityRules.WithinTransactionCap(sized.OrderBy(t => t.Nonce).ToList(), 1, Gate);
            Assert.False(Over(kept));                                                                 // what a producer takes, a validator does
            foreach (var own in kept.GroupBy(t => t.FromAddress))                                     // and no sender's later one without the earlier
                Assert.Equal(Enumerable.Range(0, own.Count()).Select(n => (long)n), own.Select(t => t.Nonce).OrderBy(n => n));
            return kept;
        }

        private static Transaction Recovery(string reserve) => Tx(TransactionType.RESERVE, reserve, new { Function = "Recover()", RecoveryAddress = "R", RecoverySigScript = "s" }, to: "Reserve_Base");
        private static Transaction Withdrawal(string from, long nonce = 0) => Tx(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, from, new { Function = "VBTCWithdrawalRequest()", ContractUID = "v:1", Amount = 0.01M }, nonce);
        private static Transaction PoolUnlock(string caster, long nonce = 0) => Tx(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, caster, new { Function = "VBTCBridgePoolUnlock()", Allocations = Enumerable.Range(0, 5).Select(l => new { LockId = $"l{l}", SmartContractUID = "v:1", UnlockAmount = 0.01M }) }, nonce);
        private static Transaction Exit(string caster, long nonce = 0) => Tx(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, caster, new { Function = "VBTCBridgeExitToBTC()", Allocations = new[] { new { LockId = "l1", SmartContractUID = "v:1", UnlockAmount = 0.01M } } }, nonce);

        /// <summary>However many dear calls wait, sent first and by however many senders, a recovery, a withdrawal and the bridge's are in the next block.</summary>
        [Fact]
        public void APoolFullOfDearCalls_HoldsBackNoRecovery_NoWithdrawal_AndNoExit()
        {
            var flood = Enumerable.Range(0, 400).SelectMany(s => Enumerable.Range(0, 3).Select(n => Vaults("flood" + s, 25, n))).ToList();
            var matter = new[] { Recovery("xRBXa"), Withdrawal("w1"), Withdrawal("w2"), PoolUnlock("caster"), Exit("caster2") };
            for (var round = 0; round < 3; round++)
            {
                var kept = Produced(flood.Concat(matter));
                Assert.All(matter, tx => Assert.Contains(tx, kept));
                Assert.InRange(UnitsOf(kept.ToArray()), BlockWriteLimit.MaxUnits - 151, BlockWriteLimit.MaxUnits);
                // One of each sender's before a second of any.
                Assert.Equal(kept.Count(flood.Contains), kept.Where(flood.Contains).Select(t => t.FromAddress).Distinct().Count());
            }
        }

        /// <summary>Nor does it hold back the payments beside it: a half of what is left is kept for small calls.</summary>
        [Fact]
        public void APoolFullOfDearCalls_HoldsBackNoPayment()
        {
            var flood = Enumerable.Range(0, 3_000).Select(s => Vaults("flood" + s, 25)).ToList();
            var payments = Enumerable.Range(0, 1_400).Select(i => Pay("p" + i)).ToList();
            var kept = Produced(flood.Concat(payments));
            Assert.All(payments, tx => Assert.Contains(tx, kept));
            Assert.InRange(kept.Count(flood.Contains), 15, 21);                                                          // and the dear ones have what is left
        }

        /// <summary>
        /// Nor do payments that carry no text but write a large row, to an account of many tokens: they wait their turn with the dear calls, one
        /// of every sender's after the other, and what a sender sent after one comes after it.
        /// </summary>
        [Theory]
        [InlineData(Globals.MaxTransactionsPerBlock, 0)]
        [InlineData(Globals.MaxTransactionsPerBlock, 40)]
        [InlineData(8_500, 0)]                                                                                           // as many as wait at most, with the rest
        public void APoolFullOfPaymentsThatWriteALargeRow_HoldsBackNoOtherPayment(int large, int dearCalls)
        {
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "full", Balance = 1M, Nonce = 0, TokenAccounts = Tokens(1_000) });
            var flood = Enumerable.Range(0, large).Select(s => Tx(TransactionType.TX, "flood" + s, to: "full")).ToList();
            var each = UnitsOf(flood[0]);
            Assert.InRange(each, BlockWriteLimit.UnitsOfASmallCall + 1, 30);
            var payments = Enumerable.Range(0, 1_400).Select(i => Pay("p" + i)).ToList();
            var after = Enumerable.Range(0, 100).Select(s => Pay("flood" + s, 1)).ToList();
            var dear = Enumerable.Range(0, dearCalls).Select(s => Vaults("dear" + s, 25)).ToList();
            var kept = Produced(flood.Concat(payments).Concat(after).Concat(dear));
            Assert.All(payments, tx => Assert.Contains(tx, kept));
            Assert.InRange(UnitsOf(kept.ToArray()), BlockWriteLimit.MaxUnits - 151, BlockWriteLimit.MaxUnits);
            if (dearCalls == 0) Assert.InRange(kept.Count(flood.Contains), 3_200 / each - 12, 3_200 / each);
            else Assert.InRange(kept.Count(flood.Contains), 50, 3_200 / each);                       // and those of the dear calls whose turn is drawn
        }

        /// <summary>
        /// Recoveries by the thousand, which cost next to nothing, hold back neither one that matters for long nor what the bridge pays out:
        /// each is a few rows, whatever its reserve holds, and the bridge's have a part of their own.
        /// </summary>
        [Fact]
        public void APoolFullOfRecoveries_HoldsBackNoOtherRecoveryForLong_AndNothingOfTheBridges()
        {
            var flood = Enumerable.Range(0, 1_000).Select(i => Recovery("xRBXf" + i)).ToList();
            var payments = Enumerable.Range(0, 3_000).Select(i => Pay("p" + i)).ToList();
            var bridges = new[] { PoolUnlock("caster"), Exit("caster2") };
            var kept = Produced(flood.Concat(payments).Concat(bridges));
            Assert.All(bridges, tx => Assert.Contains(tx, kept));
            Assert.InRange(kept.Count(flood.Contains), 300, 310);                                                        // all of them within four blocks
            Assert.InRange(kept.Count(payments.Contains), 2_000, 2_300);
        }

        /// <summary>A Recover() is good for ten minutes, a CallBack() for an hour: hundreds of these, each of a payment to an account of many tokens, hold back no Recover() for even a block, one of a reserve with as many tokens either.</summary>
        [Fact]
        public void APoolFullOfCallBacks_HoldsBackNoRecovery()
        {
            foreach (var key in new[] { "full", "xRBXowner" }) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = 1M, Nonce = 0, TokenAccounts = Tokens(1_000), RecoveryAccount = "Rowner" });
            ReserveTransactions.GetReserveTransactionsDb()!.InsertBulk(Enumerable.Range(0, 400).Select(i => new ReserveTransactions
            {
                Hash = "payment" + i, FromAddress = "xRBXc" + i, ToAddress = "full", TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, Height = 1,
            }));
            var calls = Enumerable.Range(0, 400).Select(i => Tx(TransactionType.RESERVE, "xRBXc" + i, new { Function = "CallBack()", Hash = "payment" + i }, to: "Reserve_Base")).ToList();
            var flood = Enumerable.Range(0, 400).Select(s => Vaults("flood" + s, 25)).ToList();
            var recovery = Recovery("xRBXowner");
            for (var height = Gate; height < Gate + 20; height++)
            {
                var block = BlockWriteLimit.Within(calls.Concat(flood).Append(recovery).ToList(), height);
                Assert.Contains(recovery, block);
                Assert.InRange(block.Count(calls.Contains), 50, 399);
            }
        }

        /// <summary>
        /// Of a hundred reserves waits a call each as dear as they get, all of one kind, in a pool full of dear calls: a call of the other kind, the dearest too, is in every second block at least, and as dear as most are, in every one.
        /// </summary>
        [Theory]
        [InlineData(true, true, 10)]
        [InlineData(true, false, 20)]
        [InlineData(false, true, 10)]
        [InlineData(false, false, 20)]
        public void NeitherKindOfAReservesCalls_HoldsUpTheOther(bool recover, bool dearest, int least)
        {
            foreach (var key in Enumerable.Range(0, 100).Select(i => "xRBXc" + i).Append("xRBXowner"))
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = 1M, Nonce = 0, TokenAccounts = Tokens(1_000, new string('n', dearest ? 700 : 1)), RecoveryAccount = "full" });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "full", Balance = 1M, Nonce = 0, TokenAccounts = Tokens(1_000, new string('n', dearest ? 700 : 1)) });
            SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = "large:1", MinterAddress = "m", OwnerAddress = "o", ContractData = new string('c', dearest ? 14_000_000 : 3_000_000) });
            Transaction Back(string reserve)
            {
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(new ReserveTransactions
                {
                    Hash = "of" + reserve, FromAddress = reserve, ToAddress = "R", TransactionType = TransactionType.NFT_TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, Height = 1,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = "large:1", ToAddress = "R" } }),
                });
                return Tx(TransactionType.RESERVE, reserve, new { Function = "CallBack()", Hash = "of" + reserve }, to: "Reserve_Base");
            }
            var others = Enumerable.Range(0, 100).Select(i => recover ? Back("xRBXc" + i) : Recovery("xRBXc" + i)).ToList();
            var owners = recover ? Recovery("xRBXowner") : Back("xRBXowner");
            var flood = Enumerable.Range(0, 400).Select(s => Vaults("flood" + s, 25)).ToList();
            var pool = others.Append(owners).Concat(flood).Append(LargestReport()).ToList();              // half of a block is left for them all
            Assert.Equal((UnitsOf(others[0]), UnitsOf(owners), dearest), (UnitsOf(others[0]), UnitsOf(owners), UnitsOf(others[0], owners) > BlockWriteLimit.KeptForReserveCalls)); // the two do not fit together
            var with = Enumerable.Range(0, 20).Count(i => BlockWriteLimit.WithinPool(pool, Gate + i).Contains(owners));
            Assert.InRange(with, least, 20);
        }

        /// <summary>
        /// What was sent before a reserve's calls, by the reserve itself, by others and by validators before their signs of life, has no part of the room kept for the calls: the owner's
        /// Recover() is in every block, and without one its first CallBack().
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void WhatWasSentBefore_HoldsUpNoCallOfAReserve(bool recover)
        {
            var keys = Enumerable.Range(0, 40).Select(i => "xRBXc" + i).Concat(Enumerable.Range(0, 40).Select(i => "validator" + i)).Append("xRBXowner").Append("full");
            foreach (var key in keys) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = 1M, Nonce = 0, TokenAccounts = Tokens(1_000), RecoveryAccount = "full" });
            ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(new ReserveTransactions { Hash = "payment", FromAddress = "xRBXowner", ToAddress = "full", TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, Height = 1 });
            Transaction Back(string reserve, long nonce) => Tx(TransactionType.RESERVE, reserve, new { Function = "CallBack()", Hash = "payment" }, nonce, "Reserve_Base");
            List<Transaction> After(string sender, Transaction last) => Enumerable.Range(0, 2).Select(n => Tx(TransactionType.TX, sender, nonce: n, to: "full")).Append(last).ToList();
            var others = Enumerable.Range(0, 40).SelectMany(i => After("validator" + i, Tx(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, "validator" + i, nonce: 2))).ToList();
            others.AddRange(Enumerable.Range(0, 3).SelectMany(i => After("xRBXc" + i, Back("xRBXc" + i, 2))));                          // their own calls have a turn each
            var own = Enumerable.Range(0, 200).Select(n => Back("xRBXowner", 2 + n)).ToList();
            var pool = others.Concat(After("xRBXowner", own[0])).Concat(own.Skip(1)).Concat(Enumerable.Range(0, 400).Select(s => Vaults("flood" + s, 25))).ToList();
            var first = recover ? Tx(TransactionType.RESERVE, "xRBXowner", Recovery("xRBXowner").Data, 500, "Reserve_Base") : own[0];
            if (recover) pool.Add(first);
            for (var height = Gate; height < Gate + 20; height++)
            {
                Assert.Contains(first, BlockWriteLimit.WithinPool(pool, height));
                Assert.Contains(first, BlockWriteLimit.Within(pool.OrderBy(t => t.Nonce).ToList(), height));
            }
        }

        /// <summary>
        /// A validator that finds a reserve's call left out of a block says whether it had room (ReserveCallsLeftOut.HadRoom), and an honest producer is never charged: whatever
        /// waits beside the call, whoever's turn is drawn first, and whatever the owner's own others cost, a block it is not in was too full by that count. And one without the like is not too full.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void ACallThatAProducerHadNoRoomFor_WasNotLeftOut(bool recover, bool dearOnesOfItsOwn)
        {
            var rng = new Random(1_189);
            var (accounts, contracts, pending) = (new List<AccountStateTrei>(), new List<SmartContractStateTrei>(), new List<ReserveTransactions>());
            string Account(int tokens, string prefix = "R", string? recovery = null, string name = "T")
            {
                accounts.Add(new AccountStateTrei { Key = prefix + "acct" + accounts.Count, Balance = 100M, StateRoot = "r", RecoveryAccount = recovery, TokenAccounts = Tokens(tokens, name) });
                return accounts[^1].Key;
            }
            var payees = new[] { Account(0), Account(300), Account(1_000), Account(1_000, name: new string('n', 700)) };
            var large = new SmartContractStateTrei { SmartContractUID = "large:1", MinterAddress = "m", OwnerAddress = "o", ContractData = new string('c', 15_000_000) };
            if (dearOnesOfItsOwn) contracts.Add(large);
            Transaction Back(string reserve, long nonce, bool ofTheLarge = false)
            {
                var hash = "payment" + pending.Count;
                pending.Add(new ReserveTransactions { Hash = hash, FromAddress = reserve, ToAddress = payees[rng.Next(payees.Length)], TransactionType = ofTheLarge ? TransactionType.NFT_TX : TransactionType.TX,
                    Data = ofTheLarge ? JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = "large:1", ToAddress = "R" } }) : null, ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = 1, UnlockTime = 1, Timestamp = 1, Height = 1 });
                return Tx(TransactionType.RESERVE, reserve, new { Function = "CallBack()", Hash = hash }, nonce, "Reserve_Base");
            }
            var owner = Account(rng.Next(2) * 1_000, "xRBX", Account(0));
            var own = !recover && dearOnesOfItsOwn ? new[] { Back(owner, 0, ofTheLarge: true) } : Array.Empty<Transaction>();
            var call = recover ? Recovery(owner) : Back(owner, own.Length);
            var shared = Account(0);
            var others = Enumerable.Range(0, 60).Select(i => Account(rng.Next(3) * 500, "xRBX", i % 2 == 0 ? shared : Account(1_000)))
                .Select((r, i) => recover && i < 40 || i % 5 == 0 ? Recovery(r) : Back(r, 0)).ToList();
            StateData.GetAccountStateTrei().InsertBulk(accounts);
            SmartContractStateTrei.GetSCST()!.InsertBulk(contracts);
            ReserveTransactions.GetReserveTransactionsDb()!.InsertBulk(pending);
            Assert.All(own, dear => Assert.InRange(UnitsOf(dear), BlockWriteLimit.UnitsOfASmallCall, BlockWriteLimit.MostOfACallBack));
            Assert.All(others.Append(call).Where(t => t.Data.Contains("Recover()")), r => Assert.InRange(UnitsOf(r), 5, BlockWriteLimit.MostOfARecover));
            var full = Account(1_000);
            StateData.GetAccountStateTrei().InsertSafe(accounts[^1]);
            var flood = Enumerable.Range(0, 400).Select(s => Vaults("flood" + s, 25))                 // and nothing is left of the block beside
                .Concat(others.Take(20).Select(t => t.FromAddress).Concat(Enumerable.Range(0, 20).Select(i => "validator" + i)).SelectMany(s => new[] { Tx(TransactionType.TX, s, nonce: -2, to: full), Tx(TransactionType.TX, s, nonce: -1, to: full) }))
                .Concat(Enumerable.Range(0, 20).Select(i => Tx(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, "validator" + i))).ToList();
            var report = LargestReport();

            var (without, spared) = (0, 0);
            const int Heights = 60;
            for (var height = Gate; height < Gate + Heights; height++)
            {
                var beside = others.OrderBy(_ => rng.Next()).Take(rng.Next(dearOnesOfItsOwn ? 6 : others.Count + 1)).ToList();
                var block = BlockWriteLimit.Within(own.Append(call).Concat(beside).Concat(flood).Append(report).OrderBy(t => t.Nonce).ToList(), height);
                Assert.False(BlockWriteLimit.Over(block, height));
                var hadRoom = ReserveCallsLeftOut.HadRoom(call, ReserveCallsLeftOut.TakenUp(block.Where(t => t.TransactionType == TransactionType.RESERVE).ToList(), height));
                if (!block.Contains(call)) { without++; Assert.False(hadRoom, $"{beside.Count} beside it"); }
                else if (hadRoom) spared++;
            }
            Assert.InRange(without, 5, Heights - 5);
            Assert.InRange(spared, dearOnesOfItsOwn ? 0 : 1, Heights);                                 // the dear one carried says that there was no room for more
            Assert.True(ReserveCallsLeftOut.HadRoom(call, ReserveCallsLeftOut.TakenUp(new List<Transaction>(), Gate)));
        }

        /// <summary>Recoveries to one address, whose row takes the tokens of each and is written whole each time: every one counts for what those before it left there, to the most an account holds.</summary>
        [Fact]
        public void RecoveriesToOneAddress_CountForItsRowAsItGrows()
        {
            StateData.GetAccountStateTrei().InsertBulk(Enumerable.Range(0, 40).Select(i => new AccountStateTrei
            {
                Key = "xRBXone" + i, Balance = 1M, StateRoot = "r", RecoveryAccount = "Rone",
                TokenAccounts = Enumerable.Range(0, 60).Select(t => TokenAccount.CreateTokenAccount($"{i:x16}{t:x16}:1", "Token", "TK", 1M, 2, 1)).ToList(),
            }));
            var rows = new BlockWriteLimit.RowSizes(Gate);
            var units = Enumerable.Range(0, 40).Select(i => rows.UnitsOf(Recovery("xRBXone" + i))).ToList();
            Assert.Equal(5, units[0]);
            Assert.Equal(units.OrderBy(u => u), units);
            Assert.InRange(units[19], 5 + LedgerIntegrityRules.MaxTokenAccounts / BlockWriteLimit.LargeRowEntries, 40);
            Assert.InRange(units[39], units[19], 5 + LedgerIntegrityRules.MaxTokenAccounts / BlockWriteLimit.LargeRowEntries + LedgerIntegrityRules.MaxTokenAccountTextChars / BlockWriteLimit.LargeRowBytes);
        }

        /// <summary>
        /// A producer counts all it has chosen and then leaves some out: those left count for no more without them, or its block would be
        /// refused, by itself too. Here with recoveries to one address, whose row is full by the number of its tokens or by their text.
        /// </summary>
        [Fact]
        public void WhatAProducerTakes_IsNeverOverTheLimit_WhicheverItLeavesOut()
        {
            AccountStateTrei Reserve(string key, int tokens, int name) => new()
            {
                Key = key, Balance = 1M, StateRoot = "r", RecoveryAccount = "Rall",
                TokenAccounts = Enumerable.Range(0, tokens).Select(t => TokenAccount.CreateTokenAccount($"{key.Length:x16}{t:x16}:1", new string('n', name), "T", 1M, 2, 1)).ToList(),
            };
            var reserves = new[] { Reserve("xRBXshort", 1_000, 1), Reserve("xRBXlongnames", 1_000, 64), Reserve("xRBXsome", 300, 30) }.Concat(Enumerable.Range(0, 900).Select(i => Reserve("xRBXe" + i, 0, 0))).ToList();
            StateData.GetAccountStateTrei().InsertBulk(reserves);
            var over = 0;
            foreach (var shift in Enumerable.Range(0, 40))
            {
                var chosen = reserves.Select(r => Recovery(r.Key)).ToList();
                Assert.True(Over(chosen));
                var kept = BlockWriteLimit.Within(chosen, Gate + shift);
                Assert.InRange(kept.Count, 100, chosen.Count - 1);
                if (Over(kept)) over++;
            }
            Assert.Equal(0, over);
        }

        /// <summary>A block takes one report of the Bitcoin chain: others that wait beside it take no room from what everybody sends.</summary>
        [Fact]
        public void ReportsThatWait_TakeTheRoomOfOne()
        {
            var reports = Enumerable.Range(0, 5).Select(i => Tx(TransactionType.VBTC_V2_BTC_REPORT, "Validators_Base", new { Headers = Enumerable.Repeat("h", 400), Events = Array.Empty<object>() })).ToList();
            Assert.Equal(410, UnitsOf(reports[0]));
            var payments = Enumerable.Range(0, 3_000).Select(i => Pay("p" + i)).ToList();
            Assert.Equal((BlockWriteLimit.MaxUnits - 410) / 2, BlockWriteLimit.WithinPool(reports.Concat(payments).ToList(), Gate).Count(payments.Contains));
        }

        /// <summary>Nor do many withdrawals or recoveries, which have the room of a quarter each kept and take more only where nothing else waits.</summary>
        [Fact]
        public void NoneOfThem_KeepsTheOthersOut()
        {
            var recoveries = Enumerable.Range(0, 1_300).Select(i => Recovery("xRBX" + i)).ToList();
            var each = UnitsOf(recoveries[0]);
            Assert.Equal(5, each);
            var withdrawals = Enumerable.Range(0, 100).Select(i => Withdrawal("w" + i)).ToList();
            var others = Enumerable.Range(0, 2_500).Select(i => Pay("p" + i)).ToList();
            var all = Produced(recoveries.Concat(withdrawals).Concat(others));
            Assert.Equal(BlockWriteLimit.MaxUnits / 4 / each, all.Count(recoveries.Contains));
            Assert.Equal(100, all.Count(withdrawals.Contains));
            Assert.InRange(UnitsOf(all.ToArray()), BlockWriteLimit.MaxUnits - 1, BlockWriteLimit.MaxUnits);                 // what they leave, payments take
            // With nothing else there, they have the block.
            Assert.Equal(BlockWriteLimit.MaxUnits / each, Produced(recoveries).Count);
        }

        /// <summary>A sender's few before a withdrawal go with it; and what does not fit leaves room for a smaller one after it.</summary>
        [Fact]
        public void AWithdrawalBehindItsSendersOtherCalls_IsTaken_AndARoomIsFilled()
        {
            var flood = Enumerable.Range(0, 200).Select(s => Vaults("flood" + s, 25)).ToList();
            var own = new[] { Pay("w", 0), Vaults("w", 5, 1), Withdrawal("w", 2) };
            var kept = Produced(flood.Concat(own));
            Assert.All(own, tx => Assert.Contains(tx, kept));
            var small = Enumerable.Range(0, 60).Select(i => Pay("s" + i)).ToList();
            kept = Produced(flood.Concat(small));
            Assert.Equal((60, 38), (kept.Count(small.Contains), kept.Count(flood.Contains)));                         // 38 of the dear ones, of 151 each, beside them
        }

        [Fact]
        public void BelowTheHeight_TheProducerTakesAsBefore()
        {
            var pool = Enumerable.Range(0, 100).Select(s => Vaults("flood" + s, 25)).ToList();
            Assert.Same(pool, BlockWriteLimit.Within(pool, Gate - 1));
            Assert.Same(pool, BlockWriteLimit.WithinPool(pool, Gate - 1));
            Assert.Equal(100, LedgerIntegrityRules.WithinTransactionCap(pool, 1, Gate - 1).Count);
        }
    }

    /// <summary>A whole signed block over the limit, by the node's own block validation.</summary>
    [Collection("DbContextSequential")]
    public class BlockWriteLimitWholeBlockTests : MembershipChainTestBase
    {
        /// <summary>It is refused before a signature of its transactions is checked, by the check before signing and as it is committed; below the height it goes on to them.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async System.Threading.Tasks.Task ABlockOverTheLimit_IsRefusedBeforeItsSignaturesAreChecked(bool rule)
        {
            var prior = Globals.BlockWriteLimitHeight;
            try
            {
                await Start();
                Globals.BlockWriteLimitHeight = rule ? Tip + 1 : Tip + 2;
                var heavy = Enumerable.Range(0, 45).Select(i =>
                {
                    var tx = new Transaction
                    {
                        Timestamp = TimeUtil.GetTime(), FromAddress = Casters[0].Address, ToAddress = Casters[1].Address, Amount = 0M, Nonce = i, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                        Data = JsonConvert.SerializeObject(new { Function = VBTCService.MultiTransferFunction, FromAddress = Casters[0].Address, ToAddress = Casters[1].Address, Inputs = Enumerable.Range(0, 25).Select(v => new { SCUID = $"{v:x32}:1700000000", Amount = 0.001M }) }),
                    };
                    tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, Casters[0].Key, Casters[0].Pub);
                    return tx;
                }).ToArray();
                var block = NextBlock(null, null, heavy);
                foreach (var check in new Func<System.Threading.Tasks.Task<bool>>[] { () => ConsensusCertificateHelper.TakesAtTip(Relayed(block)), () => BlockValidatorService.ValidateBlock(Relayed(block), false) })
                {
                    var since = DateTime.UtcNow.AddMilliseconds(-1);
                    var (taken, _) = await CountingChecks(check);
                    Assert.False(taken);
                    Assert.Equal(rule, StepsSince(since).Any(s => s.Contains("transactionCap")));
                }
            }
            finally { Globals.BlockWriteLimitHeight = prior; }
        }

        /// <summary>A recovery ends in a block after the Recover()'s: the contracts it handed over then leave the wallet that holds the reserve.</summary>
        [Fact]
        public async System.Threading.Tasks.Task ARecoveryThatEndsInABlock_TakesItsContractsOutOfTheReservesWallet()
        {
            const string reserve = "xRBXreserveA11111111111111111111AA", recovery = "RrecoveryA1111111111111111111111AA", uid = "000000000000000000000000000000aa:1700000000";
            var prior = Globals.BlockWriteLimitHeight;
            try
            {
                await Start();
                Globals.BlockWriteLimitHeight = Tip;
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 1M, Nonce = 0, RecoveryAccount = recovery, StateRoot = "" });
                SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = reserve, ContractData = "x", Nonce = 0 });
                new ReserveRecovery { Id = ReserveRecovery.IdOf(reserve), Reserve = reserve, Recovery = recovery, Height = Tip, Timestamp = Globals.LastBlock.Timestamp, Open = true, Drawn = new string('a', 64) }.Save();
                ReserveAccount.GetReserveAccountsDb()!.InsertSafe(new ReserveAccount { Address = reserve, PublicKey = "p", EncryptedDecryptKey = "k" });
                SmartContractMain.SmartContractData.GetSCs().InsertSafe(new SmartContractMain { SmartContractUID = uid, Name = "one", Description = "d", MinterAddress = reserve, IsPublished = true });
                Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid));

                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Casters.Take(4), null)), false));
                Assert.Null(ReserveRecovery.OpenOf(reserve));
                Assert.Equal(recovery, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress);
                Assert.True(System.Threading.SpinWait.SpinUntil(() => SmartContractMain.SmartContractData.GetSmartContract(uid) == null, TimeSpan.FromSeconds(10)), "the reserve's wallet still has it");
            }
            finally { Globals.BlockWriteLimitHeight = prior; }
        }
    }
}
