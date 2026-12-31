using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    public class BeaconService
    {
        static SemaphoreSlim BeaconServiceLock = new SemaphoreSlim(1, 1);

        public static async Task BeaconRunService(CancellationToken stop = default)
        {
            var selfBeacon = Globals.SelfBeacon;
            if(selfBeacon?.SelfBeaconActive == true)
            {
                await Task.Yield(); // the first round goes over the disk: the node's start does not wait for it
                while (!stop.IsCancellationRequested)
                {
                    var delay = Task.Delay(60000 * 30, stop); // runs every 30 mins
                    if (Globals.StopAllTimers && !Globals.IsChainSynced)
                    {
                        await delay;
                        continue;
                    }

                    await BeaconServiceLock.WaitAsync();
                    try
                    {
                        DeleteExpiredRows();
                        await BeaconFiles.TakeOffUnnamedAsync();
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError(ex.ToString(), "BeaconService.BeaconRunService()"); // the next round tries again
                    }
                    finally
                    {
                        BeaconServiceLock.Release();
                    }

                    await delay;
                }
            }
        }

        /// <summary>Takes off every row that has expired, whatever became of its file. The files themselves go once no row speaks of them (<see cref="BeaconFiles.TakeOffUnnamedAsync"/>).</summary>
        private static void DeleteExpiredRows()
        {
            var currentTime = TimeUtil.GetTime();
            var beaconDataDb = BeaconData.GetBeacon();
            if (beaconDataDb == null) return;
            // Their numbers alone: a beacon may have a great many rows. One sent again meanwhile has a new date, and stays.
            foreach (var id in beaconDataDb.Query().Where(x => x.AssetExpireDate <= currentTime).Select(x => x.Id).ToList())
                beaconDataDb.DeleteManySafe(x => x.Id == id && x.AssetExpireDate <= currentTime);
        }

        //(is authorizard to use beacon, auto delete files after download)
        public static async Task<(bool, bool)> BeaconAuthorization(string address)
        {
            var selfBeacon = Globals.SelfBeacon;
            if(selfBeacon?.SelfBeaconActive == true)
            {
                if(selfBeacon.IsPrivateBeacon)
                {
                    var localAddress = AccountData.GetSingleAccount(address);
                    if (localAddress != null)
                        return selfBeacon.AutoDeleteAfterDownload ? (true, true) : (true,false);
                }
                else
                {
                    return selfBeacon.AutoDeleteAfterDownload ? (true, true) : (true, false); ;
                }
            }
            return (false, false);
        }
    }
}
