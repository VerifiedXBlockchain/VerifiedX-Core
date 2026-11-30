using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VerifiedXCore.Utilities
{
    public class AdjLogUtility
    {
        public static void Log(string message, string location, bool firstEntry = false) => VerifiedXCore.Utilities.SafeTask.Forget(LogAsync(message, location, firstEntry), "AdjLogUtility.Log");

        private static async Task LogAsync(string message, string location, bool firstEntry = false)
        {
            try
            {
                bool writeLog = true;
                var databaseLocation = Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet";
                var mainFolderPath = Globals.IsTestNet != true ? "RBX" : "RBXTest";
                var text = "[" + DateTime.Now.ToString() + "]" + " : " + "[" + location + "]" + " : " + message;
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
                    await LogFile.AppendAsync(path + "adjlog.txt", Environment.NewLine + " ", null);
                }

                if (File.Exists(path + "adjlog.txt"))
                {
                    var bytes = LogFile.Length(path + "adjlog.txt");
                    var totalMB = bytes / 1024 / 1024;
                    if (totalMB > 100)
                        writeLog = false;
                    else
                        writeLog = true;
                }

                if(writeLog)
                    await LogFile.AppendAsync(path + "adjlog.txt", Environment.NewLine + text, location);
            }
            catch { }
        }
        
    }
}

