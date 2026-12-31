using System.Text;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Who should be on the vBTCb contract, from VFX alone, so no one picks the bridge's signers. Once per epoch every
    /// validator takes the registered vBTC validators at the epoch's boundary block (public, holding the 5,000 VFX
    /// validator balance, each by the Base address of its own key) and the contract's current set, and computes the same
    /// change:
    /// <list type="bullet">
    /// <item>Removals: contract validators that exited, lost the balance or were not seen for two days
    /// (<see cref="KeepSeenBlocks"/>), fewer than a third of the set in one epoch and never below the contract's minimum
    /// of 3.</item>
    /// <item>Additions, once the removals are made: registered validators not on the contract, at most enough that the
    /// newcomers stay under a third of the set (from 3 the set grows 3, 4, 5, 7, 10, ... 50), up to the contract's cap.
    /// A group that registers at once therefore cannot reach the 2/3 that mints, and the set grows over days, not in one
    /// step.</item>
    /// <item>Validators already on the contract keep their seats; newcomers are ordered by keccak256(boundary block hash,
    /// address). The hash is not known when a validator registers, so generating addresses buys no place in the order.</item>
    /// </list>
    /// </summary>
    public static class BaseSignerSetPolicy
    {
        public const long EpochBlocks = 7_200;
        /// <summary>vBTCb.sol MIN_VALIDATORS and MAX_VALIDATORS.</summary>
        public const int MinValidators = 3, MaxValidators = 50;
        /// <summary>Blocks on top of an epoch boundary before it is acted on: as deep as a lock must be before a mint.</summary>
        public const int SettleBlocks = BaseBridgeAttestationService.MintAttestationDepth;

        /// <summary>The change for one epoch: removals first, then additions, each in the order they are signed and sent.</summary>
        public sealed record Plan(long EpochHeight, IReadOnlyList<string> Removes, IReadOnlyList<string> Adds);

        /// <summary>The epoch boundary at or below <paramref name="height"/>.</summary>
        public static long EpochAt(long height) => height < 0 ? -1 : height / EpochBlocks * EpochBlocks;

        /// <summary>
        /// Blocks a validator on the contract may go without a REGISTER or HEARTBEAT before it loses its seat: two days. A
        /// validator knocked offline for a few hours keeps it, and its operator can send the heartbeat through any node.
        /// </summary>
        public const int KeepSeenBlocks = 2 * (int)EpochBlocks;

        /// <summary>The rule with every candidate also the one kept (see the overload below).</summary>
        public static Plan Compute(long epochHeight, string epochBlockHash, IEnumerable<string> candidates, IEnumerable<string> contractValidators) =>
            Compute(epochHeight, epochBlockHash, candidates, candidates, contractValidators);

        /// <summary>
        /// The rule itself: addresses in, change out. Addresses are compared and returned lower-cased. A contract validator
        /// stays while it is in <paramref name="kept"/> (or <paramref name="candidates"/>); fewer than a third of the set
        /// leave in one epoch, so knocking validators offline removes them slowly, never at once.
        /// </summary>
        public static Plan Compute(long epochHeight, string epochBlockHash, IEnumerable<string> candidates, IEnumerable<string> kept, IEnumerable<string> contractValidators)
        {
            static string Norm(string a) => a.Trim().ToLowerInvariant();
            var registered = candidates.Where(IsAddress).Select(Norm).ToHashSet();
            var staying = kept.Where(IsAddress).Select(Norm).Concat(registered).ToHashSet();
            var contract = contractValidators.Where(IsAddress).Select(Norm).Distinct().ToList();
            var onContract = contract.ToHashSet();
            string Rank(string a) => RankOf(epochBlockHash, a);

            var removes = contract.Where(c => !staying.Contains(c)).OrderBy(Rank, StringComparer.Ordinal).ToList();
            removes = removes.Take(Math.Max(0, Math.Min(contract.Count - MinValidators, (contract.Count - 1) / 3))).ToList();
            var remaining = contract.Count - removes.Count;
            var room = Math.Max(0, Math.Min(MaxValidators - remaining, (remaining - 1) / 2));
            var adds = registered.Where(c => !onContract.Contains(c)).OrderBy(Rank, StringComparer.Ordinal).Take(room).ToList();
            return new Plan(epochHeight, removes, adds);
        }

        /// <summary>
        /// The plan at <paramref name="epochHeight"/> from this node's chain: the registry as of the boundary block (committed
        /// blocks only), the balance as committed state holds it now. Newcomers must be active at the boundary; a validator
        /// already on the contract keeps its seat while it was seen in the <see cref="KeepSeenBlocks"/> before it, holds the
        /// balance and has not exited. Null when the boundary block is not on this chain.
        /// </summary>
        public static Plan? ForEpoch(long epochHeight, IEnumerable<string> contractValidators)
        {
            var blockHash = BlockchainData.StoredBlockHashAt(epochHeight);
            if (string.IsNullOrEmpty(blockHash)) return null;
            var registered = VBTCValidatorRegistry.FundedOnly(VBTCValidatorRegistry.GetActiveValidatorsAt(epochHeight).Where(v => !v.IsS3C))
                .Select(v => BaseAddressOf(v.FrostPublicKey));
            var kept = VBTCValidatorRegistry.FundedOnly(SeenAt(epochHeight, blockHash)).Select(v => BaseAddressOf(v.FrostPublicKey));
            // Ranked by what the boundary block gives as a seed: from the VRF height its mix, which its producer cannot choose.
            var seed = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(epochHeight);
            return seed == null ? null : Compute(epochHeight, seed, registered, kept, contractValidators);
        }

        // ── V6: the list is the seats (TM-B2) ───────────────────────────────────────────────────────────────

        /// <summary>V6 holds at most this many validators.</summary>
        public const int MaxValidatorsV6 = 1_000;

        /// <summary>A V6 list change: the Base addresses to add and to remove, each in ascending order as the contract takes them.</summary>
        public sealed record ChangeV6(long ChangePoint, IReadOnlyList<string> Add, IReadOnlyList<string> Remove)
        {
            public bool Empty => Add.Count == 0 && Remove.Count == 0;
            /// <summary>Every validator due to leave (<see cref="BySignaturesV6"/> says which of them go when not all may).</summary>
            public IReadOnlyList<string> Leavers { get; init; } = Array.Empty<string>();
            /// <summary>Those that have their seat and are not in the number of seats now, on the contract or not (<see cref="UncountedAt"/>).</summary>
            public IReadOnlyList<string> Uncounted { get; init; } = Array.Empty<string>();
        }

        /// <summary>
        /// From Globals.BaseBridgeV6Height the Base list is P as of the change point <paramref name="changePoint"/>, and the seats
        /// that left P whose bond still holds the stake (their exit wait, at <paramref name="nextHeight"/>), each by the Base
        /// address its own key gives (<paramref name="contacts"/>, <see cref="SeatContactsV6"/> below that height when not given).
        /// No cap but the contract's 1,000. Null before the seats are kept.
        /// </summary>
        public static List<string>? TargetV6(long changePoint, long nextHeight, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)>? contacts = null)
        {
            var set = VerifiedXCore.Services.ValidatorSeats.SetInForceAt(changePoint + 1);
            if (set == null) return null;
            var members = new HashSet<string>(set.Members, StringComparer.Ordinal);
            // From BaseListReferenceRuleHeight a seat that has left is off the target at its exit point (an S3C leaver too):
            // its hold covers the time its removal takes on the contract, not a place on the list. Kept on the target, the
            // departed addresses counted in the contract's thresholds, so a coalition under a third of P held its veto.
            var departed = changePoint >= Globals.BaseListReferenceRuleHeight ? Enumerable.Empty<string>()
                : VerifiedXCore.Services.ValidatorSeats.AllRows()
                .Where(r => r.ExitPointHeight > 0 && !members.Contains(r.Address)
                            && VerifiedXCore.Services.ValidatorBond.Holds(VerifiedXCore.Services.ValidatorBond.Row(r.Address), nextHeight))
                .Select(r => r.Address);
            // From the same rule, seats an outage suspended (finality or attestation) stay on the target while they still have their
            // seat: taken off at once, one outage left the list to the few seats that kept signing, a minority that mints alone.
            // So do seats on their way back into P (queued, returning): the reference still counts them, and their return clears
            // the outage record. Taken off as the outage ended, the seats coming back together left the list to the few that
            // had kept signing, and the floor kept only two thirds of the reference around them. (From SeatReturnsUnpacedHeight
            // they come back into P together, at the change point that ends their suspension, and none is kept while it waits: one
            // that does keeps its seat, so no change takes it off the contract either.)
            var suspended = changePoint >= Globals.BaseListReferenceRuleHeight
                ? VerifiedXCore.Services.ValidatorSeats.AllRows()
                    .Where(r => !members.Contains(r.Address) && VerifiedXCore.Services.ValidatorSeats.KeptOnBaseListOutsideP(r, changePoint))
                    .Select(r => r.Address)
                : Enumerable.Empty<string>();
            contacts ??= SeatContactsV6(nextHeight - 1);
            return members.Concat(departed).Concat(suspended)
                .Select(a => contacts.TryGetValue(a, out var c) ? BaseAddressOf(c.PublicKey).ToLowerInvariant() : "")
                .Where(IsAddress).Distinct().OrderBy(a => a, StringComparer.Ordinal).Take(MaxValidatorsV6).ToList();
        }

        /// <summary>
        /// Each address's key and address as its latest registration or heartbeat gives them, whatever came after (an exit
        /// sent asks to leave P, it does not take the key away): over a seat's sign-of-life window, a change point and the
        /// exit wait, and for a seat with none in that window as <see cref="ContactsBefore"/> finds it. So every seat in P and
        /// every seat inside its hold has one, whatever keeps it a seat. Chain data only.
        /// </summary>
        public static Dictionary<string, (string PublicKey, string IPAddress)> SeatContactsV6(long tip)
        {
            // The longest exit wait of a seat that left by the tip: from Globals.SlashBurnHeight the hold, which keeps a departed
            // seat on the list longer (ValidatorBond.WaitAfter), and from Globals.KeyShareHoldHeight as long as the oldest exit
            // still held (ValidatorBond.LongestWaitAt); as before below them.
            var window = Globals.SeatSignOfLifeBlocks + Globals.SeatChangePointBlocks + VerifiedXCore.Services.ValidatorBond.LongestWaitAt(tip);
            // From the Base list rule a suspended seat stays on the list until its suspension ends in an exit, and may send
            // nothing meanwhile: its key is looked up over that much too, or it fell off the list unseen. Both ends are judged
            // at change points, so each comes up to one later than its period.
            if (tip + 1 >= Globals.BaseListReferenceRuleHeight)
                window = Math.Max(window, Globals.SeatSuspendedExitBlocks + Math.Max(Globals.SeatSignOfLifeBlocks, Globals.SeatSuspendBlocks) + 2 * Globals.SeatChangePointBlocks);
            window = Math.Min(int.MaxValue, window);
            var latest = new Dictionary<string, (string PublicKey, string IPAddress)>(StringComparer.Ordinal);
            var addressOnly = new Dictionary<string, string>(StringComparer.Ordinal);                         // from those that give no key
            foreach (var (height, tx) in VBTCValidatorRegistry.ValidatorTxsWithin(tip, (int)window))
            {
                if (tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_REGISTER
                    && tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) continue;
                if (string.IsNullOrEmpty(tx.FromAddress)) continue;
                try
                {
                    // Read once per kept transaction (VBTCValidatorRegistry.ReadOnce); a transaction that does not parse is passed over.
                    var asText = height >= Globals.DataDatesAsTextHeight;
                    var (parsed, pub, ip) = VBTCValidatorRegistry.ReadOnce(tx, asText ? "contact-text" : "contact", () => ReadContact(tx, height));
                    if (!parsed) continue;
                    // A transaction may carry the key, the IP or both: what it carries replaces what was known, the rest stays
                    // (a heartbeat that moves a validator to a new IP without restating its key, as the registry reads it).
                    var known = latest.TryGetValue(tx.FromAddress, out var k) ? k : ("", "");
                    var key = !string.IsNullOrEmpty(pub) ? pub! : known.Item1;
                    if (key.Length > 0) latest[tx.FromAddress] = (key, !string.IsNullOrEmpty(ip) ? ip! : known.Item2);
                    else if (!string.IsNullOrEmpty(ip)) addressOnly[tx.FromAddress] = ip!;
                }
                catch { }
            }
            // A seat needs neither to stay one: a finality vote is a sign of life too, and one the other seats still hear is not
            // suspended however long no block carries anything of it.
            var from = Math.Max(0, tip - window);
            var others = VerifiedXCore.Services.ValidatorSeats.AllRows()
                .Where(r => !latest.ContainsKey(r.Address) && (r.State != VerifiedXCore.Services.SeatState.Out || r.LastSignOfLifeHeight >= from)).ToList();
            foreach (var (address, contact) in ContactsBefore(others, addressOnly, from, tip)) latest[address] = contact;
            return latest;
        }

        /// <summary>What a registration or heartbeat says of its sender's key and address; not parsed when its data does not read.</summary>
        private static (bool Parsed, string? PublicKey, string? IPAddress) ReadContact(VerifiedXCore.Models.Transaction tx, long height)
        {
            try
            {
                var data = VerifiedXCore.Utilities.ConsensusData.ParseObjectNoDates(tx.Data, height);
                return (true,
                    data["FrostPublicKey"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)data["FrostPublicKey"] : null,
                    data["IPAddress"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)data["IPAddress"] : null);
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { return (false, null, null); } // that one is this node's own, and the answer is kept
        }

        /// <summary>
        /// The key and address of seats with no registration or heartbeat that gives a key from <paramref name="from"/> on. The key
        /// is the one its last sign of life was signed with (<see cref="OwnKeyOf"/>: one block, whatever its age). The address is the
        /// one its row keeps, which every seat's does from the first change point of the roll call on (a seat without one has named
        /// none, or had asked to leave by then, ValidatorSeats.ReadAddresses), else the one its heartbeats without a key gave
        /// (<paramref name="addressOnly"/>). What that does not give is looked up in the blocks below <paramref name="from"/>
        /// (<see cref="SearchEarlier"/>).
        /// </summary>
        private static IEnumerable<(string Address, (string PublicKey, string IPAddress) Contact)> ContactsBefore(List<VerifiedXCore.Services.ValidatorSeatRow> rows,
            IReadOnlyDictionary<string, string> addressOnly, long from, long tip)
        {
            if (rows.Count == 0) yield break;
            FindOwnKeys(rows);
            var rowsHaveAddresses = VerifiedXCore.Services.ValidatorSeats.SetInForceAt(tip + 1)?.MemberAddresses != null;
            string? AddressOf(VerifiedXCore.Services.ValidatorSeatRow r) => r.LastIPAddress ?? (addressOnly.TryGetValue(r.Address, out var ip) ? ip : null);
            SearchEarlier(rows.Where(r => !_ownKeys.ContainsKey(r.Address) || (AddressOf(r) == null && !rowsHaveAddresses)).Select(r => r.Address), from);
            if (rowsHaveAddresses)
                SearchEarlier(rows.Where(r => AddressOf(r) == null && NamedBeforeTheRollCall(r)).Select(r => r.Address), Math.Min(from, Globals.SeatRollCallHeight));
            foreach (var r in rows)
            {
                var earlier = _earlierContacts.TryGetValue(r.Address, out var e) ? e : (Below: 0L, PublicKey: "", IPAddress: "");
                var key = _ownKeys.TryGetValue(r.Address, out var own) ? own : earlier.PublicKey;
                if (key.Length > 0) yield return (r.Address, (key, AddressOf(r) ?? earlier.IPAddress));
            }
        }

        /// <summary>
        /// Whether a row may be without an address though its seat named one: the seat had asked to leave, or had left, by the first
        /// change point of the roll call. From the roll call's height a row takes every address its seat names, so only the blocks
        /// below that are searched, however long the chain grows.
        /// </summary>
        private static bool NamedBeforeTheRollCall(VerifiedXCore.Services.ValidatorSeatRow r) =>
            r.LastIPAddress == null && (r.LeaveRequestedAtHeight > 0 || r.ExitPointHeight > 0);

        /// <summary>
        /// The last address a seat named on chain, from the first change point of the roll call on: the one its row keeps, else the one
        /// <see cref="FindAddresses"/> found, if a node can dial it, as every address a row keeps is. Null when it named none, or was not looked up yet (<see cref="ToFind"/>).
        /// </summary>
        internal static string? LastAddressOf(VerifiedXCore.Services.ValidatorSeatRow r) =>
            r.LastIPAddress ?? (_earlierContacts.TryGetValue(r.Address, out var e) && e.Below >= Globals.SeatRollCallHeight && VerifiedXCore.Services.VreeElection.IsDialable(e.IPAddress) ? e.IPAddress : null);

        /// <summary>
        /// Where this node asks a validator for something when the registry lists no address for it: at the one this node's directory holds, else, of a
        /// seat, at the last it named on chain (<see cref="LastAddressOf"/>). A seat need not be in the registry, as blocks may leave its heartbeats out, and
        /// the directory is empty just after a start. Null when neither has one. Only whom this node asks depends on it.
        /// </summary>
        internal static string? AddressToAskAt(string? validator) =>
            string.IsNullOrEmpty(validator) ? null
            : Globals.NetworkValidators.TryGetValue(validator, out var known) && !string.IsNullOrEmpty(known?.IPAddress) ? known.IPAddress
            : VerifiedXCore.Services.ValidatorSeats.Row(validator) is { } row ? LastAddressOf(row) : null;

        /// <summary>Those of <paramref name="rows"/> whose address has to be looked up in the blocks, and was not yet.</summary>
        internal static List<string> ToFind(IEnumerable<VerifiedXCore.Services.ValidatorSeatRow> rows) =>
            rows.Where(r => NamedBeforeTheRollCall(r) && !(_earlierContacts.TryGetValue(r.Address, out var e) && e.Below >= Globals.SeatRollCallHeight)).Select(r => r.Address).ToList();

        /// <summary>
        /// Looks these addresses' last ones up in the blocks below the roll call's height, each once. It may read far back, and stops
        /// when the stores are to be closed: what was not found by then is looked up again.
        /// </summary>
        internal static void FindAddresses(IEnumerable<string> addresses) => SearchEarlier(addresses, Globals.SeatRollCallHeight, () => DbBackgroundWork.CloseRequested);

        /// <summary>Each address's own key once found. An address has one key, so what is kept holds on any chain.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _ownKeys = new(StringComparer.Ordinal);

        /// <summary>
        /// Finds the keys of <paramref name="rows"/> in the block of each one's last sign of life: whoever sent the registration or
        /// heartbeat there, or cast a finality vote it carries, signed it, and a signature gives its signer's key.
        /// </summary>
        private static void FindOwnKeys(IEnumerable<VerifiedXCore.Services.ValidatorSeatRow> rows)
        {
            foreach (var at in rows.Where(r => !_ownKeys.ContainsKey(r.Address)).GroupBy(r => r.LastSignOfLifeHeight))
            {
                var wanted = at.Select(r => r.Address).ToHashSet(StringComparer.Ordinal);
                void Keep(string? address, string? signature)
                {
                    if (address != null && wanted.Contains(address) && OwnKeyOf(signature, address) is { } key) _ownKeys[address] = key;
                }
                foreach (var tx in BlockchainData.GetBlockByHeight(at.Key)?.Transactions ?? new List<VerifiedXCore.Models.Transaction>())
                {
                    Keep(tx.FromAddress, tx.Signature);
                    if (tx.TransactionType != VerifiedXCore.Models.TransactionType.FINALITY_VOTES) continue;
                    foreach (var c in VerifiedXCore.Services.Finality.Parse(tx.Data, at.Key) ?? new List<VerifiedXCore.Services.Finality.Carried>())
                        Keep(c.Vote.Voter, c.Signature);
                }
            }
        }

        /// <summary>The own key of each of <paramref name="rows"/> whose last sign of life gives one (<see cref="FindOwnKeys"/>: one block for each, read once).</summary>
        internal static Dictionary<string, string> OwnKeysOf(IReadOnlyCollection<VerifiedXCore.Services.ValidatorSeatRow> rows)
        {
            FindOwnKeys(rows);
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in rows)
                if (_ownKeys.TryGetValue(row.Address, out var key)) keys[row.Address] = key;
            return keys;
        }

        /// <summary>The key <paramref name="signature"/> was made with, as it names it, when <paramref name="address"/> is that key's; else null.</summary>
        private static string? OwnKeyOf(string? signature, string address)
        {
            if (signature?.Split('.', 2) is not { Length: 2 } halves) return null;
            try
            {
                var key = "04" + Convert.ToHexString(VerifiedXCore.Utilities.BoundedDecode.Base58(halves[1], 64)).ToLowerInvariant().PadLeft(128, '0');
                return VerifiedXCore.Bitcoin.FROST.FrostShareCrypto.IsOwnKey(key, address) ? key : null;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>
        /// What <see cref="SearchEarlier"/> found in the blocks below a height, "" for what it did not. Nothing of the window goes in:
        /// a block there can still be rolled back, and one that leaves it is searched then.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Below, string PublicKey, string IPAddress)> _earlierContacts = new(StringComparer.Ordinal);
        private static readonly object _searchEarlier = new();

        /// <summary>
        /// Looks for the latest registration or heartbeat of each of <paramref name="addresses"/> below <paramref name="from"/>, down
        /// to the blocks the first seats were read from (every seat has one there or later). A block is searched once for each address:
        /// after the first time only those that have left the window since. A node that runs as one leaves it finds it in the first
        /// blocks read, one started later reads back to it. Asked before each ten blocks, <paramref name="stop"/> ends it.
        /// </summary>
        private static void SearchEarlier(IEnumerable<string> addresses, long from, Func<bool>? stop = null)
        {
            long SearchedBelow(string address) => _earlierContacts.TryGetValue(address, out var k) ? k.Below : 0;
            var asked = addresses.Where(a => SearchedBelow(a) < from).ToList();
            if (asked.Count == 0) return;
            lock (_searchEarlier)
            {
                var missing = asked.Where(a => SearchedBelow(a) < from).ToDictionary(a => a, _ => (PublicKey: "", IPAddress: ""), StringComparer.Ordinal);
                var oldest = Math.Max(0, Globals.SeatPopulationHeight - Globals.SeatSignOfLifeBlocks);
                // Ten blocks a query, read forward, as ValidatorSeats.ReadAddresses does and for its reasons.
                for (var to = from - 1; missing.Count > 0; to -= 10)
                {
                    // From here down an address was searched before: what was found then stands for what is not found since.
                    foreach (var address in missing.Keys.Where(a => to < Math.Max(oldest, SearchedBelow(a))).ToList())
                    {
                        var (since, before) = (missing[address], _earlierContacts.TryGetValue(address, out var k) ? k : (Below: 0L, PublicKey: "", IPAddress: ""));
                        _earlierContacts[address] = (from, since.PublicKey.Length > 0 ? since.PublicKey : before.PublicKey, since.IPAddress.Length > 0 ? since.IPAddress : before.IPAddress);
                        missing.Remove(address);
                    }
                    if (missing.Count == 0 || stop?.Invoke() == true) break;
                    var blocks = BlockchainData.GetBlocks().Query().Where(DbQuery.Between(nameof(VerifiedXCore.Models.Block.Height), Math.Max(oldest, to - 9), to)).OrderBy(b => b.Height).ToList();
                    foreach (var block in Enumerable.Reverse(blocks))
                        foreach (var tx in Enumerable.Reverse(block.Transactions ?? new List<VerifiedXCore.Models.Transaction>()))
                        {
                            if (tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_REGISTER
                                && tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) continue;
                            if (tx.FromAddress == null || !missing.TryGetValue(tx.FromAddress, out var known)) continue;
                            var (_, pub, ip) = ReadContact(tx, block.Height);
                            if (known.PublicKey.Length == 0 && VerifiedXCore.Bitcoin.FROST.FrostShareCrypto.IsOwnKey(pub, tx.FromAddress)) known.PublicKey = pub!;
                            if (known.IPAddress.Length == 0) known.IPAddress = ip ?? "";
                            missing[tx.FromAddress] = known;
                            if (known.PublicKey.Length == 0 || known.IPAddress.Length == 0) continue;
                            _earlierContacts[tx.FromAddress] = (from, known.PublicKey, known.IPAddress);
                            missing.Remove(tx.FromAddress);
                        }
                }
            }
        }

        /// <summary>Forgets the keys and addresses found before the window, as a restart does (tests).</summary>
        internal static void ForgetContacts()
        {
            _ownKeys.Clear();
            _earlierContacts.Clear();
        }

        /// <summary>
        /// The most addresses one V6 change names, additions and removals together: a change is carried out in one Base
        /// transaction, and Base takes none with more than 16,777,216 gas. Carrying out a change that adds this many needs 12.7 million
        /// (measured; about 97,000 each), and it is sent with a fifth more (BaseValidatorSyncService.SubmitAsync).
        /// </summary>
        public const int MaxChangeV6 = 130;

        /// <summary>
        /// The change that brings <paramref name="contract"/>'s list towards <paramref name="target"/>: additions and removals,
        /// each ascending. At most <see cref="MaxChangeV6"/> addresses, removals first (in address order), then additions;
        /// the rest wait for a later change. Never one that leaves the contract below its minimum: removals give way to
        /// additions until it does not. When more additions are due than there is room for, the ones that fill it are drawn
        /// by <paramref name="drawSeed"/> (<see cref="DrawSeedV6"/>), so seats that never sign cannot keep the same places
        /// from one proposal to the next. A removal pending on the contract (<paramref name="pendingRemoval"/>, the validators
        /// it names) takes its validators off too, whichever of the two runs first, so the minimum is kept counting them:
        /// otherwise the second to run would revert and stay pending until it lapsed.
        /// <para>
        /// From the Base list rule a seat off the target is taken off the contract only once it no longer has its seat
        /// (<see cref="CountedV6"/>, by the keys of <paramref name="contacts"/>, read at this node's tip when not given). A
        /// suspended seat can come back at any time, in the contract's delay or after it, and then needs two thirds of the
        /// shorter list to be put back: with it and another off, a group under a third of the seats could refuse that, and every
        /// mint and refund. On the list it is back as soon as it signs again. Silent for good, it has lost its seat by
        /// <see cref="Globals.SeatSuspendedExitBlocks"/> at the latest, and goes then. One that is not in the number of seats meanwhile
        /// (<see cref="UncountedAt"/>) does not come on until it is again, and <see cref="BySignaturesV6"/> says when it makes room.
        /// </para>
        /// A new seat that evidence has ejected since the change point (<see cref="EjectionsAt"/>) does not come on: it would only be taken off again.
        /// </summary>
        public static ChangeV6 ChangeTo(long changePoint, IEnumerable<string> target, IEnumerable<string> contract, string drawSeed,
            IEnumerable<string>? pendingRemoval = null, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)>? contacts = null)
        {
            var want = new HashSet<string>(target.Select(a => a.ToLowerInvariant()), StringComparer.Ordinal);
            var have = new HashSet<string>(contract.Select(a => a.ToLowerInvariant()), StringComparer.Ordinal);
            var floor = FloorV6(changePoint);
            var uncounted = floor == null ? new List<string>() : UncountedAt(changePoint, contacts);
            var adds = want.Except(have).Except(uncounted).Except(EjectionsAt(Globals.LastBlock?.Height ?? -1).Keys).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var removes = have.Except(want).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var alsoLeaving = (pendingRemoval ?? Enumerable.Empty<string>()).Select(a => (a ?? "").Trim().ToLowerInvariant()).Where(have.Contains).Distinct().ToList();
            // From the Base list rule a change keeps at least FloorV6 of the validators already on the contract, a pending
            // removal counted as gone and additions not counted (not all may sign: BySignaturesV6 counts those that go); when that
            // bites, the removals made are drawn by the seed, not taken in address order (addresses can be ground).
            if (floor != null && removes.Count > 0) removes.RemoveAll(CountedV6(contacts ?? SeatContactsV6(Globals.LastBlock?.Height ?? -1)).Contains);
            if (floor != null && have.Count - removes.Count - alsoLeaving.Count(a => !removes.Contains(a, StringComparer.Ordinal)) < floor)
                removes = removes.OrderBy(a => RankOf(drawSeed, a), StringComparer.Ordinal).ThenBy(a => a, StringComparer.Ordinal).ToList();
            var r = Math.Min(removes.Count, MaxChangeV6);
            int AddsBeside(int removed) => Math.Min(adds.Count, MaxChangeV6 - removed);
            int Leaving(int removed) => removed + alsoLeaving.Count(a => !removes.Take(removed).Contains(a, StringComparer.Ordinal));
            while (r > 0 && have.Count - Leaving(r) + AddsBeside(r) < MinValidators) r--;
            while (floor != null && r > 0 && have.Count - Leaving(r) < floor) r--;
            var room = AddsBeside(r);
            var drawn = adds.Count <= room ? adds
                : adds.OrderBy(a => RankOf(drawSeed, a), StringComparer.Ordinal).ThenBy(a => a, StringComparer.Ordinal).Take(room).OrderBy(a => a, StringComparer.Ordinal).ToList();
            return new ChangeV6(changePoint, drawn, removes.Take(r).OrderBy(a => a, StringComparer.Ordinal).ToList()) { Leavers = removes, Uncounted = uncounted };
        }

        /// <summary>
        /// Whether a list of <paramref name="listed"/> validators that <paramref name="missing"/> seats are not on leaves no group
        /// under a third of all those seats enough to refuse on its own what needs 2/3 of the list. The largest such group,
        /// (listed + missing - 1) / 3, may have all its seats on it, and more than listed / 3 of them refuse. One seat missing
        /// never tips it.
        /// </summary>
        public static bool HoldsWithout(int listed, int missing) => listed >= LeastThatHolds(listed + missing);

        /// <summary>The fewest of <paramref name="seats"/> seats that have to be on a list for it to hold without the others (<see cref="HoldsWithout"/>).</summary>
        private static int LeastThatHolds(int seats) => (seats - 1) / 3 * 3;

        /// <summary>
        /// From <see cref="Globals.BaseListReferenceRuleHeight"/>, on a contract that takes seat signatures: what goes of a V6
        /// change, by which of its additions sign their seat, and which of those show that they are there now
        /// (BaseValidatorSyncService.SeatHereDigest). The others signed ahead of time (BaseValidatorSyncService.SeatAhead) and are away
        /// as far as anybody can tell. What needs 2/3 of the list must not hang on a group with under a third of the seats, so the
        /// seats that stay off the list count too.
        /// <list type="bullet">
        /// <item>The change adds and removes in one transaction, so the floor (<see cref="FloorV6"/>) counts the additions that go. A
        /// validator that has left is not held on the list beside new ones that make up for it.</item>
        /// <item>All that are there go, and of those away as many as it takes for the list to hold without the seats still off it
        /// (<see cref="HoldsWithout"/>): none where it holds anyway, for away as they are they cannot sign for the list yet. With many
        /// away at once the list can stand still until enough are back, as it would with every seat on it; without them a group could
        /// keep it still for good.</item>
        /// <item>If it does not hold with all of them, because seats that never signed are missing, as many go as leave the smallest
        /// remainder by three. A list of 9 is blocked by four, and so is one of 11, which needs two more signatures: the two in
        /// between make nothing safer, and may be the group's. So at most two of those that signed wait, whatever the seats that never sign do:
        /// until enough of them sign, or another seat comes or goes. Which ones is drawn, and nothing else counts: not who is there
        /// at that moment, or a silent group could wait for one at which others are not.</item>
        /// <item>Then one that is due to leave stays where the list needs no more signatures with it and is harder to block: a list of 9 for one
        /// of 8. That costs nothing, even if it signs nothing. Never one that goes anyway, ejected by evidence or in a pending removal, and
        /// which one is drawn by the newest change point at which one left (<see cref="LeaversSeedV6"/>): that block comes after it asked to leave.</item>
        /// <item>If a validator is due to leave and so neither it nor anybody else would go, all that signed go: they are what the
        /// floor waits for.</item>
        /// <item>If more is due than one change has room for (<see cref="MaxChangeV6"/>), nobody waits but those away that the list does not
        /// need: every change point draws anew who has room, and a group could wait for a draw that suits it.</item>
        /// <item>One on the list that has its seat but is not in the number of seats (<see cref="UncountedAt"/>) stays while nothing else is due: it
        /// is back in the number as soon as it has its turn to come back. But a new seat can have its place there meanwhile, and with both on the
        /// list a group with under a third of the seats has more of the list than that. So such ones make room for whatever else goes, down to the
        /// floor: all of them, or all but one where the list is no easier to block with that one.</item>
        /// <item>A change that takes validators off can leave a list that a group with under a third of all that have a seat could block once those are
        /// back. Where that is so, nothing goes while all that would, and all that are due to leave, are due for less than
        /// <see cref="WaitsForSeatsAway"/> change points: that gives them the time to be back. No longer, or a few seats that take turns to be away
        /// would hold everybody's changes for good. And one that left ends it also where another goes before it: else each that
        /// leaves would start it anew.</item>
        /// </list>
        /// The new ones that go first are drawn, by a seed that lasts from one change point to the next (<see cref="LastingSeedV6"/>). All of it follows
        /// from the chain, the contract, who signed and who showed that it is there. So the validators agree on it, and the one that sends the change chooses nothing. What goes of more
        /// signatures also goes of any part of them that has all it needs, so a new seat that signs for the sender and not for another makes no difference.
        /// Only while a change waits can fewer signatures make one go; the validators that know of more hand it back, and it waits.
        /// </summary>
        public sealed class BySignaturesV6
        {
            private readonly string _drawSeed;
            private readonly int _floor, _mayLeave;
            private readonly bool _noRoomForAll;
            private readonly HashSet<string> _have, _alsoLeaving, _notAhead;
            private readonly IReadOnlyList<string> _leavers;
            /// <summary>The seats that are not on the list, or that a pending removal takes off it, by Base address (empty while no key of one is known).</summary>
            private readonly List<string> _off;
            /// <summary>Those not in the number of seats: the ones on the list, in the order in which they make room, and how many are not on it.</summary>
            private readonly List<string> _uncounted;
            private readonly int _uncountedOff;
            /// <summary>Those due to come on or to leave since less than <see cref="WaitsForSeatsAway"/> change points.</summary>
            private readonly IReadOnlySet<string> _dueOfLate;

            /// <summary>How many change points (one a day on mainnet) a change waits for seats that are away and not in the number of seats, at the most.</summary>
            internal const int WaitsForSeatsAway = 7;

            private static string Norm(string? a) => (a ?? "").Trim().ToLowerInvariant();

            /// <summary>
            /// <paramref name="seats"/>: those the reference counts and those due to come on, by Base address. <paramref name="notAhead"/>: of
            /// those, the ones whose signatures from ahead of time no longer count. <paramref name="mayLeave"/>: how many of
            /// <paramref name="leavers"/> the change has room for when it has none for all that is due; null when it has.
            /// <paramref name="uncounted"/>: those that have their seat and are not in <paramref name="seats"/>. <paramref name="dueOfLate"/>: those due
            /// to come on or to leave since less than <see cref="WaitsForSeatsAway"/> change points. <paramref name="leaversSeed"/>: what
            /// <paramref name="leavers"/> are drawn by, <paramref name="drawSeed"/> when not given; those of <paramref name="pendingRemoval"/> go first.
            /// </summary>
            internal BySignaturesV6(int floor, string drawSeed, IEnumerable<string> contract, IReadOnlyList<string> leavers, IEnumerable<string>? pendingRemoval,
                IEnumerable<string> seats, IEnumerable<string>? notAhead = null, int? mayLeave = null, IReadOnlyCollection<string>? uncounted = null,
                IReadOnlySet<string>? dueOfLate = null, string? leaversSeed = null)
            {
                (_floor, _drawSeed) = (floor, drawSeed);
                (_noRoomForAll, _mayLeave) = (mayLeave != null, mayLeave ?? leavers.Count);
                _have = contract.Select(Norm).ToHashSet(StringComparer.Ordinal);
                _alsoLeaving = (pendingRemoval ?? Enumerable.Empty<string>()).Select(Norm).Where(_have.Contains).ToHashSet(StringComparer.Ordinal);
                _leavers = Drawn(leavers, leaversSeed ?? drawSeed).OrderBy(a => !_alsoLeaving.Contains(a)).ToList();
                _notAhead = (notAhead ?? Enumerable.Empty<string>()).Select(Norm).ToHashSet(StringComparer.Ordinal);
                var stay = _have.Except(_leavers).Except(_alsoLeaving).ToHashSet(StringComparer.Ordinal);
                _off = seats.Where(s => !stay.Contains(s)).ToList();
                _uncounted = Drawn((uncounted ?? Array.Empty<string>()).Where(stay.Contains)).ToList();
                _uncountedOff = (uncounted?.Count ?? 0) - _uncounted.Count;
                _dueOfLate = dueOfLate ?? new HashSet<string>();
            }

            private IEnumerable<string> Drawn(IEnumerable<string> of, string? seed = null) => of.OrderBy(a => RankOf(seed ?? _drawSeed, a), StringComparer.Ordinal).ThenBy(a => a, StringComparer.Ordinal);

            /// <summary>
            /// The rule for <paramref name="change"/> (<see cref="ChangeTo"/> of the same target, contract, seed, pending removal and
            /// contacts). It draws the new ones by <see cref="LastingSeedV6"/> and those that leave by <see cref="LeaversSeedV6"/>, each by
            /// <paramref name="drawSeed"/> while there is no such seed. One that evidence has ejected counts as leaving anyway: its removal is proposed by itself.
            /// Null below the height.
            /// </summary>
            public static BySignaturesV6? Of(ChangeV6 change, IEnumerable<string> target, IReadOnlyCollection<string> contract, string drawSeed,
                IEnumerable<string>? pendingRemoval, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)> contacts)
            {
                if (FloorV6(change.ChangePoint) is not { } floor) return null;
                var ejected = EjectionsAt(Globals.LastBlock?.Height ?? -1).Keys;
                var noRoomForAll = target.Select(Norm).Except(contract.Select(Norm)).Except(change.Uncounted).Except(ejected).Count() + change.Leavers.Count > MaxChangeV6;
                var seats = SeatsAt(change.ChangePoint, contacts);
                // What one signed ahead of time no longer counts once it has asked to leave.
                var notAhead = VerifiedXCore.Services.ValidatorSeats.AllRows().Where(r => r.LeaveRequestedAtHeight > 0).Select(r => BaseOf(r.Address, contacts));
                // Due since the change point at which it came into the set, or left by request. Nothing waits for one that lost its seat otherwise.
                var dueOfLate = VerifiedXCore.Services.ValidatorSeats.AllRows().Where(r => change.ChangePoint
                        - (VerifiedXCore.Services.ValidatorSeats.InReference(r) ? r.EnteredAtHeight : r.ExitPointHeight) < WaitsForSeatsAway * Globals.SeatChangePointBlocks)
                    .Select(r => BaseOf(r.Address, contacts)).ToHashSet(StringComparer.Ordinal);
                // Whoever is due to come on is missing while it does not sign, whether its row counts now or not: else its signature, given to one
                // validator alone, changed what goes for that one.
                return new BySignaturesV6(floor, LastingSeedV6(contract, contacts) ?? drawSeed, contract, change.Leavers, (pendingRemoval ?? Enumerable.Empty<string>()).Concat(ejected),
                    seats.Concat(change.Add.Except(seats)), notAhead, noRoomForAll ? change.Remove.Count : null, change.Uncounted, dueOfLate, LeaversSeedV6() ?? drawSeed);
            }

            /// <summary>
            /// What goes when <paramref name="here"/> of the change's additions sign and show that they are there, and
            /// <paramref name="ahead"/> have signed without showing it: the additions and the removals, each ascending.
            /// </summary>
            public (string[] Add, string[] Remove) Goes(IReadOnlyCollection<string> here, IEnumerable<string>? ahead = null)
            {
                static int Most(int seats) => (seats - 1) / 3;                       // the most seats a group with under a third of them has
                var signed = Drawn(here).Concat(Drawn((ahead ?? Enumerable.Empty<string>()).Except(here).Where(a => !_notAhead.Contains(a)))).ToList();
                var counted = _have.Count - _alsoLeaving.Union(_leavers).Count() - _uncounted.Count + _off.Count;
                var stays = Math.Min(1, _uncounted.Count);
                var (go, leave, left, holds) = With(stays, here.Count, signed.Count);
                if (stays > 0 && Most(counted) + stays > left / 3) (go, leave, left, holds) = With(stays = 0, here.Count, signed.Count);
                // Some may have to wait then. Were those that are there first, a silent group could wait for a moment at which others do not answer.
                if (!holds) signed = Drawn(signed).ToList();
                var mayMakeRoom = _uncounted.Count - stays;
                var makeRoom = go + leave == 0 ? 0 : Math.Clamp(Math.Min(left + mayMakeRoom - _floor, MaxChangeV6 - go - leave), 0, mayMakeRoom);
                var (add, remove) = (signed.Take(go).ToList(), _leavers.Take(leave).ToList());
                var uncounted = _uncounted.Count + _uncountedOff;
                if (uncounted > 0 && leave + makeRoom > 0 && Most(counted + uncounted) > (left + mayMakeRoom - makeRoom) / 3 && add.Concat(_leavers).All(_dueOfLate.Contains))
                    return (Array.Empty<string>(), Array.Empty<string>());
                return (add.OrderBy(a => a, StringComparer.Ordinal).ToArray(), remove.Concat(_uncounted.Take(makeRoom)).OrderBy(a => a, StringComparer.Ordinal).ToArray());
            }

            /// <summary>
            /// How many of those that signed go, how many leave, how many are on the list then, and whether it holds with all that signed, when
            /// <paramref name="uncounted"/> of those not in the number of seats stay on it and the others make room. Of the <paramref name="signed"/>,
            /// <paramref name="here"/> are there.
            /// </summary>
            private (int Go, int Leave, int Left, bool Holds) With(int uncounted, int here, int signed)
            {
                var makeRoom = _uncounted.Count - uncounted;
                var floor = _floor - makeRoom;                                       // they stay as far as the floor needs them
                int Stay(int removed) => _have.Count - makeRoom - _alsoLeaving.Union(_leavers.Take(removed)).Count();
                var (go, leave) = (signed, _mayLeave);
                while (leave > 0 && Stay(leave) + go < floor) leave--;
                var stay = Stay(leave);
                var least = leave > 0 ? Math.Max(0, floor - stay) : 0;
                var holdsWith = LeastThatHolds(stay + _off.Count) - stay;
                if (signed >= holdsWith) go = Math.Max(here, Math.Max(holdsWith, least));
                else if (!_noRoomForAll)
                {
                    go = Enumerable.Range(least, signed - least + 1).OrderBy(n => (stay + n) % 3).ThenByDescending(n => n).First();
                    if (_leavers.Count > 0 && leave + go == 0) go = signed;
                    if (leave > 0 && (stay + go) % 3 == 2 && !_alsoLeaving.Contains(_leavers[leave - 1])) leave--;
                }
                // Nobody makes room alone. So where nothing would go, one that left does: the list is not as short as counted here.
                if (go + leave == 0 && makeRoom > 0 && _mayLeave > 0 && Stay(1) >= floor) leave = 1;
                return (go, leave, Stay(leave) + go, signed >= holdsWith);
            }
        }

        /// <summary>
        /// Whether <paramref name="changePoint"/> lies before the first one after <see cref="Globals.BaseBridgeV6Height"/>. Until that one the list
        /// is not changed: new validators can sign ahead of time only from the height on, and in the middle of a day the change point is one of
        /// before it, which has no reference yet (<see cref="FloorV6"/>). The first change brings a short list to the seats, so
        /// with two of them silent it could give a group with just under a third the block at once.
        /// </summary>
        public static bool BeforeTheFirstChangeV6(long changePoint) => changePoint <= Globals.BaseBridgeV6Height;

        /// <summary>A seat's Base address by the key <paramref name="contacts"/> give, lower-cased; "" while none is known.</summary>
        private static string BaseOf(string address, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)> contacts) =>
            contacts.TryGetValue(address, out var c) ? BaseAddressOf(c.PublicKey).ToLowerInvariant() : "";

        /// <summary>The seats the reference counts at the change point <paramref name="changePoint"/>, by Base address ("" for one whose key is not known).</summary>
        private static List<string> SeatsAt(long changePoint, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)> contacts) =>
            VerifiedXCore.Services.ValidatorSeats.AllRows().Where(r => VerifiedXCore.Services.ValidatorSeats.CountsInReference(r, changePoint)).Select(r => BaseOf(r.Address, contacts)).ToList();

        /// <summary>
        /// Those that have their seat and are not in the number of seats at the change point <paramref name="changePoint"/>, by Base address ("" for one
        /// whose key is not known): past their exit clock, and away or waiting for their turn to come back
        /// (<see cref="VerifiedXCore.Services.ValidatorSeats.CountsInReference"/>). None before <see cref="Globals.ExitClockTimeAwayHeight"/>.
        /// </summary>
        private static List<string> UncountedAt(long changePoint, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)>? contacts)
        {
            var rows = VerifiedXCore.Services.ValidatorSeats.AllRows()
                .Where(r => VerifiedXCore.Services.ValidatorSeats.InReference(r) && !VerifiedXCore.Services.ValidatorSeats.CountsInReference(r, changePoint)).ToList();
            if (rows.Count == 0) return new List<string>();
            contacts ??= SeatContactsV6(Globals.LastBlock?.Height ?? -1);
            return rows.Select(r => BaseOf(r.Address, contacts)).ToList();
        }

        /// <summary>
        /// From <see cref="Globals.BaseListReferenceRuleHeight"/>: whether a removal by hand of <paramref name="removes"/> lets fewer refuse
        /// what needs 2/3 of the list, on one that then does not hold without the other seats that are not on it (<see cref="HoldsWithout"/>).
        /// By itself, or once the standing validator change that removes <paramref name="changeRemoves"/> and seats
        /// <paramref name="changeAdds"/> has run. The loops' own change takes such a validator off with the new ones that make up for it.
        /// Those it names do not count as missing: they are gone for good, by whoever signs for it. One that lost its seat by silence signs
        /// nothing on the list either, so without it no fewer of the others can refuse than with it. Those of them in <paramref name="back"/> are not
        /// gone for good: they have a seat again and are missing like any other.
        /// </summary>
        public static bool WeakensTheList(long tip, IReadOnlyCollection<string> contract, IReadOnlyCollection<string> removes, IEnumerable<string>? changeRemoves, IEnumerable<string>? changeAdds,
            IReadOnlyCollection<string>? back = null)
        {
            var changePoint = VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip);
            if (FloorV6(changePoint) == null) return false;
            static HashSet<string> Set(IEnumerable<string>? of) => (of ?? Enumerable.Empty<string>()).Select(a => (a ?? "").Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            var (now, off) = (Set(contract), Set(removes));
            var contacts = SeatContactsV6(tip);
            var seats = SeatsAt(changePoint, contacts);
            var silent = new Lazy<HashSet<string>>(() => LostBySilenceV6(contacts));
            return new[] { now, now.Except(Set(changeRemoves)).Union(Set(changeAdds)).ToHashSet(StringComparer.Ordinal) }.Any(list =>
            {
                var left = list.Except(off).ToHashSet(StringComparer.Ordinal);
                return left.Count / 3 < list.Count / 3 && !HoldsWithout(left.Count, seats.Count(s => !left.Contains(s) && !off.Contains(s)) + off.Count(s => back?.Contains(s) == true && !left.Contains(s)))
                    && left.Count / 3 < list.Count / 3 - list.Count(a => off.Contains(a) && silent.Value.Contains(a));
            });
        }

        /// <summary>
        /// The Base addresses of those that lost their seat by silence (<see cref="VerifiedXCore.Services.ValidatorSeats.LostBySilence"/>), by the
        /// key <paramref name="contacts"/> give or, once those no longer reach back to it, the one of their last sign of life.
        /// </summary>
        private static HashSet<string> LostBySilenceV6(IReadOnlyDictionary<string, (string PublicKey, string IPAddress)> contacts)
        {
            var rows = VerifiedXCore.Services.ValidatorSeats.AllRows().Where(VerifiedXCore.Services.ValidatorSeats.LostBySilence).ToList();
            var keys = OwnKeysOf(rows.Where(r => !contacts.ContainsKey(r.Address)).ToList());
            return rows.Select(r => keys.TryGetValue(r.Address, out var key) ? BaseAddressOf(key).ToLowerInvariant() : BaseOf(r.Address, contacts))
                .Where(IsAddress).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>
        /// The validators a majority of the list takes off by itself at <paramref name="tip"/> (the contract's proposeRemoval), ascending: those that
        /// <paramref name="change"/> would take off with no new validator beside them, by its <paramref name="rule"/>. The change needs two
        /// thirds of the list. With more than a third of it gone for good, or fewer and a few that refuse, it never gets them, and nor does any
        /// mint or refund, until those gone are off. The change goes first: it has the first third of the change point's blocks. Where the
        /// list would be easier to block without all of them (<see cref="WeakensTheList"/>), only those that lost their seat by silence.
        /// The node proposes this list and signs no other.
        /// </summary>
        public static string[] GoneRemovalOf(long tip, ChangeV6 change, BySignaturesV6 rule, IReadOnlyCollection<string> contract)
        {
            if (tip < change.ChangePoint + Globals.SeatChangePointBlocks / 3) return Array.Empty<string>();
            var names = rule.Goes(Array.Empty<string>()).Remove.Intersect(change.Leavers, StringComparer.Ordinal).ToArray();
            return names.Length > 0 && WeakensTheList(tip, contract, names, null, null) ? names.Where(LostBySilenceV6(SeatContactsV6(tip)).Contains).ToArray() : names;
        }

        /// <summary>
        /// The Base addresses of those that have their seat now, in P or not (<see cref="VerifiedXCore.Services.ValidatorSeats.InReference"/>).
        /// All from the seat rows as they stand, not from a change point's P beside them: a change point applied while a change is
        /// being judged moves a seat from one to the other, and it must be found in either.
        /// </summary>
        private static HashSet<string> CountedV6(IReadOnlyDictionary<string, (string PublicKey, string IPAddress)> contacts) =>
            VerifiedXCore.Services.ValidatorSeats.AllRows().Where(r => VerifiedXCore.Services.ValidatorSeats.InReference(r) && contacts.ContainsKey(r.Address))
                .Select(r => BaseAddressOf(contacts[r.Address].PublicKey).ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// From <see cref="Globals.BaseListReferenceRuleHeight"/>: the fewest validators a V6 change or removal may leave on the
        /// contract at the change point <paramref name="changePoint"/>, two thirds of the seats' reference (rounded up) and
        /// never below the contract's minimum. The reference falls only at the seats' pace (and by ejections), so the list
        /// cannot shrink faster: a coalition under a third of the reference never holds two thirds of it. Null below the rule.
        /// </summary>
        public static int? FloorV6(long changePoint)
        {
            if (changePoint < Globals.BaseListReferenceRuleHeight) return null;
            var set = VerifiedXCore.Services.ValidatorSeats.SetInForceAt(changePoint + 1);
            if (set == null) return null;
            return Math.Max(MinValidators, (int)((2L * set.Reference + 2) / 3));
        }

        /// <summary>
        /// The fewest validators a removal of <paramref name="removes"/> can leave on <paramref name="contract"/>: by itself, or with
        /// the standing validator change that removes <paramref name="changeRemoves"/> and seats <paramref name="changeAdds"/> run as
        /// well, in either order (that change does both at once).
        /// </summary>
        public static int LeastLeftBy(IReadOnlyCollection<string> contract, IReadOnlyCollection<string> removes, IEnumerable<string>? changeRemoves, int changeAdds) =>
            Math.Min(LeftAfter(contract, removes, 0, null), LeftAfter(contract, removes, changeAdds, changeRemoves));

        /// <summary>
        /// The validators left on <paramref name="contract"/> once a change that removes <paramref name="remove"/> and seats
        /// <paramref name="adds"/> has run beside a pending removal of <paramref name="pendingRemoval"/>, in either order.
        /// </summary>
        public static int LeftAfter(IEnumerable<string> contract, IEnumerable<string> remove, int adds, IEnumerable<string>? pendingRemoval)
        {
            var have = new HashSet<string>(contract.Select(a => (a ?? "").Trim().ToLowerInvariant()), StringComparer.Ordinal);
            var leaving = new HashSet<string>(remove.Concat(pendingRemoval ?? Enumerable.Empty<string>()).Select(a => (a ?? "").Trim().ToLowerInvariant()).Where(have.Contains), StringComparer.Ordinal);
            return have.Count - leaving.Count + adds;
        }

        /// <summary>
        /// What a V6 change's additions are drawn by: the chain's seed at the change point (its VRF mix, which no producer
        /// chooses) and the contract's admin nonce, so every proposal draws again. Null while the change point has no seed.
        /// </summary>
        public static string? DrawSeedV6(long changePoint, System.Numerics.BigInteger adminNonce) =>
            VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(changePoint) is { Length: > 0 } seed ? $"{seed}|{adminNonce}" : null;

        /// <summary>
        /// What <see cref="BySignaturesV6"/> draws by: the chain's seed at the change point at which the newest of the seats that are not on the
        /// list first became one (<see cref="VerifiedXCore.Services.ValidatorSeats.NewestFirstEntry"/>). Null when every seat is on it.
        /// <para>
        /// A new seat can keep silent, and then nobody may go: so a draw made anew at every change point could be waited for until it suits. Time, a
        /// suspension, a return or the contract's nonce bring no other one. Another new seat does, which takes a bond of its own and its weeks of
        /// age. And once the newest of them goes on the list or gives up its seat, the draw is the one from before it again.
        /// All of them were bonded long before the seed was known, so no address was chosen for it. And it is one seed for
        /// all, not one for each: a party would know from the start how each of its seats is placed, and keep the best ones off the list.
        /// </para>
        /// </summary>
        private static string? LastingSeedV6(IEnumerable<string> contract, IReadOnlyDictionary<string, (string PublicKey, string IPAddress)> contacts)
        {
            var have = contract.Select(a => (a ?? "").Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            var off = VerifiedXCore.Services.ValidatorSeats.AllRows().Where(r => VerifiedXCore.Services.ValidatorSeats.InReference(r) && !have.Contains(BaseOf(r.Address, contacts))).ToList();
            if (off.Count == 0) return null;
            return SeedOfV6(VerifiedXCore.Services.ValidatorSeats.NewestFirstEntry(off));
        }

        /// <summary>
        /// What <see cref="BySignaturesV6"/> draws those that leave by: the chain's seed at the newest change point at which any validator left by request
        /// (<see cref="VerifiedXCore.Services.ValidatorSeatRow.ExitPointHeight"/>); null while none ever has. One that asks to leave does not know it yet.
        /// As <see cref="LastingSeedV6"/> it lasts: with a draw made anew at every change point, a group that can keep everybody waiting could wait for the
        /// one after which its own stays. Of any validator, not of those on the list: which of them those are goes by their keys, and one that has left is
        /// not known by its key for good (<see cref="SeatContactsV6"/>), so by stopping its node it could bring back an older draw.
        /// </summary>
        private static string? LeaversSeedV6()
        {
            var left = VerifiedXCore.Services.ValidatorSeats.AllRows().Select(r => r.ExitPointHeight).DefaultIfEmpty(0).Max();
            return left == 0 ? null : SeedOfV6(left);
        }

        private static string SeedOfV6(long changePoint) => VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(changePoint)
            ?? throw new NodeStateFaultException($"this node does not have the block of the change point {changePoint}, by which the Base list change is drawn");

        // ── The casters ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>vBTCb.sol MIN_CASTERS and MAX_CASTERS.</summary>
        public const int MinCasters = 3, MaxCasters = 10;

        /// <summary>The epoch's change to the contract's casters, sent as one updateCasters.</summary>
        public sealed record CasterPlan(long EpochHeight, IReadOnlyList<string> Add, IReadOnlyList<string> Remove)
        {
            public bool Empty => Add.Count == 0 && Remove.Count == 0;
        }

        /// <summary>
        /// The rule for boundaries before <see cref="Globals.BaseCasterCatchUpHeight"/> (from it, <see cref="ComputeCastersContinuous"/>).
        /// The contract's casters follow the VFX caster committee, slowly: a caster joins once it was in the committee at
        /// this boundary and the two before (two days), and leaves once it was out at all three, one of each per epoch.
        /// Taking a committee seat for hours (by knocking a caster offline, say) moves nothing on Base, and the team has
        /// the two days to see it. A contract with no casters yet (upgraded from V3) gets every member that was in at all
        /// three boundaries, once there are at least three. Addresses are compared and returned lower-cased; null
        /// committees (no record) change nothing.
        /// </summary>
        public static CasterPlan ComputeCasters(long epochHeight, string epochBlockHash, IEnumerable<string>? now, IEnumerable<string>? dayBefore,
            IEnumerable<string>? twoDaysBefore, IEnumerable<string> contractCasters)
        {
            static string Norm(string a) => a.Trim().ToLowerInvariant();
            var none = new CasterPlan(epochHeight, Array.Empty<string>(), Array.Empty<string>());
            if (now == null || dayBefore == null || twoDaysBefore == null) return none;
            var samples = new[] { now, dayBefore, twoDaysBefore }.Select(s => s.Where(IsAddress).Select(Norm).ToHashSet()).ToArray();
            var contract = contractCasters.Where(IsAddress).Select(Norm).Distinct().ToList();
            string Rank(string a) => RankOf(epochBlockHash, a);

            var stayedIn = samples[0].Where(c => samples[1].Contains(c) && samples[2].Contains(c)).OrderBy(Rank, StringComparer.Ordinal).ToList();
            if (contract.Count == 0)
                return stayedIn.Count >= MinCasters ? new CasterPlan(epochHeight, stayedIn.Take(MaxCasters).ToList(), Array.Empty<string>()) : none;

            var add = stayedIn.Where(c => !contract.Contains(c)).Take(1).ToList();
            var remove = contract.Where(c => samples.All(s => !s.Contains(c))).OrderBy(Rank, StringComparer.Ordinal).Take(1).ToList();
            if (contract.Count - remove.Count + add.Count > MaxCasters) add.Clear();
            if (contract.Count - remove.Count + add.Count < MinCasters) remove.Clear();
            return new CasterPlan(epochHeight, add, remove);
        }

        /// <summary>The Base addresses of the caster committee in force at <paramref name="height"/>, or null without a record.</summary>
        public static List<string>? CommitteeAt(long height)
        {
            if (height < 0) return null;
            var record = VerifiedXCore.Services.CasterMembershipStore.GetForHeight(height);
            return record?.Casters.Select(c => BaseAddressOf(c.PublicKey)).Where(a => a.Length > 0).ToList();
        }

        /// <summary>
        /// The casters' change at <paramref name="epochHeight"/> from this node's caster records: before
        /// <see cref="Globals.BaseCasterCatchUpHeight"/> by <see cref="ComputeCasters"/>, from it by
        /// <see cref="ComputeCastersContinuous"/>. The boundary decides which, so every signer judging one epoch uses one rule.
        /// </summary>
        public static CasterPlan? CastersForEpoch(long epochHeight, IEnumerable<string> contractCasters)
        {
            var seed = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(epochHeight);
            if (seed == null) return null;
            if (epochHeight >= Globals.BaseCasterCatchUpHeight)
                return ComputeCastersContinuous(epochHeight, seed, CasterWindow(epochHeight), contractCasters);
            return ComputeCasters(epochHeight, seed, CommitteeAt(epochHeight), CommitteeAt(epochHeight - EpochBlocks),
                CommitteeAt(epochHeight - 2 * EpochBlocks), contractCasters);
        }

        /// <summary>
        /// Blocks a caster must stay in the committee without a break before it joins the contract, and stay out of it
        /// before it leaves (<see cref="ComputeCastersContinuous"/>): one epoch.
        /// </summary>
        public const int CasterStableBlocks = (int)EpochBlocks;

        /// <summary>The most caster records one window is read from; a day with more is churn, and changes nothing on Base.</summary>
        public const int MaxWindowRecords = 256;

        /// <summary>
        /// From <see cref="Globals.BaseCasterCatchUpHeight"/>: the contract's casters follow the committee within about a day,
        /// in one updateCasters an epoch.
        /// <list type="bullet">
        /// <item>A caster joins once it was in every committee of <paramref name="window"/> (the records governing the
        /// <see cref="CasterStableBlocks"/> up to the boundary), and leaves once it was in none of them. A caster that drops
        /// out for minutes neither joins nor leaves.</item>
        /// <item>All of it goes in one change, within three bounds: the removals alone never leave fewer than 3; the list
        /// stays at most 10; the casters kept outnumber those added, so one epoch never hands the contract's caster
        /// majority to casters that just joined. Additions take the room first, then removals; each in the order of
        /// keccak256(seed, address).</item>
        /// <item>Additions are always in the committee and removals never, so the share of the list that sits in the
        /// committee never falls. Any in-order part of the additions is still a valid change.</item>
        /// <item>A contract with fewer than 3 casters (upgraded from V3) gets additions only, at least enough to reach 3.</item>
        /// </list>
        /// Null <paramref name="window"/> (records missing for the window) changes nothing.
        /// </summary>
        public static CasterPlan ComputeCastersContinuous(long epochHeight, string seed, IEnumerable<IEnumerable<string>>? window, IEnumerable<string> contractCasters)
        {
            static string Norm(string a) => a.Trim().ToLowerInvariant();
            var none = new CasterPlan(epochHeight, Array.Empty<string>(), Array.Empty<string>());
            var samples = window?.Select(s => s.Where(IsAddress).Select(Norm).ToHashSet()).ToList();
            if (samples == null || samples.Count == 0) return none;
            var contract = contractCasters.Where(IsAddress).Select(Norm).Distinct().ToList();
            var onContract = contract.ToHashSet();
            string Rank(string a) => RankOf(seed, a);

            var inAny = samples.SelectMany(s => s).ToHashSet();
            var newcomers = samples[0].Where(c => !onContract.Contains(c) && samples.All(s => s.Contains(c)))
                .OrderBy(Rank, StringComparer.Ordinal).ToList();
            if (contract.Count < MinCasters)
            {
                var take = Math.Min(newcomers.Count, MaxCasters - contract.Count);
                return contract.Count + take >= MinCasters ? new CasterPlan(epochHeight, newcomers.Take(take).ToList(), Array.Empty<string>()) : none;
            }

            var departed = contract.Where(c => !inAny.Contains(c)).OrderBy(Rank, StringComparer.Ordinal).ToList();
            for (var a = Math.Min(newcomers.Count, MaxCasters); a >= 0; a--)
            {
                var most = Math.Min(departed.Count, contract.Count - Math.Max(MinCasters, a + 1));
                var least = Math.Max(0, contract.Count + a - MaxCasters);
                if (most >= least) return new CasterPlan(epochHeight, newcomers.Take(a).ToList(), departed.Take(most).ToList());
            }
            return none;
        }

        /// <summary>
        /// The Base addresses of every committee that governed a height in [<paramref name="epochHeight"/> -
        /// <see cref="CasterStableBlocks"/>, <paramref name="epochHeight"/>], in record order, each decided by
        /// CasterMembershipStore.GetForHeight, the rule a block's certificate is judged by. A record that never governed a
        /// height of the window is not among them: an election takes effect over a change still waiting to start, and that
        /// change never governs a block. Null when a record between the ones governing the window's first block and the
        /// boundary is missing from this node (the record era starts inside the window, or the store was reset), or there are
        /// more than <see cref="MaxWindowRecords"/> of them.
        /// </summary>
        public static List<List<string>>? CasterWindow(long epochHeight)
        {
            var from = epochHeight - CasterStableBlocks;
            if (from < 0) return null;
            var first = VerifiedXCore.Services.CasterMembershipStore.GetForHeight(from);
            var last = VerifiedXCore.Services.CasterMembershipStore.GetForHeight(epochHeight);
            if (first == null || last == null || last.RecordSeq < first.RecordSeq || last.RecordSeq - first.RecordSeq >= MaxWindowRecords) return null;

            // Every record a height of the window can resolve to lies between those two seqs, and the record in force
            // changes only at one of their effective heights: resolving the first block and each of those heights finds
            // every committee in force, and only those.
            var effective = new List<long> { from };
            for (var seq = first.RecordSeq + 1; seq <= last.RecordSeq; seq++)
            {
                var record = seq == last.RecordSeq ? last : VerifiedXCore.Services.CasterMembershipStore.GetBySeq(seq);
                if (record == null) return null;
                if (record.EffectiveFromHeight > from && record.EffectiveFromHeight <= epochHeight) effective.Add(record.EffectiveFromHeight);
            }
            // From the membership chain's start a record is in force from the block after the one that carried it, which may
            // be well past its effective height: those heights are read too.
            effective.AddRange(VerifiedXCore.Services.MembershipChain.ChangeHeights(from, epochHeight));
            var governing = new SortedDictionary<long, VerifiedXCore.Models.CasterMembershipRecord>();
            foreach (var height in effective.Distinct())
            {
                var record = VerifiedXCore.Services.CasterMembershipStore.GetForHeight(height);
                if (record == null) return null;
                governing[record.RecordSeq] = record;
            }
            return governing.Values.Select(r => r.Casters.Select(c => BaseAddressOf(c.PublicKey)).Where(a => a.Length > 0).ToList()).ToList();
        }

        // ── A proposed removal ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Blocks back from the tip in which a validator on the contract must have a REGISTER or HEARTBEAT to count as live
        /// when its removal is proposed (<see cref="LiveForRemovalAt"/>). One number for both sides of a proposal: the
        /// operator's signature on it and the members' veto of it.
        /// </summary>
        public const int RemovalLiveBlocks = KeepSeenBlocks;

        /// <summary>The members that are live for a proposed removal, by Base address, lower-cased.</summary>
        public sealed record RemovalLiveness(IReadOnlySet<string> Validators, IReadOnlySet<string> Casters)
        {
            /// <summary>The first of these validators that is live, or null.</summary>
            public string? LiveValidator(IEnumerable<string> named) => named.FirstOrDefault(v => Validators.Contains((v ?? "").Trim().ToLowerInvariant()));
            /// <summary>The first of these casters that is live, or null.</summary>
            public string? LiveCaster(IEnumerable<string> named) => named.FirstOrDefault(c => Casters.Contains((c ?? "").Trim().ToLowerInvariant()));
        }

        /// <summary>
        /// One scan's result with the block it was made at. Kept as one reference that is read once and replaced whole
        /// (the veto loop and signing requests ask together, across a tip change): a block's height and hash are never
        /// read beside another block's list.
        /// </summary>
        private sealed record SeenAtBlock(long Height, string Hash, List<Models.VBTCValidator> Seen);

        private static volatile SeenAtBlock? _seenForRemoval;

        /// <summary>
        /// Who is live when a removal of members is proposed, as of <paramref name="tip"/>: the validators that hold the
        /// balance, are not S3C, were seen in the <see cref="RemovalLiveBlocks"/> up to the tip and have not exited since,
        /// and the casters in this node's current caster record. The one rule for a proposed removal: the operator's
        /// signature on a proposal (BaseAdminSigningService) and the members' veto of a pending one
        /// (BaseValidatorSyncService) both ask it at their tip, so a node does not cancel a proposal it would sign.
        /// </summary>
        public static RemovalLiveness LiveForRemovalAt(long tip)
        {
            // The committee in force for the next block, not the newest record this node holds: one no block has carried
            // yet may never govern (MembershipChain), and a caster it would demote is still live.
            var casters = (VerifiedXCore.Services.CasterMembershipStore.GetForHeight(tip + 1)?.Casters ?? new List<VerifiedXCore.Models.CasterInfo>())
                .Select(c => BaseAddressOf(c.PublicKey).ToLowerInvariant()).Where(a => a.Length > 0).ToHashSet();
            if (tip < 0) return new RemovalLiveness(new HashSet<string>(), casters);
            // One scan per tip block (a tip with no committed block to key on is scanned each time); the balance is read
            // each time, as committed state holds it now.
            var hash = BlockchainData.StoredBlockHashAt(tip) ?? "";
            List<Models.VBTCValidator> seen;
            if (hash.Length > 0 && _seenForRemoval is { } known && known.Height == tip && known.Hash == hash) seen = known.Seen;
            else
            {
                seen = VBTCValidatorRegistry.GetValidatorsSeenWithin(tip, RemovalLiveBlocks).Where(v => !v.IsS3C).ToList();
                if (hash.Length > 0) _seenForRemoval = new SeenAtBlock(tip, hash, seen);
            }
            var validators = VBTCValidatorRegistry.FundedOnly(seen).Select(v => BaseAddressOf(v.FrostPublicKey).ToLowerInvariant())
                .Where(a => a.Length > 0).ToHashSet();
            return new RemovalLiveness(validators, casters);
        }

        /// <summary>
        /// From the V6 height, the Base addresses (lower-cased) the list keeps as of <paramref name="tip"/>: the seats and the
        /// seats in their hold (<see cref="TargetV6"/> at the change point at or below the tip), less the seats ejected by
        /// evidence on this node's chain (<see cref="EjectionsAt"/>). The one V6 rule for a proposed removal: the operator's
        /// signature on a proposal (BaseAdminSigningService) and the members' veto of a pending one (BaseValidatorSyncService)
        /// both ask it at their tip, so a node does not cancel a proposal it would sign. A suspended seat that has shown life is
        /// kept from then on, not only from the change point that takes it back, and while it waits its turn after that: a pending
        /// removal can run before it is back. Empty
        /// before the seats are kept.
        /// </summary>
        public static HashSet<string> KeptForRemovalV6At(long tip)
        {
            var contacts = SeatContactsV6(tip);
            var kept = new HashSet<string>(TargetV6(VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip), tip + 1, contacts) ?? new List<string>(), StringComparer.Ordinal);
            kept.UnionWith(VerifiedXCore.Services.ValidatorSeats.AllRows().Where(r => VerifiedXCore.Services.ValidatorSeats.ComesBack(r) && contacts.ContainsKey(r.Address))
                .Select(r => BaseAddressOf(contacts[r.Address].PublicKey).ToLowerInvariant()).Where(IsAddress));
            kept.ExceptWith(EjectionsAt(tip).Keys);
            return kept;
        }

        // ── An ejected seat's removal (V6, from Globals.SlashBurnHeight) ─────────────────────────────────────

        /// <summary>
        /// Blocks on top of the block that ejected a seat before this node signs or proposes its removal from the V6 list,
        /// beside a block above the ejection that carries a valid V2 certificate (<see cref="EjectedForRemovalAt"/>).
        /// </summary>
        public const int EjectionRemovalDepth = 30;

        /// <summary>Blocks above an ejection searched for one with a valid V2 certificate: the next block normally has one.</summary>
        internal const int CertifiedSearchBlocks = 2 * EjectionRemovalDepth;

        /// <summary>Whether a block on this node's chain carries a valid V2 certificate. Test seam.</summary>
        internal static volatile Func<VerifiedXCore.Models.Block, bool> HasValidV2Certificate = block =>
            VerifiedXCore.Services.ConsensusMessageFormatter.NamesTheChainAt(block.Height) && VerifiedXCore.Services.ConsensusCertificateVerifier.HasValidCertificate(block);

        /// <summary>The certified block found above each ejection (by the ejecting height), checked again by its hash on every read.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (long Height, string Hash)> _certifiedAbove = new();

        internal static void ForgetCertifiedAbove() => _certifiedAbove.Clear();

        /// <summary>
        /// The Base addresses ejected on this node's chain as of <paramref name="tip"/>, each with the block that ejected it:
        /// an address whose bond was slashed (ValidatorBondRow.SlashedAtHeight, read from Globals.SlashBurnHeight) at or below
        /// the tip and still reads slashed there (ValidatorBond.SlashedBefore: a corrected slash no longer from its lift), by
        /// the Base address of the key its latest registration or heartbeat gives (<see cref="SeatContactsV6"/>) when that key
        /// is its own. A slashed address with no registration or heartbeat in that window is read back from the block that
        /// slashed it (<see cref="SlashedBaseAddressOf"/>), so an ejection does not end when its last contact ages out (a
        /// corrected one still ends at its lift). A Base address that another, unslashed VFX address also gives is not
        /// ejected. Chain data only; any depth.
        /// </summary>
        public static IReadOnlyDictionary<string, long> EjectionsAt(long tip)
        {
            // Memoized by the tip's hash: the validator API, the veto pass and the sync read it every request and every minute,
            // and once a bond is slashed each read walks every bond and the contact window. A new tip or a rollback changes the
            // key; so does the burn height.
            var key = BlockchainData.StoredBlockHashAt(tip) is { Length: > 0 } hash
                ? $"{tip}|{hash}|{Globals.LastBlock?.Height}|{Globals.LastBlock?.Hash}|{Globals.SlashBurnHeight}" : null;
            if (key != null && _ejections is { } known && known.Key == key) return known.Ejected;
            System.Threading.Interlocked.Increment(ref _ejectionScans[0]);
            var ejected = ScanEjections(tip);
            if (key != null) _ejections = new EjectionsMemo(key, ejected);
            return ejected;
        }

        private sealed record EjectionsMemo(string Key, IReadOnlyDictionary<string, long> Ejected);

        private static volatile EjectionsMemo? _ejections;
        private static readonly long[] _ejectionScans = new long[1];

        /// <summary>How many times <see cref="EjectionsAt"/> read the bonds and contacts rather than its memo. Tests.</summary>
        internal static long EjectionScans => System.Threading.Interlocked.Read(ref _ejectionScans[0]);

        internal static void ForgetEjections()
        {
            _ejections = null;
            _slashedBase.Clear();
        }

        private static IReadOnlyDictionary<string, long> ScanEjections(long tip)
        {
            // Read as of the tip through SlashedBefore, as every other read of a slash: a corrected slash ejects only up to its lift.
            var slashed = VerifiedXCore.Services.ValidatorBond.AllRows()
                .Where(r => r.SlashedAtHeight is long s && s <= tip && VerifiedXCore.Services.ValidatorBond.BurnActive(s)
                    && VerifiedXCore.Services.ValidatorBond.SlashedBefore(r, tip + 1))
                .ToDictionary(r => r.Address, r => r.SlashedAtHeight!.Value, StringComparer.Ordinal);
            var ejected = new Dictionary<string, long>(StringComparer.Ordinal);
            if (slashed.Count == 0) return ejected;
            var notEjected = new HashSet<string>(StringComparer.Ordinal);
            var contacts = SeatContactsV6(tip);
            foreach (var (address, contact) in contacts)
            {
                var b = BaseAddressOf(contact.PublicKey).ToLowerInvariant();
                if (!IsAddress(b)) continue;
                if (!slashed.TryGetValue(address, out var at)) { notEjected.Add(b); continue; }
                // A slashed address ejects the Base address of its own key only: a registration or heartbeat that gives
                // another's key does not eject that one's seat (VerifiedXCore.Bitcoin.FROST.FrostShareCrypto.IsOwnKey).
                if (!VerifiedXCore.Bitcoin.FROST.FrostShareCrypto.IsOwnKey(contact.PublicKey, address)) continue;
                ejected[b] = Math.Max(at, ejected.TryGetValue(b, out var known) ? known : 0);
            }
            // A slashed address whose last registration or heartbeat is older than the window stays ejected: a removal of its
            // seat proposed while it was in the window is carried out after the contract's delay, which can outlast it.
            foreach (var (address, at) in slashed)
            {
                if (contacts.ContainsKey(address)) continue;
                var b = SlashedBaseAddressOf(address, at);
                if (!IsAddress(b)) continue;
                ejected[b] = Math.Max(at, ejected.TryGetValue(b, out var known) ? known : 0);
            }
            foreach (var b in notEjected) ejected.Remove(b);
            return ejected;
        }

        /// <summary>The Base address found for a slashed address at its slashing block, by that block's hash.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Address, long At), (string Hash, string Base)> _slashedBase = new();

        /// <summary>
        /// The Base address of <paramref name="address"/>'s own key: the one its last sign of life was signed with
        /// (<see cref="FindOwnKeys"/>; for a seat that only votes that is a vote). Where that gives none, the key its latest
        /// registration or heartbeat gives, as of the block that slashed it (<paramref name="slashedAt"/>), when that key is its
        /// own; "" otherwise. From the next block a slashed address sends neither, so this is its latest at any tip above. Searched
        /// back from that block over the window <see cref="SeatContactsV6"/> reads there, and kept by that block's hash: a
        /// reorganisation below it searches again. Chain data only.
        /// </summary>
        internal static string SlashedBaseAddressOf(string address, long slashedAt)
        {
            var hash = BlockchainData.StoredBlockHashAt(slashedAt);
            if (string.IsNullOrEmpty(hash)) return "";
            if (VerifiedXCore.Services.ValidatorSeats.Row(address) is { } row) FindOwnKeys(new[] { row });
            if (_ownKeys.TryGetValue(address, out var own)) return BaseAddressOf(own).ToLowerInvariant();
            if (_slashedBase.TryGetValue((address, slashedAt), out var known) && known.Hash == hash) return known.Base;
            var window = Globals.SeatSignOfLifeBlocks + Globals.SeatChangePointBlocks + VerifiedXCore.Services.ValidatorBond.WaitAfter(slashedAt);
            var found = "";
            for (var h = slashedAt; h >= Math.Max(0, slashedAt - window); h--)
            {
                var txs = BlockchainData.GetBlockByHeight(h)?.Transactions;
                if (txs == null) continue;
                var key = txs.AsEnumerable().Reverse().Select(tx => ContactKeyOf(tx, address, h)).FirstOrDefault(k => k != null);
                if (key == null) continue;
                if (VerifiedXCore.Bitcoin.FROST.FrostShareCrypto.IsOwnKey(key, address)) found = BaseAddressOf(key).ToLowerInvariant();
                break;
            }
            _slashedBase[(address, slashedAt)] = (hash, found);
            return found;
        }

        /// <summary>The key a registration or heartbeat of <paramref name="address"/> gives, as <see cref="SeatContactsV6"/> reads it; null if none.</summary>
        private static string? ContactKeyOf(VerifiedXCore.Models.Transaction tx, string address, long height)
        {
            if (tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_REGISTER
                && tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) return null;
            if (tx.FromAddress != address) return null;
            // Data that does not parse gives no key, as the contact window reads it.
            var pub = ReadContact(tx, height).PublicKey;
            return string.IsNullOrEmpty(pub) ? null : pub;
        }

        /// <summary>
        /// The Base addresses whose removal from the V6 list this node signs and proposes at <paramref name="tip"/>, ascending,
        /// each with the block that ejected it: ejected (<see cref="EjectionsAt"/>) by a block at least
        /// <see cref="EjectionRemovalDepth"/> below the tip and below a block of this node's chain with a valid V2 certificate.
        /// An ejection a reorganisation could still undo is not here, and one a reorganisation did undo has no slash mark.
        /// </summary>
        public static SortedDictionary<string, long> EjectedForRemovalAt(long tip)
        {
            var ready = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var (b, at) in EjectionsAt(tip))
                if (tip - at >= EjectionRemovalDepth && CertifiedAbove(at, tip)) ready[b] = at;
            return ready;
        }

        /// <summary>
        /// The validators one V6 removal of ejected seats names: those of <paramref name="ready"/> (<see cref="EjectedForRemovalAt"/>)
        /// on the contract, ascending, as many from the lowest as keep the contract its minimum. A validator change pending
        /// beside it (<paramref name="changeAdds"/>, <paramref name="changeRemoves"/>; none when it lapsed) is counted as run
        /// too, whichever of the two runs first: otherwise the second to run would revert and stay pending until it lapsed,
        /// holding back every other proposal of its kind. The node proposes this list and signs no other.
        /// </summary>
        public static string[] EjectedRemovalOf(IReadOnlyDictionary<string, long> ready, IEnumerable<string> contract,
            IEnumerable<string>? changeAdds = null, IEnumerable<string>? changeRemoves = null)
        {
            var members = new HashSet<string>(contract.Select(a => (a ?? "").Trim().ToLowerInvariant()), StringComparer.Ordinal);
            var changeOut = (changeRemoves ?? Enumerable.Empty<string>()).Select(a => (a ?? "").Trim().ToLowerInvariant()).Where(members.Contains).Distinct().ToList();
            var changeIn = (changeAdds ?? Enumerable.Empty<string>()).Select(a => (a ?? "").Trim().ToLowerInvariant()).Where(a => a.Length > 0 && !members.Contains(a)).Distinct().Count();
            var names = new List<string>();
            foreach (var b in ready.Keys.Select(k => k.ToLowerInvariant()).Where(members.Contains).Distinct().OrderBy(k => k, StringComparer.Ordinal))
            {
                var count = names.Count + 1;
                var leaving = count + changeOut.Count(a => a != b && !names.Contains(a));
                if (members.Count - count < MinValidators || members.Count - leaving + changeIn < MinValidators) break;
                names.Add(b);
            }
            return names.ToArray();
        }

        /// <summary>Whether a block above <paramref name="height"/>, at or below the tip, carries a valid V2 certificate.</summary>
        private static bool CertifiedAbove(long height, long tip)
        {
            if (_certifiedAbove.TryGetValue(height, out var found) && found.Height <= tip
                && BlockchainData.StoredBlockHashAt(found.Height) is { } hash && hash == found.Hash)
                return true;
            for (var h = height + 1; h <= Math.Min(tip, height + CertifiedSearchBlocks); h++)
            {
                if (BlockchainData.GetBlockByHeight(h) is not { } block || !HasValidV2Certificate(block)) continue;
                _certifiedAbove[height] = (h, block.Hash);
                return true;
            }
            return false;
        }

        private static volatile SeenAtBlock? _seen;

        /// <summary>The public validators seen in the KeepSeenBlocks up to the boundary: one block scan per boundary block.</summary>
        private static List<Models.VBTCValidator> SeenAt(long epochHeight, string blockHash)
        {
            if (_seen is { } s && s.Height == epochHeight && s.Hash == blockHash) return s.Seen;
            var seen = VBTCValidatorRegistry.GetValidatorsSeenWithin(epochHeight, KeepSeenBlocks).Where(v => !v.IsS3C).ToList();
            _seen = new SeenAtBlock(epochHeight, blockHash, seen);
            return seen;
        }

        /// <summary>The Base address of a validator's own key (a registration's FrostPublicKey is its own, by consensus rule).</summary>
        public static string BaseAddressOf(string? publicKey)
        {
            try { return string.IsNullOrEmpty(publicKey) ? "" : ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(publicKey) ?? ""; }
            catch { return ""; }
        }

        internal static string RankOf(string epochBlockHash, string address)
        {
            var hex = address.Trim()[2..];
            var bytes = Encoding.UTF8.GetBytes(epochBlockHash ?? "").Concat(Convert.FromHexString(hex)).ToArray();
            return Convert.ToHexString(VbtcbTypedData.Keccak(bytes));
        }

        internal static bool IsAddress(string? a)
        {
            var t = (a ?? "").Trim();
            return t.Length == 42 && t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && t[2..].All(Uri.IsHexDigit);
        }
    }
}
