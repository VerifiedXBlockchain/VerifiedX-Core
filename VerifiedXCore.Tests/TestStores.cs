using System;
using System.IO;
using System.Linq;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Closes the node's stores at the end of a test. One whose log writer is not done within the node's own wait is waited for
    /// longer, and the output says so. Left open it would go on writing to a deleted file, whose room comes back only once
    /// the test process ends. A test does not fail for it: the disk may be slow.
    /// </summary>
    internal static class TestStores
    {
        /// <summary>How often the text stands in the error log. It is written behind its caller: waited for until it is there as often as expected, and a moment more.</summary>
        internal static int TimesInTheErrorLog(string text, int expected)
        {
            int Times() => System.IO.Directory.EnumerateFiles(Globals.CustomPath!, "errorlog.txt", System.IO.SearchOption.AllDirectories).Sum(file =>
            {
                using var from = new System.IO.StreamReader(new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite));
                return from.ReadToEnd().Split(text).Length - 1;
            });
            System.Threading.SpinWait.SpinUntil(() => Times() >= expected, 10_000);
            System.Threading.Thread.Sleep(300);
            return Times();
        }

        internal static TimeSpan Patience = TimeSpan.FromSeconds(60);

        /// <summary>For a test that fills the pool by itself: the node takes nothing more into it while so much waits for the disk.</summary>
        internal static void WaitForThePoolsWrites() => Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_Mempool, Patience));

        internal static void CloseAll(Action<string>? tell = null)
        {
            tell ??= Console.WriteLine;
            string why;
            try { DbContext.CloseDB(); return; }
            catch (IOException ex) { why = ex.Message; }
            catch (Exception ex) { tell($"The stores of a test did not close: {ex}"); return; }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var store in DbContext.Stores().Where(x => why.Contains($"{x.Name}: its log writer has not caught up", StringComparison.Ordinal)))
            {
                StoreCheckpoint.WaitForWriterToEnd(store.Db, Patience > clock.Elapsed ? Patience - clock.Elapsed : TimeSpan.Zero);
                var still = StoreCheckpoint.Close(store.Name, store.Db);
                tell(still == null ? $"{store.Name} closed only after {clock.Elapsed.TotalSeconds:0.0} s more: its log writer was late." : $"A store of a test stays open: {still}");
            }
        }
    }
}
