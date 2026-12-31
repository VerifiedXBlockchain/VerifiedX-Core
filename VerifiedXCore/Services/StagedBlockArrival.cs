using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>One allowance per producer, shared by copies of the same block. A copy's certificate
    /// and transaction signatures can differ without changing its hash. Only peer transaction pacing
    /// depends on this allowance, never whether a block is judged or taken.</summary>
    internal sealed class StagedBlockArrival : IDisposable
    {
        internal const int ForMs = 4_000;
        private const int CopiesForMs = 20_000; // allow another poll for the block
        private const int RetryAfterMs = 5 * 60 * 1_000;
        private sealed record Allowance(string Hash, long Opened, long Order)
        {
            public long Until => Opened + CopiesForMs;
        }

        private static readonly Dictionary<string, Allowance> BySigner = new();
        private static readonly Dictionary<string, StagedBlockArrival> BySource = new();
        private static readonly Dictionary<Block, StagedBlockArrival> ByCopy = new(ReferenceEqualityComparer.Instance);
        private static long _latest, _order;
        private static volatile bool _lockCounts = true;
        private readonly string _source;
        private readonly Block _copy;
        private readonly long _until;

        private StagedBlockArrival(string source, Block copy, long until) => (_source, _copy, _until) = (source, copy, until);

        internal static Func<long>? ClockForTests;
        private static long Now => ClockForTests?.Invoke() ?? Environment.TickCount64;
        internal static bool Waiting => Now < Volatile.Read(ref _latest);

        // Under BySigner. The five minutes start at the end of the original window,
        // not the arrival or the verdict of the last copy.
        private static Allowance? Current(string signer, long now) =>
            BySigner.TryGetValue(signer, out var prior) && now < prior.Until + RetryAfterMs ? prior : null;

        private static Allowance Open(Block block, long arrived)
        {
            if (BySigner.Count >= BlockStaging.MaxStagedBlocks && !BySigner.ContainsKey(block.Validator))
                BySigner.Remove(BySigner.MinBy(pair => (pair.Value.Opened, pair.Value.Order)).Key);
            return BySigner[block.Validator] = new Allowance(block.Hash, arrived, ++_order);
        }

        // Gossip has checked the header hash and producer's signature and staged this copy.
        internal static StagedBlockArrival? Count(Block block, string address, long arrived)
        {
            var source = RemoteIp.Source(address);
            lock (BySigner)
            {
                var now = Now;
                if (arrived + ForMs <= now || block.Height != Globals.LastBlock.Height + 1 ||
                    string.IsNullOrEmpty(block.Validator) || string.IsNullOrEmpty(block.Hash)) return null;
                if (BySource.TryGetValue(source, out var waiting))
                {
                    if (now < waiting._until) return null;
                    waiting.End();
                }
                if (ByCopy.TryGetValue(block, out var copy))
                {
                    if (now < copy._until) return null;
                    copy.End();
                }
                if (BySource.Count >= BlockStaging.MaxStagedBlocks)
                {
                    var first = BySource.Values.MinBy(a => a._until)!;
                    if (now < first._until) return null;
                    first.End();
                }

                var allowance = Current(block.Validator, now) ?? Open(block, arrived);
                if (allowance.Hash != block.Hash || now >= allowance.Until) return null;
                var deadline = Math.Min(arrived + ForMs, allowance.Until);
                var arrival = new StagedBlockArrival(source, block, deadline);
                BySource.Add(source, arrival);
                ByCopy.Add(block, arrival);
                if (deadline > _latest) Volatile.Write(ref _latest, deadline);
                return arrival;
            }
        }

        // Decide once for the entire time this validation holds the lock. A direct arrival
        // with no allowance must first prove the hash and signature before opening one.
        internal static long? Judging(Block? block)
        {
            if (string.IsNullOrEmpty(block?.Validator)) return null;
            lock (BySigner)
            {
                var now = Now;
                if (Current(block.Validator, now) is not { } prior) return now;
                _lockCounts = prior.Hash == block.Hash && now < prior.Until;
                return null;
            }
        }

        internal static void HeaderChecked(Block block, long arrived)
        {
            lock (BySigner)
                if (block.Height == Globals.LastBlock.Height + 1 && Current(block.Validator, Now) == null)
                    Open(block, arrived);
        }

        internal static bool LockCounts => _lockCounts;
        internal static void Judged() => _lockCounts = true;

        // One call can drain several batches. Another copy of this hash may still be waiting.
        internal static void Decided(Block? block)
        {
            if (block == null) return;
            lock (BySigner)
                if (ByCopy.TryGetValue(block, out var arrival)) arrival.End();
        }

        internal static void Taken(Block block)
        {
            if (string.IsNullOrEmpty(block.Validator)) return;
            lock (BySigner) BySigner.Remove(block.Validator);
        }

        internal static int RememberedForTests { get { lock (BySigner) return BySigner.Count; } }

        public void Dispose()
        {
            lock (BySigner) End();
        }

        private void End()
        {
            if (!BySource.TryGetValue(_source, out var arrival) || arrival != this) return;
            BySource.Remove(_source);
            ByCopy.Remove(_copy);
            if (_until == _latest)
                Volatile.Write(ref _latest, BySource.Count == 0 ? 0 : BySource.Values.Max(a => a._until));
        }
    }
}
