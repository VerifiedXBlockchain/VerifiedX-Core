using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using System;
using System.Collections.Generic;
using System.Linq;

namespace VerifiedXCore.Bitcoin.Models
{
    public class VBTCContractV2
    {
        #region Variables
        public long Id { get; set; }
        public string SmartContractUID { get; set; }
        public string OwnerAddress { get; set; }
        public string DepositAddress { get; set; }        // BTC Taproot address from FROST
        public decimal Balance { get; set; }
        
        // FROST Data
        public List<string> ValidatorAddressesSnapshot { get; set; }
        public string FrostGroupPublicKey { get; set; }   // Aggregated FROST group public key (32-byte x-only hex)
        public string? FrostPubkeyPackage { get; set; }   // FIND-024: FROST pubkey package (needed for signature aggregation)
        public int RequiredThreshold { get; set; }        // Initially 51
        
        // DKG Proof Data
        public string DKGProof { get; set; }              // Base64 + compressed
        public long ProofBlockHeight { get; set; }
        
        // Threshold Adjustment Tracking (Phase 5: Recovery & Hardening)
        public long LastValidatorActivityBlock { get; set; }  // Last successful validator operation
        public int TotalRegisteredValidators { get; set; }    // Count at DKG time
        public int OriginalThreshold { get; set; }            // Always 51
        
        // Withdrawal State
        public VBTCWithdrawalStatus WithdrawalStatus { get; set; }
        public string? ActiveWithdrawalBTCDestination { get; set; }
        public decimal? ActiveWithdrawalAmount { get; set; }
        public string? ActiveWithdrawalRequestHash { get; set; }
        public long? WithdrawalRequestBlock { get; set; }
        public int ActiveWithdrawalFeeRate { get; set; }
        public long ActiveWithdrawalRequestTime { get; set; }
        
        // Historical Withdrawals
        public List<VBTCWithdrawalHistory> WithdrawalHistory { get; set; }

        // S3C — copied from the contract's TokenizationV2Feature at mint/decompile (§5.4).
        public bool IsS3C { get; set; }
        public string? LinkedContractUID { get; set; }

        // NEW-26 (follow-up): the contract's creation transaction as broadcast by this wallet. A creation older than the
        // network's transaction age limit can never be mined, which is how S3C AutoBridge tells a pending companion from a
        // dead one without trusting this node's mempool. Null on records made before this field existed.
        public string? CreateTxHash { get; set; }
        public long? CreateTxTimestamp { get; set; }

        // Set when the vault on chain under this record's UID turned out not to be this wallet's (another owner or another
        // key): S3C AutoBridge never uses the record again.
        public bool TakenByAnotherVault { get; set; }
        #endregion

        #region Database Methods
        public static ILiteCollection<VBTCContractV2> GetDb()
        {
            var db = DbContext.DB_vBTC.GetCollection<VBTCContractV2>(DbContext.RSRV_VBTC_V2_CONTRACTS);
            return db;
        }

        public static VBTCContractV2? GetContract(string smartContractUID)
        {
            var contracts = GetDb();
            if (contracts != null)
            {
                var contract = contracts.FindOne(x => x.SmartContractUID == smartContractUID);
                if (contract != null)
                {
                    return contract;
                }
            }

            return null;
        }

        /// <summary>Only the ids for startup and cleanup. Close each read before a caller can delete a record or await work.</summary>
        internal static IEnumerable<string> ContractUids()
        {
            long after = 0;
            var records = GetDb();
            if (records == null) yield break;
            var last = records.Query().OrderByDescending(x => x.Id).Select(x => new { x.Id }).FirstOrDefault()?.Id ?? 0;
            while (after < last)
            {
                var from = after;
                var page = records.Query().Where(x => x.Id > from).OrderBy(x => x.Id)
                    .Select(x => new { x.Id, x.SmartContractUID }).Limit(WalletRecordPage.Size).ToList();
                if (page.Count == 0) yield break;
                foreach (var row in page)
                {
                    if (row.Id > last) yield break;
                    after = row.Id;
                    yield return row.SmartContractUID;
                }
            }
        }

        /// <summary>The scan can outlive an ownership change. Write only the balance of the same deposit address.</summary>
        internal static void SaveScannedBalance(VBTCContractV2 record)
        {
            var (id, uid, deposit, balance) = (record.Id, record.SmartContractUID, record.DepositAddress, record.Balance);
            UpdateFields(x => new VBTCContractV2 { Balance = balance },
                x => x.Id == id && x.SmartContractUID == uid && x.DepositAddress == deposit);
        }

        internal static IEnumerable<VBTCContractV2> GetContractsByOwner(string ownerAddress)
        {
            var contracts = GetDb();
            if (contracts == null) yield break;
            foreach (var id in WalletRecordPage.ScanIds(contracts))
            {
                var record = contracts.FindById(id);
                if (record != null && record.OwnerAddress == ownerAddress) yield return record;
            }
        }

        public static void SaveContract(VBTCContractV2 contract)
        {
            try
            {
                var contracts = GetDb();
                var existing = contracts.FindOne(x => x.SmartContractUID == contract.SmartContractUID);

                if (existing == null)
                {
                    contracts.InsertSafe(contract);
                }
                else
                {
                    contracts.UpdateSafe(contract);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.SaveContract()");
            }
        }

        private static readonly object _oneRecord = new();

        /// <summary>
        /// The records of a snapshot are back (<paramref name="putBack"/>: their ids): one made while they were, for a vault that has one of
        /// them, goes. None is made for such a vault from here on (<see cref="SaveSmartContract"/> looks under the same lock).
        /// </summary>
        internal static void DropMadeBeside(ICollection<BsonValue> putBack)
        {
            lock (_oneRecord)
            {
                var records = DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS);
                var made = new List<(BsonValue Id, string Uid)>();
                var vaults = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in records.Query().Select("{ _id, SmartContractUID }").ToEnumerable())
                {
                    if (!row["SmartContractUID"].IsString) continue;
                    if (putBack.Contains(row["_id"])) vaults.Add(row["SmartContractUID"].AsString);
                    else made.Add((row["_id"], row["SmartContractUID"].AsString));
                }
                foreach (var (id, uid) in made)
                    if (vaults.Contains(uid)) records.Delete(id);
            }
        }

        /// <summary>
        /// Save vBTC V2 smart contract to local database (for contract owners). A record made for a vault on chain names the owner the state
        /// has once the record is there (<see cref="FollowChainOwner"/>); one of a vault this node is making (<paramref name="madeHere"/>)
        /// names the owner it is made for, and who made the vault that is then found on chain is compared with it.
        /// </summary>
        public static async Task SaveSmartContract(SmartContractMain scMain, string? scText = null, string? vfxAddress = null, bool madeHere = false)
        {
            var contracts = GetDb();

            var exist = contracts.FindOne(x => x.SmartContractUID == scMain.SmartContractUID);

            if (exist == null)
            {
                if (scMain.Features != null)
                {
                    var tknzV2Feature = scMain.Features
                        .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                        .Select(x => x.FeatureFeatures)
                        .FirstOrDefault();

                    if (tknzV2Feature != null)
                    {
                        var tknz = (TokenizationV2Feature)tknzV2Feature;
                        if (tknz != null)
                        {
                            VBTCContractV2 contract = new VBTCContractV2
                            {
                                SmartContractUID = scMain.SmartContractUID,
                                OwnerAddress = RecordedText(vfxAddress ?? scMain.MinterAddress),
                                DepositAddress = RecordedText(tknz.DepositAddress),
                                Balance = 0, // Initial balance is 0, calculated from state trei
                                ValidatorAddressesSnapshot = RecordedValidators(tknz.ValidatorAddressesSnapshot),
                                FrostGroupPublicKey = RecordedText(tknz.FrostGroupPublicKey),
                                RequiredThreshold = tknz.RequiredThreshold,
                                DKGProof = null, // read from the chain's vault where it is shown (see RecordedValidators)
                                ProofBlockHeight = tknz.ProofBlockHeight,
                                // Phase 5: Initialize threshold tracking
                                LastValidatorActivityBlock = tknz.ProofBlockHeight, // DKG completion is first activity
                                TotalRegisteredValidators = RecordedValidators(tknz.ValidatorAddressesSnapshot).Count,
                                OriginalThreshold = 51,
                                WithdrawalStatus = VBTCWithdrawalStatus.None,
                                WithdrawalHistory = new List<VBTCWithdrawalHistory>(),
                                // S3C (§5.4): mirror the decoded feature so the local record
                                // matches state-trei (drives bridge gate + disclosure on any node).
                                IsS3C = tknz.IsS3C,
                                LinkedContractUID = RecordedLinkedId(tknz.LinkedContractUID)
                            };
                            // One record for a vault, also when a received transfer, a restore and the backfill save it at once.
                            lock (_oneRecord)
                                if (GetContract(contract.SmartContractUID) == null) contracts.InsertSafe(contract);
                            if (!madeHere) FollowChainOwner(contract.SmartContractUID);
                        }
                        else
                        {
                            ErrorLogUtility.LogError("Failed to cast TokenizationV2Feature", "VBTCContractV2.SaveSmartContract()");
                        }
                    }
                    else
                    {
                        ErrorLogUtility.LogError($"No TokenizationV2 feature found on SC: {scMain.SmartContractUID}", "VBTCContractV2.SaveSmartContract()");
                    }
                }
                else
                {
                    ErrorLogUtility.LogError($"No features found on SC: {scMain.SmartContractUID}", "VBTCContractV2.SaveSmartContract()");
                }
            }
        }

        /// <summary>
        /// Save vBTC V2 smart contract for balance holders (when someone receives vBTC V2 tokens).
        /// FIND-001 FIX: This no longer creates separate holder records. Instead, it ensures a single
        /// canonical contract record exists per SmartContractUID. Token balances are tracked in
        /// SmartContractStateTrei.SCStateTreiTokenizationTXes, not in separate VBTCContractV2 records.
        /// </summary>
        public static async Task SaveSmartContractTransfer(SmartContractMain scMain, string vfxAddress, string? scText = null)
        {
            var contracts = GetDb();

            // FIND-001 FIX: Check if contract already exists for this SmartContractUID (regardless of OwnerAddress)
            // Only ONE record should exist per SmartContractUID - the canonical contract record
            var existingContract = contracts.FindOne(x => x.SmartContractUID == scMain.SmartContractUID);

            if (existingContract == null)
            {
                // No contract record exists - create the canonical record using SaveSmartContract
                // This ensures consistent contract data (FROST keys, deposit address, etc.)
                // Note: The OwnerAddress will be the contract's owner, not the token holder
                // Token holder balances are tracked in SmartContractStateTrei.SCStateTreiTokenizationTXes
                await SaveSmartContract(scMain, scText, null);
            }
            // If contract already exists, no action needed - balances are tracked in SmartContractStateTrei
        }

        public static void UpdateBalance(string smartContractUID, decimal newBalance)
        {
            try
            {
                var contracts = GetDb();
                var contract = contracts.FindOne(x => x.SmartContractUID == smartContractUID);

                if (contract != null)
                {
                    contract.Balance = newBalance;
                    SaveScannedBalance(contract);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.UpdateBalance()");
            }
        }

        public static void UpdateWithdrawalStatus(string smartContractUID, VBTCWithdrawalStatus status, 
            string? btcDestination = null, decimal? amount = null, string? requestHash = null, long? requestBlock = null)
        {
            try
            {
                var contract = GetContract(smartContractUID);
                if (contract == null) return;
                SaveWithdrawalStatus(contract, status, btcDestination, amount, requestHash, requestBlock);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.UpdateWithdrawalStatus()");
            }
        }

        // A later request or a later step of this request owns the fields once it is stored.
        internal static void SaveWithdrawalStatus(VBTCContractV2 contract, VBTCWithdrawalStatus status,
            string? btcDestination = null, decimal? amount = null, string? requestHash = null, long? requestBlock = null)
        {
            var smartContractUID = contract.SmartContractUID;
            var (id, previous, priorHash) = (contract.Id, contract.WithdrawalStatus, contract.ActiveWithdrawalRequestHash);
            System.Linq.Expressions.Expression<Func<VBTCContractV2, bool>> sameRequest = x =>
                x.Id == id && x.SmartContractUID == smartContractUID
                && x.WithdrawalStatus == previous && x.ActiveWithdrawalRequestHash == priorHash;
            if (status == VBTCWithdrawalStatus.Requested || status == VBTCWithdrawalStatus.None
                || status == VBTCWithdrawalStatus.Completed || status == VBTCWithdrawalStatus.Cancelled)
            {
                var requested = status == VBTCWithdrawalStatus.Requested;
                if (!requested) (btcDestination, amount, requestHash, requestBlock) = (null, null, null, null);
                UpdateFields(x => new VBTCContractV2
                {
                    WithdrawalStatus = status,
                    ActiveWithdrawalBTCDestination = btcDestination,
                    ActiveWithdrawalAmount = amount,
                    ActiveWithdrawalRequestHash = requestHash,
                    WithdrawalRequestBlock = requestBlock
                }, sameRequest);
            }
            else UpdateFields(x => new VBTCContractV2 { WithdrawalStatus = status }, sameRequest);
        }

        /// <summary>
        /// The most entries a vault's withdrawal history in this wallet keeps: the newest. The record is one document,
        /// written during block apply on every node whose wallet holds the vault, and a vault with many withdrawals grew it
        /// past the size a document can be written at, which failed that node's apply.
        /// </summary>
        public const int MaxWithdrawalHistory = 1_000;

        /// <summary>Drops the oldest entries of <paramref name="contract"/>'s withdrawal history beyond <see cref="MaxWithdrawalHistory"/>.</summary>
        internal static void KeepNewestHistory(VBTCContractV2 contract)
        {
            var history = contract.WithdrawalHistory;
            if (history != null && history.Count > MaxWithdrawalHistory)
                history.RemoveRange(0, history.Count - MaxWithdrawalHistory);
        }

        public static void AddWithdrawalRecord(string smartContractUID, VBTCWithdrawalHistory record)
        {
            try
            {
                var contracts = GetDb();
                var contract = contracts.FindOne(x => x.SmartContractUID == smartContractUID);

                if (contract != null)
                {
                    if (contract.WithdrawalHistory == null)
                    {
                        contract.WithdrawalHistory = new List<VBTCWithdrawalHistory>();
                    }

                    contract.WithdrawalHistory.Add(record);
                    KeepNewestHistory(contract);
                    var history = contract.WithdrawalHistory;
                    SaveLocalFields(contract, x => new VBTCContractV2 { WithdrawalHistory = history });
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.AddWithdrawalRecord()");
            }
        }

        /// <summary>
        /// Removes a contract's record only while it holds nothing of this node's own (no withdrawal history or open withdrawal,
        /// no FROST package, no creating transaction). The condition and the removal are one write of the store, so a withdrawal
        /// saved after the caller looked keeps the record. Whether one was removed.
        /// </summary>
        public static bool DeleteContractIfItHoldsNoNodeData(string smartContractUID)
        {
            try
            {
                return GetDb().DeleteManySafe(
                    "$.SmartContractUID = @0"
                    + " AND COUNT($.WithdrawalHistory[*]) = 0"
                    + " AND ($.WithdrawalStatus = null OR $.WithdrawalStatus = @1 OR $.WithdrawalStatus = @2)"
                    + " AND $.ActiveWithdrawalRequestHash = null AND $.ActiveWithdrawalAmount = null AND $.WithdrawalRequestBlock = null"
                    + " AND ($.ActiveWithdrawalBTCDestination = null OR $.ActiveWithdrawalBTCDestination = '')"
                    + " AND ($.FrostPubkeyPackage = null OR $.FrostPubkeyPackage = '')"
                    + " AND ($.CreateTxHash = null OR $.CreateTxHash = '')",
                    new BsonValue(smartContractUID), new BsonValue(VBTCWithdrawalStatus.None.ToString()), new BsonValue((int)VBTCWithdrawalStatus.None)) > 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.DeleteContractIfItHoldsNoNodeData()");
                return false;
            }
        }

        /// <summary>
        /// A vault's validator list as a record keeps it: each name once, in the order the contract names them, and at most as many
        /// as a key ceremony can have (FrostDkgAttestation.MaxParticipants). The chain compares the list with the ceremony's
        /// participants after dropping repeats (FrostDkgAttestation.Canonical), so an honest list is kept exactly as it is, and
        /// one padded with repeated names cannot make the record any larger than its ceremony. A list that repeats a name is kept
        /// in the canonical order, as the signers read such a list (FrostMPCService.ResolveAggregationOrder).
        /// The record keeps no key ceremony proof either: no code reads it from the record, and where it is shown
        /// (GetContractDetails) it is read from the chain's vault. A record an earlier build wrote with a proof, or with a list
        /// that repeats names, is brought to this form by the start's backfill (<see cref="KeepBounded"/>).
        /// </summary>
        internal static List<string> RecordedValidators(List<string>? validators)
        {
            var named = (validators ?? new List<string>()).Where(a => !string.IsNullOrEmpty(a) && a.Length <= MaxRecordedText).ToList();
            var once = named.Distinct(StringComparer.Ordinal).ToList();
            if (once.Count != named.Count)
                once = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Canonical(once);
            return once.Take(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants).ToList();
        }

        /// <summary>
        /// The longest address, key or validator name a record keeps (characters). A vault's own are far shorter: a VFX address is
        /// 34 characters, a Taproot address 62, a group key 64 or 66 hex digits; a validator's name is an eligible validator's
        /// address (FrostDkgAttestation). So with RecordedValidators every text a record takes from a vault's code has a bound,
        /// a few kilobytes in all and at most about 64 KB, whatever the code computes.
        /// </summary>
        internal const int MaxRecordedText = 128;

        /// <summary>A vault's address or key as a record keeps it: one longer than <see cref="MaxRecordedText"/> names nothing, and is not kept.</summary>
        internal static string? RecordedText(string? text) => text is { Length: > MaxRecordedText } ? null : text;

        /// <summary>
        /// The linked contract's id as a record keeps it: one longer than any id the chain can hold a contract under
        /// (SmartContractData.MaxChainIdBytes) names no contract, and is not kept. Vault creation refuses such an id from
        /// Globals.ContractTextBoundHeight; one made before it would otherwise sit in the record whole, loaded at every start.
        /// </summary>
        internal static string? RecordedLinkedId(string? linked) =>
            linked != null && !SmartContractMain.SmartContractData.IdTheChainCanHold(linked) ? null : linked;

        /// <summary>Whether a record is already in the form a record keeps (no proof, each name once, bounded texts, its owner too).</summary>
        internal static bool IsBounded(VBTCContractV2 record) =>
            VaultFieldsBounded(record) && RecordedText(record.OwnerAddress) == record.OwnerAddress;

        private static bool VaultFieldsBounded(VBTCContractV2 record) =>
            string.IsNullOrEmpty(record.DKGProof)
            && (record.ValidatorAddressesSnapshot ?? new List<string>()).SequenceEqual(RecordedValidators(record.ValidatorAddressesSnapshot), StringComparer.Ordinal)
            && RecordedText(record.DepositAddress) == record.DepositAddress
            && RecordedText(record.FrostGroupPublicKey) == record.FrostGroupPublicKey
            && RecordedLinkedId(record.LinkedContractUID) == record.LinkedContractUID;

        /// <summary>
        /// Brings a record an earlier build wrote to the form a record keeps (<see cref="IsBounded"/>), from its own fields: its proof
        /// goes, its list keeps each name once. A record of a vault this node made is brought to it too, since nothing of its key
        /// changes. The vault's fields it writes back are written by nothing else but the backfill that calls it (and a record's
        /// first insert). Its owner, which a transfer of the vault changes, is not written back from this read: only an owner
        /// longer than any address at the moment of the write is replaced, by <paramref name="chainOwner"/> (the state's owner).
        /// Whether it was written.
        /// </summary>
        internal static bool KeepBounded(VBTCContractV2 record, string? chainOwner)
        {
            var vault = !VaultFieldsBounded(record) && SetVaultFieldsFrom(record.SmartContractUID, new TokenizationV2Feature
            {
                DepositAddress = record.DepositAddress, ValidatorAddressesSnapshot = record.ValidatorAddressesSnapshot,
                FrostGroupPublicKey = record.FrostGroupPublicKey, RequiredThreshold = record.RequiredThreshold, ProofBlockHeight = record.ProofBlockHeight,
                IsS3C = record.IsS3C, LinkedContractUID = record.LinkedContractUID,
            }, ownRecordToo: true);
            var owner = RecordedText(chainOwner);
            var uid = record.SmartContractUID;
            var ownerWritten = false;
            try
            {
                ownerWritten = UpdateFields(x => new VBTCContractV2 { OwnerAddress = owner },
                    x => x.SmartContractUID == uid && x.OwnerAddress != null && x.OwnerAddress.Length > MaxRecordedText) > 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.KeepBounded()");
            }
            return vault || ownerWritten;
        }

        /// <summary>
        /// Writes the owner of a vault to its record, that field only, where the record names another: for a block that changed the owner,
        /// after its write to the state. Whether it was written. A fault of the store is the caller's.
        /// </summary>
        internal static bool SetOwner(string smartContractUID, string? owner)
        {
            if (RecordedText(owner) is not { } now || GetContract(smartContractUID) is not { } record || record.OwnerAddress == now) return false;
            return UpdateFields(x => new VBTCContractV2 { OwnerAddress = now }, x => x.SmartContractUID == smartContractUID) > 0;
        }

        /// <summary>
        /// Brings a record made or kept from an earlier read to the owner the state has. A block writes the state first and then the record
        /// (<see cref="SetOwner"/>), so whichever of the two comes last finds the other: it is asked again until nothing was left to write.
        /// The record of a vault this node made or expects (as <see cref="SetVaultFieldsFrom"/> says) is left as it is.
        /// </summary>
        internal static void FollowChainOwner(string smartContractUID)
        {
            try
            {
                while (GetContract(smartContractUID) is { } record && string.IsNullOrEmpty(record.CreateTxHash) && string.IsNullOrEmpty(record.FrostPubkeyPackage)
                    && SetOwner(smartContractUID, SmartContractStateTrei.GetSmartContractHeader(smartContractUID)?.OwnerAddress)) { }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.FollowChainOwner()");
            }
        }

        // A local operation can finish after a transfer or a block's withdrawal update.
        // Persist only the fields that operation owns and only on the record it read.
        internal static void SaveValidatorActivity(VBTCContractV2 record)
        {
            var height = record.LastValidatorActivityBlock;
            SaveLocalFields(record, x => new VBTCContractV2 { LastValidatorActivityBlock = height });
        }

        internal static void SaveCompanionTaken(VBTCContractV2 record) =>
            SaveLocalFields(record, x => new VBTCContractV2 { TakenByAnotherVault = true });

        internal static void SavePublicPackage(VBTCContractV2 record)
        {
            var package = record.FrostPubkeyPackage;
            SaveLocalFields(record, x => new VBTCContractV2 { FrostPubkeyPackage = package });
        }

        internal static void SaveCreation(VBTCContractV2 record)
        {
            var (hash, time) = (record.CreateTxHash, record.CreateTxTimestamp);
            SaveLocalFields(record, x => new VBTCContractV2 { CreateTxHash = hash, CreateTxTimestamp = time });
        }

        private static void SaveLocalFields(VBTCContractV2 record,
            System.Linq.Expressions.Expression<Func<VBTCContractV2, VBTCContractV2>> fields)
        {
            try
            {
                var (id, uid) = (record.Id, record.SmartContractUID);
                UpdateFields(fields, x => x.Id == id && x.SmartContractUID == uid);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.SaveLocalFields()");
            }
        }

        /// <summary>The one partial update of records: the fields <paramref name="set"/> names, where <paramref name="where"/> holds as the store writes.</summary>
        private static int UpdateFields(System.Linq.Expressions.Expression<Func<VBTCContractV2, VBTCContractV2>> set, System.Linq.Expressions.Expression<Func<VBTCContractV2, bool>> where) =>
            GetDb().UpdateManySafe(set, where);

        /// <summary>
        /// Writes what a vault says of itself (deposit address, validators, FROST group key, threshold, S3C setting, linked
        /// contract) over those fields of its record, in place and in the form a record keeps them (no proof; see
        /// <see cref="RecordedValidators"/>): nothing else of the record changes, so a withdrawal saved meanwhile stays. Never over
        /// a record of a vault this node made or expects (its creating transaction or its FROST package is there), unless
        /// <paramref name="ownRecordToo"/> (<see cref="KeepBounded"/>, which writes the record's own fields): its key is what this
        /// node expects the chain's to be, and is compared with it. The condition and the write are one update of the store.
        /// Whether a record was written.
        /// </summary>
        public static bool SetVaultFieldsFrom(string smartContractUID, TokenizationV2Feature vault, bool ownRecordToo = false)
        {
            try
            {
                var snapshot = RecordedValidators(vault.ValidatorAddressesSnapshot);
                System.Linq.Expressions.Expression<Func<VBTCContractV2, bool>> which = ownRecordToo
                    ? x => x.SmartContractUID == smartContractUID
                    : x => x.SmartContractUID == smartContractUID
                        && (x.CreateTxHash == null || x.CreateTxHash == "")
                        && (x.FrostPubkeyPackage == null || x.FrostPubkeyPackage == "");
                return UpdateFields(x => new VBTCContractV2
                {
                    DepositAddress = RecordedText(vault.DepositAddress),
                    ValidatorAddressesSnapshot = snapshot,
                    FrostGroupPublicKey = RecordedText(vault.FrostGroupPublicKey),
                    RequiredThreshold = vault.RequiredThreshold,
                    DKGProof = null,
                    ProofBlockHeight = vault.ProofBlockHeight,
                    TotalRegisteredValidators = snapshot.Count,
                    IsS3C = vault.IsS3C,
                    LinkedContractUID = RecordedLinkedId(vault.LinkedContractUID),
                }, which) > 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.SetVaultFieldsFrom()");
                return false;
            }
        }

        public static void DeleteContract(string smartContractUID)
        {
            try
            {
                var contracts = GetDb();
                contracts.DeleteManySafe(x => x.SmartContractUID == smartContractUID);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.DeleteContract()");
            }
        }

        /// <summary>
        /// Deletes the local VBTCContractV2 + SmartContractMain records for a contract when NO
        /// local address retains any claim on it: not owner, not NextOwner, no positive ledger
        /// balance, and no in-flight reserve send TO a local address (that credit is deferred
        /// until unlock and nothing recreates local records at finalize). Same keep-conditions as
        /// the startup prune pass (StartupService.UpdateSCOwnership vBTC V2 pass), applied live
        /// after a transfer fully consumes this wallet's balance on a contract.
        /// Returns true when records were removed.
        /// </summary>
        public static bool PruneLocalRecordsIfNoClaim(string scUID)
        {
            try
            {
                if (GetContract(scUID) == null || HasLocalClaim(scUID) != false)
                    return false;

                SmartContractMain.SmartContractData.DeleteSmartContract(scUID);
                DeleteContract(scUID);
                SCLogUtility.Log($"Pruned local vBTC V2 records — no local claim remains. SCUID: {scUID}", "VBTCContractV2.PruneLocalRecordsIfNoClaim()");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.PruneLocalRecordsIfNoClaim()");
                return false;
            }
        }

        /// <summary>
        /// Whether an address of this wallet has a claim on a contract: it owns it or is about to, holds a balance on its
        /// ledger, or is sent some by a reserve account's transfer that is not final yet. Null when the state has no such contract.
        /// </summary>
        internal static bool? HasLocalClaim(string scUID)
        {
            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scStateTreiRec == null)
                return null;

            var localAddrs = new HashSet<string>(AccountData.GetAccounts().FindAll().Select(x => x.Address));
            var rAccounts = ReserveAccount.GetReserveAccounts();
            if (rAccounts != null)
            {
                foreach (var r in rAccounts)
                    localAddrs.Add(r.Address);
            }

            if (scStateTreiRec.OwnerAddress != null && localAddrs.Contains(scStateTreiRec.OwnerAddress))
                return true;

            if (scStateTreiRec.NextOwner != null && localAddrs.Contains(scStateTreiRec.NextOwner))
                return true;

            if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scStateTreiRec)
                && localAddrs.Any(a => VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, a) > 0))
                return true;

            // Keep-reason: an in-flight reserve send TO a local address (pending reserve
            // transfers are always single-shape — xRBX cannot send multi).
            try
            {
                var rtxDb = ReserveTransactions.GetReserveTransactionsDb();
                if (rtxDb != null)
                {
                    var pendingInbound = rtxDb.Query().Where(x =>
                        x.TransactionType == TransactionType.VBTC_V2_TRANSFER &&
                        x.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList();
                    foreach (var prtx in pendingInbound)
                    {
                        if (prtx.ToAddress == null || !localAddrs.Contains(prtx.ToAddress) || string.IsNullOrEmpty(prtx.Data))
                            continue;
                        try
                        {
                            var pj = JObject.Parse(prtx.Data);
                            if (pj["ContractUID"]?.ToObject<string>() == scUID)
                                return true;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool HasActiveWithdrawal(string smartContractUID)
        {
            var contract = GetContract(smartContractUID);
            if (contract != null)
            {
                return contract.WithdrawalStatus == VBTCWithdrawalStatus.Requested || 
                       contract.WithdrawalStatus == VBTCWithdrawalStatus.Pending_BTC;
            }
            return false;
        }

        public static void UpdateContract(VBTCContractV2 contract)
        {
            try
            {
                var contracts = GetDb();
                contracts.UpdateSafe(contract);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.UpdateContract()");
            }
        }
        #endregion
    }

    public enum VBTCWithdrawalStatus
    {
        None,
        Requested,
        Pending_BTC,
        Completed,
        Cancelled,
        Cancellation_Requested  // FIND-018: Withdrawal has an active cancellation vote in progress
    }

    public class VBTCWithdrawalRecord
    {
        public string RequestTxHash { get; set; }
        public string CompletionTxHash { get; set; }
        public string BTCTxHash { get; set; }
        public decimal Amount { get; set; }
        public string Destination { get; set; }
        public long RequestBlock { get; set; }
        public long? CompletionBlock { get; set; }
        public VBTCWithdrawalStatus Status { get; set; }
    }

    public class VBTCWithdrawalHistory
    {
        public string RequestHash { get; set; }
        public string CompletionHash { get; set; }
        public string BTCTransactionHash { get; set; }
        public decimal Amount { get; set; }
        public string BTCDestination { get; set; }
        public long RequestTime { get; set; }
        public long CompletionTime { get; set; }
        public int FeeRate { get; set; }
    }
}
