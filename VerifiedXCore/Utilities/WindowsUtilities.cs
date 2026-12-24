using VerifiedXCore.Commands;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace VerifiedXCore.Utilities
{
    public class WindowsUtilities
    {
        static SemaphoreSlim AdjAutoRestartLock = new SemaphoreSlim(1, 1);
        public static class DisableConsoleQuickEdit
        {
            const uint ENABLE_QUICK_EDIT = 0x0040;

            // STD_INPUT_HANDLE (DWORD): -10 is the standard input device.
            const int STD_INPUT_HANDLE = -10;

            [DllImport("kernel32.dll", SetLastError = true)]
            static extern IntPtr GetStdHandle(int nStdHandle);

            [DllImport("kernel32.dll")]
            static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

            [DllImport("kernel32.dll")]
            static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

            internal static bool Go()
            {
                try
                {
                    IntPtr consoleHandle = GetStdHandle(STD_INPUT_HANDLE);

                    // get current console mode
                    uint consoleMode;
                    if (!GetConsoleMode(consoleHandle, out consoleMode))
                    {
                        // ERROR: Unable to get console mode.
                        return false;
                    }

                    // Clear the quick edit bit in the mode flags
                    consoleMode &= ~ENABLE_QUICK_EDIT;

                    // set the new mode
                    if (!SetConsoleMode(consoleHandle, consoleMode))
                    {
                        // ERROR: Unable to set console mode
                        return false;
                    }
                }
                catch { }
                
                return true;
            }
        }

        /// <summary>
        /// Starts the node again: with this process's id in the user's VFX-Restart variable, the new process waits until this
        /// one has ended (Program.Main). Throws, with the variable cleared, when it could not be started.
        /// </summary>
        private static void StartNext()
        {
            var path = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly()!.Location)!, "VerifiedXCore.exe");
            NodeShutdown.SetRestartVariable(Environment.ProcessId.ToString());
            try { if (Process.Start(new ProcessStartInfo(path)) == null) throw new InvalidOperationException($"{path} did not start"); }
            catch
            {
                NodeShutdown.SetRestartVariable(null);
                throw;
            }
        }

        public static async Task ClientRestart()
        {
            var shutDownDelay = Task.Delay(2000);
            LogUtility.Log("Send exit has been called. Closing Wallet.", "WindowsUtilities.ClientRestart()");
            var timers = Globals.StopAllTimers;
            Globals.StopAllTimers = true;
            await shutDownDelay;
            await BaseCommandServices.ConsensusNodeInfo();
            await NodeShutdown.ExitAsync(0, "restart", StartNext);
            Globals.StopAllTimers = timers; // still here: the restart could not be started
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
                        if (timeDiff > 80) 
                        {
                            var shutDownDelay = Task.Delay(2000);
                            LogUtility.Log("Send exit has been called. Closing Wallet.", "WindowsUtilities.AdjAutoRestart()");
                            var timers = Globals.StopAllTimers;
                            Globals.StopAllTimers = true;
                            await shutDownDelay;
                            await BaseCommandServices.ConsensusNodeInfo();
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
