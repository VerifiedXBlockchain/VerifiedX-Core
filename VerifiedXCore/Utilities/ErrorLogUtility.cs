using ElmahCore;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VerifiedXCore.Utilities
{
    public class ErrorLogUtility
    {
        public static void LogError(string message, string location) => VerifiedXCore.Utilities.SafeTask.Forget(LogErrorAsync(message, location), "ErrorLogUtility.LogError");

        private static async Task LogErrorAsync(string message, string location)
        {
            try
            {
                var databaseLocation = Globals.IsTestNet != true ? "Databases" : "DatabasesTestNet";
                var mainFolderPath = Globals.IsTestNet != true ? "RBX" : "RBXTest";

                var errorMessage = "[" + DateTime.Now.ToString() + "]" + " : " + "[" + location + "]";

                var text = errorMessage + " : " + message;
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
                
                // A file of any size is written to: LogFile moves a full one aside first.
                await LogFile.AppendAsync(path + "errorlog.txt", Environment.NewLine + text, location);
                    

            }
            catch (Exception ex)
            {

            }
        }
    }
}
