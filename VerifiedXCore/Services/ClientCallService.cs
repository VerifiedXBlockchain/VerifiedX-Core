using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using VerifiedXCore.Extensions;
using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Security;
using System.Xml.Linq;
using static VerifiedXCore.P2P.ConsensusClient;
using static System.Net.WebRequestMethods;
using System.Text;

namespace VerifiedXCore.Services
{
    public class ClientCallService : IHostedService, IDisposable
    {
        #region Timers and Private Variables
        public static IHubContext<P2PAdjServer> HubContext;
        private readonly IHubContext<P2PAdjServer> _hubContext;
        private readonly IHostApplicationLifetime _appLifetime;
        private int executionCount = 0;        
        private Timer _fortisPoolTimer = null!;
        private Timer _checkpointTimer = null!;
        private Timer _blockStateSyncTimer = null!;
        private Timer _consensusBroadcastTimer = null!;
        private Timer _encryptedPasswordTimer = null!;
        private Timer _assetTimer = null!;
        private static bool FirstRun = false;
        private static bool StateSyncLock = false;
        private static bool AssetLock = false;
        private static bool BroadcastLock = false;
        
        // Rate limiting semaphore for broadcasts to prevent connection saturation
        private static readonly SemaphoreSlim BroadcastSemaphore = new SemaphoreSlim(1, 1);

        public ClientCallService(IHubContext<P2PAdjServer> hubContext, IHostApplicationLifetime appLifetime)
        {
            _hubContext = hubContext;
            HubContext = hubContext;
            _appLifetime = appLifetime;
        }

        public Task StartAsync(CancellationToken stoppingToken)
        {
            _fortisPoolTimer = new Timer(DoFortisPoolBroadcastWork, null, TimeSpan.FromSeconds(90),
                TimeSpan.FromSeconds(90));

            if (Globals.ChainCheckPoint == true)
            {
                var interval = Globals.ChainCheckPointInterval;
                
                _checkpointTimer = new Timer(DoCheckpointWork, null, TimeSpan.FromSeconds(240),
                TimeSpan.FromHours(interval));
            }

            _encryptedPasswordTimer = new Timer(DoPasswordClearWork, null, TimeSpan.FromSeconds(5),
                TimeSpan.FromMinutes(Globals.PasswordClearTime));

            _assetTimer = new Timer(DoAssetWork, null, TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(5));

            //_consensusBroadcastTimer = new Timer(DoConsensusBroadcastWork, null, TimeSpan.FromSeconds(30),
            //    TimeSpan.FromSeconds(30));

            return Task.CompletedTask;
        }

        #endregion

        /// <summary>
        /// Waits for the relay slot every relay of a transaction to the outbound peers takes: one relay every 100 ms. The
        /// slot paces the relays and is given back by the clock, not by the peers' answers: held until every peer had
        /// answered, one outbound peer that took a transaction and did not answer kept each later relay waiting that peer's
        /// whole 10 seconds.
        /// </summary>
        internal static async Task TakeRelaySlot(CancellationToken cancel = default)
        {
            await BroadcastSemaphore.WaitAsync(cancel);
            _ = Task.Delay(100).ContinueWith(_ => BroadcastSemaphore.Release());
        }

        public static async Task Broadcast(string messageType, Transaction data, string method = "")
        {
            await HubContext.Clients.All.SendAsync("GetMessage", messageType, data);

            if (method == "") return;

            if (!Globals.Nodes.Any()) return;

            // Filter to only healthy, connected nodes with proper connection state
            var valNodeList = Globals.Nodes.Values
                .Where(x => x.IsConnected && 
                            x.Connection != null && 
                            x.Connection.State == HubConnectionState.Connected)
                .ToList();

            if (valNodeList == null || valNodeList.Count() == 0) return;

            await TakeRelaySlot();

            // Parallel broadcasting with connection health tracking
            var tasks = valNodeList.Select(async val =>
            {
                try
                {
                    var source = new CancellationTokenSource(10000);
                    await val.Connection.InvokeCoreAsync(method, args: new object?[] { data }, source.Token);
                }
                catch(TaskCanceledException ex) 
                {
                    // Connection timed out - likely unhealthy connection
                    ErrorLogUtility.LogError($"Method Failure: {method} to {val.NodeIP} | Timeout - connection may be unhealthy", "ClientCallService.Broadcast");
                }
                catch(Exception ex) 
                {
                    ErrorLogUtility.LogError($"Method Failure: {method} to {val.NodeIP} | Error: {ex}", "ClientCallService.Broadcast");
                }
            });

            await Task.WhenAll(tasks);
        }

        #region Checkpoint Work
        private void DoCheckpointWork(object? state) => VerifiedXCore.Utilities.SafeTask.Forget(DoCheckpointWorkAsync(state), "ClientCallService.DoCheckpointWork");

        private async Task DoCheckpointWorkAsync(object? state)
        {
            var retain = Globals.ChainCheckPointRetain;
            var path = GetPathUtility.GetDatabasePath();
            var checkpointPath = Globals.ChainCheckpointLocation;
            var zipPath = checkpointPath + "checkpoint_" + DateTime.Now.Ticks.ToString();

            try
            {
                var directoryCount = Directory.GetFiles(checkpointPath).Length;
                if(directoryCount >= retain)
                {
                    FileSystemInfo fileInfo = new DirectoryInfo(checkpointPath).GetFileSystemInfos()
                        .OrderBy(fi => fi.CreationTime).First();
                    fileInfo.Delete();
                }

                ZipFile.CreateFromDirectory(path, zipPath);
                var createDate = DateTime.Now.ToString();
                LogUtility.Log($"Checkpoint successfully created at: {createDate}", "ClientCallService.DoCheckpointWork()");
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError($"Error creating checkpoint. Error Message: {ex.ToString()}", "ClientCallService.DoCheckpointWork()");
            }
        }

        #endregion

        #region Password Clear Work

        private void DoPasswordClearWork(object? state) => VerifiedXCore.Utilities.SafeTask.Forget(DoPasswordClearWorkAsync(state), "ClientCallService.DoPasswordClearWork");

        private async Task DoPasswordClearWorkAsync(object? state) => ClearPasswordIfDue();

        private static bool _toldHolderIsLocked;

        internal static void ClearPasswordIfDue()
        {
            if(Globals.IsWalletEncrypted == true)
            {
                if(string.IsNullOrEmpty(Globals.ValidatorAddress) && Globals.AdjudicateAccount == null && !Globals.NFTsDownloading)
                {
                    // A node that stopped validating still signs for the vault keys it holds shares of (a replaced key's
                    // sweep, withdrawals pinned under it, coins paid to a key's address later), and its shares open only
                    // under the password: it is kept while it holds one, as it is while validating. With no password in
                    // memory the operator is told once to unlock.
                    if (VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.HoldsAShareToSignWith())
                    {
                        if (Globals.EncryptPassword.Length > 0) _toldHolderIsLocked = false;
                        else if (!_toldHolderIsLocked)
                        {
                            _toldHolderIsLocked = true;
                            LogUtility.Log("This node holds vault key shares sealed under the wallet password and the wallet is locked: it cannot sign for its keys until the wallet is unlocked. Once unlocked it stays unlocked while it holds those shares.", "ClientCallService.ClearPasswordIfDue");
                            Console.WriteLine("This node holds vault key shares and its wallet is locked. Unlock the wallet so it can sign for its keys.");
                        }
                        return;
                    }
                    Globals.EncryptPassword.Dispose();
                    Globals.EncryptPassword = new SecureString();
                }
                //Password must remain in order to continue validating. It is not recommend to have your validator be your main source of funds wallet.
                //Recommend transferring funds out to a secure offline wallet. 
            }
        }

        /// <summary>
        /// How long a password entered now is kept, in the words the operator is told: by the rule
        /// <see cref="ClearPasswordIfDue"/> applies. The timer runs on its own clock and skips a turn while assets download, so
        /// the minutes are only about how long it stays.
        /// </summary>
        internal static string PasswordKeptFor()
        {
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress) || Globals.AdjudicateAccount != null) return "while this node validates";
            var holds = false;
            try { holds = VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.HoldsAShareToSignWith(); } catch { }
            return holds ? "while this node holds a share of a vault key" : $"for about {Globals.PasswordClearTime} minutes";
        }
        #endregion

        #region Asset Download/Upload Work

        private void DoAssetWork(object? state) => VerifiedXCore.Utilities.SafeTask.Forget(DoAssetWorkAsync(state), "ClientCallService.DoAssetWork");

        private async Task DoAssetWorkAsync(object? state)
        {
            if (!AssetLock && Globals.AutoDownloadNFTAsset)
            {
                AssetLock = true;
                try
                {
                    await DoAssetPassAsync();
                }
                finally
                {
                    AssetLock = false;
                }
            }
        }

        /// <summary>Sends the download request of every queued download that is due. Not a method call only so that tests can stand in for the beacon.</summary>
        internal static Func<string, string, string, string, Task<string>> RequestDownload = NFTAssetFileUtility.DownloadAssetFromBeacon;

        /// <summary>
        /// One pass of the asset timer. Every call to a beacon has a time limit, and a beacon that does not answer, or has
        /// used up its time in the pass (<see cref="P2PClient.BeaconPassBudget"/>, its calls and file downloads together), is
        /// not asked again in the pass. A beacon holds the pass, and with it the downloads from other beacons, for at most its
        /// time in the pass plus the one call or file download under way when that ran out.
        /// </summary>
        internal static async Task DoAssetPassAsync()
        {
                P2PClient.BeginBeaconPass();
                P2PClient.BeginBeaconStage(1);
                {
                    bool encPassNeeded = false;
                    var currentDate = DateTime.UtcNow;
                    var aqDB = AssetQueue.GetAssetQueue();
                    if(aqDB != null)
                    {
                        var aqList = aqDB.Find(x => x.NextAttempt != null && x.NextAttempt <= currentDate && x.IsComplete != true && 
                            x.AssetTransferType == AssetQueue.TransferType.Download && x.Attempts < 4).ToList();

                        if(aqList.Count() > 0)
                        {
                            if(!Globals.IsWalletEncrypted || (Globals.IsWalletEncrypted && Globals.EncryptPassword.Length > 0))
                            {
                                Globals.NFTsDownloading = true;
                                foreach (var aq in InTurn(aqList, RequestTurn))
                                {
                                    // The pass used up its time: this request and the rest wait for the next pass, which
                                    // starts here.
                                    if (PassOverAt(aq, RequestTurn, out var requestPrior))
                                        continue;
                                    // Every beacon it names failed or used up its time earlier in this pass: not asked, not
                                    // counted, and due again in the next pass.
                                    if (AllBeaconsSkippedThisPass(aq.Locator))
                                    {
                                        RequestTurn.Restore(aq, requestPrior);
                                        continue;
                                    }
                                    var attemptsBefore = aq.Attempts;
                                    var nextBefore = aq.NextAttempt;
                                    var cutBefore = P2PClient.BeaconCallsCutThisPass;
                                    var madeBefore = P2PClient.BeaconCallsMadeThisPass;
                                    aq.Attempts = aq.Attempts < 4 ? aq.Attempts + 1 : aq.Attempts;
                                    var nextAttemptValue = AssetQueue.GetNextAttemptInterval(aq.Attempts);
                                    aq.NextAttempt = DateTime.UtcNow.AddSeconds(nextAttemptValue);
                                    try
                                    {
                                        // Counted before the beacon is asked, so a pass the node does not live through still counts.
                                        aqDB.UpdateSafe(aq);
                                        var result = await RequestDownload(aq.SmartContractUID, aq.Locator, "NA", aq.MD5List);
                                        if (result == "Success")
                                        {
                                            SCLogUtility.Log($"Download Request has been sent", "ClientCallService.DoAssetWork()");
                                            aq.IsComplete = true;
                                            aq.Attempts = 0;
                                            aq.NextAttempt = DateTime.UtcNow;
                                            aqDB.UpdateSafe(aq);
                                        }
                                        else if (P2PClient.BeaconCallsCutThisPass != cutBefore && P2PClient.BeaconCallsMadeThisPass == madeBefore)
                                        {
                                            // No beacon was asked, for want of time left in the stage: not counted, and the
                                            // request keeps its place for the next pass.
                                            aq.Attempts = attemptsBefore;
                                            aq.NextAttempt = nextBefore;
                                            aqDB.UpdateSafe(aq);
                                            RequestTurn.Restore(aq, requestPrior);
                                        }
                                        else
                                        {
                                            SCLogUtility.Log($"Download Request has not been sent. Reason: {result}", "ClientCallService.DoAssetWork()");
                                            aqDB.UpdateSafe(aq);
                                        }

                                    }
                                    catch (Exception ex)
                                    {
                                        SCLogUtility.Log($"Error Performing Asset Download. Error: {ex.ToString()}", "ClientCallService.DoAssetWork()");
                                    }
                                }
                                Globals.NFTsDownloading = false;
                                Globals.NFTFilesReadyEPN = false;
                            }
                            else
                            {
                                //set global var to true
                                Globals.NFTFilesReadyEPN = true;
                            }
                            
                        }
                        else
                        {
                            //set global var to false
                            Globals.NFTFilesReadyEPN = false;
                        }

                        await DownloadAcceptedAssetsAsync(aqDB, DateTime.UtcNow);
                    }
                }
        }

        /// <summary>
        /// Whether every beacon a download's locators name is skipped for the rest of the current pass
        /// (<see cref="P2PClient.BeaconFailedThisPass"/>). False when any locator does not read as a beacon, so such a download
        /// is asked about, and counted, as before.
        /// </summary>
        internal static bool AllBeaconsSkippedThisPass(string? locators)
        {
            if (string.IsNullOrEmpty(locators))
                return false;
            try
            {
                foreach (var locator in locators.Split(","))
                {
                    var beacon = BeaconAt(locator);
                    if (beacon?.IPAddress == null || !P2PClient.BeaconFailedThisPass(beacon.IPAddress))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// When each stage of the asset timer last reached each queue entry, or first saw it due, as a count that only grows.
        /// A stage takes its due entries least recently reached first, so an entry a pass did not reach, because the stage
        /// used up its time (<see cref="P2PClient.BeaconPassTotal"/>), goes ahead of every entry reached after it and of every
        /// entry that became due after it: no entry is overtaken by newer ones. Node-local, and held only for due entries.
        /// </summary>
        private sealed class Turns
        {
            private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _last = new();
            private static long _clock;
            private static long Now() => Interlocked.Increment(ref _clock);

            /// <summary>The due entries, least recently reached (or first seen) first; ties by id. Forgets entries no longer due.</summary>
            public List<AssetQueue> Order(List<AssetQueue> due)
            {
                var ids = due.Select(x => x.Id).ToHashSet();
                foreach (var id in _last.Keys)
                    if (!ids.Contains(id))
                        _last.TryRemove(id, out _);
                foreach (var aq in due.OrderBy(x => x.Id))
                    _last.TryAdd(aq.Id, Now());
                return due.OrderBy(x => _last.TryGetValue(x.Id, out var t) ? t : 0).ThenBy(x => x.Id).ToList();
            }

            public long Reached(AssetQueue aq)
            {
                var prior = _last.TryGetValue(aq.Id, out var t) ? t : 0;
                _last[aq.Id] = Now();
                return prior;
            }

            /// <summary>Puts the entry back where it was in the turn: it was reached, but its stage ran out before it was heard.</summary>
            public void Restore(AssetQueue aq, long prior) => _last[aq.Id] = prior;
        }

        private static Turns RequestTurn = new(), DownloadTurn = new(), NoticeTurn = new();

        /// <summary>Forgets every stage's turn, as a restart does. Tests use it between queues of their own, whose ids repeat.</summary>
        internal static void ForgetTurns()
        {
            RequestTurn = new();
            DownloadTurn = new();
            NoticeTurn = new();
        }

        private static List<AssetQueue> InTurn(List<AssetQueue> entries, Turns turns) => turns.Order(entries);

        /// <summary>Whether the stage used up its time, leaving the entry for a later pass; otherwise the entry is reached now.</summary>
        private static bool PassOverAt(AssetQueue aq, Turns turns) => PassOverAt(aq, turns, out _);

        /// <summary>
        /// Whether the stage has too little time left to start the entry (<see cref="P2PClient.BeaconStageFloor"/>), leaving
        /// it for a later pass; otherwise the entry is reached now, and <paramref name="prior"/> is where it stood.
        /// </summary>
        private static bool PassOverAt(AssetQueue aq, Turns turns, out long prior)
        {
            prior = 0;
            if (P2PClient.BeaconStageNearlyOver)
                return true;
            prior = turns.Reached(aq);
            return false;
        }

        /// <summary>The beacon a locator names.</summary>
        private static BeaconInfo.BeaconInfoJson? BeaconAt(string locator) =>
            JsonConvert.DeserializeObject<BeaconInfo.BeaconInfoJson>(locator.ToStringFromBase64());

        /// <summary>A download's list of asset names, from its JSON.</summary>
        private static List<string>? AssetNames(string? json) => json != null ? JsonConvert.DeserializeObject<List<string>>(json) : null;

        /// <summary>
        /// Tells the beacon of a finished download each asset still waiting to be noticed (<see cref="AssetQueue.NoticesPendingJson"/>)
        /// was taken, and keeps those it did not take for a later pass. A pass in which it takes none counts; after
        /// <see cref="AssetQueue.MaxDownloadAttempts"/> such passes the notices are dropped.
        /// </summary>
        internal static async Task SendDownloadNotices(AssetQueue aq, LiteDB.ILiteCollection<AssetQueue> aqDB)
        {
            var pending = aq.NoticesPendingJson != null ? AssetNames(aq.NoticesPendingJson) : null;
            pending ??= new List<string>();
            string? beaconAddress = null;
            try { beaconAddress = BeaconAt(aq.Locator)?.IPAddress; }
            catch { }
            var left = new List<string>();
            var sent = 0;
            var cutBefore = P2PClient.BeaconCallsCutThisPass;
            var madeBefore = P2PClient.BeaconCallsMadeThisPass;
            foreach (var asset in pending)
            {
                // Not sent while its beacon failed or used up its notice allowance in this pass: kept, and not counted.
                if (beaconAddress != null && P2PClient.BeaconNoticeSkippedThisPass(beaconAddress))
                {
                    left.Add(asset);
                    continue;
                }
                sent++;
                var taken = false;
                try { taken = await P2PClient.BeaconFileIsDownloaded(aq.SmartContractUID, asset, aq.Locator); }
                catch { }
                if (!taken)
                    left.Add(asset);
            }
            // Notices not sent for want of time left in the stage, with none sent at all: the pass is not counted.
            var noneMade = P2PClient.BeaconCallsCutThisPass != cutBefore && P2PClient.BeaconCallsMadeThisPass == madeBefore;
            if (sent > 0 && left.Count == pending.Count && !noneMade)
                aq.NoticeAttempts += 1;
            aq.NoticesPendingJson = left.Count == 0 || aq.NoticeAttempts >= AssetQueue.MaxDownloadAttempts ? null : JsonConvert.SerializeObject(left);
            aqDB.UpdateSafe(aq);
        }

        /// <summary>Asks whether the beacon has an asset ready. Not a method call only so that tests can stand in for the beacon.</summary>
        internal static Func<string, string, string, Task<bool>> BeaconFileReady = P2PClient.BeaconFileReadyCheck;

        /// <summary>
        /// Downloads the assets of every accepted download that is due. Each pass over a download counts as one attempt and is
        /// saved with the time of the next one, so the wait between attempts grows and holds across restarts. A download
        /// still missing files after <see cref="AssetQueue.MaxDownloadAttempts"/> attempts, or one whose asset this node
        /// refuses (its kind or its length), is parked: it is not attempted again on its own until the owner asks for the
        /// download again. One refused only for want of room is looked at again every <see cref="NoRoomRetry"/>, without counting
        /// an attempt: parked, it stayed parked after the room was freed. Its beacon is asked again only once the node has the
        /// room it lacked (<see cref="AssetQueue.RoomNeeded"/>), so one that waits for long costs no beacon anything.
        /// </summary>
        internal static TimeSpan NoRoomRetry = TimeSpan.FromMinutes(30);

        internal static async Task DownloadAcceptedAssetsAsync(LiteDB.ILiteCollection<AssetQueue> aqDB, DateTime now)
        {
            P2PClient.BeginBeaconPass();
            var aqCompleteList = aqDB.Find(x => x.IsComplete == true && x.IsDownloaded == false &&
                x.AssetTransferType == AssetQueue.TransferType.Download && x.NextAttempt <= now &&
                x.Attempts < AssetQueue.MaxDownloadAttempts).ToList();

            P2PClient.BeginBeaconStage(2);
            foreach (var aq in InTurn(aqCompleteList, DownloadTurn))
            {
                // The pass used up its time: this download and the rest wait for the next pass, uncounted.
                if (PassOverAt(aq, DownloadTurn, out var downloadPrior))
                    continue;
                var cutBefore = P2PClient.BeaconCallsCutThisPass;
                var madeBefore = P2PClient.BeaconCallsMadeThisPass;
                try
                {
                    await NFTAssetFileUtility.CheckForAssets(aq);
                    if (aq.IsDownloaded)
                        continue;

                    if (aq.RoomNeeded is long needed && !BeaconClient.HasRoomFor(aq.SmartContractUID, needed))
                    {
                        aq.NextAttempt = DateTime.UtcNow.Add(NoRoomRetry);
                        aqDB.UpdateSafe(aq);
                        continue;
                    }

                    aq.Attempts += 1;
                    aq.LastAttempt = DateTime.UtcNow;
                    aq.NextAttempt = DateTime.UtcNow.AddSeconds(AssetQueue.GetNextAttemptInterval(aq.Attempts));
                    // Counted before the beacon is asked, so a pass the node does not live through still counts.
                    aqDB.UpdateSafe(aq);
                    var refused = false;
                    var skipped = new HashSet<string>(StringComparer.Ordinal);
                    var noRoom = new Dictionary<string, long>(StringComparer.Ordinal);
                    //attempt to get file again. call out to beacon
                    var assetList = AssetNames(aq.MediaListJson);
                    var missingBefore = (assetList ?? new List<string>()).Count(a => !System.IO.File.Exists(NFTAssetFileUtility.NFTAssetPath(a, aq.SmartContractUID)));
                    foreach (string asset in assetList ?? new List<string>())
                    {
                        var path = NFTAssetFileUtility.NFTAssetPath(asset, aq.SmartContractUID);
                        if (System.IO.File.Exists(path))
                            continue;
                        BeaconInfo.BeaconInfoJson? beacon = null;
                        try
                        {
                            beacon = BeaconAt(aq.Locator);
                            // A beacon that did not answer earlier in this pass, or used up its time in it, is not asked
                            // again until the next one.
                            if (beacon != null && P2PClient.BeaconFailedThisPass(beacon.IPAddress))
                            {
                                skipped.Add(asset);
                                continue;
                            }
                            if (!await BeaconFileReady(aq.SmartContractUID, asset, aq.Locator))
                                continue;
                            if (beacon == null)
                                continue;
                            var clock = System.Diagnostics.Stopwatch.StartNew();
                            P2PClient.NoteBeaconCallMade();
                            BeaconResponse rsp;
                            try { rsp = await BeaconClient.Receive_New(asset, beacon.IPAddress, beacon.Port, aq.SmartContractUID); }
                            finally { P2PClient.ChargeBeacon(beacon.IPAddress, clock.Elapsed); }
                            if (rsp.Status != 1 && !rsp.Refused)
                                P2PClient.NoteBeaconFailed(beacon.IPAddress);
                            if (rsp.Refused)
                            {
                                if (rsp.NoRoom) noRoom[asset] = rsp.RoomNeeded;
                                else refused = true;
                                SCLogUtility.Log($"Asset download of {aq.SmartContractUID} parked: {asset} was refused ({rsp.Description}).", "ClientCallService.DownloadAcceptedAssetsAsync()");
                            }
                        }
                        catch (Exception ex)
                        {
                            if (beacon != null)
                                P2PClient.NoteBeaconFailed(beacon.IPAddress);
                            SCLogUtility.Log($"Asset {asset} of {aq.SmartContractUID} was not downloaded. Error: {ex.Message}", "ClientCallService.DownloadAcceptedAssetsAsync()");
                        }
                    }

                    //Look to see if media exist
                    await NFTAssetFileUtility.CheckForAssets(aq);
                    if (aq.IsDownloaded)
                        continue;

                    // Only when every asset still missing was refused for want of room is the pass not counted: an asset that
                    // failed otherwise (not ready, an error) counts it, as before, so attempts stay limited.
                    var missing = (assetList ?? new List<string>()).Where(a => !System.IO.File.Exists(NFTAssetFileUtility.NFTAssetPath(a, aq.SmartContractUID))).ToList();
                    if (!refused && missing.Count > 0 && missing.Count == missingBefore && P2PClient.BeaconCallsCutThisPass != cutBefore
                        && P2PClient.BeaconCallsMadeThisPass == madeBefore)
                    {
                        // No beacon was asked, for want of time left in the stage: not counted, and the download keeps its
                        // place for the next pass.
                        aq.Attempts = Math.Max(0, aq.Attempts - 1);
                        aq.NextAttempt = DateTime.UtcNow;
                        DownloadTurn.Restore(aq, downloadPrior);
                    }
                    else if (!refused && missing.Count > 0 && missing.All(skipped.Contains) && P2PClient.BeaconCallsMadeThisPass == madeBefore)
                    {
                        // Its beacon was skipped for every asset still missing, and this download made no call of its own:
                        // other entries used the beacon's time (or it failed) earlier in this pass. This pass is not counted,
                        // the download keeps its place, and it is due again in the next one. A download that made calls
                        // itself goes to the back of the turn: counted, or not only when it saved an asset (below). Any other
                        // outcome, a locator that does not read included, counts.
                        aq.Attempts = Math.Max(0, aq.Attempts - 1);
                        aq.NextAttempt = DateTime.UtcNow;
                        DownloadTurn.Restore(aq, downloadPrior);
                    }
                    else if (!refused && missing.Count > 0 && missing.All(noRoom.ContainsKey))
                    {
                        // No room to keep it: taken once room is freed, so tried again later; this pass is not counted.
                        aq.Attempts = Math.Max(0, aq.Attempts - 1);
                        aq.NextAttempt = DateTime.UtcNow.Add(NoRoomRetry);
                        var lacked = missing.Min(a => noRoom[a]);
                        aq.RoomNeeded = aq.RoomNeeded is long before && missing.Count == missingBefore ? Math.Max(lacked, before + AssetQueue.MoreRoomEachTime) : lacked;
                        SCLogUtility.Log($"Asset download of {aq.SmartContractUID} waits for room in the node's asset storage; tried again at {aq.NextAttempt:u}.", "ClientCallService.DownloadAcceptedAssetsAsync()");
                    }
                    else if (refused)
                        aq.Attempts = AssetQueue.MaxDownloadAttempts;
                    else if (missing.Count < missingBefore)
                    {
                        // At least one more of its assets was saved in this pass: not counted, and due again in the next one.
                        // Each such pass saves one asset at least, so no download goes uncounted this way more often than it
                        // names assets.
                        aq.Attempts = Math.Max(0, aq.Attempts - 1);
                        aq.NextAttempt = DateTime.UtcNow;
                    }
                    else if (aq.Attempts >= AssetQueue.MaxDownloadAttempts)
                        SCLogUtility.Log($"Asset download of {aq.SmartContractUID} parked after {aq.Attempts} attempts.", "ClientCallService.DownloadAcceptedAssetsAsync()");
                    aqDB.UpdateSafe(aq);
                }
                catch (Exception ex)
                {
                    SCLogUtility.Log($"Error performing asset download of {aq.SmartContractUID}. Error: {ex.Message}", "ClientCallService.DownloadAcceptedAssetsAsync()");
                }
            }

            // Notices a beacon did not take in an earlier pass (it failed, or used up its notice allowance) are sent again.
            P2PClient.BeginBeaconStage(3);
            foreach (var aq in InTurn(aqDB.Find(x => x.IsDownloaded == true && x.NoticesPendingJson != null).ToList(), NoticeTurn))
            {
                if (PassOverAt(aq, NoticeTurn, out var noticePrior))
                    continue;
                var noticesMadeBefore = P2PClient.BeaconCallsMadeThisPass;
                try
                {
                    await SendDownloadNotices(aq, aqDB);
                    // None was sent (its beacon skipped, or no time left): it keeps its place for the next pass.
                    if (P2PClient.BeaconCallsMadeThisPass == noticesMadeBefore)
                        NoticeTurn.Restore(aq, noticePrior);
                }
                catch (Exception ex)
                {
                    SCLogUtility.Log($"Error telling the beacon of {aq.SmartContractUID} it was downloaded. Error: {ex.Message}", "ClientCallService.DownloadAcceptedAssetsAsync()");
                }
            }
        }
        #endregion

        #region Block State Sync Work
        private void DoBlockStateSyncWork(object? state) => VerifiedXCore.Utilities.SafeTask.Forget(DoBlockStateSyncWorkAsync(state), "ClientCallService.DoBlockStateSyncWork");

        private async Task DoBlockStateSyncWorkAsync(object? state)
        {
            if(!StateSyncLock)
            {
                StateSyncLock = true;
                //await StateTreiSyncService.SyncAccountStateTrei();
                StateSyncLock = false;
            }
            else
            {
                //overlap has occurred.
            }
        }

        #endregion

        #region Fortis Pool Broadcast
        private void DoFortisPoolBroadcastWork(object? state) => VerifiedXCore.Utilities.SafeTask.Forget(DoFortisPoolBroadcastWorkAsync(state), "ClientCallService.DoFortisPoolBroadcastWork");

        private async Task DoFortisPoolBroadcastWorkAsync(object? state)
        {
            try
            {
                if (Globals.StopAllTimers == false)
                {
                    if (Globals.AdjudicateAccount != null)
                    {
                        var fortisPool = Globals.FortisPool.Values.Where(x => x.LastAnswerSendDate != null)
                            .Select(x => new
                            {
                                x.Context.ConnectionId,
                                x.ConnectDate,
                                x.LastAnswerSendDate,
                                x.IpAddress,
                                x.Address,
                                x.UniqueName,
                                x.WalletVersion
                            }).ToList();

                        var fortisPoolStr = JsonConvert.SerializeObject(fortisPool);

                        try
                        {
                            using (var client = Globals.HttpClientFactory.CreateClient(VerifiedXCore.Utilities.NodeHttp.OutsideService))
                            {
                                string endpoint = Globals.IsTestNet ? "https://data-testnet.verifiedx.io/api/masternodes/send/" : "https://data.verifiedx.io/api/masternodes/send/";
                                var httpContent = new StringContent(fortisPoolStr, Encoding.UTF8, "application/json");
                                using (var Response = await client.PostAsync(endpoint, httpContent))
                                {
                                    if (Response.StatusCode == System.Net.HttpStatusCode.OK)
                                    {
                                        //success
                                        Globals.ExplorerValDataLastSend = DateTime.Now;
                                        Globals.ExplorerValDataLastSendSuccess = true;
                                    }
                                    else
                                    {
                                        //ErrorLogUtility.LogError($"Error sending payload to explorer. Response Code: {Response.StatusCode}. Reason: {Response.ReasonPhrase}", "ClientCallService.DoFortisPoolWork()");
                                        Globals.ExplorerValDataLastSendSuccess = false;
                                    }
                                }
                            }
                        }
                        catch(Exception ex)
                        {
                            ErrorLogUtility.LogError($"Failed to send validator list to explorer API. Error: {ex.ToString()}", "ClientCallService.DoFortisPoolWork()");
                            Globals.ExplorerValDataLastSendSuccess = false;
                        }
                        
                    }
                }
                
            }
            catch (Exception ex)
            {
                //no node found
                Console.WriteLine("Error: ClientCallService.DoFortisPoolWork(): " + ex.ToString());
            }
        }

        #endregion

        #region Do work V3
        private static async Task SendDuplicateMessage(string conId, int dupType)
        {
            if(dupType == 0)
            {
                try
                {
                    await HubContext.Clients.Client(conId).SendAsync("GetAdjMessage", "dupIP", "0", new CancellationTokenSource(1000).Token);
                }
                catch { }
            }

            if(dupType == 1)
            {
                try
                {
                    await HubContext.Clients.Client(conId).SendAsync("GetAdjMessage", "dupAddr", "1", new CancellationTokenSource(1000).Token);
                }
                catch { }
            }
        }

        // HAL-060: Legacy consensus randomness methods removed - these were part of an old 
        // linear combination approach that enabled last-revealer attacks. Current consensus 
        // uses VRF-based proofs instead. Methods removed: CombineRandoms, Modulo

        public static async Task HadBadValidator(FortisPool pool, string key, int type)
        {            
            try
            {
                Globals.DuplicatesBroadcastedDict.TryGetValue(key, out var result);

                if (result == null)
                {
                    await SendDuplicateMessage(pool.Context.ConnectionId, type);
                    DuplicateValidators dupVal = new DuplicateValidators
                    {
                        Address = pool.Address,
                        IPAddress = pool.IpAddress,
                        LastNotified = DateTime.UtcNow,
                        LastDetection = DateTime.UtcNow,
                        NotifyCount = 1,
                        Reason = type == 0 ? DuplicateValidators.ReasonFor.DuplicateIP : DuplicateValidators.ReasonFor.DuplicateAddress,
                        StopNotify = false
                    };
                    Globals.DuplicatesBroadcastedDict[key] = dupVal;
                }
                else
                {
                    //If stop notify is false and we haven't sent a message in 30 minutes send another and add to count x/3
                    if (!result.StopNotify && result.LastNotified < DateTime.UtcNow.AddMinutes(-30))
                    {
                        await SendDuplicateMessage(pool.Context.ConnectionId, type);
                        result.LastNotified = DateTime.UtcNow;
                        result.LastDetection = DateTime.UtcNow;
                        result.NotifyCount += 1;
                        result.StopNotify = result.NotifyCount >= 3 ? true : false;

                        Globals.DuplicatesBroadcastedDict[key] = result;
                    }
                    else
                    {
                        //Stop notify is true and we wil no longer alert for 12 hours.
                        if (result.StopNotify)
                        {
                            if (result.LastNotified < DateTime.UtcNow.AddHours(-12))
                            {
                                //if they've gone 2 hours without acting a duplicate we will remove them 12 hours later.
                                if (result.LastDetection < DateTime.UtcNow.AddHours(-2))
                                    Globals.DuplicatesBroadcastedDict.TryRemove(key, out _);
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                pool.Context?.Abort();
            }
            catch { }
        }

        public static async Task FinalizeWork(Block block)
        {
            try
            {
                ConsensusServer.UpdateState(methodCode: 0, status: (int)ConsensusStatus.Processing);
                if (Globals.BlocksDownloadSlim.CurrentCount == 0)
                    return;

                ConsoleWriterService.Output("Task Completed and Block Found: " + block.Height.ToString());
                ConsoleWriterService.Output(DateTime.Now.ToString());

                var Now = TimeUtil.GetMillisecondTime();
                ConsoleWriterService.Output("Sending Blocks Now - Height: " + block.Height.ToString() + " at " + Now);
                var data = JsonConvert.SerializeObject(block);

                Parallel.ForEach(Globals.Nodes.Values.Where(x => x.Address != Globals.AdjudicateAccount.Address), new ParallelOptions { MaxDegreeOfParallelism = Globals.Signers.Count },
                    node =>
                {
                    try
                    {
                        _ = node.InvokeAsync<bool>("ReceiveBlock", new object?[] { block }, () => new CancellationTokenSource(5000).Token,
                            "ReceiveBlock");
                    }
                    catch { }
                });

                if (HubContext?.Clients != null)
                    try
                    {
                        await HubContext.Clients.All.SendAsync("GetAdjMessage", "taskResult", data,    
                            new CancellationTokenSource(10000).Token);
                    }
                    catch { }
                Now = TimeUtil.GetMillisecondTime();
                ConsoleWriterService.Output("Done sending - Height: " + block.Height.ToString() + " at " + Now);

                Globals.LastAdjudicateTime = TimeUtil.GetTime();
                Globals.BroadcastedTrxDict.Clear();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "ClientCallService.FinalizeWork");
            }
        }

        // HAL-063: ClearRoundDicts removed - legacy code for Messages/Hashes dictionaries that are no longer used
        public static void ClearRoundDicts(long height)
        {
            // This method is kept as a stub to avoid breaking existing references
            // Legacy clearing of Messages/Hashes has been removed
        }

        // HAL-060: Legacy submission serialization methods removed - these were used with the old 
        // consensus mechanism. Methods removed: SerializeSubmissions, DeserializeSubmissions

        #endregion

        #region Adjudicator Sign Block 

        private async Task<string> AdjudicatorSignBlock(string message, string address)
        {            
            var account = AccountData.GetSingleAccount(address);

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var sig = SignatureService.CreateSignature(message, privateKey, account.PublicKey);

            return sig;
        }

        #endregion

        #region Process Fortis Pool
        public async Task ProcessFortisPoolV2(IList<TaskNumberAnswerV2> taskAnswerList)
        {
            try
            {
                if (taskAnswerList != null)
                {
                    foreach (TaskNumberAnswerV2 taskAnswer in taskAnswerList)
                    {
                        if (Globals.FortisPool.TryGetFromKey2(taskAnswer.Address, out var validator))
                            validator.Value.LastAnswerSendDate = DateTime.UtcNow;
                    }
                }

                var nodeWithAnswer = Globals.FortisPool.Values.Where(x => x.LastAnswerSendDate != null).ToList();
                var deadNodes = nodeWithAnswer.Where(x => x.LastAnswerSendDate.Value.AddMinutes(15) <= DateTime.UtcNow).ToList();
                foreach (var deadNode in deadNodes)
                {
                    Globals.FortisPool.TryRemoveFromKey1(deadNode.IpAddress, out _);
                    deadNode.Context?.Abort();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: ClientCallService.ProcessFortisPool: " + ex.ToString());
            }
        }

        #endregion

        #region Stop and Dispose

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public void Dispose()
        {            
            _fortisPoolTimer.Dispose();
            _blockStateSyncTimer.Dispose();
            _checkpointTimer.Dispose();
        }

        #endregion
    }
}
