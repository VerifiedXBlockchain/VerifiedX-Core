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

        /// <summary>The wallet's record of a contract, the first where it has several. Only that one is read whole: a record can be long (its withdrawals).</summary>
        public static VBTCContractV2? GetContract(string smartContractUID)
        {
            // A restore of the wallet's records can give the id just found to another vault's record: looked up again then.
            for (var looks = 0; looks < 3; looks++)
            {
                var first = StoreIdsOf(smartContractUID).Take(1).ToList();
                if (first.Count == 0) return null;
                var id = first[0];
                if (GetDb().Query().Where(x => x.Id == id && x.SmartContractUID == smartContractUID).FirstOrDefault() is { } record) return record;
            }
            return null;
        }

        /// <summary>
        /// The wallet's own record of a vault, to note in it what a block or a settlement being applied did: null when there is none, and
        /// when it is damaged, as the state is written in full without it (most nodes hold none). A read or a write of it that fails
        /// otherwise still counts (StateData.IsWalletRecordFault).
        /// </summary>
        internal static VBTCContractV2? GetContractToNote(string smartContractUID)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try { return GetContract(smartContractUID); }
            catch (Exception ex) when (StateData.IsRowUnreadable(ex))
            {
                ErrorLogUtility.LogError($"The wallet's record of vault {smartContractUID} could not be read, and is left as it is: {ex.Message}", "VBTCContractV2.GetContractToNote()");
                return null;
            }
        }

        /// <summary>Whether the wallet has a record of a contract; none is read whole.</summary>
        private static bool HasRecord(string smartContractUID) => StoreIdsOf(smartContractUID).Any();

        /// <summary>
        /// The store ids of a contract's records, lowest first. The records have no index on the contract's id, so all are gone over: their ids
        /// alone, a page at a time, and no read is open while a caller has one. The store compares the ids, as in every other query of them.
        /// </summary>
        private static IEnumerable<long> StoreIdsOf(string smartContractUID) =>
            WalletRecordPage.Rows(GetDb(), BsonExpression.Create("{ _id, Its: $.SmartContractUID = @0 }", new BsonValue(smartContractUID)))
                .Where(r => r["Its"].AsBoolean && r["_id"].IsNumber).Select(r => r["_id"].AsInt64);

        /// <summary>
        /// A contract's records, for one write over all of them that reads no other: by the store ids they have now, and while they are still this
        /// contract's. <paramref name="and"/> says what else must hold (its values from @2 on). Null when there is none.
        /// </summary>
        private static BsonExpression? RecordsOf(string smartContractUID, string and = "", params BsonValue[] values)
        {
            var ids = new BsonArray(StoreIdsOf(smartContractUID).Select(id => new BsonValue(id)));
            return ids.Count == 0 ? null
                : BsonExpression.Create("$._id IN @0 AND $.SmartContractUID = @1" + and, new BsonValue[] { ids, new BsonValue(smartContractUID) }.Concat(values).ToArray());
        }

        /// <summary>
        /// The group key of every record, one record at a time and nothing else of it (null where it has none). Throws when a record that was
        /// there at the call is gone before it is read, for a key would be missing.
        /// </summary>
        internal static IEnumerable<string?> GroupKeys()
        {
            var records = GetDb();
            foreach (var id in WalletRecordPage.AllIds(records))
            {
                var row = records.Query().Where(DbQuery.EQ("_id", id)).Select("{ Key: $.FrostGroupPublicKey }").FirstOrDefault()
                    ?? throw new InvalidOperationException("The wallet's vault records changed while their keys were read.");
                yield return row["Key"].IsString ? RecordedText(row["Key"].AsString) : null;
            }
        }

        /// <summary>What a pass over the records reads of each: its store id and its contract's id, which is never loaded whole when it is longer than any the chain can hold.</summary>
        private static readonly BsonExpression IdsOnly = BsonExpression.Create(
            $"{{ _id, Uid: IIF(LENGTH($.SmartContractUID) > {SmartContractMain.SmartContractData.MaxChainIdBytes}, null, $.SmartContractUID)," +
            $" TooLong: LENGTH($.SmartContractUID) > {SmartContractMain.SmartContractData.MaxChainIdBytes} }}");

        private static (long Id, string? Uid, bool TooLong) IdsOf(BsonDocument row)
        {
            var uid = row["Uid"].IsString ? row["Uid"].AsString : null;
            var tooLong = (row["TooLong"].IsBoolean && row["TooLong"].AsBoolean) || (uid != null && !SmartContractMain.SmartContractData.IdTheChainCanHold(uid));
            return (row["_id"].IsNumber ? row["_id"].AsInt64 : 0, tooLong ? null : uid, tooLong);
        }

        /// <summary>The contracts' ids of a wallet collection's records, but for those too long for the chain, which are not loaded.</summary>
        internal static IEnumerable<string> UidsIn<T>(ILiteCollection<T> records) =>
            records.Query().Select(IdsOnly).ToEnumerable().Select(IdsOf).Where(r => r.Uid != null).Select(r => r.Uid!);

        /// <summary>
        /// The ids for startup and cleanup, a page at a time: each read is closed before a caller can delete a record or await work. A record an
        /// earlier build saved under an id no contract on the chain can have comes without that id (<c>Uid</c> is null and <c>TooLong</c> is set).
        /// The records there at the call, and none made after it: their store ids are taken then, for a restore puts records back under lower ones too.
        /// One stored under another kind of id than this build gives is left alone.
        /// </summary>
        internal static IEnumerable<(long Id, string? Uid, bool TooLong)> RecordIds()
        {
            if (DbContext.DB_vBTC?.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS) is not { } records) return Array.Empty<(long, string?, bool)>();
            return RecordIds(records, records.Query().Select("{ _id }").ToEnumerable().Select(r => r["_id"]).Where(id => id.IsNumber).Select(id => id.AsInt64).ToHashSet());
        }

        private static IEnumerable<(long Id, string? Uid, bool TooLong)> RecordIds(ILiteCollection<BsonDocument> records, HashSet<long> there)
        {
            long after = 0, last = there.Count == 0 ? 0 : there.Max();
            while (after < last)
            {
                var page = records.Query().Where(DbQuery.Between("_id", after + 1, last)).OrderBy("_id").Select(IdsOnly).Limit(WalletRecordPage.Size).ToList();
                if (page.Count == 0) yield break;
                foreach (var row in page)
                {
                    var ids = IdsOf(row);
                    after = ids.Id;
                    if (there.Contains(after)) yield return ids;
                }
            }
        }

        /// <summary>The contracts' ids alone, of the records whose id the chain can hold.</summary>
        internal static IEnumerable<string> ContractUids() => RecordIds().Where(r => r.Uid != null).Select(r => r.Uid!);

        /// <summary>The scan can outlive an ownership change. Write only the balance of the same deposit address.</summary>
        internal static void SaveScannedBalance(VBTCContractV2 record)
        {
            var (id, uid, deposit, balance) = (record.Id, record.SmartContractUID, record.DepositAddress, record.Balance);
            UpdateFields(x => new VBTCContractV2 { Balance = balance },
                x => x.Id == id && x.SmartContractUID == uid && x.DepositAddress == deposit);
        }

        internal static IEnumerable<VBTCContractV2> GetContractsByOwner(string ownerAddress) => GetContractsOf(new HashSet<string>(StringComparer.Ordinal) { ownerAddress });

        /// <summary>
        /// The records of these owners, one at a time. Whose it is is read first, so another's record that this build cannot read is passed over,
        /// and once more with the record, which can have gone to another owner in between.
        /// </summary>
        internal static IEnumerable<VBTCContractV2> GetContractsOf(IReadOnlySet<string> owners)
        {
            var contracts = GetDb();
            if (contracts == null) yield break;
            foreach (var id in WalletRecordPage.ScanIds(contracts))
            {
                var owner = contracts.Query().Where(x => x.Id == id).Select("{ OwnerAddress }").FirstOrDefault()?["OwnerAddress"];
                if (owner?.IsString == true && owners.Contains(owner.AsString)
                    && contracts.FindById(id) is { OwnerAddress: { } now } record && owners.Contains(now)) yield return record;
            }
        }

        public static void SaveContract(VBTCContractV2 contract)
        {
            try
            {
                var contracts = GetDb();

                if (!HasRecord(contract.SmartContractUID))
                {
                    contracts.InsertSafe(contract);
                }
                else
                {
                    WriteBack(contracts, contract);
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
                foreach (var row in WalletRecordPage.Rows(records, IdsOnly))
                {
                    if (!row["Uid"].IsString) continue; // nor is a record made under an id too long for the chain
                    if (putBack.Contains(row["_id"])) vaults.Add(row["Uid"].AsString);
                    else made.Add((row["_id"], row["Uid"].AsString));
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

            if (!HasRecord(scMain.SmartContractUID))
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
            // FIND-001 FIX: Check if contract already exists for this SmartContractUID (regardless of OwnerAddress)
            // Only ONE record should exist per SmartContractUID - the canonical contract record
            if (!HasRecord(scMain.SmartContractUID))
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
                var contract = GetContract(smartContractUID);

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
            if (GetContract(smartContractUID) is { } contract)
                UpdateWithdrawalStatus(contract, status, btcDestination, amount, requestHash, requestBlock);
        }

        /// <summary>
        /// The withdrawal fields of a record that still has the status and request it had when <paramref name="contract"/> was read: a request
        /// or a step that was stored since stays.
        /// </summary>
        internal static void UpdateWithdrawalStatus(VBTCContractV2 contract, VBTCWithdrawalStatus status,
            string? btcDestination = null, decimal? amount = null, string? requestHash = null, long? requestBlock = null)
        {
            try
            {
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
                var contract = GetContract(smartContractUID);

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
                return RecordsOf(smartContractUID,
                    " AND COUNT($.WithdrawalHistory[*]) = 0"
                    + " AND ($.WithdrawalStatus = null OR $.WithdrawalStatus = @2 OR $.WithdrawalStatus = @3)"
                    + " AND $.ActiveWithdrawalRequestHash = null AND $.ActiveWithdrawalAmount = null AND $.WithdrawalRequestBlock = null"
                    + " AND ($.ActiveWithdrawalBTCDestination = null OR $.ActiveWithdrawalBTCDestination = '')"
                    + " AND ($.FrostPubkeyPackage = null OR $.FrostPubkeyPackage = '')"
                    + " AND ($.CreateTxHash = null OR $.CreateTxHash = '')",
                    new BsonValue(VBTCWithdrawalStatus.None.ToString()), new BsonValue((int)VBTCWithdrawalStatus.None)) is { } these && GetDb().DeleteManySafe(these) > 0;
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
            string.IsNullOrEmpty(record.DKGProof)
            && RecordedText(record.OwnerAddress) == record.OwnerAddress
            && (record.ValidatorAddressesSnapshot ?? new List<string>()).SequenceEqual(RecordedValidators(record.ValidatorAddressesSnapshot), StringComparer.Ordinal)
            && RecordedText(record.DepositAddress) == record.DepositAddress
            && RecordedText(record.FrostGroupPublicKey) == record.FrostGroupPublicKey
            && RecordedLinkedId(record.LinkedContractUID) == record.LinkedContractUID;

        /// <summary>Test seam: runs with a record's contract id after the record is read and before what is over its bound is written.</summary>
        internal static Action<string>? BeforeBoundingForTests;

        /// <summary>
        /// Brings the record under the store id <paramref name="id"/>, written by an earlier build, to the form a record keeps
        /// (<see cref="IsBounded"/>): its proof goes, its list keeps each name once, and a text over its bound is not kept. A record of a
        /// vault this node made is brought to it too, mined or not, since nothing of its key changes. Each field over its bound is written
        /// alone, and only while the store still has it so: what a transfer or the backfill wrote since the read stays. An owner longer than
        /// any address is replaced by the contract's on the chain. Whether anything was written.
        /// </summary>
        internal static bool KeepBounded(long id) => Bound(id) == true;

        /// <summary><see cref="KeepBounded"/>: null when the record is in its form already, false when it could not be brought to it.</summary>
        private static bool? Bound(long id)
        {
            try
            {
                if (GetDb().FindById(id) is not { } record || IsBounded(record)) return null;
                BeforeBoundingForTests?.Invoke(record.SmartContractUID);
                const int most = MaxRecordedText;
                var uid = record.SmartContractUID; // a restore of the wallet's records can give the store id to another vault's
                var written = 0;
                if (!string.IsNullOrEmpty(record.DKGProof))
                    written += UpdateFields(x => new VBTCContractV2 { DKGProof = null }, x => x.Id == id && x.SmartContractUID == uid);
                if (record.OwnerAddress?.Length > most)
                {
                    var owner = RecordedText(SmartContractStateTrei.GetSmartContractHeader(record.SmartContractUID)?.OwnerAddress);
                    written += UpdateFields(x => new VBTCContractV2 { OwnerAddress = owner }, x => x.Id == id && x.SmartContractUID == uid && x.OwnerAddress != null && x.OwnerAddress.Length > most);
                }
                if (record.DepositAddress?.Length > most)
                    written += UpdateFields(x => new VBTCContractV2 { DepositAddress = null }, x => x.Id == id && x.SmartContractUID == uid && x.DepositAddress != null && x.DepositAddress.Length > most);
                if (record.FrostGroupPublicKey?.Length > most)
                    written += UpdateFields(x => new VBTCContractV2 { FrostGroupPublicKey = null }, x => x.Id == id && x.SmartContractUID == uid && x.FrostGroupPublicKey != null && x.FrostGroupPublicKey.Length > most);
                if (record.LinkedContractUID is { } linked && RecordedLinkedId(linked) == null)
                    written += UpdateFields(x => new VBTCContractV2 { LinkedContractUID = null }, x => x.Id == id && x.SmartContractUID == uid && x.LinkedContractUID == linked);
                var listed = record.ValidatorAddressesSnapshot;
                if (listed != null && RecordedValidators(listed) is var names && !listed.SequenceEqual(names, StringComparer.Ordinal))
                    written += UpdateFields(x => new VBTCContractV2 { ValidatorAddressesSnapshot = names, TotalRegisteredValidators = names.Count },
                        x => x.Id == id && x.SmartContractUID == uid && x.ValidatorAddressesSnapshot == listed);
                return written > 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.KeepBounded()");
                return false;
            }
        }

        /// <summary>
        /// Brings every record to the form a record keeps (<see cref="KeepBounded"/>), one read at a time, also one the chain has no contract for: an
        /// earlier build saved a record under the id the contract's code gave at that moment, not always the chain's, and it can be a vault made
        /// here whose creation is not mined yet. Only one under an id too long for any contract on the chain is removed. Whether all were found in
        /// their form, with nothing left to do.
        /// </summary>
        internal static bool KeepAllBounded()
        {
            var removed = 0;
            var all = true;
            foreach (var (id, _, tooLong) in RecordIds())
            {
                if (!tooLong) { all &= Bound(id) == null; continue; }
                all = false;
                if (GetDb().FindById(id)?.SmartContractUID is { } uid && !SmartContractMain.SmartContractData.IdTheChainCanHold(uid))
                {
                    DeleteRecord(id, uid);
                    removed++;
                }
            }
            if (removed > 0)
                SCLogUtility.Log($"Removed {removed} vault records kept under ids no contract on the chain can have.", "VBTCContractV2.KeepAllBounded()");
            return all;
        }

        /// <summary>
        /// Writes the owner of a vault to its record, that field only, where the record names another: for a block that changed the owner,
        /// after its write to the state. Whether it was written. A damaged record is left as it is (<see cref="GetContractToNote"/>); any other
        /// fault of the store is the caller's.
        /// </summary>
        internal static bool SetOwner(string smartContractUID, string? owner)
        {
            if (RecordedText(owner) is not { } now || GetContractToNote(smartContractUID) is not { } record || record.OwnerAddress == now) return false;
            var id = record.Id;
            return UpdateFields(x => new VBTCContractV2 { OwnerAddress = now }, x => x.Id == id && x.SmartContractUID == smartContractUID) > 0;
        }

        /// <summary>
        /// Brings a record made or kept from an earlier read to the owner the state has. A block writes the state first and then the record
        /// (<see cref="SetOwner"/>), so whichever of the two comes last finds the other: it is asked again until nothing was left to write.
        /// The record of a vault this node made or expects (as <see cref="SetVaultFieldsFrom"/> says) is left as it is.
        /// <paramref name="recordId"/>: its id in the store, for a caller that goes over the records, which then searches the store for none.
        /// </summary>
        internal static void FollowChainOwner(string smartContractUID, long? recordId = null)
        {
            bool Written()
            {
                var record = recordId is { } known ? GetDb().FindById(known) : GetContract(smartContractUID);
                if (record?.SmartContractUID != smartContractUID || !string.IsNullOrEmpty(record.CreateTxHash) || !string.IsNullOrEmpty(record.FrostPubkeyPackage)) return false;
                if (RecordedText(SmartContractStateTrei.GetSmartContractHeader(smartContractUID)?.OwnerAddress) is not { } now || record.OwnerAddress == now) return false;
                var id = record.Id;
                return UpdateFields(x => new VBTCContractV2 { OwnerAddress = now }, x => x.Id == id && x.SmartContractUID == smartContractUID) > 0;
            }
            try { while (Written()) { } }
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

        /// <summary>
        /// Marks a companion as another's, while the record still has the owner and the key it was compared with: one that was transferred since is
        /// its new owner's to use. Whether it was marked.
        /// </summary>
        internal static bool SaveCompanionTaken(VBTCContractV2 record)
        {
            try
            {
                var (id, uid, owner, key) = (record.Id, record.SmartContractUID, record.OwnerAddress, record.FrostGroupPublicKey);
                return UpdateFields(x => new VBTCContractV2 { TakenByAnotherVault = true },
                    x => x.Id == id && x.SmartContractUID == uid && x.OwnerAddress == owner && x.FrostGroupPublicKey == key) > 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.SaveCompanionTaken()");
                return false;
            }
        }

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
            UpdateFields(set, DbContext.DB_vBTC.Mapper.GetExpression(where));

        private static int UpdateFields(System.Linq.Expressions.Expression<Func<VBTCContractV2, VBTCContractV2>> set, BsonExpression where) =>
            GetDb().UpdateManySafe(DbContext.DB_vBTC.Mapper.GetExpression(set), where);

        /// <summary>
        /// Writes what a vault says of itself (deposit address, validators, FROST group key, threshold, S3C setting, linked
        /// contract) over those fields of its record, in place and in the form a record keeps them (no proof; see
        /// <see cref="RecordedValidators"/>): nothing else of the record changes, so a withdrawal saved meanwhile stays. Never over
        /// a record of a vault this node made or expects (its creating transaction or its FROST package is there): its key is what
        /// this node expects the chain's to be, and is compared with it. The condition and the write are one update of the store.
        /// Whether a record was written.
        /// </summary>
        public static bool SetVaultFieldsFrom(string smartContractUID, TokenizationV2Feature vault)
        {
            try
            {
                var snapshot = RecordedValidators(vault.ValidatorAddressesSnapshot);
                if (RecordsOf(smartContractUID, " AND ($.CreateTxHash = null OR $.CreateTxHash = '') AND ($.FrostPubkeyPackage = null OR $.FrostPubkeyPackage = '')") is not { } these) return false;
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
                }, these) > 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.SetVaultFieldsFrom()");
                return false;
            }
        }

        public static void DeleteContract(string smartContractUID) => DeleteRecords(() => RecordsOf(smartContractUID));

        /// <summary>Deletes the record under a store id while it is still this contract's: a restore of the wallet's records can give the id to another's.</summary>
        internal static void DeleteRecord(long id, string smartContractUID) =>
            DeleteRecords(() => BsonExpression.Create("$._id = @0 AND $.SmartContractUID = @1", id, smartContractUID));

        private static void DeleteRecords(Func<BsonExpression?> which)
        {
            try
            {
                if (which() is { } these) GetDb().DeleteManySafe(these);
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

        /// <summary>Writes a record as a whole, in its form: it can have been read before it was brought to it (<see cref="KeepBounded"/>).</summary>
        private static void WriteBack(ILiteCollection<VBTCContractV2> records, VBTCContractV2 record)
        {
            Cut(record);
            records.UpdateSafe(record);
        }

        /// <summary>Brings a record in memory to the form a record keeps (<see cref="IsBounded"/>). Whether it was not in it.</summary>
        private static bool Cut(VBTCContractV2 record)
        {
            if (IsBounded(record)) return false;
            record.DKGProof = null;
            if (RecordedText(record.OwnerAddress) != record.OwnerAddress)
                record.OwnerAddress = RecordedText(SmartContractStateTrei.GetSmartContractHeader(record.SmartContractUID)?.OwnerAddress);
            record.DepositAddress = RecordedText(record.DepositAddress);
            record.FrostGroupPublicKey = RecordedText(record.FrostGroupPublicKey);
            record.LinkedContractUID = RecordedLinkedId(record.LinkedContractUID);
            var names = RecordedValidators(record.ValidatorAddressesSnapshot);
            if (!names.SequenceEqual(record.ValidatorAddressesSnapshot ?? new List<string>(), StringComparer.Ordinal))
                (record.ValidatorAddressesSnapshot, record.TotalRegisteredValidators) = (names, names.Count);
            return true;
        }

        private static readonly string[] CutFields =
        {
            nameof(DKGProof), nameof(OwnerAddress), nameof(DepositAddress), nameof(FrostGroupPublicKey), nameof(LinkedContractUID),
            nameof(ValidatorAddressesSnapshot), nameof(TotalRegisteredValidators),
        };

        /// <summary>
        /// A record as a snapshot holds it, brought to the form a record keeps: only the fields that have a bound change. False for one under an id
        /// no contract on the chain can have, which is not kept. One that cannot be read as a record is left as it is: it never fails a restore.
        /// </summary>
        internal static bool CutStored(BsonDocument stored)
        {
            if (stored[nameof(SmartContractUID)] is { IsString: true } uid && !SmartContractMain.SmartContractData.IdTheChainCanHold(uid.AsString)) return false;
            try
            {
                var record = BsonMapper.Global.ToObject<VBTCContractV2>(stored);
                if (!Cut(record)) return true;
                var cut = BsonMapper.Global.ToDocument(record);
                foreach (var field in CutFields)
                    if (cut.TryGetValue(field, out var value)) stored[field] = value;
                    else stored.Remove(field);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCContractV2.CutStored()");
            }
            return true;
        }

        /// <summary>What happens on the node between a block's reading of a record and its writing of it, for tests.</summary>
        internal static Action<string>? BeforeNoteWrittenForTests;

        /// <summary>
        /// Writes what a block noted of a vault's withdrawals (the status, the active request, the history), those fields only: the owner, the
        /// balance or another field can have been written since <paramref name="contract"/> was read. One not in its form yet is written whole.
        /// </summary>
        public static void UpdateContract(VBTCContractV2 contract)
        {
            try
            {
                BeforeNoteWrittenForTests?.Invoke(contract.SmartContractUID);
                if (!IsBounded(contract)) { WriteBack(GetDb(), contract); return; }
                var (id, uid, status, history) = (contract.Id, contract.SmartContractUID, contract.WithdrawalStatus, contract.WithdrawalHistory);
                var (hash, amount, destination) = (contract.ActiveWithdrawalRequestHash, contract.ActiveWithdrawalAmount, contract.ActiveWithdrawalBTCDestination);
                var (rate, time) = (contract.ActiveWithdrawalFeeRate, contract.ActiveWithdrawalRequestTime);
                UpdateFields(x => new VBTCContractV2
                {
                    WithdrawalStatus = status,
                    ActiveWithdrawalRequestHash = hash,
                    ActiveWithdrawalAmount = amount,
                    ActiveWithdrawalBTCDestination = destination,
                    ActiveWithdrawalFeeRate = rate,
                    ActiveWithdrawalRequestTime = time,
                    WithdrawalHistory = history,
                }, x => x.Id == id && x.SmartContractUID == uid);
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
