using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// This node as the holder of key shares, which is not the same as this node as a validator. A key holder must still
    /// sign while its key holds coins (the sweep of a replaced key, withdrawals pinned under it) even after it has stopped
    /// validating; its validator address is emptied when it exits, so everything that found its share by that address,
    /// found nothing, and once enough holders of a key had exited its coins could not be moved. Here a share is found by
    /// the address it is filed under in this node's key store, and a holder of a recorded key that still holds coins counts
    /// for what the key needs of it (serving, leading, being reached, backups and recovery) whether or not it validates.
    /// </summary>
    public static class FrostHolderIdentity
    {
        private static string _lastValidatorAddress = "";

        /// <summary>Remembers the address this node validated as when it stops validating: its shares are still filed under it.</summary>
        public static void RememberStopped(string? validatorAddress)
        {
            if (!string.IsNullOrEmpty(validatorAddress)) _lastValidatorAddress = validatorAddress;
        }

        /// <summary>
        /// The address this node holds the share of a key under: its validator address when it holds the share there,
        /// otherwise the one address it is filed under, among <paramref name="signers"/> when a leader named them. Null when
        /// this node holds no share of the key.
        /// </summary>
        public static string? For(string? smartContractUID, string? groupKey, IReadOnlyCollection<string>? signers = null)
        {
            var filedUnder = FrostValidatorKeyStore.Filings()
                .Where(k => (!string.IsNullOrEmpty(smartContractUID) && k.SmartContractUID == smartContractUID)
                    || (!string.IsNullOrEmpty(groupKey) && FrostDkgGuard.KeyPackageMatchesContract(k.GroupPublicKey, groupKey)))
                .Select(k => k.ValidatorAddress)
                .Where(a => signers == null || signers.Count == 0 || signers.Contains(a, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal).ToList();
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress) && (filedUnder.Count == 0 || filedUnder.Contains(Globals.ValidatorAddress, StringComparer.Ordinal)))
                return Globals.ValidatorAddress;
            if (filedUnder.Count == 1) return filedUnder[0];
            return filedUnder.Contains(_lastValidatorAddress, StringComparer.Ordinal) ? _lastValidatorAddress : null;
        }

        /// <summary>
        /// This node as a key holder: its validator address; otherwise the one it validated as last, or the one address its
        /// shares are filed under, when that address holds a share of a recorded key that still holds coins. Empty otherwise.
        /// </summary>
        public static string Current
        {
            get
            {
                if (!string.IsNullOrEmpty(Globals.ValidatorAddress)) return Globals.ValidatorAddress;
                // A node that holds no share (every wallet node) is answered from its key store alone.
                var filedUnder = FrostValidatorKeyStore.Filings().Select(k => k.ValidatorAddress).Distinct(StringComparer.Ordinal).ToList();
                if (filedUnder.Count == 0) return "";
                var live = LiveHolders();
                if (!string.IsNullOrEmpty(_lastValidatorAddress) && filedUnder.Contains(_lastValidatorAddress, StringComparer.Ordinal) && live.Contains(_lastValidatorAddress))
                    return _lastValidatorAddress;
                var filed = filedUnder.Where(live.Contains).ToList();
                return filed.Count == 1 ? filed[0] : "";
            }
        }

        private static (HashSet<string> Holders, DateTime At)? _live;
        private static readonly TimeSpan LiveFor = TimeSpan.FromSeconds(60);

        /// <summary>The holders of every recorded vault key (current or retired) that still holds coins; worked out at most once a minute.</summary>
        public static HashSet<string> LiveHolders()
        {
            var cached = _live;
            if (cached != null && DateTime.UtcNow - cached.Value.At < LiveFor) return cached.Value.Holders;
            var holders = new HashSet<string>(StringComparer.Ordinal);
            if (BtcAttestStore.Db != null)
                foreach (var key in BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll())
                    if (BtcVaultKeys.HeldUnder(key) > 0)
                        holders.UnionWith(BtcVaultKeys.Holders(key));
            _live = (holders, DateTime.UtcNow);
            return holders;
        }

        /// <summary>Whether <paramref name="address"/> holds a share of a recorded vault key that still holds coins.</summary>
        public static bool HoldsLiveKey(string? address) => !string.IsNullOrEmpty(address) && LiveHolders().Contains(address);

        /// <summary>Tests only.</summary>
        internal static void ForgetForTests() { _lastValidatorAddress = ""; _live = null; }
    }
}
