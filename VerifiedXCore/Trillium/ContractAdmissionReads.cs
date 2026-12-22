using System;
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
    /// (<see cref="MostUnitsPerSender"/>), which only transactions that did not reach the pool use up. One that has no place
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

        private static readonly SemaphoreSlim Room = new(Places, Places);

        private sealed class SenderReads { public long Units; public long Since; }

        /// <summary>What was read for one transaction, and how much of it its sender's allowance (of the window begun at <see cref="Since"/>) is short by.</summary>
        private sealed class TransactionReads { public string Sender = ""; public long Charged; public long Since; }

        private static readonly object Tally = new();
        private static readonly TwoGenerationCache<string, SenderReads> Senders = new(16_384, StringComparer.Ordinal);
        private static readonly TwoGenerationCache<string, TransactionReads> Transactions = new(16_384, StringComparer.Ordinal);

        /// <summary>The units a block's producer counts for a transaction this node accepted (LedgerIntegrityRules.BlockReadRefusal), by its hash.</summary>
        private static readonly TwoGenerationCache<string, long> BlockUnits = new(16_384, StringComparer.Ordinal);

        internal static void NoteBlockUnits(string hash, long units) => BlockUnits.Set(hash, units);

        /// <summary>The units a block's producer counts for the transaction <paramref name="hash"/>; null when this node has not counted them (it restarted).</summary>
        internal static long? BlockUnitsOf(string? hash) => hash != null && BlockUnits.TryGet(hash, out var units) ? units : null;

        private readonly Transaction _tx;
        private readonly ContractReadWork _work;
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
        /// </summary>
        public static ContractAdmissionReads? For(Transaction tx, bool admission, long height) =>
            admission && !ContractReadWork.InBlock && LedgerIntegrityRules.MayReadContractCode(tx, height) ? new ContractAdmissionReads(tx) : null;

        /// <summary>Waits for a place to read in, held until <see cref="Leave"/>. Throws NodeStateFaultException when there is none, or the sender's allowance is used up.</summary>
        public async Task EnterAsync()
        {
            if (_holdsPlace) return;
            if (!await Room.WaitAsync(PlaceWaitMs))
                throw new NodeStateFaultException("This node is reading as much contract code as it does at once: send the transaction again shortly.");
            _holdsPlace = true;
            if (UnitsOf(_tx.FromAddress) >= MostUnitsPerSender)
            {
                Leave();
                throw new NodeStateFaultException($"This node has read as much contract code for transactions of {_tx.FromAddress} that were not taken as it does in {SenderWindowSeconds / 60} minutes: send the transaction again later.");
            }
            _entered = true;
        }

        /// <summary>Gives the place back; <see cref="EnterAsync"/> may take one again.</summary>
        public void Leave()
        {
            if (!_holdsPlace) return;
            _holdsPlace = false;
            Room.Release();
        }

        public void Dispose()
        {
            Leave();
            if (_entered && _work.Units > 0) Charge(_tx.FromAddress, _tx.Hash, _work.Units);
            _work.Dispose();
        }

        /// <summary>The units <paramref name="sender"/>'s transactions have used of its allowance now.</summary>
        internal static long UnitsOf(string sender)
        {
            lock (Tally)
                return Senders.TryGet(sender, out var reads) && TimeUtil.GetTime() - reads.Since < SenderWindowSeconds ? reads.Units : 0;
        }

        private static void Charge(string sender, string hash, long units)
        {
            lock (Tally)
            {
                var now = TimeUtil.GetTime();
                if (!Senders.TryGet(sender, out var reads) || now - reads.Since >= SenderWindowSeconds)
                    Senders.Set(sender, reads = new SenderReads { Since = now });
                reads.Units = ContractReadWork.Add(reads.Units, units);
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
