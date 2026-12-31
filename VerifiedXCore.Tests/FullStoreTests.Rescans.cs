using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class FullStoreTests
    {
        /// <summary>
        /// A rescan goes on after its request was answered, over every block, as the node's own work. Asked for again and again it runs once
        /// for an address, few run at a time, and one that ended, or failed, can be asked for again.
        /// </summary>
        [Fact]
        public async Task ARescanAskedForOverAndOver_RunsOnceForAnAddress_AndFewAtATime()
        {
            await Start();
            Startup.APIEnabled = true;
            StoreRoom.RequestWaitMs = 60_000; // each request looks its account up first, however long this machine takes
            StoreRoom.MostWaiting = 1_024; // all 400 are one caller's, whose requests may take half of the places in line
            var addresses = Enumerable.Range(0, 3).Select(_ => NewKey().Address).ToList();
            foreach (var address in addresses) AccountData.GetAccounts().InsertSafe(new Account { Address = address, PublicKey = "x", PrivateKey = "y" });
            using var release = new ManualResetEventSlim();
            var (counts, fails, asked, now, most) = (false, false, 0, 0, 0);
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (call, collection) =>
            {
                if (!Volatile.Read(ref counts) || call != "Query" || collection != DbContext.RSRV_BLOCKS) return;
                Interlocked.Increment(ref asked);
                if (Volatile.Read(ref fails)) throw new System.IO.IOException("The device is not ready.");
                var open = Interlocked.Increment(ref now);
                lock (release) most = Math.Max(most, open);
                if (open > 8) release.Set(); // too many: it is known now
                release.Wait(60_000);
                Interlocked.Decrement(ref now);
            });
            using var host = Api();
            async Task Rescan(string address)
            {
                var (status, text) = await Ask(host, "/api/V1/RescanForTx/" + address, "127.0.0.1");
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Contains("Rescan has started", text);
            }
            var blocks = (int)Globals.LastBlock.Height + 1; // a scan asks for each once
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(450, io);
            try
            {
                counts = true;
                await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => Rescan(addresses[i % 3]))));
                Until(() => Volatile.Read(ref most) > 0, "scans run");
                await Task.Delay(500); // time for the others to begin
                release.Set();
                Assert.InRange(most, 1, 8);
                Until(() => Volatile.Read(ref asked) >= 3 * blocks, "each address is scanned");
                await Task.Delay(300);
                Assert.Equal(3 * blocks, Volatile.Read(ref asked));

                Volatile.Write(ref fails, true);
                Volatile.Write(ref asked, 0);
                await Rescan(addresses[0]);
                Until(() => Volatile.Read(ref asked) > 0, "it is scanned again, and fails");
                await Task.Delay(300);
                Volatile.Write(ref fails, false);
                Volatile.Write(ref asked, 0);
                await Rescan(addresses[0]);
                Until(() => Volatile.Read(ref asked) == blocks, "and again after it failed");
            }
            finally
            {
                release.Set();
                counts = false;
                ThreadPool.SetMinThreads(workers, io);
            }
        }
    }
}
