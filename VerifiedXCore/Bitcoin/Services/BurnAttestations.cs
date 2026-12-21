using System.Collections.Concurrent;
using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>A Base burn the seats attested, as chain state holds it. The id is the burn's hash and its kind.</summary>
    public sealed class BurnAttestationRow
    {
        [BsonId] public string Id { get; set; } = "";
        public string BurnHash { get; set; } = "";
        public string BurnType { get; set; } = "";
        public long AmountSats { get; set; }
        public string Destination { get; set; } = "";
        public string Burner { get; set; } = "";
        public long MinPayoutSats { get; set; }
        /// <summary>The change point of the seats that signed.</summary>
        public long Epoch { get; set; }
        public List<string> Signers { get; set; } = new();
        public string TransactionHash { get; set; } = "";
        public long RecordedAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
        /// <summary>From Globals.BaseBurnFloorHeight: the Base block of the burn, as the seats attested it. Null before it.</summary>
        public long? BaseBlockNumber { get; set; }
    }

    /// <summary>
    /// Exits attested by the seats (trust model of 3 December 2026, TM-X2). From <see cref="Globals.SeatRolesHeight"/> a
    /// Base burn pays out on VFX (a pool unlock, an exit to Bitcoin, or a refund of a burn that cannot be paid) only once
    /// at least ceil(2N/3) seats of P have each signed, from their own read of Base, what the burn was. The committee
    /// collects those signatures, but its majority alone no longer decides.
    /// <list type="bullet">
    /// <item>Each seat signs <see cref="Message"/>: the burn, its kind, amount, destination, burner and least payout, the
    /// change point of the seats (the epoch) and this chain's id. It signs only what its own
    /// <see cref="BaseBridgeService.ReadBurnAsync"/> shows: two agreeing providers at a finalized block.</item>
    /// <item>The signatures ride in a sender-less <see cref="TransactionType.VBTC_V2_BURN_ATTESTATION"/>, under the
    /// attestation transactions' own size limit and this class's rule, and applying it records the burn as attested.</item>
    /// <item>An exit is valid only when an attestation that matches it was recorded in an earlier block.</item>
    /// </list>
    /// Every rule reads the seat sets and this table, so a replay from below the height judges as the live node did.
    /// </summary>
    public static class BurnAttestations
    {
        public const string Collection = "burn_attestations";
        public const string PoolExit = "POOL_EXIT";
        public const string BtcExit = "BTC_EXIT";
        public const string Refund = "BTC_REFUND";

        /// <summary>What a seat signs about a burn: the burn itself, as Base shows it.</summary>
        public sealed class Claim
        {
            public string BurnHash { get; set; } = "";
            public string BurnType { get; set; } = "";
            public long AmountSats { get; set; }
            /// <summary>The VFX address of a pool unlock, the Bitcoin address of an exit; empty for a refund.</summary>
            public string Destination { get; set; } = "";
            /// <summary>The Base address that burned; empty when the exit does not name it.</summary>
            public string Burner { get; set; } = "";
            public long MinPayoutSats { get; set; }
            /// <summary>
            /// From Globals.BaseBurnFloorHeight: the Base block the burn is in, which each seat checks on its own read and the
            /// chain holds to the floor (Globals.BaseBurnFloorBlock). Null before the height, and the message is V1's then.
            /// </summary>
            public long? BaseBlockNumber { get; set; }
        }

        public sealed class SeatSignature
        {
            public string Signer { get; set; } = "";
            public string Signature { get; set; } = "";
        }

        public static bool Active(long height) => height >= Globals.SeatRolesHeight;

        /// <summary>Signatures an attestation needs from P of <paramref name="n"/> seats: two thirds, rounded up.</summary>
        public static int Need(int n) => (2 * n + 2) / 3;

        private static string Hash(string? h) => ConsensusMessageFormatter.NormalizeHash((h ?? "").Trim());

        /// <summary>The text a seat signs for <paramref name="c"/> as P at change point <paramref name="epoch"/>.</summary>
        public static string Message(Claim c, long epoch) => c.BaseBlockNumber is long block
            ? $"VFX_BURN_ATTEST_V2|{ConsensusMessageFormatter.ChainId}|{epoch}|{Hash(c.BurnHash)}|{c.BurnType}|{c.AmountSats}|{c.Destination}|{(c.Burner ?? "").ToLowerInvariant()}|{c.MinPayoutSats}|{block}"
            : $"VFX_BURN_ATTEST_V1|{ConsensusMessageFormatter.ChainId}|{epoch}|{Hash(c.BurnHash)}|{c.BurnType}|{c.AmountSats}|{c.Destination}|{(c.Burner ?? "").ToLowerInvariant()}|{c.MinPayoutSats}";

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<BurnAttestationRow> Rows(LiteDatabase? db) => (db ?? Db).GetCollection<BurnAttestationRow>(Collection);
        public static void EnsureIndexes(LiteDatabase db) => db.GetCollection<BurnAttestationRow>(Collection).EnsureIndex(x => x.LastModifiedHeight);
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) => Rows(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        private static string IdOf(string burnHash, string burnType) => $"{Hash(burnHash)}|{burnType}";

        /// <summary>The recorded attestation of a burn of a kind, or null.</summary>
        public static BurnAttestationRow? Row(string burnHash, string burnType, LiteDatabase? db = null)
        {
            if (string.IsNullOrWhiteSpace(burnHash) || (db == null && Db == null)) return null;
            var row = Rows(db).FindById(IdOf(burnHash, burnType));
            return row != null && row.Id == IdOf(burnHash, burnType) ? row : null;
        }

        // ── The transaction ────────────────────────────────────────────────────────────────────────

        /// <summary>The transaction's data: the claim, the epoch, the signatures, each field by its exact name.</summary>
        public sealed record Parsed(Claim Claim, long Epoch, List<SeatSignature> Signatures);

        public static Parsed? Parse(string? data, long height)
        {
            JObject o;
            try { o = ConsensusData.ParseObjectNoDates(data, height); }
            catch { return null; }
            string? S(JObject x, string name) => x.TryGetValue(name, StringComparison.Ordinal, out var t) && t.Type == JTokenType.String ? t.Value<string>() : null;
            long? L(JObject x, string name) => x.TryGetValue(name, StringComparison.Ordinal, out var t) && t.Type == JTokenType.Integer ? t.Value<long>() : null;
            var claim = new Claim
            {
                BurnHash = S(o, "BurnHash") ?? "", BurnType = S(o, "BurnType") ?? "", AmountSats = L(o, "AmountSats") ?? 0,
                Destination = S(o, "Destination") ?? "", Burner = S(o, "Burner") ?? "", MinPayoutSats = L(o, "MinPayoutSats") ?? 0,
                BaseBlockNumber = o.ContainsKey("BaseBlockNumber") ? L(o, "BaseBlockNumber") ?? -1 : null,  // present and not an integer: no block
            };
            if (!o.TryGetValue("Signatures", StringComparison.Ordinal, out var sigTok) || sigTok is not JArray sigs) return null;
            var list = new List<SeatSignature>();
            foreach (var s in sigs)
            {
                if (s is not JObject so) return null;
                list.Add(new SeatSignature { Signer = S(so, "Signer") ?? "", Signature = S(so, "Signature") ?? "" });
            }
            var epoch = L(o, "Epoch");
            return epoch == null ? null : new Parsed(claim, epoch.Value, list);
        }

        /// <summary>The canonical data of an attestation: the fields in one order, the signatures by signer.</summary>
        public static string ToData(Claim c, long epoch, IEnumerable<SeatSignature> signatures)
        {
            var sigs = signatures.OrderBy(s => s.Signer, StringComparer.Ordinal).Select(s => new { s.Signer, s.Signature }).ToList();
            // The Base block only when the claim names one (from Globals.BaseBurnFloorHeight): before it the data is V1's, byte for byte.
            return c.BaseBlockNumber is long block
                ? JsonConvert.SerializeObject(new
                {
                    BurnHash = Hash(c.BurnHash), c.BurnType, c.AmountSats, c.Destination, Burner = (c.Burner ?? "").ToLowerInvariant(), c.MinPayoutSats,
                    BaseBlockNumber = block, Epoch = epoch, Signatures = sigs,
                })
                : JsonConvert.SerializeObject(new
                {
                    BurnHash = Hash(c.BurnHash), c.BurnType, c.AmountSats, c.Destination, Burner = (c.Burner ?? "").ToLowerInvariant(), c.MinPayoutSats,
                    Epoch = epoch, Signatures = sigs,
                });
        }

        /// <summary>
        /// Why an attestation transaction mined at <paramref name="height"/> is refused, or null: from the roles height, a burn
        /// not yet attested, of a known kind, named at the epoch of P in force for the block, signed by at least ceil(2N/3)
        /// distinct seats of that P, every signature valid. From Globals.SlashBurnHeight a seat slashed before the block
        /// counts for nothing (its signature is not read) and N stays P's. The same answer on every node at a height.
        /// </summary>
        public static string? Refusal(Parsed? a, long height, LiteDatabase? db = null)
        {
            if (!Active(height)) return "Burn attestations are taken only from the seats' roles height.";
            if (a == null) return "The burn attestation does not parse.";
            var c = a.Claim;
            if (string.IsNullOrWhiteSpace(c.BurnHash)) return "The burn attestation names no burn.";
            if (c.BurnType != PoolExit && c.BurnType != BtcExit && c.BurnType != Refund) return $"A burn attestation's kind is {PoolExit}, {BtcExit} or {Refund}.";
            if (c.AmountSats <= 0) return "A burn attestation names an amount.";
            // From BridgeBurnOutcomeHeight an exit to Bitcoin may be attested to a blank destination, as Base allows one: its row is
            // what a refund of it is judged on, and an exit to "" is refused by the exit's own fields.
            var blankBtcExit = c.BurnType == BtcExit && height >= Globals.BridgeBurnOutcomeHeight;
            if (c.BurnType == Refund ? !string.IsNullOrWhiteSpace(c.Destination) : string.IsNullOrWhiteSpace(c.Destination) && !blankBtcExit)
                return "A burn attestation names a destination for an exit, and none for a refund.";
            // Every field is the one Base shows (a seat signs nothing else), so a burn has one attestation per kind and nobody
            // can record another first: the burner always, a least payout only on an exit to Bitcoin.
            if (!BridgeBurnRefundRules.IsBurnerAddress(c.Burner)) return "A burn attestation names the burner as a Base address (\"0x\" and 40 lower-case hex digits).";
            if (c.BurnType != BtcExit && c.MinPayoutSats != 0) return "Only an exit to Bitcoin names a least payout.";
            // From BaseBurnFloorHeight the seats attest the burn's Base block, and none below the floor: a chain restarted with no
            // record of the burns paid before it would otherwise pay each again. Before it no block is named (V1).
            if (height >= Globals.BaseBurnFloorHeight)
            {
                if (c.BaseBlockNumber is not long block || block < 0) return "From the burn floor's height an attestation names the burn's Base block.";
                if (block < Globals.BaseBurnFloorBlock) return $"The burn is in Base block {block}, below the floor {Globals.BaseBurnFloorBlock}: it is not paid.";
            }
            else if (c.BaseBlockNumber != null) return "An attestation names a Base block only from the burn floor's height.";
            if (Row(c.BurnHash, c.BurnType, db) != null) return "This burn is already attested.";
            var set = ValidatorSeats.SetInForceAt(height, db);
            if (set == null || set.Members.Count == 0) return "No seats are in force to attest a burn.";
            if (a.Epoch != set.ChangePointHeight) return $"The attestation is by the seats of change point {a.Epoch}; the seats in force are those of {set.ChangePointHeight}.";
            if (a.Signatures.Count > set.Members.Count) return "The attestation carries more signatures than there are seats.";
            var members = new HashSet<string>(set.Members, StringComparer.Ordinal);
            // From the burn height a seat slashed before this block signs for nothing, and the seats needed stay those of P.
            var slashed = VerifiedXCore.Services.ValidatorBond.SlashedAmong(members, height, db);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var counted = 0;
            var message = Message(c, a.Epoch);
            foreach (var s in a.Signatures)
            {
                if (!members.Contains(s.Signer)) return $"{s.Signer} is not a seat of change point {a.Epoch}.";
                if (!seen.Add(s.Signer)) return $"{s.Signer} signs the attestation twice.";
                if (slashed.Contains(s.Signer)) continue;
                if (!VerifiedXCore.Services.SignatureService.VerifySignature(s.Signer, message, s.Signature)) return $"{s.Signer}'s signature is not over this burn.";
                counted++;
            }
            var need = Need(set.Members.Count);
            return counted < need ? $"The burn is attested by {counted} seats{(slashed.Count > 0 ? " that are not slashed" : "")}; it needs {need} of {set.Members.Count}." : null;
        }

        /// <summary>Block application: the attestation is recorded, once per burn and kind.</summary>
        public static void Apply(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_BURN_ATTESTATION || !Active(height)) return;
            var a = Parse(tx.Data, height);
            if (a == null || Row(a.Claim.BurnHash, a.Claim.BurnType, db) != null) return;
            Rows(db).Upsert(new BurnAttestationRow
            {
                Id = IdOf(a.Claim.BurnHash, a.Claim.BurnType),
                BurnHash = Hash(a.Claim.BurnHash), BurnType = a.Claim.BurnType, AmountSats = a.Claim.AmountSats,
                Destination = a.Claim.Destination, Burner = (a.Claim.Burner ?? "").ToLowerInvariant(), MinPayoutSats = a.Claim.MinPayoutSats,
                Epoch = a.Epoch, Signers = a.Signatures.Select(s => s.Signer).OrderBy(s => s, StringComparer.Ordinal).ToList(),
                TransactionHash = tx.Hash ?? "", RecordedAtHeight = height, LastModifiedHeight = StateWriteContext.StampHeight,
                BaseBlockNumber = height >= Globals.BaseBurnFloorHeight ? a.Claim.BaseBlockNumber : null,
            });
        }

        /// <summary>
        /// Why an exit mined at <paramref name="height"/> is refused for want of the seats' attestation, or null: from the roles
        /// height an attestation of its burn and kind must be recorded (in an earlier block, as state holds only those), with
        /// the amount, and each of the destination, least payout and burner the exit names.
        /// </summary>
        public static string? ExitRefusal(string burnType, string? burnHash, long amountSats, string? destination, long? minPayoutSats, string? burner, long height, LiteDatabase? db = null)
        {
            if (!Active(height)) return null;
            var row = Row(burnHash ?? "", burnType, db);
            if (row == null) return $"From the seats' roles height an exit needs two thirds of the seats to attest its burn first; burn {burnHash} ({burnType}) is not attested.";
            if (row.AmountSats != amountSats) return $"The seats attested {row.AmountSats} sats for burn {burnHash}, not {amountSats}.";
            // From BridgeBurnOutcomeHeight a Bitcoin exit is held to every fact the seats attested: no least payout named is
            // 0 (what its votes and apply use) and no burner names nobody. Optional, a committee could leave the least
            // payout out and pay a holder below it.
            if (burnType == BtcExit && height >= Globals.BridgeBurnOutcomeHeight)
            {
                minPayoutSats ??= 0;
                burner ??= "";
            }
            // From BridgeBurnOutcomeHeight compared as every read of Base now gives a destination (BaseBridgeService.BoundedDestination):
            // a row attested with a destination longer than any address matches the digest that stands for it.
            var sameDestination = height >= Globals.BridgeBurnOutcomeHeight
                ? destination == null || string.Equals(BaseBridgeService.BoundedDestination(row.Destination), BaseBridgeService.BoundedDestination(destination), StringComparison.Ordinal)
                : destination == null || string.Equals(row.Destination ?? "", destination.Trim(), StringComparison.Ordinal);
            if (!sameDestination) return $"The seats attested burn {burnHash} to {row.Destination}, not {destination}."; // a blank one is stored as none
            if (minPayoutSats != null && row.MinPayoutSats != minPayoutSats.Value) return $"The seats attested a least payout of {row.MinPayoutSats} sats for burn {burnHash}, not {minPayoutSats}.";
            if (burner != null && !string.Equals(row.Burner, burner.Trim().ToLowerInvariant(), StringComparison.Ordinal)) return $"The seats attested burn {burnHash} by {row.Burner}, not {burner}.";
            return null;
        }

        // ── A seat signs ───────────────────────────────────────────────────────────────────────────

        private sealed record ReadVerdict(DateTime At, BaseBridgeService.BurnRead Read);
        private static readonly ConcurrentDictionary<string, ReadVerdict> _reads = new(StringComparer.Ordinal);
        private static readonly SemaphoreSlim _reading = new(4, 4);
        /// <summary>A reading slot for this node's own asks alone: slow reads others caused never keep its own signature waiting.</summary>
        private static readonly SemaphoreSlim _readingOwn = new(1, 1);
        /// <summary>This node's own reads per minute, counted apart: never refused for what others asked.</summary>
        public const int OwnReadsPerMinute = 30;
        /// <summary>Misses (a burn id Base shows no burn for) in <see cref="MissWindow"/> from which an asker is held to <see cref="ReadsPerMinuteAfterMisses"/>.</summary>
        public const int MissesBeforeLimit = 3;
        public static readonly TimeSpan MissWindow = TimeSpan.FromMinutes(10);
        public const int ReadsPerMinuteAfterMisses = 1;
        /// <summary>Reads an asker with no misses gets each minute even when the seat's whole budget for the minute is spent.</summary>
        public const int ReadsFloorInGoodStanding = 2;
        /// <summary>Stands in for the clock in tests.</summary>
        internal static Func<DateTime> Clock = () => DateTime.UtcNow;
        private static readonly Queue<DateTime> _ownReads = new();
        /// <summary>By asker: when each of its misses was, once per burn asked.</summary>
        private static readonly Dictionary<string, Dictionary<string, DateTime>> _missesByAsker = new(StringComparer.Ordinal);
        private static readonly TimeSpan ReadKept = TimeSpan.FromMinutes(5);
        /// <summary>A "not yet" answer is kept this long: a burn Base does not show yet is not asked for again at each request.</summary>
        private static readonly TimeSpan NotYetKept = TimeSpan.FromSeconds(30);
        /// <summary>Base reads a seat makes for attestations, at most, per minute, whoever asks.</summary>
        public const int ReadsPerMinute = 120;
        /// <summary>
        /// The reads one asker's requests may cause per minute: an eighth of the whole, so no one asker, and no seven
        /// together, can use up the reads every other asker's burns need.
        /// </summary>
        public const int ReadsPerAskerPerMinute = ReadsPerMinute / 8;
        private static readonly ConcurrentQueue<DateTime> _recentReads = new();
        /// <summary>By asker: when its requests caused a read in the last minute. Askers are seats and casters only, so it stays small.</summary>
        private static readonly Dictionary<string, Queue<DateTime>> _readsByAsker = new(StringComparer.Ordinal);

        /// <summary>
        /// The reads of Base under way, by burn: an ask that comes while one is read waits for that read, and costs no other.
        /// Every caster that holds a burn asks the seats for it, at about the same time. A read that ends with none made (its
        /// asker's share of reads was spent) is null: an ask waiting for it then tries for itself.
        /// </summary>
        private static readonly ConcurrentDictionary<string, Task<BaseBridgeService.BurnRead?>> _readsUnderWay = new(StringComparer.Ordinal);

        /// <summary>
        /// This seat's Base read of a burn, kept for a few minutes: each read costs two providers. One ask reads a burn at a
        /// time (<see cref="_readsUnderWay"/>), and asks that come meanwhile share its read. The ask that reads is chosen
        /// first, and the kept reads are looked at again once it is, so only a read made counts: to the whole budget and to
        /// <paramref name="asker"/>'s own share of it.
        /// </summary>
        private static async Task<BaseBridgeService.BurnRead> ReadAsync(string burnHash, bool vfxExit, string asker)
        {
            var key = $"{Hash(burnHash)}|{vfxExit}";
            while (true)
            {
                if (Kept(key) is { } kept) return kept;
                var reading = new TaskCompletionSource<BaseBridgeService.BurnRead?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var started = _readsUnderWay.GetOrAdd(key, reading.Task);
                if (started != reading.Task)
                {
                    if (await started is { } shared) return shared;
                    continue;                                     // that ask made no read: this one tries for itself
                }
                try
                {
                    // Kept by a read that ended between the look above and this ask's turn: no read is made, none is counted.
                    if (Kept(key) is { } justKept) { reading.SetResult(justKept); return justKept; }
                    if (Spend(asker) is { } refused) { reading.SetResult(null); return refused; }
                    var read = await ReadOnceAsync(burnHash, vfxExit, key, IsOwn(asker));
                    reading.SetResult(read);
                    return read;
                }
                catch (Exception ex) { reading.TrySetException(ex); throw; }
                finally { _readsUnderWay.TryRemove(new KeyValuePair<string, Task<BaseBridgeService.BurnRead?>>(key, reading.Task)); }
            }
        }

        /// <summary>The read of a burn this seat keeps, while it is kept.</summary>
        private static BaseBridgeService.BurnRead? Kept(string key) =>
            _reads.TryGetValue(key, out var known) && DateTime.UtcNow - known.At < (known.Read.NotYet ? NotYetKept : ReadKept) ? known.Read : null;

        /// <summary>One read counted to the whole budget and to <paramref name="asker"/>'s share; why not, when either is spent.</summary>
        private static BaseBridgeService.BurnRead? Spend(string asker)
        {
            lock (_readsByAsker)
            {
                var now = Clock();
                // This node's own asks (its own signature for a burn it holds) are counted apart and never refused for what
                // others asked: eight askers spending the shared budget no longer stopped this seat's own attestations.
                if (IsOwn(asker))
                {
                    while (_ownReads.Count > 0 && now - _ownReads.Peek() > TimeSpan.FromMinutes(1)) _ownReads.Dequeue();
                    if (_ownReads.Count >= OwnReadsPerMinute)
                        return new BaseBridgeService.BurnRead(BaseBridgeService.BurnVerdict.NotYet, null, "this seat has made its own Base reads for this minute");
                    _ownReads.Enqueue(now);
                    return null;
                }
                while (_recentReads.TryPeek(out var oldest) && now - oldest > TimeSpan.FromMinutes(1)) _recentReads.TryDequeue(out _);
                foreach (var (who, times) in _readsByAsker.ToList())
                {
                    while (times.Count > 0 && now - times.Peek() > TimeSpan.FromMinutes(1)) times.Dequeue();
                    if (times.Count == 0) _readsByAsker.Remove(who);
                }
                _readsByAsker.TryGetValue(asker, out var mine);
                var used = mine?.Count ?? 0;
                // An asker whose recent ids were no burns (a read of Base each) is held to one read a minute until those age
                // out; one with none keeps a floor of reads even when the whole budget is spent by others.
                var misses = MissesOf(asker, now);
                if (misses >= MissesBeforeLimit && used >= ReadsPerMinuteAfterMisses)
                    return new BaseBridgeService.BurnRead(BaseBridgeService.BurnVerdict.NotYet, null, "this asker's recent requests named no burn; it is held to one Base read a minute for now");
                var floor = misses == 0 && used < ReadsFloorInGoodStanding;
                if (_recentReads.Count >= ReadsPerMinute && !floor)
                    return new BaseBridgeService.BurnRead(BaseBridgeService.BurnVerdict.NotYet, null, "this seat has made its Base reads for this minute");
                if (used >= ReadsPerAskerPerMinute)
                    return new BaseBridgeService.BurnRead(BaseBridgeService.BurnVerdict.NotYet, null, "this seat has made the Base reads for this asker's requests this minute");
                _recentReads.Enqueue(now);
                if (mine == null) _readsByAsker[asker] = mine = new Queue<DateTime>();
                mine.Enqueue(now);
                return null;
            }
        }

        private static bool IsOwn(string asker) =>
            !string.IsNullOrEmpty(Globals.ValidatorAddress) && string.Equals(asker, Globals.ValidatorAddress, StringComparison.Ordinal);

        /// <summary>The asker's misses in the last <see cref="MissWindow"/>; older ones are let go.</summary>
        private static int MissesOf(string asker, DateTime now)
        {
            if (!_missesByAsker.TryGetValue(asker, out var misses)) return 0;
            foreach (var old in misses.Where(m => now - m.Value > MissWindow).Select(m => m.Key).ToList()) misses.Remove(old);
            if (misses.Count == 0) _missesByAsker.Remove(asker);
            return misses.Count;
        }

        /// <summary>
        /// Notes a miss for <paramref name="asker"/> when Base shows no burn for what it asked (not a burn, or no receipt the
        /// providers agree on), once per burn: honest askers ask only for burns their own watcher saw final on Base.
        /// </summary>
        private static void NoteIfMiss(string asker, string key, BaseBridgeService.BurnRead read)
        {
            if (IsOwn(asker)) return;
            var miss = read.Verdict == BaseBridgeService.BurnVerdict.NotABurn
                || read.NotYet && (read.Reason ?? "").IndexOf(BaseRpc.ReceiptNotFound, StringComparison.OrdinalIgnoreCase) >= 0;
            if (!miss) return;
            lock (_readsByAsker)
            {
                if (!_missesByAsker.TryGetValue(asker, out var misses)) _missesByAsker[asker] = misses = new Dictionary<string, DateTime>(StringComparer.Ordinal);
                misses.TryAdd(key, Clock());
            }
        }

        private static async Task<BaseBridgeService.BurnRead> ReadOnceAsync(string burnHash, bool vfxExit, string key, bool own = false)
        {
            // This node's own read takes its reserved slot when the shared ones are held.
            var slot = _reading;
            if (!await _reading.WaitAsync(own ? TimeSpan.Zero : TimeSpan.FromSeconds(10)))
            {
                if (!own || !await _readingOwn.WaitAsync(TimeSpan.FromSeconds(10)))
                    return new BaseBridgeService.BurnRead(BaseBridgeService.BurnVerdict.NotYet, null, "this seat is busy reading Base");
                slot = _readingOwn;
            }
            try
            {
                var read = await BaseBridgeService.ReadBurnAsync(burnHash, vfxExit);
                _reads[key] = new ReadVerdict(DateTime.UtcNow, read);
                foreach (var old in _reads.Where(kv => DateTime.UtcNow - kv.Value.At > ReadKept).Select(kv => kv.Key).ToList()) _reads.TryRemove(old, out _);
                return read;
            }
            finally { slot.Release(); }
        }

        /// <summary>How far an ask's time may be from this node's clock, either way, in seconds.</summary>
        public const long AskWindowSeconds = 300;

        /// <summary>
        /// What an asker signs: the claim as the seats sign it, the time of the ask, the asker and the seat asked. Naming the
        /// seat makes a request good at that seat only: one seat cannot send what it was asked on to others.
        /// </summary>
        public static string AskMessage(Claim c, long epoch, long time, string asker, string seat) => $"BURN-ATTEST-ASK|{Message(c, epoch)}|{time}|{asker}|{seat}";

        /// <summary>Why a request is refused unchecked: too many signatures to check from its caller for now (BtcReportSignatureBudget.TryTakeForBurnAsk).</summary>
        public const string AskBudgetRefusal = "too many requests to check from this caller; send it again later";

        /// <summary>Requests one asker may make of this seat per minute, whatever they ask for (four times its share of reads).</summary>
        public const int RequestsPerAskerPerMinute = ReadsPerAskerPerMinute * 4;

        /// <summary>
        /// By asker (seats and casters only: a record is made once a request's signature checks): the requests it made in the
        /// last minute, and the ones answered while their time is good, so each is answered once. Bounded per asker by the
        /// request rate, and pruned from the oldest end only.
        /// </summary>
        private sealed class AskerRecord
        {
            public readonly Queue<long> Requests = new();
            public readonly Queue<(long At, string Signature)> Answered = new();
            public readonly HashSet<string> Seen = new(StringComparer.Ordinal);
        }
        private static readonly Dictionary<string, AskerRecord> _askers = new(StringComparer.Ordinal);

        /// <summary>
        /// A request from another node (valapi SignBurnAttestation): answered only when <paramref name="asker"/> signed it with
        /// its validator key, at a time within <see cref="AskWindowSeconds"/> of this node's clock, and is a seat of the P in
        /// force for the next block or a caster of the committee for it (the exit's handler is one). Each asker has its own
        /// share of this seat's Base reads. A refusal is only a refusal: nothing is banned. A copy of a request answered
        /// already is refused before its signature is checked, and <paramref name="mayCheck"/>, when given, is asked just
        /// before the check (a budget of the caller's that junk cannot take from the asker's own).
        /// </summary>
        public static async Task<(SeatSignature? Signature, string? Refusal)> SignAskedAsync(Claim c, long epoch, string? asker, long time, string? signature, Func<bool>? mayCheck = null)
        {
            if (string.IsNullOrEmpty(asker) || string.IsNullOrEmpty(signature)) return (null, "a request names its asker and carries the asker's signature");
            if (Math.Abs(TimeUtil.GetTime() - time) > AskWindowSeconds) return (null, $"the request's time is more than {AskWindowSeconds} s from this node's clock");
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            var seat = ValidatorSeats.SetInForceAt(next)?.Members.Contains(asker) == true;
            if (!seat && !BridgeCasterConsensus.GetCommitteeForHeight(next).Contains(asker)) return (null, "only a seat or a caster of the committee asks a seat to attest a burn");
            // Only signatures that checked are held as answered, so this matches a copy and nothing else.
            lock (_askers)
                if (_askers.TryGetValue(asker, out var asked) && asked.Seen.Contains(signature)) return (null, "this request was answered already");
            if (mayCheck != null && !mayCheck()) return (null, AskBudgetRefusal);
            var me = Globals.ValidatorAddress ?? "";
            if (!VerifiedXCore.Services.SignatureService.VerifySignature(asker, AskMessage(c, epoch, time, asker, me), signature)) return (null, "the request is not signed by its asker for this seat");
            // At most so many requests an asker a minute, and each answered once: a copy sent again, at once or later, is
            // refused before it can cost a read. Kept for as long as a request's time is good.
            lock (_askers)
            {
                var now = TimeUtil.GetTime();
                if (!_askers.TryGetValue(asker, out var record)) _askers[asker] = record = new AskerRecord();
                while (record.Requests.Count > 0 && now - record.Requests.Peek() >= 60) record.Requests.Dequeue();
                while (record.Answered.Count > 0 && now - record.Answered.Peek().At > 2 * AskWindowSeconds) record.Seen.Remove(record.Answered.Dequeue().Signature);
                if (record.Seen.Contains(signature)) return (null, "this request was answered already");
                if (record.Requests.Count >= RequestsPerAskerPerMinute) return (null, "this asker has made its requests of this seat for this minute");
                record.Requests.Enqueue(now);
                record.Answered.Enqueue((now, signature));
                record.Seen.Add(signature);
            }
            return await SignAsync(c, epoch, asker);
        }

        /// <summary>
        /// This node's signature over <paramref name="c"/> as a seat of change point <paramref name="epoch"/>, or why not: it
        /// must be a seat of the P in force for the next block at that change point, and its own read of Base must show the
        /// burn with exactly these fields. <paramref name="asker"/> is whose share of the Base reads a read counts to.
        /// </summary>
        public static async Task<(SeatSignature? Signature, string? Refusal)> SignAsync(Claim c, long epoch, string asker)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (!Active(next)) return (null, "burn attestations start at the seats' roles height");
            var set = ValidatorSeats.SetInForceAt(next);
            if (set == null || set.ChangePointHeight != epoch) return (null, $"the seats in force are those of change point {set?.ChangePointHeight}, not {epoch}");
            var me = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(me) || !set.Members.Contains(me)) return (null, "this node is not a seat");
            var account = AccountData.GetLocalValidator();
            var key = account?.GetPrivKey;
            if (account == null || key == null) return (null, "this node has no validator key");
            if (c.BurnType != PoolExit && c.BurnType != BtcExit && c.BurnType != Refund) return (null, "unknown kind of burn");
            if (BaseBridgeService.CanonicalBurnId(c.BurnHash) is not { } canonical || canonical != c.BurnHash) return (null, "a burn is named by its id in its one spelling");
            if (!BridgeBurnRefundRules.IsBurnerAddress((c.Burner ?? "").ToLowerInvariant())) return (null, "a burn attestation names the burner");
            if (c.BurnType != BtcExit && c.MinPayoutSats != 0) return (null, "only an exit to Bitcoin names a least payout");
            // A burn the chain has attested already is never attested again (Refusal): no signature for it can be used, so it
            // is refused before any Base read. Asked of a real burn, such a request read Base for nothing and was never a miss,
            // so askers repeating attested burns could spend this seat's reads for every other burn.
            if (Row(c.BurnHash, c.BurnType) != null) return (null, "this burn is attested already: no attestation of it is taken again");

            var read = await ReadAsync(c.BurnHash, vfxExit: c.BurnType == PoolExit, asker);
            // A refund is of an exit to Bitcoin or, from Globals.BridgeUnpayableBurnRefundHeight, of an exit to VFX too
            // small to pay: a burn Base shows is not one to Bitcoin is read as one to VFX.
            if (c.BurnType == Refund && !read.Ok && !read.NotYet)
                read = await ReadAsync(c.BurnHash, vfxExit: true, asker);
            // A miss counts once the read the ask ends on shows no burn: a refund's first read, of the other kind, does not.
            NoteIfMiss(asker, Hash(c.BurnHash), read);
            if (!read.Ok || read.Info == null) return (null, $"this seat's read of Base does not show the burn: {read.Reason}");
            var info = read.Info;
            if (info.AmountSats != c.AmountSats) return (null, $"Base shows {info.AmountSats} sats burned, not {c.AmountSats}");
            if (c.BurnType != Refund && !string.Equals(info.Destination?.Trim(), c.Destination, StringComparison.Ordinal)) return (null, "Base shows another destination");
            if (c.BurnType == BtcExit && info.MinPayoutSats != c.MinPayoutSats) return (null, "Base shows another least payout");
            if (!string.Equals(info.Burner, c.Burner, StringComparison.OrdinalIgnoreCase)) return (null, "Base shows another burner");
            // From the burn floor's height the claim names the burn's Base block, as this seat's own read shows it, and no block
            // below the floor is signed for.
            if (next >= Globals.BaseBurnFloorHeight)
            {
                if (c.BaseBlockNumber != info.BlockNumber) return (null, $"Base shows the burn in block {info.BlockNumber}, not {c.BaseBlockNumber?.ToString() ?? "none"}");
                if (info.BlockNumber < Globals.BaseBurnFloorBlock) return (null, $"the burn is in Base block {info.BlockNumber}, below the floor {Globals.BaseBurnFloorBlock}: it is not paid");
            }
            else if (c.BaseBlockNumber != null) return (null, "a Base block is named only from the burn floor's height");

            var signature = VerifiedXCore.Services.SignatureService.CreateSignature(Message(c, epoch), key, account.PublicKey);
            return signature == "ERROR" ? (null, "signing failed") : (new SeatSignature { Signer = me, Signature = signature }, null);
        }

        // ── The committee collects ─────────────────────────────────────────────────────────────────

        /// <summary>Test hook: no Base read kept, none counted.</summary>
        internal static void ResetReadsForTests() { BaseBridgeService.ForgetBurnReads(); _ownReads.Clear(); _missesByAsker.Clear(); _reads.Clear(); _readsUnderWay.Clear(); while (_recentReads.TryDequeue(out _)) { } lock (_readsByAsker) _readsByAsker.Clear(); lock (_askers) _askers.Clear(); }

        /// <summary>
        /// Asks one seat for its signature (valapi/Validator/SignBurnAttestation): the signature, or why there is none (the
        /// seat's own refusal, or what kept the ask from being answered). Replaced in tests.
        /// </summary>
        internal static Func<string, Claim, long, Task<(SeatSignature? Signature, string? Refusal)>> AskSeat = AskSeatAsync;

        /// <summary>The longest a seat's refusal is kept as the seat wrote it: it is another node's text, shown in this node's log.</summary>
        private const int RefusalChars = 160;

        private static async Task<(SeatSignature? Signature, string? Refusal)> AskSeatAsync(string seat, Claim c, long epoch)
        {
            var me = Globals.ValidatorAddress ?? "";
            if (seat == me) return await SignAsync(c, epoch, me);
            if (!Globals.NetworkValidators.TryGetValue(seat, out var known) || string.IsNullOrEmpty(known?.IPAddress)) return (null, "no address is known for the seat");
            var time = TimeUtil.GetTime();
            var askSignature = VerifiedXCore.Services.SignatureService.ValidatorSignature(AskMessage(c, epoch, time, me, seat));
            if (string.IsNullOrEmpty(askSignature)) return (null, "this node could not sign the ask");
            var body = JsonConvert.SerializeObject(new { Claim = c, Epoch = epoch, Asker = me, Time = time, Signature = askSignature });
            string? text;
            try { text = await NodeHttp.PostForShortReplyAsync($"http://{known.IPAddress.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/Validator/SignBurnAttestation", body); }
            catch (OperationCanceledException) { return (null, $"no answer within {NodeHttp.PeerReplyTimeout.TotalSeconds:0} s"); }
            catch (Exception) { return (null, "the seat could not be reached"); }
            if (string.IsNullOrEmpty(text)) return (null, "the seat's route did not answer the ask");
            try
            {
                var reply = BoundedJson.Parse(text, BoundedJson.ValidatorApi);
                if (reply.Type == JTokenType.String) reply = BoundedJson.Parse(reply.Value<string>() ?? "", BoundedJson.ValidatorApi);
                var signer = reply["Signer"]?.Type == JTokenType.String ? reply["Signer"]!.Value<string>() : null;
                var signature = reply["Signature"]?.Type == JTokenType.String ? reply["Signature"]!.Value<string>() : null;
                if (signer == seat && !string.IsNullOrEmpty(signature)) return (new SeatSignature { Signer = seat, Signature = signature! }, null);
                var refusal = reply["Message"]?.Type == JTokenType.String ? reply["Message"]!.Value<string>() : null;
                return (null, string.IsNullOrWhiteSpace(refusal) ? "the seat answered without its signature" : "the seat refused: " + OneLine(refusal));
            }
            catch { return (null, "the seat's answer could not be read"); }
        }

        /// <summary>Another node's text, its first <see cref="RefusalChars"/> characters on one line: it cannot add lines of its own to this node's log.</summary>
        private static string OneLine(string text) => new(text.Take(RefusalChars).Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());

        /// <summary>
        /// The asks' outcome in a line: how many seats signed of how many needed, then each reason seats gave none, most
        /// often first, with how many gave it.
        /// </summary>
        internal static string Tally(int signed, int need, IEnumerable<string> refusals)
        {
            var reasons = refusals.GroupBy(r => r, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Take(5).Select(g => $"{g.Count()}x {g.Key}").ToList();
            return $"{signed} of the {need} signatures needed" + (reasons.Count > 0 ? "; " + string.Join("; ", reasons) : "");
        }

        /// <summary>
        /// The seats' signatures over <paramref name="c"/>, asked of every seat of P in force for the next block, each checked
        /// here: the attestation's data once two thirds have signed, or null; and the tally of the asks (<see cref="Tally"/>),
        /// so a burn that waits shows which seats gave no signature and why.
        /// </summary>
        public static async Task<(string? Data, string Tally)> CollectAsync(Claim c)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            var set = ValidatorSeats.SetInForceAt(next);
            if (!Active(next) || set == null || set.Members.Count == 0) return (null, "no seats are in force");
            var epoch = set.ChangePointHeight;
            var message = Message(c, epoch);
            var signed = new ConcurrentDictionary<string, SeatSignature>(StringComparer.Ordinal);
            var refusals = new ConcurrentBag<string>();
            // A seat slashed before the next block signs for nothing there (Refusal): it is not asked.
            var slashed = VerifiedXCore.Services.ValidatorBond.SlashedAmong(set.Members, next);
            using var asking = new SemaphoreSlim(32, 32);
            await Task.WhenAll(set.Members.Where(seat => !slashed.Contains(seat)).Select(async seat =>
            {
                await asking.WaitAsync();
                try
                {
                    var (s, refusal) = await AskSeat(seat, c, epoch);
                    if (s != null && s.Signer == seat && VerifiedXCore.Services.SignatureService.VerifySignature(seat, message, s.Signature)) signed[seat] = s;
                    else refusals.Add(s != null ? "a signature not over this burn" : refusal ?? "no answer");
                }
                catch { refusals.Add("the ask failed"); }
                finally { asking.Release(); }
            }));
            var need = Need(set.Members.Count);
            return (signed.Count >= need ? ToData(c, epoch, signed.Values) : null, Tally(signed.Count, need, refusals));
        }

        /// <summary>
        /// Before an exit from the roles height: whether its burn is attested; if not, the seats are asked and an attestation
        /// is sent when two thirds sign. Null when the exit may be sent now; otherwise what it waits for.
        /// </summary>
        public static async Task<string?> EnsureAttestedAsync(Claim c)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (!Active(next) || Row(c.BurnHash, c.BurnType) != null) return null;
            if (BtcAttestTxValidator.BurnAttestationInMempool(c.BurnHash, c.BurnType)) return "the seats' attestation of the burn waits to be mined";
            // From the burn floor's height the claim names the burn's Base block, from this node's own read; a burn below the
            // floor is not asked for (no seat signs it, and it is not paid).
            if (next >= Globals.BaseBurnFloorHeight && c.BaseBlockNumber == null)
            {
                var read = await BaseBridgeService.ReadBurnAsync(c.BurnHash, vfxExit: c.BurnType == PoolExit);
                if (!read.Ok || read.Info == null) return $"the burn's Base block is not read yet: {read.Reason}";
                if (read.Info.BlockNumber < Globals.BaseBurnFloorBlock)
                    return $"the burn is in Base block {read.Info.BlockNumber}, below the floor {Globals.BaseBurnFloorBlock}: it is not paid";
                c = new Claim
                {
                    BurnHash = c.BurnHash, BurnType = c.BurnType, AmountSats = c.AmountSats, Destination = c.Destination, Burner = c.Burner,
                    MinPayoutSats = c.MinPayoutSats, BaseBlockNumber = read.Info.BlockNumber,
                };
            }
            var (data, tally) = await CollectAsync(c);
            if (data == null) return $"too few seats have attested the burn yet ({tally})";
            var (ok, why) = await BtcReportService.SubmitAsync(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, data));
            return ok ? "the seats' attestation of the burn was sent; the exit follows once it is mined" : $"the seats' attestation was not taken: {why}";
        }
    }
}
