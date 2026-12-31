using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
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
    /// From Globals.BlockWriteLimitHeight a Recover() moves what a reserve holds over the blocks after its own. Whole blocks through the
    /// node's own apply and settlement: it ends where one that moves everything in its own block ended, no block moves more
    /// than its share, and a rebuild from the blocks, a restore from a snapshot taken on the way and a rewind come to the same rows.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class ReserveRecoveryInTurnTests : IDisposable
    {
        private const long Rule = 28, Sends = 26, Recovers = 30, Time = 1_800_000_000, BlockTime = 12;
        private const string Reserve = "xRBXreserveA11111111111111111111AA", Recovery = "RrecoveryA1111111111111111111111AA";
        private const string Second = "xRBXreserveB11111111111111111111BB", SecondRecovery = "RrecoveryB1111111111111111111111BB";
        private const string Payee = "RpayeeA111111111111111111111111111", Else = "RsomeoneElse1111111111111111111111";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLast = Globals.LastBlock;
        private readonly long _priorApplied = StateData.StateAppliedThrough;
        private readonly long _priorSettlement = Globals.ReserveSettlementHeight;
        private readonly (long, long, long, long, long, long, long, long, long) _prior = Heights;
        private readonly List<Block> _blocks = new();
        private Action _seed = () => { };

        private static (long, long, long, long, long, long, long, long, long) Heights
        {
            get => (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight,
                Globals.RecoveryTokensNamedHeight, Globals.VaultLedgerHeight, Globals.BlockWriteLimitHeight, Globals.ValidatorBondHeight);
            set => (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight,
                Globals.RecoveryTokensNamedHeight, Globals.VaultLedgerHeight, Globals.BlockWriteLimitHeight, Globals.ValidatorBondHeight) = value;
        }

        public ReserveRecoveryInTurnTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"rsvturn_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Globals.CustomPath = _tempRoot;
            Heights = (1, 2, 2, 2, 2, 2, 5, Rule, long.MaxValue);
            Open();
        }

        public void Dispose()
        {
            BlockRollbackUtility.StateWipedForTests = null;
            Close();
            Heights = _prior;
            Globals.ReserveSettlementHeight = _priorSettlement;
            Globals.LastBlock = _priorLast;
            StateData.NoteStateAppliedThrough(_priorApplied);
            Globals.CustomPath = _priorCustomPath;
            SnapshotRestoreUtility.ClearStateDestroyed();
        }

        private void Open()
        {
            Directory.CreateDirectory(_tempRoot);
            DbContext.Initialize();
            StateData.NoteStateAppliedThrough(-1);
        }

        private void Close()
        {
            try { DbContext.CloseDB(); } catch { }
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            StateWriteContext.Clear();
            _blocks.Clear();
        }

        // ── A chain ───────────────────────────────────────────────────────────────────────────

        private static string Uid(int i) => $"{i:x32}:1700000000";
        /// <summary>How much later than the others the Recover()'s block comes after the one before it.</summary>
        private long _late;
        private long TimeOf(long height) => Time + height * BlockTime + (height >= Recovers ? _late : 0);
        private const long Contracts = 1_000, Tokens = 2_000, Vaults = 3_000, Pending = 4_000; // where the UIDs of each kind begin

        /// <summary>What a reserve has before the first block: contracts, token contracts, and vBTC of other people's vaults, each beside one of someone else's.</summary>
        private static void Holding(string reserve, string recovery, int from, int contracts, int tokens, int positions)
        {
            StateWriteContext.SetHeight(0);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = reserve, Balance = 1_000M, Nonce = 0, RecoveryAccount = recovery, StateRoot = "",
                TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount("t:1", "T", "T", 5M, 2, 0) },
            });
            var rows = new List<SmartContractStateTrei>();
            for (var i = 0; i < contracts; i++)
            {
                rows.Add(new() { SmartContractUID = Uid(from + (int)Contracts + 2 * i), OwnerAddress = reserve, ContractData = "x", Nonce = 0 });
                rows.Add(new() { SmartContractUID = Uid(from + (int)Contracts + 2 * i + 1), OwnerAddress = Else, ContractData = "x", Nonce = 0 });
            }
            for (var i = 0; i < tokens; i++)
                rows.Add(new() { SmartContractUID = Uid(from + (int)Tokens + i), OwnerAddress = Else, ContractData = "x", Nonce = 0, TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = i % 5 == 4 ? Else : reserve } });
            for (var i = 0; i < positions; i++)
                rows.Add(new()
                {
                    SmartContractUID = Uid(from + (int)Vaults + i), OwnerAddress = Else, ContractData = "x", Nonce = 0,
                    SCStateTreiTokenizationTXes = new() { new() { FromAddress = "+", ToAddress = reserve, Amount = 0.5M }, new() { FromAddress = "+", ToAddress = Else, Amount = 0.25M } },
                });
            SmartContractStateTrei.GetSCST()!.InsertBulkSafe(rows);
            StateWriteContext.Clear();
        }

        private int _tx;
        private Transaction Tx(TransactionType type, string from, string to, decimal amount, object? data = null, long? unlock = null) => new()
        {
            Hash = $"{++_tx:x64}", TransactionType = type, FromAddress = from, ToAddress = to, Amount = amount, Fee = 0.00001M, Nonce = 0, Timestamp = Time, UnlockTime = unlock,
            Data = data == null ? null : JsonConvert.SerializeObject(data), Signature = "s",
        };

        private Transaction Recover(string reserve, string recovery) => Tx(TransactionType.RESERVE, reserve, "Reserve_Base", 0M, new { Function = "Recover()", RecoveryAddress = recovery, RecoverySigScript = "s" });

        /// <summary>
        /// What a reserve sent that waits: payments, contracts and vBTC, some due before the block that recovers it (settled before it, or
        /// still waiting when that block comes late), some in the blocks after it, the others a day later.
        /// </summary>
        private List<Transaction> Waiting(string reserve, int from, int payments, int contracts, int positions)
        {
            long Due(int i) => (i % 4) switch { 0 => _late > 0 ? TimeOf(Recovers) - _late / 2 : TimeOf(Recovers) - 7_200, 1 => TimeOf(Recovers) + 6, 2 => TimeOf(Recovers + 1) + 6, _ => TimeOf(Recovers) + 86_400 };
            var sent = Enumerable.Range(0, payments).Select(i => Tx(TransactionType.TX, reserve, i % 3 == 0 ? Payee : $"RnewPayee{i:D25}", 1M, null, Due(i))).ToList();
            sent.AddRange(Enumerable.Range(0, contracts).Select(i => Tx(TransactionType.NFT_TX, reserve, Payee, 0M,
                new[] { new { Function = "Transfer()", ContractUID = Uid(from + (int)Contracts + 2 * i), ToAddress = Payee } }, Due(i))));
            sent.AddRange(Enumerable.Range(0, positions).Select(i => Tx(TransactionType.VBTC_V2_TRANSFER, reserve, Payee, 0M,
                new { Function = "TransferVBTCV2()", ContractUID = Uid(from + (int)Vaults + i), FromAddress = reserve, ToAddress = Payee, Amount = 0.1M }, Due(i))));
            return sent;
        }

        /// <summary>The next block, applied, stored and settled as a node does it.</summary>
        private async Task Mine(params Transaction[] txs)
        {
            var height = _blocks.Count;
            foreach (var tx in txs) tx.Height = height;
            var block = new Block { Height = height, Hash = $"b{height}", PrevHash = height == 0 ? "" : $"b{height - 1}", StateRoot = $"r{height}", Timestamp = TimeOf(height), Transactions = txs.ToList() };
            Assert.True(await StateData.UpdateTreis(block), $"block {height} was not applied in full");
            BlockchainData.GetBlocks().InsertSafe(block);
            _blocks.Add(block);
            Globals.LastBlock = block;
            await ReserveService.Run();
        }

        private async Task MineTo(long height) { while (_blocks.Count <= height) await Mine(); }

        /// <summary>One reserve with everything, its sends and its Recover(), up to that block.</summary>
        private async Task UpToTheRecover(int contracts = 400, int tokens = 150, int positions = 100)
        {
            _seed = () => Holding(Reserve, Recovery, 0, contracts, tokens, positions);
            _seed();
            await MineTo(Sends - 1);
            await Mine(Waiting(Reserve, 0, 120, 40, 40).ToArray());
            await MineTo(Recovers - 1);
            await Mine(Recover(Reserve, Recovery));
        }

        private static ReserveRecovery? Open(string reserve) => ReserveRecovery.OpenOf(reserve);
        private static List<ReserveRecovery> AllOpen() => ReserveRecovery.Rows().Find(DbQuery.EQ("Open", true)).ToList();

        /// <summary>The blocks until no recovery is open.</summary>
        private async Task<int> MineToTheEnd()
        {
            var blocks = 0;
            while (AllOpen().Count > 0) { await Mine(); Assert.InRange(++blocks, 1, 50); }
            return blocks;
        }

        // ── What is in the state ──────────────────────────────────────────────────────────────

        private static readonly (Func<LiteDatabase> Db, string Coll, string Key)[] Stores =
        {
            (() => DbContext.DB_AccountStateTrei, DbContext.RSRV_ASTATE_TREI, "Key"), (() => DbContext.DB_SmartContractStateTrei, DbContext.RSRV_SCSTATE_TREI, "SmartContractUID"),
            (() => DbContext.DB_SmartContractStateTrei, VaultLedgerStore.CollectionName, "_id"), (() => DbContext.DB_Reserve, DbContext.RSRV_RESERVE_TRANSACTIONS, "Hash"),
            (() => DbContext.DB_Reserve, ReserveRecovery.CollectionName, "_id"),
        };

        /// <summary>Every row, field by field, but for the numbers a database gives its rows; <paramref name="without"/> fields that say when.</summary>
        private static List<string> Rows(bool recoveries = true, params string[] without) => Stores.Where(s => recoveries || s.Coll != ReserveRecovery.CollectionName).SelectMany(s =>
            s.Db().GetCollection(s.Coll).FindAll().Select(row =>
            {
                if (!row["_id"].IsString) row.Remove("_id");
                foreach (var field in without) row.Remove(field);
                // (An amount with its last zeros written out or not.)
                return $"{s.Coll}|{row[s.Key].AsString}|{Regex.Replace(LiteDB.JsonSerializer.Serialize(row), @"(""\$numberDecimal"":""-?\d+)(?:(\.\d*?[1-9])0+|\.0+)""", "$1$2\"")}";
            })).OrderBy(r => r, StringComparer.Ordinal).ToList();

        private static void Same(List<string> expected, List<string> actual)
        {
            var (missing, more) = (expected.Except(actual).ToList(), actual.Except(expected).ToList());
            Assert.True(missing.Count + more.Count == 0 && expected.Count == actual.Count,
                $"{expected.Count} rows and {actual.Count}\n{string.Join("\n", missing.Take(6).Select(r => "- " + r))}\n{string.Join("\n", more.Take(6).Select(r => "+ " + r))}");
        }

        /// <summary>What the node logged, for a restore that says no.</summary>
        private async Task<string> Log()
        {
            await Task.Delay(1_000);   // written on another task
            return string.Join("\n", Directory.GetFiles(_tempRoot, "*log*.txt", SearchOption.AllDirectories).SelectMany(f => { try { return File.ReadAllLines(f); } catch { return Array.Empty<string>(); } }).Where(l => !l.Contains("VBTC-TRACE") && !l.Contains("no block height")).TakeLast(12));
        }

        private static AccountStateTrei? Row(string address) => StateData.GetSpecificAccountStateTrei(address);
        private static decimal OwnerlessVfx() => StateData.GetAccountStateTrei().FindAll().Sum(a => a.Balance) + StateData.GetAccountStateTrei().FindAll().Where(a => a.Key.StartsWith("xRBX")).Sum(a => a.LockedBalance);

        /// <summary>The rows a block changed, the settlement of what fell due left out.</summary>
        private static int ChangedAt(long height) => Stores.Where(s => s.Coll != ReserveRecovery.CollectionName)
            .Sum(s => s.Db().GetCollection(s.Coll).Count(Query.EQ("LastModifiedHeight", height)));

        // ── The tests ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// With a block that comes late what fell due before it is still waiting as the reserve is recovered: a payment is its payee's, and a
        /// contract or vBTC the recovery address's all the same, or it would go to whom the holder of the reserve's key had sent it
        /// before the recovery came to it. (There the rows' own status differs: called back as they fell due, or taken back.)
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(3_600)]
        public async Task ARecoveryOverSeveralBlocks_EndsWhereOneInItsOwnBlockEnded(long late)
        {
            _late = late;
            var without = late == 0 ? new[] { "LastModifiedHeight", "StateRoot" } : new[] { "LastModifiedHeight", "StateRoot", "ReserveTransactionStatus" };
            Globals.BlockWriteLimitHeight = long.MaxValue;
            await UpToTheRecover();
            await MineTo(Recovers + 12);
            Assert.Empty(ReserveRecovery.Rows().FindAll());
            var atOnce = Rows(recoveries: false, without);

            Close();
            Globals.BlockWriteLimitHeight = Rule;
            Open();
            _tx = 0;
            await UpToTheRecover();
            Assert.NotNull(Open(Reserve));
            Assert.Equal((0M, 0M), (Row(Reserve)!.Balance, Row(Reserve)!.TokenAccounts!.Sum(t => t.Balance)));  // the VFX and the tokens went in its own block
            Assert.True(Row(Recovery)!.Balance > 800M);
            var further = await MineToTheEnd();
            Assert.InRange(further, 1, 6);
            await MineTo(Recovers + 12);
            Same(atOnce, Rows(recoveries: false, without));

            // Nothing of it is the reserve's any more, and what had fallen due before was paid.
            var last = Row(Reserve)!;
            Assert.Equal((0M, 0M), (last.Balance, last.LockedBalance));
            Assert.Empty(SmartContractStateTrei.GetSCST()!.Find(DbQuery.EQ("OwnerAddress", Reserve)));
            Assert.Empty(VaultLedgerStore.Entries().FindAll().Where(e => e.Address == Reserve && e.Balance != 0M));
            Assert.Equal(late == 0 ? 10 : 0, SmartContractStateTrei.GetSCST()!.Find(DbQuery.EQ("OwnerAddress", Payee)).Count());
            Assert.Equal(10M, Row(Payee)!.Balance);
            Assert.DoesNotContain(ReserveTransactions.GetReserveTransactionsDb()!.FindAll(), r => r.ReserveTransactionStatus == ReserveTransactionStatus.Pending);
        }

        /// <summary>Contracts of 3 rows' units, positions of 6: a block writes no more rows than it may, whatever the reserve holds.</summary>
        [Fact]
        public async Task NoBlock_MovesMoreThanItsShare_AndSeveralRecoveriesShareIt()
        {
            _seed = () =>
            {
                Holding(Reserve, Recovery, 0, 800, 0, 0);
                Holding(Second, SecondRecovery, 100_000, 900, 0, 900);
            };
            _seed();
            await MineTo(Recovers - 1);
            await Mine(Recover(Reserve, Recovery), Recover(Second, SecondRecovery));
            Assert.InRange(ChangedAt(Recovers), 4, 6);                                                          // the accounts' rows, whatever they hold

            int Of(string recovery) => SmartContractStateTrei.GetSCST()!.Count(DbQuery.EQ("OwnerAddress", recovery));
            Assert.Equal((0, 0), (Of(Recovery), Of(SecondRecovery)));
            await Mine();
            Assert.InRange(Of(Recovery) + Of(SecondRecovery), 667, 668);                                        // a block's units: half for the first drawn, the rest half each
            Assert.InRange(Of(Recovery), 166, 501);
            while (AllOpen().Count == 2) { Assert.InRange(ChangedAt(Globals.LastBlock.Height), 1, BlockWriteLimit.RecoveryUnitsPerBlock / 2); await Mine(); }
            Assert.Equal(800, Of(Recovery));                                                                    // done first however the draws fall
            Assert.Equal(Second, Assert.Single(AllOpen()).Reserve);
            Assert.InRange(await MineToTheEnd(), 1, 5);                                                          // and all of them for the one that is left
            Assert.Equal((800, 900), (Of(Recovery), Of(SecondRecovery)));
            Assert.Equal(900, VaultLedgerStore.Entries().FindAll().Count(e => e.Address == SecondRecovery && e.Balance == 0.5M));
        }

        /// <summary>With more recoveries at once than have their least share in a block, each has its turn all the same.</summary>
        [Fact]
        public async Task ManyRecoveriesAtOnce_AllComeToTheirEnd()
        {
            string Name(string start, int i) => $"{start}{i:D3}{new string('1', 30 - start.Length)}";
            const int many = 30;
            _seed = () => { for (var i = 0; i < many; i++) Holding(Name("xRBXm", i), Name("Rrec", i), 10_000 * (i + 1), 300, 0, 0); };
            _seed();
            await MineTo(Recovers - 1);
            await Mine(Enumerable.Range(0, many).Select(i => Recover(Name("xRBXm", i), Name("Rrec", i))).ToArray());
            Assert.Equal(many, AllOpen().Count);
            await Mine();
            Assert.InRange(ReserveRecovery.Rows().Count(DbQuery.EQ("LastModifiedHeight", Recovers + 1)), 11, 12);  // up to half for one, and a hundred units each
            Assert.InRange(await MineToTheEnd(), 10, 20);
            for (var i = 0; i < many; i++) Assert.Equal(300, SmartContractStateTrei.GetSCST()!.Count(DbQuery.EQ("OwnerAddress", Name("Rrec", i))));
        }

        /// <summary>
        /// Recoveries begun after it do not make one that holds much wait, be they of reserves that hold nothing, begun again in every
        /// block as fast as they end, or of many that hold much themselves: half of each block is the one's that has waited longest.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(60)]
        public async Task ManyOtherRecoveries_BegunInEveryBlock_HardlySlowDownOneThatHoldsMuch(int large)
        {
            string Large(int i) => $"xRBXl{i:D4}{new string('1', 25)}";
            var empty = Enumerable.Range(0, 900).Select(i => $"xRBXe{i:D4}{new string('1', 25)}").ToList();
            _seed = () =>
            {
                Holding(Reserve, Recovery, 0, 1_500, 0, 0);
                for (var i = 0; i < large; i++) Holding(Large(i), "RnobodyInParticular1111111111111AA", 10_000 * (i + 1), 300, 0, 0);
                StateWriteContext.SetHeight(0);
                StateData.GetAccountStateTrei().InsertBulkSafe(empty.Select(e => new AccountStateTrei { Key = e, Balance = 1M, Nonce = 0, RecoveryAccount = "RnobodyInParticular1111111111111AA", StateRoot = "" }).ToList());
                StateWriteContext.Clear();
            };
            _seed();
            await MineTo(Recovers - 3);
            Transaction[] Again() => empty.Where(e => Open(e) == null).Take(300).Select(e => Recover(e, "RnobodyInParticular1111111111111AA")).ToArray();
            await Mine(Again());                                                                                   // some are open before it
            await Mine(Again());
            await Mine(Again().Prepend(Recover(Reserve, Recovery)).ToArray());
            await Mine(Again().Concat(Enumerable.Range(0, large).Select(i => Recover(Large(i), "RnobodyInParticular1111111111111AA"))).ToArray());
            var blocks = 1;
            while (Open(Reserve) != null) { await Mine(Again()); Assert.InRange(++blocks, 1, 10); }                // three, were it alone
            Assert.Equal(1_500, SmartContractStateTrei.GetSCST()!.Count(DbQuery.EQ("OwnerAddress", Recovery)));
        }

        /// <summary>
        /// However many recoveries wait, a block reads no more of them than it goes on with and those it chooses from: half are those
        /// that have waited longest, the others are drawn anew for each block. Each has its turn, and none twice in a block.
        /// </summary>
        [Fact]
        public async Task ABlock_ReadsFewRecoveries_HoweverManyWait()
        {
            const int many = 3_000, first = BlockWriteLimit.RecoveriesPerBlock / 2;
            string Name(int i) => $"xRBXw{i:D5}{new string('1', 24)}";
            await MineTo(Recovers - 1);
            // Begun four a block, long before; of reserves that hold nothing.
            ReserveRecovery.Rows().InsertBulk(Enumerable.Range(0, many).Select(i => new ReserveRecovery
            {
                Id = ReserveRecovery.IdOf(Name(i)), Reserve = Name(i), Recovery = Recovery, Height = i / 4, Timestamp = Time, Open = true, Drawn = BtcWithdrawals.TurnOf(Name(i)),
            }));
            var read = 0;
            ReserveRecovery.RowReadForTests = () => read++;
            try
            {
                List<int> Done() => ReserveRecovery.Rows().Find(DbQuery.EQ("LastModifiedHeight", Globals.LastBlock.Height)).Select(r => int.Parse(r.Reserve.Substring(5, 5))).OrderBy(i => i).ToList();
                await Mine();
                Assert.InRange(read, BlockWriteLimit.RecoveriesPerBlock, 5 * first);
                var one = Done();
                Assert.Equal(BlockWriteLimit.RecoveriesPerBlock, one.Count);
                Assert.Equal(Enumerable.Range(0, first), one.Take(first));                                   // those that have waited longest
                Assert.InRange(one.Skip(first).Average(), many * 0.3, many * 0.7);                           // the others from all over
                Assert.Equal(many - one.Count, AllOpen().Count);

                for (var block = 2; block <= many / BlockWriteLimit.RecoveriesPerBlock; block++)
                {
                    read = 0;
                    await Mine();
                    Assert.InRange(read, 1, 5 * first);
                    Assert.Equal(BlockWriteLimit.RecoveriesPerBlock, Done().Count);
                }
                Assert.Empty(AllOpen());
            }
            finally { ReserveRecovery.RowReadForTests = null; }
        }

        /// <summary>
        /// Where a recovery comes among the others is settled by the block it is in and nothing known before that: who begins others
        /// beside it cannot tell which of them would come before it, and keep it waiting with those.
        /// </summary>
        [Fact]
        public async Task ItsPlaceAmongTheOthers_IsNotKnownBeforeItsBlock()
        {
            async Task<List<string>> Order(string hash)
            {
                Close();
                Open();
                _tx = 0;
                var reserves = Enumerable.Range(0, 20).Select(i => $"xRBXp{i:D4}{new string('1', 25)}").ToList();
                foreach (var r in reserves) Holding(r, Recovery, 0, 0, 0, 0);
                await MineTo(Recovers - 1);
                var block = new Block { Height = Recovers, Hash = hash, PrevHash = $"b{Recovers - 1}", StateRoot = "r", Timestamp = TimeOf(Recovers), Transactions = reserves.Select(r => Recover(r, Recovery)).ToList() };
                foreach (var tx in block.Transactions) tx.Height = Recovers;
                Assert.True(await StateData.UpdateTreis(block));
                var order = ReserveRecovery.ForABlock(100, "8").Select(r => r.Reserve).ToList();
                Assert.Equal(reserves, order.OrderBy(r => r, StringComparer.Ordinal));
                return order;
            }
            var one = await Order("one");
            Assert.Equal(one, await Order("one"));       // the same on every node
            Assert.NotEqual(one, await Order("another"));
        }

        /// <summary>From the height a recipient's account row is read for a payment to it alone: another call to that address applies whatever this node holds there.</summary>
        [Fact]
        public async Task ARecipientsRow_IsReadForAPaymentAlone()
        {
            const string unreadable = "RunreadableA1111111111111111111111";
            _seed = () => Holding(Reserve, Recovery, 0, 1, 0, 0);
            _seed();
            await MineTo(Rule - 1);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Else, Balance = 10M, Nonce = 0, StateRoot = "" });
            DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).Insert(new BsonDocument { ["Key"] = unreadable, ["Balance"] = "not a number" });
            Assert.Throws<NodeStateFaultException>(() => Row(unreadable));

            await Mine(Tx(TransactionType.NFT_TX, Else, unreadable, 0M, new[] { new { Function = "Transfer()", ContractUID = Uid((int)Contracts + 1), ToAddress = unreadable } }));
            Assert.Equal(unreadable, SmartContractStateTrei.GetSmartContractState(Uid((int)Contracts + 1))!.OwnerAddress);
            var height = _blocks.Count;
            Assert.False(await StateData.UpdateTreis(new Block { Height = height, Hash = $"b{height}", PrevHash = $"b{height - 1}", StateRoot = "r", Timestamp = TimeOf(height), Transactions = new List<Transaction> { Tx(TransactionType.TX, Else, unreadable, 1M) } }));
        }

        /// <summary>One that holds little is done as the next block starts, and the reserve is not frozen after it: it can be recovered again.</summary>
        [Fact]
        public async Task ASmallRecovery_IsDoneAsTheNextBlockStarts()
        {
            _seed = () => Holding(Reserve, Recovery, 0, 45, 5, 5);
            _seed();
            await MineTo(Recovers - 1);
            for (var round = 0; round < 2; round++)
            {
                SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = Uid(1 + round), OwnerAddress = Reserve, ContractData = "x", Nonce = 0 });
                await Mine(Recover(Reserve, Recovery));
                Assert.Equal((0M, Reserve), (Row(Reserve)!.Balance, SmartContractStateTrei.GetSmartContractState(Uid(1 + round))!.OwnerAddress));
                Assert.NotNull(Open(Reserve));
                await Mine();
                Assert.Null(Open(Reserve));
                Assert.Equal(0, SmartContractStateTrei.GetSCST()!.Count(DbQuery.EQ("OwnerAddress", Reserve)));
                Assert.Equal((Reserve, Recovery), Assert.Single(StateData.RecoveriesEndedIn(Globals.LastBlock.Height)));
            }
        }

        /// <summary>What a recovery is still to take back is not read into memory again after each block, and nothing else that is due is passed over.</summary>
        [Fact]
        public async Task WhatWaitsForARecovery_IsNotAmongTheRowsThatAreDue()
        {
            _seed = () => { Holding(Reserve, Recovery, 0, 0, 0, 0); Holding(Second, SecondRecovery, 100_000, 0, 0, 0); };
            _seed();
            await MineTo(Sends - 1);
            Transaction[] Payments(string reserve, int count) => Enumerable.Range(0, count).Select(_ => Tx(TransactionType.TX, reserve, Payee, 0.1M, null, TimeOf(Recovers) + 6)).ToArray();
            await Mine(Payments(Reserve, 900).Concat(Payments(Second, 5)).ToArray());
            await MineTo(Recovers - 1);
            await Mine(Recover(Reserve, Recovery));
            var due = ReserveTransactions.DueRows(ReserveTransactions.GetReserveTransactionsDb()!, TimeOf(Recovers + 1));
            Assert.Equal(5, due.Count);
            Assert.All(due, row => Assert.Equal((Second, 0.1M, Payee), (row.FromAddress, row.Amount, row.ToAddress)));
            await MineToTheEnd();
            Assert.Equal(0.5M, Row(Payee)!.Balance);
            Assert.InRange(Row(Recovery)!.Balance, 999.9M, 1_000M);
        }

        /// <summary>A rebuild from the blocks, a restore of a snapshot taken half way, and a restore that takes the chain back to half way: the same rows as the live node's.</summary>
        [Fact]
        public async Task ARebuild_ARestoreHalfWay_AndARewind_ComeToTheSameRows()
        {
            await UpToTheRecover();
            await Mine();
            Assert.NotNull(Open(Reserve));
            var half = Globals.LastBlock;
            var rowsHalfWay = Rows();
            StateTreiStatusService.SetSynced(half.Height);
            await StateSnapshotService.UpdateCycleAsync(half.Height, half.Hash);
            Assert.Equal(half.Height, StateSnapshotService.PickVerifiedSlotForRestore(half.Height)?.Height);
            await MineToTheEnd();
            await MineTo(Recovers + 12);
            var tip = Globals.LastBlock;
            var live = Rows();
            Assert.Contains(live, r => r.StartsWith(ReserveRecovery.CollectionName));

            // The blocks after the snapshot again.
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip.Height), await Log());
            Same(live, Rows());

            // Back to half way: the recovery is open there again, and goes on as before.
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(half.Height), await Log());
            Same(rowsHalfWay, Rows());
            _blocks.RemoveRange((int)half.Height + 1, _blocks.Count - (int)half.Height - 1);
            Globals.LastBlock = half;
            await MineTo(tip.Height);
            Same(live, Rows());

            // All the blocks from the first.
            BlockRollbackUtility.StateWipedForTests = () => { Assert.Empty(ReserveRecovery.Rows().FindAll()); _seed(); };
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Same(live, Rows());
        }

        /// <summary>A rewind of a block in which a recovery went on is not done by undoing that block's transactions, which do not show it.</summary>
        [Fact]
        public async Task ARewindOverABlockThatWentOnWithARecovery_IsNotDoneByItsTransactions()
        {
            _seed = () => Holding(Reserve, Recovery, 0, 400, 0, 0);
            _seed();
            await MineTo(Recovers - 1);
            await Mine(Recover(Reserve, Recovery));
            await Mine();
            string Above(long height) => BlockRollbackUtility.WhyNotIncremental(_blocks.Where(b => b.Height > height).Reverse(), height) ?? "";
            Assert.Contains("recovery went on above", Above(Recovers));
            await MineToTheEnd();
            var ended = Globals.LastBlock.Height;
            await MineTo(ended + 2);
            Assert.DoesNotContain("recovery went on above", Above(ended));
        }

        /// <summary>
        /// The database takes texts that differ in letter case alone for equal: what belongs to an address that differs from the reserve's in
        /// that alone stays with it. And a node without the indexes moves the same.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OnlyWhatIsTheReservesOwn_Moves_WithAndWithoutTheIndexes(bool indexed)
        {
            var twin = "xRBX" + Reserve[4..].ToUpperInvariant();
            Assert.NotEqual(Reserve, twin);
            _seed = () =>
            {
                Holding(twin, "RtwinsRecovery", 100_000, 300, 50, 50);
                StateData.GetAccountStateTrei().DeleteManySafe(a => a.Key == twin); // two such addresses share one account row
                Holding(Reserve, Recovery, 0, 300, 50, 50);
            };
            _seed();
            if (!indexed)
            {
                foreach (var name in new[] { StateData.ContractsIndexName, StateData.TokensIndexName }) Assert.True(SmartContractStateTrei.GetSCST()!.DropIndex(name));
                Assert.True(VaultLedgerStore.Entries().DropIndex(StateData.PositionsIndexName));
                Assert.True(ReserveTransactions.GetReserveTransactionsDb()!.DropIndex(StateData.WaitingIndexName));
            }
            await MineTo(Sends - 1);
            await Mine(Waiting(Reserve, 0, 40, 20, 20).Concat(Waiting(twin, 100_000, 0, 20, 20)).ToArray());
            await MineTo(Recovers - 1);
            var before = Rows().Where(r => r.Contains(twin, StringComparison.Ordinal)).ToList();
            await Mine(Recover(Reserve, Recovery));
            Assert.Null(Open(twin));
            await MineToTheEnd();
            await MineTo(Recovers + 6);

            Assert.Equal(300, SmartContractStateTrei.GetSCST()!.FindAll().Count(c => c.OwnerAddress == twin) + 15);  // its own sends settled in between
            Assert.Equal(0, SmartContractStateTrei.GetSCST()!.FindAll().Count(c => c.OwnerAddress == Reserve));
            Assert.Equal(40, SmartContractStateTrei.GetSCST()!.FindAll().Count(c => c.TokenDetails?.ContractOwner == twin));
            Assert.Equal(40, SmartContractStateTrei.GetSCST()!.FindAll().Count(c => c.TokenDetails?.ContractOwner == Recovery));
            Assert.Equal(50, VaultLedgerStore.Entries().FindAll().Count(e => e.Address == twin && e.Balance > 0M));
            Assert.True(before.Count > 400);
        }
    }
}
