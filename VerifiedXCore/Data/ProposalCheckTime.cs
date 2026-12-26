using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Lane = VerifiedXCore.Utilities.MempoolSizeUtility.Lane;
using Arrival = System.ValueTuple<int, string, long, string>;

namespace VerifiedXCore.Data
{
    /// <summary>One producer's choice of turns within one ordinary lane. Only the lane budget
    /// limits work. A share spent here moves later checks back while other work waits.</summary>
    internal sealed class ProposalCheckTime
    {
        private readonly long _share;
        private readonly Dictionary<(TransactionType, bool), long> _kinds = new();
        private readonly Dictionary<string, long> _senders = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _names = new(StringComparer.OrdinalIgnoreCase);
        private bool _spent, _recentNext;
        private int _sinceMarked;

        internal ProposalCheckTime(Lane lane) =>
            _share = Math.Max(1, MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8);

        private static (TransactionType Type, bool Named) Kind(Transaction tx, CandidateFacts facts) =>
            (tx.TransactionType, facts.NamedUids.Length != 0 || !string.IsNullOrEmpty(facts.PaymentCall.ContractUID)
                || !string.IsNullOrEmpty(facts.Dispatched.ContractUID));

        // Include the actual inputs even if they came after other fields. No parsing or
        // unbounded walk of the text here. A payment's group alone only names its sender.
        private static IEnumerable<string> Names(CandidateFacts facts)
        {
            if (facts.PaymentCall.ContractUID is { Length: > 0 } payment) yield return payment;
            if (facts.Dispatched.ContractUID is { Length: > 0 } call) yield return call;
            foreach (var group in facts.Groups) yield return group;
            foreach (var uid in facts.NamedUids.Take(8)) yield return uid;
        }

        internal void Offered(bool marked) => _sinceMarked = marked ? 0 : _sinceMarked + 1;

        internal void Took(Transaction tx, CandidateFacts facts, long ms)
        {
            if (ms <= 0) return;
            void Add<T>(Dictionary<T, long> times, T key) where T : notnull
            {
                var total = times[key] = times.GetValueOrDefault(key) + ms;
                if (total >= _share) _spent = true;
            }

            var kind = Kind(tx, facts);
            Add(_kinds, kind);
            if (TransactionData.SenderOf(tx) is { } sender) Add(_senders, sender);
            if (kind.Named)
                foreach (var name in Names(facts).Distinct(StringComparer.OrdinalIgnoreCase)) Add(_names, name);
        }

        // A new kind still gets a turn on a busy vault. Many different contracts
        // doing the same work share time, even if no individual name repeats.
        private int Place(Turn turn)
        {
            var (tx, facts) = (turn.Tx, turn.Facts);
            var kind = Kind(tx, facts);
            if (_kinds.GetValueOrDefault(kind) >= _share) return 2;
            if (TransactionData.SenderOf(tx) is { } sender && _senders.GetValueOrDefault(sender) >= _share) return 1;
            if (kind.Named && Names(facts).Any(name => _names.GetValueOrDefault(name) >= _share)) return 1;
            return 0;
        }

        private sealed class Turn
        {
            internal readonly Transaction Tx;
            internal readonly CandidateFacts Facts;
            internal readonly bool ByPrice;
            internal readonly int Position;
            internal int Waiting;
            internal List<Turn>? Next;
            internal bool Taken;

            internal Turn(Transaction tx, bool byPrice, int position)
            {
                (Tx, ByPrice, Position) = (tx, byPrice, position);
                Facts = CandidateFacts.Of(tx);
            }

            internal void After(Turn? earlier)
            {
                if (earlier == null) return;
                (earlier.Next ??= new()).Add(this);
                Waiting++;
            }

            internal bool Registration => Tx.TransactionType is TransactionType.ADNR or TransactionType.DSTR;
        }

        /// <summary>Keep the lane's order until a share is spent. Then only a sender's
        /// first remaining row can compete. Readers and registrations also keep their order.</summary>
        internal IEnumerable<(Transaction Tx, bool ByPrice)> Order(IEnumerable<(Transaction Tx, bool ByPrice)> rows,
            Func<Transaction, bool> open, Func<bool> stop, Action<long> selection)
        {
            using var rest = rows.GetEnumerator();
            while (!_spent)
            {
                if (!rest.MoveNext()) yield break;
                yield return rest.Current;
            }
            if (stop()) yield break;

            var started = TransactionData.ProposalMilliseconds();
            var waiting = new PriorityQueue<Turn, (int Place, int Position)>();
            var marked = new PriorityQueue<Turn, Arrival>();
            var recent = new PriorityQueue<Turn, Arrival>(Comparer<Arrival>.Create((a, b) => b.CompareTo(a)));
            var senders = new Dictionary<string, Turn>(StringComparer.Ordinal);
            Turn? reader = null, registration = null;
            void Ready(Turn row)
            {
                waiting.Enqueue(row, (Place(row), row.Position));
                if (row.Facts.WaitedAt != null) marked.Enqueue(row, MempoolSizeUtility.ArrivalKey(row.Tx));
                else if (!row.ByPrice && !row.Registration) recent.Enqueue(row, MempoolSizeUtility.ArrivalKey(row.Tx));
            }

            var position = 0;
            while (rest.MoveNext())
            {
                if (stop()) { selection(TransactionData.ProposalMilliseconds() - started); yield break; }
                var (tx, byPrice) = rest.Current;
                if (!open(tx)) continue;
                var row = new Turn(tx, byPrice, position++);
                if (TransactionData.SenderOf(tx) is { } sender)
                {
                    row.After(senders.GetValueOrDefault(sender));
                    senders[sender] = row;
                }
                if (byPrice) { row.After(reader); reader = row; }
                if (row.Registration) { row.After(registration); registration = row; }
                if (row.Waiting == 0) Ready(row);
            }

            Turn? FirstWaiting(PriorityQueue<Turn, Arrival> queue)
            {
                while (!stop() && queue.TryDequeue(out var first, out _))
                    if (!first.Taken) return first;
                return null;
            }

            // Places only move back. Recheck the front after each offer. Each row
            // changes place at most twice, and can leave each queue only once.
            while (!stop() && waiting.TryDequeue(out var row, out var priority))
            {
                if (row.Taken) continue;
                var place = Place(row);
                if (place != priority.Place)
                {
                    waiting.Enqueue(row, (place, row.Position));
                    continue;
                }
                var backlog = place == 2;
                Turn? other = null;
                if (_sinceMarked >= MempoolSizeUtility.MarkedRowsLookEvery - 1) other = FirstWaiting(marked);
                var reserved = other != null;
                if (!reserved && backlog && _recentNext) other = FirstWaiting(recent);
                if (other != null && other != row)
                {
                    waiting.Enqueue(row, priority);
                    row = other;
                }
                row.Taken = true;
                selection(TransactionData.ProposalMilliseconds() - started);
                if (stop()) yield break;
                yield return (row.Tx, row.ByPrice);
                started = TransactionData.ProposalMilliseconds();
                if (open(row.Tx)) continue; // still waiting for room, as are its successors
                if (backlog && !reserved) _recentNext = !_recentNext;
                if (row.Next != null)
                    foreach (var next in row.Next)
                        if (--next.Waiting == 0) Ready(next);
            }
            selection(TransactionData.ProposalMilliseconds() - started);
        }
    }
}
