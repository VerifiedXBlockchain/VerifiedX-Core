using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Globalization;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;

namespace VerifiedXCore.Data
{
    internal static class DbContext
    {
        static DbContext()
        {
            // Databases opened WITHOUT an explicit mapper (e.g. DB_Assets) use BsonMapper.Global.
            // Install the legacy type-name binder there so records written by pre-rename
            // (ReserveBlockCore) builds still deserialize. Deliberately NOT adding the
            // DateTime/DateTimeOffset RegisterType handlers to Global — most databases rely on
            // LiteDB's default DateTime handling and changing it would alter their on-disk format.
            BsonMapper.Global = new BsonMapper(null, LegacyTypeNameBinder.Instance);
            StringMapBson.Register(BsonMapper.Global);
        }

        /// <summary>Mapper for the DBs that need ISO-8601 DateTime round-tripping; includes the legacy type-name binder.</summary>
        internal static BsonMapper CreateDbMapper()
        {
            var mapper = new BsonMapper(null, LegacyTypeNameBinder.Instance);
            StringMapBson.Register(mapper);
            // Text is stored as given. The mapper's default trims it, and a transaction's hash covers its Data verbatim: a
            // block whose Data ended in a space was valid as received and failed its hash as read back and served.
            mapper.TrimWhitespace = false;
            mapper.RegisterType<DateTime>(
                value => value.ToString("o", CultureInfo.InvariantCulture),
                bson => DateTime.ParseExact(bson, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            mapper.RegisterType<DateTimeOffset>(
                value => value.ToString("o", CultureInfo.InvariantCulture),
                bson => DateTimeOffset.ParseExact(bson, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            return mapper;
        }

        public static LiteDatabase DB { set; get; }// stores blocks
        public static LiteDatabase DB_Blockchain { set; get; }// stores block size and current chain length
        public static LiteDatabase DB_Mempool { set; get; }// stores blocks
        public static LiteDatabase DB_Assets { set; get; }// stores Assets (Smart Contracts)       
        public static LiteDatabase DB_AssetQueue { set; get; }// stores Asset Queue      
        public static LiteDatabase DB_Wallet { set; get; } //stores wallet info
        public static LiteDatabase DB_HD_Wallet { set; get; } //stores HD wallet info
        public static LiteDatabase DB_Peers { set; get; } //stores peer info
        public static LiteDatabase DB_Banlist { set; get; } //stores banned peers 
        public static LiteDatabase DB_WorldStateTrei { get; set; } //stores blockchain world state trei
        public static LiteDatabase DB_AccountStateTrei { get; set; } //stores blockchain account state trei
        public static LiteDatabase DB_SmartContractStateTrei { set; get; }// stores SC Data
        public static LiteDatabase DB_DecShopStateTrei { set; get; }// stores decentralized shop data
        public static LiteDatabase DB_DST { set; get; }// stores decentralized shop data
        public static LiteDatabase DB_Beacon { get; set; }
        public static LiteDatabase DB_Config { get; set; }
        public static LiteDatabase DB_DNR { get; set; }
        public static LiteDatabase DB_Keystore { get; set; }
        public static LiteDatabase DB_TopicTrei { set; get; }
        public static LiteDatabase DB_Vote { set; get; }
        public static LiteDatabase DB_Settings { set; get; }
        public static LiteDatabase DB_Reserve { set; get; }
        public static LiteDatabase DB_Bitcoin { set; get; }
        public static LiteDatabase DB_TokenizedWithdrawals { set; get; }
        public static LiteDatabase DB_VBTCWithdrawalRequests { set; get; }
        public static LiteDatabase DB_vBTC { set; get; } // stores vBTC V2 data (validators, contracts, cancellations)
        public static LiteDatabase DB_Shares { set; get; }
        public static LiteDatabase DB_Privacy { set; get; }
        /// <summary>Bitcoin facts in consensus: attested headers, vault scripts, vault coins, signer sets. Chain-derived only; no secrets.</summary>
        public static LiteDatabase DB_BtcAttest { set; get; }
        public static LiteDatabase DB_Snapshot { set; get; } //rotating chain-state snapshots for fast fork/crash recovery


        //Database names
        public const string RSRV_DB_NAME = @"rsrvblkdata.db";
        public const string RSRV_DB_BLOCKCHAIN = @"rsrvblockchain.db";
        public const string RSRV_DB_MEMPOOL = @"rsrvmempooldata.db";
        public const string RSRV_DB_ASSETS = @"rsrvassetdata.db";
        public const string RSRV_DB_ASSET_QUEUE = @"rsrvassetqueue.db";
        public const string RSRV_DB_WALLET_NAME = @"rsrvwaldata.db";
        public const string RSRV_DB_HD_WALLET_NAME = @"rsrvhdwaldata.db";
        public const string RSRV_DB_BANLIST_NAME = @"rsrvbanldata.db";
        public const string RSRV_DB_PEERS_NAME = @"rsrvpeersdata.db";
        public const string RSRV_DB_WSTATE_TREI = @"rsrvwstatetrei.db";
        public const string RSRV_DB_ASTATE_TREI = @"rsrvastatetrei.db";
        public const string RSRV_DB_SCSTATE_TREI = @"rsrvscstatetrei.db";
        public const string RSRV_DB_DECSHOPSTATE_TREI = @"rsrvdecshopstatetrei.db";
        public const string RSRV_DB_DST = @"rsrvdst.db";
        public const string RSRV_DB_BEACON = @"rsrvbeacon.db";
        public const string RSRV_DB_CONFIG = @"rsrvconfig.db";
        public const string RSRV_DB_DNR = @"rsrvdnr.db";
        public const string RSRV_DB_KEYSTORE = @"rsrvkeystore.db";
        public const string RSRV_DB_TOPIC_TREI = @"rsrvtopictrei.db";
        public const string RSRV_DB_VOTE = @"rsrvvote.db";
        public const string RSRV_DB_SETTINGS = @"rsrvsettings.db";
        public const string RSRV_DB_RESERVE = @"rsrvreserve.db";
        public const string RSRV_DB_BITCOIN = @"rsrvbitcoin.db";
        public const string RSRV_DB_TOKENIZED_WITHDRAWALS = @"rsrvtokenizedwithdrawals.db";
        public const string RSRV_DB_VBTC_WITHDRAWAL_REQUESTS = @"rsrvvbtcwithdrawalrequests.db";
        public const string RSRV_DB_VBTC = @"rsrvvbtc.db";
        public const string RSRV_DB_SHARES = @"rsrvshares.db";
        public const string RSRV_DB_PRIVACY = @"DB_Privacy.db";
        public const string RSRV_DB_BTC_ATTEST = @"rsrvbtcattest.db";
        public const string RSRV_DB_SNAPSHOT = @"rsrvsnapshot.db";

        //Database tables
        public const string RSRV_BLOCKCHAIN = "rsrv_blockchain";
        public const string RSRV_BLOCKS = "rsrv_blocks";
        public const string RSRV_BLOCK_QUEUE = "rsrv_block_queue";
        public const string RSRV_TRANSACTION_POOL = "rsrv_transaction_pool";
        public const string RSRV_TRANSACTIONS = "rsrv_transactions";
        public const string RSRV_WALLET = "rsrv_wallet";
        public const string RSRV_HD_WALLET = "rsrv_hd_wallet";
        public const string RSRV_ACCOUNTS = "rsrv_account";
        public const string RSRV_ACCOUNT_KEYSTORE = "rsrv_account_keystore";
        public const string RSRV_RESERVE_ACCOUNTS = "rsrv_reserve_account";
        public const string RSRV_RESERVE_TRANSACTIONS = "rsrv_reserve_transactions";
        public const string RSRV_RESERVE_TRANSACTIONS_CALLED_BACK = "rsrv_rsrvtx_called_back";
        public const string RSRV_WALLET_SETTINGS = "rsrv_wallet_settings";
        public const string RSRV_BAN_LIST = "rsrv_ban_list";
        public const string RSRV_PEERS = "rsrv_peers";
        public const string RSRV_VALIDATORS = "rsrv_validators";
        public const string RSRV_ADJUDICATORS = "rsrv_adjudicators";
        public const string RSRV_WSTATE_TREI = "rsrv_wstate_trei";
        public const string RSRV_ASTATE_TREI = "rsrv_astate_trei";
        public const string RSRV_CONFIG = "rsrv_config";
        public const string RSRV_CONFIG_RULES = "rsrv_config_rules";
        public const string RSRV_ASSETS = "rsrv_assets";
        public const string RSRV_ASSET_QUEUE = "rsrv_asset_queue";
        public const string RSRV_SCSTATE_TREI = "rsrv_scstate_trei";
        public const string RSRV_BEACONS = "rsrv_beacons";
        public const string RSRV_BEACON_INFO = "rsrv_beacon_info";
        public const string RSRV_BEACON_DATA = "rsrv_beacon_data";
        public const string RSRV_BEACON_REF = "rsrv_beacon_ref";
        public const string RSRV_DNR = "rsrv_dnr";
        public const string RSRV_DECSHOP = "rsrv_decshop";
        public const string RSRV_DECSHOPSTATE_TREI = "rsrv_decshopstate_trei";
        public const string RSRV_KEYSTORE = "rsrv_keystore";
        public const string RSRV_SIGNER = "rsrv_signer";
        public const string RSRV_LOCAL_TIMES = "rsrv_local_time";
        public const string RSRV_TOPIC_TREI = "rsrv_topic_trei";
        public const string RSRV_VOTE = "rsrv_vote";
        public const string RSRV_TOKEN_VOTE = "rsrv_token_vote";

        /// <summary>
        /// Indexes the mempool where it lives (DB_Mempool). Its indexes were made on a collection of the same name in the main
        /// database, which nothing uses: every look-up in the mempool read all of it, on every node, after each block once per
        /// block transaction, on each admission and in each proposal (fifth review, round 35). Only bounded values: a
        /// transaction's hash (checked against its content) and sender (its signer), and its type.
        /// </summary>
        private static void EnsureMempoolIndexes()
        {
            var pool = DB_Mempool.GetCollection<Transaction>(RSRV_TRANSACTION_POOL);
            pool.EnsureIndexSafe(x => x.Hash, false);
            pool.EnsureIndexSafe(x => x.FromAddress, false);
            pool.EnsureIndexSafe(x => x.TransactionType, false);
        }

        /// <summary>
        /// The withdrawal-request indexes, made wherever the database is opened: at start, and when a chain-reference
        /// migration recreates it (without them the requests are read by scanning every row until the next start).
        /// </summary>
        private static void EnsureWithdrawalRequestIndexes(string caller)
        {
            var vbtcWithdrawalRequests = DB_VBTCWithdrawalRequests.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest>(RSRV_VBTC_WITHDRAWAL_REQUESTS);
            vbtcWithdrawalRequests.EnsureIndexSafe(x => x.TransactionHash);
            vbtcWithdrawalRequests.EnsureIndexSafe(x => x.RequestorAddress);
            // The contract UID as a request's transaction spelled it has no length before the path-audit rules: indexed
            // only up to 200 characters (round 34; a plain index made by round 33 is dropped).
            DropIndexOn(DB_VBTCWithdrawalRequests, RSRV_VBTC_WITHDRAWAL_REQUESTS, "$.SmartContractUID");
            try { vbtcWithdrawalRequests.EnsureIndex(VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.ShortUidIndexName, VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.ShortUidIndexExpression); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Withdrawal request contract index: {ex.Message}", caller); }
            // The owner's add-back reads a vault's Completed rows; its requested and cancelled rows are never deleted.
            try { vbtcWithdrawalRequests.EnsureIndex(VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.CompletedShortUidIndexName, VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.CompletedShortUidIndexExpression); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Withdrawal request completed index: {ex.Message}", caller); }
            // A request's UniqueId is looked up under its requester and contract; a requester's other rows are never deleted.
            try { VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EnsureKeyHashes(DB_VBTCWithdrawalRequests); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Withdrawal request key index: {ex.Message}", caller); }
            // Whether a Bitcoin transaction already completed a withdrawal is asked when another completion names it.
            try { vbtcWithdrawalRequests.EnsureIndex(VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.CompletedTxidIndexName, VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.CompletedTxidIndexExpression); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Withdrawal request Bitcoin transaction index: {ex.Message}", caller); }
            // And whether it paid a bridge exit: those records are in the same database.
            try { DB_VBTCWithdrawalRequests.GetCollection(VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.CollectionName).EnsureIndex(VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.PaidByIndexName, BsonExpression.Create(VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.PaidByIndexExpression)); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Bridge exit Bitcoin transaction index: {ex.Message}", caller); }
            // The bridge's records of a burn, in the same database: looked up by the burn's id, in whatever form it was written.
            VerifiedXCore.Bitcoin.Models.BridgeBurnIndex.Ensure(DB_VBTCWithdrawalRequests, caller);
        }

        /// <summary>Drops <paramref name="collection"/>'s index on <paramref name="expression"/>, if it has one (round 34).</summary>
        private static void DropIndexOn(LiteDatabase db, string collection, string expression)
        {
            try
            {
                var names = db.GetCollection("$indexes").Find(DbQuery.EQ("collection", collection))
                    .Where(d => d["expression"].AsString == expression).Select(d => d["name"].AsString).ToList();
                foreach (var name in names)
                    db.GetCollection(collection).DropIndex(name);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Dropping index {expression} on {collection}: {ex.Message}", "DbContext.DropIndexOn()"); }
        }
        public const string RSRV_SETTINGS = "rsrv_settings";
        public const string RSRV_MOTHER = "rsrv_mother";
        public const string RSRV_ADJ_BENCH = "rsrv_adj_bench";
        public const string RSRV_ADJ_BENCH_QUEUE = "rsrv_adj_bench_queue";
        public const string RSRV_BAD_TX = "rsrv_bad_tx";
        public const string RSRV_COLLECTION = "rsrv_collection";
        public const string RSRV_AUCTION = "rsrv_auction";
        public const string RSRV_BID = "rsrv_bid";
        public const string RSRV_LISTING = "rsrv_listing";
        public const string RSRV_CHAIN_SIZE = "rsrv_chain_size";
        public const string RSRV_BITCOIN = "rsrv_bitcoin";
        public const string RSRV_BITCOIN_UTXO = "rsrv_bitcoin_utxo";
        public const string RSRV_BITCOIN_TXS = "rsrv_bitcoin_txs";
        public const string RSRV_BITCOIN_ADNR = "rsrv_bitcoin_adnr";
        public const string RSRV_BITCOIN_TOKENS = "rsrv_bitcoin_tokens";
        public const string RSRV_TOKENIZED_WITHDRAWALS = "rsrv_tokenized_withdrawals";
        public const string RSRV_VBTC_WITHDRAWAL_REQUESTS = "rsrv_vbtc_withdrawal_requests";
        public const string RSRV_SHARES = "rsrv_shares";
        public const string RSRV_VBTC_V2_VALIDATORS = "rsrv_vbtc_v2_validators";
        public const string RSRV_VBTC_V2_CONTRACTS = "rsrv_vbtc_v2_contracts";
        public const string RSRV_VBTC_V2_LOCAL_CHECKS = "rsrv_vbtc_v2_local_checks"; // this node's own (Bitcoin.Services.LocalVaultCheck)
        public const string RSRV_VBTC_V2_CANCELLATIONS = "rsrv_vbtc_v2_cancellations";
        public const string RSRV_SNAPSHOT_MANIFEST = "snapshot_manifest";
        public const string RSRV_STATE_TOMBSTONES = "state_tombstones";
        public const string RSRV_RESERVE_STATUS_CHANGES = "reserve_status_changes";

        // The empty list is -1 in LiteDB's $database view. Page zero belongs
        // to the header. A store with that head needs attention before any
        // more pages can be allocated. Opening it must preserve existing rows.
        internal static string? FreePageWarning(string file, int head) => head == 0
            ? $"The free page list in {Path.GetFileName(file)} points to the header. Stop the node and keep the database, its log and all backups. Do not delete the files. Contact support for recovery before restarting."
            : null;

        // Finish recovery before even an index build can commit. After an interrupted
        // write the log can contain pages of an unfinished transaction whose number
        // the reopened engine may use again. Only committed pages belong in the file.
        internal static void CheckpointAtOpen(ILiteEngine engine, string file)
        {
            try { engine.Checkpoint(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not checkpoint {Path.GetFileName(file)} at startup. {ex.Message}", "DbContext.OpenEngine()");
            }
        }

        internal static LiteEngine OpenEngine(string file, int? reportedHeadForTests = null)
        {
            var engine = new LiteEngine(new EngineSettings { Filename = file });
            CheckpointAtOpen(engine, file);
            try
            {
                using var info = engine.Query("$database", new LiteDB.Query());
                if (!info.Read() || !info.Current["freeEmptyPageID"].IsInt32)
                    throw new InvalidDataException("The store did not report its first free page.");
                if (FreePageWarning(file, reportedHeadForTests ?? info.Current["freeEmptyPageID"].AsInt32) is { } warning)
                    ErrorLogUtility.LogError(warning, "DbContext.OpenEngine()");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not check the free page list in {Path.GetFileName(file)}. {ex.Message}", "DbContext.OpenEngine()");
            }
            return engine;
        }

        /// <summary>One of this node's stores, opened with the room in it shared out between requests and blocks (<see cref="StoreRoom"/>).</summary>
        private static LiteDatabase Open(string file, BsonMapper? mapper = null) =>
            Named(new(new StoreRoom(OpenEngine(file)), mapper), file);

        private static LiteDatabase OpenBlocks(string file, BsonMapper? mapper = null)
        {
            var blocks = new StoreRoom.CollectionRevision(RSRV_BLOCKS);
            var db = Named(new LiteDatabase(new StoreRoom(OpenEngine(file), blocks), mapper), file);
            P2P.BlockReplies.Watch(db, blocks);
            return db;
        }

        internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, StoreRoom.CollectionRevision> ReserveWrites = new();
        private static LiteDatabase OpenReserve(string file)
        {
            var writes = new StoreRoom.CollectionRevision(RSRV_RESERVE_TRANSACTIONS);
            var db = Named(new LiteDatabase(new StoreRoom(OpenEngine(file), writes)), file);
            ReserveWrites.Add(db, writes);
            return db;
        }

        private static LiteDatabase OpenAttestation(string file, BsonMapper mapper) =>
            Named(OpenAttestation(OpenEngine(file), mapper), file);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, string> FileNames = new();

        private static LiteDatabase Named(LiteDatabase db, string file)
        {
            FileNames.AddOrUpdate(db, Path.GetFileName(file));
            return db;
        }

        /// <summary>The name of the file a store was opened from, for a message that tells an operator which file to remove; else its name here.</summary>
        internal static string FileNameOf(LiteDatabase db) =>
            FileNames.TryGetValue(db, out var file) ? file : Stores().FirstOrDefault(s => ReferenceEquals(s.Db, db)).Name ?? "its store";

        internal static LiteDatabase OpenAttestation(ILiteEngine engine, BsonMapper mapper)
        {
            var writes = new StoreRoom.CollectionRevision(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts);
            var headers = new StoreRoom.CollectionRevision(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Headers, byId: true);
            var young = new StoreRoom.CollectionRevision(VerifiedXCore.Bitcoin.Attestation.BtcDepositMaturity.ReadByYoungSats);
            var withdrawals = new StoreRoom.CollectionRevision(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Withdrawals, byId: true);
            var db = new LiteDatabase(new StoreRoom(engine, writes, headers, young, withdrawals), mapper);
            VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.SignedWalk.Watch(db, withdrawals);
            VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyHolderIndex.Watch(db, writes);
            VerifiedXCore.Bitcoin.Attestation.AttestedHeaderTimes.Watch(db, headers);
            VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Watch(db, young);
            return db;
        }

        /// <summary>Whether the config database (which holds the signing record) was on disk when <see cref="Initialize"/> opened it.</summary>
        internal static bool ConfigExistedAtOpen { get; private set; }

        internal static void Initialize()
        {
            string path = GetPathUtility.GetDatabasePath();
            ConfigExistedAtOpen = File.Exists(path + RSRV_DB_CONFIG);

            var mapper = CreateDbMapper();

            DB = OpenBlocks(path + RSRV_DB_NAME, mapper);
            StopIf(Services.GenesisRules.StoreRefusal(allowEmpty: true), DB);
            DB_AccountStateTrei = Open(path + RSRV_DB_ASTATE_TREI);
            DB_SmartContractStateTrei = Open(path + RSRV_DB_SCSTATE_TREI);
            DB_BtcAttest = OpenAttestation(path + RSRV_DB_BTC_ATTEST, mapper);
            static void StopIf(string? why, params LiteDatabase[] opened)
            {
                if (why == null) return;
                foreach (var db in opened) db.Dispose();
                throw new Services.GenesisRules.WrongChainException(why);
            }
            DB_Mempool = Open(path + RSRV_DB_MEMPOOL, mapper);
            EnsureMempoolIndexes();
            DB_Assets = Open(path + RSRV_DB_ASSETS);
            DB_AssetQueue = Open(path + RSRV_DB_ASSET_QUEUE);
            DB_WorldStateTrei = Open(path + RSRV_DB_WSTATE_TREI);
            DB_Wallet = Open(path + RSRV_DB_WALLET_NAME);
            DB_HD_Wallet = Open(path + RSRV_DB_HD_WALLET_NAME);
            DB_Peers = Open(path + RSRV_DB_PEERS_NAME);
            DB_Banlist = Open(path + RSRV_DB_BANLIST_NAME);
            DB_Beacon = Open(path + RSRV_DB_BEACON);
            DB_DNR = Open(path + RSRV_DB_DNR);
            DB_DecShopStateTrei = Open(path + RSRV_DB_DECSHOPSTATE_TREI);
            DB_DST = Open(path + RSRV_DB_DST);
            DB_Keystore = Open(path + RSRV_DB_KEYSTORE);
            DB_TopicTrei = Open(path + RSRV_DB_TOPIC_TREI);
            DB_Vote = Open(path + RSRV_DB_VOTE);
            Vote.EnsureIndexes(DB_Vote);
            DB_Settings = Open(path + RSRV_DB_SETTINGS);
            DB_Reserve = OpenReserve(path + RSRV_DB_RESERVE);
            DB_Blockchain = Open(path + RSRV_DB_BLOCKCHAIN);
            DB_Bitcoin = Open(path + RSRV_DB_BITCOIN);
            DB_TokenizedWithdrawals = Open(path + RSRV_DB_TOKENIZED_WITHDRAWALS);
            DB_VBTCWithdrawalRequests = Open(path + RSRV_DB_VBTC_WITHDRAWAL_REQUESTS);
            DB_vBTC = Open(path + RSRV_DB_VBTC);
            VerifiedXCore.Bitcoin.Models.VBTCWithdrawalCancellation.EnsureIndexes(DB_vBTC);
            VerifiedXCore.Bitcoin.Models.BridgeLockRecord.EnsureIndexes(DB_vBTC);
            DB_Shares = Open(path + RSRV_DB_SHARES);
            DB_Privacy = Open(path + RSRV_DB_PRIVACY, mapper);
            DB_Snapshot = Open(path + RSRV_DB_SNAPSHOT, mapper);

            // Every store the state lies in is open. The state first: the other check notes the chain in the config database.
            if (ConfigExistedAtOpen) DB_Config = Open(path + RSRV_DB_CONFIG);
            StopIf(Services.GenesisRules.StateRefusal(), Stores().Select(s => s.Db).ToArray());
            if (ConfigExistedAtOpen) StopIf(Services.GenesisRules.ConfigRefusal(), Stores().Select(s => s.Db).ToArray());

            Services.StateSnapshotService.EnsureDeletionIndexes(DB_Snapshot);

            PrivacyDbContext.EnsurePrivacyIndexes(DB_Privacy);
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.EnsureIndexes(DB_BtcAttest);
            VerifiedXCore.Bitcoin.Attestation.FixedFigures.WorkOutAll(DB_BtcAttest); // whatever release wrote the rows last

            var blocks = DB.GetCollection<Block>(RSRV_BLOCKS);
            blocks.EnsureIndexSafe(x => x.Height);

            EnsureMempoolIndexes();

            var rsrvTransactions = DB_Reserve.GetCollection<ReserveTransactions>(RSRV_RESERVE_TRANSACTIONS);
            rsrvTransactions.EnsureIndexSafe(x => x.Hash);
            // Settlement reads the pending rows every block, Recover() and the pending vBTC total a sender's: both scanned
            // every row ever written (fifth review, round 28).
            rsrvTransactions.EnsureIndexSafe(x => x.ReserveTransactionStatus);
            rsrvTransactions.EnsureIndexSafe(x => x.FromAddress);
            // The snapshot reads the rows changed since a slot's height.
            rsrvTransactions.EnsureIndexSafe(x => x.LastModifiedHeight);
            try
            {
                rsrvTransactions.EnsureIndex(ReserveTransactions.DueIndexName, ReserveTransactions.DueIndexExpression); // round 34
                rsrvTransactions.EnsureIndex(ReserveTransactions.HandoverIndexName, ReserveTransactions.HandoverIndexExpression);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reserve due index: {ex.Message}", "DbContext.Initialize()"); }
            try { rsrvTransactions.EnsureIndex(ReserveTransactions.PendingTransferIndexName, ReserveTransactions.PendingTransferIndexExpression); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Pending vault transfer index: {ex.Message}", "DbContext.Initialize()"); }
            try { Services.ReserveSettlement.EnsureIndexes(rsrvTransactions); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reserve settlement indexes: {ex.Message}", "DbContext.Initialize()"); }
            // Withdrawal requests had no index: every request, settlement, owner balance and vault creation read every
            // request row ever stored, on every node, and the table only grows (fifth review, round 33). Readers keep the
            // order they read rows in before (by Id) wherever more than one can match.
            EnsureWithdrawalRequestIndexes("DbContext.Initialize()");
            // Token votes likewise: each vote cast read every vote ever cast in validation and again in apply, and a vote
            // costs one fee (round 33). Only fields whose every value is bounded are indexed: LiteDB refuses an index key
            // over 1,023 bytes and the write is lost, so a node with the index dropped a row a node without it kept (a
            // topic id had no length before the path-audit rules; round 34). The voter is the signer (NEW-04) and the
            // contract one that exists.
            var tokenVotes = DB_Wallet.GetCollection<TokenVote>(RSRV_TOKEN_VOTE);
            DropIndexOn(DB_Wallet, RSRV_TOKEN_VOTE, "$.TopicUID");
            tokenVotes.EnsureIndexSafe(x => x.Address);
            tokenVotes.EnsureIndexSafe(x => x.SmartContractUID);

            var transactions = DbContext.DB_Wallet.GetCollection<Transaction>(DbContext.RSRV_TRANSACTIONS);
            transactions.EnsureIndexSafe(x => x.Hash, false);
            transactions.EnsureIndexSafe(x => x.FromAddress, false);
            transactions.EnsureIndexSafe(x => x.ToAddress, false);
            // Every block reads the wallet's pending transactions; every transaction to a local address adds a row (a
            // validator's address is public, and a zero-amount transaction costs one fee): read whole each block (round 34).
            transactions.EnsureIndexSafe(x => x.TransactionStatus, false);

            try { SendRecord.EnsureIndexes(DB_Wallet); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Send record indexes: {ex.Message}", "DbContext.Initialize()"); }

            var aTrei = DbContext.DB_AccountStateTrei.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI);
            aTrei.EnsureIndexSafe(x => x.Key, false);
            aTrei.EnsureIndexSafe(x => x.LastModifiedHeight, false); //snapshot diff-copy queries

            var scTrei = DbContext.DB_SmartContractStateTrei.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI);
            scTrei.EnsureIndexSafe(x => x.LastModifiedHeight, false); //snapshot diff-copy queries
            // Every contract lookup is by its UID: without an index each one read every contract's document, a watched
            // vault's ledger (up to about 10 MB) among them (fourth review, round 7). Not unique: older states may hold a
            // UID twice; lookups take the oldest (lowest Id), as the scan did.
            scTrei.EnsureIndexSafe(x => x.SmartContractUID, false);
            DB_SmartContractStateTrei.GetCollection<RetiredContractUid>(RetiredContractUid.CollectionName).EnsureIndexSafe(x => x.SmartContractUID, false);
            // A moved ledger's entries: by contract (a vault's holders; matched exactly in code, as the index compares text
            // by the database's collation) and by height for the snapshot's diff copy. The id is a hash, so no key is long.
            var vaultLedger = DB_SmartContractStateTrei.GetCollection<VaultLedgerEntry>(VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.CollectionName);
            vaultLedger.EnsureIndexSafe(x => x.ContractUid, false);
            vaultLedger.EnsureIndexSafe(x => x.LastModifiedHeight, false);
            // What an address owns or holds is asked by anyone, for any address: read without every other contract and holder.
            try
            {
                // (Under these names an earlier build ordered texts of any characters: ChangeOrder.)
                scTrei.DropIndex("OwnerByChange");
                vaultLedger.DropIndex("HolderByChange");
                // (The same keys by a longer text: SmartContractStateTrei.NamedIndexExpression. A changed text is refused under the old name.)
                scTrei.DropIndex("NamedInLedger");
                scTrei.EnsureIndex(SmartContractStateTrei.OwnerIndexName, SmartContractStateTrei.OwnerIndexExpression);
                scTrei.EnsureIndex(SmartContractStateTrei.TokenOwnerIndexName, SmartContractStateTrei.TokenOwnerIndexExpression);
                scTrei.EnsureIndex(SmartContractStateTrei.LedgerIndexName, SmartContractStateTrei.LedgerIndexExpression);
                scTrei.EnsureIndex(SmartContractStateTrei.NamedIndexName, SmartContractStateTrei.NamedIndexExpression);
                vaultLedger.EnsureIndex(VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HolderIndexName, VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HolderIndexExpression);
                scTrei.EnsureIndex(SmartContractStateTrei.MinterIndexName, SmartContractStateTrei.MinterIndexExpression); // for a wallet's restore
                scTrei.EnsureIndex(SmartContractStateTrei.OwnerIdIndexName, SmartContractStateTrei.OwnerIdIndexExpression);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Contract owner and ledger holder indexes: {ex.Message}", "DbContext.Initialize()"); }
            try { StateData.EnsureRecoveryIndexes(DB_Reserve, DB_SmartContractStateTrei); } // what a reserve holds, in the order a recovery moves it
            catch (Exception ex) { ErrorLogUtility.LogError($"Reserve recovery indexes: {ex.Message}", "DbContext.Initialize()"); }
            try { RecoveryReceipt.EnsureIndexes(DB_Reserve); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Recovery receipt indexes: {ex.Message}", "DbContext.Initialize()"); }
            // The holder count's claims (Globals.VaultFiguresHeight): by height for the snapshot's diff copy and the rollback's check.
            DB_SmartContractStateTrei.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultClaims.ClaimRow>(VerifiedXCore.Bitcoin.Attestation.VaultClaims.CollectionName)
                .EnsureIndexSafe(x => x.LastModifiedHeight, false);
            // Not indexed by the owner or token owner as it is (ChangeOrder.IndexBy above bounds its keys): an owner change writes the text a transaction names (TokenContractOwnerChange
            // takes any string), LiteDB refuses an index key over 1,023 bytes and the write was lost on a node with the
            // index and kept on one without it (round 33 added them, round 34 drops them where a node built them).
            DropIndexOn(DbContext.DB_SmartContractStateTrei, RSRV_SCSTATE_TREI, "$.OwnerAddress");
            DropIndexOn(DbContext.DB_SmartContractStateTrei, RSRV_SCSTATE_TREI, "$.TokenDetails.ContractOwner");
            // Nor bridge locks by vault: before the path-audit rules a lock keeps the vault UID as its transaction spelled it
            // (found through the collation), so its length is not bounded, and the index was made on every read of the
            // store, which would then throw for good (round 33 added it; round 34). It was read only at a ledger's
            // compaction and a vault's creation.
            DropIndexOn(DB_VBTCWithdrawalRequests, VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.CollectionName, "$.SmartContractUID");
            // The bridge's rows by height, for the snapshot's diff copy.
            DB_VBTCWithdrawalRequests.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState>(VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.CollectionName).EnsureIndexSafe(x => x.LastModifiedHeight, false);
            DB_VBTCWithdrawalRequests.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState>(VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.CollectionName).EnsureIndexSafe(x => x.LastModifiedHeight, false);
            DB_VBTCWithdrawalRequests.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCBridgeConsumedBurn>(VerifiedXCore.Bitcoin.Models.VBTCBridgeConsumedBurn.CollectionName).EnsureIndexSafe(x => x.LastModifiedHeight, false);
            DB_VBTCWithdrawalRequests.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCBridgeRefundState>(VerifiedXCore.Bitcoin.Models.VBTCBridgeRefundState.CollectionName).EnsureIndexSafe(x => x.LastModifiedHeight, false);

            //var peers = DbContext.DB_Peers.GetCollection<Peers>(DbContext.RSRV_PEERS);
            //peers.EnsureIndex(x => x.PeerIP, true);

            DB_Assets.Pragma("UTC_DATE", true);
            DB_AssetQueue.Pragma("UTC_DATE", true);
            DB_SmartContractStateTrei.Pragma("UTC_DATE", true);
            DB_TopicTrei.Pragma("UTC_DATE", true);
            DB_Vote.Pragma("UTC_DATE", true);
            DB_DST.Pragma("UTC_DATE", true);

            MigrateLegacyAssetTypeNames();

            // One that was missing is made last. A start that ends before leaves none, and the next one still knows that what this node signed is lost.
            if (!ConfigExistedAtOpen)
            {
                DB_Config = Open(path + RSRV_DB_CONFIG);
                StopIf(Services.GenesisRules.ConfigRefusal(), Stores().Select(s => s.Db).ToArray());
            }
        }

        /// <summary>
        /// One-time cleanup: rewrites smart contract records whose embedded "_type" metadata still
        /// carries pre-rename "ReserveBlockCore" type names (readable only via LegacyTypeNameBinder)
        /// so they are re-persisted with current VerifiedXCore type names. Only touches records that
        /// actually contain legacy names, so subsequent boots migrate nothing. Per-record fault
        /// tolerant — a bad record logs and is skipped, never blocking startup.
        /// </summary>
        private static void MigrateLegacyAssetTypeNames()
        {
            try
            {
                var raw = DB_Assets.GetCollection(RSRV_ASSETS);
                var legacyIds = new List<BsonValue>();
                foreach (var doc in raw.FindAll())
                {
                    if (doc.ToString().Contains("ReserveBlockCore"))
                        legacyIds.Add(doc["_id"]);
                }

                if (!legacyIds.Any())
                    return;

                var scs = DB_Assets.GetCollection<Models.SmartContracts.SmartContractMain>(RSRV_ASSETS);
                int migrated = 0;
                foreach (var id in legacyIds)
                {
                    try
                    {
                        var sc = scs.FindById(id);  // deserializes via LegacyTypeNameBinder
                        if (sc != null && scs.Update(sc))  // re-persists with current type names
                            migrated++;
                    }
                    catch (Exception recEx)
                    {
                        ErrorLogUtility.LogError($"VBTC-TRACE [8-TypeMigrate]: failed to migrate record {id}: {recEx.Message}", "DbContext.MigrateLegacyAssetTypeNames()");
                    }
                }

                SCLogUtility.Log($"VBTC-TRACE [8-TypeMigrate]: rewrote {migrated}/{legacyIds.Count} smart contract records from legacy ReserveBlockCore type names.", "DbContext.MigrateLegacyAssetTypeNames()");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"VBTC-TRACE [8-TypeMigrate]: migration pass failed: {ex.Message}", "DbContext.MigrateLegacyAssetTypeNames()");
            }
        }

        public static void BeginTrans()
        {                    
            DB.BeginTrans();
            //DB_Mempool.BeginTrans();
            //DB_Assets.BeginTrans();
            //DB_AssetQueue.BeginTrans();
            DB_Wallet.BeginTrans();
            DB_HD_Wallet.BeginTrans();
            DB_Peers.BeginTrans();
            DB_Banlist.BeginTrans();
            DB_WorldStateTrei.BeginTrans();
            DB_AccountStateTrei.BeginTrans();
            //DB_Reserve.BeginTrans();
            DB_SmartContractStateTrei.BeginTrans();
            //DB_DST.BeginTrans();
            DB_DecShopStateTrei.BeginTrans();
            //DB_Beacon.BeginTrans();
            //DB_Config.BeginTrans();
            DB_DNR.BeginTrans();
            //DB_Keystore.BeginTrans();
            DB_TopicTrei.BeginTrans();
            DB_Vote.BeginTrans();
            //DB_Settings.BeginTrans();
        }
        public static void Commit()
        {
            bool isStateUpdating = Globals.TreisUpdating;
            if (isStateUpdating)
            {
                ErrorLogUtility.LogError("Commit failed to happen!", "DbContext.Commit()");
            }

            DB.Commit();
            DB_Mempool.Commit();
            DB_Assets.Commit();
            DB_AssetQueue.Commit();
            DB_Wallet.Commit();
            DB_HD_Wallet.Commit();
            DB_Peers.Commit();
            DB_Banlist.Commit();
            DB_WorldStateTrei.Commit();
            DB_AccountStateTrei.Commit();
            DB_SmartContractStateTrei.Commit();
            DB_DST.Commit();
            DB_DecShopStateTrei.Commit();
            DB_Beacon.Commit();
            DB_Config.Commit();
            DB_DNR.Commit();
            DB_Keystore.Commit();
            DB_TopicTrei.Commit();
            DB_Vote.Commit();
            DB_Settings.Commit();
            DB_Reserve.Commit();
            DB_Blockchain.Commit();
            DB_Bitcoin.Commit();
            DB_TokenizedWithdrawals.Commit();
            DB_VBTCWithdrawalRequests.Commit();
            DB_vBTC.Commit();
            DB_Shares.Commit();
            DB_Privacy.Commit();
            DB_BtcAttest.Commit();
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.NoteCommitted(); // what a check of transactions kept of vault keys is read again
            VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Committed(); // and what admissions kept of a vault's figures (genesis and the start; an ordinary block does not commit here)
        }

        public static void Rollback(string location = "", string message = "")
        {
            bool isStateUpdating = Globals.TreisUpdating;

            // In-memory diagnostic ring (exposed via valapi GetRejectionLog) — the errorlog file
            // stops writing at 100MB and is not remotely readable, so this is the only reliable
            // way to see WHY a validation failed without SSH access.
            location = Services.BlockDiagnostics.Quoted(location);
            message = Services.BlockDiagnostics.Quoted(message);
            Services.BlockDiagnostics.RecordRollback(location, message);

            if(isStateUpdating)
            {
                ErrorLogUtility.LogError($"Rollback Has Occurred during Trei Update! Message: {message}", location);
            }
            else
            {
                ErrorLogUtility.LogError($"Rollback Has Occurred! Message: {message}", location);
            }
            

            DB.Rollback();
            //DB_Mempool.Rollback();
            //DB_Assets.Rollback();
            //DB_AssetQueue.Rollback();
            DB_Wallet.Rollback();
            DB_HD_Wallet.Rollback();
            DB_Peers.Rollback();
            DB_Banlist.Rollback();
            DB_WorldStateTrei.Rollback();
            DB_AccountStateTrei.Rollback();
            DB_SmartContractStateTrei.Rollback();
            //DB_DST.Rollback();
            DB_DecShopStateTrei.Rollback();
            //DB_Beacon.Rollback();
            //DB_Config.Rollback();
            DB_DNR.Rollback();
            //DB_Keystore.Rollback();
            DB_TopicTrei.Rollback();
            DB_Vote.Rollback();
            //DB_Settings.Rollback();
            DB_Reserve.Rollback();
            DB_Privacy.Rollback();
            var takenBack = DB_BtcAttest.Rollback();
            if (takenBack) VerifiedXCore.Bitcoin.Attestation.KeptFixedRows.RolledBack();
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.NoteScriptsWritten(nothingTakenBack: !takenBack); // vault key rows written in the rolled-back writes are gone
            VerifiedXCore.Bitcoin.Attestation.GiveBackLocks.Forget(); // and locks, exits and their parts
            VerifiedXCore.Bitcoin.Attestation.BtcReportSignatures.ForgetSignerSets(); // so is a signer set written in them
        }

        public static void DeleteCorruptDb()
        {
            string path = GetPathUtility.GetDatabasePath();

            DB.Dispose();

            File.Delete(path + RSRV_DB_NAME);

            DB = OpenBlocks(path + RSRV_DB_NAME);

        }

        public static void MigrateDbNewChainRef()
        {
            string path = GetPathUtility.GetDatabasePath();

            DB.Commit();
            DB_Mempool.Commit();
            DB_Assets.Commit();
            DB_AssetQueue.Commit();
            DB_Wallet.Commit();
            DB_HD_Wallet.Commit();
            DB_Peers.Commit();
            DB_Banlist.Commit();
            DB_WorldStateTrei.Commit();
            DB_AccountStateTrei.Commit();
            DB_SmartContractStateTrei.Commit();
            DB_DST.Commit();
            DB_DecShopStateTrei.Commit();
            DB_Beacon.Commit();
            DB_Config.Commit();
            DB_DNR.Commit();
            DB_Keystore.Commit();
            DB_TopicTrei.Commit();
            DB_Vote.Commit();
            DB_Settings.Commit();
            DB_Reserve.Commit();
            DB_Blockchain.Commit();
            DB_Bitcoin.Commit();
            DB_TokenizedWithdrawals.Commit();
            DB_VBTCWithdrawalRequests.Commit();
            DB_vBTC.Commit();
            DB_Shares.Commit();
            DB_Privacy.Commit();
            DB_BtcAttest.Commit();
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.NoteCommitted(); // what a check of transactions kept of vault keys is read again
            VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Committed(); // and what admissions kept of a vault's figures (genesis and the start; an ordinary block does not commit here)

            //dispose connection to DB
            CloseDB();

            try
            {
                if (File.Exists(path + RSRV_DB_WALLET_NAME.Replace("rsrvwaldata", "rsrvwaldata_bak")))
                {
                    File.Delete(path + RSRV_DB_WALLET_NAME.Replace("rsrvwaldata", "rsrvwaldata_bak"));
                    File.Move(path + RSRV_DB_WALLET_NAME, path + RSRV_DB_WALLET_NAME.Replace("rsrvwaldata", "rsrvwaldata_bak"));
                }
                else
                {
                    File.Move(path + RSRV_DB_WALLET_NAME, path + RSRV_DB_WALLET_NAME.Replace("rsrvwaldata", "rsrvwaldata_bak"));
                }
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError("Error making backup!", "DbContext.MigrateDbNewChainRef()");
            }



            File.Delete(path + RSRV_DB_NAME);
            File.Delete(path + RSRV_DB_MEMPOOL);
            File.Delete(path + RSRV_DB_WSTATE_TREI);
            File.Delete(path + RSRV_DB_ASTATE_TREI);
            File.Delete(path + RSRV_DB_WALLET_NAME);
            File.Delete(path + RSRV_DB_HD_WALLET_NAME);
            File.Delete(path + RSRV_DB_PEERS_NAME);
            File.Delete(path + RSRV_DB_BANLIST_NAME);
            File.Delete(path + RSRV_DB_CONFIG);
            File.Delete(path + RSRV_DB_ASSETS);
            File.Delete(path + RSRV_DB_ASSET_QUEUE);
            File.Delete(path + RSRV_DB_SCSTATE_TREI);
            File.Delete(path + RSRV_DB_BEACON);
            File.Delete(path + RSRV_DB_DNR);
            File.Delete(path + RSRV_DB_DST);
            File.Delete(path + RSRV_DB_DECSHOPSTATE_TREI);
            File.Delete(path + RSRV_DB_KEYSTORE);
            File.Delete(path + RSRV_DB_TOPIC_TREI);
            File.Delete(path + RSRV_DB_VOTE);
            File.Delete(path + RSRV_DB_SETTINGS);
            File.Delete(path + RSRV_DB_RESERVE);
            File.Delete(path + RSRV_DB_BLOCKCHAIN);
            File.Delete(path + RSRV_DB_BITCOIN);
            File.Delete(path + RSRV_DB_TOKENIZED_WITHDRAWALS);
            File.Delete(path + RSRV_DB_VBTC_WITHDRAWAL_REQUESTS);
            File.Delete(path + RSRV_DB_BTC_ATTEST);
            File.Delete(path + RSRV_DB_SNAPSHOT);

            // SECRET-BEARING FILES ARE NEVER DELETED — they hold local material that cannot be
            // rebuilt from any chain:
            //   rsrvvbtc.db    → FROST validator signing keys + peer key backups (guard real BTC)
            //   rsrvshares.db  → arbiter secret shares
            //   DB_Privacy.db  → ShieldedWallets viewing/spend keys
            // Their chain-derived collections are cleared below AFTER the databases reopen,
            // mirroring BlockRollbackUtility.WipeChainDerivedState's per-collection granularity.
            // (Belt-and-braces: keep a pre-migration copy alongside, like the wallet backup.)
            TryBackupSecretDbFile(path, RSRV_DB_VBTC);
            TryBackupSecretDbFile(path, RSRV_DB_SHARES);
            TryBackupSecretDbFile(path, RSRV_DB_PRIVACY);

            var mapper = CreateDbMapper();

            //recreate DBs
            DB = OpenBlocks(path + RSRV_DB_NAME, mapper);
            DB_Mempool = Open(path + RSRV_DB_MEMPOOL, mapper);
            EnsureMempoolIndexes();
            DB_Assets = Open(path + RSRV_DB_ASSETS);
            DB_AssetQueue = Open(path + RSRV_DB_ASSET_QUEUE);
            DB_WorldStateTrei = Open(path + RSRV_DB_WSTATE_TREI);
            DB_AccountStateTrei = Open(path + RSRV_DB_ASTATE_TREI);
            DB_SmartContractStateTrei = Open(path + RSRV_DB_SCSTATE_TREI);
            DB_Wallet = Open(path + RSRV_DB_WALLET_NAME);
            DB_HD_Wallet = Open(path + RSRV_DB_HD_WALLET_NAME);
            DB_Peers = Open(path + RSRV_DB_PEERS_NAME);
            DB_Banlist = Open(path + RSRV_DB_BANLIST_NAME);
            DB_Config = Open(path + RSRV_DB_CONFIG);
            DB_Beacon = Open(path + RSRV_DB_BEACON);
            DB_DNR = Open(path + RSRV_DB_DNR);
            DB_DST = Open(path + RSRV_DB_DST);
            DB_DecShopStateTrei = Open(path + RSRV_DB_DECSHOPSTATE_TREI);
            DB_Keystore = Open(path + RSRV_DB_KEYSTORE);
            DB_TopicTrei = Open(path + RSRV_DB_TOPIC_TREI);
            DB_Vote = Open(path + RSRV_DB_VOTE);
            Vote.EnsureIndexes(DB_Vote);
            DB_Settings = Open(path + RSRV_DB_SETTINGS);
            DB_Reserve = OpenReserve(path + RSRV_DB_RESERVE);
            DB_Blockchain = Open(path + RSRV_DB_BLOCKCHAIN);
            DB_Bitcoin = Open(path + RSRV_DB_BITCOIN);
            DB_TokenizedWithdrawals = Open(path + RSRV_DB_TOKENIZED_WITHDRAWALS);
            DB_VBTCWithdrawalRequests = Open(path + RSRV_DB_VBTC_WITHDRAWAL_REQUESTS);
            EnsureWithdrawalRequestIndexes("DbContext.MigrateDbNewChainRef()");
            DB_vBTC = Open(path + RSRV_DB_VBTC);
            VerifiedXCore.Bitcoin.Models.VBTCWithdrawalCancellation.EnsureIndexes(DB_vBTC);
            VerifiedXCore.Bitcoin.Models.BridgeLockRecord.EnsureIndexes(DB_vBTC);
            DB_Shares = Open(path + RSRV_DB_SHARES);
            DB_Privacy = Open(path + RSRV_DB_PRIVACY, mapper);
            DB_BtcAttest = OpenAttestation(path + RSRV_DB_BTC_ATTEST, mapper);
            DB_Snapshot = Open(path + RSRV_DB_SNAPSHOT, mapper);
            Services.StateSnapshotService.EnsureDeletionIndexes(DB_Snapshot);

            PrivacyDbContext.EnsurePrivacyIndexes(DB_Privacy);
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.EnsureIndexes(DB_BtcAttest);
            VerifiedXCore.Bitcoin.Attestation.FixedFigures.WorkOutAll(DB_BtcAttest); // whatever release wrote the rows last

            // The preserved secret-bearing files still contain OLD-chain consensus state — clear
            // only those collections (secrets stay): vBTC V2 contracts/cancellations/validators
            // and the shielded pool chain state. rsrvshares.db holds no chain-derived collections.
            try
            {
                DB_vBTC.GetCollection(RSRV_VBTC_V2_CONTRACTS).DeleteAll();
                DB_vBTC.GetCollection(RSRV_VBTC_V2_CANCELLATIONS).DeleteAll();
                DB_vBTC.GetCollection(RSRV_VBTC_V2_VALIDATORS).DeleteAll();

                DB_Privacy.GetCollection(PrivacyDbContext.PRIV_COMMITMENTS).DeleteAll();
                DB_Privacy.GetCollection(PrivacyDbContext.PRIV_NULLIFIERS).DeleteAll();
                DB_Privacy.GetCollection(PrivacyDbContext.PRIV_POOL_STATE).DeleteAll();
                DB_Privacy.GetCollection(PrivacyDbContext.PRIV_MERKLE_NODES).DeleteAll();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error clearing old-chain consensus collections during migration: {ex.Message}", "DbContext.MigrateDbNewChainRef()");
            }

            DB_Assets.Pragma("UTC_DATE", true);
            DB_AssetQueue.Pragma("UTC_DATE", true);
            DB_SmartContractStateTrei.Pragma("UTC_DATE", true);
            DB_TopicTrei.Pragma("UTC_DATE", true);
            DB_Vote.Pragma("UTC_DATE", true);
        }

        /// <summary>Copies a secret-bearing DB file to a timestamp-free "_premigration" sibling
        /// before a chain-ref migration touches it. Best-effort — failure is logged, never thrown.</summary>
        private static void TryBackupSecretDbFile(string path, string dbFileName)
        {
            try
            {
                var src = path + dbFileName;
                if (!File.Exists(src)) return;
                var bak = path + System.IO.Path.GetFileNameWithoutExtension(dbFileName) + "_premigration.db";
                File.Copy(src, bak, overwrite: true);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not back up {dbFileName} before migration: {ex.Message}", "DbContext.TryBackupSecretDbFile()");
            }
        }

        /// <summary>Every open store, by the name of its property here.</summary>
        internal static List<(string Name, LiteDatabase Db)> Stores() =>
            typeof(DbContext).GetProperties(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(p => p.PropertyType == typeof(LiteDatabase))
                .Select(p => (p.Name, Db: (LiteDatabase?)p.GetValue(null)))
                .Where(x => x.Db != null).Select(x => (x.Name, x.Db!)).ToList();

        /// <summary>
        /// Makes a write and puts it on disk before it returns. A commit only hands its pages to the store's log writer; a
        /// checkpoint returns once they are in the data file. Null when it went through, or why not.
        /// </summary>
        internal static string? SaveOnDisk(LiteDatabase db, Action write)
        {
            try
            {
                write();
                db.WaitForLog();
                db.Checkpoint();
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        public static void CloseDB()
        {
            Services.StateSnapshotService.StopRebuild(); // no background snapshot copy may read a store being closed
            VerifiedXCore.Bitcoin.Attestation.KeptPaymentsCache.ForgetAll(); // nothing kept of the stores being closed
            using var closing = DbBackgroundWork.BeginClose(); // nor any other background work (DbBackgroundWork) while the stores are disposed
            Services.StateTreiStatusService.NoteClosing(DB_AccountStateTrei);
            DB.Dispose();
            DB_Mempool.Dispose();
            DB_Wallet.Dispose();
            DB_HD_Wallet.Dispose();
            DB_Peers.Dispose();
            DB_Banlist.Dispose();
            DB_WorldStateTrei.Dispose();
            DB_AccountStateTrei.Dispose();
            DB_Config.Dispose();
            DB_Assets.Dispose();
            DB_AssetQueue.Dispose();
            DB_SmartContractStateTrei.Dispose();
            DB_Beacon.Dispose();
            DB_DNR.Dispose();
            DB_DST.Dispose();
            DB_DecShopStateTrei.Dispose();
            DB_Keystore.Dispose();
            DB_TopicTrei.Dispose();
            DB_Vote.Dispose();
            DB_Settings.Dispose();
            DB_Reserve.Dispose();
            DB_Blockchain.Dispose();
            DB_Bitcoin.Dispose();
            DB_TokenizedWithdrawals.Dispose();
            DB_VBTCWithdrawalRequests.Dispose();
            DB_vBTC.Dispose();
            DB_Shares.Dispose();
            DB_Privacy.Dispose();
            DB_BtcAttest.Dispose();
            DB_Snapshot.Dispose();
        }

        /// <summary>
        /// How long the checkpoint before a block waits for readers, over all stores together; the block lock is held meanwhile. Past
        /// it each store is tried once more, and a log left is moved after a later commit or by the request hold (StoreRoom.MoveLogIfFarPast).
        /// </summary>
        internal static TimeSpan CheckPointBeforeBlockWait = TimeSpan.FromMilliseconds(300);

        /// <summary>
        /// The checkpoint before every 150th block: each store's log is moved once no reader holds the store. It never waits for the
        /// store's exclusive lock, which would hold the store's new reads behind it, it waits for readers no longer than
        /// <see cref="CheckPointBeforeBlockWait"/> in all, and it stops once the node is on its way out.
        /// </summary>
        internal static async Task CheckPointBeforeBlockAsync()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (_, db) in Stores())
            {
                while (!Services.NodeShutdown.Stopping)
                {
                    // A snapshot's held read is not waited for: the store's commits are put on disk in its log, and its log is moved if it
                    // can be now. Never the store's own checkpoint, which waits for every reader once the held read has ended.
                    if (StoreRoom.EngineAtExit(db) is StoreRoom { HasHeldRead: true } room)
                    {
                        try
                        {
                            db.WaitForLog();
                            StoreRoom.MoveLogIfIdle(room);
                        }
                        catch (Exception) { } // as the checkpoint before: the next one, or the next start, moves it
                        break;
                    }
                    try { if (StoreRoom.MoveLogIfIdle(StoreRoom.EngineAtExit(db))) break; }
                    catch (Exception) { break; } // as the checkpoint before: the next one, or the next start, moves it
                    if (clock.Elapsed >= CheckPointBeforeBlockWait) break;
                    await Task.Delay(10);
                }
            }
        }

        public static async Task CheckPoint()
        {
            try
            {
                DB.Checkpoint();
            }
            catch { }
            try
            {
                DB_Mempool.Checkpoint();
            }
            catch { }
            try
            {
                DB_AccountStateTrei.Checkpoint();
            }
            catch { }
            try
            {
                DB_Banlist.Checkpoint();
            }
            catch { }
            try
            {
                DB_Peers.Checkpoint();
            }
            catch { }
            try
            {
                DB_Wallet.Checkpoint();
            }
            catch { }
            try
            {
                DB_WorldStateTrei.Checkpoint();
            }
            catch { }
            try
            {
                DB_Config.Checkpoint();
            }
            catch { }
            try
            {
                DB_Assets.Checkpoint();
            }
            catch { }
            try
            {
                DB_AssetQueue.Checkpoint();
            }
            catch { }
            try
            {
                DB_SmartContractStateTrei.Checkpoint();
            }
            catch { }
            try
            {
                DB_Beacon.Checkpoint();
            }
            catch { }
            try
            {
                DB_DNR.Checkpoint();
            }
            catch { }
            try
            {
                DB_DST.Checkpoint();
            }
            catch { }
            try
            {
                DB_DecShopStateTrei.Checkpoint();
            }
            catch { }
            try
            {
                DB_Keystore.Checkpoint();
            }
            catch { }
            try
            {
                DB_TopicTrei.Checkpoint();
            }
            catch { }
            try
            {
                DB_Vote.Checkpoint();
            }
            catch { }
            try
            {
                DB_Settings.Checkpoint();
            }
            catch { }
            try
            {
                DB_Reserve.Checkpoint();
            }
            catch { }
            try
            {
                DB_Blockchain.Checkpoint();
            }
            catch { }
            try
            {
                DB_Bitcoin.Checkpoint();
            }
            catch { }
            try
            {
                DB_TokenizedWithdrawals.Checkpoint();
            }
            catch { }
            try
            {
                DB_VBTCWithdrawalRequests.Checkpoint();
            }
            catch { }
            try
            {
                DB_vBTC.Checkpoint();
            }
            catch { }
            try
            {
                DB_Shares.Checkpoint();
            }
            catch { }
            try
            {
                DB_Privacy.Checkpoint();
            }
            catch { }
            try
            {
                DB_BtcAttest.Checkpoint();
            }
            catch { }
        }

    }
}
