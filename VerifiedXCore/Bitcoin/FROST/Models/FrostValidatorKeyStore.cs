using LiteDB;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using KeystoreCrypto = VerifiedXCore.Services.KeystoreCrypto;

namespace VerifiedXCore.Bitcoin.FROST.Models
{
    /// <summary>
    /// FIND-024 Fix: Persistent storage for FROST validator key packages.
    /// After DKG completes, each validator stores their key package (needed for signing)
    /// and the group pubkey package (needed for signature aggregation).
    /// Stored in the vBTC database so it survives validator restarts.
    /// </summary>
    public class FrostValidatorKeyStore
    {
        public long Id { get; set; }
        
        /// <summary>Smart contract UID this key belongs to</summary>
        public string SmartContractUID { get; set; } = string.Empty;
        
        /// <summary>This validator's VFX address</summary>
        public string ValidatorAddress { get; set; } = string.Empty;
        
        /// <summary>This validator's FROST key package (secret - used for signing)</summary>
        public string KeyPackage { get; set; } = string.Empty;
        
        /// <summary>The group pubkey package (used for signature aggregation/verification)</summary>
        public string PubkeyPackage { get; set; } = string.Empty;
        
        /// <summary>The aggregated group public key (32-byte x-only hex)</summary>
        public string GroupPublicKey { get; set; } = string.Empty;
        
        /// <summary>
        /// The sorted participant addresses used during DKG, serialized as JSON array.
        /// This preserves the exact ordering that produced the FROST Identifiers baked into
        /// the key packages, so signing ceremonies can reconstruct the same mapping.
        /// </summary>
        public string ParticipantOrderJson { get; set; } = string.Empty;
        
        /// <summary>Timestamp when this key was created</summary>
        public long CreatedTimestamp { get; set; }

        /// <summary>
        /// When this share was restored from peers' backups on a node that did not hold it (unix seconds); 0 for a share
        /// this node made or kept. A node's records of what it signed are not in those backups: from that moment it
        /// knows nothing of what it signed before.
        /// </summary>
        public long RestoredFromPeersAt { get; set; }

        /// <summary>
        /// When a sweep first found nothing on chain that names this record or carries its key (unix seconds); 0 while
        /// something does, and for a record just saved. See <see cref="DeleteAbandonedCeremonyShares"/>.
        /// </summary>
        public long UnclaimedSince { get; set; }

        #region Database Methods

        /// <summary>The database whose key records were last given their indexes (<see cref="GetDb"/>).</summary>
        private static object? _indexed;

        /// <summary>
        /// The key records, indexed by the contract (or ceremony) id they are filed under and by group key: every lookup
        /// names one of the two, and without an index each one read every record held. The indexes are made once for a
        /// database (on an existing store, the first call reads it through once). If they cannot be made the store works
        /// as before, unindexed.
        /// </summary>
        private static ILiteCollection<FrostValidatorKeyStore> GetDb()
        {
            var database = DbContext.DB_vBTC;
            var db = database.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            if (!ReferenceEquals(Volatile.Read(ref _indexed), database))
            {
                try
                {
                    db.EnsureIndex(x => x.SmartContractUID);
                    db.EnsureIndex(x => x.GroupPublicKey);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Indexing the FROST key records failed; lookups read the whole store until it succeeds: {ex.Message}", "FrostValidatorKeyStore.GetDb");
                }
                Volatile.Write(ref _indexed, database);
            }
            return db;
        }

        /// <summary>
        /// The records filed under an id, oldest first: the order a lookup took its first match in before the index
        /// (through a non-unique index the first match is in no fixed order).
        /// </summary>
        internal static ILiteQueryable<FrostValidatorKeyStore> FiledUnder(string smartContractUID) =>
            GetDb().Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id);

        /// <summary>The records of a group key, oldest first.</summary>
        internal static ILiteQueryable<FrostValidatorKeyStore> OfGroupKey(string groupPublicKey) =>
            GetDb().Query().Where(x => x.GroupPublicKey == groupPublicKey).OrderBy(x => x.Id);

        #region At rest: the share follows the wallet's encryption

        // With an encrypted wallet, KeyPackage is written sealed under the wallet password (KeystoreCrypto, as Bitcoin keys
        // are in BitcoinKeystore) and opened when it is read, while that password is in memory. A share is never dropped
        // for want of the password (a finished ceremony's share cannot be made again): one written while the wallet is
        // locked is kept as it is and sealed at the next unlock. A share from before the wallet was encrypted is sealed the
        // same way. An unencrypted wallet keeps its VFX key in the clear on the same disk, and
        // its shares are stored as before.

        /// <summary>The in-memory password, only when the wallet is encrypted and it IS the wallet password (never seal under a typo).</summary>
        private static string? WalletPassword()
        {
            if (!Globals.IsWalletEncrypted || Globals.EncryptPassword == null || Globals.EncryptPassword.Length == 0) return null;
            var password = Globals.EncryptPassword.ToUnsecureString();
            return VerifiedXCore.Services.WalletEncryptionService.IsWalletPassword(password) ? password : null;
        }

        private FrostValidatorKeyStore Copy() => (FrostValidatorKeyStore)MemberwiseClone();

        /// <summary>The record as it is written: a copy with the share sealed when the wallet is encrypted and unlocked.</summary>
        private static FrostValidatorKeyStore ForDisk(FrostValidatorKeyStore record)
        {
            if (string.IsNullOrEmpty(record.KeyPackage) || KeystoreCrypto.IsSealed(record.KeyPackage)) return record;
            var password = WalletPassword();
            if (password == null) return record;
            var row = record.Copy();
            row.KeyPackage = KeystoreCrypto.Seal(record.KeyPackage, password);
            return row;
        }

        /// <summary>
        /// A record as read, with its share opened. While the wallet is locked the share stays sealed: the record is still
        /// there (nothing takes it for a missing share and makes or restores another), and nothing can sign with it.
        /// </summary>
        private static FrostValidatorKeyStore? Opened(FrostValidatorKeyStore? record)
        {
            if (record == null || !KeystoreCrypto.IsSealed(record.KeyPackage)) return record;
            var password = WalletPassword();
            if (password == null) return record;
            if (KeystoreCrypto.TryOpen(record.KeyPackage, password, out var share))
                record.KeyPackage = share;
            else
                ErrorLogUtility.LogError($"[FROST KeyStore] The key share for contract {record.SmartContractUID} does not open under the wallet password.",
                    "FrostValidatorKeyStore.Opened");
            return record;
        }

        /// <summary>
        /// Seals every share still stored in the clear when the wallet is encrypted and its password is in memory. Called
        /// where the Bitcoin keys are sealed (at startup, at unlock and when the wallet is encrypted) and where the console
        /// takes the wallet password (the startup prompts and the unlock command). Returns how many it sealed.
        /// </summary>
        public static int SealPlaintextSharesIfUnlocked()
        {
            if (WalletPassword() == null) return 0;
            var sealedCount = 0;
            try
            {
                lock (SaveGate)
                {
                    var db = GetDb();
                    foreach (var record in db.FindAll().Where(r => !string.IsNullOrEmpty(r.KeyPackage) && !KeystoreCrypto.IsSealed(r.KeyPackage)).ToList())
                    {
                        var row = ForDisk(record);
                        if (KeystoreCrypto.IsSealed(row.KeyPackage) && db.UpdateSafe(row)) sealedCount++;
                    }
                }
                if (sealedCount > 0)
                    LogUtility.Log($"[FROST KeyStore] Sealed {sealedCount} key share(s) under the wallet password.", "FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Sealing FROST key shares failed: {ex.Message}", "FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked");
            }
            return sealedCount;
        }

        #endregion

        /// <summary>
        /// Save or update a validator's key package for a specific contract.
        /// SECURITY: an existing record with a DIFFERENT group public key is never overwritten —
        /// that would discard the real vault key and lock the collateral forever. Only an
        /// idempotent re-save of the SAME group key (metadata refresh, backup restore) updates.
        /// Returns false when the save was refused.
        /// </summary>
        /// <summary>
        /// Taken around the look-up and the write: two ceremonies finishing at once for one contract could otherwise both
        /// find no package and both insert, and both be backed up under the one nonce the backup derives from the contract
        /// (fourth review, round 11).
        /// </summary>
        private static readonly object SaveGate = new();

        public static bool SaveKeyPackage(FrostValidatorKeyStore keyStore)
        {
            lock (SaveGate) return SaveKeyPackageUnderGate(keyStore);
        }

        private static bool SaveKeyPackageUnderGate(FrostValidatorKeyStore keyStore)
        {
            try
            {
                var db = GetDb();
                var existing = Opened(FiledUnder(keyStore.SmartContractUID).Where(x => x.ValidatorAddress == keyStore.ValidatorAddress).FirstOrDefault());

                if (existing == null)
                {
                    var row = ForDisk(keyStore);
                    db.InsertSafe(row);
                    keyStore.Id = row.Id;
                }
                else
                {
                    if (!CanReplace(existing, keyStore, out var refuseReason))
                    {
                        ErrorLogUtility.LogError($"[FROST KeyStore] REFUSED to overwrite key package for contract {keyStore.SmartContractUID}, validator {keyStore.ValidatorAddress}: {refuseReason}",
                            "FrostValidatorKeyStore.SaveKeyPackage");
                        return false;
                    }
                    keyStore.Id = existing.Id;
                    db.UpdateSafe(ForDisk(keyStore));
                }

                LogUtility.Log($"[FROST KeyStore] Saved key package for contract {keyStore.SmartContractUID}, validator {keyStore.ValidatorAddress}", 
                    "FrostValidatorKeyStore.SaveKeyPackage");

                // After successful save, broadcast encrypted backup to peers
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var validators = VBTCValidatorRegistry.GetActiveValidators();
                        if (validators != null && validators.Count > 0)
                        {
                            await FrostKeyBackupService.BroadcastBackupToValidators(
                                keyStore.ValidatorAddress,
                                keyStore.SmartContractUID,
                                keyStore,
                                validators);
                        }
                    }
                    catch (Exception backupEx)
                    {
                        ErrorLogUtility.LogError($"Backup broadcast failed: {backupEx.Message}",
                            "FrostValidatorKeyStore.SaveKeyPackage");
                    }
                });

                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to save FROST key package: {ex.Message}", "FrostValidatorKeyStore.SaveKeyPackage");
                return false;
            }
        }

        /// <summary>
        /// Pure replacement rule: an existing record that carries key material with a non-empty
        /// group public key may only be replaced by a record with the SAME group public key.
        /// One that carries key material with no group key recorded (from before the field) holds a key nobody can name:
        /// it is replaced only by the same key material, or by a share checked against the vault's group key on chain
        /// (<paramref name="incomingIsTheVaultsKey"/>: the binding and an operator's bind). Before, any record replaced it
        /// (#274, C-186).
        /// </summary>
        public static bool CanReplace(FrostValidatorKeyStore existing, FrostValidatorKeyStore incoming, out string reason, bool incomingIsTheVaultsKey = false)
        {
            reason = "";
            if (existing == null) return true;
            var hasKey = !string.IsNullOrEmpty(existing.KeyPackage);
            var existingGroup = existing.GroupPublicKey ?? "";
            var incomingGroup = incoming?.GroupPublicKey ?? "";
            if (hasKey && !string.IsNullOrEmpty(existingGroup)
                && !string.Equals(existingGroup, incomingGroup, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"existing group key {existingGroup} != incoming {incomingGroup}";
                return false;
            }
            if (hasKey && string.IsNullOrEmpty(existingGroup) && !incomingIsTheVaultsKey
                && !string.Equals(existing.KeyPackage, incoming?.KeyPackage, StringComparison.Ordinal))
            {
                reason = "the existing record holds key material with no group key recorded; only the same key material, or a share bound against the vault's key on chain, replaces it";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Get a validator's key package for a specific contract
        /// </summary>
        public static FrostValidatorKeyStore? GetKeyPackage(string smartContractUID, string validatorAddress)
        {
            try
            {
                return Opened(FiledUnder(smartContractUID).Where(x => x.ValidatorAddress == validatorAddress).FirstOrDefault());
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST key package: {ex.Message}", "FrostValidatorKeyStore.GetKeyPackage");
                return null;
            }
        }

        /// <summary>
        /// Get the pubkey package for a specific contract (any validator's record will have it)
        /// </summary>
        public static string? GetPubkeyPackage(string smartContractUID)
        {
            try
            {
                return FiledUnder(smartContractUID).Select(x => x.PubkeyPackage).FirstOrDefault();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST pubkey package: {ex.Message}", "FrostValidatorKeyStore.GetPubkeyPackage");
                return null;
            }
        }

        /// <summary>
        /// Look up a validator's key package by GroupPublicKey (fallback when SCUID doesn't match
        /// because the key store was saved under a DKG ceremony GUID instead of the real SCUID).
        /// </summary>
        public static FrostValidatorKeyStore? GetKeyPackageByGroupPublicKey(string groupPublicKey, string validatorAddress)
        {
            try
            {
                return Opened(OfGroupKey(groupPublicKey).Where(x => x.ValidatorAddress == validatorAddress).FirstOrDefault());
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST key package by GroupPublicKey: {ex.Message}", "FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey");
                return null;
            }
        }

        /// <summary>
        /// Update the SmartContractUID on a key store record (used to fix ceremonyId → real SCUID).
        /// </summary>
        public static bool UpdateSmartContractUID(long recordId, string newSmartContractUID, bool boundToTheVaultsKey = false)
        {
            // Under the save lock: a share sealed between this read and this write would be put back in the clear.
            lock (SaveGate) return UpdateSmartContractUIDUnderGate(recordId, newSmartContractUID, boundToTheVaultsKey);
        }

        private static bool UpdateSmartContractUIDUnderGate(long recordId, string newSmartContractUID, bool boundToTheVaultsKey)
        {
            try
            {
                var db = GetDb();
                var record = db.FindById(recordId);
                if (record != null)
                {
                    // Never relabel onto a contract that already has a record with a DIFFERENT group key.
                    var opened = Opened(record.Copy())!; // compared and backed up by its share; written back as stored
                    var collision = Opened(FiledUnder(newSmartContractUID).Where(x => x.ValidatorAddress == record.ValidatorAddress && x.Id != record.Id).FirstOrDefault());
                    if (collision != null && !CanReplace(collision, opened, out var why, boundToTheVaultsKey))
                    {
                        ErrorLogUtility.LogError($"[FROST KeyStore] REFUSED to relabel record {recordId} onto {newSmartContractUID}: {why}", "FrostValidatorKeyStore.UpdateSmartContractUID");
                        return false;
                    }

                    var oldUID = record.SmartContractUID;
                    record.SmartContractUID = newSmartContractUID;
                    opened.SmartContractUID = newSmartContractUID;
                    db.UpdateSafe(record);
                    LogUtility.Log($"[FROST KeyStore] Updated SCUID from {oldUID} → {newSmartContractUID} for validator {record.ValidatorAddress}",
                        "FrostValidatorKeyStore.UpdateSmartContractUID");

                    // After SCUID correction, re-broadcast backup under the new SCUID
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var validators = VBTCValidatorRegistry.GetActiveValidators();
                            if (validators != null && validators.Count > 0)
                            {
                                await FrostKeyBackupService.BroadcastBackupToValidators(
                                    record.ValidatorAddress,
                                    newSmartContractUID,
                                    opened,
                                    validators);
                            }
                        }
                        catch (Exception backupEx)
                        {
                            ErrorLogUtility.LogError($"Backup re-broadcast after SCUID update failed: {backupEx.Message}",
                                "FrostValidatorKeyStore.UpdateSmartContractUID");
                        }
                    });
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to update FROST key store SCUID: {ex.Message}", "FrostValidatorKeyStore.UpdateSmartContractUID");
                return false;
            }
        }

        /// <summary>
        /// Check if a contract has valid FROST keys with stored participant ordering.
        /// Contracts DKG'd before the participant ordering fix will not have ParticipantOrderJson,
        /// meaning their key packages may have inconsistent FROST Identifiers across validators.
        /// </summary>
        public static bool HasValidParticipantOrder(string smartContractUID)
        {
            try
            {
                var record = FiledUnder(smartContractUID).Select(x => new { x.Id, x.ParticipantOrderJson }).FirstOrDefault();
                if (record == null) return false;
                return !string.IsNullOrWhiteSpace(record.ParticipantOrderJson);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to check FROST participant order: {ex.Message}", "FrostValidatorKeyStore.HasValidParticipantOrder");
                return false;
            }
        }

        /// <summary>
        /// Get all key packages stored locally (for retroactive backup broadcast)
        /// </summary>
        public static List<FrostValidatorKeyStore> GetAllKeyPackages()
        {
            try
            {
                var db = GetDb();
                return db.FindAll().Select(r => Opened(r)!).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get all FROST key packages: {ex.Message}", "FrostValidatorKeyStore.GetAllKeyPackages");
                return new List<FrostValidatorKeyStore>();
            }
        }

        #region Shares of ceremonies whose contract never came

        /// <summary>
        /// How long a share stays once a sweep has found that nothing on chain claims it. A ceremony is followed by its
        /// vault's creation within the hour (the coordinator keeps a finished ceremony that long), and a share that is
        /// removed cannot be made again, so the wait is the one a peer's backup of a missing owner gets
        /// (<see cref="FrostPeerKeyBackup.StaleGraceSeconds"/>): thirty days.
        /// </summary>
        public const long AbandonedCeremonyGraceSeconds = FrostPeerKeyBackup.StaleGraceSeconds;

        /// <summary>
        /// Whether the state the sweep reads is whole: the node is synced, no snapshot restore or state rebuild is running
        /// or has left the state wiped, and no block's apply is waiting for repair. A restore empties the contract and
        /// vault-key tables before it fills them again. Replaceable for tests.
        /// </summary>
        internal static Func<bool> StateIsWhole = () =>
            Globals.IsChainSynced
            && !SnapshotRestoreUtility.IsRestoreRunning && !SnapshotRestoreUtility.StateDestroyedByFailedRestore
            && !BlockRollbackUtility.IsResetTreisRunning
            && VerifiedXCore.Services.StateTreiStatusService.GetStatus() is { } status
            && status.RestoreDestroyed != true && status.RebuildInProgress != true && status.IncompleteApply != true;

        /// <summary>
        /// How many snapshot restores and state rebuilds have begun in this process. The sweep reads it before and after
        /// it reads the chain: one that began and ended in between leaves <see cref="StateIsWhole"/> true at both ends.
        /// Replaceable for tests.
        /// </summary>
        internal static Func<long> StateRewritesStarted = () => SnapshotRestoreUtility.RestoresStarted + BlockRollbackUtility.ResetsStarted;

        /// <summary>
        /// Whether an id names something on chain a share is filed under: a contract (in state, or in this node's own
        /// contract records), a key of a vault the chain watches, or the UID the chain fixed for a due key's successor.
        /// Throws when state cannot be read. Replaceable for tests.
        /// </summary>
        internal static Func<string, bool> NamesAContractOrKey = uid =>
            VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(uid) != null
            || VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.DueKeyClaiming(uid) != null
            || VerifiedXCore.Models.SmartContractStateTrei.GetSmartContractState(uid) != null
            || VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid) != null;

        /// <summary>
        /// Every vault on chain with its group key, or an exception when any contract's reading is not settled
        /// (<see cref="VBTCChainView.AllVaultKeysOrThrow"/>). Replaceable for tests.
        /// </summary>
        internal static Func<List<(string ScUid, string GroupKey)>> VaultKeysOrThrow = VBTCChainView.AllVaultKeysOrThrow;

        /// <summary>
        /// Every group key the chain holds, in one spelling (<see cref="FrostKeyShareBinding.NormalizeKey"/>): each vault's
        /// in state (<see cref="VaultKeysOrThrow"/>) and in this node's own contract records, and each key of a vault the
        /// chain watches. Throws when state cannot be read, or not all of it.
        /// </summary>
        private static HashSet<string> GroupKeysOnChain()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (_, groupKey) in VaultKeysOrThrow()) keys.Add(FrostKeyShareBinding.NormalizeKey(groupKey));
            foreach (var contract in VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetAllContracts() ?? new List<VerifiedXCore.Bitcoin.Models.VBTCContractV2>())
                keys.Add(FrostKeyShareBinding.NormalizeKey(contract.FrostGroupPublicKey));
            foreach (var key in VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts).FindAll())
                keys.Add(FrostKeyShareBinding.NormalizeKey(key.GroupKeyHex));
            keys.Remove("");
            return keys;
        }

        /// <summary>
        /// Removes the shares of key ceremonies whose contract never reached the chain. A ceremony needs nothing on chain
        /// to run, and every one that finishes here leaves a record, so without this the store only grew.
        /// <para>
        /// A record is claimed when the id it is filed under names something on chain (<see cref="NamesAContractOrKey"/>)
        /// or a vault or vault key on chain carries its group key (a share still filed under its ceremony's id belongs to
        /// the vault that carries its key). As for a peer's backups of a missing owner: the first sweep that finds a
        /// record unclaimed stamps it (<see cref="UnclaimedSince"/>), a sweep that finds it claimed clears the stamp, and
        /// only a record still unclaimed with a stamp older than <see cref="AbandonedCeremonyGraceSeconds"/> is removed.
        /// A share is removed, then, only when every daily sweep for thirty days read the chain whole and found nothing
        /// that claims it; one reading gone wrong stamps at most, and the next clears it.
        /// </para>
        /// <para>
        /// Nothing is stamped or removed unless the state is whole before and after the chain is read
        /// (<see cref="StateIsWhole"/>), no restore or rebuild began in between (<see cref="StateRewritesStarted"/>) and
        /// every read succeeded: the records are all judged first and changed after.
        /// A record with no group key is never removed. Returns how many records were removed.
        /// </para>
        /// </summary>
        public static int DeleteAbandonedCeremonyShares(long? nowUnix = null)
        {
            var removed = 0;
            try
            {
                // The count first: a restore that begins after it and before the check below is seen by one or the other.
                var rewritesBefore = StateRewritesStarted();
                if (!StateIsWhole()) return 0;
                var now = nowUnix ?? TimeUtil.GetTime();
                var db = GetDb();
                // Every record's id, key and stamp, without its share.
                var records = db.Query().Select(x => new { x.Id, x.SmartContractUID, x.GroupPublicKey, x.UnclaimedSince }).ToList()
                    .Where(r => !string.IsNullOrEmpty(r.GroupPublicKey) && !string.IsNullOrEmpty(r.SmartContractUID)).ToList();
                if (records.Count == 0) return 0;

                // Judged first, all of them: an id that names something is looked up; only for the others is every
                // vault's key read, once.
                HashSet<string>? onChain = null;
                var named = new Dictionary<string, bool>(StringComparer.Ordinal);
                var claimed = new Dictionary<long, bool>();
                foreach (var r in records)
                {
                    if (!named.TryGetValue(r.SmartContractUID, out var isNamed))
                        named[r.SmartContractUID] = isNamed = NamesAContractOrKey(r.SmartContractUID);
                    claimed[r.Id] = isNamed || (onChain ??= GroupKeysOnChain()).Contains(FrostKeyShareBinding.NormalizeKey(r.GroupPublicKey));
                }
                // A restore or rebuild ran, or runs, while the chain was read: nothing read then is used.
                if (!StateIsWhole() || StateRewritesStarted() != rewritesBefore) return 0;

                foreach (var r in records)
                {
                    var isClaimed = claimed[r.Id];
                    var remove = !isClaimed && r.UnclaimedSince > 0 && now - r.UnclaimedSince > AbandonedCeremonyGraceSeconds;
                    var stamp = isClaimed ? 0 : r.UnclaimedSince > 0 ? r.UnclaimedSince : now;
                    if (!remove && stamp == r.UnclaimedSince) continue;
                    lock (SaveGate)
                    {
                        // Still the record that was judged: one relabelled, replaced or saved again in between is left
                        // for the next sweep. Written back as stored (its share is not opened).
                        var held = db.FindById(r.Id);
                        if (held == null || held.SmartContractUID != r.SmartContractUID || held.GroupPublicKey != r.GroupPublicKey || held.UnclaimedSince != r.UnclaimedSince)
                            continue;
                        if (remove)
                        {
                            // Asked again at the delete itself: a restore or rebuild that began since the chain was
                            // read ends the sweep, with this share and the rest left for the next.
                            if (!StateIsWhole() || StateRewritesStarted() != rewritesBefore) return removed;
                            if (!db.Delete(r.Id)) continue;
                        }
                        else
                        {
                            held.UnclaimedSince = stamp;
                            db.UpdateSafe(held);
                            continue;
                        }
                    }
                    removed++;
                    LogUtility.Log($"[FROST KeyStore] Removed the share filed under {r.SmartContractUID} (group key {r.GroupPublicKey}): for {(now - r.UnclaimedSince) / 86400} days nothing on chain has named it or carried its key.",
                        "FrostValidatorKeyStore.DeleteAbandonedCeremonyShares");
                }
                return removed;
            }
            catch (Exception ex)
            {
                // A read that fails comes before any change; a write that fails ends the sweep with what it had done.
                ErrorLogUtility.LogError($"Looking for shares of ceremonies without a contract failed after {removed} removed; nothing more is stamped or removed this time: {ex.Message}", "FrostValidatorKeyStore.DeleteAbandonedCeremonyShares");
                return removed;
            }
        }

        #endregion

        /// <summary>
        /// Delete key packages for a contract (e.g., if DKG needs to be re-run)
        /// </summary>
        public static void DeleteKeyPackages(string smartContractUID)
        {
            try
            {
                var db = GetDb();
                db.DeleteManySafe(x => x.SmartContractUID == smartContractUID);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to delete FROST key packages: {ex.Message}", "FrostValidatorKeyStore.DeleteKeyPackages");
            }
        }

        #endregion
    }
}
