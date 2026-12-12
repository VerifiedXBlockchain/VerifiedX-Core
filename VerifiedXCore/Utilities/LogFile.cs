using System.Collections.Concurrent;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// The one way the node's log utilities write a log file. A line keeps its first
    /// <see cref="LogUtility.MaxMessageChars"/> characters, and a file that reaches <see cref="MaxFileBytes"/> is moved
    /// aside to <c>name.1</c> (replacing the one before it) and started again, so each log holds at most twice that on
    /// disk however much is logged. Several routes log text a sender chose; with no bound a sender filled a validator's
    /// disk, and once the disk was full the node could no longer write its blocks, state or key shares.
    /// </summary>
    public static class LogFile
    {
        /// <summary>The size at which a log file is moved aside and started again.</summary>
        public const long MaxFileBytes = 20L * 1024 * 1024;

        /// <summary>
        /// Writes that may wait for one log file at once. A write past it is dropped: when the disk falls behind, the
        /// lines waiting for it are what hold memory.
        /// </summary>
        public const int MaxWaitingWrites = 2_000;

        private sealed class Gate
        {
            public readonly SemaphoreSlim Lock = new(1, 1);
            public int Waiting;
        }

        private static readonly ConcurrentDictionary<string, Gate> Gates = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Lines one source (the place in the code a line names itself by) may add to one log file in a minute. Past it
        /// the file gets one line saying so and the rest of that minute's lines from the source are counted, not written:
        /// a place a sender can make log at will no longer pushes every other place's lines out of the file.
        /// </summary>
        public const int MaxLinesPerSourceAMinute = 300;

        /// <summary>
        /// Sources counted at once, besides the one count the sources past it share. A source that has gone a minute
        /// without a line gives its place up, unless lines of its own are still held back to be reported.
        /// </summary>
        public const int MaxSourcesCounted = 1_024;

        private sealed class SourceCount
        {
            public long Minute;
            public int Written;
            public int Held;
        }

        private static readonly ConcurrentDictionary<string, SourceCount> Sources = new(StringComparer.Ordinal);
        private static readonly object NewSource = new(); // finding room and taking it are one step

        /// <summary>The clock the per-source count runs on, in milliseconds (a test sets its own).</summary>
        internal static Func<long> Clock = () => Environment.TickCount64;

        /// <summary>Sources counted now.</summary>
        internal static int SourcesCounted => Sources.Count;

        /// <summary>
        /// What to write for a line from <paramref name="source"/>: the line; the line after a note of how many were held
        /// back the minute before; a single note when the source has just used its minute up; or null for a line held back.
        /// A line with no source (a blank separator, or a batch of lines from many places) is written as it is.
        /// </summary>
        internal static string? WithinSourceBudget(string path, string? source, string text)
        {
            text = OneLine(text);
            if (string.IsNullOrEmpty(source)) return text;
            var name = Escaped(source.Length > 128 ? source.Substring(0, 128) : source, 0);
            var key = path + "|" + name;
            var minute = Clock() / 60_000;
            if (!Sources.TryGetValue(key, out var count))
            {
                lock (NewSource)
                {
                    if (!Sources.TryGetValue(key, out count))
                    {
                        if (Sources.Count >= MaxSourcesCounted)
                        {
                            // A source that has not logged this minute is counted afresh when it does. One with lines
                            // held back keeps its count until it has said how many.
                            foreach (var old in Sources)
                            {
                                bool quiet;
                                lock (old.Value) quiet = old.Value.Minute != minute && old.Value.Held == 0;
                                if (quiet) Sources.TryRemove(old.Key, out _);
                            }
                            if (Sources.Count >= MaxSourcesCounted) { name = "other sources"; key = path + "|" + name; }
                        }
                        count = Sources.GetOrAdd(key, _ => new SourceCount { Minute = minute });
                    }
                }
            }
            lock (count)
            {
                string? note = null;
                if (count.Minute != minute)
                {
                    if (count.Held > 0)
                        note = Environment.NewLine + $"[{DateTime.Now}] : [{name}] : {count.Held} more lines from here were not written in the minute before this one";
                    count.Minute = minute; count.Written = 0; count.Held = 0;
                }
                if (count.Written >= MaxLinesPerSourceAMinute)
                    return count.Held++ == 0
                        ? Environment.NewLine + $"[{DateTime.Now}] : [{name}] : more than {MaxLinesPerSourceAMinute} lines in a minute from here; the rest of this minute's are counted and not written"
                        : null;
                count.Written++;
                return note == null ? text : note + text;
            }
        }

        /// <summary>
        /// <paramref name="text"/> as the one line it is written as. The line breaks a writer puts before its line stay;
        /// every later line break or other control character (a tab aside) is written as its escape (<c>\n</c>,
        /// <c>\r</c>, <c>\u001B</c>). A line quotes text a sender chose (a lock id, an address): written as given, a
        /// line break in it began a line that read as the node's own, and an ESC sequence reached the terminal a log
        /// is read in. Text with none of these is returned as it is.
        /// </summary>
        internal static string OneLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var start = 0;
            while (start < text.Length && (text[start] == '\r' || text[start] == '\n')) start++;
            return Escaped(text, start);
        }

        private static bool BreaksALine(char c) => (char.IsControl(c) && c != '\t') || c == '\u2028' || c == '\u2029';

        /// <summary><paramref name="text"/> with what would break its line, from <paramref name="start"/> on, written as escapes.</summary>
        private static string Escaped(string text, int start)
        {
            var at = start;
            while (at < text.Length && !BreaksALine(text[at])) at++;
            if (at == text.Length) return text;
            // An escape is longer than what it stands for, and a line keeps only a line's length: the line is built no
            // further than that, whatever the length of the text, and says how much of it was left.
            const int limit = LogUtility.MaxMessageChars + 512;
            if (at > limit) at = limit;
            var line = new System.Text.StringBuilder(Math.Min(text.Length, limit) + 16).Append(text, 0, at);
            for (; at < text.Length && line.Length < limit; at++)
            {
                var c = text[at];
                if (!BreaksALine(c)) line.Append(c);
                else if (c == '\n') line.Append("\\n");
                else if (c == '\r') line.Append("\\r");
                else line.Append("\\u").Append(((int)c).ToString("X4"));
            }
            if (at == text.Length) return line.ToString();
            var left = text.Length - at + line.Length - LogUtility.MaxMessageChars;
            line.Length = LogUtility.MaxMessageChars;
            return line.Append("... [").Append(left).Append(" more characters]").ToString();
        }

        /// <summary>
        /// Appends <paramref name="text"/> to the log at <paramref name="path"/>. <paramref name="source"/> is the place
        /// the line names itself by, counted against <see cref="MaxLinesPerSourceAMinute"/>; null for a line that names none.
        /// </summary>
        public static Task AppendAsync(string path, string text, string? source) =>
            WithinSourceBudget(path, source, text) is { } within ? AppendCountedAsync(path, within) : Task.CompletedTask;

        /// <summary>Appends what <see cref="WithinSourceBudget"/> gave for a line: it is counted and made one line already.</summary>
        internal static async Task AppendCountedAsync(string path, string text)
        {
            text = Bounded(text); // cut before waiting: a write waits holding only what will be written
            var gate = Gates.GetOrAdd(path, _ => new Gate());
            if (Interlocked.Increment(ref gate.Waiting) > MaxWaitingWrites) { Interlocked.Decrement(ref gate.Waiting); return; }
            try
            {
                await gate.Lock.WaitAsync();
                try
                {
                    if (RotateIfFull(path)) await File.AppendAllTextAsync(path, text);
                }
                finally { gate.Lock.Release(); }
            }
            finally { Interlocked.Decrement(ref gate.Waiting); }
        }

        /// <summary>Appends <paramref name="text"/> to the log at <paramref name="path"/>, waiting for it (<paramref name="source"/> as in <see cref="AppendAsync"/>).</summary>
        public static void Append(string path, string text, string? source)
        {
            if (WithinSourceBudget(path, source, text) is { } within) AppendCounted(path, within);
        }

        private static void AppendCounted(string path, string text)
        {
            text = Bounded(text);
            var gate = Gates.GetOrAdd(path, _ => new Gate());
            if (Interlocked.Increment(ref gate.Waiting) > MaxWaitingWrites) { Interlocked.Decrement(ref gate.Waiting); return; }
            try
            {
                gate.Lock.Wait();
                try
                {
                    if (RotateIfFull(path)) File.AppendAllText(path, text);
                }
                finally { gate.Lock.Release(); }
            }
            finally { Interlocked.Decrement(ref gate.Waiting); }
        }

        /// <summary>Appends each of <paramref name="lines"/>, each followed by a line break.</summary>
        public static void AppendLines(string path, IEnumerable<string> lines) =>
            AppendCounted(path, string.Concat(lines.Select(l => Bounded(Escaped(l ?? "", 0)) + Environment.NewLine)));

        /// <summary>The size of the log at <paramref name="path"/>, read from the file system and not from its contents.</summary>
        public static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

        /// <summary>
        /// A text of at most a line's length, or of a batch of such lines: what is written at once never exceeds the
        /// file's own bound.
        /// </summary>
        private static string Bounded(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var limit = (int)Math.Min(MaxFileBytes / 4, int.MaxValue);
            if (text.Length <= LogUtility.MaxMessageChars + 512) return text;
            if (!text.Contains('\n')) return LogUtility.Shorten(text);
            // Several lines written at once: each line is cut, and the batch as a whole is held to a quarter of a file.
            var cut = string.Join("\n", text.Split('\n').Select(l => l.Length > LogUtility.MaxMessageChars + 512 ? LogUtility.Shorten(l) : l));
            return cut.Length <= limit ? cut : cut.Substring(0, limit);
        }

        /// <summary>
        /// Moves a full log aside. False when the file is full and could not be moved (held open by another program,
        /// say): the line is then not written, so a log that cannot rotate stops growing at its bound.
        /// </summary>
        private static bool RotateIfFull(string path)
        {
            try
            {
                if (Length(path) < MaxFileBytes) return true;
                File.Move(path, path + ".1", overwrite: true);
                return true;
            }
            catch (IOException) { return false; } // held open, or moved by another process meanwhile
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
