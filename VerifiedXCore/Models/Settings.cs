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
        /// <summary>Tests: the cleared mark is on disk, and not yet noted as this process's own.</summary>
        internal static Action? StartWrittenForTests;

        /// <summary>
        /// Clears the clean-shutdown mark for the run that begins, and reads it back from the file before it answers: a commit
        /// alone is still in memory, and a process that ended before it was written would leave the mark of the run before,
        /// so that the next start took a state it should check. False when that was not achieved in several tries: the node
        /// must then not run (StartupService.RunSettingChecks). Each try is held against the close of the stores
        /// (<see cref="DbBackgroundWork"/>): an exit asked for between the write and the flag waits for the flag and sets the
        /// mark, and one that came first leaves the mark of the run before, with nothing recorded after it.
        /// </summary>
        internal static async Task<bool> RecordStartAsync()
        {
            string? failed = null;
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                using (var unit = DbBackgroundWork.Enter())
                {
                    if (!unit.Entered) return false;                 // the node is ending
                    if ((failed = TryRecordStart()) == null) return StartRecorded = true;
                }
                await Task.Delay(500);
            }
            ErrorLogUtility.LogError($"The start of this run could not be recorded: {failed}.", "Settings.RecordStartAsync()");
            return false;
        }

        /// <summary>One try. Null when the file holds the mark as unset, or why not.</summary>
        internal static string? TryRecordStart()
        {
            try
            {
                var settingRec = GetSettings();
                if (settingRec == null) return "the settings could not be read";
                settingRec.LastStartup = DateTime.Now;
                settingRec.CorrectShutdown = false;
                var found = false;
                if (DbContext.SaveOnDisk(DbContext.DB_Settings, () => found = GetSettingsDb()!.Update(settingRec)) is { } failed) return failed;
                StartWrittenForTests?.Invoke();
                if (!found) return "the settings record was not found";
                return MarkOnDisk() == false ? null : "the file does not hold the change";
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>
        /// The clean-shutdown mark as the settings file holds it after a checkpoint, or null when it holds no record. Read from
        /// a copy in memory: a second engine opened on the file itself would delete the first one's log as it closes.
        /// </summary>
        private static bool? MarkOnDisk()
        {
            using var copy = new MemoryStream();
            using (var file = new FileStream(Path.Combine(GetPathUtility.GetDatabasePath(), DbContext.RSRV_DB_SETTINGS), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                file.CopyTo(copy);
            copy.Position = 0;
            using var db = new LiteDB.LiteDatabase(copy);
            return db.GetCollection<Settings>(DbContext.RSRV_SETTINGS).Query().FirstOrDefault()?.CorrectShutdown;
        }

        /// <summary>
        /// Marks the shutdown clean. Only NodeShutdown calls it, once every other store is on disk; the write is on disk after
        /// the log flush that follows it there.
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
