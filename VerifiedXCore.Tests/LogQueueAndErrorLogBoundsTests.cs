using System.Collections.Concurrent;
using System.Reflection;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A place in the code that logs at will is held to its minute's lines before they wait in the shared log queue, so the
    /// other places' lines still get in; and the error, validator, API, adj and smart-contract logs are written to at any
    /// size, a full one being moved aside.
    /// </summary>
    [Collection("DbContextSequential")]
    public class LogQueueAndErrorLogBoundsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Func<long> _priorClock;

        public LogQueueAndErrorLogBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"logbounds_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorClock = LogFile.Clock;
            Queue().Clear(); // nothing drains it in tests
        }

        public void Dispose()
        {
            Queue().Clear();
            LogFile.Clock = _priorClock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static ConcurrentQueue<(string Text, string FileName)> Queue() =>
            (ConcurrentQueue<(string Text, string FileName)>)typeof(LogUtility)
                .GetField("FileQueue", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        [Fact]
        public void One_place_logging_at_will_queues_only_its_minute_and_another_place_still_gets_in()
        {
            long now = 70 * 60_000;
            LogFile.Clock = () => now;

            for (var i = 0; i < 3 * LogFile.MaxLinesPerSourceAMinute; i++)
                LogUtility.Log($"flood {i}", "QueueBounds.Loud");
            LogUtility.LogQueue("the line that matters", "QueueBounds.Quiet", "rbxlog.txt", true);

            var queued = Queue().Select(e => e.Text).ToList();
            Assert.Equal(LogFile.MaxLinesPerSourceAMinute, queued.Count(t => t.Contains("[QueueBounds.Loud] : flood ")));
            Assert.Single(queued, t => t.Contains("[QueueBounds.Loud]") && t.Contains("counted and not written"));
            Assert.Contains(queued, t => t.EndsWith("[QueueBounds.Quiet] : the line that matters"));

            // The next minute the place is queued again, after a line saying how many were held back.
            now += 60_000;
            LogUtility.LogQueue("a minute later", "QueueBounds.Loud", "rbxlog.txt", true);
            var last = Queue().Last().Text;
            Assert.Contains($"{2 * LogFile.MaxLinesPerSourceAMinute} more lines from here were not written", last);
            Assert.EndsWith("[QueueBounds.Loud] : a minute later", last);
        }

        [Theory]
        [InlineData("errorlog.txt")]
        [InlineData("validatorlog.txt")]
        [InlineData("apilog.txt")]
        [InlineData("adjlog.txt")]
        [InlineData("sclog.txt")]
        public async Task A_log_past_the_old_cutoff_is_moved_aside_and_written_again(string file)
        {
            Action<string, string> log = file switch
            {
                "errorlog.txt" => ErrorLogUtility.LogError,
                "validatorlog.txt" => (m, l) => ValidatorLogUtility.Log(m, l),
                "apilog.txt" => (m, l) => APILogUtility.Log(m, l),
                "adjlog.txt" => (m, l) => AdjLogUtility.Log(m, l),
                _ => (m, l) => SCLogUtility.Log(m, l),
            };
            // The full log is made in a folder no log points at yet, and only then are the logs pointed at it: a line some
            // other work logs meanwhile (the logs are process-wide) otherwise opened the file first, and it could not be made.
            var root = Path.Combine(_tempRoot, "full") + Path.DirectorySeparatorChar;
            var dir = Path.Combine(root, Globals.IsTestNet != true ? "RBX" : "RBXTest", Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, file);
            using (var f = new FileStream(path, FileMode.CreateNew)) f.SetLength(101L * 1024 * 1024);
            Globals.CustomPath = root;

            log("written after all", "OldCutoff.Place");

            // The log is written behind the call: wait for the line itself, not for the move before it. A read while the
            // writer holds the file open is a line not seen yet, and is tried again.
            static bool Written(string at)
            {
                try { return File.Exists(at) && File.ReadAllLines(at).Any(l => l.EndsWith("[OldCutoff.Place] : written after all")); }
                catch (IOException) { return false; }
            }
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var written = false;
            while (DateTime.UtcNow < deadline && !(written = Written(path))) await Task.Delay(50);
            Assert.True(File.Exists(path + ".1"));
            Assert.Equal(101L * 1024 * 1024, new FileInfo(path + ".1").Length);
            Assert.True(written);
        }
    }
}
