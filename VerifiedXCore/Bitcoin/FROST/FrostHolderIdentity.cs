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

        /// <summary>Addresses worked out from the index <paramref name="Keys"/>, when (Stopwatch) that was begun and at what time.</summary>
        private sealed record Known(LiteDatabase Store, BtcVaultKeys.KeyHolderIndex Keys, HashSet<string> Holders, long Began, DateTime At);
        private static Known? _recorded, _live;
        private static readonly object _recordedGate = new(), _liveGate = new();
        private static readonly TimeSpan RecordedFor = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan LiveFor = TimeSpan.FromSeconds(60);

        /// <summary>
        /// What is known in <paramref name="known"/>, for as long as no key changes and at most <paramref name="for"/>, or worked out now. Whoever
        /// asks while it is worked out waits for it, and all who wait take the next one that is begun after they asked: anybody can have
        /// these asked for, so a second question never starts a second reading beside the first.
        /// </summary>
        private static HashSet<string> Shared(ref Known? known, object gate, TimeSpan @for, Func<BtcVaultKeys.KeyHolderIndex, LiteDatabase, HashSet<string>> of)
        {
            if (BtcAttestStore.Db is not { } db) return new HashSet<string>(StringComparer.Ordinal);
            var asked = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (gate)
            {
                if (known != null && ReferenceEquals(known.Store, db) && known.Began > asked) return known.Holders;
                var (began, at) = (System.Diagnostics.Stopwatch.GetTimestamp(), DateTime.UtcNow);
                var keys = BtcVaultKeys.KeyHolderIndex.Of(db);
                if (known != null && ReferenceEquals(known.Keys, keys) && at - known.At < @for) return known.Holders;
                var holders = of(keys, db);
                known = new Known(db, keys, holders, began, at);
                return holders;
            }
        }

        /// <summary>
        /// The holders of every recorded vault key, current or retired, from the index of the keys (BtcVaultKeys.KeyHolderIndex):
        /// worked out again once a key has changed, or every ten minutes (a first key can take its holders from its contract).
        /// </summary>
        public static HashSet<string> RecordedHolders() => Recorded(RecordedFor);

        private static HashSet<string> Recorded(TimeSpan @for) => Shared(ref _recorded, _recordedGate, @for, (keys, _) => keys.Everyone());

        /// <summary>
        /// The holders of every recorded vault key (current or retired) that still holds coins; worked out at most once a
        /// minute and once a key has changed, or now when <paramref name="fresh"/>: coins that arrive do not renew the held answer.
        /// Which keys have coins comes from the amounts kept per key: no coin is read, and no key's row.
        /// </summary>
        public static HashSet<string> LiveHolders(bool fresh = false) => Shared(ref _live, _liveGate, fresh ? TimeSpan.Zero : LiveFor, (keys, db) =>
        {
            var everyone = keys.Everyone();
            return BtcAttestStore.HoldersWithCoins(everyone, keys.KeysOf(everyone), db);
        });

        /// <summary>
        /// Whether <paramref name="address"/> holds a share of a recorded vault key that still holds coins: what peers keep
        /// and return backups for, beyond the active validators. Asked for whatever address a peer names, before it has proven anything:
        /// one that holds no share of any key is told so from memory.
        /// </summary>
        public static bool HoldsLiveKey(string? address) => !string.IsNullOrEmpty(address) && Recorded(LiveFor).Contains(address) && LiveHolders().Contains(address);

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
