using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block whose rows' work (CheckpointAccumulator.WorkOf) fits one fold's budget adds nothing to what is left to the checkpoint:
    /// the next block's start folds all its rows, whatever they are, whether they were folded before, and whatever is behind. Only a
    /// block that does not fit leaves rows.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointFittingBlocksTests : CheckpointBlockApplyHarness
    {
        public CheckpointFittingBlocksTests(ITestOutputHelper output) : base(output) { }

        private static int Pending() => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).Count(BsonExpression.Create("State = 1 OR State = 3"));

        /// <summary>A contract with code that takes three bytes a character.</summary>
        private static SmartContractStateTrei Contract(string name, int characters) => new()
        { SmartContractUID = Uid(name), OwnerAddress = Address("owner"), MinterAddress = Address("owner"), ContractData = new string('\u6F22', characters) };

        /// <summary>The characters of code that make a contract weigh <paramref name="units"/>.</summary>
        private static int CharactersOf(int units) => Enumerable.Range(0, 1_000_000 / 64).Select(i => i * 64)
            .First(n => CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(Contract("any", n))) >= units);

        private static AccountStateTrei Holder(string name, int tokens) => new()
        {
            Key = Address(name), Balance = 1M, StateRoot = "root",
            TokenAccounts = Enumerable.Range(0, tokens).Select(t => TokenAccount.CreateTokenAccount(Uid($"token {t}"), $"Token number {t}", $"TK{t}", 5M, 2, Seed)).ToList(),
        };

        /// <summary>Writes contracts, new or again, at one height as a block does, each stamped with it; their work.</summary>
        private static long Write(long height, IReadOnlyCollection<SmartContractStateTrei> rows)
        {
            var scs = SmartContractStateTrei.GetSCST();
            At(height, () => { foreach (var row in rows) if (row.Id == 0) scs.InsertSafe(row); else scs.UpdateSafe(row); });
            Assert.Equal(rows.Count, scs.Count(x => x.LastModifiedHeight == height));
            return rows.Sum(row => CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(row)));
        }

        /// <summary>The same for accounts.</summary>
        private static long Write(long height, IReadOnlyCollection<AccountStateTrei> rows)
        {
            var accounts = StateData.GetAccountStateTrei();
            At(height, () => { foreach (var row in rows) if (row.Id == 0) accounts.InsertSafe(row); else accounts.UpdateSafe(row); });
            Assert.Equal(rows.Count, accounts.Count(x => x.LastModifiedHeight == height));
            return rows.Sum(row => CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(row)));
        }

        /// <summary>
        /// 24 sets of rows, one written in each block to the end of the epoch, each twice, a set as large as the budget holds. Every start
        /// folds the whole block before it: nothing waits, and the checkpoint reads no key. Contracts of 25 units (just over
        /// FoldWhereMetWork), 41, 100 and 600 (over LargeRowWork), vaults of 25 validators, and accounts of 40 and 600 tokens.
        /// </summary>
        [Theory]
        [InlineData("contract", 25)]
        [InlineData("contract", 41)]
        [InlineData("contract", 100)]
        [InlineData("contract", 600)]
        [InlineData("vault", 25)]
        [InlineData("account", 40)]
        [InlineData("account", 600)]
        public async Task BlocksThatFit_WhoseRowsAreWrittenTwice_LeaveNothing(string kind, int size)
        {
            const int sets = 24, blocks = 48;
            CheckpointAccumulator.FoldBudget /= 128;
            var characters = kind == "contract" ? CharactersOf(size) : 0;
            var body = kind == "vault" ? CheckpointBlockShapesTests.VaultBody(size) : "";
            SmartContractStateTrei ContractRow(string name)
            {
                var row = Contract(name, characters);
                if (kind == "vault") row.ContractData = body;
                return row;
            }
            var each = CheckpointAccumulator.WorkOf(kind == "account" ? BsonMapper.Global.ToDocument(Holder("any", size)) : BsonMapper.Global.ToDocument(ContractRow("any")));
            var perBlock = (int)(CheckpointAccumulator.FoldBudget / each);
            Out.WriteLine($"{kind} {size}: {each} units a row, {perBlock} rows a block, {100.0 * perBlock * each / CheckpointAccumulator.FoldBudget:N1}% of the budget");
            Assert.True(each > CheckpointAccumulator.FoldWhereMetWork && perBlock > 1);
            // Written again, a row is the same object, with the id its first write gave it.
            var contracts = Enumerable.Range(0, kind == "account" ? 0 : sets).Select(s => Enumerable.Range(0, perBlock).Select(i => ContractRow($"{s} {i}")).ToList()).ToList();
            var accounts = Enumerable.Range(0, kind == "account" ? sets : 0).Select(s => Enumerable.Range(0, perBlock).Select(i => Holder($"{s} {i}", size)).ToList()).ToList();
            await Apply(Gate + 1);
            var (first, waited) = (Gate + Epoch - blocks, 0);
            for (var h = first; h <= Gate + Epoch; h++)
            {
                await Apply(h);                                              // its start folds what block h - 1 wrote
                waited = Math.Max(waited, Pending());
                if (h == Gate + Epoch) break;
                var set = (int)((h - first) % sets);
                if (kind == "account") accounts[set].ForEach(r => r.Balance = h);
                else contracts[set].ForEach(r => r.Nonce = h);
                var work = kind == "account" ? Write(h, accounts[set]) : Write(h, contracts[set]);
                Assert.InRange(work, 1, CheckpointAccumulator.FoldBudget);
            }
            var taken = CheckpointAccumulator.LaterTakenInForTests;
            var last = await ApplyCheckpoint(Gate + Epoch);
            taken = CheckpointAccumulator.LaterTakenInForTests - taken;
            Out.WriteLine($"waiting at most {waited:N0}; the checkpoint took in {taken:N0} waiting keys and listed {last.Listed:N0} rows");
            Assert.Equal((0, 0L, 0L), (waited, taken, last.Listed));
        }

        /// <summary>
        /// A block of exactly the budget, or 0.997 of it, every row of which a start first passes, with rows behind: contracts of 25
        /// units folded before, of 600 folded before, and of 600 met for the first time (passed for an eighth of their work). What
        /// passing counted takes nothing from the block: all its rows are folded.
        /// </summary>
        [Theory]
        [InlineData(25, true, 1.0)]
        [InlineData(25, true, 0.997)]
        [InlineData(600, true, 1.0)]
        [InlineData(600, true, 0.997)]
        [InlineData(600, false, 1.0)]
        [InlineData(600, false, 0.997)]
        public async Task ABlockOfTheWholeBudget_WhoseRowsAreAllPassedFirst_IsFolded(int units, bool foldedBefore, double share)
        {
            var characters = CharactersOf(units);
            var rows = Enumerable.Range(0, units == 25 ? 700 : 30).Select(i => Contract($"row {i}", characters)).ToList();
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            var work = foldedBefore ? Write(Gate + 2, rows) : rows.Sum(r => CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(r)));
            await Apply(Gate + 3);
            CheckpointAccumulator.FoldBudget = (int)(work / share);
            var behind = 3 * CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit;
            At(Gate + 3, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, behind).Select(i => new AccountStateTrei { Key = Address($"behind {i}"), Balance = 1M, StateRoot = "root" }).ToList()));
            await Apply(Gate + 4);
            foreach (var r in rows) r.Nonce++;
            Assert.Equal(work, Write(Gate + 4, rows));
            var folded = CheckpointAccumulator.LaterFoldedForTests;
            var start = await Apply(Gate + 5);
            Out.WriteLine($"{rows.Count} rows, {work:N0} units, budget {CheckpointAccumulator.FoldBudget:N0}: {start.Folded:N0} folded, {start.Chosen:N0} read to choose");
            Assert.Equal((rows.Count, 0), (CheckpointAccumulator.LaterFoldedForTests - folded, Pending()));
            for (var h = Gate + 6; h <= Gate + Epoch; h++) await Apply(h);
            await ApplyCheckpoint(Gate + Epoch);
        }

        /// <summary>
        /// One block of three budgets, then blocks of 0.99 of a budget, their rows written twice: what is left after the start that
        /// follows the large block does not grow to the end of the epoch.
        /// </summary>
        [Fact]
        public async Task AfterABlockThatDoesNotFit_BlocksThatFitAddNothingToWhatIsLeft()
        {
            const int sets = 8, blocks = 40;
            CheckpointAccumulator.FoldBudget /= 64;
            var characters = CharactersOf(25);
            var perBlock = (int)(CheckpointAccumulator.FoldBudget * 0.99 / 25);
            var ids = new Dictionary<string, long>();
            long WriteSet(long height, string set, int count)
            {
                var rows = Enumerable.Range(0, count).Select(i => Contract($"{set} {i}", characters)).ToList();
                foreach (var r in rows) (r.Id, r.Nonce) = (ids.GetValueOrDefault(r.SmartContractUID), height);
                var work = Write(height, rows);
                foreach (var r in rows) ids[r.SmartContractUID] = r.Id;
                return work;
            }
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            Assert.True(WriteSet(Gate + 2, "large", 3 * perBlock) > 2 * CheckpointAccumulator.FoldBudget);
            var after = await Apply(Gate + 3);
            var left = 3 * perBlock - after.Folded;
            for (var h = Gate + 3; h < Gate + 3 + blocks; h++)
            {
                Assert.InRange(WriteSet(h, $"set {h % sets}", perBlock), CheckpointAccumulator.FoldBudget * 97 / 100, CheckpointAccumulator.FoldBudget);
                Assert.InRange((await Apply(h + 1)).Folded, perBlock, int.MaxValue);
            }
            // Nothing is folded in the blocks between: the budget would take what is left.
            CheckpointAccumulator.FoldForTests = false;
            for (var h = Gate + 4 + blocks; h <= Gate + Epoch; h++) await Apply(h);
            CheckpointAccumulator.FoldForTests = null;
            var taken = CheckpointAccumulator.LaterTakenInForTests;
            var last = await ApplyCheckpoint(Gate + Epoch);
            taken = CheckpointAccumulator.LaterTakenInForTests - taken;
            Out.WriteLine($"left after the large block {left:N0}; at the checkpoint {last.Listed + taken:N0}, {taken:N0} of them waiting");
            Assert.InRange(last.Listed + taken, 1, left);
        }

        /// <summary>
        /// 4,000 contracts folded at 25 units each, then all written in one block at another weight. Grown to 41, they do not fit, though
        /// by the weight kept from their last fold they would: the start reads and folds no more than its budget and a row, and the rest
        /// waits. Shrunk to 17 from 41, they fit, though by the kept weight they would not: all are folded, with rows behind them too.
        /// </summary>
        [Theory]
        [InlineData(25, 41, false)]
        [InlineData(41, 17, true)]
        public async Task RowsOfAnotherWeightThanWhenFolded_AreCountedAsTheyAreNow(int was, int now, bool fits)
        {
            const int count = 4_000;
            var shipped = CheckpointAccumulator.FoldBudget;
            var budget = count * Math.Min(was, now) + 2 * was;
            List<SmartContractStateTrei> Rows(string name, int number, int units) { var n = CharactersOf(units); return Enumerable.Range(0, number).Select(i => Contract($"{name} {i}", n)).ToList(); }
            await Apply(Gate + 1);
            await Apply(Gate + 2);
            var rows = Rows("row", count, was);
            Write(Gate + 2, rows);
            CheckpointAccumulator.FoldBudget = shipped;
            Assert.Equal(count, (await Apply(Gate + 3)).Folded);
            CheckpointAccumulator.FoldBudget = budget;
            Write(Gate + 3, Rows("behind", 3 * budget / 25, 25));
            await Apply(Gate + 4);
            var characters = CharactersOf(now);
            foreach (var r in rows) r.ContractData = new string('\u6F22', characters);
            var work = Write(Gate + 4, rows);
            Assert.Equal(fits, work <= budget);

            var (read, passed) = (CheckpointAccumulator.RowsFoldReadForTests, CheckpointAccumulator.RowsPassedForTests);
            var start = await Apply(Gate + 5);
            (read, passed) = (CheckpointAccumulator.RowsFoldReadForTests - read, CheckpointAccumulator.RowsPassedForTests - passed);
            Out.WriteLine($"budget {budget:N0}, block {work:N0} units: {passed:N0} rows passed, {start.Chosen:N0} read whole to choose, {start.Folded:N0} keys folded from {read:N0} rows; {Pending():N0} waiting");
            var heaviest = Math.Max(was, now);
            if (fits) Assert.Equal((0, true), (Pending(), start.Folded >= count));
            else
            {
                Assert.InRange(Pending(), 1, count);
                // Every row folded weighs 25 at least; so does every one read to choose, at most a budget's worth for the block that is
                // found not to fit and a budget's worth again for what is folded instead.
                Assert.InRange(passed * CheckpointAccumulator.RowUnit + read * 25, 1, budget + heaviest);
                Assert.InRange(start.Chosen * 25, 1, 2 * (budget + heaviest));
            }
            for (var h = Gate + 6; h <= Gate + Epoch; h++) await Apply(h);
            await ApplyCheckpoint(Gate + Epoch);
        }
    }
}
