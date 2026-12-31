using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>Only after gossip checks and staging, including the signature, the sender's allowance and duplicate check.
    /// The deadline runs from receipt. If the block was not taken, the producer waits five minutes for another
    /// allowance, or until a block of theirs is stored. This affects peer transaction pacing only.</summary>
    internal sealed class StagedBlockArrival : IDisposable
    {
        internal const int ForMs = 4_000;
        private const int RetryAfterMs = 5 * 60 * 1_000;
        private static readonly Dictionary<string, long> Until = new();
        private static readonly Dictionary<string, StagedBlockArrival> BySigner = new();
        private static readonly HashSet<string> Seen = new();
        private static long _height, _latest;
        private static volatile StagedBlockArrival? _missedAtLock;
        private readonly string _source, _signer, _hash;
        private long _againAt = long.MaxValue; // still being judged

        private StagedBlockArrival(string source, Block block) => (_source, _signer, _hash) = (source, block.Validator, block.Hash);

        internal static bool Waiting => Environment.TickCount64 < Volatile.Read(ref _latest);

        internal static StagedBlockArrival? Count(Block block, string address, long arrived)
        {
            var source = RemoteIp.Source(address);
            var deadline = arrived + ForMs;
            lock (Until)
            {
                var now = Environment.TickCount64;
                if (deadline <= now || block.Height != Globals.LastBlock.Height + 1 || string.IsNullOrEmpty(block.Validator)) return null;
                // Different relays of one producer share the same allowance. A competing block
                // that lost its turn can still reach validation just as before.
                if (BySigner.TryGetValue(block.Validator, out var prior) && now < prior._againAt) return null;
                if (_height != block.Height)
                {
                    _height = block.Height;
                    Seen.Clear();
                }
                // A staged hash might be offered again once validation has taken it out of the staging map.
                if (Seen.Count >= BlockStaging.MaxStagedBlocks || !Seen.Add(block.Hash) || Until.ContainsKey(source)) return null;
                if (Until.Count >= BlockStaging.MaxStagedBlocks) return null;
                if (prior == null && BySigner.Count >= BlockStaging.MaxStagedBlocks)
                {
                    // Forget the oldest completed arrival first, never one still in progress.
                    var oldest = BySigner.Values.MinBy(a => a._againAt)!;
                    if (oldest._againAt == long.MaxValue) return null;
                    BySigner.Remove(oldest._signer);
                }
                Until.Add(source, deadline);
                if (deadline > _latest) Volatile.Write(ref _latest, deadline);
                var arrival = new StagedBlockArrival(source, block);
                BySigner[block.Validator] = arrival;
                return arrival;
            }
        }

        // Only the validation lock's holder sets this. The first block still counts for the
        // entire validation even when its arrival allowance has already run out.
        internal static void Judging(Block? block)
        {
            if (string.IsNullOrEmpty(block?.Validator)) return;
            lock (Until)
                if (BySigner.TryGetValue(block.Validator, out var prior) && prior._againAt != long.MaxValue)
                    _missedAtLock = prior;
        }

        internal static bool LockCounts => _missedAtLock is not { } prior || Environment.TickCount64 >= prior._againAt;

        internal static void Judged() => _missedAtLock = null;

        // One call can drain several batches before the receiving hub returns.
        // End only the allowance of a block from the batch just decided.
        internal static void Decided(Block? block)
        {
            if (string.IsNullOrEmpty(block?.Validator)) return;
            lock (Until)
                if (BySigner.TryGetValue(block.Validator, out var arrival) && arrival._hash == block.Hash)
                    arrival.Dispose();
        }

        // A block stored by any path restores its producer's allowance. Disposing an
        // older arrival changes only that object, never a later one for the same producer.
        internal static void Taken(Block block)
        {
            if (string.IsNullOrEmpty(block.Validator)) return;
            lock (Until)
            {
                if (BySigner.Remove(block.Validator, out var arrival)) arrival.Dispose();
                if (_missedAtLock?._signer == block.Validator) _missedAtLock = null;
            }
        }

        internal static int RememberedForTests { get { lock (Until) return BySigner.Count; } }

        public void Dispose()
        {
            lock (Until)
            {
                if (_againAt != long.MaxValue) return;
                _againAt = Environment.TickCount64 + RetryAfterMs;
                if (Until.Remove(_source, out var deadline) && deadline == _latest)
                    Volatile.Write(ref _latest, Until.Count == 0 ? 0 : Until.Values.Max());
            }
        }
    }
}
