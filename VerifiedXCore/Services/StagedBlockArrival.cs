using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>Only after gossip checks and staging, including the signature, the sender's allowance and duplicate check.
    /// The deadline runs from receipt, even when checking the block or reaching the lock takes time. The lock itself
    /// counts for as long as it is held. No timer or pool thread is needed to end this allowance.</summary>
    internal sealed class StagedBlockArrival : IDisposable
    {
        internal const int ForMs = 4_000;
        private static readonly Dictionary<string, long> Until = new();
        private static readonly HashSet<string> Seen = new();
        private static long _height, _latest;
        private readonly string _source;

        private StagedBlockArrival(string source) => _source = source;

        internal static bool Waiting => Environment.TickCount64 < Volatile.Read(ref _latest);

        internal static StagedBlockArrival? Count(Block block, string address, long arrived)
        {
            var source = RemoteIp.Source(address);
            var deadline = arrived + ForMs;
            lock (Until)
            {
                if (deadline <= Environment.TickCount64 || block.Height != Globals.LastBlock.Height + 1) return null;
                if (_height != block.Height)
                {
                    _height = block.Height;
                    Seen.Clear();
                }
                // A staged hash might be offered again once validation has taken it out of the staging map.
                if (Seen.Count >= BlockStaging.MaxStagedBlocks || !Seen.Add(block.Hash) || Until.ContainsKey(source)) return null;
                Until.Add(source, deadline);
                if (deadline > _latest) Volatile.Write(ref _latest, deadline);
                return new StagedBlockArrival(source);
            }
        }

        public void Dispose()
        {
            lock (Until)
            {
                if (Until.Remove(_source, out var deadline) && deadline == _latest)
                    Volatile.Write(ref _latest, Until.Count == 0 ? 0 : Until.Values.Max());
            }
        }
    }
}
