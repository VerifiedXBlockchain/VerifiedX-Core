using VerifiedXCore.Commands;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace VerifiedXCore.Utilities
{
    public class LinuxUtilities
    {
        static SemaphoreSlim AdjAutoRestartLock = new SemaphoreSlim(1, 1);
        
        /// <summary>
        /// Starts what starts the node again: it waits for this process to end, then types the command into the node's screen
        /// session. Throws when it could not be started.
        /// </summary>
        private static void StartNext()
        {
            var exeLocation = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location);

            var path = exeLocation + @$"{Path.DirectorySeparatorChar}VerifiedXCore.dll";
            var command = $"while kill -0 {Environment.ProcessId} 2>/dev/null; do sleep 1; done; clear; echo 'Hello, World!'; sleep 2; echo 'Goodbye, World!'; screen -S mainnet -p 0 -X stuff \"dotnet {path}^M\"";

            var escapedArgs = command.Replace("\"", "\\\"");

            ProcessStartInfo info = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exeLocation),
                Arguments = $"-c \"{escapedArgs}\"",
            };
            if (Process.Start(info) == null) throw new InvalidOperationException("bash did not start");
        }

        public static async Task ClientRestart()
        {
            try
            {
                var shutDownDelay = Task.Delay(2000);
                LogUtility.Log("Send exit has been called. Closing Wallet.", "WindowsUtilities.AdjAutoRestart()");
                var timers = Globals.StopAllTimers;
                Globals.StopAllTimers = true;
                await shutDownDelay;
                await NodeShutdown.ExitAsync(0, "restart", StartNext);
                Globals.StopAllTimers = timers; // still here: the restart could not be started
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error: {ex.ToString()}");
            }
        }
        
        public static async Task TestMethod()
        {
            try
            {
                var shutDownDelay = Task.Delay(2000);
                LogUtility.Log("Send exit has been called. Closing Wallet.", "WindowsUtilities.AdjAutoRestart()");
                var timers = Globals.StopAllTimers;
                Globals.StopAllTimers = true;
                await shutDownDelay;
                await NodeShutdown.ExitAsync(0, "restart", StartNext);
                Globals.StopAllTimers = timers; // still here: the restart could not be started
            }
            catch(Exception ex)
            {
                Console.WriteLine($"Error: {ex.ToString()}");
            }
            
        }

        public static async Task AdjAutoRestart()
        {
            if(Globals.AdjudicateAccount != null && !Globals.IsTestNet)
            {
                while (true)
                {
                    var delay = Task.Delay(4000);
                    if (Globals.StopAllTimers && !Globals.IsChainSynced && !Globals.IsTestNet)
                    {
                        await delay;
                        continue;
                    }
                    await AdjAutoRestartLock.WaitAsync();
                    try
                    {
                        var currentTime = TimeUtil.GetTime();
                        var lastBlockTime = Globals.LastBlockAddedTimestamp;
                        var timeDiff = currentTime - lastBlockTime;
                        if (timeDiff > 88) 
                        {
                            var shutDownDelay = Task.Delay(2000);
                            LogUtility.Log("Send exit has been called. Closing Wallet.", "WindowsUtilities.AdjAutoRestart()");
                            var timers = Globals.StopAllTimers;
                            Globals.StopAllTimers = true;
                            await shutDownDelay;
                            await NodeShutdown.ExitAsync(0, "restart", StartNext);
                            Globals.StopAllTimers = timers; // still here: the restart could not be started
                        }
                    }
                    finally
                    {
                        AdjAutoRestartLock.Release();
                    }

                    await delay;
                }
            }
        }
    }
}
