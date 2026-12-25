using System.Text.RegularExpressions;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every log file is written through one writer: a line keeps its first few thousand characters, and a file that
    /// reaches its size is moved aside and started again, so a log holds at most twice that on disk however much a
    /// sender makes the node log.
    /// </summary>
    public class LogFileTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"logfile_{Guid.NewGuid():N}");

        public LogFileTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

        [Fact]
        public async Task A_line_keeps_its_first_characters()
        {
            var path = Path.Combine(_dir, "rbxlog.txt");
            await LogFile.AppendAsync(path, Environment.NewLine + new string('A', 2 * 1024 * 1024), source: null);
            Assert.InRange(new FileInfo(path).Length, 1, LogUtility.MaxMessageChars + 1024);
        }

        [Fact]
        public async Task A_log_holds_at_most_twice_its_size_however_much_is_written()
        {
            var path = Path.Combine(_dir, "errorlog.txt");
            var line = Environment.NewLine + new string('B', LogUtility.MaxMessageChars);
            var lines = (int)(2.5 * LogFile.MaxFileBytes / line.Length);
            for (var i = 0; i < lines; i++) await LogFile.AppendAsync(path, line, source: null);

            Assert.True(File.Exists(path + ".1"));
            Assert.False(File.Exists(path + ".2"));
            Assert.True(new FileInfo(path).Length <= LogFile.MaxFileBytes + line.Length);
            Assert.True(new FileInfo(path + ".1").Length <= LogFile.MaxFileBytes + line.Length);
        }

        [Fact]
        public async Task Writes_waiting_for_a_file_are_bounded_and_hold_only_what_they_will_write()
        {
            var path = Path.Combine(_dir, "flooded.txt");
            var big = Environment.NewLine + new string('D', 1_000_000);
            var writes = Enumerable.Range(0, 3 * LogFile.MaxWaitingWrites).Select(_ => LogFile.AppendAsync(path, big, source: null)).ToList();
            await Task.WhenAll(writes);
            var length = new FileInfo(path).Length + (File.Exists(path + ".1") ? new FileInfo(path + ".1").Length : 0);
            // Every write kept only its first characters, and no more were waiting at once than the bound.
            Assert.True(length <= (long)3 * LogFile.MaxWaitingWrites * (LogUtility.MaxMessageChars + 128));
        }

        [Fact]
        public async Task A_full_log_that_cannot_be_moved_aside_is_not_written_to()
        {
            var path = Path.Combine(_dir, "stuck.txt");
            using (var f = new FileStream(path, FileMode.CreateNew)) f.SetLength(LogFile.MaxFileBytes);
            Directory.CreateDirectory(path + ".1"); // the move aside fails, as for a file another program holds open

            await LogFile.AppendAsync(path, Environment.NewLine + "[stuck] a line", "Stuck.Place");
            LogFile.Append(path, Environment.NewLine + "[stuck] another", "Stuck.Place");
            LogFile.AppendLines(path, new[] { "[stuck] a batch" });

            Assert.Equal(LogFile.MaxFileBytes, new FileInfo(path).Length);
        }

        [Fact]
        public async Task A_log_under_its_size_is_written_whatever_is_beside_it()
        {
            var path = Path.Combine(_dir, "notfull.txt");
            Directory.CreateDirectory(path + ".1");
            await LogFile.AppendAsync(path, Environment.NewLine + "[ok] a line", "NotFull.Place");
            Assert.Contains("[ok] a line", File.ReadAllLines(path));
        }

        [Fact]
        public void Lines_written_together_are_each_cut()
        {
            var path = Path.Combine(_dir, "casterlog.txt");
            LogFile.AppendLines(path, new[] { "short", new string('C', 1_000_000), "end" });
            var written = File.ReadAllLines(path);
            Assert.Equal("short", written[0]);
            Assert.True(written[1].Length <= LogUtility.MaxMessageChars + 64);
            Assert.Equal("end", written[2]);
        }

        [Fact]
        public async Task One_source_adds_only_so_many_lines_a_minute_and_the_others_are_still_written()
        {
            var clock = LogFile.Clock;
            long now = 10 * 60_000;
            LogFile.Clock = () => now;
            try
            {
                var path = Path.Combine(_dir, "errorlog.txt");
                for (var i = 0; i < 3 * LogFile.MaxLinesPerSourceAMinute; i++)
                    await LogFile.AppendAsync(path, Environment.NewLine + $"[loud] line {i}", "Loud.Place");
                LogFile.Append(path, Environment.NewLine + "[quiet] the line that matters", "Quiet.Place");

                var written = File.ReadAllLines(path);
                Assert.Equal(LogFile.MaxLinesPerSourceAMinute, written.Count(l => l.StartsWith("[loud]")));
                Assert.Single(written, l => l.Contains("[Loud.Place]") && l.Contains("counted and not written"));
                Assert.Contains("[quiet] the line that matters", written);

                // The next minute the source is written again, after one line saying how many were held back.
                now += 60_000;
                await LogFile.AppendAsync(path, Environment.NewLine + "[loud] a minute later", "Loud.Place");
                written = File.ReadAllLines(path);
                Assert.Single(written, l => l.Contains($"{2 * LogFile.MaxLinesPerSourceAMinute} more lines from here were not written"));
                Assert.Equal("[loud] a minute later", written[^1]);

                // A line that names no source is not counted.
                for (var i = 0; i < 2 * LogFile.MaxLinesPerSourceAMinute; i++)
                    await LogFile.AppendAsync(path, Environment.NewLine + "[none]", source: null);
                Assert.Equal(2 * LogFile.MaxLinesPerSourceAMinute, File.ReadAllLines(path).Count(l => l == "[none]"));
            }
            finally { LogFile.Clock = clock; }
        }

        [Fact]
        public async Task The_sources_counted_are_bounded_and_the_ones_past_the_bound_share_a_count()
        {
            var clock = LogFile.Clock;
            long now = 20 * 60_000;
            LogFile.Clock = () => now;
            try
            {
                var path = Path.Combine(_dir, "manysources.txt");
                for (var i = 0; i < LogFile.MaxSourcesCounted + 2 * LogFile.MaxLinesPerSourceAMinute; i++)
                    await LogFile.AppendAsync(path, Environment.NewLine + "[made up]", $"Place.{i}");
                Assert.InRange(LogFile.SourcesCounted, 1, LogFile.MaxSourcesCounted + 1); // and the one count the rest share
                // The sources past the bound wrote one minute's lines between them, and not a line each.
                Assert.InRange(File.ReadAllLines(path).Count(l => l == "[made up]"), LogFile.MaxLinesPerSourceAMinute, LogFile.MaxSourcesCounted + LogFile.MaxLinesPerSourceAMinute);
                Assert.Contains(File.ReadAllLines(path), l => l.Contains("[other sources]"));

                // A minute on, the sources that went quiet give their places up. The shared count held lines back, so it
                // stays until it has said how many.
                now += 60_000;
                await LogFile.AppendAsync(path, Environment.NewLine + "[made up]", "Place.new");
                Assert.InRange(LogFile.SourcesCounted, 1, LogFile.MaxSourcesCounted / 2);
            }
            finally { LogFile.Clock = clock; }
        }

        [Fact]
        public void Sources_arriving_together_stay_within_the_bound()
        {
            var clock = LogFile.Clock;
            LogFile.Clock = () => 40 * 60_000;
            try
            {
                var path = Path.Combine(_dir, "together.txt");
                Parallel.For(0, 4 * LogFile.MaxSourcesCounted, new ParallelOptions { MaxDegreeOfParallelism = 16 },
                    i => LogFile.Append(path, Environment.NewLine + "[made up]", $"Together.{i}"));
                Assert.InRange(LogFile.SourcesCounted, 1, LogFile.MaxSourcesCounted + 1);
            }
            finally { LogFile.Clock = clock; }
        }

        [Fact]
        public async Task A_source_with_lines_held_back_says_how_many_even_after_the_counts_were_cleared_for_room()
        {
            var clock = LogFile.Clock;
            long now = 50 * 60_000;
            LogFile.Clock = () => now;
            try
            {
                var path = Path.Combine(_dir, "held.txt");
                for (var i = 0; i < LogFile.MaxLinesPerSourceAMinute + 5; i++)
                    await LogFile.AppendAsync(path, Environment.NewLine + "[loud]", "Held.Loud");
                for (var i = 0; i < LogFile.MaxSourcesCounted; i++)
                    await LogFile.AppendAsync(path, Environment.NewLine + "[filler]", $"Held.Filler.{i}");

                // The next minute a new source needs room: the quiet ones go, the one with lines held back stays.
                now += 60_000;
                await LogFile.AppendAsync(path, Environment.NewLine + "[new]", "Held.New");
                await LogFile.AppendAsync(path, Environment.NewLine + "[loud] back", "Held.Loud");
                var written = File.ReadAllLines(path);
                Assert.Single(written, l => l.Contains("[Held.Loud]") && l.Contains("5 more lines from here were not written"));
                Assert.Equal("[loud] back", written[^1]);
            }
            finally { LogFile.Clock = clock; }
        }

        /// <summary>
        /// A line quotes text a sender chose. A line break in it must not begin a second line that reads as the node's
        /// own, and no control character reaches the file, by whichever way the line is written.
        /// </summary>
        [Fact]
        public async Task Text_with_line_breaks_or_control_characters_is_written_as_one_line_of_escapes()
        {
            var path = Path.Combine(_dir, "oneline.txt");
            var forged = "lockId=abc\r\n[1/1/2026 10:00:00 AM] : [Signer.Place] : SIGNED successfully. lockId=other\n\u001b[2J\u0000\u0085\u2028\u2029\u007f end";
            const string escaped = "lockId=abc\\r\\n[1/1/2026 10:00:00 AM] : [Signer.Place] : SIGNED successfully. lockId=other\\n\\u001B[2J\\u0000\\u0085\\u2028\\u2029\\u007F end";

            await LogFile.AppendAsync(path, Environment.NewLine + "[async] " + forged, "OneLine.Async");
            LogFile.Append(path, Environment.NewLine + "[sync] " + forged, "OneLine.Sync");
            await LogFile.AppendAsync(path, Environment.NewLine + "[unnamed] " + forged, source: null);
            LogFile.AppendLines(path, new[] { "", "[batch] " + forged, "[batch] end" });

            var text = File.ReadAllText(path);
            Assert.DoesNotContain(text, c => c != '\r' && c != '\n' && (char.IsControl(c) || c == '\u2028' || c == '\u2029'));
            Assert.Equal(new[] { "", "[async] " + escaped, "[sync] " + escaped, "[unnamed] " + escaped, "[batch] " + escaped, "[batch] end" },
                text.Split(Environment.NewLine).SkipLast(1));
        }

        [Fact]
        public async Task Ordinary_text_is_written_as_it_is()
        {
            var path = Path.Combine(_dir, "ordinary.txt");
            var ordinary = "[1/1/2026 10:00:00 AM] : [A.Place] : path C:\\rbx\\n1 \t tabbed, \"quoted\", 100% {json: [1,2]} \u00e9\u4e2d\ud83d\ude00 \\u001B";
            Assert.Same(ordinary, LogFile.OneLine(ordinary));

            await LogFile.AppendAsync(path, Environment.NewLine + ordinary, "Ordinary.Place");
            Assert.Equal(new[] { "", ordinary }, File.ReadAllLines(path));
            LogFile.AppendLines(path + ".batch", new[] { ordinary });
            Assert.Equal(new[] { ordinary }, File.ReadAllLines(path + ".batch"));
        }

        [Fact]
        public void A_line_of_escapes_is_still_held_to_a_lines_length()
        {
            var line = LogFile.OneLine(Environment.NewLine + "[grow] " + new string('\u001b', LogUtility.MaxMessageChars));
            Assert.InRange(line.Length, LogUtility.MaxMessageChars, LogUtility.MaxMessageChars + 64);
            Assert.DoesNotContain('\u001b', line);
        }

        /// <summary>
        /// A writer hands its line over whole, and a line keeps a few thousand characters: making one line of a very large
        /// text of control characters builds no more than that line, and not the text's escapes in full first.
        /// </summary>
        [Fact]
        public void A_very_large_text_of_control_characters_is_made_one_bounded_line_without_building_it_in_full()
        {
            var path = Path.Combine(_dir, "large.txt");
            var large = Environment.NewLine + "[large] " + new string('\u001b', 8 * 1024 * 1024);
            var afterCleanStart = Environment.NewLine + new string('a', 4 * 1024 * 1024) + new string('\n', 4 * 1024 * 1024);
            LogFile.Append(path + ".warm", Environment.NewLine + "[warm] \u001b", "Large.Warm"); // first use of the code paths

            var before = GC.GetAllocatedBytesForCurrentThread();
            LogFile.Append(path, large, "Large.Place");
            LogFile.Append(path, afterCleanStart, "Large.Place");
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated < 256 * 1024, $"allocated {allocated} bytes");
            var written = File.ReadAllLines(path);
            Assert.Equal(3, written.Length);
            Assert.StartsWith("[large] \\u001B\\u001B", written[1]);
            Assert.StartsWith("aaaa", written[2]);
            Assert.All(written, l => Assert.InRange(l.Length, 0, LogUtility.MaxMessageChars + 64));
            Assert.All(written.Skip(1), l => Assert.EndsWith(" more characters]", l));
            Assert.DoesNotContain(written, l => l.Any(char.IsControl));
        }

        /// <summary>The note of lines held back is a line of its own before the line it comes with, and stays one when written.</summary>
        [Fact]
        public async Task A_note_of_lines_held_back_and_the_line_after_it_are_written_as_two_lines()
        {
            var clock = LogFile.Clock;
            long now = 30 * 60_000;
            LogFile.Clock = () => now;
            try
            {
                var path = Path.Combine(_dir, "note.txt");
                for (var i = 0; i < LogFile.MaxLinesPerSourceAMinute + 5; i++)
                    LogFile.WithinSourceBudget(path, "Note\nPlace", Environment.NewLine + "[held] line");
                now += 60_000;
                var counted = LogFile.WithinSourceBudget(path, "Note\nPlace", Environment.NewLine + "[held] a minute\nlater")!;
                await LogFile.AppendCountedAsync(path, counted);

                var written = File.ReadAllLines(path);
                Assert.Equal(3, written.Length);
                Assert.Contains("[Note\\nPlace] : 5 more lines from here were not written", written[1]);
                Assert.Equal("[held] a minute\\nlater", written[2]);
            }
            finally { LogFile.Clock = clock; }
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void No_log_utility_writes_or_measures_its_file_any_other_way()
        {
            var raw = new Regex(@"(?<![\w.])File\.(AppendAllText|AppendAllTextAsync|AppendAllLines|AppendAllLinesAsync|ReadAllBytes)\(");
            var offenders = new List<string>();
            foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "VerifiedXCore", "Utilities"), "*Log*Utility.cs"))
            {
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                    if (raw.IsMatch(lines[i]) && !lines[i].TrimStart().StartsWith("//"))
                        offenders.Add($"{Path.GetFileName(file)}:{i + 1}");
            }
            Assert.True(offenders.Count == 0, "Write logs through LogFile instead:\n  " + string.Join("\n  ", offenders));
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;
    }
}
