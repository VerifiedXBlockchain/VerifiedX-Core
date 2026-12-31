using LiteDB;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The content of a re-key transaction (<see cref="TransactionType.VBTC_V2_VAULT_REKEY"/>): the vault, and the proof
    /// of the key ceremony that made its new key. Sender-less, like a report: the authority is the attestations of the
    /// ceremony's participants inside the proof.
    /// </summary>
    public sealed class BtcRekey
    {
        [JsonProperty(Order = 1)] public int V { get; set; } = 1;
        /// <summary>The vault being moved to a new key.</summary>
        [JsonProperty(Order = 2)] public string ContractUID { get; set; } = "";
        /// <summary>The key ceremony's proof (<see cref="FrostDkgAttestation.Proof"/>, as text): its ContractUID is the new key's UID.</summary>
        [JsonProperty(Order = 3)] public string DKGProof { get; set; } = "";

        private static readonly JsonSerializerSettings Canonical = new()
        {
            NullValueHandling = NullValueHandling.Ignore,
            Formatting = Formatting.None,
            MissingMemberHandling = MissingMemberHandling.Error,
        };

        public string ToCanonicalJson() => JsonConvert.SerializeObject(this, Canonical);

        /// <summary>Parses a re-key transaction's Data. False unless the text is exactly the canonical form of what it parses to.</summary>
        public static bool TryParse(string? data, out BtcRekey? rekey, out string? reason)
        {
            rekey = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(data)) { reason = "a re-key carries no data"; return false; }
            try { rekey = JsonConvert.DeserializeObject<BtcRekey>(data, Canonical); }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { reason = $"the re-key does not parse: {ex.Message}"; return false; } // that one is this node's own: the re-key is lost here alone
            if (rekey == null) { reason = "the re-key does not parse"; return false; }
            if (!string.Equals(rekey.ToCanonicalJson(), data, StringComparison.Ordinal))
            {
                rekey = null;
                reason = "the re-key is not in its canonical form";
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// A vault's keys (docs/PLAN-vBTC-Bitcoin-Attestation.md, 8.8).
    ///
    /// A vault's Bitcoin is held by a threshold key whose shares the validators of its creation hold. Validators leave:
    /// below the key's threshold of holders who still run, nothing of the vault can ever be signed again, a withdrawal
    /// fixed on its coins can be neither paid nor given up, and the Bitcoin is gone for good. So a vault is moved to a
    /// new key before that, while its old key still signs:
    /// <list type="number">
    /// <item><b>Health.</b> Every <see cref="HealthCheckBlocks"/> blocks (and at each epoch start) each vault key is
    /// looked at: of its holders, how many are active validators whose stake is bonded with no exit. When half of the
    /// holders it can spare above its threshold are gone, the key is due for replacement, and stays due until it is
    /// replaced (<see cref="CheckHealth"/>). The rule reads the chain only.</item>
    /// <item><b>Re-key.</b> While a key is due, a key ceremony among the validators of the day makes a new one, under
    /// a new UID of its own: the participants are eligible validators as for a creation, at least 67% of them take
    /// part, the key signs with 67% of its holders, and every attestation names the vault. Anyone may lead it and
    /// submit the result; validators do so on their own, in turns (<see cref="BtcVaultKeyService"/>). The new key
    /// becomes the vault's current key.</item>
    /// <item><b>Sweep.</b> The old key's coins are sent to the new key by transactions fixed by rule, signed by the
    /// old key's holders like any withdrawal (BtcWithdrawals.Sweeps.cs).</item>
    /// </list>
    /// Nothing here is decided by an appointed node: who holds a key, when it is due and what the new key must satisfy
    /// are read from the chain, and the leader of a ceremony chooses nothing.
    /// </summary>
    public static partial class BtcVaultKeys
    {
        // ── Which key ────────────────────────────────────────────────────────────────

        /// <summary>
        /// The key a UID names: a key's own UID (the vault's UID for its first key), or a vault's UID for its first key.
        /// Null when the chain watches no such key.
        /// </summary>
        public static VaultDepositScriptRow? KeyRow(string? uid, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            var byKey = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindOne(x => x.KeyUID == uid);
            return byKey ?? BtcAttestStore.FirstScriptRowForVault(uid, db);
        }

        /// <summary>The vault a key UID belongs to (a vault's own UID answers itself); null when none.</summary>
        public static string? VaultOf(string? uid, LiteDatabase? db = null) => KeyRow(uid, db)?.SmartContractUID;

        /// <summary>The UID the holders file this key's shares under.</summary>
        public static string KeyUidOf(VaultDepositScriptRow key) => string.IsNullOrEmpty(key.KeyUID) ? key.SmartContractUID : key.KeyUID;

        /// <summary>The holders of a key (from the contract for a first key recorded without them).</summary>
        public static List<string> Holders(VaultDepositScriptRow key) => HoldersOf(key, null);

        private static List<string> HoldersOf(VaultDepositScriptRow key, HealthCount? count)
        {
            if (key.Holders is { Count: > 0 }) return key.Holders;
            return FeatureOf(key, count)?.ValidatorAddressesSnapshot?
                       .Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList()
                   ?? new List<string>();
        }

        /// <summary>
        /// Those of a key's holders that a list kept in memory names, for whoever asks it for an address. The key's row holds every name the
        /// vault's code gave, however many and however long: a name longer than an address can be is left out, and of more names than any
        /// key ceremony has every one that is no address. Nobody asks for those, so it answers as the row does.
        /// </summary>
        internal static IEnumerable<string> HoldersToKeep(IReadOnlyCollection<string> holders)
        {
            var asACeremonyHas = holders.Count <= FrostDkgAttestation.MaxParticipants;
            return holders.Where(h => h?.Length <= FrostDkgAttestation.MaxNameChars && (asACeremonyHas || AddressValidateUtility.IsAddressAmongNames(h)));
        }

        /// <summary>How many of a key's holders sign together.</summary>
        public static int MinSigners(VaultDepositScriptRow key) => ThresholdOf(key, null);

        private static int ThresholdOf(VaultDepositScriptRow key, HealthCount? count)
        {
            if (key.MinSigners > 0) return key.MinSigners;
            var feature = FeatureOf(key, count);
            var attested = FrostDkgAttestation.ParseProof(feature?.DKGProof)?.Threshold ?? 0;
            return attested > 0 ? attested : FrostDkgAttestation.ThresholdFor(HoldersOf(key, count).Count, feature?.RequiredThreshold ?? 0);
        }

        /// <summary>The key's public key, hex.</summary>
        public static string? GroupKey(VaultDepositScriptRow key) =>
            !string.IsNullOrEmpty(key.GroupKeyHex) ? key.GroupKeyHex : VBTCChainView.GetVault(key.SmartContractUID)?.Feature.FrostGroupPublicKey;

        /// <summary>
        /// The one key the given coins are all held under; null when they are not (or there are none). With <paramref name="under"/>
        /// (a key's script), null too when that is another key: found at the first coin, without reading the rest.
        /// </summary>
        public static VaultDepositScriptRow? KeyOfCoins(IEnumerable<string> outpoints, LiteDatabase? db = null, string? under = null) =>
            ReadKeyOfCoins(outpoints, db, under, null);

        // The caller has just read this key from the same store. Its script is the primary key.
        internal static bool CoinsUnderCurrentKey(IEnumerable<string> outpoints, VaultDepositScriptRow current) =>
            ReadKeyOfCoins(outpoints, null, current.ScriptHex, current) != null;

        private static VaultDepositScriptRow? ReadKeyOfCoins(IEnumerable<string> outpoints, LiteDatabase? db, string? under, VaultDepositScriptRow? current)
        {
            VaultDepositScriptRow? key = null;
            foreach (var outpoint in outpoints)
            {
                var coin = BtcAttestStore.Coin(outpoint, db);
                // Match ScriptRow's lookup exactly. In particular a coin without a script still uses the first key.
                var row = current != null && coin?.ScriptHex is { Length: > 0 } script && script.ToLowerInvariant() == current.ScriptHex
                    ? current : BtcAttestStore.ScriptRowOfCoin(coin, db);
                if (row == null || (under != null && !string.Equals(under, row.ScriptHex, StringComparison.Ordinal))) return null;
                if (key == null) key = row;
                else if (!string.Equals(key.ScriptHex, row.ScriptHex, StringComparison.Ordinal)) return null;
            }
            return key;
        }

        // ── Health ─────────────────────────────────────────────────────────────────

        /// <summary>How often the keys' holders are counted, in VFX blocks (about twenty minutes).</summary>
        public const int HealthCheckBlocks = 100;

        /// <summary>
        /// Holders a key may lose before it is replaced: half of those it can spare above its threshold, at least one.
        /// The other half is the time the replacement takes (a ceremony, then the old key signs the sweep).
        /// </summary>
        public static int SpareBeforeRekey(int holders, int minSigners) => Math.Max(1, (holders - minSigners + 1) / 2);

        /// <summary>
        /// A holder that counts: an active validator now, its stake bonded and no exit in force (a seat that asked to leave is in the
        /// registry no more, and its exit is recorded at its exit point). A bond slashed by a block below the
        /// height holds nothing (ValidatorBond.Holds), so from the block after a slash the share counts as gone.
        /// From Globals.CeremonyLivenessHeight a holder of an S3C key (<paramref name="s3c"/>) also counts once it has exited while
        /// its bond still holds the stake: the chain never replaces an S3C key, its holders keep their shares and are still
        /// asked to sign after an exit, and an exited validator sends no heartbeat. Counted out, a pool's own exits froze the
        /// vault's withdrawals for everyone holding its vBTC.
        /// From Globals.KeyHoldersBySeatHeight a public key's holder is active too while the seats hear from it
        /// (<paramref name="heard"/>, ValidatorSeats.HeardFrom, less those that asked to leave): the block committee chooses which
        /// heartbeats blocks carry, and leaving the other seats' out for a registry window had every public vault read as unable to sign.
        /// </summary>
        private static bool IsHealthy(string address, HashSet<string> active, HashSet<string>? heard, long height, LiteDatabase? db, bool s3c = false)
        {
            if (s3c && height >= Globals.CeremonyLivenessHeight && VerifiedXCore.Services.ValidatorBond.Active(height)
                && VerifiedXCore.Services.ValidatorBond.Row(address, db) is { ExitHeight: not 0 } exited)
                return VerifiedXCore.Services.ValidatorBond.Holds(exited, height, db);
            if (!active.Contains(address) && (s3c || heard?.Contains(address) != true)) return false;
            if (!VerifiedXCore.Services.ValidatorBond.Active(height)) return true;
            var bond = VerifiedXCore.Services.ValidatorBond.Row(address, db);
            return bond != null && bond.ExitHeight == 0 && VerifiedXCore.Services.ValidatorBond.Holds(bond, height, db);
        }

        private static TokenizationV2Feature? FeatureOf(VaultDepositScriptRow key, HealthCount? count) =>
            count == null ? VBTCChainView.GetVault(key.SmartContractUID)?.Feature : count.Feature(key);

        /// <summary>
        /// Whether the key's vault is an S3C vault: as the key's row keeps it (recorded from Globals.KeyClassRecordedHeight; a vault's
        /// code does not change once it is made), otherwise as the vault reads. Null when there is no vault to read.
        /// </summary>
        private static bool? ClassOf(VaultDepositScriptRow key, HealthCount? count) =>
            !ReadEveryVaultForTests && key.S3C is { } kept ? kept : FeatureOf(key, count)?.IsS3C;

        internal static long HealthVaultReadsForTests => Interlocked.Read(ref _healthVaultReads);
        private static long _healthVaultReads;

        /// <summary>Tests only: every key's vault is read for its class, whether or not the class can change what the key counts, and whatever its row keeps.</summary>
        internal static bool ReadEveryVaultForTests;

        /// <summary>
        /// Which holders of vault keys count at one block, as <see cref="CheckHealth"/> counts them. It reads committed blocks and
        /// state only and writes nothing, so block validation counts a key at a check block as that block's apply stores it
        /// (<see cref="HealthyHoldersAt"/>).
        /// </summary>
        internal sealed class HealthCount
        {
            // Only the keys' counts and due marks change during a count. Look up a vault once for the
            // stagger pick, room checks, legacy key fields and all its current and retired keys together.
            private readonly Dictionary<string, TokenizationV2Feature?> _features = new(StringComparer.Ordinal);

            public TokenizationV2Feature? Feature(VaultDepositScriptRow key)
            {
                var uid = key.SmartContractUID;
                if (_features.TryGetValue(uid, out var feature)) return feature;
                Interlocked.Increment(ref _healthVaultReads);
                return _features[uid] = VBTCChainView.GetVault(uid)?.Feature;
            }

            private readonly long _height;
            private readonly LiteDatabase? _db;
            private readonly HashSet<string> _active;
            /// <summary>The seats that are online by the seats' own word, whatever blocks carried, less those that asked to leave; null below Globals.KeyHoldersBySeatHeight.</summary>
            private readonly HashSet<string>? _heard;
            // Each validator is looked at once per count, however many keys it holds a share of: the same validators
            // hold most keys, and a lookup per key and holder grew with vaults times validators (fourth review, round 2).
            // Nothing changes the bonds while the count runs.
            // Keyed by the key's class too: an exited holder counts for an S3C key while its bond holds, never for a public one.
            private readonly Dictionary<(string Address, bool S3C), bool> _healthyByAddress = new();

            /// <summary>
            /// From Globals.MigrateFirstHeight a seat that asked to leave counts as gone in every current key it holds, and each
            /// such key is due: it is replaced and swept without the seat before the seat's exit point is served.
            /// </summary>
            public HashSet<string> Leaving { get; }

            public HealthCount(long vfxHeight, LiteDatabase? db)
            {
                _height = vfxHeight;
                _db = db;
                Leaving = VerifiedXCore.Services.ValidatorSeats.Leaving(vfxHeight, db);
                _active = new HashSet<string>(VBTCValidatorRegistry.GetActiveValidatorsAt(vfxHeight - 1)
                    .Where(v => v != null && v.IsActive && !string.IsNullOrEmpty(v.ValidatorAddress)).Select(v => v.ValidatorAddress), StringComparer.Ordinal);
                _heard = VerifiedXCore.Services.ValidatorSeats.HeardFrom(vfxHeight, db);
                _heard?.ExceptWith(Leaving);                                                      // its own exit took it out of the registry, not the committee
            }

            private bool Counts(string address, bool s3c)
            {
                if (!_healthyByAddress.TryGetValue((address, s3c), out var counts))
                    _healthyByAddress[(address, s3c)] = counts = IsHealthy(address, _active, _heard, _height, _db, s3c);
                return counts;
            }

            private readonly Dictionary<string, bool> _classMatters = new(StringComparer.Ordinal);

            /// <summary>
            /// Whether a holder can count otherwise for an S3C key than for a public one (<see cref="IsHealthy"/>): only one that has
            /// exited while the bonds apply, or one the seats heard from that is not active. For any other both take the same path.
            /// Neither count is worked out for this: a holder's S3C count is worked out only for a key whose class is S3C.
            /// </summary>
            private bool ClassMatters(string address)
            {
                if (_classMatters.TryGetValue(address, out var matters)) return matters;
                matters = (!_active.Contains(address) && _heard?.Contains(address) == true)
                    || (VerifiedXCore.Services.ValidatorBond.Active(_height)
                        && VerifiedXCore.Services.ValidatorBond.Row(address, _db) is { ExitHeight: not 0 });
                return _classMatters[address] = matters;
            }

            /// <summary>Whether the key's vault is an S3C vault (<see cref="ClassOf(VaultDepositScriptRow, HealthCount?)"/>).</summary>
            public bool? ClassOf(VaultDepositScriptRow key) => BtcVaultKeys.ClassOf(key, this);

            /// <summary>
            /// Whether <paramref name="key"/> counts as an S3C vault's, from Globals.CeremonyLivenessHeight (below it the class changes
            /// nothing). Its class is asked for only when one of <paramref name="holders"/> counts otherwise by it: a key held by
            /// none of those counts alike either way, and its vault is not read for it.
            /// </summary>
            private bool S3C(VaultDepositScriptRow key, List<string> holders) =>
                _height >= Globals.CeremonyLivenessHeight && (ReadEveryVaultForTests || holders.Any(ClassMatters)) && ClassOf(key) == true;

            /// <summary>The holders of a current key that count: a holder asked to leave does not.</summary>
            public int Current(VaultDepositScriptRow key, List<string> holders)
            {
                var s3c = S3C(key, holders);
                return holders.Count(h => Counts(h, s3c) && !Leaving.Contains(h));
            }

            /// <summary>The holders of a retired key that count.</summary>
            public int Retired(VaultDepositScriptRow key, List<string> holders)
            {
                var s3c = S3C(key, holders);
                return holders.Count(h => Counts(h, s3c));
            }
        }

        /// <summary>
        /// The blocks whose start runs <see cref="CheckHealth"/> (BtcAttestApply.OnBlockStart, from the recording height): every
        /// <see cref="HealthCheckBlocks"/> blocks, the first block of every epoch, and Globals.RekeyDueTimeBackfillHeight itself.
        /// </summary>
        public static bool IsHealthCheckBlock(long vfxHeight) =>
            vfxHeight % HealthCheckBlocks == 0 || BtcAttestRules.IsEpochStart(vfxHeight) || vfxHeight == Globals.RekeyDueTimeBackfillHeight;

        /// <summary>
        /// How many holders of <paramref name="key"/> count at <paramref name="vfxHeight"/>, as <see cref="CheckHealth"/> stores it
        /// when it runs at the start of that block; null when it leaves the key's count as it is (no holders, no threshold, or a
        /// retired key below Globals.RetiredKeyHealthHeight). Writes nothing.
        /// </summary>
        public static int? HealthyHoldersAt(VaultDepositScriptRow key, long vfxHeight, LiteDatabase? db = null) =>
            HealthyHoldersWith(key, new HealthCount(vfxHeight, db), vfxHeight);

        /// <summary><see cref="HealthyHoldersAt"/> on a count of the block at <paramref name="vfxHeight"/>, shared by the keys it checks.</summary>
        private static int? HealthyHoldersWith(VaultDepositScriptRow key, HealthCount count, long vfxHeight)
        {
            var holders = HoldersOf(key, count);
            if (holders.Count == 0 || ThresholdOf(key, count) <= 0) return null;
            if (key.RetiredAtVfxHeight == 0) return count.Current(key, holders);
            return vfxHeight >= Globals.RetiredKeyHealthHeight ? count.Retired(key, holders) : null;
        }

        /// <summary>
        /// <see cref="CannotSignRefusal(string?, long, LiteDatabase?)"/> for every vault one operation looks at in the block at a
        /// height (one transaction's validation, one plan): the holders are counted once for the operation, as
        /// <see cref="CheckHealth"/> counts them once for a block, and each vault is judged once. It lives only as long as the
        /// operation: nothing is kept between operations, so a later block, a rollback or a replay always counts afresh.
        /// </summary>
        public sealed class CannotSignAt
        {
            private readonly long _atHeight;
            private readonly LiteDatabase? _db;
            private readonly bool _countsAtThisBlock;
            private HealthCount? _count;
            private readonly Dictionary<string, string?> _byVault = new(StringComparer.Ordinal);

            // From Globals.KeyClassRecordedHeight the block's start counts some of the keys only (CountHealthSlice): those after this
            // script, through that one (null: to the last). Null when the block counts none, or its start has already counted.
            private readonly (string After, string? Through)? _slice;

            public CannotSignAt(long atHeight, LiteDatabase? db = null)
            {
                _atHeight = atHeight;
                _db = db;
                _countsAtThisBlock = atHeight >= Globals.CheckBlockHealthHeight && BtcAttestRules.Recording(atHeight)
                    && (atHeight >= Globals.KeyClassRecordedHeight ? (_slice = SliceCountedAt(atHeight, db)) != null : IsHealthCheckBlock(atHeight));
            }

            private bool CountedHere(VaultDepositScriptRow key)
            {
                if (_slice is not { } slice) return true;
                var collation = (_db ?? BtcAttestStore.Db).Collation;
                return collation.Compare(key.ScriptHex, slice.After) > 0 && (slice.Through == null || collation.Compare(key.ScriptHex, slice.Through) <= 0);
            }

            /// <summary>Why nothing new may be debited for the vault's Bitcoin in the block; null when its key can sign.</summary>
            public string? Refusal(string? scUID)
            {
                if (string.IsNullOrEmpty(scUID)) return null;
                if (_byVault.TryGetValue(scUID, out var known)) return known;
                return _byVault[scUID] = Judge(scUID);
            }

            private string? Judge(string scUID)
            {
                var key = _db == null ? VaultKeyCheckReads.CurrentKey(scUID) : BtcAttestStore.ScriptRowForVault(scUID, _db); // once per vault in a check
                if (key == null) return null;
                var healthy = key.HealthyHolders;
                if (_countsAtThisBlock && CountedHere(key) && HealthyHoldersWith(key, _count ??= new HealthCount(_atHeight, _db), _atHeight) is { } counted)
                    healthy = counted;
                return CannotSignWith(scUID, key, healthy, _count);
            }
        }

        /// <summary>
        /// Every <see cref="HealthCheckBlocks"/> blocks: how many holders of each vault's current key still count, and whether the key is
        /// due for replacement. The registry and the bonds read committed blocks and state only, so every node writes the
        /// same. A row is written only when what it says changes. Below Globals.KeyClassRecordedHeight; from it the count goes
        /// through the keys a bounded number a block (<see cref="CountHealthSlice"/>).
        /// </summary>
        public static void CheckHealth(long vfxHeight, LiteDatabase? db = null, long blockTimestamp = 0)
        {
            var judge = new HealthJudge(vfxHeight, db, blockTimestamp);
            judge.Stagger = judge.Rooms?.StaggerPick(db, judge.Count);
            foreach (var key in Counted((db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                         .Find(x => x.RetiredAtVfxHeight == 0).OrderBy(x => x.ScriptHex, StringComparer.Ordinal).ToList()))
                judge.Current(key);

            // From the height retired keys are counted too: retired, a key kept the count it had, and the coins under it (its
            // sweep not yet spent, or a payment made to its address since) went on backing the vault's vBTC after too few of
            // its holders were left to move them. The mark does not depend on the coins, so a payment to an emptied key is
            // left out from the block it is credited in.
            if (vfxHeight >= Globals.RetiredKeyHealthHeight)
                foreach (var key in Counted((db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                             .Find(x => x.RetiredAtVfxHeight > 0).OrderBy(x => x.ScriptHex, StringComparer.Ordinal).ToList()))
                    judge.Retired(key);
            judge.SaveChanges();
        }

        private static List<VaultDepositScriptRow> Counted(List<VaultDepositScriptRow> rows)
        {
            Interlocked.Add(ref _healthRowsRead, rows.Count);
            return rows;
        }

        /// <summary>
        /// The most key rows, current and retired, one block's count goes through from Globals.KeyClassRecordedHeight. Read and judged
        /// with nothing to write, a row takes about 10 to 25 microseconds (4 to 60 holders, Release): a block's count stays near
        /// 25 ms however many keys the chain has. A count of every key takes the keys / this many blocks.
        /// </summary>
        public const int HealthRowsPerBlock = 1_000;
        /// <summary>Tests only: another number of rows a block.</summary>
        internal static int? HealthRowsPerBlockForTests;
        private static int RowsPerBlock => HealthRowsPerBlockForTests ?? HealthRowsPerBlock;
        internal static long HealthRowsReadForTests => Interlocked.Read(ref _healthRowsRead);
        private static long _healthRowsRead;

        /// <summary>The key rows after <paramref name="after"/> in script order (the store's), one more than a block counts.</summary>
        private static List<VaultDepositScriptRow> RowsAfter(string after, LiteDatabase? db)
        {
            var rows = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(VerifiedXCore.Data.DbQuery.GT("_id", after), 0, RowsPerBlock + 1).ToList();
            Interlocked.Add(ref _healthRowsRead, rows.Count);
            return rows;
        }

        /// <summary>
        /// Node-local: the last key the block counts after a script, kept while no key row is written and the store's writes are not
        /// committed (a written stamp can be seen before its rows are).
        /// </summary>
        private static (LiteDatabase Db, long Version, long Commits, string After, int Rows, string? Through)? _sliceEnd;
        private static readonly object _sliceEndGate = new();

        /// <summary>
        /// Which keys the start of the block at <paramref name="height"/> counts, from Globals.KeyClassRecordedHeight
        /// (<see cref="CountHealthSlice"/>), read from the state before it: those after one script through another (null: to the last).
        /// Null when it counts none, and once its start has counted (the rows then hold what it counted).
        /// </summary>
        internal static (string After, string? Through)? SliceCountedAt(long height, LiteDatabase? db = null)
        {
            var pass = BtcAttestStore.GetMeta(db)?.Health;
            if (pass != null && pass.At == height) return null;
            var under = pass is { Since: > 0 };
            if (!under && !IsHealthCheckBlock(height)) return null;
            var after = under ? pass!.After ?? "" : "";
            var d = db ?? BtcAttestStore.Db;
            lock (_sliceEndGate)
            {
                var (version, commits) = (BtcAttestStore.ScriptsVersion, BtcAttestStore.Commits); // before the rows
                if (_sliceEnd is { } kept && ReferenceEquals(kept.Db, d) && kept.Version == version && kept.Commits == commits && kept.After == after && kept.Rows == RowsPerBlock)
                    return (after, kept.Through);
                var rows = RowsAfter(after, db);
                var through = rows.Count <= RowsPerBlock ? null : rows[RowsPerBlock - 1].ScriptHex;
                _sliceEnd = (d, version, commits, after, RowsPerBlock, through);
                return (after, through);
            }
        }

        /// <summary>
        /// From Globals.KeyClassRecordedHeight, at the start of every block: the count of the keys' holders, a bounded part a block. A
        /// count begins in a block that counts the keys (<see cref="IsHealthCheckBlock"/>) when none is under way, and goes through
        /// every key row, current and retired, in script order, <see cref="HealthRowsPerBlock"/> a block, from its first block on; it
        /// ends in the block that reaches the last row, and the next begins at the next such block after it. Each key is judged as
        /// <see cref="CheckHealth"/> judges it, with the holders and seats of the block that counts it, and is written (its count, its
        /// due or stranded mark) in that block. A key recorded behind the place is counted in the next count. The key off the pair to
        /// fall due (the stagger pick) is the one the count before found, as its blocks left the keys (none in the first count that
        /// takes more than a block); a count that goes through every key in its first block picks as CheckHealth does. Where it has
        /// got to is kept in the state (AttestationMetaRow.Health). With more than HealthCheckBlocks x HealthRowsPerBlock rows a count
        /// takes longer than the blocks between two check blocks, and the next begins at the first check block after it ends.
        /// </summary>
        public static void CountHealthSlice(long vfxHeight, LiteDatabase? db = null, long blockTimestamp = 0)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return;
            var pass = meta.Health ?? new HealthPass();
            var under = pass.Since > 0;
            if (!under && !IsHealthCheckBlock(vfxHeight)) return;
            if (!under) (pass.Since, pass.After, pass.PickHeld, pass.PickBest, pass.PickBestRoom) = (vfxHeight, null, false, null, 0);
            var rows = RowsAfter(pass.After ?? "", db);
            var last = rows.Count <= RowsPerBlock;
            if (!last) rows.RemoveAt(rows.Count - 1);
            var judge = new HealthJudge(vfxHeight, db, blockTimestamp);
            judge.Stagger = pass.Pick;
            if (!under && last && judge.Rooms is { } every)
            {
                // Every key in this block: picked from them as they are before any is judged, as CheckHealth picks.
                var now = new HealthPass();
                foreach (var key in rows.Where(k => k.RetiredAtVfxHeight == 0)) Seen(now, key, every, judge.Count, vfxHeight);
                judge.Stagger = now.PickHeld ? null : now.PickBest;
            }
            foreach (var key in rows)
            {
                if (key.RetiredAtVfxHeight == 0) judge.Current(key);
                else if (vfxHeight >= Globals.RetiredKeyHealthHeight) judge.Retired(key);
            }
            judge.SaveChanges();
            // What the next count picks, from these keys as this block left them: one it made due holds the pick back.
            if (judge.Rooms is { } rooms)
                foreach (var key in rows.Where(k => k.RetiredAtVfxHeight == 0)) Seen(pass, key, rooms, judge.Count, vfxHeight);
            pass.At = vfxHeight;
            if (last)
            {
                pass.Pick = pass.PickHeld ? null : pass.PickBest;
                (pass.Since, pass.After, pass.PickHeld, pass.PickBest, pass.PickBestRoom) = (0, null, false, null, 0);
            }
            else pass.After = rows[^1].ScriptHex;
            meta.Health = pass;
            BtcAttestStore.SaveMeta(meta, db);
        }

        /// <summary>A current key, as <see cref="SeatRooms.StaggerPick"/> looks at it, added to what the count has found for the pick.</summary>
        private static void Seen(HealthPass pass, VaultDepositScriptRow key, SeatRooms rooms, HealthCount count, long height)
        {
            var holders = HoldersOf(key, count);
            var threshold = ThresholdOf(key, count);
            if (holders.Count == 0 || threshold <= 0 || !SeatRooms.OffThePair(holders, threshold) || count.ClassOf(key) == true) return;
            if (key.RekeyDueSinceVfxHeight > 0)
            {
                if (height < Globals.StaggerMoveOnHeight || height - key.RekeyDueSinceVfxHeight < Globals.RekeyBudgetBlocks) pass.PickHeld = true;
                return;
            }
            var room = rooms.Room(holders, threshold);
            if (pass.PickBest == null || room < pass.PickBestRoom || (room == pass.PickBestRoom && string.CompareOrdinal(key.ScriptHex, pass.PickBest) < 0))
                (pass.PickBest, pass.PickBestRoom) = (key.ScriptHex, room);
        }

        /// <summary>What one block's count of the keys judges a key by, and what it writes on it.</summary>
        private sealed class HealthJudge
        {
            private readonly long _height;
            private readonly LiteDatabase? _db;
            private readonly long _timestamp;
            public SeatRooms? Rooms { get; }
            public HealthCount Count { get; }
            /// <summary>The key off the pair to fall due now (<see cref="SeatRooms.StaggerPick"/>), as the count was given it.</summary>
            public string? Stagger { get; set; }
            // Who a re-key ceremony at this block could include, as a re-key here is judged (Refusal): saved on each key that
            // falls due in it, from Globals.ReplacedKeyCoinsHeight. Worked out once, only if a key falls due.
            private List<string>? _eligibleNow;

            public HealthJudge(long height, LiteDatabase? db, long timestamp)
            {
                (_height, _db, _timestamp) = (height, db, timestamp);
                Rooms = SeatRooms.For(height, db);
                Count = new HealthCount(height, db);
            }

            private List<string> EligibleNow() => _eligibleNow ??= FrostDkgAttestation.Canonical(FrostDkgAttestation.EligibleSet(false, _height,
                () => VerifiedXCore.Services.ValidatorBond.CeremonyEligibleBefore(VBTCValidatorRegistry.GetActiveValidatorsAt(_height - 1), _height, _db)));

            // A count changes no holder list or creation or retirement height. Finish all exited holders'
            // bond checks before a save invalidates the index that answers FirstBlockNotListing.
            private readonly List<(VaultDepositScriptRow Key, string? Message)> _changes = new();

            public void SaveChanges()
            {
                foreach (var (key, message) in _changes)
                {
                    BtcAttestStore.SaveScript(key, _db);
                    if (message != null) SCLogUtility.Log(message, "BtcVaultKeys.CheckHealth()");
                }
            }

            /// <summary>Counts a current key, marks it due or not, and queues it for saving when that changes.</summary>
            public void Current(VaultDepositScriptRow key)
            {
                var (vfxHeight, count, rooms, leaving) = (_height, Count, Rooms, Count.Leaving);
                var holders = HoldersOf(key, count);
                var threshold = ThresholdOf(key, count);
                if (holders.Count == 0 || threshold <= 0) return;
                var healthy = count.Current(key, holders);
                var due = healthy < threshold + SpareBeforeRekey(holders.Count, threshold)
                    || (leaving.Count > 0 && holders.Any(leaving.Contains))
                    // From the seats' roles height keys off the pair move to it one at a time (below), not all at once: a key
                    // below the floor is off the pair too, and the rooms rule makes any key due at once that lacks the room.
                    || (FrostDkgAttestation.KeyFloorActive(vfxHeight) && BelowFloor(key, holders.Count, threshold, vfxHeight, count)
                        && (rooms == null || !SeatRooms.OffThePair(holders, threshold)))
                    || (rooms == null && AbovePair(key, holders.Count, threshold, vfxHeight, count))
                    || (rooms != null && rooms.Due(key, holders, threshold, Stagger, count));
                if (!due && key.RekeyDueSinceVfxHeight > 0 && healthy < holders.Count) due = true; // once due, due until replaced
                if (!due && key.MoveRequestedAtVfxHeight > 0 && key.RekeyDueSinceVfxHeight > 0) due = true; // its owner asked to move it
                var dueSince = due ? (key.RekeyDueSinceVfxHeight > 0 ? key.RekeyDueSinceVfxHeight : vfxHeight) : 0;
                // The time of the block it falls due in, kept from the height (the block being applied: its time is known
                // to every node, which the block store's copy of it is not).
                // A key already due with no time kept (it fell due before RekeyDueTimeHeight) takes this block's time from
                // RekeyDueTimeBackfillHeight: its re-key's ceremony was otherwise held to no lower bound on any node.
                var dueTime = !due ? 0 : key.RekeyDueSinceVfxHeight > 0
                    ? (key.RekeyDueSinceTimestamp == 0 && vfxHeight >= Globals.RekeyDueTimeBackfillHeight && vfxHeight >= Globals.RekeyDueTimeHeight ? _timestamp : key.RekeyDueSinceTimestamp)
                    : vfxHeight >= Globals.RekeyDueTimeHeight ? _timestamp : 0;
                if (key.HealthyHolders == healthy && key.RekeyDueSinceVfxHeight == dueSince && key.RekeyDueSinceTimestamp == dueTime) return;
                key.HealthyHolders = healthy;
                key.HealthCheckedAtVfxHeight = vfxHeight;
                if (dueSince == 0) key.EligibleWhenDue = null;
                else if (key.RekeyDueSinceVfxHeight == 0 && vfxHeight >= Globals.ReplacedKeyCoinsHeight) key.EligibleWhenDue = EligibleNow();
                key.RekeyDueSinceVfxHeight = dueSince;
                key.RekeyDueSinceTimestamp = dueTime;
                _changes.Add((key, due ? $"Vault {key.SmartContractUID}: {healthy} of the {holders.Count} holders of its key (generation {key.Generation}) still count; {threshold} sign. A new key is due." : null));
            }

            /// <summary>Counts a retired key, marks it stranded or not, and queues it for saving when that changes.</summary>
            public void Retired(VaultDepositScriptRow key)
            {
                var holders = HoldersOf(key, Count);
                var threshold = ThresholdOf(key, Count);
                if (holders.Count == 0 || threshold <= 0) return;
                var healthy = Count.Retired(key, holders);
                var stranded = healthy < threshold;
                var since = stranded ? (key.StrandedSinceVfxHeight > 0 ? key.StrandedSinceVfxHeight : _height) : 0;
                if (key.HealthyHolders == healthy && key.StrandedSinceVfxHeight == since) return;
                key.HealthyHolders = healthy;
                key.HealthCheckedAtVfxHeight = _height;
                key.StrandedSinceVfxHeight = since;
                _changes.Add((key, stranded ? $"Vault {key.SmartContractUID}: {healthy} of the {holders.Count} holders of its retired key (generation {key.Generation}) still count; {threshold} sign. Coins under it no longer back the vault's vBTC." : null));
            }
        }

        /// <summary>
        /// When a public vault's key is due from Globals.SeatRolesHeight (trust model of 3 December 2026, section 5.3): judged
        /// against the seats, by how much more it can lose.
        /// <list type="bullet">
        /// <item><b>Gone:</b> holders that are not seats in force (past their exit point, suspended or ejected), seats among
        /// them with no sign of life for <see cref="Globals.SeatWatchBlocks"/> (from Globals.KeyHoldersBySeatHeight only those the seats
        /// did not hear from either, ValidatorSeats.HeardFrom), and from Globals.SlashBurnHeight seats slashed by
        /// a block below the height (gone from the block after the slash, before the change point that ejects them).</item>
        /// <item><b>Theft room:</b> the threshold, less one, less gone, less the dishonest bound b of P (the largest whole number
        /// below N/3) or the holders not gone if fewer. <b>Signing room:</b> the holders not gone, less N/3 rounded down, less the
        /// threshold.</item>
        /// <item><b>Spare:</b> the leaves the pace allows in the re-key budget (<see cref="Globals.RekeyBudgetBlocks"/>), plus a third
        /// of the joins it allows, rounded up. A key is due when either room is at or under it.</item>
        /// <item>Below <see cref="RoomsFloorSeats"/> seats no working room is claimed and the healthy-holder rule alone decides.</item>
        /// <item><b>Existing keys move to the pair one at a time,</b> least room first, keys below the floor among them: while no
        /// key off the pair is due, the one with the least room falls due, and stays due until replaced; any still off the pair <see cref="Globals.PairMoveLastBlocks"/> after the roles height
        /// is due regardless. Due is a warning, not a lock: a due key still signs.</item>
        /// </list>
        /// </summary>
        internal sealed class SeatRooms
        {
            /// <summary>The smallest P at which 90/55 keeps working room: below it no working room is claimed.</summary>
            public const int RoomsFloorSeats = 52;

            private readonly long _height;
            private readonly HashSet<string> _seats;
            /// <summary>Seats in force whose share no longer counts: silent past the watch, or slashed.</summary>
            private readonly HashSet<string> _goneSeats;
            public int N => _seats.Count;
            public int B => N <= 0 ? 0 : (N - 1) / 3;
            public int F => N / 3;
            public int Spare { get; }

            private SeatRooms(long height, HashSet<string> seats, HashSet<string> goneSeats)
            {
                _height = height;
                _seats = seats;
                _goneSeats = goneSeats;
                var points = Globals.SeatChangePointBlocks <= 0 ? 1 : (int)Math.Max(1, (Globals.RekeyBudgetBlocks + Globals.SeatChangePointBlocks - 1) / Globals.SeatChangePointBlocks);
                var leaves = VerifiedXCore.Services.ValidatorSeats.LeavesAt(N) * points;
                var joins = VerifiedXCore.Services.ValidatorSeats.JoinsAt(N) * points;
                Spare = leaves + (joins + 2) / 3;
            }

            /// <summary>The rooms' arithmetic for a P of <paramref name="seats"/>, none silent, read from nothing stored: for the boundary tests across N.</summary>
            internal static SeatRooms OfSeats(IEnumerable<string> seats) =>
                new(0, new HashSet<string>(seats, StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));

            /// <summary>The rooms' view at <paramref name="height"/>, or null below the roles height or below the floor.</summary>
            /// <param name="asBeforeBlock">Seats' signs of life as the block at <paramref name="height"/> found them, before its own
            /// transactions (ValidatorSeats.SignOfLifeBefore): for a rule a transaction is judged by, alike at validation and apply.</param>
            public static SeatRooms? For(long height, LiteDatabase? db, bool asBeforeBlock = false)
            {
                if (height < Globals.SeatRolesHeight) return null;
                var set = VerifiedXCore.Services.ValidatorSeats.SetInForceAt(height, db);
                if (set == null || set.Members.Count < RoomsFloorSeats) return null;
                var seats = new HashSet<string>(set.Members, StringComparer.Ordinal);
                var goneSeats = new HashSet<string>((db ?? BtcAttestStore.Db).GetCollection<VerifiedXCore.Services.ValidatorSeatRow>(VerifiedXCore.Services.ValidatorSeats.Collection).FindAll()
                    .Where(r => seats.Contains(r.Address) && (asBeforeBlock
                        ? VerifiedXCore.Services.ValidatorSeats.SignOfLifeBefore(r, height) is { } signed && height - signed > Globals.SeatWatchBlocks
                        : height - r.LastSignOfLifeHeight > Globals.SeatWatchBlocks))
                    .Select(r => r.Address), StringComparer.Ordinal);
                // From Globals.KeyHoldersBySeatHeight only one the seats did not hear from either: what blocks carry is the committee's choice.
                if (goneSeats.Count > 0 && VerifiedXCore.Services.ValidatorSeats.HeardFrom(height, db) is { } heard) goneSeats.ExceptWith(heard);
                // From Globals.SlashBurnHeight a seat slashed by a block below the height is gone too, before the change point
                // that ejects it: its share no longer counts. N, b, f and the spare stay those of the set in force until then.
                goneSeats.UnionWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(seats, height, db));
                // From Globals.MigrateFirstHeight a seat that asked to leave is gone too: its keys move without it.
                goneSeats.UnionWith(VerifiedXCore.Services.ValidatorSeats.Leaving(height, db));
                return new SeatRooms(height, seats, goneSeats);
            }

            public int Gone(IEnumerable<string> holders) => holders.Count(h => !_seats.Contains(h) || _goneSeats.Contains(h));

            public int TheftRoom(List<string> holders, int threshold)
            {
                var gone = Gone(holders);
                return threshold - 1 - gone - Math.Min(B, holders.Count - gone);
            }

            public int SigningRoom(List<string> holders, int threshold) => holders.Count - Gone(holders) - F - threshold;

            public int Room(List<string> holders, int threshold) => Math.Min(TheftRoom(holders, threshold), SigningRoom(holders, threshold));

            internal static bool OffThePair(List<string> holders, int threshold) => threshold != FrostDkgAttestation.PairThreshold(holders.Count);

            /// <summary>
            /// The one key off the pair to fall due now: none while another such key is due and not yet replaced; otherwise the
            /// public current key off the pair with the least room (then by script). From <see cref="Globals.StaggerMoveOnHeight"/>
            /// a key due for a full <see cref="Globals.RekeyBudgetBlocks"/> no longer holds the pick back (its ceremonies are
            /// refused or stalled): the pick moves on to the next key not yet due, and that key stays due.
            /// </summary>
            public string? StaggerPick(LiteDatabase? db, HealthCount count)
            {
                // The class is asked for only for a key off the pair: one on it is never picked, whatever its class.
                var offPair = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(x => x.RetiredAtVfxHeight == 0)
                    .Where(k => !ReadEveryVaultForTests || count.ClassOf(k) != true)
                    .Select(k => (Key: k, Holders: HoldersOf(k, count), Threshold: ThresholdOf(k, count)))
                    .Where(x => x.Holders.Count > 0 && x.Threshold > 0 && OffThePair(x.Holders, x.Threshold) && count.ClassOf(x.Key) != true).ToList();
                var movesOn = _height >= Globals.StaggerMoveOnHeight;
                if (offPair.Any(x => x.Key.RekeyDueSinceVfxHeight > 0 && (!movesOn || _height - x.Key.RekeyDueSinceVfxHeight < Globals.RekeyBudgetBlocks))) return null;
                return offPair.Where(x => x.Key.RekeyDueSinceVfxHeight == 0)
                    .OrderBy(x => Room(x.Holders, x.Threshold)).ThenBy(x => x.Key.ScriptHex, StringComparer.Ordinal).FirstOrDefault().Key?.ScriptHex;
            }

            /// <summary>Whether a current key is due under the rooms rule or the move to the pair.</summary>
            /// <remarks>An S3C vault's key is never due under it; its class is asked for only when the key would otherwise be.</remarks>
            public bool Due(VaultDepositScriptRow key, List<string> holders, int threshold, string? staggerPick, HealthCount count) =>
                (!ReadEveryVaultForTests || count.ClassOf(key) != true)
                && DueIfPublic(key, holders, threshold, staggerPick) && count.ClassOf(key) != true;

            private bool DueIfPublic(VaultDepositScriptRow key, List<string> holders, int threshold, string? staggerPick)
            {
                if (Room(holders, threshold) <= Spare) return true;
                if (!OffThePair(holders, threshold)) return false;
                // Once picked, due until replaced: the pick moves on only when no key off the pair is due (from
                // StaggerMoveOnHeight, none due for less than a re-key budget), and a key that stopped being due would refuse
                // the replacement it was already making.
                return key.RekeyDueSinceVfxHeight > 0
                    || string.Equals(key.ScriptHex, staggerPick, StringComparison.Ordinal)
                    || _height >= Globals.SeatRolesHeight + Globals.PairMoveLastBlocks;
            }
        }

        /// <summary>
        /// Whether a re-key that takes the 80% step (FrostDkgAttestation.RekeyStepsDown) to replace <paramref name="replaced"/>
        /// with a key held by <paramref name="newHolders"/> leaves the vault better off under the seats' rooms rule at
        /// <paramref name="height"/>: the new key, signing with the count every re-key's key signs with, is not due as it is made (its room is above the
        /// spare), or its room is larger than the replaced key's by at least the spare (from Globals.CeremonyLivenessHeight, larger at
        /// all). A key from 80% to 90% of the seats can be
        /// due as it is made (60 seats, 53 holders: room 3, spare 3): replacing a key with one no better made the vault re-key and
        /// sweep each time the step came round. True where the rooms rule does not apply (below the roles height or the floor).
        /// </summary>
        public static bool SteppedKeyImproves(VaultDepositScriptRow replaced, IEnumerable<string> newHolders, long height, LiteDatabase? db = null)
        {
            // As the block before left the seats: a heartbeat earlier in the block must not turn a re-key validation accepted
            // into one apply refuses (leave requests and slashes are read that way already).
            var rooms = SeatRooms.For(height, db, asBeforeBlock: true);
            if (rooms == null) return true;
            var holders = newHolders.Distinct(StringComparer.Ordinal).ToList();
            var threshold = FrostDkgAttestation.CeremonyThreshold(holders.Count, FrostDkgAttestation.RekeyThresholdPercentAt(height), replaced.SmartContractUID);
            var room = rooms.Room(holders, threshold);
            var oldRoom = rooms.Room(Holders(replaced), MinSigners(replaced));
            // From Globals.CeremonyLivenessHeight any gain in room is enough. Those who stay out of the ceremony set the new
            // key's room, so asking for a whole spare more let under a fifth of the seats hold the step until the old key was
            // two to four rooms below nothing. With the same holders the new key's room equals the old one's and the step is
            // still refused, and RekeyStepsDown's three days stay the gap between steps.
            if (height >= Globals.CeremonyLivenessHeight) return room > rooms.Spare || room > oldRoom;
            return room > rooms.Spare || room >= oldRoom + rooms.Spare;
        }

        /// <summary>
        /// Whether a re-key judged at <paramref name="height"/> of <paramref name="replaced"/>, held by <paramref name="newHolders"/>,
        /// needs only the 80% step: the key has been due long enough (FrostDkgAttestation.RekeyStepsDown) and, from
        /// <see cref="Globals.SweepAndStepAgreeHeight"/>, the new key leaves the vault better off (<see cref="SteppedKeyImproves"/>).
        /// Block validation, the leader before its ceremony and the leader's check of the result all ask this.
        /// </summary>
        public static bool RekeySteppedDown(VaultDepositScriptRow replaced, IEnumerable<string> newHolders, long height, LiteDatabase? db = null) =>
            FrostDkgAttestation.RekeyStepsDown(height, replaced.RekeyDueSinceVfxHeight)
            && (height < Globals.SweepAndStepAgreeHeight || SteppedKeyImproves(replaced, newHolders, height, db));

        /// <summary>
        /// The vault's held sats (unspent or pinned) under each of the given keys, from one read of the vault's coins that
        /// are still held: unspent ones by their index, pinned ones by status.
        /// </summary>
        private static Dictionary<string, long> HeldByKey(string scUID, IReadOnlyCollection<VaultDepositScriptRow> keys, LiteDatabase? db) =>
            HeldCoinsByKey(scUID, keys, db).ToDictionary(k => k.Key, k => k.Value.Sum(), StringComparer.Ordinal);

        /// <summary>The values of the vault's held coins (unspent or pinned) under each of the given keys, as <see cref="HeldByKey"/> reads them.</summary>
        private static Dictionary<string, List<long>> HeldCoinsByKey(string scUID, IReadOnlyCollection<VaultDepositScriptRow> keys, LiteDatabase? db)
        {
            var wanted = keys.Select(k => k.ScriptHex).ToHashSet(StringComparer.Ordinal);
            var coins = (db ?? BtcAttestStore.Db).GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
            var held = coins.Find(c => c.FreeOf == scUID).Concat(coins.Find(c => c.SmartContractUID == scUID && c.Status == VaultCoinStatus.Pinned))
                .Where(c => c.SmartContractUID == scUID && (c.Status == VaultCoinStatus.Unspent || c.Status == VaultCoinStatus.Pinned))
                .GroupBy(c => c.Outpoint, StringComparer.Ordinal).Select(g => g.First());
            var byKey = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            foreach (var coin in held)
            {
                var script = BtcAttestStore.ScriptRowOfCoin(coin, db)?.ScriptHex;
                if (script == null || !wanted.Contains(script)) continue;
                if (!byKey.TryGetValue(script, out var values)) byKey[script] = values = new List<long>();
                values.Add(coin.ValueSats);
            }
            return byKey;
        }

        /// <summary>Blocks after a holder's exit from which a key not yet swept that it has a share of gets the set response (Globals.UnsweptResponseHeight).</summary>
        public const long UnsweptResponseBlocks = 150_000;
        /// <summary>Blocks after a holder's exit from which such a key is published with the Bitcoin it holds (its share is counted as an adversary's).</summary>
        public const long UnsweptPublishBlocks = 204_000;

        /// <summary>
        /// A key not yet swept (a public vault's current key, or a retired one with coins under it) that a holder who left
        /// still has a share of, <see cref="UnsweptResponseBlocks"/> or more after that holder's exit: the earliest such holder,
        /// the Bitcoin under the key, and whether it is published (<see cref="UnsweptPublishBlocks"/>).
        /// </summary>
        public sealed record KeyPastExit(string SmartContractUID, string ScriptHex, string DepositAddress, int Generation, bool Retired,
            string Holder, long HolderExitHeight, long BitcoinSats, bool Published);

        /// <summary>
        /// The keys past a holder's exit at <paramref name="height"/>, read from chain state: a holder has left when its bond's
        /// current span has exited (ValidatorBondRow.ExitHeight). Empty below Globals.UnsweptResponseHeight, and with no read
        /// of the keys while no bond's exit is old enough. Over all vaults the keys come from the index, and which of the retired ones
        /// still have coins from the amounts kept per key: only the rows of the keys given are read.
        /// </summary>
        public static List<KeyPastExit> HeldPastExit(long height, LiteDatabase? db = null, string? onlyVault = null)
        {
            var found = new List<KeyPastExit>();
            if (height < Globals.UnsweptResponseHeight) return found;
            var departed = VerifiedXCore.Services.ValidatorBond.AllRows(db)
                .Where(b => !b.Released && b.ExitHeight > 0 && height - b.ExitHeight >= UnsweptResponseBlocks)
                .ToDictionary(b => b.Address, b => b.ExitHeight, StringComparer.Ordinal);
            if (departed.Count == 0) return found;
            var store = db ?? BtcAttestStore.Db;
            static bool OfItsOwner(string vault) => VBTCChainView.GetVault(vault)?.Feature?.IsS3C == true; // an S3C vault is its owner's matter
            string? Earliest(IEnumerable<string> holders) => holders.Where(departed.ContainsKey).OrderBy(h => departed[h]).ThenBy(h => h, StringComparer.Ordinal).FirstOrDefault();
            KeyPastExit PastExit(VaultDepositScriptRow key, string holder, long sats) => new(key.SmartContractUID, key.ScriptHex, key.DepositAddress, key.Generation,
                key.RetiredAtVfxHeight > 0, holder, departed[holder], sats, height - departed[holder] >= UnsweptPublishBlocks);
            if (onlyVault == null)
            {
                var vaults = KeyHolderIndex.Of(store).KeysOf(departed.Keys.ToHashSet(StringComparer.Ordinal))
                    .GroupBy(k => k.Vault).Where(v => !OfItsOwner(v.Key)).OrderBy(v => v.Key, StringComparer.Ordinal).ToList();
                var amounts = BtcAttestStore.HeldSats(vaults.SelectMany(v => v).Select(k => (k.Vault, k.Script)).ToList(), store);
                foreach (var vault in vaults)
                    found.AddRange(vault.Select(k => (Key: k, Sats: amounts.GetValueOrDefault((k.Vault, k.Script))))
                        .Where(k => !k.Key.Retired || k.Sats > 0) // a retired one without coins is swept
                        .Select(k => BtcAttestStore.ScriptRow(k.Key.Script, store) is { } row ? PastExit(row, Earliest(k.Key.Holders)!, k.Sats) : null)
                        .OfType<KeyPastExit>().OrderBy(k => k.Generation));
                return found;
            }
            foreach (var vault in store.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(k => k.SmartContractUID == onlyVault)
                         .GroupBy(k => k.SmartContractUID).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                if (OfItsOwner(vault.Key)) continue;
                var keys = vault.ToList();
                Dictionary<string, long>? held = null;
                foreach (var key in keys.OrderBy(k => k.Generation))
                {
                    var holder = Earliest(Holders(key));
                    if (holder == null) continue;
                    held ??= HeldByKey(vault.Key, keys, db);
                    var sats = held.TryGetValue(key.ScriptHex, out var s) ? s : 0;
                    if (key.RetiredAtVfxHeight > 0 && sats == 0) continue; // swept
                    found.Add(PastExit(key, holder, sats));
                }
            }
            return found;
        }

        /// <summary>Whether some bond's exit is exactly <see cref="UnsweptResponseBlocks"/> or <see cref="UnsweptPublishBlocks"/> before <paramref name="height"/>: only then can a key reach either step there.</summary>
        public static bool KeyMayReachAStepAt(long height, LiteDatabase? db = null) =>
            height >= Globals.UnsweptResponseHeight
            && VerifiedXCore.Services.ValidatorBond.AllRows(db).Any(b => !b.Released && b.ExitHeight > 0
                && (height - b.ExitHeight == UnsweptResponseBlocks || height - b.ExitHeight == UnsweptPublishBlocks));

        /// <summary>
        /// Those of <paramref name="asked"/> that hold a share of a key not yet swept: a vault's current key, or a retired key with
        /// coins still held under it. A seat that asked to leave is served its exit point once it is in none of them
        /// (Globals.MigrateFirstHeight). The keys come from the index, and which of the retired ones still have coins from the
        /// amounts kept per key: no coin is read.
        /// </summary>
        public static HashSet<string> HoldersOfUnswept(IReadOnlyCollection<string> asked, LiteDatabase? db = null)
        {
            var store = db ?? BtcAttestStore.Db;
            var left = asked.ToHashSet(StringComparer.Ordinal);
            var keys = KeyHolderIndex.Of(store).KeysOf(left);
            var holders = keys.Where(k => !k.Retired).SelectMany(k => k.Holders).Where(left.Contains).ToHashSet(StringComparer.Ordinal);
            left.ExceptWith(holders);
            holders.UnionWith(BtcAttestStore.HoldersWithCoins(left, keys.Where(k => k.Retired && k.Holders.Any(left.Contains)).ToList(), store));
            return holders;
        }

        /// <summary>A key and all its holders, as the index keeps them.</summary>
        internal readonly record struct ListedKey(string Vault, string Script, bool Retired, IReadOnlyCollection<string> Holders);

        /// <summary>
        /// The first block at or above <paramref name="from"/> as of whose parent no vault's current key lists
        /// <paramref name="address"/> among its holders, read from the key rows: a key is current for a block above the one
        /// that recorded it, up to and including the block that retired it (a key made on another branch, recorded retired,
        /// never is). long.MaxValue while a key not retired lists the address from <paramref name="from"/> on without a gap;
        /// <paramref name="until"/> when there is no gap below it. A block's answer is fixed once its parent is: a later
        /// re-key or key changes only later blocks' answers, so a node judging an older block, a rebuild and a restore agree
        /// (Globals.KeyShareHoldHeight, ValidatorBond.Holds).
        /// </summary>
        public static long FirstBlockNotListing(string address, long from, long until, LiteDatabase? db = null)
        {
            if (from >= until) return from;
            return KeyHolderIndex.Of(db ?? BtcAttestStore.Db).FirstGap(address, from, until);
        }

        /// <summary>
        /// Whether each block from <paramref name="from"/> through <paramref name="through"/> had a current key that lists
        /// <paramref name="address"/>, as <see cref="FirstBlockNotListing"/> tells. The keys a block saves are current or retired from the
        /// block after it on, so while a block is applied this is answered without bringing the index up to date for each of them.
        /// </summary>
        public static bool ListedThrough(string address, long from, long through, LiteDatabase? db = null)
        {
            if (from > through) return true;
            var store = db ?? BtcAttestStore.Db;
            return (KeyHolderIndex.SameThrough(store, through) ?? KeyHolderIndex.Of(store)).FirstGap(address, from, through + 1) > through;
        }

        /// <summary>
        /// The blocks for which each vault key lists each address among its holders, built once from the key rows of a
        /// database and kept until the store reports a key change, so <see cref="FirstBlockNotListing"/> does not read every key for every exited
        /// bond. Keys saved one at a time (<see cref="BtcAttestStore.SaveScript"/>) are taken over from the save, and no row is read
        /// again; after any other change every row is. Node-local: it answers exactly as reading the rows does.
        /// </summary>
        internal sealed class KeyHolderIndex
        {
            /// <summary>A key current from <see cref="First"/> through <see cref="Last"/>; <see cref="Order"/> is the key's place in the rows as read, which orders keys of one first block.</summary>
            internal readonly record struct Span(long First, long Last, int Order)
            {
                internal static readonly Comparison<Span> ByFirst = (a, b) => a.First != b.First ? a.First.CompareTo(b.First) : a.Order.CompareTo(b.Order);
            }

            /// <summary>
            /// A continuous listing, starting at First. End is exclusive and covers the finite spans
            /// before the first current key. A scan reaching its limit by then returns that limit, even
            /// if a later span in the same range would have kept the address listed indefinitely.
            /// </summary>
            internal readonly record struct ListingRange(long First, long End, bool Open);

            /// <summary>Per address, when a key lists it, of the names <see cref="HoldersToKeep"/> gives.</summary>
            internal Dictionary<string, ListingRange[]> Listing { get; private init; } = new(StringComparer.Ordinal);

            // A first key can take its holders from a contract which changes independently of the
            // key rows. For these reads keep the furthest recorded end at each step of the scan.
            private Dictionary<string, List<Span>>? _prefix;
            private (VaultDepositScriptRow Key, Span Span)[] _fromContract = Array.Empty<(VaultDepositScriptRow, Span)>();
            private int[] _contractOrder = Array.Empty<int>();

            private static ListingRange[] Merge(List<Span> spans, bool keepPrefix)
            {
                if (keepPrefix)
                {
                    for (var i = 1; i < spans.Count; i++)
                        if (spans[i].Last < spans[i - 1].Last)
                            spans[i] = spans[i] with { Last = spans[i - 1].Last };
                }
                var ranges = new List<ListingRange>();
                foreach (var span in spans)
                {
                    var open = span.Last == long.MaxValue;
                    var end = open ? span.First : span.Last + 1;
                    if (ranges.Count == 0 || span.First > ranges[^1].End)
                        ranges.Add(new ListingRange(span.First, end, open));
                    else
                    {
                        var last = ranges[^1];
                        ranges[^1] = new ListingRange(last.First, Math.Max(last.End, end), open);
                    }
                    if (open) break;
                }
                return ranges.ToArray();
            }

            internal long FirstGap(string address, long from, long until)
            {
                if (address == null) return from;
                Listing.TryGetValue(address, out var ranges);

                // Read the live contracts in the same order as the rows. Apply the matches in
                // first-block order, without copying or sorting the recorded spans again.
                bool[]? matches = null;
                for (var i = 0; i < _fromContract.Length; i++)
                {
                    var (key, span) = _fromContract[i];
                    if (span.Last >= from && Holders(key).Contains(address, StringComparer.Ordinal))
                        (matches ??= new bool[_fromContract.Length])[i] = true;
                }
                var at = from;
                if (matches != null)
                {
                    _prefix!.TryGetValue(address, out var prefix);
                    foreach (var i in _contractOrder)
                    {
                        if (!matches[i]) continue;
                        var span = _fromContract[i].Span;
                        at = RecordedGap(ranges, at, until, prefix, span);
                        if (at >= until || span.First > at) return at;
                        if (span.Last == long.MaxValue) return long.MaxValue;
                        at = Math.Max(at, span.Last + 1);
                        if (at >= until) return until;
                    }
                }
                return RecordedGap(ranges, at, until);
            }

            private static long RecordedGap(ListingRange[]? ranges, long from, long until,
                List<Span>? prefix = null, Span before = default)
            {
                if (ranges == null) return from;
                // Only the last range starting at or before 'from' can contain it.
                int lo = 0, hi = ranges.Length;
                while (lo < hi)
                {
                    var mid = lo + (hi - lo) / 2;
                    if (ranges[mid].First <= from) lo = mid + 1;
                    else hi = mid;
                }
                if (lo == 0) return from;
                var range = ranges[lo - 1];
                if (prefix != null)
                {
                    // Stop before the contract key, even at equal first heights. An earlier
                    // open key already ends the scan, so the merged answer applies as is.
                    lo = 0;
                    hi = prefix.Count;
                    while (lo < hi)
                    {
                        var mid = lo + (hi - lo) / 2;
                        if (Span.ByFirst(prefix[mid], before) < 0) lo = mid + 1;
                        else hi = mid;
                    }
                    if (lo == 0) return from;
                    var last = prefix[lo - 1].Last;
                    if (last != long.MaxValue)
                        range = new ListingRange(range.First, Math.Min(range.End, last + 1), false);
                }
                if (until <= range.End) return until;
                return range.Open ? long.MaxValue : Math.Max(from, range.End);
            }

            // The watched collection covers direct writes, wipes, restores and transactions that
            // rolled back a key change. A rollback without a key write leaves that revision alone.
            // NextKeyHex also depends on the configured spelling change for successor keys.
            private (long Writes, long ReplacedHeight) _version;
            private Dictionary<string, string> _due = new(StringComparer.Ordinal);

            /// <summary>
            /// What is kept of a key's row. <see cref="Last"/> is long.MaxValue for a key not retired, and below <see cref="First"/>
            /// for one made on another branch, recorded retired: current for no block. <see cref="Names"/> are those
            /// <see cref="HoldersToKeep"/> gives, null for a first key recorded without holders (its contract is asked each time).
            /// <see cref="LargeList"/>: the row lists more than those are taken from as they stand.
            /// </summary>
            private sealed record Kept(string Script, string Vault, long First, long Last, string? DueHex, string[]? Names, bool LargeList)
            {
                public IEnumerable<string> HoldersNow => Names ?? HoldersToKeep(Holders(new VaultDepositScriptRow { SmartContractUID = Vault }));
            }

            // Every key, in the order the rows are read, and one copy of each name in them (only a build touches the names).
            private Kept[] _keys = Array.Empty<Kept>();
            private HashSet<string> _names = new(StringComparer.Ordinal);

            /// <summary>The one copy of a name in these.</summary>
            private static string One(string name, HashSet<string> names)
            {
                if (names.TryGetValue(name, out var kept)) return kept;
                names.Add(name);
                return name;
            }

            private static Kept Keep(VaultDepositScriptRow key, HashSet<string> names)
            {
                return new Kept(key.ScriptHex, key.SmartContractUID, key.CreatedAtVfxHeight + 1,
                    key.RetiredAtVfxHeight == 0 ? long.MaxValue : key.RetiredAtVfxHeight,
                    key.RetiredAtVfxHeight == 0 && key.RekeyDueSinceVfxHeight > 0 ? NextKeyHex(key) : null,
                    key.Holders is { Count: > 0 } ? HoldersToKeep(key.Holders).Select(n => One(n, names)).ToArray() : null,
                    key.Holders?.Count > FrostDkgAttestation.MaxParticipants);
            }

            /// <summary>The keys, current or retired, that list one of <paramref name="addresses"/>, each once with all its holders.</summary>
            internal List<ListedKey> KeysOf(HashSet<string> addresses) =>
                _keys.Select(k => new ListedKey(k.Vault, k.Script, k.Last != long.MaxValue, k.Names ?? k.HoldersNow.ToArray()))
                    .Where(k => k.Holders.Any(addresses.Contains)).ToList();

            /// <summary>The holders of every key, current or retired, also of one that was current for no block.</summary>
            internal HashSet<string> Everyone()
            {
                var all = new HashSet<string>(Listing.Keys, StringComparer.Ordinal);
                foreach (var key in _keys)
                    if (key.Names == null || key.First > key.Last) all.UnionWith(key.HoldersNow);
                return all;
            }

            internal static string? DueVault(string hex, LiteDatabase db)
            {
                if (Shared(db) is { } index) return index._due.GetValueOrDefault(hex);
                // A private view only needs the due rows. Avoid building every holder's ranges for a single read.
                foreach (var key in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                             .Find(x => x.RetiredAtVfxHeight == 0 && x.RekeyDueSinceVfxHeight > 0))
                    if (NextKeyHex(key) == hex) return key.SmartContractUID;
                return null;
            }

            // A withdrawal can name any key, even one whose listing covered no block. A first
            // key without recorded holders still asks its contract, which can change independently.
            private sealed class VaultHolders
            {
                public readonly HashSet<string> Recorded;
                public HashSet<string>? Contracts;
                public bool LargeList;

                public VaultHolders() => Recorded = new(StringComparer.Ordinal);
                public VaultHolders(VaultHolders of) => (Recorded, Contracts, LargeList) =
                    (new(of.Recorded, StringComparer.Ordinal), of.Contracts == null ? null : new(of.Contracts, StringComparer.Ordinal), of.LargeList);

                public void Add(Kept key)
                {
                    if (key.Names == null) (Contracts ??= new(StringComparer.Ordinal)).Add(key.Vault);
                    else Recorded.UnionWith(key.Names);
                    LargeList |= key.LargeList;
                }
            }

            private Dictionary<string, VaultHolders>? _vaults;

            private static Dictionary<string, VaultHolders> VaultsOf(IEnumerable<Kept> keys, LiteDatabase db)
            {
                var vaults = new Dictionary<string, VaultHolders>(StringComparer.Create(db.Collation.Culture, db.Collation.SortOptions));
                foreach (var key in keys)
                {
                    if (string.IsNullOrEmpty(key.Vault)) continue;
                    if (!vaults.TryGetValue(key.Vault, out var holders)) vaults[key.Vault] = holders = new VaultHolders();
                    holders.Add(key);
                }
                return vaults;
            }

            /// <summary>These vaults with the keys <paramref name="added"/> too; the vaults given stay as they are, for readers that still hold them.</summary>
            private static Dictionary<string, VaultHolders> VaultsWith(Dictionary<string, VaultHolders> vaults, List<Kept> added)
            {
                if (added.Count == 0) return vaults;
                var now = new Dictionary<string, VaultHolders>(vaults, vaults.Comparer);
                foreach (var key in added.Where(k => !string.IsNullOrEmpty(k.Vault)))
                {
                    // Its own copy at the first of its keys; later ones go to that.
                    var before = vaults.GetValueOrDefault(key.Vault);
                    if (!now.TryGetValue(key.Vault, out var holders) || ReferenceEquals(holders, before))
                        now[key.Vault] = holders = before == null ? new VaultHolders() : new VaultHolders(before);
                    holders.Add(key);
                }
                return now;
            }

            internal static bool HoldsIn(string vault, string address, LiteDatabase db)
            {
                if (string.IsNullOrEmpty(vault)) return false;
                if (Shared(db)?._vaults is { } vaults)
                {
                    if (!vaults.TryGetValue(vault, out var names)) return false;
                    if (names.Recorded.Contains(address)) return true;
                    // HoldersToKeep omits long names and non-addresses in oversized lists.
                    if (address.Length <= FrostDkgAttestation.MaxNameChars && (!names.LargeList || AddressValidateUtility.IsAddressAmongNames(address)))
                        return names.Contracts?.Any(uid => Holders(new VaultDepositScriptRow { SmartContractUID = uid }).Contains(address)) == true;
                }
                var rows = ReferenceEquals(db, BtcAttestStore.Db) ? VaultKeyCheckReads.Rows(vault) : BtcAttestStore.ScriptRowsForVault(vault, db);
                return rows.Any(key => Holders(key).Contains(address));
            }

            private sealed class Slot
            {
                public KeyHolderIndex? Index;
                public bool Building;
                public VerifiedXCore.Data.StoreRoom.CollectionRevision? Writes;

                // The keys saved one at a time from one revision of the rows to another, with no other write between, as each was last
                // saved and the revision that made. A save that leaves all the index keeps of a key as it was moves on the revision alone.
                // By the script as SaveScript writes it, always in lower case: a key the store has once is in here once.
                private readonly Dictionary<string, (long At, Kept Key)> _saved = new(StringComparer.Ordinal);
                private readonly HashSet<string> _names = new(StringComparer.Ordinal); // one copy of each name in them: many keys have the same holders
                private long _from, _to;
                private int _saving; // saves under way
                private long _saves; // saves noted, ever
                private bool _full;  // so many are noted that it is time to bring the index up to date

                // The scripts whose key the rows did not have before it was saved, or had as another vault's, and the revision that made. A new index
                // leaves these as they are: what is kept elsewhere of a key's vault goes by them (NewKeysSince).
                private readonly Dictionary<string, long> _newKeys = new(StringComparer.Ordinal);
                private const int MostNewKeys = 10_000;
                private long _newFrom;

                /// <summary>What the keys saved since an index was made are known to leave as it was (<see cref="SameThrough(LiteDatabase, long)"/>).</summary>
                public Compared? Same;

                /// <summary>Something else than a save has uncommitted writes of the rows now. In the lock: no save ends between the two looks.</summary>
                public bool OtherWritePending(VerifiedXCore.Data.StoreRoom.CollectionRevision writes) { lock (_saved) return _saving == 0 && writes.Pending; }

                public void SaveBegins() { lock (_saved) _saving++; }

                /// <summary>True when it is time to bring the index up to date.</summary>
                public bool SaveEnded()
                {
                    lock (_saved)
                    {
                        _saving--;
                        Monitor.PulseAll(_saved);
                        return _full && Volatile.Read(ref Index) is { } index && _from <= index._version.Writes && !Volatile.Read(ref Building);
                    }
                }

                /// <summary>
                /// A key was saved, which alone moved the rows on from <paramref name="before"/> to <paramref name="after"/>, unless they are not at
                /// that. <paramref name="key"/> is null when the index has the same of it as before.
                /// </summary>
                /// <remarks><paramref name="newKey"/>: the rows did not have it, or had it as another vault's.</remarks>
                public void Save(string script, long before, long after, Kept? key, bool newKey)
                {
                    lock (_saved)
                    {
                        // Looked at in here: one who waits for this save (Since) has the rows as they were at a moment while it waited.
                        if (Writes?.Version != after) return;
                        if (_to != before || newKey && _newKeys.Count >= MostNewKeys)
                        {
                            _newKeys.Clear();
                            _newFrom = before;
                        }
                        if (newKey) _newKeys[script] = after;
                        if (_to != before) Restart(before);
                        _to = after;
                        _saves++;
                        if (key == null) return;
                        var most = Math.Max(MostSavedApart, (Volatile.Read(ref Index)?._keys.Length ?? 0) / 4);
                        if (_saved.Count >= 2 * most) Restart(before); // nobody could bring the index up to date for as long again
                        for (var i = 0; i < key.Names?.Length; i++) key.Names[i] = One(key.Names[i], _names); // nobody else has this key yet
                        _saved[script] = (after, key);
                        _full = _saved.Count >= most;
                    }
                }

                private void Restart(long at)
                {
                    _saved.Clear();
                    _names.Clear();
                    _full = false;
                    _from = at;
                }

                /// <summary>The keys saved after revision <paramref name="read"/> and up to <paramref name="to"/>; null when something else may have written them since revision <paramref name="from"/>.</summary>
                public Kept[]? SavedAfter(long read, long from, long to)
                {
                    lock (_saved) return _from > from || _to != to ? null : After(read);
                }

                private Kept[] After(long read) => _saved.Values.Where(s => s.At > read).Select(s => s.Key).ToArray();

                /// <summary>
                /// The keys saved since revision <paramref name="from"/> and the revision they lead to, which the rows stood at during this call;
                /// null when something else may have written them too. Waits for the end of a save under way, never for a row.
                /// </summary>
                public (Kept[] Keys, long Revision)? Since(long from, VerifiedXCore.Data.StoreRoom.CollectionRevision writes)
                {
                    lock (_saved)
                        return StoodAt(from, writes) is not { } at ? null : at == from ? (Array.Empty<Kept>(), from) : _from > from ? null : (After(from), at);
                }

                /// <summary>The same, of only the scripts whose key is new since then or another vault's, whatever index was made meanwhile.</summary>
                public (string[] Scripts, long Revision)? NewKeysSince(long from, VerifiedXCore.Data.StoreRoom.CollectionRevision writes)
                {
                    lock (_saved)
                        return StoodAt(from, writes) is not { } at ? null : at == from ? (Array.Empty<string>(), from)
                            : _newFrom > from ? null : (_newKeys.Where(k => k.Value > from).Select(k => k.Key).ToArray(), at);
                }

                private long? StoodAt(long from, VerifiedXCore.Data.StoreRoom.CollectionRevision writes)
                {
                    var (saves, deadline) = (_saves, Environment.TickCount64 + 5_000);
                    while (true)
                    {
                        var now = writes.Version;
                        if (!writes.Pending && now == from) return from;
                        if (_saves != saves || (!writes.Pending && now == _to)) return _to;
                        var remaining = deadline - Environment.TickCount64;
                        if (_saving == 0 || remaining <= 0) return null;
                        Monitor.Wait(_saved, (int)remaining);
                    }
                }

                /// <summary>Tests only: the holders of each key noted, and how many names are kept for them.</summary>
                public (List<string[]?> Holders, int Names) NotedForTests() { lock (_saved) return (_saved.Values.Select(s => s.Key.Names).ToList(), _names.Count); }

                /// <summary>An index of this revision is the one kept from now on: what was saved up to it is in it.</summary>
                public void Published(long revision)
                {
                    lock (_saved)
                    {
                        if (revision < _from || revision > _to) return;
                        foreach (var (script, saved) in _saved)
                            if (saved.At <= revision) _saved.Remove(script);
                        if (_saved.Count == 0) _names.Clear();
                        _full = false;
                        _from = revision;
                    }
                }
            }

            /// <summary>The keys saved from the index of revision <see cref="From"/> up to revision <see cref="Read"/> are current for the same blocks as in it through block <see cref="Through"/>.</summary>
            private sealed record Compared(long From, long Read, long Through);

            /// <summary>
            /// The last index made, when it still tells who is listed for every block through <paramref name="through"/>: each key
            /// saved since is compared with what the index has of it. Null when one of them differs there, or anything else
            /// was written; the index is brought up to date then (<see cref="Of"/>).
            /// </summary>
            internal static KeyHolderIndex? SameThrough(LiteDatabase db, long through)
            {
                if (!Slots.TryGetValue(db, out var slot) || slot.Writes is not { } writes
                    || writes.TransactionWrite.Value.HasValue || writes.Pending) return null;
                var version = writes.Version;
                if (Volatile.Read(ref slot.Index) is not { } index) return null;
                var from = index._version.Writes;
                if (from == version) return index;
                var same = Volatile.Read(ref slot.Same) is { } known && known.From == from && known.Read <= version ? known : new Compared(from, from, long.MaxValue);
                if (same.Through < through) return null;
                if (same.Read != version)
                {
                    if (slot.SavedAfter(same.Read, from, version) is not { } saved) return null;
                    var last = same.Through;
                    foreach (var key in saved) last = Math.Min(last, index.SameThrough(key, db));
                    Volatile.Write(ref slot.Same, same = new Compared(from, version, last));
                }
                return same.Through >= through ? index : null;
            }

            /// <summary>The last block through which a key is current for the same blocks, with the same holders, as in this index.</summary>
            private long SameThrough(Kept now, LiteDatabase db)
            {
                static long Before(Kept key) => key.First > key.Last ? long.MaxValue : key.First - 1; // current for no block: listed for none
                var at = Array.BinarySearch(_keys, now, ByScript(db));
                if (at < 0) return Before(now);
                var was = _keys[at];
                if (was.First == now.First && was.Vault == now.Vault && SameNames(was, now))
                    return was.Last == now.Last ? long.MaxValue : Math.Min(was.Last, now.Last);
                return Math.Min(Before(was), Before(now));
            }

            private static IComparer<Kept> ByScript(LiteDatabase db) => Comparer<Kept>.Create((a, b) => db.Collation.Compare(a.Script, b.Script)); // as the rows are read

            private static bool SameNames(Kept a, Kept b) => (a.Names == null) == (b.Names == null) && (a.Names ?? Array.Empty<string>()).SequenceEqual(b.Names ?? Array.Empty<string>());

            private static long _made;
            /// <summary>Tests only: how many indexes were made, from every row or from the one before.</summary>
            internal static long MadeForTests => Interlocked.Read(ref _made);
            private static long _whole;
            /// <summary>Tests only: how many of them from every row.</summary>
            internal static long WholeForTests => Interlocked.Read(ref _whole);

            /// <summary>
            /// How many keys that differ from the index are kept beside it before a save has it brought up to date, or a quarter of the keys
            /// it has when that is more. Tests set it lower.
            /// </summary>
            internal static int MostSavedApart = 4_096;

            /// <summary>The revision of the key rows before a key is saved; null when a save there is not followed (<see cref="Saved"/>). <see cref="SaveEnded"/> has to come after.</summary>
            internal static long? BeforeSave(LiteDatabase? db)
            {
                if (db == null || !Slots.TryGetValue(db, out var slot) || slot.Writes is not { } writes || writes.TransactionWrite.Value.HasValue) return null;
                slot.SaveBegins();
                return writes.Version;
            }

            internal static void SaveEnded(LiteDatabase? db, long? before)
            {
                if (before == null || !Slots.TryGetValue(db!, out var slot) || !slot.SaveEnded()) return;
                try { Shared(db!, readRows: false); }
                catch (Exception ex)
                {
                    // No save fails for an index of the node's own: the next question reads every row.
                    Volatile.Write(ref slot.Index, null);
                    if (Interlocked.Exchange(ref _failed, 1) == 0) ErrorLogUtility.LogError(ex.ToString(), "BtcVaultKeys.KeyHolderIndex.SaveEnded()");
                }
            }
            private static int _failed;

            /// <summary>Tests only: the holders of each key saved since the index was made, and how many names are kept for them.</summary>
            internal static (List<string[]?> Holders, int Names) NotedForTests(LiteDatabase db) => Slots.TryGetValue(db, out var slot) ? slot.NotedForTests() : (new(), 0);

            /// <summary>Test seam: runs before saved keys are taken over.</summary>
            internal static Action? TakingOverForTests;

            /// <summary>
            /// Notes a key saved in place of <paramref name="prior"/>, unless any other write moved the rows on meanwhile. The save itself moves
            /// them on by one, and once more at the end of a transaction of its own (StoreRoom.CollectionRevision): which of the two it was has
            /// to be known, or another write beside a save without a transaction would pass for that end.
            /// </summary>
            internal static void Saved(LiteDatabase db, VaultDepositScriptRow? prior, VaultDepositScriptRow row, long? before, bool ownTransaction)
            {
                if (before is not { } from || !Slots.TryGetValue(db, out var slot)) return;
                // As the store gives the row back.
                var key = SameInIndex(prior, row) ? null
                    : Keep(db.Mapper.ToObject<VaultDepositScriptRow>(db.Mapper.ToDocument(row)), new HashSet<string>(StringComparer.Ordinal));
                slot.Save(row.ScriptHex, from, from + (ownTransaction ? 2 : 1), key,
                    newKey: prior == null || prior.ScriptHex != row.ScriptHex || prior.SmartContractUID != row.SmartContractUID);
            }

            /// <summary>Whether all that <see cref="Keep"/> takes of a key's row is the same in both, as after a new count of its holders.</summary>
            private static bool SameInIndex(VaultDepositScriptRow? prior, VaultDepositScriptRow row) =>
                prior != null && prior.ScriptHex == row.ScriptHex && prior.SmartContractUID == row.SmartContractUID
                && prior.CreatedAtVfxHeight == row.CreatedAtVfxHeight && prior.RetiredAtVfxHeight == row.RetiredAtVfxHeight
                && (row.RetiredAtVfxHeight != 0 || (prior.RekeyDueSinceVfxHeight == row.RekeyDueSinceVfxHeight && prior.Generation == row.Generation))
                && (prior.Holders ?? new List<string>()).SequenceEqual(row.Holders ?? new List<string>(), StringComparer.Ordinal);

            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, Slot> Slots = new();

            internal static void Watch(LiteDatabase db, VerifiedXCore.Data.StoreRoom.CollectionRevision writes) =>
                Slots.GetValue(db, _ => new Slot()).Writes = writes;

            /// <summary>
            /// The revision the key rows stood at during this call, and the scripts whose key is new since revision <paramref name="from"/> (now, when none is
            /// given) or was another vault's then. Null when something else than a save may have written the rows since, and on a thread with a
            /// transaction open, which can see rows no other does.
            /// </summary>
            internal static (string[] Scripts, long Revision)? NewKeysSince(LiteDatabase db, long? from = null) =>
                Slots.TryGetValue(db, out var slot) && slot.Writes is { } writes && !writes.TransactionWrite.Value.HasValue
                    ? slot.NewKeysSince(from ?? writes.Version, writes) : null;

            /// <summary>The index of this database's key rows as they stand, brought up to date when they have changed since the last.</summary>
            internal static KeyHolderIndex Of(LiteDatabase db) =>
                Shared(db) ?? Build(db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll(), default);

            private static KeyHolderIndex? Shared(LiteDatabase db, bool readRows = true)
            {
                // The version is read before the rows: a write after this read moves it on, and the next use builds again.
                // A caller can supply an independent database without the node's store wrapper.
                // Its direct writes cannot invalidate an index, so never share one on that handle.
                // An explicit transaction sees its own snapshot. Neither consume nor publish a shared answer there.
                if (!Slots.TryGetValue(db, out var slot) || slot.Writes is not { } writes || writes.TransactionWrite.Value.HasValue
                    || slot.OtherWritePending(writes)) return null;
                var version = (writes.Version, Globals.ReplacedKeyCoinsHeight);
                var index = Volatile.Read(ref slot.Index);
                if (index != null && index._version == version && !writes.Pending) return index;
                // Only readers join a build. Store writes and explicit transactions never
                // wait here. Do not hold the monitor while asking LiteDB for the rows.
                lock (slot)
                {
                    // A slow builder keeps its slot. After ten seconds the caller uses its own
                    // view without publishing it. A wake-up cannot extend the same wait.
                    var deadline = Environment.TickCount64 + 10_000;
                    while (slot.Building)
                    {
                        var remaining = deadline - Environment.TickCount64;
                        if (remaining <= 0 || !Monitor.Wait(slot, (int)remaining)) return null;
                    }
                    if (slot.OtherWritePending(writes)) return null;
                    version = (writes.Version, Globals.ReplacedKeyCoinsHeight);
                    index = slot.Index;
                    if (index != null && index._version == version && !writes.Pending) return index;
                    slot.Building = true;
                }
                try
                {
                    // Brought up to date with the keys saved since, it is right for a moment of this call, also when the next save has begun.
                    var next = index?._version.ReplacedHeight == version.Item2 && slot.Since(index._version.Writes, writes) is { } saved
                        ? index.With(saved.Keys, db, (saved.Revision, version.Item2)) : null;
                    if (next == null && !readRows) return null;
                    if (next == null)
                    {
                        // Every row, each as it stood at this revision or later, and then the keys saved since.
                        version = (writes.Version, Globals.ReplacedKeyCoinsHeight);
                        var whole = Build(db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll(), version, db);
                        if (slot.Since(version.Item1, writes) is not { } meanwhile) return whole; // written by something else: this caller's own view
                        next = whole.With(meanwhile.Keys, db, (meanwhile.Revision, version.Item2));
                    }
                    Volatile.Write(ref slot.Index, next);
                    slot.Published(next._version.Writes);
                    return next;
                }
                finally
                {
                    lock (slot)
                    {
                        slot.Building = false;
                        Monitor.PulseAll(slot);
                    }
                }
            }

            private static KeyHolderIndex Build(IEnumerable<VaultDepositScriptRow> rows, (long Writes, long ReplacedHeight) version, LiteDatabase? db = null)
            {
                Interlocked.Increment(ref _whole);
                var names = new HashSet<string>(StringComparer.Ordinal);
                var keys = rows.Select(r => Keep(r, names)).ToArray();
                return From(keys, names, version, db == null ? null : VaultsOf(keys, db));
            }

            /// <summary>This index with the keys <paramref name="saved"/> as they were saved since.</summary>
            private KeyHolderIndex With(Kept[] saved, LiteDatabase db, (long Writes, long ReplacedHeight) version)
            {
                if (saved.Length == 0)
                {
                    if (_version == version) return this;
                    var same = (KeyHolderIndex)MemberwiseClone();
                    same._version = version;
                    return same;
                }
                TakingOverForTests?.Invoke();
                var keys = (Kept[])_keys.Clone();
                var order = ByScript(db);
                var changed = new HashSet<string>(StringComparer.Ordinal);
                var added = new List<Kept>();
                var sameHolders = true; // of every key there was: a vault's holders only grow by the keys added
                foreach (var key in saved)
                {
                    var now = key with { Names = key.Names?.Select(n => One(n, _names)).ToArray() };
                    var at = Array.BinarySearch(keys, now, order);
                    var was = at < 0 ? null : keys[at];
                    if (was == null) added.Add(now);
                    else keys[at] = now;
                    var sameNames = was != null && SameNames(was, now);
                    if (was != null) sameHolders &= sameNames && was.Vault == now.Vault && was.LargeList == now.LargeList;
                    if (sameNames && was!.First == now.First && was.Last == now.Last) continue;
                    changed.UnionWith(was?.Names ?? Array.Empty<string>());
                    changed.UnionWith(now.Names ?? Array.Empty<string>());
                }
                if (added.Count > 0)
                {
                    added.Sort(order);
                    var all = new Kept[keys.Length + added.Count];
                    for (int i = 0, a = 0; i < all.Length; i++) // both are in the order of the rows
                        all[i] = a < added.Count && (i - a == keys.Length || order.Compare(added[a], keys[i - a]) < 0) ? added[a++] : keys[i - a];
                    keys = all;
                }
                return From(keys, _names, version, sameHolders && _vaults != null ? VaultsWith(_vaults, added) : VaultsOf(keys, db), this, changed);
            }

            /// <summary>The index of these keys. With <paramref name="before"/>: only the listings of the names <paramref name="changed"/> differ from its.</summary>
            private static KeyHolderIndex From(Kept[] keys, HashSet<string> names, (long Writes, long ReplacedHeight) version,
                Dictionary<string, VaultHolders>? vaults, KeyHolderIndex? before = null, HashSet<string>? changed = null)
            {
                Interlocked.Increment(ref _made);
                // With a contract to ask, a listing keeps the place of each of its keys, which a new key moves: work all out again.
                if (before?._fromContract.Length > 0 || keys.Any(k => k.Names == null)) before = null;
                var due = new Dictionary<string, string>(StringComparer.Ordinal);
                var listing = new Dictionary<string, List<Span>>(StringComparer.Ordinal);
                var fromContract = new List<(VaultDepositScriptRow Key, Span Span)>();
                // Sort each recorded key once, regardless of how many holders it lists.
                var recorded = new List<(Span Span, string[] Names)>();
                for (var order = 0; order < keys.Length; order++)
                {
                    var key = keys[order];
                    if (key.DueHex != null) due.TryAdd(key.DueHex, key.Vault);
                    var span = new Span(key.First, key.Last, order);
                    if (span.First > span.Last) continue; // a key made on another branch, recorded retired: current for no block
                    if (key.Names == null) fromContract.Add((new VaultDepositScriptRow { SmartContractUID = key.Vault }, span));
                    else if (before == null || (changed!.Count > 0 && key.Names.Any(changed.Contains))) recorded.Add((span, key.Names));
                }

                recorded.Sort(static (a, b) => Span.ByFirst(a.Span, b.Span));
                foreach (var (span, holders) in recorded)
                {
                    foreach (var holder in holders)
                    {
                        if (before != null && !changed!.Contains(holder)) continue;
                        if (!listing.TryGetValue(holder, out var spans)) listing[holder] = spans = new List<Span>();
                        // A repeated holder in this key already has this row at the end.
                        if (spans.Count == 0 || spans[^1].Order != span.Order) spans.Add(span);
                    }
                }
                var ranges = before?.Listing ?? new Dictionary<string, ListingRange[]>(listing.Count, StringComparer.Ordinal);
                if (before != null && changed!.Count > 0)
                {
                    ranges = new Dictionary<string, ListingRange[]>(ranges, StringComparer.Ordinal); // readers may still hold the one before
                    foreach (var name in changed) ranges.Remove(name);
                }
                foreach (var (name, spans) in listing) ranges[name] = Merge(spans, fromContract.Count != 0);
                return new KeyHolderIndex
                {
                    Listing = ranges,
                    _keys = keys,
                    _names = names,
                    _prefix = fromContract.Count == 0 ? null : listing,
                    _fromContract = fromContract.ToArray(),
                    _contractOrder = Enumerable.Range(0, fromContract.Count)
                        .OrderBy(i => fromContract[i].Span.First).ToArray(),
                    _vaults = vaults,
                    _due = due,
                    _version = version,
                };
            }
        }

        /// <summary>Sats in the coins held under this key (unspent or pinned), the coins the chain counts for its vault.</summary>
        public static long HeldUnder(VaultDepositScriptRow key, LiteDatabase? db = null) =>
            HeldByKey(key.SmartContractUID, new[] { key }, db).TryGetValue(key.ScriptHex, out var sats) ? sats : 0;

        /// <summary>
        /// Sats of the vault held under a retired key that is stranded (<see cref="VaultDepositScriptRow.StrandedSinceVfxHeight"/>):
        /// coins too few of their key's holders are left to move. 0, with no coin read, for a vault with no stranded key, as
        /// every vault is before <see cref="Globals.RetiredKeyHealthHeight"/>.
        /// </summary>
        public static long StrandedSats(string? scUID, LiteDatabase? db = null) => StrandedSats(scUID, false, db);

        private static IReadOnlyList<VaultDepositScriptRow> StrandedKeys(string uid, LiteDatabase? db) =>
            db == null ? VaultKeyCheckReads.Stranded(uid) : BtcAttestStore.StrandedKeys(uid, db);

        private static long StrandedSats(string? scUID, bool unbacked, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(scUID)) return 0;
            return BtcAttestStore.StrandedAmount(scUID, unbacked, db);
        }

        /// <summary>
        /// The vault's Bitcoin that backs its vBTC, in sats: what it holds (<see cref="VaultDepositTotalRow.HeldSats"/>) less
        /// what is under a stranded retired key (<see cref="StrandedSats"/>). The one figure the vault's attested Bitcoin and
        /// its shortfall share are worked out from.
        /// </summary>
        /// <remarks>Less, from <see cref="Globals.CoinBacksHeight"/>, the coins credited as backing nothing (<see cref="UnbackedSats"/>).</remarks>
        public static long BackingSats(string scUID, LiteDatabase? db = null) =>
            VaultFigureReads.Read("backing", scUID, 0, db, () => // once per vault in an operation,
                BtcAttestStore.Total(scUID, db).HeldSats - StrandedSats(scUID, db) - UnbackedSats(scUID, db),
                () => VaultFigureReads.InAdmission ? BtcAttestStore.WritesVersion // read beside a block's writes: any of them reads it again
                    : BtcAttestStore.HeldCoinsVersion);              // a block's pins do not read it again: a pinned coin is still held

        /// <summary>
        /// Whether a coin, as it is credited, is one its vault can count on. A coin the vault made from coins that all backed
        /// (<paramref name="madeFromBacking"/>: a withdrawal's change, a sweep's output) is: it is part of what backed already,
        /// also when it comes back to a key replaced meanwhile. Any other coin is when it pays the vault's current key (not
        /// <paramref name="key"/> once retired, which only that key's holders can move until a sweep brings it to the current
        /// key) and is worth more than its input at <see cref="BtcWithdrawals.SweepFeeRate"/>; so a coin that backed nothing
        /// does not come to back by being spent back to a replaced key. A coin that is not is still held and still swept; it
        /// backs nothing (<see cref="VaultCoinRow.BacksNothing"/>, from <see cref="Globals.CoinBacksHeight"/>).
        /// From <see cref="Globals.ReportV3RemainderRulesHeight"/> (<paramref name="vfxHeight"/>, the credit's) worth more than
        /// its input at the most an exit part bears (<see cref="BackingFeeRate"/>): a coin just above the sweep rate's floor
        /// counted at its face value while it could not pay its own input at the rates exits are raised to, so the vBTC it
        /// backed could not all be redeemed. A smaller coin is still held and swept, and backs once a sweep brings it into a
        /// coin that does. From the same height that holds for a coin the vault made too: a withdrawal's change of a few
        /// hundred sats counted at its face value while it could not pay its own input either (a sweep's output, or larger
        /// change, backs as before).
        /// </summary>
        public static bool Backs(VaultCoinRow coin, VaultDepositScriptRow? key, bool madeFromBacking, long vfxHeight = 0)
        {
            var worth = BtcCanonicalWithdrawal.WorthItsInput(coin.ValueSats, BackingFeeRate(vfxHeight));
            if (madeFromBacking) return worth || vfxHeight < Globals.ReportV3RemainderRulesHeight;
            return !(key?.RetiredAtVfxHeight > 0) && worth;
        }

        /// <summary>
        /// The fee rate a coin credited at <paramref name="vfxHeight"/> must be worth its input at to back the vault: the sweep
        /// rate, and from <see cref="Globals.ReportV3RemainderRulesHeight"/> the most an exit part bears (its starting rate
        /// doubled <see cref="BtcWithdrawals.ExitPartBearsDoublings"/> times: 160 sat/vB, so a coin of more than 9,200 sats). From
        /// <see cref="Globals.BackingFourInputsHeight"/> four times that (a coin of more than 36,800 sats): at the floor a coin
        /// paid only its own input, and an exit part drawn from such coins could not pay its fee.
        /// </summary>
        public static long BackingFeeRate(long vfxHeight) =>
            vfxHeight >= Globals.BackingFourInputsHeight ? (BtcWithdrawals.ExitFeeRate << BtcWithdrawals.ExitPartBearsDoublings) * 4
            : vfxHeight >= Globals.ReportV3RemainderRulesHeight ? BtcWithdrawals.ExitFeeRate << BtcWithdrawals.ExitPartBearsDoublings
            : BtcWithdrawals.SweepFeeRate;

        /// <summary>
        /// Sats of the vault's held coins credited as backing nothing (<see cref="VaultDepositTotalRow.UnbackedSats"/>, one
        /// lookup), less those under a stranded key, which <see cref="StrandedSats"/> takes off already (read only for a vault
        /// with a stranded key).
        /// </summary>
        public static long UnbackedSats(string? scUID, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID)) return 0;
            var unbacked = BtcAttestStore.Total(scUID, db).UnbackedSats;
            return unbacked == 0 ? 0 : unbacked - StrandedSats(scUID, true, db);
        }

        /// <summary>
        /// Why nothing new may be debited for the vault's Bitcoin now: its current key had fewer holders that count than
        /// it needs to sign at the last look. A withdrawal requested then would hold its requester's vBTC for a
        /// transaction nobody can sign. Null when the key can sign (or has not been looked at yet).
        /// </summary>
        public static string? CannotSignRefusal(string? scUID, LiteDatabase? db = null) =>
            CannotSignRefusalOf(scUID, BtcAttestStore.ScriptRowForVault(scUID, db));

        /// <summary><see cref="CannotSignRefusal(string?, LiteDatabase?)"/> on the vault's current key row, already read.</summary>
        internal static string? CannotSignRefusalOf(string? scUID, VaultDepositScriptRow? key) =>
            key == null ? null : CannotSignWith(scUID, key, key.HealthyHolders);

        /// <summary>
        /// <see cref="CannotSignRefusal(string?, LiteDatabase?)"/> for a transaction of the block at <paramref name="atHeight"/>
        /// (block validation: the block's height; admission and the casters' plans: the next block's). From
        /// Globals.CheckBlockHealthHeight, in a block whose start counts the holders (<see cref="IsHealthCheckBlock"/>), the key is
        /// judged on the count that block stores (<see cref="HealthyHoldersAt"/>): the state it is counted from is the parent's,
        /// as the block's apply counts it before its other block-start steps and its transactions. In any other block, and
        /// below the height, on the count stored.
        /// </summary>
        public static string? CannotSignRefusal(string? scUID, long atHeight, LiteDatabase? db = null) =>
            new CannotSignAt(atHeight, db).Refusal(scUID);

        private static string? CannotSignWith(string? scUID, VaultDepositScriptRow key, int healthy, HealthCount? count = null)
        {
            if (healthy < 0) return null;
            var threshold = ThresholdOf(key, count);
            return healthy >= threshold ? null
                : $"Vault {scUID}'s Bitcoin key has {healthy} holders left of the {threshold} it needs to sign; nothing can be paid from it until it is moved to a new key.";
        }

        /// <summary>
        /// A public vault's key that signs with fewer than the floor count of its holders at <paramref name="height"/> (a key
        /// made at 51% before <see cref="Globals.BridgeVaultKeyFloorHeight"/>): the re-key count, and from
        /// <see cref="Globals.VaultKeyPairHeight"/> the pair's 55% (<see cref="FrostDkgAttestation.FloorThreshold"/>). From the
        /// floor's height it is due for replacement, and the re-key gives it the count. An S3C vault's key is its owner's
        /// matter and is never below it.
        /// </summary>
        internal static bool BelowFloor(VaultDepositScriptRow key, int holders, int minSigners, long height, HealthCount? count = null) =>
            minSigners < FrostDkgAttestation.FloorThreshold(holders, height) && ClassOf(key, count) == false;

        /// <summary>
        /// A public vault's key that signs with more than the pair's count of its holders (<see cref="FrostDkgAttestation.PairThreshold"/>),
        /// from <see cref="Globals.KeyAbovePairHeight"/> once the pair is live: a key re-keyed at 67% before the pair, or made
        /// at a creator's higher threshold, can be frozen by fewer than a third of its holders, and the pair applied only to
        /// keys made after it. It is due for replacement, and the re-key, made at the pair from then on, gives it the pair's
        /// count (so it is not due again for this). An S3C vault's key is its owner's matter.
        /// </summary>
        internal static bool AbovePair(VaultDepositScriptRow key, int holders, int minSigners, long height, HealthCount? count = null) =>
            height >= Globals.KeyAbovePairHeight && FrostDkgAttestation.PairActive(height)
            && minSigners > FrostDkgAttestation.PairThreshold(holders) && ClassOf(key, count) == false;

        /// <summary>
        /// Why a bridge lock on this vault is refused at <paramref name="height"/>: from
        /// <see cref="Globals.BridgeVaultKeyFloorHeight"/>, vBTC.b is backed only by vaults whose key signs with the re-key
        /// count and has not thinned out. A vault whose key is below that count, or due for replacement (its holders gone
        /// past what it can spare), takes no new lock until its new key is in place; a vault the chain watches no key of
        /// takes none either. The locks it already has stay, and are moved with its coins when it is re-keyed.
        /// </summary>
        public static string? BridgeLockKeyRefusal(string? scUID, long height, LiteDatabase? db = null)
        {
            if (!FrostDkgAttestation.KeyFloorActive(height)) return StrandedLockRefusal(scUID, height, db);
            var key = BtcAttestStore.ScriptRowForVault(scUID, db);
            if (key == null) return $"Vault {scUID} has no Bitcoin key the chain watches; it takes no bridge lock.";
            var holders = Holders(key).Count;
            var threshold = MinSigners(key);
            if (threshold < FrostDkgAttestation.FloorThreshold(holders, height))
                return $"Vault {scUID}'s Bitcoin key signs with {threshold} of its {holders} holders, fewer than the {FrostDkgAttestation.FloorThreshold(holders, height)} a vault backing vBTC.b needs; it takes no bridge lock until it has a new key.";
            if (key.RekeyDueSinceVfxHeight > 0)
                return $"Vault {scUID}'s Bitcoin key has been due for replacement since block {key.RekeyDueSinceVfxHeight} (too few of its holders still count); it takes no bridge lock until it has a new key.";
            return StrandedLockRefusal(scUID, height, db);
        }

        /// <summary>
        /// From <see cref="Globals.RetiredKeyHealthHeight"/>: a vault holding coins under a retired key too few of whose holders
        /// are left to move them takes no new bridge lock, whatever its current key: the pool that pays exits must not be
        /// backed by Bitcoin nobody can sign out.
        /// </summary>
        public static string? StrandedLockRefusal(string? scUID, long height, LiteDatabase? db = null)
        {
            if (height < Globals.RetiredKeyHealthHeight || string.IsNullOrEmpty(scUID)) return null;
            return VaultFigureReads.LockRefusal(scUID, height, db, () =>
            {
                var stranded = BtcAttestStore.BlockingKey(scUID, StrandedKeys(scUID, db),
                    height >= Globals.CoinBacksHeight, height >= Globals.SweepAndStepAgreeHeight, db);
                if (stranded == null) return null;
                return $"Vault {scUID} holds Bitcoin under its retired key (generation {stranded.Generation}) that too few of the key's holders are left to sign out, since block {stranded.StrandedSinceVfxHeight}; it takes no bridge lock while it does.";
            });
        }

        // ── Re-key ───────────────────────────────────────────────────────────────────

        /// <summary>Why a re-key is refused whose ceremony ran before the key it replaces fell due.</summary>
        internal const string CeremonyBeforeDue = "the new key's ceremony was run before the key fell due";

        /// <summary>
        /// Why a re-key is refused against the state it lands on (before its block at validation, the same state at
        /// apply); null when it is valid, with the new key's row in <paramref name="newKey"/>.
        /// </summary>
        public static string? Refusal(BtcRekey rekey, long vfxHeight, out VaultDepositScriptRow? newKey, LiteDatabase? db = null)
        {
            newKey = null;
            if (rekey.V != 1) return "unknown re-key version";
            var current = BtcAttestStore.ScriptRowForVault(rekey.ContractUID, db);
            if (current == null || !string.Equals(current.SmartContractUID, rekey.ContractUID, StringComparison.Ordinal))
                return $"no vault {rekey.ContractUID} is watched (a re-key names the vault's UID exactly)";
            // A re-key made on another branch for a key this branch has since replaced is recorded beside the current key.
            var siblingOf = SiblingTarget(rekey, current, vfxHeight, db);
            if (siblingOf == null && (current.RekeyDueSinceVfxHeight <= 0 || current.RekeyDueSinceVfxHeight > vfxHeight))
                return $"vault {rekey.ContractUID}'s key is not due for replacement";
            // The key the new one was made to replace: the vault's current key, or the replaced one it was made for.
            var replaced = siblingOf ?? current;
            // From Globals.ReplacedKeyCoinsHeight a sibling is judged on the conditions true when the key it replaces fell due
            // (the branch it was mined on made it then), and no cap refuses it: a cap left the Bitcoin paid to the key past it
            // with no way back. Each needs a ceremony two thirds of the eligible validators attested, naming this key, and is
            // recorded retired, so what is paid to it is swept to the current key.
            var asWhenDue = siblingOf != null && vfxHeight >= Globals.ReplacedKeyCoinsHeight;
            if (siblingOf != null && !asWhenDue && BtcAttestStore.SiblingsOf(siblingOf.ScriptHex, rekey.ContractUID, db)
                    .Count(k => k.SiblingOfScriptHex == siblingOf.ScriptHex) >= MaxSiblingsPerKey)
                return $"vault {rekey.ContractUID} already records {MaxSiblingsPerKey} keys made on other branches for its key of generation {siblingOf.Generation}";
            var vault = VBTCChainView.GetVault(rekey.ContractUID);
            if (vault == null) return $"vault {rekey.ContractUID} is not in state";
            // A pool's own validators hold an S3C vault's key: whom to move it to is its owner's matter, not a rule's. From the
            // move height its owner moves it (a move request makes the key due, BtcVaultKeys.S3CMove): the re-key is judged
            // as any other, as an S3C ceremony its owner led. A key made on another branch is not taken for an S3C vault.
            var s3c = vault.Feature.IsS3C;
            // A move's key made on another branch is taken like any re-key's (recorded retired, its coins swept to the current
            // key), under the same rule: the set its owner named for that move.
            if (s3c && !MoveActive(vfxHeight)) return "an S3C vault's key is not replaced by the chain";
            var proof = FrostDkgAttestation.ParseProof(rekey.DKGProof);
            if (proof == null) return "the re-key carries no key ceremony proof";
            // A public key's keys from other branches are uncapped from ReplacedKeyCoinsHeight: each needs two thirds of the
            // seats. An S3C set may be three validators: its keys from another branch stay within a cap, or a set named once
            // could add a watched row each block for good. The cap is each named set's own: a set the owner replaced (one it no
            // longer trusts) fills only its own, never the room of a key the set named last, or an earlier one, made there.
            // At most (MaxMoveSetsKept + 1) sets are named for a key, so its rows stay bounded.
            if (s3c && siblingOf != null)
            {
                var set = FrostDkgAttestation.Canonical(proof.Participants);
                if (BtcAttestStore.SiblingsOf(siblingOf.ScriptHex, rekey.ContractUID, db).Count(k => k.SiblingOfScriptHex == siblingOf.ScriptHex
                        && FrostDkgAttestation.Canonical(k.Holders).SequenceEqual(set, StringComparer.Ordinal)) >= MaxSiblingsPerKey)
                    return $"vault {rekey.ContractUID} already records {MaxSiblingsPerKey} keys made on other branches by this set for its key of generation {siblingOf.Generation}";
            }
            // Its owner asked for it, naming the S3C validators to hold it, and led the ceremony among exactly those: the
            // owner's name in the proof is only text its participants sign, so the set the owner signed for is what binds it.
            // The key's replacement here is made by the set named last; a key made on another branch, by any set the owner
            // named for this move (one replaced since may have made it there, and Bitcoin may be paid to it).
            if (s3c && (!(replaced.MoveRequestedAtVfxHeight > 0) || !MoveNamed(replaced, proof.Participants, anyNamedBefore: siblingOf != null)))
                return "An S3C vault's new key is held by exactly the S3C validators its owner's move request names.";
            // ... and the owner that named it still owns the vault: a move opened before the vault changed hands is not
            // finished for its new owner, who names its own set. (A key from another branch is recorded retired, its coins
            // swept to the vault's current key: recording it pays none of its holders.)
            if (s3c && siblingOf == null && !string.Equals(replaced.MoveRequestedBy, vault.OwnerAddress, StringComparison.Ordinal))
                return "This move was opened by an earlier owner of the vault; its owner now opens its own.";
            // ... and the vault is not changing hands: its key is not replaced under a sale, a delayed transfer or a recovery's
            // handover (the owner it is handed to opens its own move).
            if (s3c && siblingOf == null && ChangingHandsRefusal(rekey.ContractUID) is { } changingHands)
                return changingHands;
            if (s3c && siblingOf == null && !string.Equals(proof.Owner, vault.OwnerAddress, StringComparison.Ordinal))
                return "An S3C vault's new key is made in a ceremony its owner leads.";
            // A key made on another branch names the owner that named its set and led its ceremony there, which may be an
            // earlier owner of the vault: what is paid to it is swept to the vault's current key, its current owner's.
            if (s3c && siblingOf != null && !MoveNamedBy(replaced, proof.Participants, proof.Owner, anyNamedBefore: true))
                return "An S3C vault's key made on another branch names the owner that named its set for the move.";
            // One text per proof, so a pending re-key cannot be copied with its proof re-spelled or padded under another hash:
            // the text the proof parses to, no key-possession terms (a re-key's ceremony writes none, and nothing reads them),
            // the attestations in the participants' order, each signature as the node writes it.
            var possession = FrostDkgAttestation.PossessionRequired(s3c, rekey.ContractUID, vfxHeight);
            if (vfxHeight >= Globals.CanonicalReadsHeight && FrostDkgAttestation.RekeyProofSpellingRefusal(proof, rekey.DKGProof, possession) is { } spelling)
                return spelling;
            var keyUid = proof.ContractUID ?? "";
            // The new key's UID is one of its own: the ceremony ran under it and its holders file their shares under it.
            if (!LooksLikeContractUid(keyUid)) return "the new key's UID is not a UID";
            if (string.Equals(keyUid, rekey.ContractUID, StringComparison.Ordinal)) return "the new key's UID is the vault's own";
            // The new key's UID is the one the chain fixed for it when the key fell due (its first 32 characters; the
            // rest is when the ceremony ran, so a retry has its own). Nothing else can be created under it from that
            // block on, so no contract (an NFT, an S3C vault made by a few validators in seconds) can take it first.
            if (!keyUid.StartsWith(NextKeyHex(replaced) + ":", StringComparison.Ordinal))
                return $"the new key's UID is not the one fixed for this vault's next key ({NextKeyHex(replaced)}:<time>)";
            // Another vault's UID or another key's is refused. Any other contract under the same UID is not: its holders
            // learn the UID when the ceremony starts, and minting an NFT under it first would otherwise block every
            // re-key (a key UID is looked up as a key before it is looked up as a contract, and no vault can ever be
            // created under it, LedgerIntegrityRules.CreatedUidWasNeverWatched).
            var scripts = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            if (scripts.Exists(x => x.SmartContractUID == keyUid)) return "the new key's UID is a vault's";
            if (scripts.Exists(x => x.KeyUID == keyUid)) return "the new key's UID is already a key's";
            // The ceremony ran after the key fell due (a UID ends in the time it was made): no proof is kept in hand for
            // a key before it is due. From the height the due block's time is the one kept on the key's row, so every node
            // judges it alike; a key that fell due before the height has none kept and is not held to one. Before the
            // height it was read from this node's block store, and skipped where the node does not hold that block.
            var dueTime = vfxHeight >= Globals.RekeyDueTimeHeight ? replaced.RekeyDueSinceTimestamp
                : VerifiedXCore.Data.BlockchainData.StoredBlockTimeAt(replaced.RekeyDueSinceVfxHeight) ?? 0;
            // The block at RekeyDueTimeBackfillHeight gives a key that fell due before RekeyDueTimeHeight its time as the block
            // starts, after its re-keys were judged against the key as the block before left it (no time). It judges its own
            // re-keys that way in its apply too, so one it carries is applied, not passed over; the time binds from the next block.
            if (vfxHeight == Globals.RekeyDueTimeBackfillHeight && replaced.RekeyDueSinceVfxHeight < Globals.RekeyDueTimeHeight)
                dueTime = 0;
            // A sibling's key fell due at a block of the other branch, whose time this branch does not have. It is never the
            // vault's key (recorded retired: what is paid to it is swept to the current key), so it is not held to one.
            if (asWhenDue) dueTime = 0;
            if (dueTime > 0 && long.TryParse(KeyUidTime(keyUid), out var made)
                && made < dueTime - Globals.MaxFutureSkewSeconds - 3600)
                return CeremonyBeforeDue;

            // The rule a vault's creation follows, word for word: the address is the key's, every participant is an
            // eligible validator, a public ceremony includes nearly all of them, and each attested.
            var feature = new VerifiedXCore.Models.SmartContracts.TokenizationV2Feature
            {
                DepositAddress = proof.TaprootAddress ?? "", FrostGroupPublicKey = proof.GroupPublicKey ?? "", DKGProof = rekey.DKGProof,
                ValidatorAddressesSnapshot = proof.Participants ?? new List<string>(), IsS3C = s3c,
            };
            // ... except that the attestations name this vault (a creation's proof, or another vault's, is not this re-key's),
            // the threshold is the one every re-key uses, and two thirds of the eligible validators suffice.
            // From RekeyEligibleBeforeBlockHeight the participants are judged as the block before left the bonds: block
            // validation reads that state and apply reads it after the block's earlier transactions, and a participant's
            // exit placed before the re-key in the same block made apply skip a re-key validation had accepted.
            var eligibleBefore = vfxHeight >= Globals.RekeyEligibleBeforeBlockHeight;
            // A sibling's participants, from Globals.ReplacedKeyCoinsHeight, against who could take part when its key fell due
            // (saved on the key then): one that has left since does not make the Bitcoin paid to the key on the other branch
            // unreachable. A key that fell due before the height has nothing saved and is judged as before.
            // An S3C key's set is the one its owner's move named, judged among the S3C validators: a set saved when the key fell
            // due is of public validators, and would refuse every one of them.
            // An S3C key's saved set is the S3C validators eligible when its owner named each set (BtcVaultKeys.ApplyMoveRequest).
            var saved = asWhenDue ? siblingOf!.EligibleWhenDue : null;
            var judgedAt = saved != null ? siblingOf!.RekeyDueSinceVfxHeight : vfxHeight;
            // From Globals.RekeyFloorStepHeight a key due for three days is replaced with 80% of the eligible validators: how long
            // it has been due is counted to this block, for a key made on another branch too.
            // From Globals.SweepAndStepAgreeHeight only when the new key leaves the vault better off (RekeySteppedDown). A sibling is
            // judged as before: refusing it would leave the Bitcoin paid to its key on the other branch with no way back.
            var steppedDown = !s3c && (siblingOf != null
                ? FrostDkgAttestation.RekeyStepsDown(vfxHeight, replaced.RekeyDueSinceVfxHeight)
                : RekeySteppedDown(replaced, proof.Participants ?? new List<string>(), vfxHeight, db));
            var ceremonyError = FrostDkgAttestation.Validate(feature, keyUid, proof.Owner ?? "",
                () => eligibleBefore
                    ? VerifiedXCore.Services.ValidatorBond.CeremonyEligibleBefore(VBTCValidatorRegistry.GetActiveValidatorsAt(vfxHeight - 1), vfxHeight)
                    : VerifiedXCore.Services.ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(vfxHeight - 1), vfxHeight),
                rekeyOf: rekey.ContractUID, requireKeyPackageHash: true, rekeyParticipationShare: FrostDkgAttestation.RekeyParticipation(judgedAt),
                pair: FrostDkgAttestation.PairActive(judgedAt), judgedAt: judgedAt, eligibleAsSaved: saved, rekeySteppedDown: steppedDown,
                requireKeyPossession: possession);
            if (ceremonyError != null) return ceremonyError;

            string scriptHex;
            try { scriptHex = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(feature.DepositAddress, FrostDkgAttestation.ConsensusNetwork).ScriptPubKey.ToHex().ToLowerInvariant(); }
            catch { return "the new key's address is not an address on this network"; }
            if (BtcAttestStore.ScriptRow(scriptHex, db) != null) return "the new key's address is already a vault's";

            var meta = BtcAttestStore.GetMeta(db);
            var participants = FrostDkgAttestation.Canonical(proof.Participants);
            var watchFrom = meta == null ? 0 : Math.Max(meta.CheckpointHeight + 1, meta.EventsThroughHeight - BtcAttestRules.WatchBackBlocks + 1);
            // A key made on another branch may have been paid well before it is recorded here (it is put back in the mempool
            // for days): it is watched from the first Bitcoin block attested once the key it replaces fell due. Nothing
            // could be paid to it before: its ceremony ran after that (checked above), and a block mined later is attested later.
            if (siblingOf != null && meta != null)
            {
                var firstSinceDue = AttestedHeaderTimes.FirstSince(siblingOf.RekeyDueSinceVfxHeight, db);
                watchFrom = Math.Max(meta.CheckpointHeight + 1, Math.Min(watchFrom, firstSinceDue));
                // From Globals.ReplacedKeyCoinsHeight its ceremony may predate this branch's due block (the key fell due sooner
                // there): it is watched from the first attested header within four hours before the ceremony's time (a
                // block's time may lag the clock), and no earlier than the key it replaces was.
                if (asWhenDue && long.TryParse(KeyUidTime(keyUid), out var ceremonyTime))
                    watchFrom = Math.Max(meta.CheckpointHeight + 1, Math.Min(watchFrom, AttestedHeaderTimes.FirstTimedFrom(ceremonyTime - 4 * 3600, watchFrom, siblingOf.WatchFromBitcoinHeight, db)));
            }
            newKey = new VaultDepositScriptRow
            {
                ScriptHex = scriptHex, SmartContractUID = current.SmartContractUID, DepositAddress = feature.DepositAddress,
                CreatedAtVfxHeight = vfxHeight,
                WatchFromBitcoinHeight = watchFrom,
                Generation = replaced.Generation + 1, KeyUID = keyUid, Holders = participants, MinSigners = proof.Threshold,
                GroupKeyHex = proof.GroupPublicKey, HealthyHolders = participants.Count, HealthCheckedAtVfxHeight = vfxHeight,
                // Never the vault's key: recorded retired, so what is paid to it is swept to the current key.
                SiblingOfScriptHex = siblingOf?.ScriptHex, RetiredAtVfxHeight = siblingOf != null ? vfxHeight : 0,
                // The package the new key's holders attested (the proof must name it, checked above), kept from the height.
                PublicKeyPackageHash = vfxHeight >= Globals.RekeyPackageHashRecordedHeight ? proof.PublicKeyPackageHash : null,
                // The vault's class, as read above, kept from the height for the health count.
                S3C = vfxHeight >= Globals.KeyClassRecordedHeight ? s3c : null,
            };
            return null;
        }

        /// <summary>Keys made on other branches recorded for one replaced key, at most.</summary>
        public const int MaxSiblingsPerKey = 3;

        /// <summary>
        /// From <see cref="Globals.SiblingKeyHeight"/>: the replaced key of the vault a re-key was made for, when it was not
        /// made for the current key. Two leaders' ceremonies for one due key can both finish, and when the network's
        /// branches differ for a while each can be mined on its own branch. Bitcoin paid on the branch the network leaves
        /// (a sweep to its new key, the change of a fee bump, a released coin) goes to a key the other branch never
        /// recorded, and nothing could move it again. Such a re-key's ceremony proof is as valid as it was there, and its
        /// UID names the key it was made for (<see cref="NextKeyHex"/> of that key, fixed when it fell due), so the key is
        /// recorded beside the current one. Null for a re-key of the current key, and below the height.
        /// </summary>
        internal static VaultDepositScriptRow? SiblingTarget(BtcRekey rekey, VaultDepositScriptRow current, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.SiblingKeyHeight) return null;
            var uid = FrostDkgAttestation.ParseProof(rekey.DKGProof)?.ContractUID ?? "";
            if (uid.IndexOf(':') != 32) return null;
            var hex = uid[..32];
            if (current.RekeyDueSinceVfxHeight > 0 && current.RekeyDueSinceVfxHeight <= vfxHeight && NextKeyHex(current) == hex) return null;
            return BtcAttestStore.ReplacedKeysNamed(hex, rekey.ContractUID, db).FirstOrDefault(k =>
                k.RetiredAtVfxHeight > 0 && k.SiblingOfScriptHex == null && k.RekeyDueSinceVfxHeight > 0 && k.RekeyDueSinceVfxHeight <= vfxHeight
                && NextKeyHex(k) == hex);
        }

        /// <summary>
        /// Why a re-key transaction made at <paramref name="txTimestamp"/> is not taken at <paramref name="vfxHeight"/>, or
        /// null: <see cref="Refusal"/>, then <see cref="CeremonyTimeRefusal"/>. Admission, a block's validation, its apply and
        /// the mempool's look for a re-key already held all ask this one question; the mempool's once asked only the first
        /// half, so a held re-key that the second refused kept a valid one out.
        /// </summary>
        public static string? RekeyRefusal(BtcRekey rekey, long txTimestamp, long vfxHeight, out VaultDepositScriptRow? newKey, LiteDatabase? db = null) =>
            Refusal(rekey, vfxHeight, out newKey, db) ?? CeremonyTimeRefusal(rekey, txTimestamp, vfxHeight);

        /// <summary>
        /// Why a re-key is refused for the ceremony time in its new key's UID, against the time of the transaction that
        /// carries it; null when the time stands, and before <see cref="Globals.RekeyCeremonyTimeHeight"/>. The time must
        /// read as a number and not lie ahead of the transaction's own by more than the skew a transaction's time is
        /// allowed. A time nothing bounds from above could be chosen to pass, or to escape, the check that the ceremony
        /// ran after the key fell due (<see cref="Refusal"/>). Reads the transaction and the height only.
        /// </summary>
        public static string? CeremonyTimeRefusal(BtcRekey rekey, long txTimestamp, long vfxHeight)
        {
            if (vfxHeight < Globals.RekeyCeremonyTimeHeight) return null;
            var keyUid = FrostDkgAttestation.ParseProof(rekey.DKGProof)?.ContractUID ?? "";
            if (!long.TryParse(KeyUidTime(keyUid), out var made))
                return "the new key's UID carries no ceremony time that can be read";
            if (made > txTimestamp + Globals.MaxFutureSkewSeconds)
                return "the new key's ceremony time is later than its re-key";
            return null;
        }

        /// <summary>
        /// Why a validator does not join a re-key's ceremony for this vault now; null when it may. The vault's current key
        /// must be due at the tip and the vault not an S3C vault, and the threshold the one every re-key uses for a key
        /// entering the next block (<see cref="FrostDkgAttestation.RekeyThresholdPercentAt"/>).
        /// </summary>
        public static string? RekeyCeremonyRefusal(string? vaultUid, int requiredThresholdPercent, IReadOnlyCollection<string>? participants = null)
        {
            var rekeyPercent = FrostDkgAttestation.RekeyThresholdPercentAt((Globals.LastBlock?.Height ?? -1) + 1);
            var key = BtcAttestStore.ScriptRowForVault(vaultUid);
            if (key == null || !string.Equals(key.SmartContractUID, vaultUid, StringComparison.Ordinal)) return $"no vault {vaultUid} is watched";
            if (key.RekeyDueSinceVfxHeight <= 0) return $"vault {vaultUid}'s key is not due for replacement";
            var vault = VBTCChainView.GetVault(vaultUid);
            if (vault == null || (vault.Feature.IsS3C && !MoveActive((Globals.LastBlock?.Height ?? -1) + 1))) return "an S3C vault's key is not replaced by the chain";
            // An S3C key signs at the re-key share whatever the public pair rule says (FrostDkgAttestation.Validate), and is
            // made by exactly the set its owner named last: a ceremony among any other could only make a key the chain refuses.
            if (vault.Feature.IsS3C)
            {
                rekeyPercent = FrostDkgAttestation.RekeyThresholdPercent;
                if (!(key.MoveRequestedAtVfxHeight > 0) || !MoveNamed(key, participants, anyNamedBefore: false))
                    return "an S3C vault's move is made by exactly the S3C validators its owner named";
                // A move an earlier owner opened is not finished for the vault's owner now: a key made by it is refused.
                if (!string.Equals(key.MoveRequestedBy, vault.OwnerAddress, StringComparison.Ordinal))
                    return "this move was opened by an earlier owner of the vault; its owner now opens its own";
                // Nor while the vault is changing hands: a key made then is refused.
                if (ChangingHandsRefusal(vaultUid) is { } changingHands) return changingHands;
            }
            if (requiredThresholdPercent != rekeyPercent)
                return $"a re-key's ceremony uses a threshold of {rekeyPercent}%";
            return null;
        }

        /// <summary>
        /// The first part of the UID of a due key's successor, fixed by the chain when the key fell due: a hash of the
        /// vault, the generation and the block it fell due. No contract can be created under it while the key is due
        /// (<see cref="DueKeyClaiming"/>), and no proof can be made for it before it falls due. For a key that fell due from
        /// <see cref="Globals.ReplacedKeyCoinsHeight"/>, of the vault and the generation only: the key can fall due at
        /// another block on another branch, and a re-key made there must still name this key (<see cref="SiblingTarget"/>).
        /// A re-key of the current key is still held to its ceremony having run after the key fell due here.
        /// </summary>
        public static string NextKeyHex(VaultDepositScriptRow key) => NextKeyHex(key, key.RekeyDueSinceVfxHeight);

        private static string NextKeyHex(VaultDepositScriptRow key, long dueSince) => KeyHex(key.SmartContractUID, key.Generation + 1, dueSince);

        /// <summary>Both names <see cref="NextKeyHex(VaultDepositScriptRow)"/> can give a key's successor, to look the key up by either (BtcAttestStore.ReplacedKeysNamed).</summary>
        internal static (string ByGeneration, string ByBlock) SuccessorNames(VaultDepositScriptRow key) =>
            (KeyHex(key.SmartContractUID, key.Generation + 1, key.RekeyDueSinceVfxHeight, byGeneration: true),
             KeyHex(key.SmartContractUID, key.Generation + 1, key.RekeyDueSinceVfxHeight, byGeneration: false));

        private static string KeyHex(string vaultUid, int generation, long dueSince) =>
            KeyHex(vaultUid, generation, dueSince, byGeneration: dueSince >= Globals.ReplacedKeyCoinsHeight);

        private static string KeyHex(string vaultUid, int generation, long dueSince, bool byGeneration) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                byGeneration
                    ? $"VFX-VAULT-REKEY|{vaultUid}|{generation}"
                    : $"VFX-VAULT-REKEY|{vaultUid}|{generation}|{dueSince}")))[..32].ToLowerInvariant();

        /// <summary>
        /// The first parts a UID of a recorded key's successor can have for the chain to take it, now or later: the one fixed
        /// when the key fell due here, and the one of a key that falls due from <see cref="Globals.ReplacedKeyCoinsHeight"/>.
        /// A re-key has no latest time: one made for a key due now can be recorded in a month, and one made for a key replaced
        /// since is recorded beside its successor (<see cref="SiblingTarget"/>).
        /// </summary>
        internal static IEnumerable<string> SuccessorHexes(VaultDepositScriptRow key)
        {
            if (key.RekeyDueSinceVfxHeight > 0) yield return NextKeyHex(key);
            if (key.RekeyDueSinceVfxHeight < Globals.ReplacedKeyCoinsHeight) yield return NextKeyHex(key, long.MaxValue);
        }

        /// <summary>
        /// The same for the successors of <paramref name="held"/> keys of a vault that the chain does not have now
        /// (SignedRequestCarry): a ceremony for the key after one of them ran on the branch the node left, and its key can be
        /// recorded once theirs is. Theirs come after <paramref name="recorded"/>, the highest generation the chain has, or
        /// replace a key it has, whose successors are the ones above. By the generation only, as from
        /// <see cref="Globals.ReplacedKeyCoinsHeight"/>: before it such a key names a block of the other branch.
        /// </summary>
        internal static IEnumerable<string> SuccessorHexes(string vaultUid, int recorded, int held) =>
            Enumerable.Range(recorded + 1, held + 1).Select(generation => KeyHex(vaultUid, generation, long.MaxValue));

        /// <summary>
        /// Whether a UID reads as one of a re-key's ceremony (<see cref="NewKeyUid"/>): 32 characters, ":", and a time with six
        /// digits after it. A vault's or a contract's own UID ends in the time alone, or has a longer first part.
        /// </summary>
        internal static bool IsRekeyUidForm(string? uid) => uid != null && uid.IndexOf(':') == 32 && uid.Length > 33 + 10;

        private static long _lastKeyUidTime;

        /// <summary>
        /// The time part of a re-key's UID: what follows the colon, less the six random digits <see cref="NewKeyUid"/>
        /// puts after the time. Read whole, the number was a million times any block's time, and the check that the
        /// ceremony ran after the key fell due never refused anything (fourth review, round 6).
        /// </summary>
        internal static string KeyUidTime(string keyUid)
        {
            var tail = keyUid.Substring(keyUid.IndexOf(':') + 1);
            return tail.Length > 10 ? tail[..^6] : tail; // a time in seconds has 10 digits until the year 2286
        }

        /// <summary>
        /// A UID for a re-key ceremony of this due key: its fixed first part, then the time and six digits of its leader
        /// (<see cref="LeaderDigits"/>; random when no leader is given), a new one for every attempt.
        /// </summary>
        public static string NewKeyUid(VaultDepositScriptRow key, string? leaderAddress = null)
        {
            long now = TimeUtil.GetTime(), last, next;
            do { last = Interlocked.Read(ref _lastKeyUidTime); next = Math.Max(now, last + 1); }
            while (Interlocked.CompareExchange(ref _lastKeyUidTime, next, last) != last);
            return leaderAddress == null
                ? $"{NextKeyHex(key)}:{next}{System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000):D6}"
                : $"{NextKeyHex(key)}:{next}{LeaderDigits(leaderAddress, next)}";
        }

        /// <summary>
        /// The six digits after a re-key UID's time when its leader made it: from a hash of the leader and the time. Another
        /// validator could start its own signed re-key under the UID it saw in a leader's start, reach a participant first,
        /// and the leader's start was refused there as another leader's ceremony under that UID (fourth review, round 7).
        /// A participant takes a re-key's UID only from the leader its digits name (<see cref="KeyUidLeaderRefusal"/>).
        /// Consensus reads only the fixed first part.
        /// </summary>
        public static string LeaderDigits(string leaderAddress, long time)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"VFX-REKEY-UID|{leaderAddress}|{time}"));
            return (BitConverter.ToUInt32(hash, 0) % 1_000_000).ToString("D6");
        }

        /// <summary>Why a participant refuses a re-key start under this UID from this leader: its digits are not the leader's.</summary>
        public static string? KeyUidLeaderRefusal(string? keyUid, string? leaderAddress)
        {
            var uid = keyUid ?? "";
            if (uid.IndexOf(':') != 32 || !long.TryParse(KeyUidTime(uid), out var time) || string.IsNullOrEmpty(leaderAddress)) return "the re-key's UID does not read as one";
            return uid.EndsWith(LeaderDigits(leaderAddress, time), StringComparison.Ordinal) && uid.Length == 33 + time.ToString().Length + 6
                ? null : "the re-key's UID was made by another leader";
        }

        /// <summary>
        /// The ceremonies one leader has finished here for one due key, at most. The share of each is kept, as the chain can
        /// record any of them (<see cref="SuccessorHexes"/>), so what a leader can have kept by never sending its re-keys
        /// needs an end. A validator that sends its own leads a few an hour at most, and one that is recorded is the last: it
        /// would take months of ceremonies that all finish and are all refused by the chain to get here.
        /// </summary>
        internal static int MaxFinishedPerLeader = 5_000;

        /// <summary>
        /// Why a validator does not join a ceremony under this UID, as far as the shares it leaves are kept for good; null when
        /// it may. A re-key's runs under the UID of the next key of the vault it names, which the chain will ask of it, and by
        /// a leader with fewer than <see cref="MaxFinishedPerLeader"/> finished for that key here. Any other ceremony runs under
        /// no UID of a re-key's form: anyone may lead one, and its share would be kept, and count against the validator whose
        /// digits the UID carries, though the chain takes no such ceremony's key for a re-key's.
        /// </summary>
        public static string? KeptShareRefusal(string? keyUid, string? rekeyOf, string? leaderAddress)
        {
            if (string.IsNullOrEmpty(rekeyOf)) return IsRekeyUidForm(keyUid) ? "This UID has the form of a re-key's: only the re-key of the vault it is for runs under it." : null;
            if (BtcAttestStore.ScriptRowForVault(rekeyOf) is not { } key) return null;
            if (keyUid?.StartsWith(NextKeyHex(key) + ":", StringComparison.Ordinal) != true) return $"the re-key's UID is not the one fixed for vault {rekeyOf}'s next key";
            var finished = VerifiedXCore.Bitcoin.FROST.Models.FrostValidatorKeyStore.IdsStartingWith(NextKeyHex(key) + ":");
            return finished.Count >= MaxFinishedPerLeader && finished.Count(uid => KeyUidLeaderRefusal(uid, leaderAddress) == null) >= MaxFinishedPerLeader
                ? $"this leader has finished {MaxFinishedPerLeader} key ceremonies for vault {rekeyOf}'s next key here and none is recorded" : null;
        }

        /// <summary>The vault whose due key's successor a UID would be (its first part is that key's <see cref="NextKeyHex"/>); null when none.</summary>
        public static string? DueKeyClaiming(string? uid, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(uid) || uid.IndexOf(':') != 32) return null;
            var hex = uid.Substring(0, 32).ToLowerInvariant();
            return KeyHolderIndex.DueVault(hex, db ?? BtcAttestStore.Db);
        }

        private static bool LooksLikeContractUid(string uid)
        {
            var colon = uid.IndexOf(':');
            return colon == 32 && uid.Length > 33 && uid.Length <= 64
                && uid.Take(32).All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))
                && uid.Skip(33).All(c => c >= '0' && c <= '9');
        }

        /// <summary>
        /// Applies a mined re-key, verified again against the state it lands on: the new key becomes the vault's
        /// current key and the old one is retired, then the old key's coins are fixed on transactions to the new one.
        /// </summary>
        public static void ApplyRekey(VerifiedXCore.Models.Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            if (!BtcRekey.TryParse(tx?.Data, out var rekey, out var parseReason) || rekey == null)
            {
                ErrorLogUtility.LogError($"Re-key {tx?.Hash} at block {vfxHeight} was not applied: {parseReason}", "BtcVaultKeys.ApplyRekey()");
                return;
            }
            var refusal = RekeyRefusal(rekey, tx!.Timestamp, vfxHeight, out var newKey, db);
            if (refusal != null || newKey == null)
            {
                ErrorLogUtility.LogError($"Re-key {tx!.Hash} of vault {rekey.ContractUID} at block {vfxHeight} was not applied: {refusal}", "BtcVaultKeys.ApplyRekey()");
                return;
            }
            if (newKey.SiblingOfScriptHex != null)
            {
                // Recorded beside the current key, retired: what was paid to it is reported from its first watched block
                // (from when the key it replaces fell due), and swept to the current key.
                BtcAttestStore.SaveScript(newKey, db);
                SCLogUtility.Log($"Vault {rekey.ContractUID} records key {newKey.KeyUID} (address {newKey.DepositAddress}), made on another branch for its key of generation {newKey.Generation - 1} at block {vfxHeight}; coins paid to it are swept to the current key.", "BtcVaultKeys.ApplyRekey()");
                BtcWithdrawals.PlanSweeps(rekey.ContractUID, vfxHeight, db);
                return;
            }
            var old = BtcAttestStore.ScriptRowForVault(rekey.ContractUID, db)!;
            old.RetiredAtVfxHeight = vfxHeight;
            BtcAttestStore.SaveScript(old, db);
            BtcAttestStore.SaveScript(newKey, db);
            SCLogUtility.Log($"Vault {rekey.ContractUID} moved to a new key at block {vfxHeight}: generation {newKey.Generation}, {newKey.Holders!.Count} holders, {newKey.MinSigners} sign, address {newKey.DepositAddress} (key {newKey.KeyUID}). The coins of generation {old.Generation} are sent to it.", "BtcVaultKeys.ApplyRekey()");
            BtcWithdrawals.PlanSweeps(rekey.ContractUID, vfxHeight, db);
        }
    }
}
