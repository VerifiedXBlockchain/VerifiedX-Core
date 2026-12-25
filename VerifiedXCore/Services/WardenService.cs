using VerifiedXCore.Utilities;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;

namespace VerifiedXCore.Services
{
    public class WardenService
    {
        /// <summary>
        /// The child node's start info. Each argument is passed as given (ArgumentList): joined with spaces, an apitoken= or
        /// encpass= value containing a space reached the child as two arguments.
        /// </summary>
        internal static ProcessStartInfo ChildStartInfo(string fileName, IEnumerable<string> args, string? workingDirectory)
        {
            var info = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = false,
            };
            if (workingDirectory != null) info.WorkingDirectory = workingDirectory;
            foreach (var a in args) info.ArgumentList.Add(a);
            return info;
        }

        /// <summary>The arguments as they may be logged: credential values replaced.</summary>
        internal static IEnumerable<string> RedactCredentials(IEnumerable<string> args) =>
            args.Select(a => StartArgs.TryGetValue(a, "apitoken", out _) ? "apitoken=***"
                : StartArgs.TryGetValue(a, "encpass", out _) ? "encpass=***" : a);

        private static HttpClient? _httpClient;

        // ── Stopping ────────────────────────────────────────────────────────────────────────────

        /// <summary>How long a child that was asked to end is given: it ends itself before that (NodeShutdown.HardLimit).</summary>
        internal static TimeSpan ChildClose => NodeShutdown.HardLimit + TimeSpan.FromSeconds(3);
        private static readonly TaskCompletionSource StopAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly List<PosixSignalRegistration> Signals = new();

        [DllImport("libc", EntryPoint = "kill")] private static extern int SendSignal(int pid, int signal);
        private const int SigTerm = 15;

        /// <summary>A stop of the warden (a service manager's, Ctrl+C) is one of the node: the child is stopped in order, and then the warden ends.</summary>
        private static void HandleSignals()
        {
            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP })
            {
                try { Signals.Add(PosixSignalRegistration.Create(signal, context => { context.Cancel = true; StopAsked.TrySetResult(); })); }
                catch (Exception ex) { LogUtility.Log($"{signal} is not handled on this system: {ex.Message}", "WardenService.HandleSignals()"); }
            }
        }

        /// <summary>
        /// Has the child close as on any other way out, and kills it only when it is still there after <see cref="ChildClose"/>.
        /// The signal is sent again meanwhile: one that comes in the first moment of a start is not seen. Windows has no such
        /// signal: a console's Ctrl+C reaches the child itself, and one that does not answer is killed as it was before.
        /// </summary>
        private static async Task StopChildAsync(Process child, Task exited, int signal, bool windowsWaits)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < ChildClose && !child.HasExited)
            {
                if (!OperatingSystem.IsWindows()) SendSignal(child.Id, signal);
                else if (!windowsWaits) break;
                await Task.WhenAny(exited, Task.Delay(5000));
            }
            if (child.HasExited) return;
            LogUtility.Log($"Killing child process (PID: {child.Id})...", "WardenService.StopChildAsync()");
            child.Kill(true);
            await Task.WhenAny(exited, Task.Delay(5000));
        }

        /// <summary>
        /// Whether the child ended by itself or the warden was asked to stop, within <paramref name="wait"/>. <paramref name="exited"/>
        /// is the child's one wait for its end: each that is asked for stays with the process until then, and this is asked for days.
        /// </summary>
        internal static async Task<bool> EndedWithinAsync(Process child, Task exited, TimeSpan wait) =>
            await Task.WhenAny(exited, StopAsked.Task, Task.Delay(wait)) is var first && (first == StopAsked.Task || child.HasExited);

        public static async Task StartWarden(string[] args)
        {
            HandleSignals();
            LogUtility.Log("Warden mode started - Will monitor and restart child process as needed", "WardenService.StartWarden()");
            
            // Ensure enableapi and logmemory are in args
            var argsList = args.ToList();
            if (!argsList.Any(x => x.ToLower() == "enableapi"))
            {
                argsList.Add("enableapi");
            }
            if (!argsList.Any(x => x.ToLower() == "logmemory"))
            {
                argsList.Add("logmemory");
            }

            Globals.ApplyNetworkHeights(); // the same heights Program.cs sets; the child process sets its own at startup

            Config.Config.EstablishConfigFile();
            Config.Config.EstablishABLFile();
            var config = Config.Config.ReadConfigFile();
            var configMismatch = Config.Config.TestnetConfigMismatch(config);
            if (configMismatch != null)
            {
                Console.WriteLine(configMismatch);
                ErrorLogUtility.LogError(configMismatch, "Config.TestnetConfigMismatch()");
                Environment.Exit(1);
            }
            Config.Config.ProcessConfig(config);
            Config.Config.ProcessABL();

            // Remove "warden" from args and add "warden_monitoring"
            argsList.RemoveAll(x => x.ToLower() == "warden");
            argsList.Add("warden_monitoring");

            _httpClient = new HttpClient(VerifiedXCore.Utilities.NodeHttp.NewHandler())
            {
                Timeout = TimeSpan.FromSeconds(5)
            };

            var exitCode = 0;                       // a stop asked of the warden
            while (!StopAsked.Task.IsCompleted)
            {
                try
                {
                    using var child = StartChildProcess(argsList.ToArray());
                    if (child != null)
                    {
                        // Wait 180 seconds before starting health checks (allows PLONK params download + load on slow machines)
                        LogUtility.Log("Waiting 180 seconds before starting health checks...", "WardenService.StartWarden()");
                        var exited = child.WaitForExitAsync();
                        var ended = await EndedWithinAsync(child, exited, TimeSpan.FromSeconds(180));
                        while (!ended && await CheckChildHealth())
                            ended = await EndedWithinAsync(child, exited, TimeSpan.FromSeconds(15));

                        if (StopAsked.Task.IsCompleted)
                        {
                            LogUtility.Log("The warden was asked to stop - stopping the child process...", "WardenService.StartWarden()");
                            await StopChildAsync(child, exited, SigTerm, windowsWaits: true);
                            break;
                        }
                        if (!child.HasExited)
                        {
                            LogUtility.Log("Child process health check failed - restarting...", "WardenService.StartWarden()");
                            await StopChildAsync(child, exited, NodeShutdown.WardenRestartSignal, windowsWaits: false);
                        }

                        // 99: the child was asked to end, by its user or a signal of its own, also when it was on its way out
                        // while its health check failed. It is not started again.
                        if (child.HasExited && child.ExitCode == 99)
                        {
                            LogUtility.Log("Child process exited with code 99 (intentional user exit) - stopping warden...", "WardenService.StartWarden()");
                            exitCode = 99;
                            break;
                        }
                    }
                    LogUtility.Log("Child process stopped - waiting 60 seconds before restart...", "WardenService.StartWarden()");
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Error in warden loop: {ex.Message}", "WardenService.StartWarden()");
                }
                await Task.WhenAny(StopAsked.Task, Task.Delay(60000));
            }

            Console.WriteLine("Warden service stopped. Exiting Now.");
            Environment.Exit(exitCode);
        }

        private static Process? StartChildProcess(string[] args)
        {
            try
            {
                var isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
                ProcessStartInfo startInfo;
                
                if (isLinux)
                {
                    // Linux: Use dotnet + DLL path
                    var exeLocation = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location);
                    if (string.IsNullOrEmpty(exeLocation))
                    {
                        ErrorLogUtility.LogError("Could not determine assembly location", "WardenService.StartChildProcess()");
                        return null;
                    }
                    
                    var dllPath = Path.Combine(exeLocation, "VerifiedXCore.dll");
                    
                    // Build arguments: "dllPath arg1 arg2 arg3"
                    var allArgs = new List<string> { dllPath };
                    allArgs.AddRange(args);
                    
                    startInfo = ChildStartInfo("dotnet", allArgs, exeLocation);

                    LogUtility.Log($"Starting child process on Linux: dotnet {string.Join(" ", RedactCredentials(allArgs))}", "WardenService.StartChildProcess()");
                }
                else
                {
                    // Windows: Use executable directly
                    var executablePath = Process.GetCurrentProcess().MainModule?.FileName;
                    if (string.IsNullOrEmpty(executablePath))
                    {
                        ErrorLogUtility.LogError("Could not determine executable path", "WardenService.StartChildProcess()");
                        return null;
                    }

                    startInfo = ChildStartInfo(executablePath, args, null);
                    
                    LogUtility.Log($"Starting child process on Windows: {executablePath} {string.Join(" ", RedactCredentials(args))}", "WardenService.StartChildProcess()");
                }

                var child = new Process { StartInfo = startInfo };
                child.Start();

                LogUtility.Log($"Child process started with PID: {child.Id}", "WardenService.StartChildProcess()");
                return child;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to start child process: {ex.Message}", "WardenService.StartChildProcess()");
                return null;
            }
        }

        private static async Task<bool> CheckChildHealth()
        {
            try
            {
                // Check if API responds
                var url = $"http://localhost:{Globals.APIPort}/api/v1/";
                var response = await _httpClient!.GetAsync(url);
                
                return response.IsSuccessStatusCode || response.Headers.Contains(RequestGate.ClosingHeader); // closing: it ends by itself
            }
            catch
            {
                return false;
            }
        }
    }
}
