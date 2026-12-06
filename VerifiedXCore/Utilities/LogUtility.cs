using ElmahCore;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VerifiedXCore.Utilities
{
    public class LogUtility
    {
        private static ConcurrentQueue<(string Text, string FileName)> FileQueue = new ConcurrentQueue<(string, string)>();

        /// <summary>
        /// Log lines quote what callers sent (a lock id, an address), and the queue drains only as fast as the disk takes
        /// it: a flood of requests with megabyte fields grew memory until the process ended. A line keeps its first
        /// <see cref="MaxMessageChars"/> characters, and past <see cref="MaxQueued"/> waiting lines new ones are dropped.
        /// A line is counted against its source's minute (<see cref="LogFile.MaxLinesPerSourceAMinute"/>) before it is
        /// queued, so one place logging at will fills neither the file nor the queue the other places' lines wait in.
        /// </summary>
        public const int MaxMessageChars = 4096;
        public const int MaxQueued = 20_000;
        /// <summary>Lines waiting to be written now (the memory log).</summary>
        public static int QueuedLines => FileQueue.Count;

        /// <summary>A message cut to its first <see cref="MaxMessageChars"/> characters, for every log destination.</summary>
        public static string Shorten(string message) =>
            message != null && message.Length > MaxMessageChars
                ? message.Substring(0, MaxMessageChars) + $"... [{message.Length - MaxMessageChars} more characters]"
                : message;

        private static void Enqueue(string message, string location, string fileName)
        {
            if (FileQueue.Count >= MaxQueued) return;
            message = Shorten(message);
            if (location != null && location.Length > MaxMessageChars)
                location = location.Substring(0, MaxMessageChars);
            var text = Environment.NewLine + "[" + DateTime.Now + "]" + " : " + "[" + location + "]" + " : " + message;
            if (LogFile.WithinSourceBudget(fileName, location, text) is not { } within) return;
            FileQueue.Enqueue((within, fileName));
        }

        public static void LogQueue(string message, string location, string fileName, bool log)
        {
            if(!log)
                return; // this disables the log queue
            Enqueue(message, location, fileName);
        }

        private static async Task LogEnqueue(string message, string location, string fileName, bool log)
        {
            if (!log)
                return; // this disables the log queue
            Enqueue(message, location, fileName);
        }

        public static async Task LogLoop()
        {
            var databaseLocation = Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet";
            var mainFolderPath = Globals.IsTestNet != true ? "RBX" : "RBXTest";
            
            string path = "";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                path = homeDirectory + Path.DirectorySeparatorChar + mainFolderPath.ToLower() + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
            }
            else
            {
                if (Debugger.IsAttached)
                {
                    path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "DBs" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
                else
                {
                    path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
            }

            if (!string.IsNullOrEmpty(Globals.CustomPath))
            {
                path = Globals.CustomPath + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
            }

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            while (true)
            {
                while(FileQueue.Count > 0)
                {
                    if(FileQueue.TryDequeue(out var content))
                    {
                        try
                        {
                            // Counted against its source when it was queued.
                            await LogFile.AppendAsync(path + content.FileName, content.Text, source: null);
                        }
                        catch (Exception ex)
                        {
                            // Don't let a single write failure kill the entire log loop
                            Console.WriteLine($"[LogUtility.LogLoop] Failed to write log entry: {ex.Message}");
                        }
                    }
                }

                await Task.Delay(20);
            }
        }
        public static void Log(string message, string location, bool firstEntry = false) => VerifiedXCore.Utilities.SafeTask.Forget(LogAsync(message, location, firstEntry), "LogUtility.Log");

        private static async Task LogAsync(string message, string location, bool firstEntry = false)
        {
            try
            {
                var databaseLocation = Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet";
                var mainFolderPath = Globals.IsTestNet != true ? "RBX" : "RBXTest";

                var locationMessage = "[" + DateTime.Now.ToString() + "]" + " : " + "[" + location + "]";
                var text = "[" + DateTime.Now.ToString() +  "]" + " : " + "[" + location + "]" + " : " + message;
                string path = "";
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    path = homeDirectory + Path.DirectorySeparatorChar + mainFolderPath.ToLower() + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
                else
                {
                    if (Debugger.IsAttached)
                    {
                        path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "DBs" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                    }
                    else
                    {
                        path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                    }
                }

                if (!string.IsNullOrEmpty(Globals.CustomPath))
                {
                    path = Globals.CustomPath + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }

                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }
                if (firstEntry == true)
                {
                    await LogFile.AppendAsync(path + "rbxlog.txt", Environment.NewLine + " ", null);
                }

                await LogEnqueue(message, location, "rbxlog.txt", true);
                //await LogFile.AppendAsync(path + "rbxlog.txt", Environment.NewLine + text);
                VFXLogging.LogInfo(message, location);
            }
            catch (Exception ex)
            {
                try
                {
                    // Synchronous fallback — async void swallows exceptions silently,
                    // so we must not let the catch block itself rely on async infrastructure.
                    var fallbackText = $"[{DateTime.Now}] [LogUtility.Log] Error Logging: {ex}{Environment.NewLine}Original message: [{location}] {message}";
                    Console.WriteLine(fallbackText);
                    LogEnqueue($"Error Logging: {ex}", "", "rbxlog.txt", true).ConfigureAwait(false);
                }
                catch
                {
                    // Last resort — prevent async void from crashing the process
                }
            }
        }

        public static async Task ClearLog()
        {
            var databaseLocation = Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet";
            var mainFolderPath = Globals.IsTestNet != true ? "RBX" : "RBXTest";

            string path = "";

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                path = homeDirectory + Path.DirectorySeparatorChar + mainFolderPath.ToLower() + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
            }
            else
            {
                if (Debugger.IsAttached)
                {
                    path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "DBs" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
                else
                {
                    path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
            }

            if (!string.IsNullOrEmpty(Globals.CustomPath))
            {
                path = Globals.CustomPath + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
            }

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            await File.WriteAllTextAsync(path + "rbxlog.txt", "");
        }

        public static async Task<string> ReadLog()
        {
            var databaseLocation = Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet";
            var mainFolderPath = Globals.IsTestNet != true ? "RBX" : "RBXTest";

            string path = "";

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                path = homeDirectory + Path.DirectorySeparatorChar + mainFolderPath.ToLower() + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
            }
            else
            {
                if (Debugger.IsAttached)
                {
                    path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "DBs" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
                else
                {
                    path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
            }

            if (!string.IsNullOrEmpty(Globals.CustomPath))
            {
                path = Globals.CustomPath + mainFolderPath + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
            }

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            var result = await File.ReadAllLinesAsync(path + "rbxlog.txt");

            StringBuilder strBld = new StringBuilder();

            foreach (var line in result)
            {
                strBld.AppendLine(line);
            }

            return strBld.ToString();
        }
    }
}
