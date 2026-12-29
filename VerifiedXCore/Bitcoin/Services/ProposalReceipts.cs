using System.Diagnostics;
using System.Threading;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Time a single proposal can spend waiting on Base, across all candidates and refills. Admission
    /// and block validation have no such budget. Let a late read finish so the next proposal can use
    /// the usual cache of final burns, but keep at most four such reads outstanding across proposals.
    /// </summary>
    public sealed class ProposalReceipts
    {
        private static readonly SemaphoreSlim Slots = new(4, 4);
        private readonly Stopwatch _waiting = new();
        private readonly TimeSpan _allowance;

        // Only the current proposal check can supply a stored UID. A submitted body can
        // give the same refusal, so the producer cannot recover this from the message.
        internal string? FrozenPaymentUid { get; set; }

        /// <summary>The units the current check counted for the bodies its transaction carries; null when it did not come to them.</summary>
        internal long? CarriedReadUnits { get; set; }

        // A proposal checks its candidates in sequence. Only reuse the sender window at the same parent.
        internal (long Height, string Hash, Dictionary<string, long> Latest)? ValidatorWindow { get; set; }

        internal ProposalReceipts(long milliseconds) => _allowance = TimeSpan.FromMilliseconds(milliseconds);

        internal async Task<T> Read<T>(Func<Task<T>> read, T pending, Action<Task<T>>? timedOut = null)
        {
            var left = _allowance - _waiting.Elapsed;
            if (left <= TimeSpan.Zero || !Slots.Wait(0)) return pending;
            _waiting.Start();
            try
            {
                // Include any work before the provider's first await in the time we allow.
                var task = Task.Run(() => Finish(read));
                try { return await task.WaitAsync(left); }
                catch (TimeoutException)
                {
                    VerifiedXCore.Utilities.SafeTask.Forget(task, nameof(ProposalReceipts));
                    timedOut?.Invoke(task);
                    return pending;
                }
            }
            finally { _waiting.Stop(); }
        }

        private static async Task<T> Finish<T>(Func<Task<T>> read)
        {
            try { return await read(); }
            finally { Slots.Release(); }
        }

        // A single-lock unlock uses a final receipt without reading a burn event. Keep a successful
        // answer for the next proposal too, or a provider slower than the allowance could never serve it.
        // Only the receipt is reused. The lock, owner, votes and consumption are checked on each proposal.
        private static readonly Dictionary<(int Chain, string Contract, string Hash), long> FinalReceipts = new();

        internal static async Task<(bool Ok, string Reason)> Contract(ProposalReceipts? budget, string hash)
        {
            if (budget == null) return await BaseBridgeService.HasSuccessfulReceiptToContractAsync(hash);
            var key = (BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress, hash);
            lock (FinalReceipts)
                if (FinalReceipts.Remove(key, out var at) && Environment.TickCount64 - at < 60_000)
                    return (true, "");

            return await budget.Read(async () =>
            {
                var answer = await BaseBridgeService.HasSuccessfulReceiptToContractAsync(hash);
                if (answer.Ok && key == (BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress, hash))
                    lock (FinalReceipts)
                    {
                        if (FinalReceipts.Count >= 1_024) FinalReceipts.Clear();
                        FinalReceipts[key] = Environment.TickCount64;
                    }
                return answer;
            }, (false, BaseBridgeService.NotYetOnBase));
        }

        // Before burn binding, the provider answers for its newest block. This is not a final
        // receipt. Hand a timed-out read to one later proposal, separately from contract receipts.
        private readonly record struct LegacyReply(bool? Ok, long ReturnedAt);
        private static readonly Dictionary<(long Network, int Chain, string Contract, string Hash), Task<LegacyReply>> LateLegacy = new();

        internal static async Task<bool?> Legacy(ProposalReceipts? budget, string hash)
        {
            // Admission and block checks always ask the provider directly.
            if (budget == null) return await BaseBridgeService.HasSuccessfulReceiptAsync(hash);

            var key = (Globals.BaseEvmChainId, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress, hash);
            Task<LegacyReply>? earlier;
            lock (LateLegacy)
            {
                if (LateLegacy.TryGetValue(key, out earlier))
                {
                    if (!earlier.IsCompleted) return null;
                    LateLegacy.Remove(key);
                }
            }
            if (earlier?.IsCompletedSuccessfully == true)
            {
                var reply = await earlier;
                // Allow the next block and its scheduling delay. Never keep a negative answer.
                if (reply.Ok == true && Environment.TickCount64 - reply.ReturnedAt < 2L * Globals.BlockTime) return true;
            }

            var current = await budget.Read(async () =>
                new LegacyReply(await BaseBridgeService.HasSuccessfulReceiptAsync(hash), Environment.TickCount64),
                default(LegacyReply), late =>
                {
                    lock (LateLegacy)
                    {
                        if (LateLegacy.Count >= 1_024) LateLegacy.Clear();
                        LateLegacy[key] = late;
                    }
                });
            return current.Ok;
        }
    }
}
