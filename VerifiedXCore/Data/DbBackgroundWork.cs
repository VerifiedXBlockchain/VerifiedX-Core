using System;
using System.Threading;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// Work that reads or writes the stores (<see cref="DbContext"/>) on a thread of its own, after the code that started it
    /// has returned, held against the stores' close. Each unit of such work (one batch, one pass of a loop, one request)
    /// enters before it touches a store and leaves after; <see cref="DbContext.CloseDB"/> lets no new unit in and waits for
    /// the units inside before it disposes the stores, and lets units in again once they are disposed. A store disposed under
    /// a running read leaves that read's transaction open on its thread, and the transaction's finalizer ends the process
    /// later, wherever it then is. A read of a store already disposed fails before it opens a transaction, so only the close
    /// itself is held.
    /// </summary>
    internal static class DbBackgroundWork
    {
        private static readonly object Gate = new();
        private static int _inside;
        private static int _closing;

        /// <summary>How long a close waits for the units inside before it disposes the stores anyway (and logs it).</summary>
        internal static TimeSpan CloseWait = TimeSpan.FromSeconds(30);

        /// <summary>Enters a unit; false while a close is under way, and the unit must then not touch the stores.</summary>
        public static bool TryEnter()
        {
            lock (Gate)
            {
                if (_closing > 0) return false;
                _inside++;
                return true;
            }
        }

        /// <summary>
        /// A close is under way: a long unit stops at its next step and leaves, so the close is not held for the rest of its run.
        /// </summary>
        public static bool CloseRequested { get { lock (Gate) return _closing > 0; } }

        /// <summary>Leaves a unit entered with <see cref="TryEnter"/>.</summary>
        public static void Leave()
        {
            lock (Gate)
            {
                if (_inside > 0) _inside--;
                Monitor.PulseAll(Gate);
            }
        }

        /// <summary>
        /// Enters a unit for a <c>using</c> scope: <see cref="Scope.Entered"/> is false while a close is under way, and the scope
        /// must then not touch the stores. Leaves when disposed.
        /// </summary>
        public static Scope Enter() => new(TryEnter());

        /// <summary>A unit entered by <see cref="Enter"/>; leaves when disposed, if it entered.</summary>
        public readonly struct Scope : IDisposable
        {
            public bool Entered { get; }
            internal Scope(bool entered) => Entered = entered;
            public void Dispose() { if (Entered) Leave(); }
        }

        /// <summary>Runs one unit inside the gate. False while a close is under way: the unit did not run.</summary>
        public static bool Run(Action unit)
        {
            if (!TryEnter()) return false;
            try { unit(); }
            finally { Leave(); }
            return true;
        }

        /// <summary>
        /// Runs one asynchronous unit inside the gate. False while a close is under way: the unit did not run.
        /// Hold a whole unit only when it is short and local; work that waits on the network or on peers between its reads
        /// enters around each read instead, or a close waits for it.
        /// </summary>
        public static async System.Threading.Tasks.Task<bool> RunAsync(Func<System.Threading.Tasks.Task> unit)
        {
            if (!TryEnter()) return false;
            try { await unit().ConfigureAwait(false); }
            finally { Leave(); }
            return true;
        }

        /// <summary>
        /// For the length of a close (DbContext.CloseDB, a <c>using</c> scope around the disposal): no new unit enters, and the
        /// units inside are waited for; once the scope ends, units may enter again.
        /// </summary>
        internal static CloseScope BeginClose() => BeginClose(CloseWait, out _);

        /// <summary>As <see cref="BeginClose()"/>, waiting at most <paramref name="wait"/>; <paramref name="left"/>: the units still inside then.</summary>
        internal static CloseScope BeginClose(TimeSpan wait, out int left)
        {
            lock (Gate)
            {
                _closing++;
                var deadline = DateTime.UtcNow + wait;
                while (_inside > 0)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        ErrorLogUtility.LogError($"{_inside} background unit(s) still inside after {wait.TotalSeconds:0} s.", "DbBackgroundWork.BeginClose()");
                        break;
                    }
                    Monitor.Wait(Gate, remaining);
                }
                left = _inside;
            }
            return new CloseScope();
        }

        /// <summary>A close under way (<see cref="BeginClose"/>); units may enter again once it is disposed.</summary>
        internal readonly struct CloseScope : IDisposable
        {
            public void Dispose() { lock (Gate) if (_closing > 0) _closing--; }
        }

        /// <summary>Tests: a close that was not ended is over.</summary>
        internal static void ReopenForTests() { lock (Gate) _closing = 0; }

        /// <summary>The units inside now, in tests.</summary>
        internal static int InsideForTests { get { lock (Gate) return _inside; } }
    }
}
