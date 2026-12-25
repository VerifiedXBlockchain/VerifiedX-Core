using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

/// <summary>
/// The runtime runs this in the program the test below starts, before its Main (DOTNET_STARTUP_HOOKS wants this name and no
/// namespace). Once the program has applied its config it gets ports of its own (on testnet a config cannot set them, and a
/// node that finds another on its port ends), no Electrum servers, and no wait for the 400 MB of proof parameters. It has no
/// peers either: its home holds no peer and no chain. Asked for by a variable, it makes the runtime collect garbage many
/// times with threads at work, and then leaves a file that says so.
///
/// A program started with nohup, or by one that was, ignores SIGHUP, and the runtime leaves it so. The node then goes on
/// after a SIGHUP, as whoever started it asked. Here it is not to depend on how the tests were started.
/// </summary>
internal static class StartupHook
{
    [DllImport("libc", EntryPoint = "signal")] private static extern IntPtr OnSignal(int signal, IntPtr handler);

    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows()) OnSignal(1, IntPtr.Zero);      // SIGHUP, SIG_DFL: before the runtime looks at it
        Prepare();
    }

    private static void Prepare() => new Thread(() =>
    {
        // The last thing the config sets for testnet.
        while (VerifiedXCore.Globals.ClientSettings?.FirstOrDefault()?.Host != VerifiedXCore.Bitcoin.VfxSignet.Hosts.First()) Thread.Yield();
        VerifiedXCore.Globals.ClientSettings = new();
        (VerifiedXCore.Globals.Port, VerifiedXCore.Globals.APIPort, VerifiedXCore.Globals.ValAPIPort) = (FreePort(), FreePort(), FreePort());
        VerifiedXCore.Globals.PrivateTxProofRulesHeight = long.MaxValue;
        if (Environment.GetEnvironmentVariable("VFX_TEST_COLLECT") is { } done) Collect(done);
    }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();

    private static void Collect(string done)
    {
        var over = false;
        var work = 0L;
        for (var i = 0; i < 4; i++) new Thread(() => { while (!Volatile.Read(ref over)) for (var n = 0; n < 1_000_000; n++) work += n; }) { IsBackground = true }.Start();
        for (var i = 0; i < 200; i++) { GC.Collect(); Thread.Sleep(5); }
        Volatile.Write(ref over, true);
        File.WriteAllText(done, work.ToString());
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }
}

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The program itself, as a process of its own with a home and ports of its own, stopped by a real signal as a
    /// service manager does. Its web requests go to a proxy that is not there, and it is stopped as soon as its start is
    /// recorded.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StopOfARealNodeTests : IDisposable
    {
        [DllImport("libc", EntryPoint = "kill")] private static extern int SendSignal(int pid, int signal);

        private readonly string _home = Path.Combine(Path.GetTempPath(), $"real_node_{Guid.NewGuid():N}");
        private Process? _node, _child;             // the program started here, and the node it runs when it is a warden
        private readonly System.Text.StringBuilder _said = new();

        public void Dispose()
        {
            try { if (_node is { HasExited: false }) _node.Kill(true); } catch { }
            try { if (_child is { HasExited: false }) _child.Kill(true); } catch { }
            try { Directory.Delete(_home, true); } catch { }
        }

        private string NodeFolder => RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? Path.Combine(_home, "rbxtest") : Path.Combine(_home, ".local", "share", "RBXTest");

        private string Collected => Path.Combine(_home, "collected");

        private void Start(params string[] more) => Start(false, more);

        private void Start(bool collect, params string[] more)
        {
            Directory.CreateDirectory(Path.Combine(NodeFolder, "ConfigTestNet"));
            File.WriteAllLines(Path.Combine(NodeFolder, "ConfigTestNet", "config.txt"), new[] { "TestNet=true" });
            // By its own executable, which a warden also starts its child with (on Linux: dotnet, found by the path).
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "VerifiedXCore")) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = _home };
            foreach (var arg in new[] { "testnet", "headless" }.Concat(more)) info.ArgumentList.Add(arg);
            info.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName!);
            info.Environment["HOME"] = _home;
            info.Environment.Remove("XDG_DATA_HOME");
            if (collect) info.Environment["VFX_TEST_COLLECT"] = Collected;
            info.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StopOfARealNodeTests).Assembly.Location;
            foreach (var proxy in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" }) info.Environment[proxy] = "http://127.0.0.1:1";
            _node = Process.Start(info)!;
            void Heard(object _, DataReceivedEventArgs e) { lock (_said) _said.AppendLine(e.Data); }
            _node.OutputDataReceived += Heard;
            _node.ErrorDataReceived += Heard;
            _node.BeginOutputReadLine();
            _node.BeginErrorReadLine();
        }

        /// <summary>What it printed, and the errors it logged.</summary>
        private string Said
        {
            get
            {
                var errors = Path.Combine(NodeFolder, "DatabasesTestNet", "errorlog.txt");
                lock (_said) return _said + (File.Exists(errors) ? File.ReadAllText(errors) : "");
            }
        }

        /// <summary>The mark as a process that starts now would find it; null while there is none.</summary>
        private bool? Mark()
        {
            var folder = Path.Combine(NodeFolder, "DatabasesTestNet");
            var copy = Path.Combine(_home, $"copy_{Guid.NewGuid():N}");
            Directory.CreateDirectory(copy);
            try
            {
                foreach (var file in Directory.GetFiles(folder, "rsrvsettings*.db"))
                {
                    using var from = new FileStream(file, System.IO.FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var to = File.Create(Path.Combine(copy, Path.GetFileName(file)));
                    from.CopyTo(to);
                }
                if (!File.Exists(Path.Combine(copy, DbContext.RSRV_DB_SETTINGS))) return null;
                using var db = new LiteDatabase(Path.Combine(copy, DbContext.RSRV_DB_SETTINGS));
                return db.GetCollection(DbContext.RSRV_SETTINGS).FindAll().SingleOrDefault()?["CorrectShutdown"].AsBoolean;
            }
            catch (Exception ex) when (ex is IOException or LiteException or DirectoryNotFoundException) { return null; }    // copied while it was written
            finally { Directory.Delete(copy, true); }
        }

        [Theory]
        [InlineData(15)]     // SIGTERM
        [InlineData(1)]      // SIGHUP
        public void ASignalEndsTheProgram_WithItsShutdownMarkedClean(int signal)
        {
            if (OperatingSystem.IsWindows()) return;             // no signal to send
            Start();
            UntilItsStartIsRecorded();
            SendSignal(_node!.Id, signal);
            Assert.True(_node.WaitForExit(90_000), "it goes on: " + Said);
            Assert.True(_node.ExitCode == 0, $"exit code {_node.ExitCode}: {Said}");
            Assert.True(Mark(), Said);
        }

        private void UntilItsStartIsRecorded()
        {
            Assert.True(SpinWait.SpinUntil(() => _node!.HasExited || Mark() == false, TimeSpan.FromSeconds(120)), Said);
            Assert.False(_node!.HasExited, Said);
        }

        /// <summary>
        /// A warden tells a node that does not answer to end, with a signal of its own and an exit code that has it started
        /// again. The runtime's own signals (it halts threads with one for a garbage collection) are not taken for it.
        /// </summary>
        [Fact]
        public void AWardensNode_IsNotEndedByTheRuntimesOwnSignals_ButByTheWardens()
        {
            if (OperatingSystem.IsWindows()) return;
            Start(collect: true, "warden_monitoring");
            UntilItsStartIsRecorded();
            Assert.True(SpinWait.SpinUntil(() => _node!.HasExited || File.Exists(Collected), TimeSpan.FromSeconds(120)), Said);
            Assert.False(_node!.HasExited, Said);
            SendSignal(_node.Id, NodeShutdown.WardenRestartSignal);
            Assert.True(_node.WaitForExit(90_000), "it goes on: " + Said);
            Assert.True(_node.ExitCode == 1, $"exit code {_node.ExitCode}: {Said}");
            Assert.True(Mark(), Said);
        }

        /// <summary>
        /// A service manager stops the warden, and a user may stop the node under it: either way both end, the node with its
        /// stores closed, and none is started again.
        /// </summary>
        [Theory]
        [InlineData("the warden", 0)]
        [InlineData("its node", 99)]
        public void AStopUnderAWarden_EndsBoth_WithTheShutdownMarkedClean(string stopped, int code)
        {
            if (OperatingSystem.IsWindows()) return;
            Start("warden");
            UntilItsStartIsRecorded();
            using (var list = Process.Start(new ProcessStartInfo("pgrep", $"-P {_node!.Id}") { RedirectStandardOutput = true })!)
                _child = Process.GetProcessById(int.Parse(list.StandardOutput.ReadToEnd().Trim()));
            SendSignal((stopped == "the warden" ? _node : _child).Id, 15);
            Assert.True(_node.WaitForExit(95_000), "it goes on: " + Said);
            Assert.True(_node.ExitCode == code, $"exit code {_node.ExitCode}: {Said}");
            Assert.True(_child.WaitForExit(1000), "the node goes on");
            Assert.True(Mark(), Said);
        }
    }
}
