using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whole blocks applied by the node's own StateData.UpdateTreis, checkpoints every 50 blocks, the
    /// set hash and its folds live from block 600 with the shipped budget. The first checkpoint (600) is built whole at the
    /// start of block 601; an epoch is blocks 601 to 650, and its checkpoint is computed at the start of block 651.
    /// </summary>
    public abstract class CheckpointBlockApplyHarness : IDisposable
    {
        protected const long Gate = 600;
        protected const long Seed = 590;
        protected const int Epoch = 50;

        protected readonly ITestOutputHelper Out;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long Vote, long Epoch, long Defaults, long Format, long Acc, long Fold, long Ledger, long Multi) _prior =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight, Globals.VaultLedgerHeight, Globals.V2TransferMultiHeight);
        private readonly int _priorBudget = CheckpointAccumulator.FoldBudget;
        private readonly int _priorReadAgain = CheckpointAccumulator.ReadAgainBudget;
        private readonly (int Large, int WhereMet) _priorLines = (CheckpointAccumulator.LargeRowWork, CheckpointAccumulator.FoldWhereMetWork);
        private readonly long _priorApplied = StateData.StateAppliedThrough;
        private readonly Block _priorLast = Globals.LastBlock;

        private readonly Dictionary<long, long> _began = new();
        private readonly Dictionary<long, double> _start = new();
        private readonly Dictionary<long, double> _cpuBegan = new();
        private readonly Dictionary<long, double> _cpu = new();   // processor time of the whole process, so with the garbage collector's
        private static double CpuMs()
        {
            if (!OperatingSystem.IsMacOS()) { using var p = Process.GetCurrentProcess(); return p.TotalProcessorTime.TotalMilliseconds; }
            // .NET 6 reports the processor time in clock ticks as if they were nanoseconds on Apple processors: asked of the system.
            var usage = new byte[256];   // struct rusage: user and system time first, each seconds (8 bytes) and microseconds (4, padded)
            if (getrusage(0, usage) != 0) return double.NaN;
            return (BitConverter.ToInt64(usage, 0) + BitConverter.ToInt64(usage, 16)) * 1000.0 + (BitConverter.ToInt32(usage, 8) + BitConverter.ToInt32(usage, 24)) / 1000.0;
        }
        [System.Runtime.InteropServices.DllImport("libc")] private static extern int getrusage(int who, byte[] usage);
        private readonly HashSet<long> _checkWhole = new();
        private readonly Dictionary<long, bool> _whole = new();

        protected CheckpointBlockApplyHarness(ITestOutputHelper output)
        {
            Out = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), $"ckapply_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FinalityVoteHeight = Gate;
            Globals.FinalityEpochBlocks = Epoch;
            Globals.CommitmentDefaultFieldsHeight = Gate;
            Globals.CommitmentFormatV3Height = Gate;
            Globals.CommitmentAccumulatorHeight = Gate;
            Globals.CheckpointFoldHeight = Gate;
            Globals.VaultLedgerHeight = 500;
            Globals.V2TransferMultiHeight = 500;
            var (cpu, spin) = (CpuMs(), Stopwatch.StartNew());
            while (spin.ElapsedMilliseconds < 200) { }
            Out.WriteLine($"processor time measured for a busy loop of 200 ms: {CpuMs() - cpu:N0} ms; {Environment.ProcessorCount} cores");
            StateData.ApplyStepForTests = h => { _cpuBegan[h] = CpuMs(); _began[h] = Stopwatch.GetTimestamp(); };
            StateData.BlockStartStepForTests = h =>
            {
                _start[h] = (Stopwatch.GetTimestamp() - _began[h]) * 1000.0 / Stopwatch.Frequency;
                _cpu[h] = CpuMs() - _cpuBegan[h];
                // Before the block's own transactions, the state is the one the checkpoint before it commits to: built whole here,
                // it must give the commitment the block's start just stored (not timed, and not judged by the apply's own catches).
                if (!_checkWhole.Remove(h)) return;
                var row = CheckpointCommitment.At(h - 1);
                _whole[h - 1] = row != null && CheckpointCommitment.Compute(h - 1, row.Previous).Commitment == row.Commitment;
            };
            StateWriteContext.SetHeight(Seed);
            try { WorldTrei.GetWorldTrei().Insert(new WorldTrei { VaultLedgerMovedHeight = 500, StateRoot = "" }); }
            finally { StateWriteContext.Clear(); }
            StateData.NoteStateAppliedThrough(Gate - 1);
            CheckpointAccumulator.ReadAgainBudget = 0;                      // a row a fold misses is not taken in by the re-read
            Globals.LastBlock = NewBlock(Gate - 1);
        }

        public virtual void Dispose()
        {
            StateData.ApplyStepForTests = null;
            StateData.BlockStartStepForTests = null;
            CheckpointAccumulator.FoldForTests = null;
            CheckpointAccumulator.FoldBudget = _priorBudget;
            CheckpointAccumulator.ReadAgainBudget = _priorReadAgain;
            (CheckpointAccumulator.LargeRowWork, CheckpointAccumulator.FoldWhereMetWork) = _priorLines;
            StateData.NoteStateAppliedThrough(_priorApplied);
            try { DbContext.CloseDB(); } catch { }
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight, Globals.VaultLedgerHeight, Globals.V2TransferMultiHeight) = _prior;
            Globals.LastBlock = _priorLast;
            Globals.CustomPath = _priorCustomPath;
            StateWriteContext.Clear();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── Blocks ────────────────────────────────────────────────────────────────────────────

        protected static Block NewBlock(long height, List<Transaction>? txs = null) => new Block
        {
            Height = height, Timestamp = 1_800_000_000 + height * 12, Hash = $"block{height}", PrevHash = $"block{height - 1}", StateRoot = $"root{height}",
            Transactions = txs ?? new List<Transaction>(),
        };

        protected sealed record Applied(long Height, double StartMs, double CpuMs, double ApplyMs, long Folded, long Read, long Listed, long Chosen);

        /// <summary>Applies one block as a node applies it, and measures its start (the set hash's step) and the whole apply.</summary>
        protected async Task<Applied> Apply(long height, List<Transaction>? txs = null)
        {
            var (folded, read, listed, chosen) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.KeysReadForTests,
                CheckpointAccumulator.RowsListedForTests, CheckpointAccumulator.RowsChosenFromForTests);
            var block = NewBlock(height, txs);
            var watch = Stopwatch.StartNew();
            var inFull = await StateData.UpdateTreis(block);
            watch.Stop();
            if (!inFull) await PrintErrorLog(height);
            Assert.True(inFull, $"block {height} was not applied in full");
            Globals.LastBlock = block;
            return new Applied(height, _start[height], _cpu[height], watch.Elapsed.TotalMilliseconds, CheckpointAccumulator.KeysFoldedForTests - folded,
                CheckpointAccumulator.KeysReadForTests - read, CheckpointAccumulator.RowsListedForTests - listed, CheckpointAccumulator.RowsChosenFromForTests - chosen);
        }

        /// <summary>What the node logged as errors, before the temp folder goes: the first entries say what stopped the block's apply.</summary>
        private async Task PrintErrorLog(long height)
        {
            await Task.Delay(2000);   // the log is written on another task
            foreach (var file in Directory.GetFiles(_tempRoot, "errorlog*", SearchOption.AllDirectories))
            {
                var lines = File.ReadAllLines(file).Where(l => l.Length > 0).ToList();
                Out.WriteLine($"block {height} not applied in full; {Path.GetFileName(file)} has {lines.Count:N0} lines, the first and last of them:");
                foreach (var line in lines.Take(25).Concat(lines.Skip(Math.Max(25, lines.Count - 5)))) Out.WriteLine("   " + (line.Length > 700 ? line[..700] : line));
            }
        }

        /// <summary>
        /// Applies the block after checkpoint <paramref name="checkpoint"/> and checks, at its start and before its own transactions, that
        /// the commitment stored for the checkpoint is the one built whole from the same state.
        /// </summary>
        protected async Task<Applied> ApplyCheckpoint(long checkpoint, List<Transaction>? txs = null)
        {
            _checkWhole.Add(checkpoint + 1);
            var applied = await Apply(checkpoint + 1, txs);
            Assert.True(_whole.TryGetValue(checkpoint, out var same) && same, $"checkpoint {checkpoint}'s stored commitment is not the one built whole");
            Out.WriteLine($"checkpoint {checkpoint}: stored commitment equals the whole build of the same state");
            return applied;
        }

        /// <summary>Checkpoint <paramref name="checkpoint"/>'s stored commitment is the one built whole from the same state (only while no later block wrote).</summary>
        protected void CommitmentIsTheOneBuiltWhole(long checkpoint)
        {
            var row = CheckpointCommitment.At(checkpoint)!;
            Assert.Equal(CheckpointCommitment.Compute(checkpoint, row.Previous).Commitment, row.Commitment);
        }

        protected void Print(string what, Applied a) =>
            Out.WriteLine($"{what,-34} block {a.Height}: start {a.StartMs,9:N1} ms (CPU {a.CpuMs,9:N1}), whole apply {a.ApplyMs,9:N1} ms; keys folded {a.Folded,7:N0}, read to fold {a.Chosen,7:N0}; checkpoint keys {a.Read,8:N0}, rows listed {a.Listed,8:N0}");

        // ── State ─────────────────────────────────────────────────────────────────────────────

        protected static string Address(string seed) => "R" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..33];

        protected static string Uid(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..32].ToLowerInvariant() + ":1700000000";

        protected static void At(long height, Action write)
        {
            StateWriteContext.SetHeight(height);
            try { write(); } finally { StateWriteContext.Clear(); }
        }

        protected static void SeedAccounts(IEnumerable<string> addresses) => At(Seed, () =>
            StateData.GetAccountStateTrei().InsertBulkSafe(addresses.Select(a => new AccountStateTrei { Key = a, Balance = 1M, Nonce = 0, StateRoot = "root" }).ToList()));

        /// <summary>Vaults whose ledgers have moved into their own collection, each holder with the smallest position on every one.</summary>
        protected static void SeedVaults(IReadOnlyList<string> vaults, IReadOnlyCollection<string> holders, decimal each = 0.0001M) => At(Seed, () =>
        {
            foreach (var uid in vaults)
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei
                {
                    SmartContractUID = uid, ContractData = VbtcTestContracts.VbtcV2ContractData, OwnerAddress = Address("vault owner"), MinterAddress = Address("vault owner"),
                    LedgerMoved = true, LedgerHolders = holders.Count, LedgerNegative = 0M,
                });
            foreach (var uid in vaults)
                VaultLedgerStore.Entries().InsertBulk(holders.Select(h => new VaultLedgerEntry
                {
                    Id = VaultLedgerStore.EntryId(uid, h), ContractUid = uid, Address = h, Balance = each, LastModifiedHeight = Seed,
                }));
        });

        /// <summary>
        /// A token contract with <paramref name="topics"/> vote topics at the lengths a topic may have (name 128, description
        /// 1,600 characters), as TokenVoteTopicCreate() writes them.
        /// </summary>
        protected static void SeedToken(string uid, string owner, int topics) => At(Seed, () =>
            SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = uid, OwnerAddress = owner, MinterAddress = owner, IsToken = true, ContractData = VbtcTestContracts.PlainNftContractData,
                TokenDetails = new TokenDetails
                {
                    TokenName = "Heavy", TokenTicker = "HVY", ContractOwner = owner, TokenVoting = true, DecimalPlaces = 2, StartingSupply = 0, CurrentSupply = 0,
                    TokenTopicList = Enumerable.Range(0, topics).Select(t => new TokenVoteTopic
                    {
                        SmartContractUID = uid, TopicUID = $"{t:D8}1700000000", TopicName = new string('n', 128), TopicDescription = new string('d', 1600),
                        MinimumVoteRequirement = 1, BlockHeight = Seed, TokenHolderCount = 1, TopicCreateDate = 1_700_000_000, VotingEndDate = 1_900_000_000,
                    }).ToList(),
                },
            }));

        protected static long WorkOfContract(string uid) => CheckpointAccumulator.WorkOf(
            DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI).FindOne(BsonExpression.Create("SmartContractUID = @0", uid)));

        // ── Transactions ──────────────────────────────────────────────────────────────────────

        private static long _hash;
        private static Transaction Tx(TransactionType type, string from, string to, decimal amount, long nonce, string? data) => new Transaction
        {
            Hash = $"tx{++_hash}", TransactionType = type, FromAddress = from, ToAddress = to, Amount = amount, Fee = 0.00001M, Nonce = nonce,
            Timestamp = 1_800_000_000, Data = data,
        };

        protected static Transaction Pay(string from, string to, decimal amount, long nonce) => Tx(TransactionType.TX, from, to, amount, nonce, null);

        protected static Transaction Pause(string owner, string uid, long nonce) => Tx(TransactionType.FTKN_TX, owner, "Token_Base", 0M, nonce,
            JsonConvert.SerializeObject(new { Function = "TokenPause()", ContractUID = uid, FromAddress = owner, Pause = true }));

        /// <summary>One transfer over many vaults, moving the sender's whole (smallest) position on each.</summary>
        protected static Transaction MultiTransfer(string from, string to, IReadOnlyList<string> vaults, long nonce, decimal each = 0.0001M) =>
            Tx(TransactionType.VBTC_V2_TRANSFER, from, to, 0M, nonce, JsonConvert.SerializeObject(new
            {
                Function = VBTCService.MultiTransferFunction, FromAddress = from, ToAddress = to, TotalAmount = each * vaults.Count,
                Inputs = vaults.Select(v => new { SCUID = v, Amount = each }).ToArray(),
            }));
    }
}
