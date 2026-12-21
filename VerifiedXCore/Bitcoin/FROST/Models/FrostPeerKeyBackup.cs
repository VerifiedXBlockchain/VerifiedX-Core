using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST.Models
{
    /// <summary>
    /// Stores encrypted FROST key backups from peer validators.
    /// Each validator stores encrypted blobs for its peers — the ciphertext is AES-256-GCM
    /// encrypted with a key derived from the owning validator's VFX private key, so peers
    /// hold data they cannot decrypt. On recovery, a wiped validator retrieves its blobs
    /// from any surviving peer and decrypts locally.
    /// </summary>
    public class FrostPeerKeyBackup
    {
        public long Id { get; set; }

        /// <summary>VFX address of the validator who owns this backup</summary>
        public string OwnerAddress { get; set; } = string.Empty;

        /// <summary>Smart contract UID this backup is for</summary>
        public string SmartContractUID { get; set; } = string.Empty;

        /// <summary>AES-256-GCM encrypted blob (base64). Contains the KeyPackage + public components.</summary>
        public string EncryptedBlob { get; set; } = string.Empty;

        /// <summary>SHA-256 hash of the plaintext for integrity verification after decryption</summary>
        public string PlaintextHash { get; set; } = string.Empty;

        /// <summary>Backup format version (default 1). Allows future schema changes.</summary>
        public int Version { get; set; } = 1;

        /// <summary>Owner's FROST group public key for this contract (public). Guards against a
        /// backup for a DIFFERENT group key silently replacing the real vault key's backup.</summary>
        public string GroupPublicKey { get; set; } = string.Empty;

        /// <summary>Timestamp when this backup was received</summary>
        public long StoredTimestamp { get; set; }

        /// <summary>When the owner was first found missing from the active validators (unix seconds); 0 while it is there.</summary>
        public long MissingSince { get; set; }

        /// <summary>
        /// Filed under an id that named no contract on chain when it was stored: a ceremony's session id before its vault
        /// exists, or an id nobody's vault has. Such backups count toward <see cref="MaxUnboundBackupsPerOwner"/>.
        /// </summary>
        public bool Unbound { get; set; }

        /// <summary>
        /// For an unbound backup: the leader of the key ceremony this node itself took part in under the backup's id
        /// (<see cref="FrostSessionStorage.CeremonyLeaderOf"/>), which is the account that then creates the vault. Empty
        /// when this node knows of no such ceremony. Kept on this node only; it is not part of what is sent back.
        /// </summary>
        public string CeremonyLeader { get; set; } = string.Empty;

        /// <summary>
        /// Unbound backups of one owner that are kept for each ceremony leader, whatever else is stored for that owner:
        /// the leader's newest. Any funded account can lead ceremonies with a validator, and each one that finishes has
        /// that validator send a backup; without room of its own, the backup of one leader's ceremony gave way to those
        /// of another's. An owner creating vaults has one or two awaiting their contract at a time.
        /// </summary>
        public const int MaxReservedBackupsPerLeader = 2;

        /// <summary>
        /// How many leaders have such room for one owner on this node. When more have backups here, it goes to those
        /// whose accounts hold most on chain (read now; an earlier backup first among equals), so taking it from a
        /// vault's creator takes this many accounts that each hold as much as the creator, for as long as it lasts. The
        /// backups of the others are kept or removed as any unbound backup is.
        /// </summary>
        public const int MaxReservedLeaders = 16;

        /// <summary>
        /// Most unbound backups one owner keeps on this node once they are past <see cref="UnboundGraceSeconds"/>; storing
        /// another then removes the owner's oldest. Each contract on
        /// chain holds one backup per owner, but ids that name no contract were unlimited: one registered validator could
        /// fill every peer's store with made-up ones (#274, C-162). An owner's ceremonies under way are far fewer.
        /// </summary>
        public const int MaxUnboundBackupsPerOwner = 16;

        /// <summary>
        /// How long an unbound backup is kept whatever is stored after it. A ceremony's backup is unbound until its
        /// vault is minted, which follows the ceremony closely; in that time later backups of the same owner, which
        /// anyone leading a ceremony with that validator can cause, must not push it out.
        /// </summary>
        public const long UnboundGraceSeconds = 3600;

        /// <summary>
        /// Most unbound backups of one owner kept while they are within <see cref="UnboundGraceSeconds"/>. One stored
        /// past this is not kept: it is the newcomer that gives way, not a backup already held.
        /// </summary>
        public const int MaxUnboundBackupsWithinGrace = 32;

        /// <summary>
        /// How long an owner may be absent from the active set before its backups are deleted. A backup exists for the
        /// owner whose machine is gone; deleting it after a day's outage lost the share for good.
        /// </summary>
        public const long StaleGraceSeconds = 30L * 24 * 60 * 60;

        /// <summary>An owner's address and a contract or ceremony id are at most as long as a ceremony's ids.</summary>
        public const int MaxIdChars = FrostSessionStorage.MAX_SESSION_ID_LENGTH;
        /// <summary>
        /// The encrypted key package, as the owner's node sends it. It holds the key's public shares and its list of
        /// holders, about 240 characters a holder, so this is room for a key with as many holders as a ceremony takes
        /// (<see cref="FrostDkgAttestation.MaxParticipants"/>).
        /// </summary>
        public const int MaxBlobChars = 160 * 1024;
        /// <summary>The plaintext hash is a SHA-256 in hex.</summary>
        public const int PlaintextHashChars = 64;
        /// <summary>A group public key in hex, compressed or not, as some nodes write it with a 0x in front.</summary>
        public const int MaxGroupKeyChars = 132;

        /// <summary>
        /// Recovery answers this node is sending at once, each counted at <see cref="AnswerBatchBytes"/>, for the
        /// validator that asked (the request is signed by it) and for the node. A request signed once could be sent many
        /// times at once, each answer held while a slow reader took it. One that does not fit is answered 503 before
        /// anything is read for it, and may be asked again. A validator's answers never wait on another validator's, and
        /// one validator holds <see cref="AnswersAtOncePerValidator"/> places of the node's room, from however many
        /// networks it asks. The node's room bounds only the places a bonded validator holds beyond its first: a requester
        /// that holds a locked validator bond at the tip (FrostConnectionLimits.HoldsLockedBond) and holds no place is always
        /// given one, so however many validators ask together they cannot keep another validator's recovery out. What the
        /// node holds then grows with the bonded validators that ask, one batch each, and so with the stake they hold. Every
        /// other requester (a validator the registry lists whose bond does not hold, or a holder of a live key whose bond has
        /// been released) is held to the room: a registration costs nothing to repeat, so many of them held as many places
        /// beyond it.
        /// </summary>
        internal static readonly BoundedJsonBodies.BodiesInProgress AnswersInProgress = new(perSource: AnswersAtOncePerValidator * AnswerBatchBytes, total: 128L * 1024 * 1024);

        /// <summary>
        /// Recovery answers one validator may be sent at once. A recovering validator asks a peer once and waits for the
        /// answer: one place for that, and one for a request it sends again while the earlier connection is still closing.
        /// With more, a few validators that read their answers slowly held every place of the node.
        /// </summary>
        public const int AnswersAtOncePerValidator = 2;

        /// <summary>
        /// The slowest a recovery answer may be read before the connection is closed and its place given back: the pace a
        /// request body has to arrive at (<see cref="VerifiedXCore.Bitcoin.FROST.FrostConnectionLimits.MinRequestBodyBytesPerSecond"/>).
        /// The server's own minimum, a few hundred bytes a second, let one answer hold its place for hours. A requester
        /// gives a peer <see cref="VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.AnswerDeadline"/> for the whole
        /// answer, so a reader slower than this would not have finished a long answer anyway. Settable for tests only.
        /// </summary>
        internal static int MinAnswerBytesPerSecond = VerifiedXCore.Bitcoin.FROST.FrostConnectionLimits.MinRequestBodyBytesPerSecond;

        /// <summary>How long a write of a recovery answer may stand still before the pace above is applied to it.</summary>
        internal static readonly TimeSpan AnswerStallGrace = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The longest one recovery answer holds its place, however it is read: twice what a requester gives a peer to
        /// answer in full (<see cref="VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.AnswerDeadline"/>), so no
        /// answer a requester is still waiting for is cut short. Settable for tests only.
        /// </summary>
        internal static TimeSpan AnswerHoldLimit = VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.AnswerDeadline * 2;

        /// <summary>
        /// Rows a recovery answer reads and writes at a time. The answer is written batch by batch, so serving one holds
        /// at most <see cref="AnswerBatchBytes"/> however many backups the owner has. Few enough that a batch of the
        /// longest rows is a small part of what one validator may be sent at once (<see cref="AnswersInProgress"/>).
        /// </summary>
        public const int AnswerBatchRows = 8;

        /// <summary>The most one recovery answer holds at once: a batch of the longest rows, as read and as written.</summary>
        public const long AnswerBatchBytes = 4L * AnswerBatchRows * (MaxBlobChars + 2 * MaxIdChars + PlaintextHashChars + MaxGroupKeyChars + 64);

        /// <summary>
        /// Whether this node is outside the key ceremony snapshot of the contract <paramref name="smartContractUID"/> names.
        /// A backup filed under an id that names no contract yet (a ceremony's, sent before its vault is on chain) is
        /// taken from any active validator, as nothing says then who may hold it. Once the id names a contract, a copy on
        /// a node outside its snapshot is one the store route refuses, so it is not kept or sent back either. False
        /// while the id names no contract, for a contract without a snapshot or one that cannot be read, and on a node
        /// with no validator address.
        /// </summary>
        public static bool OutsideSnapshot(string smartContractUID)
        {
            var me = VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current;
            if (string.IsNullOrEmpty(me)) return false;
            try
            {
                var snapshot = VerifiedXCore.Bitcoin.Services.VBTCService.ResolveContractSnapshot(smartContractUID);
                return snapshot.Count > 0 && !snapshot.Contains(me);
            }
            catch { return false; } // a contract that cannot be read decides nothing: the copy is kept
        }

        /// <summary>
        /// Removes every backup this node holds outside its contract's snapshot (<see cref="OutsideSnapshot"/>), whenever
        /// it was stored; each contract is read once. Called periodically. Returns how many were removed.
        /// </summary>
        public static int DeleteBackupsOutsideSnapshot()
        {
            try
            {
                var db = GetDb();
                var outside = new Dictionary<string, bool>(StringComparer.Ordinal);
                var removed = 0;
                foreach (var row in db.Query().Select(x => new { x.Id, x.SmartContractUID }).ToList())
                {
                    if (!outside.TryGetValue(row.SmartContractUID, out var isOutside))
                        outside[row.SmartContractUID] = isOutside = OutsideSnapshot(row.SmartContractUID);
                    if (isOutside && db.Delete(row.Id)) removed++;
                }
                if (removed > 0)
                    LogUtility.Log($"[FROST Backup] Removed {removed} backup(s) of contracts whose snapshot this node is not in.", "FrostPeerKeyBackup.DeleteBackupsOutsideSnapshot");
                return removed;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Removing FROST peer backups held outside their contracts' snapshots failed: {ex.Message}", "FrostPeerKeyBackup.DeleteBackupsOutsideSnapshot");
                return 0;
            }
        }

        /// <summary>The ids of the owner's backups, read without the backups themselves being kept.</summary>
        public static List<long> GetBackupIdsForOwner(string ownerAddress)
        {
            try { return GetDb().Query().Where(x => x.OwnerAddress == ownerAddress).Select(x => x.Id).ToList(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to list FROST peer backups for owner {ownerAddress}: {ex.Message}", "FrostPeerKeyBackup.GetBackupIdsForOwner");
                return new List<long>();
            }
        }

        /// <summary>
        /// The backups with these ids. A row kept before the field limits that is longer than any owner's node writes is
        /// deleted here, not returned: it is not a backup.
        /// </summary>
        public static List<FrostPeerKeyBackup> GetBackupsWithinLimits(IEnumerable<long> ids)
        {
            var kept = new List<FrostPeerKeyBackup>();
            var db = GetDb();
            foreach (var id in ids)
            {
                var backup = db.FindById(id);
                if (backup == null) continue;
                // Taken before its id named a contract: by now the contract may say this node is not to hold it.
                if (backup.Unbound && OutsideSnapshot(backup.SmartContractUID))
                {
                    try { db.Delete(backup.Id); }
                    catch (Exception ex) { ErrorLogUtility.LogError($"Deleting a FROST peer backup held outside its contract's snapshot failed: {ex.Message}", "FrostPeerKeyBackup.GetBackupsWithinLimits"); }
                    continue;
                }
                if (!ExceedsLengths(backup)) { kept.Add(backup); continue; }
                try { db.Delete(backup.Id); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Deleting an over-long FROST peer backup failed: {ex.Message}", "FrostPeerKeyBackup.GetBackupsWithinLimits"); }
            }
            return kept;
        }

        /// <summary>
        /// Writes the owner's recovery answer, <c>{"Success":true,"Backups":[...]}</c>, to <paramref name="body"/>, reading
        /// and writing <see cref="AnswerBatchRows"/> backups at a time. Returns how many were sent. Ends early, throwing,
        /// once <paramref name="stop"/> is signalled.
        /// </summary>
        public static async Task<int> WriteRecoveryAnswerAsync(Stream body, string ownerAddress, CancellationToken stop = default)
        {
            var ids = GetBackupIdsForOwner(ownerAddress);
            var sent = 0;
            await using var text = new StreamWriter(body, new System.Text.UTF8Encoding(false), 16 * 1024, leaveOpen: true);
            using var json = new Newtonsoft.Json.JsonTextWriter(text) { CloseOutput = false };
            await json.WriteStartObjectAsync();
            await json.WritePropertyNameAsync("Success");
            await json.WriteValueAsync(true);
            await json.WritePropertyNameAsync("Backups");
            await json.WriteStartArrayAsync();
            foreach (var batch in ids.Chunk(AnswerBatchRows))
            {
                stop.ThrowIfCancellationRequested(); // nobody is reading any more: nothing further is read for the answer
                foreach (var b in GetBackupsWithinLimits(batch))
                {
                    await json.WriteStartObjectAsync();
                    await json.WritePropertyNameAsync("SmartContractUID"); await json.WriteValueAsync(b.SmartContractUID);
                    await json.WritePropertyNameAsync("EncryptedBlob"); await json.WriteValueAsync(b.EncryptedBlob);
                    await json.WritePropertyNameAsync("PlaintextHash"); await json.WriteValueAsync(b.PlaintextHash);
                    await json.WritePropertyNameAsync("Version"); await json.WriteValueAsync(b.Version);
                    await json.WriteEndObjectAsync();
                    sent++;
                }
                await json.FlushAsync();
            }
            await json.WriteEndArrayAsync();
            await json.WriteEndObjectAsync();
            await json.FlushAsync();
            return sent;
        }

        /// <summary>How far a store request's timestamp may be from this node's clock, either way, in seconds.</summary>
        public const long StoreRequestWindowSeconds = 300;

        /// <summary>The store requests taken within their window, by the hash of what their owner signed, with their timestamp.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> SeenStoreRequests = new(StringComparer.Ordinal);

        private static long _pruneStoreRequestsAt = 4096;

        /// <summary>
        /// Records a signed store request (<paramref name="signedMessage"/>, everything its owner signed). False when the same
        /// request was taken before: a request seen by anyone it passed is otherwise taken again at every node for as long
        /// as its timestamp is in the window, and each time it runs the contract's snapshot.
        /// </summary>
        public static bool NoteStoreRequest(string signedMessage, long timestamp, long nowSeconds)
        {
            // Pruned when the set has doubled since it was last pruned: requests still in their window are kept, and the
            // scan is not repeated for each request while many are.
            if (SeenStoreRequests.Count > Interlocked.Read(ref _pruneStoreRequestsAt))
            {
                foreach (var old in SeenStoreRequests.Where(kv => nowSeconds - kv.Value > StoreRequestWindowSeconds).Select(kv => kv.Key).ToList())
                    SeenStoreRequests.TryRemove(old, out _);
                Interlocked.Exchange(ref _pruneStoreRequestsAt, Math.Max(4096, 2L * SeenStoreRequests.Count));
            }
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signedMessage)));
            return SeenStoreRequests.TryAdd(key, timestamp);
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetStoreRequests()
        {
            SeenStoreRequests.Clear();
            Interlocked.Exchange(ref _pruneStoreRequestsAt, 4096);
            lock (StoreRequestsOfOwners) StoreRequestsOfOwners.Clear();
            lock (RecoveryAnswersOfRequesters) RecoveryAnswersOfRequesters.Clear();
            lock (SeenRecoveryRequests) SeenRecoveryRequests.Clear();
        }

        /// <summary>
        /// Store requests of one owner that go on to the contract they name, a minute. Each reads the contract's snapshot
        /// and its key, which runs the contract, so an owner signing new requests without end would keep this node
        /// running contracts. An owner's node sends one backup for each key it holds: at most two a second when it sends
        /// them all again (at start, and every few hours), and one more as a ceremony ends or its vault comes on chain.
        /// This is twice that pace, so an owner's own backups are never refused.
        /// </summary>
        public const int StoreRequestsPerOwnerAMinute = 240;

        /// <summary>Each owner's count in its current minute. An owner here signed its request and is a validator or a key's holder.</summary>
        private static readonly Dictionary<string, (long WindowStart, int Taken)> StoreRequestsOfOwners = new(StringComparer.Ordinal);
        private const int CountedKeysBeforePruning = 1024;

        /// <summary>
        /// Counts a store request of <paramref name="ownerAddress"/> that is about to read its contract. False when the
        /// owner has had <see cref="StoreRequestsPerOwnerAMinute"/> in the current minute: the request is then refused
        /// before any contract runs.
        /// </summary>
        public static bool TakeStoreRequest(string ownerAddress, long nowSeconds) =>
            TakeInWindow(StoreRequestsOfOwners, ownerAddress, nowSeconds, 60, StoreRequestsPerOwnerAMinute);

        /// <summary>
        /// Takes back the record of a store request (<see cref="NoteStoreRequest"/>) that was then refused for its owner's
        /// count: it was not taken, so the same request sent again later is judged anew.
        /// </summary>
        public static void ForgetStoreRequest(string signedMessage) =>
            SeenStoreRequests.TryRemove(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signedMessage))), out _);

        /// <summary>Tests only: every owner's and requester's current window began this many seconds earlier.</summary>
        internal static void AgeCountsForTests(long seconds)
        {
            foreach (var table in new[] { StoreRequestsOfOwners, RecoveryAnswersOfRequesters })
                lock (table)
                    foreach (var key in table.Keys.ToList())
                        table[key] = (table[key].WindowStart - seconds, table[key].Taken);
        }

        /// <summary>
        /// Recovery answers one requester may have started in <see cref="RecoveryAnswerWindowSeconds"/>. A recovering
        /// validator asks a peer once in a round and once more at the round's end when any peer did not answer, and its
        /// rounds start at least that window apart; an operator's own recovery, run beside them, asks twice more. A
        /// request refused here is asked again by the next round. Without it a requester signing new requests as its
        /// answers ended held its places all the time.
        /// </summary>
        public const int RecoveryAnswersPerRequesterAWindow = 4;
        /// <summary>The window of <see cref="RecoveryAnswersPerRequesterAWindow"/>: the shortest wait between two rounds of a validator's recovery.</summary>
        public const long RecoveryAnswerWindowSeconds = 600;

        private static readonly Dictionary<string, (long WindowStart, int Taken)> RecoveryAnswersOfRequesters = new(StringComparer.Ordinal);

        /// <summary>
        /// Counts a recovery answer about to be started for <paramref name="requesterAddress"/>, whose signature has been
        /// checked. False when it has had <see cref="RecoveryAnswersPerRequesterAWindow"/> in the current window.
        /// </summary>
        public static bool TakeRecoveryAnswer(string requesterAddress, long nowSeconds) =>
            TakeInWindow(RecoveryAnswersOfRequesters, requesterAddress, nowSeconds, RecoveryAnswerWindowSeconds, RecoveryAnswersPerRequesterAWindow);

        /// <summary>The length of a recovery request's nonce: 16 bytes in lower-case hex.</summary>
        public const int RecoveryNonceChars = 32;

        /// <summary>Whether <paramref name="nonce"/> is a recovery request's nonce as a requester's node writes it.</summary>
        public static bool IsRecoveryNonce(string? nonce) =>
            nonce != null && nonce.Length == RecoveryNonceChars && nonce.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        /// <summary>
        /// What a request without a nonce is remembered by: its timestamp, the only thing that differs between two such
        /// requests of one requester to this peer. Never the text of a nonce.
        /// </summary>
        public static string NoNonceRequest(long timestamp) => "at:" + timestamp;

        /// <summary>
        /// Requests of one requester remembered at once. A recovery asks a peer a few times in the minutes a request stays
        /// valid; a requester that has this many remembered is refused until some have expired.
        /// </summary>
        public const int RecoveryRequestsRememberedPerRequester = 32;

        /// <summary>What <see cref="NoteRecoveryRequest"/> found.</summary>
        public enum RecoveryRequestNote { New, SeenBefore, TooMany }

        /// <summary>The recovery requests taken while their timestamps are in the window: by requester, each nonce with its request's timestamp.</summary>
        private static readonly Dictionary<string, Dictionary<string, long>> SeenRecoveryRequests = new(StringComparer.Ordinal);

        /// <summary>
        /// Records a recovery request whose signature has been checked, under its nonce or <see cref="NoNonceRequest"/>. A request is answered once: the
        /// same one sent again, by its requester or by anyone it passed, is <see cref="RecoveryRequestNote.SeenBefore"/>
        /// for as long as its timestamp is accepted, and is refused before it takes a place or counts as one of the
        /// requester's answers. Only signed requests are recorded, each requester's up to
        /// <see cref="RecoveryRequestsRememberedPerRequester"/>, and each until its timestamp has left the window.
        /// </summary>
        public static RecoveryRequestNote NoteRecoveryRequest(string requesterAddress, string nonce, long timestamp, long nowSeconds)
        {
            lock (SeenRecoveryRequests)
            {
                if (!SeenRecoveryRequests.TryGetValue(requesterAddress, out var seen))
                {
                    // Requesters whose requests have all expired make room.
                    if (SeenRecoveryRequests.Count >= CountedKeysBeforePruning)
                        foreach (var done in SeenRecoveryRequests.Where(r => r.Value.Values.All(t => nowSeconds - t > StoreRequestWindowSeconds)).Select(r => r.Key).ToList())
                            SeenRecoveryRequests.Remove(done);
                    SeenRecoveryRequests[requesterAddress] = seen = new Dictionary<string, long>(StringComparer.Ordinal);
                }
                if (seen.ContainsKey(nonce)) return RecoveryRequestNote.SeenBefore;
                if (seen.Count >= RecoveryRequestsRememberedPerRequester)
                {
                    // A request whose timestamp is no longer accepted cannot be sent again: it need not be remembered.
                    foreach (var old in seen.Where(s => nowSeconds - s.Value > StoreRequestWindowSeconds).Select(s => s.Key).ToList())
                        seen.Remove(old);
                    if (seen.Count >= RecoveryRequestsRememberedPerRequester) return RecoveryRequestNote.TooMany;
                }
                seen[nonce] = timestamp;
                return RecoveryRequestNote.New;
            }
        }

        /// <summary>How many recovery requests are remembered, of one requester or of all.</summary>
        internal static int RecoveryRequestsRemembered(string? requesterAddress = null)
        {
            lock (SeenRecoveryRequests)
                return requesterAddress == null ? SeenRecoveryRequests.Values.Sum(s => s.Count)
                    : SeenRecoveryRequests.TryGetValue(requesterAddress, out var seen) ? seen.Count : 0;
        }

        /// <summary>One more for <paramref name="key"/> in its current window of <paramref name="windowSeconds"/>, unless it has had <paramref name="most"/>.</summary>
        private static bool TakeInWindow(Dictionary<string, (long WindowStart, int Taken)> table, string key, long nowSeconds, long windowSeconds, int most)
        {
            lock (table)
            {
                if (!table.TryGetValue(key, out var entry) || nowSeconds - entry.WindowStart >= windowSeconds || nowSeconds < entry.WindowStart)
                {
                    // Only finished windows make room: a key inside its window keeps its count.
                    if (table.Count >= CountedKeysBeforePruning)
                        foreach (var done in table.Where(o => nowSeconds - o.Value.WindowStart >= windowSeconds || nowSeconds < o.Value.WindowStart).Select(o => o.Key).ToList())
                            table.Remove(done);
                    entry = (nowSeconds, 0);
                }
                if (entry.Taken >= most) return false;
                table[key] = (entry.WindowStart, entry.Taken + 1);
                return true;
            }
        }

        /// <summary>
        /// Why a backup with these fields is not kept, or null. Each field is held to what the owner's node writes: a row
        /// is then at most a little over <see cref="MaxBlobChars"/>, whoever sent it.
        /// </summary>
        public static string? FieldRefusal(string? ownerAddress, string? smartContractUID, string? encryptedBlob, string? plaintextHash, string? groupPublicKey)
        {
            if ((ownerAddress?.Length ?? 0) > MaxIdChars) return $"The owner address is longer than {MaxIdChars} characters.";
            if ((smartContractUID?.Length ?? 0) > MaxIdChars) return $"The contract id is longer than {MaxIdChars} characters.";
            if ((encryptedBlob?.Length ?? 0) > MaxBlobChars) return $"EncryptedBlob exceeds {MaxBlobChars / 1024} KB limit";
            if (!string.IsNullOrEmpty(plaintextHash) && (plaintextHash.Length != PlaintextHashChars || !IsHex(plaintextHash)))
                return "PlaintextHash is not a SHA-256 in hex.";
            if (!string.IsNullOrEmpty(groupPublicKey) && (groupPublicKey.Length > MaxGroupKeyChars
                    || !IsHex(groupPublicKey.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? groupPublicKey.Substring(2) : groupPublicKey)))
                return "GroupPublicKey is not a public key in hex.";
            return null;
        }

        /// <summary>Why a store request's ceremony leader is not taken, or null: when one is named, it is an address.</summary>
        public static string? LeaderRefusal(string? ceremonyLeader)
        {
            if (string.IsNullOrEmpty(ceremonyLeader)) return null;
            return ceremonyLeader.Length <= MaxIdChars && AddressValidateUtility.ValidateRBXAddress(ceremonyLeader) ? null : "CeremonyLeader is not an address.";
        }

        private static bool IsHex(string text)
        {
            foreach (var c in text)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            return true;
        }

        /// <summary>
        /// Whether a stored row has a field longer than any owner's node writes. Its form is not judged here. Any field
        /// kept empty is read back as null (a hash or a group key the request left out), which is no length at all.
        /// </summary>
        public static bool ExceedsLengths(FrostPeerKeyBackup backup) =>
            (backup.OwnerAddress?.Length ?? 0) > MaxIdChars || (backup.SmartContractUID?.Length ?? 0) > MaxIdChars
            || (backup.EncryptedBlob?.Length ?? 0) > MaxBlobChars
            || (backup.PlaintextHash?.Length ?? 0) > PlaintextHashChars || (backup.GroupPublicKey?.Length ?? 0) > MaxGroupKeyChars;

        /// <summary>
        /// The owner's backups. A row kept before the field limits that is longer than any owner's node writes is deleted
        /// here: it is not a backup. A row of honest lengths is kept and sent whatever the form of its fields, so no real
        /// backup is lost to these limits.
        /// </summary>
        public static List<FrostPeerKeyBackup> GetBackupsForOwnerWithinLimits(string ownerAddress) =>
            GetBackupsWithinLimits(GetBackupIdsForOwner(ownerAddress));

        #region Database Methods

        /// <summary>The database whose backups were last given their indexes (<see cref="GetDb"/>).</summary>
        private static object? _indexed;

        /// <summary>
        /// The backups, indexed by contract and by owner. Every lookup names one or both, and without an index each one
        /// read every backup held, its encrypted blob included. The indexes are made once for a database (on an existing
        /// store, the first call reads it through once). If they cannot be made the store works as before, unindexed.
        /// </summary>
        private static ILiteCollection<FrostPeerKeyBackup> GetDb()
        {
            var database = DbContext.DB_vBTC;
            var db = database.GetCollection<FrostPeerKeyBackup>("rsrv_frost_peer_backups");
            if (!ReferenceEquals(Volatile.Read(ref _indexed), database))
            {
                try
                {
                    db.EnsureIndex(x => x.SmartContractUID);
                    db.EnsureIndex(x => x.OwnerAddress);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Indexing the FROST peer backups failed; lookups read the whole store until it succeeds: {ex.Message}", "FrostPeerKeyBackup.GetDb");
                }
                Volatile.Write(ref _indexed, database);
            }
            return db;
        }

        /// <summary>
        /// One owner's backup for one contract. The contract is named first: a contract has at most one backup for each of
        /// its holders, while an owner has one for every vault it holds a share of. Oldest first, the order a lookup took
        /// its first match in before the index (through a non-unique index the first match is in no fixed order).
        /// </summary>
        internal static ILiteQueryable<FrostPeerKeyBackup> OfContractAndOwner(string smartContractUID, string ownerAddress) =>
            GetDb().Query().Where(x => x.SmartContractUID == smartContractUID && x.OwnerAddress == ownerAddress).OrderBy(x => x.Id);

        /// <summary>An owner's backups.</summary>
        internal static ILiteQueryable<FrostPeerKeyBackup> OfOwner(string ownerAddress) =>
            GetDb().Query().Where(x => x.OwnerAddress == ownerAddress);

        /// <summary>Whether a backup is held for this owner and contract, without reading it.</summary>
        public static bool HasBackup(string ownerAddress, string smartContractUID)
        {
            try { return OfContractAndOwner(smartContractUID, ownerAddress).Exists(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to look up a FROST peer backup: {ex.Message}", "FrostPeerKeyBackup.HasBackup");
                return false;
            }
        }

        /// <summary>
        /// Save or update a peer's encrypted backup (upsert by OwnerAddress + SmartContractUID)
        /// </summary>
        public static bool SaveBackup(FrostPeerKeyBackup backup)
        {
            try
            {
                var db = GetDb();
                // What is held is judged by its group key alone: its blob is not read for that.
                var held = OfContractAndOwner(backup.SmartContractUID, backup.OwnerAddress).Select(x => new { x.Id, x.GroupPublicKey, x.CeremonyLeader }).FirstOrDefault();
                var existing = held == null ? null : new FrostPeerKeyBackup { Id = held.Id, GroupPublicKey = held.GroupPublicKey };

                if (existing == null)
                {
                    db.InsertSafe(backup);
                }
                else
                {
                    if (!CanReplace(existing, backup, out var refuseReason))
                    {
                        ErrorLogUtility.LogError($"[FROST Backup] REFUSED to overwrite backup for owner {backup.OwnerAddress}, contract {backup.SmartContractUID}: {refuseReason}",
                            "FrostPeerKeyBackup.SaveBackup");
                        return false;
                    }
                    backup.Id = existing.Id;
                    // The same backup sent again after this node's session for its ceremony is gone keeps the leader it was stored with.
                    if (backup.Unbound && string.IsNullOrEmpty(backup.CeremonyLeader)) backup.CeremonyLeader = held!.CeremonyLeader ?? "";
                    db.UpdateSafe(backup);
                }

                LogUtility.Log($"[FROST Backup] Stored backup for owner {backup.OwnerAddress}, contract {backup.SmartContractUID}",
                    "FrostPeerKeyBackup.SaveBackup");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to save FROST peer backup: {ex.Message}", "FrostPeerKeyBackup.SaveBackup");
                return false;
            }
        }

        /// <summary>
        /// After an unbound backup is stored, the owner's unbound backups are brought within their bounds:
        /// those past <see cref="UnboundGraceSeconds"/> are kept only while the owner has no more than
        /// <see cref="MaxUnboundBackupsPerOwner"/> unbound backups in all, the oldest going first; those within it are
        /// kept up to <see cref="MaxUnboundBackupsWithinGrace"/>, the newest going first. A backup about to be removed
        /// whose id has since come to name a contract (<paramref name="namesAContract"/>) whose snapshot this node is
        /// in (<see cref="OutsideSnapshot"/>) is kept as that contract's instead.
        /// The backups kept for their ceremony's leader (<see cref="MaxReservedBackupsPerLeader"/>,
        /// <see cref="MaxReservedLeaders"/>) are apart from all this: they are neither counted nor removed here.
        /// Returns how many were removed.
        /// </summary>
        public static int TrimUnbound(string ownerAddress, Func<string, bool> namesAContract) =>
            TrimUnbound(ownerAddress, namesAContract, TimeUtil.GetTime());

        internal static int TrimUnbound(string ownerAddress, Func<string, bool> namesAContract, long now, Func<string, decimal>? balanceOf = null)
        {
            try
            {
                var db = GetDb();
                // Counted by when each was stored: the blobs are not read for that.
                var unbound = OfOwner(ownerAddress).Where(x => x.Unbound).Select(x => new { x.Id, x.SmartContractUID, x.StoredTimestamp, x.CeremonyLeader }).ToList()
                    .OrderByDescending(x => x.StoredTimestamp).ThenByDescending(x => x.Id).ToList();

                var removed = 0;
                // A backup whose id names a contract by now is that contract's, where this node is in its snapshot, and
                // otherwise one this node is not to hold: either way it no longer awaits a contract.
                bool AwaitsNoContract(long id, string uid)
                {
                    if (!namesAContract(uid)) return false;
                    if (OutsideSnapshot(uid)) { if (db.Delete(id)) removed++; }
                    else if (db.FindById(id) is { } kept)
                    {
                        kept.Unbound = false;
                        db.UpdateSafe(kept);
                    }
                    return true;
                }

                // Each leader's newest, for the leaders that have room of their own. Only when more leaders have backups
                // here than have room: the backups that would hold it are looked up on chain first (a vault minted since,
                // whose backup was not sent again, needs no leader's room), and then the leaders' balances are read.
                var byLeader = unbound.Where(x => !string.IsNullOrEmpty(x.CeremonyLeader)).GroupBy(x => x.CeremonyLeader, StringComparer.Ordinal).ToList();
                if (byLeader.Count > MaxReservedLeaders)
                {
                    var settled = new HashSet<long>(byLeader.SelectMany(g => g.Take(MaxReservedBackupsPerLeader))
                        .Where(x => AwaitsNoContract(x.Id, x.SmartContractUID)).Select(x => x.Id));
                    if (settled.Count > 0)
                    {
                        unbound = unbound.Where(x => !settled.Contains(x.Id)).ToList();
                        byLeader = unbound.Where(x => !string.IsNullOrEmpty(x.CeremonyLeader)).GroupBy(x => x.CeremonyLeader, StringComparer.Ordinal).ToList();
                    }
                }
                if (byLeader.Count > MaxReservedLeaders)
                {
                    var read = balanceOf ?? (a => StateData.GetSpecificAccountStateTrei(a)?.Balance ?? 0M);
                    byLeader = byLeader.Select(g => (Group: g, Balance: read(g.Key))).OrderByDescending(x => x.Balance).ThenBy(x => x.Group.Min(r => r.Id))
                        .Take(MaxReservedLeaders).Select(x => x.Group).ToList();
                }
                var reserved = new HashSet<long>(byLeader.SelectMany(g => g.Take(MaxReservedBackupsPerLeader)).Select(x => x.Id));
                unbound = unbound.Where(x => !reserved.Contains(x.Id)).ToList();
                var young = unbound.Where(x => now - x.StoredTimestamp < UnboundGraceSeconds).ToList();
                var old = unbound.Where(x => now - x.StoredTimestamp >= UnboundGraceSeconds).ToList();

                // Newest first in both lists: the old ones past what the cap leaves them, and the young ones stored last.
                var giveWay = old.Skip(Math.Max(0, MaxUnboundBackupsPerOwner - young.Count))
                    .Concat(young.Take(Math.Max(0, young.Count - MaxUnboundBackupsWithinGrace)));

                foreach (var row in giveWay)
                {
                    if (AwaitsNoContract(row.Id, row.SmartContractUID)) continue;
                    if (db.Delete(row.Id)) removed++;
                }
                if (removed > 0)
                    LogUtility.Log($"[FROST Backup] Removed {removed} backup(s) of {ownerAddress} filed under ids that name no contract (cap {MaxUnboundBackupsPerOwner}, {MaxUnboundBackupsWithinGrace} within {UnboundGraceSeconds}s).", "FrostPeerKeyBackup.TrimUnbound");
                return removed;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Trimming unbound FROST peer backups of {ownerAddress} failed: {ex.Message}", "FrostPeerKeyBackup.TrimUnbound");
                return 0;
            }
        }

        /// <summary>
        /// Pure replacement rule: a stored backup with a known group public key may only be replaced
        /// by a backup for the SAME group public key.
        /// </summary>
        public static bool CanReplace(FrostPeerKeyBackup existing, FrostPeerKeyBackup incoming, out string reason)
        {
            reason = "";
            if (existing == null) return true;
            var existingGroup = existing.GroupPublicKey ?? "";
            var incomingGroup = incoming?.GroupPublicKey ?? "";
            if (!string.IsNullOrEmpty(existingGroup)
                && !string.Equals(existingGroup, incomingGroup, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"existing group key {existingGroup} != incoming {incomingGroup}";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Retrieve all backups stored for a specific owner address
        /// </summary>
        public static List<FrostPeerKeyBackup> GetBackupsForOwner(string ownerAddress)
        {
            try
            {
                return OfOwner(ownerAddress).ToList();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST peer backups for owner {ownerAddress}: {ex.Message}",
                    "FrostPeerKeyBackup.GetBackupsForOwner");
                return new List<FrostPeerKeyBackup>();
            }
        }

        /// <summary>
        /// Get a specific backup by owner address and smart contract UID
        /// </summary>
        public static FrostPeerKeyBackup? GetBackup(string ownerAddress, string smartContractUID)
        {
            try
            {
                return OfContractAndOwner(smartContractUID, ownerAddress).FirstOrDefault();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to get FROST peer backup: {ex.Message}",
                    "FrostPeerKeyBackup.GetBackup");
                return null;
            }
        }

        /// <summary>
        /// Delete all backups for a specific owner
        /// </summary>
        public static void DeleteBackupsForOwner(string ownerAddress)
        {
            try
            {
                var db = GetDb();
                db.DeleteManySafe(x => x.OwnerAddress == ownerAddress);
                LogUtility.Log($"[FROST Backup] Deleted all backups for owner {ownerAddress}",
                    "FrostPeerKeyBackup.DeleteBackupsForOwner");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to delete FROST peer backups: {ex.Message}",
                    "FrostPeerKeyBackup.DeleteBackupsForOwner");
            }
        }

        /// <summary>
        /// Remove backups whose owner has been absent from the active set for <see cref="StaleGraceSeconds"/>. The first
        /// sweep that misses an owner stamps <see cref="MissingSince"/> on its backups, a sweep that finds it again clears
        /// the stamp, and only a stamp older than the grace deletes. Called periodically to bound storage.
        /// </summary>
        public static int DeleteStaleBackups(List<string> activeValidatorAddresses, long? nowUnix = null)
        {
            try
            {
                var now = nowUnix ?? TimeUtil.GetTime();
                var db = GetDb();
                var activeSet = new HashSet<string>(activeValidatorAddresses);
                // Every backup's owner and stamp, without its blob; one whose stamp changes is read whole to be written back.
                var allBackups = db.Query().Select(x => new { x.Id, x.OwnerAddress, x.MissingSince }).ToList();
                var staleCount = 0;
                void Stamp(long id, long missingSince)
                {
                    if (db.FindById(id) is not { } whole) return;
                    whole.MissingSince = missingSince;
                    db.UpdateSafe(whole);
                }

                foreach (var backup in allBackups)
                {
                    if (activeSet.Contains(backup.OwnerAddress))
                    {
                        if (backup.MissingSince != 0)
                            Stamp(backup.Id, 0);
                    }
                    else if (backup.MissingSince == 0)
                    {
                        Stamp(backup.Id, now);
                    }
                    else if (now - backup.MissingSince > StaleGraceSeconds)
                    {
                        db.DeleteSafe(backup.Id);
                        staleCount++;
                    }
                }

                if (staleCount > 0)
                {
                    LogUtility.Log($"[FROST Backup] Cleaned up {staleCount} peer backups whose owner has been inactive for over {StaleGraceSeconds / 86400} days",
                        "FrostPeerKeyBackup.DeleteStaleBackups");
                }

                return staleCount;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to delete stale FROST peer backups: {ex.Message}",
                    "FrostPeerKeyBackup.DeleteStaleBackups");
                return 0;
            }
        }

        /// <summary>
        /// Get total count of stored peer backups (for monitoring/logging)
        /// </summary>
        public static int GetBackupCount()
        {
            try
            {
                var db = GetDb();
                return db.Count();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to count FROST peer backups: {ex.Message}",
                    "FrostPeerKeyBackup.GetBackupCount");
                return 0;
            }
        }

        #endregion
    }
}
