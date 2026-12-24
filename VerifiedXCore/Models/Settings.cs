using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Models
{
    public class Settings
    {
        public int Id { get; set; }
        public bool CorrectShutdown { get; set; }
        public DateTime? LastShutdown { get; set; }
        public DateTime? LastStartup { get; set; }
        public bool CalledToSeed { get; set; }


        #region Get Settings DB
        public static LiteDB.ILiteCollection<Settings>? GetSettingsDb()
        {
            try
            {
                var settings = DbContext.DB_Settings.GetCollection<Settings>(DbContext.RSRV_SETTINGS);
                return settings;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "Settings.GetSettings()");
                return null;
            }

        }

        #endregion

        public static Settings? GetSettings()
        {
            var settingsDb = GetSettingsDb();

            if(settingsDb != null)
            {
                var settingRec = settingsDb.Query().FirstOrDefault();
                if(settingRec == null)
                {
                    Settings setting = new Settings
                    {
                        CorrectShutdown = true,
                        LastShutdown = null,
                        LastStartup = null,
                    };

                    settingsDb.InsertSafe(setting);
                    settingRec = settingsDb.Query().FirstOrDefault();
                }

                return settingRec;
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// Whether this process recorded its start, and so cleared the mark of the last clean shutdown: only then is the mark
        /// its own to set when it ends.
        /// </summary>
        internal static bool StartRecorded;

        /// <summary>
        /// Clears the clean-shutdown mark for the run that begins, on disk before it returns: a commit alone is still in memory,
        /// and a process that ended before it was written would leave the mark of the run before.
        /// </summary>
        public static async Task InitiateStartupUpdate()
        {
            try
            {
                var settingRec = GetSettings();
                if (settingRec == null) return;
                settingRec.LastStartup = DateTime.Now;
                settingRec.CorrectShutdown = false;
                if (DbContext.SaveOnDisk(DbContext.DB_Settings, () => GetSettingsDb()!.Update(settingRec)) is { } failed)
                    ErrorLogUtility.LogError($"The start of this run could not be recorded ({failed}): if it does not end cleanly, the next start may not see that.", "Settings.InitiateStartupUpdate()");
                StartRecorded = true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The start of this run could not be recorded: {ex.Message}", "Settings.InitiateStartupUpdate()");
            }
        }

        /// <summary>
        /// Marks the shutdown clean. Only NodeShutdown calls it, once every other store is closed; the write is on disk when the
        /// settings store is closed after it (DbContext.CloseWithAllOnDisk).
        /// </summary>
        internal static void MarkCleanShutdown()
        {
            var settingRec = GetSettings() ?? throw new InvalidOperationException("the settings could not be read");
            settingRec.LastShutdown = DateTime.Now;
            settingRec.CorrectShutdown = true;
            if (!GetSettingsDb()!.Update(settingRec)) throw new InvalidOperationException("the settings record was not found");
        }
    }
}
