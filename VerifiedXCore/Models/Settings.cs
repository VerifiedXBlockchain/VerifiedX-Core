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

        public static async Task InitiateStartupUpdate()
        {
            var settingsDb = GetSettingsDb();

            if (settingsDb != null)
            {
                var settingRec = GetSettings();
                if(settingRec != null )
                {
                    settingRec.LastStartup = DateTime.Now;
                    settingRec.CorrectShutdown = false;

                    settingsDb.UpdateSafe(settingRec);
                }
                
            }
        }

        /// <summary>How long a stop waits for the block that is being judged or applied, in milliseconds. (Tests lower it.)</summary>
        internal static int BlockWaitMs = 10_000;

        /// <summary>How long a stop keeps blocks from being taken, in milliseconds: longer than its exit takes. (Tests lower it.)</summary>
        internal static int HoldMs = 60_000;

        private sealed record Hold(Task<bool> Got);

        /// <summary>The stop that keeps blocks from being taken, if any. Changed under <see cref="_stopping"/>.</summary>
        private static Hold? _hold;
        private static readonly object _stopping = new();

        /// <summary>Takes the lock blocks are judged and applied under, once for however many stops are asked for. False when a block kept it for too long.</summary>
        private static Hold HoldBlocks()
        {
            lock (_stopping)
            {
                if (_hold != null) return _hold;
                _hold = new Hold(Services.BlockValidatorService.ValidateBlockSemaphore.WaitAsync(BlockWaitMs));
                SafeTask.Forget(GoOnWithoutAnExitAsync(_hold), "Settings.GoOnWithoutAnExitAsync");
                return _hold;
            }
        }

        /// <summary>
        /// A stop that does not come to its exit (a restart whose program cannot be started) leaves a node that goes on: it takes blocks again, and
        /// the stop does not count as a good one, nor is it noted as one any more if it was only held up.
        /// </summary>
        private static async Task GoOnWithoutAnExitAsync(Hold hold)
        {
            await Task.Delay(HoldMs).ConfigureAwait(false);
            DbBackgroundWork.Run(() =>
            {
                lock (_stopping)
                {
                    if (!ReferenceEquals(hold, _hold)) return;
                    try { _ = InitiateStartupUpdate(); }
                    finally { TakeBlocksAgain(); }
                }
            });
        }

        /// <summary>Gives back the lock a stop holds.</summary>
        internal static void TakeBlocksAgain()
        {
            lock (_stopping)
            {
                if (_hold is { } hold && hold.Got.Result) Services.BlockValidatorService.ValidateBlockSemaphore.Release();
                _hold = null;
            }
        }

        public static async Task InitiateShutdownUpdate()
        {
            // No block is taken from here to the exit. One applied after the stop is noted could be cut off between its writes, or leave a
            // mark on the state that is not written any more. Where the block being applied does not end in time, the exit may cut it off,
            // and the stop is not a good one.
            var hold = HoldBlocks();
            var blocksEnded = await hold.Got;

            var settingsDb = GetSettingsDb();

            if (settingsDb != null)
            {
                var settingRec = GetSettings();
                if(settingRec != null )
                {
                    settingRec.LastShutdown = DateTime.Now;
                    var written = Services.StateTreiStatusService.WriteBeforeStop();
                    lock (_stopping)
                    {
                        settingRec.CorrectShutdown = written && blocksEnded && ReferenceEquals(hold, _hold);

                        settingsDb.UpdateSafe(settingRec);

                        DbContext.DB_Settings.Commit();
                    }

                    await Task.Delay(500);
                }
            }

            if(!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                Globals.LastProofBlockheight = 999_999_999_999_999_999;
                bool run = true;
                while (run)
                {
                    foreach (var proof in Globals.WinningProofs)
                    {
                        if (proof.Value != null)
                        {
                            if (proof.Value.Address == Globals.ValidatorAddress)
                            {
                                await Task.Delay(10000);
                                continue;
                            }
                        }
                    }

                    run = false;
                }
            }
        }
    }
}
