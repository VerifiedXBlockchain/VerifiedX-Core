using System.Text;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// What contract code prints (print and send) is dropped: a node runs code to read a contract, and a console takes far longer to write a
    /// text than the code takes to make it. The interpreter prints to <see cref="Console.Out"/>, so that is this writer, which drops what the
    /// thread running a contract writes (<see cref="Quietly"/>) and passes everything else on. Printing answers nothing, so no reading of a
    /// contract changes. What the operator runs on the console (Repl.RunConsoleCommand) prints as before.
    /// </summary>
    internal sealed class ContractOutput : TextWriter
    {
        private static readonly object Gate = new();
        private static volatile TextWriter? _installed; // as Console.Out gives it back
        [ThreadStatic] private static bool _quiet;

        private readonly TextWriter _console;

        private ContractOutput(TextWriter console) { _console = console; }

        /// <summary>Puts this writer in front of the console's, once: at the node's start, before anything keeps the console's own.</summary>
        internal static void Install()
        {
            if (ReferenceEquals(Console.Out, _installed)) return;
            lock (Gate)
            {
                if (ReferenceEquals(Console.Out, _installed)) return;
                Console.SetOut(new ContractOutput(Console.Out));
                _installed = Console.Out;
            }
        }

        /// <summary>Runs contract code, on this thread, with nothing it prints written.</summary>
        internal static T Quietly<T>(Func<T> run)
        {
            Install();
            _quiet = true;
            try { return run(); }
            finally { _quiet = false; }
        }

        public override Encoding Encoding => _console.Encoding;
        public override void Write(char value) { if (!_quiet) _console.Write(value); }
        public override void Write(char[] buffer, int index, int count) { if (!_quiet) _console.Write(buffer, index, count); }
        public override void Write(string? value) { if (!_quiet) _console.Write(value); }
        public override void WriteLine() { if (!_quiet) _console.WriteLine(); }
        public override void WriteLine(string? value) { if (!_quiet) _console.WriteLine(value); }
        public override void Flush() => _console.Flush();
    }
}
