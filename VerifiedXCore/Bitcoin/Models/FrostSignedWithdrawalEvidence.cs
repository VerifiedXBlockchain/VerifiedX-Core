using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Durable, validator-local record that THIS validator contributed a signature share to a
    /// Bitcoin transaction for a withdrawal (or bridge exit). The in-memory signing tracker expires
    /// after 24h and is lost on restart; a signed transaction never stops being broadcastable. This
    /// record backs two decisions: refusing to approve a cancellation for a withdrawal we already
    /// signed for, and refusing to sign a DIFFERENT transaction for the same withdrawal once the
    /// first one has confirmed on Bitcoin.
    /// </summary>
    public class FrostSignedWithdrawalEvidence
    {
        public long Id { get; set; }
        public string ScUID { get; set; } = string.Empty;
        /// <summary>
        /// The vault the UID belonged to when the record was written (null on a record from before the field, and for a
        /// vault the chain does not watch). A share signed under a later key of a vault is recorded under the key's own
        /// UID, and the chain can drop that key again: the record still names its vault.
        /// </summary>
        public string? VaultUID { get; set; }
        public string WithdrawalRequestHash { get; set; } = string.Empty;
        public string BtcTxId { get; set; } = string.Empty;
        public string OutpointsJson { get; set; } = "[]";
        public long Timestamp { get; set; }
        /// <summary>When this record was first written (kept when it is written again); 0 on a record from before the field.</summary>
        public long FirstSignedAt { get; set; }
        /// <summary>An operator confirmed that nothing signed for this withdrawal before exact spellings can still pay (see <see cref="NeedsOperatorRelease"/>).</summary>
        public bool OperatorReleased { get; set; }
        /// <summary>
        /// When this validator proved the transaction of this record can never confirm (one of its coins is spent by a
        /// confirmed transaction) and cleared its pin; 0 while it has not. The pin is not made again from this record after
        /// a restart: pins live in memory, and one made again was checked against Electrum every five minutes for nothing
        ///. The record itself is kept: it still answers for the signing.
        /// </summary>
        public long PinReleasedAt { get; set; }
        /// <summary>The transaction was signed on a chain this node has left since: the chain it went back to had not fixed it (<see cref="NoteLeftBehind"/>).</summary>
        public bool LeftBehind { get; set; }

        public const string CollectionName = "rsrv_frost_signed_evidence";

        private static ILiteCollection<FrostSignedWithdrawalEvidence>? Coll()
        {
            var db = DbContext.DB_vBTC;
            if (db == null) return null;
            var c = db.GetCollection<FrostSignedWithdrawalEvidence>(CollectionName);
            c.EnsureIndex(x => x.ScUID, false);
            c.EnsureIndex(x => x.WithdrawalRequestHash, false);
            c.EnsureIndex(x => x.VaultUID, false);
            c.EnsureIndex(x => x.BtcTxId, false);
            c.EnsureIndex("RequestInAnySpelling", SpellingIndexExpression);
            c.EnsureIndex("LeftChain", LeftChainIndexExpression);
            return c;
        }

        /// <summary>
        /// The index on a record's reference as any spelling of a withdrawal request's hash reads: without the spaces around it
        /// and in lower case. The records are kept for good, so a look-up that knows the hash goes by it (this, or the index on
        /// the hash as recorded, which LiteDB takes when it is the first of two conditions), never by the vault alone.
        /// </summary>
        internal const string SpellingIndexExpression = "LOWER(TRIM($.WithdrawalRequestHash))";

        public List<string> Outpoints
        {
            get { try { return JsonConvert.DeserializeObject<List<string>>(OutpointsJson) ?? new(); } catch { return new(); } }
        }

        /// <summary>
        /// The record of the transaction this validator signed last for a payment: under its reference as given, else under
        /// another spelling of it (<see cref="ForPayment"/>). Every transaction signed for it has its own record.
        /// </summary>
        public static FrostSignedWithdrawalEvidence? Get(string scUID, string withdrawalRequestHash)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawalRequestHash)) return null;
            try
            {
                return Latest(Coll()?.Find(x => x.WithdrawalRequestHash == withdrawalRequestHash && x.ScUID == scUID).ToList())
                       ?? Latest(ForPayment(scUID, withdrawalRequestHash));
            }
            catch { return null; }
        }

        private static FrostSignedWithdrawalEvidence? Latest(List<FrostSignedWithdrawalEvidence>? records) =>
            records?.OrderByDescending(r => r.Timestamp).ThenByDescending(r => r.Id).FirstOrDefault();

        /// <summary>
        /// Every record this validator holds for one payment of a vault: under the reference the chain names it by, and
        /// under any other spelling an earlier version signed it under (padded or in another case; for a bridge exit, a
        /// longer, shorter or 0x-prefixed burn hash). A record whose spelling could name this payment counts as one for it.
        /// </summary>
        /// <param name="throwIfUnreadable">
        /// Throw when the records cannot be read instead of answering "none", for a caller about to give a share: "none"
        /// from a failed read would let it sign a second transaction for a payment it signed for.
        /// </param>
        public static List<FrostSignedWithdrawalEvidence> ForPayment(string scUID, string reference, bool throwIfUnreadable = false)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(reference)) return new();
            try
            {
                var c = Coll();
                if (c == null)
                    return throwIfUnreadable ? throw new System.IO.IOException("the signing evidence store is not open") : new();
                // A share is recorded under the UID its signing was started with: the vault's for coins of its first key,
                // a later key's own for coins of that key. A payment of the vault is the same payment under each of them.
                // A record also names the vault its UID belonged to when it was written: a key the chain has dropped since
                // is no longer among the vault's keys, and its records are still the vault's.
                var uids = UidsOfVault(scUID);
                var vault = Attestation.BtcVaultKeys.VaultOf(scUID) ?? scUID;
                // The other spellings of a request's hash (64 hex digits) are its own in other letters or with spaces around it. A
                // bridge exit's differ in length too: its records are looked for among all of the vault's.
                var hash = reference.Trim();
                IEnumerable<FrostSignedWithdrawalEvidence> Of(string field, string uid) => c.Find(hash.Length == 64 && hash.All(Uri.IsHexDigit)
                    ? BsonExpression.Create($"{SpellingIndexExpression} = @0 AND $.{field} = @1", hash.ToLowerInvariant(), uid)
                    : DbQuery.EQ(field, uid));
                return uids.SelectMany(uid => Of(nameof(ScUID), uid)).Concat(Of(nameof(VaultUID), vault))
                    .Where(x => SamePayment(x.WithdrawalRequestHash, reference)).GroupBy(x => x.Id).Select(g => g.First()).ToList();
            }
            catch when (!throwIfUnreadable) { return new(); }
        }

        /// <summary>Every UID shares for a vault's payments are recorded under: the one given, its vault's, and each of the vault's keys'.</summary>
        internal static List<string> UidsOfVault(string scUID)
        {
            var uids = new List<string> { scUID };
            var vault = Attestation.BtcVaultKeys.VaultOf(scUID);
            if (vault == null) return uids; // not a vault the chain watches: it has the one UID
            if (!uids.Contains(vault, StringComparer.Ordinal)) uids.Add(vault);
            foreach (var key in Attestation.BtcAttestStore.ScriptRowsForVault(vault))
                if (Attestation.BtcVaultKeys.KeyUidOf(key) is var uid && !uids.Contains(uid, StringComparer.Ordinal)) uids.Add(uid);
            return uids;
        }

        /// <summary>
        /// Whether this validator gave a share for the withdrawal request with this transaction hash, on any of its vaults.
        /// Throws when the records cannot be read: "no" from a failed read would let a signed-for request go unheld.
        /// </summary>
        public static bool AnyFor(string withdrawalRequestHash)
        {
            if (string.IsNullOrEmpty(withdrawalRequestHash)) return false;
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            return c.Exists(x => x.WithdrawalRequestHash == withdrawalRequestHash);
        }

        /// <summary>Every record this validator holds under a withdrawal request's transaction hash, on any of its vaults.</summary>
        public static List<FrostSignedWithdrawalEvidence> AllFor(string withdrawalRequestHash)
        {
            if (string.IsNullOrEmpty(withdrawalRequestHash)) return new();
            try { return Coll()?.Find(x => x.WithdrawalRequestHash == withdrawalRequestHash).ToList() ?? new(); }
            catch { return new(); }
        }

        /// <summary>
        /// The Bitcoin transactions this validator holds a record of having signed for a withdrawal request on a vault. Throws when the
        /// records cannot be read, for a caller to whom "none" is a verdict.
        /// </summary>
        public static List<FrostSignedWithdrawalEvidence> SignedFor(string withdrawalRequestHash, string scUID)
        {
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            return c.Find(DbQuery.EQ(nameof(WithdrawalRequestHash), withdrawalRequestHash)).ToList().Where(e => e.IsOfVault(scUID)).ToList();
        }

        /// <summary>
        /// The withdrawal requests on a vault this validator gave its share of <paramref name="btcTxId"/> for, by their hashes as the
        /// chain spells them: an earlier version recorded one in the letters its caller used. Throws when the records cannot be read.
        /// </summary>
        public static List<string> RequestsSignedWith(string btcTxId, string scUID)
        {
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            return c.Find(DbQuery.EQ(nameof(BtcTxId), btcTxId.Trim().ToLowerInvariant())).ToList().Where(e => e.IsOfVault(scUID))
                .Select(e => e.WithdrawalRequestHash.ToLowerInvariant()).Distinct(StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToList();
        }

        /// <summary>The index on a record of a transaction signed on a chain this node has left, by its vault; null for every other.</summary>
        internal const string LeftChainIndexExpression = "IIF($.LeftBehind = true, $.VaultUID, null)";

        /// <summary>The records of a vault's transactions signed on a chain this node has left. Throws when they cannot be read.</summary>
        public static List<FrostSignedWithdrawalEvidence> LeftBehindOf(string vault)
        {
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            return c.Find(DbQuery.EQ(LeftChainIndexExpression, vault)).ToList().Where(e => e.LeftBehind && e.VaultUID == vault).ToList();
        }

        /// <summary>
        /// Marks the records written since <paramref name="since"/> of a transaction that <paramref name="isLeft"/> says the chain has not fixed: before a rewind the
        /// chain the node goes back to. Throws when the store cannot be read or written; a record of it that does not read is told and passed over.
        /// </summary>
        internal static void NoteLeftBehind(long since, Func<FrostSignedWithdrawalEvidence, bool> isLeft)
        {
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            var db = DbContext.DB_vBTC;
            FrostSignedWithdrawalEvidence? Read(BsonDocument stored)
            {
                try
                {
                    var record = db.Mapper.ToObject<FrostSignedWithdrawalEvidence>(stored);
                    if (record.LeftBehind || record.Timestamp < since || string.IsNullOrEmpty(record.BtcTxId)) return null;
                    record.VaultUID ??= Attestation.BtcVaultKeys.VaultOf(record.ScUID);
                    return string.IsNullOrEmpty(record.VaultUID) ? null : record; // not of a vault the chain watches
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"Signing record {stored["_id"]} does not read, so it is not marked: {ex.Message}", "FrostSignedWithdrawalEvidence.NoteLeftBehind()");
                    return null;
                }
            }
            foreach (var record in db.GetCollection(CollectionName).FindAll().Select(Read).OfType<FrostSignedWithdrawalEvidence>().ToList())
            {
                if (isLeft(record) && !Change(c, record.Id, now => (now.LeftBehind, now.VaultUID) = (true, now.VaultUID ?? record.VaultUID)))
                    throw new System.IO.IOException($"Could not mark signing record {record.Id} before the rewind.");
            }
            // Also covers marks already visible on a retry. No row lock is held while the log drains.
            db.WaitForLog();
        }

        private static readonly object Rows = new();

        /// <summary>
        /// Changes one record as it is now; false when it is gone. A record is written back whole, so two that change one at once would undo each other: a share
        /// recorded again while a rewind marks the record would take the mark away.
        /// </summary>
        private static bool Change(ILiteCollection<FrostSignedWithdrawalEvidence> c, long id, Action<FrostSignedWithdrawalEvidence> change)
        {
            lock (Rows)
            {
                if (c.FindById(id) is not { } now) return false;
                change(now);
                if (!c.Update(now)) throw new System.IO.IOException($"Could not update signing record {id}.");
                return true;
            }
        }

        private bool IsOfVault(string scUID) =>
            string.Equals(VaultUID, scUID, StringComparison.Ordinal) || string.Equals(FROST.FrostSigningAuthorization.VaultOf(ScUID), scUID, StringComparison.Ordinal);

        /// <summary>Whether a recorded reference may name the same payment of the same vault as <paramref name="reference"/>.</summary>
        internal static bool SamePayment(string? recorded, string reference)
        {
            var r = (recorded ?? string.Empty).Trim();
            if (string.Equals(r, reference.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
            var exit = FROST.FrostSigningAuthorization.BtcExitPrefix;
            if (!r.StartsWith(exit, StringComparison.OrdinalIgnoreCase) || !reference.Trim().StartsWith(exit, StringComparison.OrdinalIgnoreCase)) return false;
            // A bridge exit is named by its burn hash or a prefix of it (the vault is the record's own), and for one of
            // several burns in a transaction by its position too: prefixes of one hash overlap, at the same position.
            var (a, aPosition) = Services.BaseBridgeService.SplitBurnId(ExitBurnPart(r));
            var (b, bPosition) = Services.BaseBridgeService.SplitBurnId(ExitBurnPart(reference.Trim()));
            return a.Length > 0 && b.Length > 0 && aPosition == bPosition && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
        }

        private static string ExitBurnPart(string reference)
        {
            var parts = reference.Substring(FROST.FrostSigningAuthorization.BtcExitPrefix.Length).Split('_');
            if (parts.Length != 2) return string.Empty;
            var p = parts[0].Trim().ToLowerInvariant();
            return p.StartsWith("0x") ? p.Substring(2) : p;
        }

        /// <summary>A store fault, for tests: <see cref="Record"/> writes nothing and says so.</summary>
        internal static bool WriteFailsForTests;

        /// <summary>A wait for the disk begins (true) or ends, for tests.</summary>
        internal static Action<bool>? WaitingForTests;

        /// <summary>What happens on the node between the reading of the records and the writing of one, for tests.</summary>
        internal static Action? BeforeRecordForTests;

        /// <summary>
        /// How long a signing waits for its record to be on disk. The node that leads the run hears in time that there is no share then, goes on
        /// with the others and does not take it for one held back: less than the shortest time it gives a holder
        /// (half of FrostMPCService.SigningRound2Grace).
        /// </summary>
        internal static TimeSpan DiskWait = TimeSpan.FromSeconds(4);

        // The waits for the disk go one after another, each on a thread of its own: a disk that hangs holds one thread, however many signings
        // come. The newest has not started while _waitsFor names its store, so it covers every record written until then, and all of them share it.
        private static readonly object Waits = new();
        private static Task<bool> _wait = Task.FromResult(true);
        private static LiteDatabase? _waitsFor;

        /// <summary>Where the waits run; tests set one that refuses, as the system does when it has no thread to give.</summary>
        internal static TaskScheduler WaitsOn = TaskScheduler.Default;

        private static bool OnDiskInTime(LiteDatabase db)
        {
            Task<bool> wait;
            lock (Waits)
            {
                // One that ended without having started had no thread: the next record asks for another.
                if (!ReferenceEquals(_waitsFor, db) || _wait.IsCompleted)
                {
                    _wait = _wait.ContinueWith(_ =>
                    {
                        lock (Waits) if (ReferenceEquals(_waitsFor, db)) _waitsFor = null;
                        using var unit = DbBackgroundWork.Enter(); // it may outlast this call: the stores stay open for it
                        WaitingForTests?.Invoke(true);
                        try { if (unit.Entered) db.WaitForLog(); }
                        finally { WaitingForTests?.Invoke(false); }
                        return unit.Entered;
                    }, CancellationToken.None, TaskContinuationOptions.LongRunning, WaitsOn);
                    _waitsFor = db; // only once the wait is there: with none made, _wait is still the one before, which may have begun
                }
                wait = _wait;
            }
            return Task.WaitAny(new Task[] { wait }, DiskWait) == 0 && wait.GetAwaiter().GetResult(); // a writer that failed says so
        }

        /// <summary>
        /// One record per transaction signed for the payment; signing the same transaction again refreshes its record. A
        /// second transaction used to be written over the first, so a validator that signed two forgot the first: a third
        /// that shared no coin with it then met no record of it, and both could pay. A record without a transaction id
        /// is completed by the first one that names one. True once the record is on disk; false also when that takes longer than
        /// <see cref="DiskWait"/>.
        /// </summary>
        public static bool Record(string scUID, string withdrawalRequestHash, string? btcTxId, IEnumerable<string>? outpoints)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawalRequestHash)) return false;
            if (WriteFailsForTests) return false;
            try
            {
                var c = Coll();
                if (c == null) return false;
                var txid = (btcTxId ?? string.Empty).Trim().ToLowerInvariant();
                lock (Rows) // see Change
                {
                    var held = c.Find(x => x.WithdrawalRequestHash == withdrawalRequestHash && x.ScUID == scUID).ToList();
                    var rec = held.FirstOrDefault(r => string.Equals((r.BtcTxId ?? string.Empty).Trim(), txid, StringComparison.OrdinalIgnoreCase))
                              ?? held.FirstOrDefault(r => string.IsNullOrWhiteSpace(r.BtcTxId))
                              ?? new FrostSignedWithdrawalEvidence { ScUID = scUID, WithdrawalRequestHash = withdrawalRequestHash };
                    BeforeRecordForTests?.Invoke();
                    rec.BtcTxId = txid;
                    try { rec.VaultUID ??= Attestation.BtcVaultKeys.VaultOf(scUID); } catch { }
                    rec.OutpointsJson = JsonConvert.SerializeObject((outpoints ?? Enumerable.Empty<string>()).Select(o => o.Trim().ToLowerInvariant()).ToList());
                    rec.Timestamp = TimeUtil.GetTime();
                    if (rec.Id == 0) rec.FirstSignedAt = rec.Timestamp;
                    if (rec.Id == 0) c.Insert(rec);
                    else if (!c.Update(rec)) return false;
                }
                if (OnDiskInTime(DbContext.DB_vBTC)) return true;
                ErrorLogUtility.LogError($"The signing record for {scUID}/{withdrawalRequestHash} was not on disk within {DiskWait.TotalSeconds} seconds.", "FrostSignedWithdrawalEvidence");
                return false;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"FrostSignedWithdrawalEvidence.Record failed for {scUID}/{withdrawalRequestHash}: {ex.Message}", "FrostSignedWithdrawalEvidence");
                return false;
            }
        }

        /// <summary>
        /// When this validator first ran signing only under the exact reference the chain records. Before, a signing under
        /// another letter case of the reference was saved over the record of the first transaction signed for the same
        /// withdrawal, so a record from then may be the only trace of two transactions.
        /// </summary>
        public class ExactSpelling
        {
            public int Id { get; set; } = 1;
            public long Since { get; set; }
        }

        public const string ExactSpellingCollectionName = "rsrv_frost_signed_evidence_exact";

        /// <summary>Stamps, once, the time this validator first ran with exact spellings (at the FROST server's start); returns it.</summary>
        public static long? EnsureExactSpellingSince()
        {
            try
            {
                var c = DbContext.DB_vBTC?.GetCollection<ExactSpelling>(ExactSpellingCollectionName);
                if (c == null) return null;
                var row = c.FindById(1);
                if (row != null) return row.Since;
                row = new ExactSpelling { Since = TimeUtil.GetTime() };
                c.Upsert(row);
                return row.Since;
            }
            catch { return null; }
        }

        public static long? ExactSpellingSince()
        {
            try { return DbContext.DB_vBTC?.GetCollection<ExactSpelling>(ExactSpellingCollectionName).FindById(1)?.Since; }
            catch { return null; }
        }

        /// <summary>
        /// A record written before exact spellings, not yet released by an operator: proving its transaction dead does not
        /// by itself let another be signed or the withdrawal be refunded, since a transaction signed under another
        /// spelling may have been recorded over.
        /// </summary>
        public bool NeedsOperatorRelease(long? exactSince) =>
            !OperatorReleased && (FirstSignedAt == 0 || (exactSince.HasValue && FirstSignedAt < exactSince.Value));

        /// <summary>
        /// Notes, on this validator's records of <paramref name="btcTxId"/> for one payment of a vault (every record of the
        /// payment when no transaction is named), that its pin was cleared on proof that the transaction can never confirm.
        /// Returns how many records were marked.
        /// </summary>
        public static int NotePinReleased(string scUID, string withdrawalRequestHash, string? btcTxId)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawalRequestHash)) return 0;
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            var txid = (btcTxId ?? string.Empty).Trim();
            var n = 0;
            foreach (var r in c.Find(x => x.WithdrawalRequestHash == withdrawalRequestHash && x.ScUID == scUID).ToList())
            {
                if (txid.Length > 0 && !string.Equals((r.BtcTxId ?? string.Empty).Trim(), txid, StringComparison.OrdinalIgnoreCase)) continue;
                if (r.PinReleasedAt > 0) continue;
                if (Change(c, r.Id, now => now.PinReleasedAt = TimeUtil.GetTime())) n++;
            }
            DbContext.DB_vBTC.WaitForLog();
            return n;
        }

        /// <summary>Marks every record this validator holds for one payment as released by its operator. A failed store cannot report a successful release.</summary>
        public static int ReleaseByOperator(string scUID, string reference)
        {
            var c = Coll() ?? throw new System.IO.IOException("the signing evidence store is not open");
            var n = 0;
            foreach (var r in ForPayment(scUID, reference, throwIfUnreadable: true))
            {
                if (Change(c, r.Id, now => now.OperatorReleased = true)) n++;
            }
            DbContext.DB_vBTC.WaitForLog();
            return n;
        }

        /// <summary>
        /// Where this validator's signing records begin. "I hold no signing record for this withdrawal" means "I never
        /// signed for it" only for withdrawals requested after this height: a validator restored onto a new machine has
        /// its key shares (peer backups) but not its records. Stamped once, when the node is at the network's height -
        /// a node still syncing has a low local tip, and stamping there would claim records for history it never saw.
        /// </summary>
        public class Epoch
        {
            public int Id { get; set; } = 1;
            public long EpochHeight { get; set; }
            public long StampedAtUtc { get; set; }
            public string Source { get; set; } = string.Empty;
        }

        public const string EpochCollectionName = "rsrv_frost_signed_evidence_epoch";

        private static ILiteCollection<Epoch>? EpochColl() => DbContext.DB_vBTC?.GetCollection<Epoch>(EpochCollectionName);

        public static Epoch? GetEpoch()
        {
            try { return EpochColl()?.FindById(1); }
            catch { return null; }
        }

        public static Epoch? SetEpoch(long epochHeight, string source)
        {
            try
            {
                var epoch = new Epoch { EpochHeight = Math.Max(0, epochHeight), StampedAtUtc = TimeUtil.GetTime(), Source = source };
                EpochColl()?.Upsert(epoch);
                return epoch;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"FrostSignedWithdrawalEvidence.SetEpoch failed: {ex.Message}", "FrostSignedWithdrawalEvidence");
                return null;
            }
        }

        /// <summary>Time of the oldest signing record held, or null when there is none.</summary>
        public static long? OldestRecordTimestamp()
        {
            try
            {
                var all = Coll()?.FindAll().Where(x => x.Timestamp > 0).ToList();
                return all == null || all.Count == 0 ? null : all.Min(x => x.Timestamp);
            }
            catch { return null; }
        }

        /// <summary>Every recorded signing (startup pin restore). Empty when the store is unavailable.</summary>
        public static List<FrostSignedWithdrawalEvidence> GetAll()
        {
            try { return Coll()?.FindAll().ToList() ?? new(); }
            catch { return new(); }
        }

        /// <summary>One record, by its row: records of other transactions for the same withdrawal can share its stored reference.</summary>
        public static bool DeleteRecord(long id)
        {
            try { return Coll()?.Delete(id) ?? false; }
            catch { return false; }
        }

        public static bool Delete(string scUID, string withdrawalRequestHash)
        {
            try { return (Coll()?.DeleteMany(x => x.ScUID == scUID && x.WithdrawalRequestHash == withdrawalRequestHash) ?? 0) > 0; }
            catch { return false; }
        }
    }
}
