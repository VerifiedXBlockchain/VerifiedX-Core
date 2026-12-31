using VerifiedXCore.Extensions;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Models
{
    public class BeaconData
    {
        public int Id { get; set; }
        public string SmartContractUID { get; set; }
        public string CurrentAssetOwnerAddress { get; set; }
        public string Reference { get; set; }
        public string AssetName { get; set; }
        public string IPAdress { get; set; }
        public string DownloadIPAddress { get; set; }
        public long AssetReceiveDate { get; set; }
        public long AssetExpireDate { get; set; }
        public string NextAssetOwnerAddress { get; set; }
        public string NextOwnerReference { get; set; }
        /// <summary>Not kept (null): nothing here reads it, and who asks for a file has it from the chain.</summary>
        public string MD5List { get; set; }
        public bool IsReady { get; set; }
        public bool IsDownloaded { get; set; }
        public bool DeleteAfterDownload { get; set; }

        public class BeaconSendData
        {
            public string CurrentOwnerAddress { get; set; }
            public string SmartContractUID { get; set; }
            public List<string> Assets { get; set; }
            public string Signature { get; set; }
            public string NextAssetOwnerAddress { get; set; }
            public string Reference { get; set; }
            public string MD5List { get; set; }
        }

        public class BeaconDownloadData
        {
            public string SmartContractUID { get; set; }
            [JsonIgnore]
            public List<string> Assets { get; set; }
            public string Signature { get; set; }
            public string Reference { get; set; }
        }

        /// <summary>
        /// The most files one call may name. A contract has fewer: each is in its mint with its checksum (MD5Utility.MD5ListCreator, 37 characters
        /// and more), and a transaction holds 30 KB.
        /// </summary>
        internal const int MostNamesInACall = 1_000;
        /// <summary>The most rows a contract may have open here, from all addresses. A call reads its contract's rows once.</summary>
        internal const int MostRowsOfAContract = 4_000;
        /// <summary>The longest text of a caller that a row keeps: a file's name, an address, a contract's id, a client's reference.</summary>
        internal const int LongestText = 256;
        /// <summary>The longest list of checksums: a contract's fits in a transaction.</summary>
        internal const int LongestChecksums = 64 * 1024;

        /// <summary>Whether a call names few enough files, with texts short enough to be kept. Asked before anything is read for it.</summary>
        internal static bool IsWithinLimits(List<string>? files, string? checksums, params string?[] texts) =>
            files != null && files.Count <= MostNamesInACall && (checksums?.Length ?? 0) <= LongestChecksums
            && texts.Concat(files).All(text => (text?.Length ?? 0) <= LongestText);

        private static LiteDB.LiteDatabase? _indexed;
        /// <summary>For tests: the store is taken as opened anew.</summary>
        internal static void OpenedAnew() => _indexed = null;

        public static LiteDB.ILiteCollection<BeaconData>? GetBeacon()
        {
            try
            {
                var store = DbContext.DB_Beacon;
                var beacon = store.GetCollection<BeaconData>(DbContext.RSRV_BEACON_DATA);
                if (!ReferenceEquals(_indexed, store))
                {
                    _indexed = store;
                    // Where an older row has a text too long for an index there is none (logged): the rows are read one by one, as before.
                    beacon.EnsureIndexSafe(x => x.SmartContractUID);
                    beacon.EnsureIndexSafe(x => x.Reference);
                    beacon.EnsureIndexSafe(x => x.NextOwnerReference);
                    beacon.EnsureIndexSafe("Folder", Folder);
                    // Rows written before they were kept without their contract's checksums: each call reads its contract's rows whole.
                    beacon.UpdateManySafe(x => new BeaconData { MD5List = null! }, x => x.MD5List != null);
                }
                return beacon;
            }
            catch (Exception ex)
            {                
                ErrorLogUtility.LogError(ex.ToString(), "BeaconData.GetBeacon()");
                return null;
            }

        }

        /// <summary>The rows of one contract, found by index, the first announced first.</summary>
        internal static List<BeaconData> OfContract(LiteDB.ILiteCollection<BeaconData> beacon, string smartContractUID) =>
            beacon.Find(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id).ToList();

        /// <summary>The folder a contract's files are in: its id without ':' (<see cref="Beacon.BeaconPaths.TryResolve"/>).</summary>
        private const string Folder = "REPLACE($.SmartContractUID, ':', '')";

        /// <summary>What the rows of a folder's contracts call their files, and the folder as each spells it, found by index. (The index tells no upper case from lower.)</summary>
        internal static List<(string Folder, string AssetName)> InFolder(LiteDB.ILiteCollection<BeaconData> beacon, string folder) =>
            beacon.Query().Where(DbQuery.EQ(Folder, folder)).Select("{ Folder: " + Folder + ", AssetName: $.AssetName }").ToEnumerable()
                .Select(x => (x["Folder"].AsString, x["AssetName"].AsString)).Where(x => x.Item2 != null).ToList()!;

        private static readonly object[] _announcing = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
        /// <summary>
        /// Held from the read of a contract's rows until those a call adds are written, so that calls at the same moment cannot
        /// go over <see cref="MostRowsOfAContract"/> together. Asked for with the id the contract itself is stored under.
        /// </summary>
        internal static object Announcing(string smartContractUID) => _announcing[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(smartContractUID) % _announcing.Length];

        /// <summary>What an address has announced of one contract, the first announced first.</summary>
        internal static List<BeaconData> AnnouncedFrom(string ipAddress, string smartContractUID) => GetBeacon() is not { } beacon ? new()
            : OfContract(beacon, smartContractUID).Where(x => x.IPAdress == ipAddress && x.SmartContractUID == smartContractUID).ToList(); // the index tells no upper case from lower

        public static List<BeaconData>? GetBeaconData()
        {
            try
            {
                var beacon = GetBeacon();

                var beaconInfo = beacon.FindAll().ToList();
                if (beaconInfo.Count() == 0)
                {
                    return null;
                }
                return beaconInfo;
            }
            catch (Exception ex)
            {                
                ErrorLogUtility.LogError(ex.ToString(), "BeaconData.GetBeaconData()");
                return null;
            }

        }

        public static void DeleteAssets(string txHash)
        {
            var beacon = GetBeacon();
            if (beacon == null)
            {
                ErrorLogUtility.LogError("GetBeacon() returned a null value.", "BeaconData.SaveBeaconInfo()");
            }
            else
            {
                //beacon.DeleteManySafe(x => x.TxHash == txHash);
            }
        }

        public static async Task<bool> DeleteBeaconData(int id)
        {
            var beacon = GetBeacon();
            if (beacon == null)
            {
                ErrorLogUtility.LogError("GetBeacon() returned a null value.", "BeaconData.SaveBeaconInfo()");
            }
            else
            {
                beacon.DeleteSafe(id);
                return true;
            }

            return false;
        }

        public static async Task<bool> DeleteAllBeaconData()
        {
            var beacon = GetBeacon();
            if (beacon == null)
            {
                ErrorLogUtility.LogError("GetBeacon() returned a null value.", "BeaconData.SaveBeaconInfo()");
            }
            else
            {
                beacon.DeleteAllSafe();
                return true;
            }

            return false;
        }

    }
}
