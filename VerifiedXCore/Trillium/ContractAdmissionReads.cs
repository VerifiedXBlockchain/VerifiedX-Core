using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// The contract code this node reads to judge a transaction offered to it alone (admission). A transaction that is then
    /// refused pays no fee, and its reads can take seconds and hundreds of megabytes, so they are held to a share of the
    /// node (<see cref="Places"/> at a time, a quarter of its processors) and to an allowance for each sender
    /// (<see cref="MostUnitsPerSender"/>), which only transactions that did not reach the pool use up. The places go round the
    /// senders: the next goes to one that reads nothing now, then to the one read for least lately (<see cref="Next"/>), so
    /// one sender's many transactions do not keep another's waiting. One that has no place
    /// or no allowance is not judged now (NodeStateFaultException): that is not a refusal, and no peer is held to it.
    /// This node's own choice, never a block's: block validation and the producer's passes over the pool take no part in it.
    /// </summary>
    internal sealed class ContractAdmissionReads : IDisposable
    {
        /// <summary>How many transactions have contract code read for them at once.</summary>
        internal static readonly int Places = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

        /// <summary>How long one waits for a place: a peer's other transactions wait behind it. (Tests lower it.)</summary>
        internal static int PlaceWaitMs = 3_000;

        /// <summary>
        /// The read work (ContractReadWork units) one sender's transactions that did not reach the pool may take in
        /// <see cref="SenderWindowSeconds"/>: two blocks' worth, about five seconds of reading. (Tests lower it.)
        /// </summary>
        internal static long MostUnitsPerSender = 24_000_000;

        /// <summary>How long, in seconds, a sender's allowance is counted for.</summary>
        internal const long SenderWindowSeconds = 600;

        /// <summary>The most transactions waiting for a place; past that the one that would be read last is not judged now. (Tests lower it.)</summary>
        internal static int MostWaiting = 512;

        /// <summary>A transaction of <paramref name="Sender"/> waiting for a place: true once it has one, false when another took its turn.</summary>
        private sealed record Waiter(string Sender, long Arrived, TaskCompletionSource<bool> Placed);

        private static readonly object Line = new();
        private static readonly List<Waiter> Waiting = new();
        private static readonly Dictionary<string, int> ReadingFor = new(StringComparer.Ordinal);
        private static int _reading;
        private static long _arrivals;

        /// <summary>The transactions waiting for a place now (tests).</summary>
        internal static int WaitingForTests { get { lock (Line) return Waiting.Count; } }

        /// <summary>A sender's reads since <see cref="Since"/>: <see cref="Units"/> of its allowance used up, <see cref="Read"/> for all its transactions, pooled ones too.</summary>
        private sealed class SenderReads { public long Units; public long Read; public long Since; }

        /// <summary>What was read for one transaction, and how much of it its sender's allowance (of the window begun at <see cref="Since"/>) is short by.</summary>
        private sealed class TransactionReads { public string Sender = ""; public long Charged; public long Since; }

        private static readonly object Tally = new();
        private static readonly TwoGenerationCache<string, SenderReads> Senders = new(16_384, StringComparer.Ordinal);
        private static readonly TwoGenerationCache<string, TransactionReads> Transactions = new(16_384, StringComparer.Ordinal);

        /// <summary>
        /// The units a block's producer counts for a transaction this node accepted (LedgerIntegrityRules.BlockReadRefusal), and
        /// whether the code read for it can answer otherwise later (LedgerIntegrityRules.ReadsCodeThatCanChange), by its hash.
        /// </summary>
        private static readonly TwoGenerationCache<string, (long Units, bool CanChange)> BlockUnits = new(16_384, StringComparer.Ordinal);

        internal static void NoteBlockUnits(string hash, long units, bool codeCanChange) => BlockUnits.Set(hash, (units, codeCanChange));

        /// <summary>The units a block's producer counts for the transaction <paramref name="hash"/>; null when this node has not counted them (it restarted).</summary>
        internal static long? BlockUnitsOf(string? hash) => hash != null && BlockUnits.TryGet(hash, out var known) ? known.Units : null;

        /// <summary>Whether the code read for the transaction <paramref name="hash"/> can answer otherwise later than it did; taken as so when this node has not read it.</summary>
        internal static bool CodeCanChange(string? hash) => hash == null || !BlockUnits.TryGet(hash, out var known) || known.CanChange;

        private readonly Transaction _tx;
        private readonly ContractReadWork _work;
        private long _charged;
        private bool _entered;
        private bool _holdsPlace;

        private ContractAdmissionReads(Transaction tx)
        {
            _tx = tx;
            _work = ContractReadWork.Begin();
        }

        /// <summary>
        /// The reads of <paramref name="tx"/>, whose hash and signature have been checked, or null when it is not judged for
        /// admission alone or reads no contract code. Opened, not yet entered (<see cref="EnterAsync"/>).
        /// <paramref name="vaultChecks"/>: whether it names a contract whose code has yet to be read to tell whether it is a vault,
        /// which the first rules on it may ask.
        /// </summary>
        public static ContractAdmissionReads? For(Transaction tx, bool admission, long height, out bool vaultChecks)
        {
            vaultChecks = false;
            if (!admission || ContractReadWork.InBlock || tx.Data == null || VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)) return null;
            vaultChecks = LedgerIntegrityRules.VaultChecksToRead(tx).Count > 0;
            return vaultChecks || LedgerIntegrityRules.MayReadContractCode(tx, height) || LedgerIntegrityRules.DispatchReadsContractCode(tx, height)
                ? new ContractAdmissionReads(tx) : null;
        }

        /// <summary>Waits for a place to read in, held until <see cref="Leave"/>. Throws NodeStateFaultException when there is none, or the sender's allowance is used up.</summary>
        public async Task EnterAsync()
        {
            if (_holdsPlace) return;
            // Once its reading has begun its own reads are charged already, and it is judged to its end.
            void WithinAllowance()
            {
                if (!_entered && UnitsOf(_tx.FromAddress) >= MostUnitsPerSender)
                    throw new NodeStateFaultException($"This node has read as much contract code for transactions of {_tx.FromAddress} that were not taken as it does in {SenderWindowSeconds / 60} minutes: send the transaction again later.");
            }
            WithinAllowance();
            if (!await PlaceAsync(_tx.FromAddress))
                throw new NodeStateFaultException("This node is reading as much contract code as it does at once: send the transaction again shortly.");
            _holdsPlace = true;
            try { WithinAllowance(); }
            catch { Leave(); throw; }
            _entered = true;
        }

        /// <summary>Gives the place back, with what was read in it counted for the sender; <see cref="EnterAsync"/> may take one again.</summary>
        public void Leave()
        {
            if (!_holdsPlace) return;
            _holdsPlace = false;
            ChargeRead();
            lock (Line)
            {
                if (ReadingFor[_tx.FromAddress] == 1) ReadingFor.Remove(_tx.FromAddress);
                else ReadingFor[_tx.FromAddress]--;
                _reading--;
                if (Waiting.Count == 0) return;
                var next = Waiting.MinBy(Next)!;
                Waiting.Remove(next);
                Take(next.Sender);
                next.Placed.SetResult(true);
            }
        }

        /// <summary>The order the waiting are read in: how many of the sender's transactions are read now, what was read for it lately, and who came first.</summary>
        private static (int, long, long) Next(Waiter waiter)
        {
            lock (Tally)
                return (ReadingFor.GetValueOrDefault(waiter.Sender), Senders.TryGet(waiter.Sender, out var reads) && TimeUtil.GetTime() - reads.Since < SenderWindowSeconds ? reads.Read : 0, waiter.Arrived);
        }

        private static void Take(string sender)
        {
            _reading++;
            ReadingFor[sender] = ReadingFor.GetValueOrDefault(sender) + 1;
        }

        private static async Task<bool> PlaceAsync(string sender)
        {
            Waiter waiter;
            lock (Line)
            {
                if (_reading < Places) // then nobody waits
                {
                    Take(sender);
                    return true;
                }
                waiter = new Waiter(sender, ++_arrivals, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                Waiting.Add(waiter);
                if (Waiting.Count > MostWaiting)
                {
                    var last = Waiting.MaxBy(Next)!;
                    Waiting.Remove(last);
                    last.Placed.SetResult(false);
                }
            }
            using var waited = new CancellationTokenSource();
            await Task.WhenAny(waiter.Placed.Task, Task.Delay(PlaceWaitMs, waited.Token));
            waited.Cancel();
            lock (Line)
                if (Waiting.Remove(waiter)) return false;
            return await waiter.Placed.Task;
        }

        /// <summary>
        /// Counts what was read since the last count: what the block's rules count for it, or what its reads really spent where
        /// that is more (a read a limit stopped, a check whether a contract is a vault).
        /// </summary>
        private void ChargeRead()
        {
            var read = Math.Max(_work.Units, _work.Spent);
            if (!_entered || read <= _charged) return;
            Charge(_tx.FromAddress, _tx.Hash, read - _charged);
            _charged = read;
        }

        public void Dispose()
        {
            Leave();
            ChargeRead();
            _work.Dispose();
        }

        /// <summary>The units <paramref name="sender"/>'s transactions have used of its allowance now.</summary>
        internal static long UnitsOf(string sender)
        {
            lock (Tally)
                return Senders.TryGet(sender, out var reads) && TimeUtil.GetTime() - reads.Since < SenderWindowSeconds ? reads.Units : 0;
        }

        /// <summary>What a producer's pass over its pool read for a transaction of <paramref name="sender"/> that was then not taken (PoolContractReads): used up, and not given back when it is pooled again.</summary>
        internal static void ChargeRefused(string sender, long units) { lock (Tally) Add(sender, units); }

        private static SenderReads Add(string sender, long units)
        {
            var now = TimeUtil.GetTime();
            if (!Senders.TryGet(sender, out var reads) || now - reads.Since >= SenderWindowSeconds)
                Senders.Set(sender, reads = new SenderReads { Since = now });
            reads.Units = ContractReadWork.Add(reads.Units, units);
            reads.Read = ContractReadWork.Add(reads.Read, units);
            return reads;
        }

        private static void Charge(string sender, string hash, long units)
        {
            lock (Tally)
            {
                var reads = Add(sender, units);
                if (!Transactions.TryGet(hash, out var tx) || tx.Since != reads.Since || tx.Sender != sender)
                    Transactions.Set(hash, tx = new TransactionReads { Sender = sender, Since = reads.Since });
                tx.Charged = ContractReadWork.Add(tx.Charged, units);
            }
        }

        /// <summary><paramref name="tx"/> is in the pool: what was read for it no longer counts against its sender.</summary>
        public static void NotePooled(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.Hash)) return;
            lock (Tally)
            {
                if (!Transactions.TryGet(tx.Hash, out var read) || read.Charged == 0) return;
                if (Senders.TryGet(read.Sender, out var reads) && reads.Since == read.Since)
                    reads.Units = Math.Max(0, reads.Units - read.Charged);
                read.Charged = 0;
            }
        }

        /// <summary>Tests only: forgets every sender's allowance and every transaction's units, as a restart does.</summary>
        internal static void Forget()
        {
            lock (Tally) { Senders.Clear(); Transactions.Clear(); }
            BlockUnits.Clear();
        }
    }
}
