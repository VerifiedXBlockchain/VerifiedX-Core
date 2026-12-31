using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>One allowance per producer at the next height, shared by copies of the same block. A copy's certificate
    /// and transaction signatures can differ without changing its hash. Only peer transaction pacing
    /// depends on this allowance, never whether a block is judged or taken.</summary>
    internal sealed class StagedBlockArrival : IDisposable
    {
        internal const int ForMs = 4_000;
        private const int CopiesForMs = 20_000; // allow another poll for the block
        private const int RetryAfterMs = 5 * 60 * 1_000;
        private sealed record Allowance(long Height, string Hash, bool Certified, long Opened, long Order)
        {
            // The certified hash keeps priority through this height. Only its individual arrivals time out.
            public bool CountsAt(long at) => Certified || at - Opened < CopiesForMs;
        }

        private static readonly Dictionary<string, Allowance> BySigner = new();
        private static readonly Dictionary<string, StagedBlockArrival> BySource = new();
        private static readonly Dictionary<Block, StagedBlockArrival> ByCopy = new(ReferenceEqualityComparer.Instance);
        private static volatile StagedBlockArrival? _latest;
        private static long _order;
        private static int _reported;
        private static volatile bool _lockCounts = true;
        private readonly string _source;
        private readonly Block _copy;
        private readonly long _until;

        private StagedBlockArrival(string source, Block copy, long until) => (_source, _copy, _until) = (source, copy, until);

        internal static Func<long>? ClockForTests;
        private static long Now => ClockForTests?.Invoke() ?? Environment.TickCount64;
        internal static bool Waiting => _latest is { } last && Now < last._until && Next(last._copy, Globals.LastBlock);

        // The older header format does not bind the height. A block must extend this tip.
        private static bool Next(Block block, Block? tip) => tip != null &&
            block.Height == tip.Height + 1 && !string.IsNullOrEmpty(tip.Hash) && block.PrevHash == tip.Hash;

        // Under BySigner. Another hash must wait for the next height when a certificate was
        // required. Otherwise the producer can try again five minutes after the window ends.
        private static Allowance? Current(Block block, long now) =>
            BySigner.TryGetValue(block.Validator, out var prior) && prior.Height == block.Height &&
            (prior.Certified || now - prior.Opened < CopiesForMs + RetryAfterMs) ? prior : null;

        private static Allowance Open(Block block, long arrived, bool certified)
        {
            if (BySigner.Count >= BlockStaging.MaxStagedBlocks && !BySigner.ContainsKey(block.Validator))
                BySigner.Remove(BySigner.MinBy(pair => (pair.Value.Opened, pair.Value.Order)).Key);
            return BySigner[block.Validator] = new Allowance(block.Height, block.Hash, certified, arrived, ++_order);
        }

        // The check is only for priority. A block already staged must still reach validation
        // if the committee cannot be read. A null answer grants no allowance.
        private static bool? Certified(Block block, bool checkedInValidation)
        {
            // The verdict on a carried record is remembered, and on arrival the tip's state may still be written.
            // Such a block gets its priority at HeaderChecked, under the validation lock.
            if (!checkedInValidation && block.MembershipRecord != null) return null;
            try
            {
                if (!ConsensusCertificateVerifier.Required(block)) return false;
                if (checkedInValidation) return true;
                if (block.ConsensusCertificate == null) return null;
                return ConsensusCertificateVerifier.HasValidCertificate(block.ForCertificateCheck()) ? true : null;
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _reported, 1) == 0)
                    ErrorLogUtility.LogError($"Could not check block priority at height {block.Height}: {ex.Message}", nameof(StagedBlockArrival));
                return null;
            }
        }

        // Gossip has checked the header hash and producer's signature and staged this copy.
        internal static StagedBlockArrival? Count(Block block, string address, long arrived)
        {
            var source = RemoteIp.Source(address);
            lock (BySigner)
            {
                var now = Now;
                if (!MayCount(block, source, arrived, now)) return null;
                if (Current(block, now) is { } prior) return Start(prior, now);
            }

            // Neither committee reads nor signature checks hold up other producers. A copy
            // could have opened the window, the source been used or the tip moved meanwhile.
            var certified = Certified(block, checkedInValidation: false);
            lock (BySigner)
            {
                var now = Now;
                if (!MayCount(block, source, arrived, now)) return null;
                if (Current(block, now) is { } prior) return Start(prior, now);
                return certified.HasValue ? Start(Open(block, arrived, certified.Value), now) : null;
            }

            StagedBlockArrival? Start(Allowance allowance, long now)
            {
                if (allowance.Hash != block.Hash || !allowance.CountsAt(now)) return null;
                var until = arrived + ForMs;
                if (!allowance.Certified) until = Math.Min(until, allowance.Opened + CopiesForMs);
                var arrival = new StagedBlockArrival(source, block, until);
                BySource.Add(source, arrival);
                ByCopy.Add(block, arrival);
                if (_latest == null || arrival._until > _latest._until) _latest = arrival;
                return arrival;
            }
        }

        private static bool MayCount(Block block, string source, long arrived, long now)
        {
            var tip = Globals.LastBlock;
            if (arrived + ForMs <= now || !Next(block, tip) ||
                string.IsNullOrEmpty(block.Validator) || string.IsNullOrEmpty(block.Hash)) return false;
            if (_latest is { } last && !Next(last._copy, tip))
            {
                // Even an arrival between Taken and the tip moving belongs to the old height.
                BySource.Clear();
                ByCopy.Clear();
                _latest = null;
            }
            if (BySource.TryGetValue(source, out var waiting))
            {
                if (now < waiting._until) return false;
                waiting.End();
            }
            if (ByCopy.TryGetValue(block, out var copy))
            {
                if (now < copy._until) return false;
                copy.End();
            }
            if (BySource.Count >= BlockStaging.MaxStagedBlocks)
            {
                var first = BySource.Values.MinBy(a => a._until)!;
                if (now < first._until) return false;
                first.End();
            }
            return true;
        }

        // The decision for a known hash lasts until this validation ends. A direct arrival
        // or a block whose certificate is completed later can qualify at HeaderChecked.
        internal static long? Judging(Block? block)
        {
            if (string.IsNullOrEmpty(block?.Validator)) return null;
            lock (BySigner)
            {
                var now = Now;
                var prior = Current(block, now);
                if (prior != null && prior.Hash == block.Hash)
                {
                    _lockCounts = prior.CountsAt(now);
                    return null;
                }
                _lockCounts = prior == null;
                return now;
            }
        }

        // Validation already passed VerifyOrNotRequired. Keep its exemption for catch-up:
        // a download that skipped that check does not come here.
        internal static void HeaderChecked(Block block, long arrived)
        {
            if (!Next(block, Globals.LastBlock) || Certified(block, checkedInValidation: true) is not { } certified) return;
            lock (BySigner)
            {
                if (!Next(block, Globals.LastBlock)) return;
                var allowance = Current(block, Now) ?? Open(block, arrived, certified);
                if (allowance.Hash == block.Hash && allowance.CountsAt(arrived)) _lockCounts = true;
            }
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
            if (_latest == this) _latest = BySource.Values.MaxBy(a => a._until);
        }
    }
}
