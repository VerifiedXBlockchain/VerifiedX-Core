using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// This node as the holder of key shares, which is not the same as this node as a validator. A key holder must still
    /// sign while its key holds coins (the sweep of a replaced key, withdrawals pinned under it) and vouch for what it
    /// signed, even after it has stopped validating; its validator address is emptied when it exits, so everything that
    /// found its share by that address found nothing, and once enough holders of a key had exited its coins could not be
    /// moved. Here this node is the holder of a recorded vault key that one of its own addresses is: the address it last
    /// validated as (kept on disk), otherwise the one address its shares are filed under, otherwise the one address of its
    /// wallet that holds a share. Neither its shares (a node can get them back from its peers) nor the key's coins decide it.
    /// </summary>
    public static class FrostHolderIdentity
    {
        private const string Collection = "rsrv_frost_holder_identity";
        private sealed class Stopped { [BsonId] public int Id { get; set; } = 1; public string Address { get; set; } = ""; }

        private static string? _lastValidatorAddress;

        private static ILiteCollection<Stopped>? Rows() => DbContext.DB_vBTC?.GetCollection<Stopped>(Collection);

        /// <summary>Remembers, on disk, the address this node validated as when it stops validating: its shares are held under it.</summary>
        public static void RememberStopped(string? validatorAddress)
        {
            if (string.IsNullOrEmpty(validatorAddress)) return;
            _lastValidatorAddress = validatorAddress;
            try { Rows()?.Upsert(new Stopped { Address = validatorAddress }); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Could not keep the stopped validator address: {ex.Message}", "FrostHolderIdentity.RememberStopped"); }
        }

        private static string LastValidatorAddress()
        {
            if (_lastValidatorAddress != null) return _lastValidatorAddress;
            try { return _lastValidatorAddress = Rows()?.FindById(1)?.Address ?? ""; }
            catch { return ""; }
        }

        /// <summary>
        /// The address this node holds the share of a key under: its validator address when it holds the share there,
        /// otherwise the one address it is filed under, among <paramref name="signers"/> when a leader named them. Null when
        /// this node holds no share of the key.
        /// </summary>
        public static string? For(string? smartContractUID, string? groupKey, IReadOnlyCollection<string>? signers = null)
        {
            var filedUnder = FrostValidatorKeyStore.FilingsOf(smartContractUID, groupKey)
                .Where(k => (!string.IsNullOrEmpty(smartContractUID) && k.SmartContractUID == smartContractUID)
                    || (!string.IsNullOrEmpty(groupKey) && FrostDkgGuard.KeyPackageMatchesContract(k.GroupPublicKey, groupKey)))
                .Select(k => k.ValidatorAddress)
                .Where(a => signers == null || signers.Count == 0 || signers.Contains(a, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal).ToList();
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress) && (filedUnder.Count == 0 || filedUnder.Contains(Globals.ValidatorAddress, StringComparer.Ordinal)))
                return Globals.ValidatorAddress;
            if (filedUnder.Count == 1) return filedUnder[0];
            var last = LastValidatorAddress();
            return filedUnder.Contains(last, StringComparer.Ordinal) ? last : null;
        }

        /// <summary>
        /// This node as a key holder: its validator address; otherwise, of its own addresses that hold a share of a recorded
        /// vault key, the one it last validated as, or the one its shares are filed under, or the one in its wallet. Empty
        /// when it has none, or more than one and nothing tells them apart.
        /// </summary>
        public static string Current
        {
            get
            {
                if (!string.IsNullOrEmpty(Globals.ValidatorAddress)) return Globals.ValidatorAddress;
                var last = LastValidatorAddress();
                var filed = FiledAddresses();
                var wallet = WalletAddresses();
                // A node with no address of its own (no wallet, no shares) is answered without reading the keys.
                if (string.IsNullOrEmpty(last) && filed.Count == 0 && wallet.Count == 0) return "";
                var holders = RecordedHolders();
                if (!string.IsNullOrEmpty(last) && holders.Contains(last)) return last;
                foreach (var candidates in new[] { filed, wallet })
                {
                    var holding = candidates.Where(holders.Contains).Distinct(StringComparer.Ordinal).ToList();
                    if (holding.Count == 1) return holding[0];
                    if (holding.Count > 1) return "";
                }
                return "";
            }
        }

        private static (List<string> Addresses, object? Store, int Records, DateTime At)? _filed;

        /// <summary>
        /// The addresses this node's shares are filed under: worked out again when a share is added, or every ten minutes.
        /// Read on every use of <see cref="Current"/> by a key holder that has stopped validating (and by the checks of
        /// whether it holds a share to sign with), a read of every share filed each time grew with every ceremony any
        /// funded leader ran that named this node.
        /// </summary>
        internal static List<string> FiledAddresses()
        {
            var store = DbContext.DB_vBTC;
            var records = FrostValidatorKeyStore.RecordCount();
            var cached = _filed;
            if (cached != null && ReferenceEquals(cached.Value.Store, store) && cached.Value.Records == records && DateTime.UtcNow - cached.Value.At < RecordedFor)
                return cached.Value.Addresses;
            var addresses = FrostValidatorKeyStore.Filings().Select(k => k.ValidatorAddress).Distinct(StringComparer.Ordinal).ToList();
            _filed = (addresses, store, records, DateTime.UtcNow);
            return addresses;
        }

        /// <summary>The addresses of this node's own wallet. Replaceable for tests.</summary>
        internal static Func<List<string>> WalletAddresses = () =>
        {
            try { return AccountData.GetAccounts().FindAll().Select(a => a.Address).Where(a => !string.IsNullOrEmpty(a)).ToList(); }
            catch { return new List<string>(); }
        };

        private sealed record Recorded(long Store, long Version, long Commit, bool AwaitingCommit, int Keys, HashSet<string> Holders, DateTime At);
        private static volatile Recorded? _recorded;
        private static readonly TimeSpan RecordedFor = TimeSpan.FromMinutes(10);

        /// <summary>The holders of every recorded vault key, current or retired. Refresh on a write or every ten minutes.</summary>
        public static HashSet<string> RecordedHolders()
        {
            // Even Count reads every index definition, including the vault generation index. Read the
            // stamps first so a write or commit during this lookup makes the next one check again.
            var db = BtcAttestStore.Db;
            var store = db == null ? 0 : BtcAttestStore.StoreKey(db);
            var version = BtcAttestStore.ScriptsVersion;
            var commit = BtcAttestStore.Commits;
            var cached = _recorded;
            if (cached != null && (cached.Store != store || cached.Version != version || DateTime.UtcNow - cached.At >= RecordedFor))
                cached = null;
            if (cached?.Commit == commit) return cached.Holders;

            var scripts = db?.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            var keys = scripts?.Count() ?? 0;
            // A new write stamp can be visible before its rows. Read them once after the next commit
            // even for a replacement at the same count. Later unrelated commits only need the count.
            if (cached != null && !cached.AwaitingCommit && cached.Keys == keys)
            {
                _recorded = cached with { Commit = commit };
                return cached.Holders;
            }
            var holders = new HashSet<string>(StringComparer.Ordinal);
            if (scripts != null)
                foreach (var key in scripts.FindAll())
                    holders.UnionWith(BtcVaultKeys.HoldersToKeep(BtcVaultKeys.Holders(key)));
            _recorded = new Recorded(store, version, commit, cached == null, keys, holders, DateTime.UtcNow);
            return holders;
        }

        private static (HashSet<string> Holders, DateTime At)? _live;
        private static readonly TimeSpan LiveFor = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The holders of every recorded vault key (current or retired) that still holds coins; worked out at most once a
        /// minute, or now when <paramref name="fresh"/>: coins that arrive do not renew the held answer.
        /// </summary>
        public static HashSet<string> LiveHolders(bool fresh = false)
        {
            var cached = _live;
            if (!fresh && cached != null && DateTime.UtcNow - cached.Value.At < LiveFor) return cached.Value.Holders;
            var holders = new HashSet<string>(StringComparer.Ordinal);
            if (BtcAttestStore.Db != null)
                foreach (var key in BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll())
                    if (BtcVaultKeys.HeldUnder(key) > 0)
                        holders.UnionWith(BtcVaultKeys.HoldersToKeep(BtcVaultKeys.Holders(key)));
            _live = (holders, DateTime.UtcNow);
            return holders;
        }

        /// <summary>
        /// Whether <paramref name="address"/> holds a share of a recorded vault key that still holds coins: what peers keep
        /// and return backups for, beyond the active validators.
        /// </summary>
        public static bool HoldsLiveKey(string? address) => !string.IsNullOrEmpty(address) && LiveHolders().Contains(address);

        /// <summary>
        /// Whether this node holds a share it can be asked to sign with as a key holder: one filed under the address it is
        /// a holder as, of a recorded vault key, current or retired, whether or not the key holds coins now. Bitcoin can be
        /// paid to a key's address at any time, even after its sweep, and only its holders can move it. With an encrypted
        /// wallet the share is sealed under the wallet password and opens only while the password is in memory, so a node
        /// that no longer validates keeps the password for as long as this holds, as a validator keeps it.
        /// </summary>
        public static bool HoldsAShareToSignWith()
        {
            var me = Current;
            return !string.IsNullOrEmpty(me) && RecordedHolders().Contains(me) && FiledAddresses().Contains(me, StringComparer.Ordinal);
        }

        /// <summary>Tests only: forgets what is in memory (as a restart does); with <paramref name="onDisk"/>, the stopped address too.</summary>
        internal static void ForgetForTests(bool onDisk = false)
        {
            _lastValidatorAddress = null; _live = null; _recorded = null; _filed = null;
            if (onDisk) try { Rows()?.DeleteAll(); } catch { }
        }
    }
}
