using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Two nodes that apply the same blocks: what one node alone knows (the order its store holds rows in, what a thread remembers, when it
    /// looked, what it kept in memory) must never decide what a block does. The blocks a test applies are recorded with the settings of
    /// each; then they are applied again from the start by a plain node and by one that knows as little as a node can: every in-memory help
    /// let go before each block's start and each transaction, the kept payments' limits at nothing, each block on a new thread, its rows
    /// written again in another order now and then, and a snapshot restored now and then, the blocks since it (one to five) applied again.
    /// After every block both are compared: every row of the attestation state, every account, and what a check of some transactions says.
    /// </summary>
    public abstract partial class BtcAttestTestBase
    {
        /// <summary>The settings a block was applied with: the activation heights and the tests' own sizes, budgets and switches.</summary>
        protected sealed record BlockSettings(long[] Heights, object?[] Switches);

        /// <summary>While a test sets it, every block applied is added, with its settings.</summary>
        protected static List<(VfxBlock Block, BlockSettings Settings)>? RecordedBlocks;
        /// <summary>The tip before the first block recorded.</summary>
        protected static VfxBlock RecordedTipBefore = null!;
        /// <summary>The state after each block recorded, as the test's own run left it (<see cref="StateAsText"/>).</summary>
        protected static readonly List<string> RecordedStates = new();
        /// <summary>What a test wrote to the state outside a block while recording, by the block it came before: written again before it.</summary>
        protected static readonly Dictionary<int, List<Action>> RecordedOutside = new();

        /// <summary>The snapshot of the state when the recording began: each node applies the blocks again from it.</summary>
        private static int _recordedFrom;

        /// <summary>
        /// From now on every block applied, and every write outside a block (<see cref="OutsideABlock"/>), is recorded; the state now is kept
        /// in a snapshot, as a node keeps one, for the nodes to start from.
        /// </summary>
        protected static async Task BeginRecording()
        {
            await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height);
            _recordedFrom = VerifiedXCore.Services.StateSnapshotService.GetSlots().First(x => x.Height == Globals.LastBlock.Height).SlotId;
            RecordedTipBefore = Globals.LastBlock;
            RecordedOutside.Clear();
            RecordedStates.Clear();
            RecordedBlocks = new();
        }

        /// <summary>A write of the test's own to the state outside a block (a burn Base attests, say): done, and done again before the same block on a replay.</summary>
        protected static void OutsideABlock(Action write)
        {
            write();
            if (RecordedBlocks == null) return;
            if (!RecordedOutside.TryGetValue(RecordedBlocks.Count, out var writes)) RecordedOutside[RecordedBlocks.Count] = writes = new List<Action>();
            writes.Add(write);
        }

        private static readonly FieldInfo[] HeightSettings = typeof(Globals).GetFields(BindingFlags.Static | BindingFlags.Public)
            .Where(f => f.FieldType == typeof(long) && f.Name.EndsWith("Height") && !f.IsLiteral && !f.IsInitOnly).ToArray();

        private static readonly FieldInfo[] SwitchSettings = new[] { typeof(BtcWithdrawals), typeof(BtcAttestRules), typeof(BtcWithdrawalSigner), typeof(BtcAttestStore) }
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(f => !f.IsLiteral && !f.IsInitOnly && f.GetCustomAttribute<ThreadStaticAttribute>() == null
                && (f.Name.EndsWith("ForTests") || f.Name.EndsWith("Override"))
                && (Nullable.GetUnderlyingType(f.FieldType) != null || f.FieldType == typeof(bool) || f.FieldType == typeof(string)))
            .ToArray();

        protected static BlockSettings SettingsNow() =>
            new(HeightSettings.Select(f => (long)f.GetValue(null)!).ToArray(), SwitchSettings.Select(f => f.GetValue(null)).ToArray());

        protected static BlockSettings ReadingTurnsEachTime(BlockSettings settings)
        {
            var turn = Array.FindIndex(SwitchSettings, f => f.DeclaringType == typeof(BtcWithdrawals)
                && f.Name == nameof(BtcWithdrawals.ReadTurnEachTimeForTests));
            var switches = (object?[])settings.Switches.Clone();
            switches[turn] = true;
            return settings with { Switches = switches };
        }

        protected static void Use(BlockSettings settings)
        {
            for (var i = 0; i < HeightSettings.Length; i++) HeightSettings[i].SetValue(null, settings.Heights[i]);
            for (var i = 0; i < SwitchSettings.Length; i++) SwitchSettings[i].SetValue(null, settings.Switches[i]);
        }

        /// <summary>Every row of the attestation state and every account, each as text, in one order.</summary>
        protected static string StateAsText() => string.Join("\n", BtcAttestStore.AllCollections
            .SelectMany(c => DbContext.DB_BtcAttest.GetCollection(c).FindAll().Select(d => c + " " + LiteDB.JsonSerializer.Serialize(d)))
            .Concat(StateData.GetAccountStateTrei().FindAll().Select(a => "account " + Newtonsoft.Json.JsonConvert.SerializeObject(new { a.Key, a.Balance, a.LockedBalance, a.Nonce, a.TokenAccounts, a.LastModifiedHeight })))
            .OrderBy(t => t, StringComparer.Ordinal));

        /// <summary>A thread of its own that runs each piece of work given to it, and ends when let go.</summary>
        protected sealed class NodeThread : IDisposable
        {
            private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new();
            public NodeThread() { new System.Threading.Thread(() => { foreach (var w in _work.GetConsumingEnumerable()) w(); }) { IsBackground = true }.Start(); }
            public T Run<T>(Func<Task<T>> work)
            {
                var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                _work.Add(() => { try { done.SetResult(work().GetAwaiter().GetResult()); } catch (Exception ex) { done.SetException(ex); } });
                return done.Task.GetAwaiter().GetResult();
            }
            public void Dispose() => _work.CompleteAdding();
        }

        /// <summary>The rows of these collections written again, the last first: the same rows, held by the store in the other order.</summary>
        private static void InTheOtherOrder(params string[] collections)
        {
            foreach (var name in collections)
            {
                var col = DbContext.DB_BtcAttest.GetCollection(name);
                var all = col.FindAll().ToList();
                col.DeleteAll();
                foreach (var doc in Enumerable.Reverse(all)) col.Insert(doc);
            }
        }

        /// <summary>
        /// The recorded blocks applied again from the start of the recording (<paramref name="before"/>: the tip then). After each block, the
        /// state as text and what <paramref name="checks"/> says. With <paramref name="knowingLittle"/>, the node that knows as little as a
        /// node can (see the class), its choices drawn from it; the blocks it applies again after a restore are compared too. Gives, for each
        /// block, what it was compared on, and the steps that node took.
        /// </summary>
        protected async Task<(List<string> AfterEach, List<string> Steps, List<string> States)> ApplyAgain(List<(VfxBlock Block, BlockSettings Settings)> blocks, VfxBlock before,
            Func<Task<string>> checks, Random? knowingLittle)
        {
            // The state when the recording began, restored as a node restores a snapshot.
            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
            if (!VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(_recordedFrom)) throw new InvalidOperationException("the recording's first state did not restore");
            BtcWithdrawals.ForgetNodeMemoryForTests();
            KeptPaymentsCache.ClearForTests();
            BtcAttestStore.RebuildPaymentSizes();
            StateWriteContext.Clear();
            Globals.LastBlock = before;
            var afterEach = new List<string>();
            var steps = new List<string>();
            var states = new List<string>();
            var priorStep = (StateData.ApplyStepForTests, StateData.TxApplyForTests);
            if (knowingLittle != null)
            {
                StateData.ApplyStepForTests = _ => BtcWithdrawals.ForgetNodeMemoryForTests();
                StateData.TxApplyForTests = _ => BtcWithdrawals.ForgetNodeMemoryForTests();
            }
            var thread = new NodeThread();
            try
            {
                (long Height, int SlotId, int Index, VfxBlock Tip)? snapshot = null;
                async Task<string> Apply(int index)
                {
                    var (block, settings) = blocks[index];
                    Use(settings);
                    if (RecordedOutside.TryGetValue(index, out var writes)) foreach (var write in writes) write();
                    if (knowingLittle != null)
                    {
                        (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (1, 1);
                        thread.Dispose();
                        thread = new NodeThread();
                    }
                    var applied = thread.Run(() => StateData.UpdateTreis(block));
                    if (!applied) throw new InvalidOperationException($"block {block.Height} did not apply again{(knowingLittle != null ? " on the node that knows little" : "")}");
                    Globals.LastBlock = block;
                    var state = StateAsText();
                    if (states.Count == index) states.Add(state);
                    if (knowingLittle != null)
                    {
                        // The checks too on a thread of their own, with nothing kept.
                        using var checking = new NodeThread();
                        return state + "\n" + checking.Run(async () => { BtcWithdrawals.ForgetNodeMemoryForTests(); return await checks(); });
                    }
                    return state + "\n" + await checks();
                }
                for (var i = 0; i < blocks.Count; i++)
                {
                    if (knowingLittle != null)
                    {
                        if (knowingLittle.Next(8) == 0)
                        {
                            InTheOtherOrder(BtcAttestStore.Withdrawals, BtcAttestStore.Payments, BtcAttestStore.Coins);
                            steps.Add($"{blocks[i].Block.Height}: rows in the other order");
                        }
                        if (snapshot == null && knowingLittle.Next(10) == 0 && Globals.LastBlock.Height > 0)
                        {
                            await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height);
                            var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().FirstOrDefault(x => x.Height == Globals.LastBlock.Height);
                            if (slot != null) snapshot = (Globals.LastBlock.Height, slot.SlotId, i, Globals.LastBlock);
                        }
                        else if (snapshot is { } taken && i - taken.Index >= 1 + knowingLittle.Next(5))
                        {
                            // Rolled back to the snapshot (as a node rolls back blocks), and the blocks since applied again.
                            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                            if (!VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(taken.SlotId))
                                throw new InvalidOperationException($"the snapshot at {taken.Height} did not restore");
                            BtcWithdrawals.ForgetNodeMemoryForTests();
                            BtcAttestStore.RebuildPaymentSizes();
                            FixedFigures.WorkOutAll(DbContext.DB_BtcAttest);
                            Globals.LastBlock = taken.Tip;
                            steps.Add($"{blocks[i].Block.Height}: back to {taken.Height}, {i - taken.Index} blocks again");
                            for (var again = taken.Index; again < i; again++)
                            {
                                var state = await Apply(again);
                                if (state != afterEach[again]) { afterEach.Add("applied again after the restore, block " + blocks[again].Block.Height + ":\n" + state); return (afterEach, steps, states); }
                            }
                            snapshot = null;
                        }
                    }
                    afterEach.Add(await Apply(i));
                }
            }
            finally
            {
                thread.Dispose();
                (StateData.ApplyStepForTests, StateData.TxApplyForTests) = priorStep;
                (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (null, null);
            }
            return (afterEach, steps, states);
        }

        /// <summary>Where two runs first differ: the block, and a few lines of each that the other does not have; null when alike.</summary>
        protected static string? FirstDifference(List<(VfxBlock Block, BlockSettings Settings)> blocks, List<string> one, List<string> other)
        {
            for (var b = 0; b < Math.Max(one.Count, other.Count); b++)
            {
                if (b < one.Count && b < other.Count && one[b] == other[b]) continue;
                if (b >= one.Count || b >= other.Count) return $"one run stopped at block {b}: {(b < other.Count ? other[b].Split('\n')[0] : one[b].Split('\n')[0])}";
                var x = one[b].Split('\n');
                var y = other[b].Split('\n');
                return $"block {blocks[Math.Min(b, blocks.Count - 1)].Block.Height} ({b + 1} of {blocks.Count}):\n  {string.Join("\n  ", x.Except(y).Take(3).Select(l => l.Length > 700 ? l[..700] : l))}\nagainst\n  {string.Join("\n  ", y.Except(x).Take(3).Select(l => l.Length > 700 ? l[..700] : l))}";
            }
            return null;
        }
    }
}
