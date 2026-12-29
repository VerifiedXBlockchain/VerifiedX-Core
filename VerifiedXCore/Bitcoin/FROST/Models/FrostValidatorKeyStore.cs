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
                    db.EnsureIndex(GroupKeyTrimmedIndex, "TRIM($.GroupPublicKey)");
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

        /// <summary>The ids starting with <paramref name="start"/> that shares are filed under, one for each record, read from the index: no record is read.</summary>
        internal static List<string> IdsStartingWith(string start) =>
            GetDb().Query().Where(DbQuery.StartsWith(nameof(SmartContractUID), start)).Select(x => x.SmartContractUID).ToList();

        /// <summary>The index of each record's group key as it matches a contract's (<see cref="FrostDkgGuard.KeyPackageMatchesContract"/>): trimmed.</summary>
        private const string GroupKeyTrimmedIndex = "GroupKeyTrimmed";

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
        /// that would discard the real vault key and lock the collateral forever.
        /// Replacing a share for the same group key requires a check that the new share
        /// belongs to this validator (<paramref name="isTheHoldersShare"/>).
        /// Returns true only after the committed share has reached disk.
        /// </summary>
        /// <summary>
        /// Taken around the look-up and the write: two ceremonies finishing at once for one contract could otherwise both
        /// find no package and both insert, and both be backed up under the one nonce the backup derives from the contract
        /// (fourth review, round 11).
        /// </summary>
        private static readonly object SaveGate = new();

        public static bool SaveKeyPackage(FrostValidatorKeyStore keyStore, bool isTheHoldersShare = false)
        {
            lock (SaveGate) return SaveKeyPackageUnderGate(keyStore, isTheHoldersShare);
        }

        private static bool SaveKeyPackageUnderGate(FrostValidatorKeyStore keyStore, bool isTheHoldersShare)
        {
            using var work = DbBackgroundWork.Enter();
            if (!work.Entered) return false;
            try
            {
                var db = GetDb();
                var existing = Opened(FiledUnder(keyStore.SmartContractUID).Where(x => x.ValidatorAddress == keyStore.ValidatorAddress).FirstOrDefault());

                bool written; // a write that fails is logged and not thrown
                if (existing == null)
                {
                    var row = ForDisk(keyStore);
                    written = db.InsertSafe(row) is not null;
                    keyStore.Id = row.Id;
                }
                else
                {
                    // A record can spell the group key its own way; a checked share takes the place of one of the same key however it is spelled.
                    var ofTheSameKey = isTheHoldersShare && FrostKeyShareBinding.NormalizeKey(existing.GroupPublicKey) == FrostKeyShareBinding.NormalizeKey(keyStore.GroupPublicKey);
                    if (!CanReplace(existing, keyStore, out var refuseReason, isTheHoldersShare: isTheHoldersShare) && !ofTheSameKey)
                    {
                        ErrorLogUtility.LogError($"[FROST KeyStore] REFUSED to overwrite key package for contract {keyStore.SmartContractUID}, validator {keyStore.ValidatorAddress}: {refuseReason}",
                            "FrostValidatorKeyStore.SaveKeyPackage");
                        return false;
                    }
                    keyStore.Id = existing.Id;
                    written = db.UpdateSafe(ForDisk(keyStore));
                }
                if (!written)
                {
                    ErrorLogUtility.LogError($"[FROST KeyStore] The key package for contract {keyStore.SmartContractUID}, validator {keyStore.ValidatorAddress} was NOT saved: the database did not write it.",
                        "FrostValidatorKeyStore.SaveKeyPackage");
                    return false;
                }
                DbContext.DB_vBTC.WaitForLog();

                LogUtility.Log($"[FROST KeyStore] Saved key package for contract {keyStore.SmartContractUID}, validator {keyStore.ValidatorAddress}", 
                    "FrostValidatorKeyStore.SaveKeyPackage");

                // After successful save, broadcast encrypted backup to peers
                _ = FrostKeyBackupService.BackupAfterSaveAsync(keyStore, UnlistedSeats.WithListed);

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
        /// With the same group key, another share replaces it only when it was checked to be this validator's share of
        /// that key (<paramref name="isTheHoldersShare"/>: <see cref="FrostShareCheck"/>).
        /// </summary>
        public static bool CanReplace(FrostValidatorKeyStore existing, FrostValidatorKeyStore incoming, out string reason, bool incomingIsTheVaultsKey = false, bool isTheHoldersShare = false)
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
            if (hasKey && !string.IsNullOrEmpty(existingGroup) && !isTheHoldersShare
                && !string.Equals(existing.KeyPackage, incoming?.KeyPackage, StringComparison.Ordinal))
            {
                reason = "the existing record holds another share of the same key; only a share checked against that key replaces it";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Get a validator's key package for a specific contract. More than one share of a key can be filed under its vault: shares
        /// were once restored from peers unchecked, and the binding joins what was filed under the ceremony's id. The one used is
        /// the one the chain shows to be the validator's (<see cref="FrostShareCheck"/>); where that cannot be told, the oldest.
        /// </summary>
        public static FrostValidatorKeyStore? GetKeyPackage(string smartContractUID, string validatorAddress)
        {
            try
            {
                var held = HeldUnder(smartContractUID, validatorAddress);
                return (Differ(held) ? FrostShareCheck.TheHoldersOwn(smartContractUID, held) : null) ?? held.FirstOrDefault();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST key package: {ex.Message}", "FrostValidatorKeyStore.GetKeyPackage");
                return null;
            }
        }

        /// <summary>A validator's records under an id, opened, oldest first.</summary>
        private static List<FrostValidatorKeyStore> HeldUnder(string smartContractUID, string validatorAddress) =>
            FiledUnder(smartContractUID).Where(x => x.ValidatorAddress == validatorAddress).ToList().Select(r => Opened(r)!).ToList();

        private static bool Differ(List<FrostValidatorKeyStore> records) => records.Skip(1).Any(r => !SameShare(r, records[0]));

        private static bool SameShare(FrostValidatorKeyStore a, FrostValidatorKeyStore b) => a.KeyPackage == b.KeyPackage && a.PubkeyPackage == b.PubkeyPackage;

        /// <summary>
        /// Whether a record is another share than the one the chain shows to be its validator's, which is held under the same id. It stays
        /// in the store and is not sent to peers: a peer keeps one backup of a contract, the last it was sent.
        /// </summary>
        internal static bool IsBesideTheRightOne(FrostValidatorKeyStore record)
        {
            var held = HeldUnder(record.SmartContractUID, record.ValidatorAddress);
            return Differ(held) && FrostShareCheck.TheHoldersOwn(record.SmartContractUID, held) is { } right && !SameShare(right, record);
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
        /// Update the SmartContractUID on a key store record (used to fix ceremonyId → real SCUID). A share that the chain shows
        /// not to be the validator's is not filed under its vault while the vault has no other: as the vault's it would be sent to
        /// peers in the place of a good backup, and the right one would no longer count as missing. It stays where it is.
        /// </summary>
        public static bool UpdateSmartContractUID(long recordId, string newSmartContractUID, bool boundToTheVaultsKey = false)
        {
            if (ShownWrongFor(recordId, newSmartContractUID) is { } wrong)
            {
                ErrorLogUtility.LogError($"[FROST KeyStore] REFUSED to relabel record {recordId} onto {newSmartContractUID}: {wrong}. It is kept as it is; the right share can be restored from peers (FrostKeyRecover).",
                    "FrostValidatorKeyStore.UpdateSmartContractUID");
                return false;
            }
            // Under the save lock: a share sealed between this read and this write would be put back in the clear.
            lock (SaveGate) return UpdateSmartContractUIDUnderGate(recordId, newSmartContractUID, boundToTheVaultsKey);
        }

        private static string? ShownWrongFor(long recordId, string newSmartContractUID)
        {
            try
            {
                var record = Opened(GetDb().FindById(recordId));
                return record == null || HeldUnder(newSmartContractUID, record.ValidatorAddress).Any(r => r.Id != recordId) ? null : FrostShareCheck.ShownWrong(newSmartContractUID, record);
            }
            catch { return null; } // the store cannot be read: the update says so
        }

        private static bool UpdateSmartContractUIDUnderGate(long recordId, string newSmartContractUID, bool boundToTheVaultsKey)
        {
            using var work = DbBackgroundWork.Enter();
            if (!work.Entered) return false;
            try
            {
                var db = GetDb();
                var record = db.FindById(recordId);
                if (record != null)
                {
                    // Never relabel onto a contract that already has a record with a DIFFERENT group key.
                    var opened = Opened(record.Copy())!; // compared and backed up by its share; written back as stored
                    var collision = Opened(FiledUnder(newSmartContractUID).Where(x => x.ValidatorAddress == record.ValidatorAddress && x.Id != record.Id).FirstOrDefault());
                    // (Another share of the same key may join it: this writes over no record, both stay, and GetKeyPackage tells which is used.)
                    // A record can spell the group key its own way.
                    var ofTheSameKey = FrostKeyShareBinding.NormalizeKey(collision?.GroupPublicKey) is { Length: > 0 } itsKey && itsKey == FrostKeyShareBinding.NormalizeKey(opened.GroupPublicKey);
                    if (collision != null && !CanReplace(collision, opened, out var why, boundToTheVaultsKey, isTheHoldersShare: true) && !ofTheSameKey)
                    {
                        ErrorLogUtility.LogError($"[FROST KeyStore] REFUSED to relabel record {recordId} onto {newSmartContractUID}: {why}", "FrostValidatorKeyStore.UpdateSmartContractUID");
                        return false;
                    }

                    var oldUID = record.SmartContractUID;
                    record.SmartContractUID = newSmartContractUID;
                    opened.SmartContractUID = newSmartContractUID;
                    if (!db.UpdateSafe(record))
                    {
                        ErrorLogUtility.LogError($"[FROST KeyStore] Record {recordId} was NOT relabelled onto {newSmartContractUID}: the database did not write it. It stays under {oldUID}.", "FrostValidatorKeyStore.UpdateSmartContractUID");
                        return false;
                    }
                    DbContext.DB_vBTC.WaitForLog();
                    LogUtility.Log($"[FROST KeyStore] Updated SCUID from {oldUID} → {newSmartContractUID} for validator {record.ValidatorAddress}",
                        "FrostValidatorKeyStore.UpdateSmartContractUID");

                    // After SCUID correction, re-broadcast backup under the new SCUID
                    _ = FrostKeyBackupService.BackupAfterSaveAsync(opened, UnlistedSeats.WithListed, relabeled: true);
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
        /// Where each share is filed (its contract, the address it is held under, its group key), with no share opened:
        /// what is needed to tell which address this node holds a key under, without the cost of opening sealed shares.
        /// </summary>
        public static List<(string SmartContractUID, string ValidatorAddress, string GroupPublicKey)> Filings()
        {
            try
            {
                return GetDb().FindAll().Where(r => !string.IsNullOrEmpty(r.KeyPackage) && !string.IsNullOrEmpty(r.ValidatorAddress))
                    .Select(r => (r.SmartContractUID ?? "", r.ValidatorAddress, r.GroupPublicKey ?? "")).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to read FROST key filings: {ex.Message}", "FrostValidatorKeyStore.Filings");
                return new();
            }
        }

        /// <summary>
        /// The filings (as <see cref="Filings"/>) of the records filed under <paramref name="smartContractUID"/> or carrying
        /// <paramref name="groupPublicKey"/>, found through the indexes: only those records are read, not every one held.
        /// </summary>
        internal static List<(string SmartContractUID, string ValidatorAddress, string GroupPublicKey)> FilingsOf(string? smartContractUID, string? groupPublicKey)
        {
            try
            {
                var found = new List<FrostValidatorKeyStore>();
                if (!string.IsNullOrEmpty(smartContractUID)) found.AddRange(FiledUnder(smartContractUID).ToList());
                if (!string.IsNullOrWhiteSpace(groupPublicKey))
                    found.AddRange(GetDb().Query().Where("TRIM($.GroupPublicKey) = @0", new BsonValue(groupPublicKey.Trim())).ToList());
                return found.GroupBy(r => r.Id).Select(g => g.First()).OrderBy(r => r.Id)
                    .Where(r => !string.IsNullOrEmpty(r.KeyPackage) && !string.IsNullOrEmpty(r.ValidatorAddress))
                    .Select(r => (r.SmartContractUID ?? "", r.ValidatorAddress, r.GroupPublicKey ?? "")).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to read FROST key filings: {ex.Message}", "FrostValidatorKeyStore.FilingsOf");
                return new();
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

        /// <summary>
        /// The records whose share was made before <paramref name="createdBefore"/> (unix seconds): the id each is filed
        /// under and its group key, read without opening any share.
        /// </summary>
        internal static List<(string Uid, string GroupKey)> FiledBefore(long createdBefore)
        {
            try
            {
                return GetDb().Query().Where(x => x.CreatedTimestamp < createdBefore)
                    .Select(x => new { x.SmartContractUID, x.GroupPublicKey }).ToList()
                    .Select(r => (r.SmartContractUID ?? "", r.GroupPublicKey ?? "")).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to list old FROST key records: {ex.Message}", "FrostValidatorKeyStore.FiledBefore");
                return new List<(string, string)>();
            }
        }

        /// <summary>How many records the store holds (-1 when it cannot be read): read from the collection's count, not its records.</summary>
        internal static int RecordCount()
        {
            try { return GetDb().Count(); }
            catch { return -1; }
        }

        /// <summary>The records filed under <paramref name="smartContractUID"/>, opened, oldest first; only those records are read.</summary>
        internal static List<FrostValidatorKeyStore> KeyPackagesFiledUnder(string smartContractUID)
        {
            try
            {
                return FiledUnder(smartContractUID).ToList().Select(r => Opened(r)!).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST key packages of {smartContractUID}: {ex.Message}", "FrostValidatorKeyStore.KeyPackagesFiledUnder");
                return new List<FrostValidatorKeyStore>();
            }
        }

        /// <summary>
        /// The records added after record <paramref name="afterId"/>, oldest first: the id each is filed under and when its
        /// share was made, read without opening any share. Found through the records' own ids, so a caller that follows
        /// the store reads each record once, when it is new, and not every record held each time.
        /// </summary>
        internal static List<(long Id, string Uid, long CreatedTimestamp)> RecordsAfter(long afterId)
        {
            try
            {
                return GetDb().Query().Where(x => x.Id > afterId).OrderBy(x => x.Id)
                    .Select(x => new { x.Id, x.SmartContractUID, x.CreatedTimestamp }).ToList()
                    .Where(r => !string.IsNullOrEmpty(r.SmartContractUID))
                    .Select(r => (r.Id, r.SmartContractUID, r.CreatedTimestamp)).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to list new FROST key package ids: {ex.Message}", "FrostValidatorKeyStore.RecordsAfter");
                return new List<(long, string, long)>();
            }
        }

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
