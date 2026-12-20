using System;
using System.Threading;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// Work that reads or writes the stores (<see cref="DbContext"/>) on a thread of its own, after the code that started it
    /// has returned, held against the stores' close. Each unit of such work (one batch, one pass of a loop, one request)
    /// enters before it touches a store and leaves after; <see cref="DbContext.CloseDB"/> lets no new unit in and waits for
    /// the units inside before it disposes the stores. A store disposed under a running read leaves that read's transaction
    /// open on its thread, and the transaction's finalizer ends the process later, wherever it then is.
    /// The stores are open again once <see cref="DbContext.Initialize"/> (or the chain-reference migration) has reopened them.
    /// </summary>
    internal static class DbBackgroundWork
    {
        private static readonly object Gate = new();
        private static int _inside;
        private static bool _closing;

        /// <summary>How long a close waits for the units inside before it disposes the stores anyway (and logs it).</summary>
        internal static TimeSpan CloseWait = TimeSpan.FromSeconds(30);

        /// <summary>Enters a unit; false while the stores are closing or closed, and the unit must then not touch them.</summary>
        public static bool TryEnter()
        {
            lock (Gate)
            {
                if (_closing) return false;
                _inside++;
                return true;
            }
        }

        /// <summary>
        /// A close is asked for (or the stores are closed): a long unit stops at its next step and leaves, so the close is not
        /// held for the rest of its run.
        /// </summary>
        public static bool CloseRequested { get { lock (Gate) return _closing; } }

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
        /// Enters a unit for a <c>using</c> scope: <see cref="Scope.Entered"/> is false while the stores are closing or closed,
        /// and the scope must then not touch them. Leaves when disposed.
        /// </summary>
        public static Scope Enter() => new(TryEnter());

        /// <summary>A unit entered by <see cref="Enter"/>; leaves when disposed, if it entered.</summary>
        public readonly struct Scope : IDisposable
        {
            public bool Entered { get; }
            internal Scope(bool entered) => Entered = entered;
            public void Dispose() { if (Entered) Leave(); }
        }

        /// <summary>Runs one unit inside the gate. False when the stores are closing or closed: the unit did not run.</summary>
        public static bool Run(Action unit)
        {
            if (!TryEnter()) return false;
            try { unit(); }
            finally { Leave(); }
            return true;
        }

        /// <summary>
        /// Runs one asynchronous unit inside the gate. False when the stores are closing or closed: the unit did not run.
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

        /// <summary>Before the stores are disposed (DbContext.CloseDB): no new unit enters, and the units inside are waited for.</summary>
        internal static void CloseAndWait()
        {
            lock (Gate)
            {
                _closing = true;
                var deadline = DateTime.UtcNow + CloseWait;
                while (_inside > 0)
                {
                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero)
                    {
                        ErrorLogUtility.LogError($"{_inside} background unit(s) still inside after {CloseWait.TotalSeconds:0} s; the stores close anyway.", "DbBackgroundWork.CloseAndWait()");
                        return;
                    }
                    Monitor.Wait(Gate, left);
                }
            }
        }

        /// <summary>Once the stores are open again (DbContext.Initialize, the chain-reference migration): units may enter.</summary>
        internal static void Opened()
        {
            lock (Gate) _closing = false;
        }

        /// <summary>The units inside now, in tests.</summary>
        internal static int InsideForTests { get { lock (Gate) return _inside; } }
    }
}
