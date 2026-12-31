using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// When a peer's transaction may begin to be judged (TransactionData.AdmitReceived, which every one goes through, however it came in, and asks each time it judges one). With no block
    /// under way: at once. While a block is judged or applied only a few begin, of all peers together: <see cref="BesideABlock"/> at once, then one each
    /// <see cref="NextAfterMs"/>; the others wait for the block's end. So a block waits for what was under way when it began and for those few, however many
    /// addresses send and whatever way. Those that waited begin <see cref="AtOnce"/> at a time once the block is done, so that a next block right behind it
    /// finds no more of them under way either.
    /// Those that wait go round by where they come from (an IPv4 address, an IPv6 /48), and the known validators' and casters' take turns with everybody
    /// else's: neither one sender of many nor many senders keep the others' out.
    /// What this node sends, submits or puts in a block itself never asks here. The order in which peers' transactions are judged is each node's own.
    /// </summary>
    internal static class PeerTransactionTurns
    {
        /// <summary>How many begin beside a block at once.</summary>
        internal const int BesideABlock = 10;
        /// <summary>And then one more each so many milliseconds, so that a long block, or one behind the other, leaves room for some.</summary>
        internal const int NextAfterMs = 200;
        /// <summary>How many of those that waited are judged at once.</summary>
        internal const int AtOnce = 25;
        /// <summary>One that takes longer waits for something outside this node, such as an Electrum server, and is not counted among them any more.</summary>
        internal const int CountsForMs = 2_000;
        private const int LookMs = 25;

        /// <summary>A peer's call or push that is being served: who sent it, and when its sender is gone.</summary>
        /// <param name="Pushed">
        /// By a node this one dialled, which hears no answer. Any other is a hub's call, and counts among the running ones of all peers
        /// (Globals.GlobalConnectionCount) except while it waits here.
        /// </param>
        internal sealed record Call(string Address, CancellationToken Gone, bool Pushed);

        /// <summary>The call this flow serves.</summary>
        internal static readonly AsyncLocal<Call?> Serving = new();

        /// <summary>A transaction's turn: held while it is judged.</summary>
        internal sealed class Turn : IDisposable
        {
            /// <summary>It had to wait.</summary>
            public bool Waited { get; init; }
            /// <summary>Its sender left while it waited: it is not judged.</summary>
            public bool SenderLeft { get; init; }
            internal long Since;
            public void Dispose() => Ended(this);
        }

        private sealed class Party
        {
            public string Name = "";
            public readonly LinkedList<TaskCompletionSource<Turn>> Waiting = new();
        }

        private static readonly object Gate = new();
        private static readonly HashSet<Turn> Judged = new(); // those that began beside a block or had waited
        private static readonly LinkedList<Party>[] Rounds = { new(), new() }; // everybody else, the known ones
        private static int _nextRound, _waiting;
        private static bool _looking;
        private static int _left = BesideABlock;
        private static long _refilled = Environment.TickCount64;

        /// <summary>How many wait for their turn now.</summary>
        internal static int Waiting { get { lock (Gate) return _waiting; } }

        /// <summary>Waits until the transaction may be judged. The caller disposes the turn once it was.</summary>
        internal static async Task<Turn> TakeAsync()
        {
            var call = Serving.Value;
            lock (Gate)
            {
                if (_waiting == 0 && !BlockValidatorService.BlockUnderWay) return new Turn();
                if (_waiting == 0 && MayBegin()) return Begin(waited: false);
            }
            var turn = new TaskCompletionSource<Turn>(TaskCreationOptions.RunContinuationsAsynchronously);
            var name = call == null ? "" : RemoteIp.Site(call.Address) ?? call.Address;
            var round = Rounds[call != null && (BanService.IsCasterIP(call.Address) || BanService.IsValidatorIP(call.Address)) ? 1 : 0];
            Party party;
            lock (Gate)
            {
                party = Enqueue(round, name, turn);
                LetBegin();
                if (!_looking && _waiting > 0)
                {
                    _looking = true;
                    _ = Task.Run(LookAsync);
                }
            }
            using var left = call?.Gone.Register(() =>
            {
                lock (Gate) if (Remove(round, party, turn)) turn.TrySetResult(new Turn { Waited = true, SenderLeft = true });
            });
            if (turn.Task.IsCompleted || call is not { Pushed: false }) return await turn.Task;
            // It is not running while it waits: the hubs refuse every call, blocks too, once too many run.
            Interlocked.Decrement(ref Globals.GlobalConnectionCount);
            try { return await turn.Task; }
            finally { Interlocked.Increment(ref Globals.GlobalConnectionCount); }
        }

        private static async Task LookAsync()
        {
            while (true)
            {
                var runs = await NodeShutdown.WaitAsync(TimeSpan.FromMilliseconds(LookMs));
                lock (Gate)
                {
                    LetBegin(all: !runs); // an exit waits for the calls it has let in
                    if (_waiting > 0) continue;
                    _looking = false;
                    return;
                }
            }
        }

        private static void Ended(Turn turn)
        {
            lock (Gate) if (Judged.Remove(turn)) LetBegin();
        }

        // ── Under the gate ───────────────────────────────────────────────────────────────────────

        private static bool MayBegin()
        {
            var now = Environment.TickCount64;
            var refill = (now - _refilled) / NextAfterMs;
            if (refill > 0)
            {
                _left = (int)Math.Min(BesideABlock, _left + refill);
                _refilled += refill * NextAfterMs;
            }
            if (Judged.Count >= AtOnce && Judged.Count(t => now - t.Since < CountsForMs) >= AtOnce) return false;
            if (!BlockValidatorService.BlockUnderWay) return true;
            if (_left == 0) return false;
            _left--;
            return true;
        }

        private static Turn Begin(bool waited)
        {
            var turn = new Turn { Waited = waited, Since = Environment.TickCount64 };
            Judged.Add(turn);
            return turn;
        }

        private static void LetBegin(bool all = false)
        {
            while (_waiting > 0 && (all || MayBegin()))
            {
                var round = Rounds[_nextRound].Count > 0 ? Rounds[_nextRound] : Rounds[1 - _nextRound];
                _nextRound = round == Rounds[0] ? 1 : 0;
                var party = round.First!.Value;
                var turn = party.Waiting.First!.Value;
                round.RemoveFirst();
                party.Waiting.RemoveFirst();
                if (party.Waiting.Count > 0) round.AddLast(party);
                _waiting--;
                turn.TrySetResult(Begin(waited: true));
            }
        }

        private static Party Enqueue(LinkedList<Party> round, string name, TaskCompletionSource<Turn> turn)
        {
            var party = round.FirstOrDefault(p => p.Name == name);
            if (party == null) round.AddLast(party = new Party { Name = name });
            party.Waiting.AddLast(turn);
            _waiting++;
            return party;
        }

        private static bool Remove(LinkedList<Party> round, Party party, TaskCompletionSource<Turn> turn)
        {
            if (!party.Waiting.Remove(turn)) return false;
            if (party.Waiting.Count == 0) round.Remove(party);
            _waiting--;
            return true;
        }
    }
}
