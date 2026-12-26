using System.Net;
using Microsoft.AspNetCore.Connections;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// How many connections the FROST server holds open for one caller, decided when a connection arrives and before
    /// anything is read from it. Connections are counted in three separate budgets, so that no kind of caller can take
    /// another kind's room:
    /// <list type="bullet">
    /// <item>the addresses of the vBTC validators that hold a locked validator bond (<see cref="HoldsLockedBond"/>) share
    /// <see cref="ValidatorTotal"/> connections, one address at most <see cref="PerValidator"/>, so validators reach
    /// each other for signing, key ceremonies, backups and Bitcoin reports whatever other callers do;</item>
    /// <item>every other source shares <see cref="OtherTotal"/> connections, one network
    /// (<see cref="RemoteIp.Group"/>) at most <see cref="PerOtherSource"/>;</item>
    /// <item>the node's own operator (loopback) has <see cref="Loopback"/>.</item>
    /// </list>
    /// A connection kept open with no request on it does not keep a caller out: when a source or a budget is full, a
    /// connection that has been idle for <see cref="IdleSecondsBeforeMakingRoom"/> is closed to make room (see
    /// <see cref="TryAdmit"/>). Only when nothing is idle is the new connection closed unanswered. A request counts as
    /// one only while its body arrives at <see cref="MinRequestBodyBytesPerSecond"/> or faster; the server drops a
    /// slower one.
    /// <see cref="FrostPeerHttp"/> keeps this node's own requests to a validator inside one source's limit.
    /// </summary>
    public sealed class FrostConnectionLimits
    {
        /// <summary>Connections one registered validator's address may hold.</summary>
        public const int PerValidator = 16;
        /// <summary>
        /// Connections all registered validators' addresses may hold together: each one's own limit, for as many validators
        /// as a key ceremony can seat (<see cref="FrostDkgAttestation.MaxParticipants"/>). It was 512, so 32 funded
        /// validators holding their sixteen each filled it, and every other validator was kept out. Now a validator always
        /// has its own sixteen, whoever else holds theirs.
        /// </summary>
        public const int ValidatorTotal = PerValidator * FrostDkgAttestation.MaxParticipants;
        /// <summary>Connections one network that is not a registered validator's address may hold.</summary>
        public const int PerOtherSource = 16;
        /// <summary>Connections all sources that are not registered validators may hold together.</summary>
        public const int OtherTotal = 256;
        /// <summary>Connections the node's own operator (loopback) may hold.</summary>
        public const int Loopback = 32;
        /// <summary>
        /// Kestrel's own ceiling for a listener: every budget above plus room for connections that are being turned
        /// away, so that these limits decide before Kestrel's does.
        /// </summary>
        public const int ServerTotal = ValidatorTotal + OtherTotal + Loopback + 224;
        /// <summary>Seconds a connection has carried no request before it may be closed to make room for another.</summary>
        public const int IdleSecondsBeforeMakingRoom = 2;

        /// <summary>The slowest a request body may arrive, after the same seconds of grace, before the server drops the request.</summary>
        public const int MinRequestBodyBytesPerSecond = 16 * 1024;

        /// <summary>How long the set of validator addresses is used before it is read again.</summary>
        private const long ValidatorsFreshForMs = 15_000;
        /// <summary>How long one read of the validator addresses is waited for before another is started.</summary>
        private const long ValidatorsReadGivenUpAfterMs = 60_000;

        /// <summary>The limits the running FROST server enforces.</summary>
        public static readonly FrostConnectionLimits Server = new(FundedValidatorAddresses);

        /// <summary>The request bodies counted for the callers these limits place.</summary>
        internal readonly FrostRequestBodyLimits Bodies = new();

        internal sealed class Budget
        {
            public readonly int Total;
            public int Held;
            public Budget(int total) { Total = total; }
        }

        private readonly Func<IReadOnlyCollection<string>?> _readValidators;
        private readonly Func<long> _nowMs;
        private readonly object _gate = new();
        private readonly Dictionary<string, List<Place>> _bySource = new(StringComparer.Ordinal);
        private readonly Budget _validatorBudget = new(ValidatorTotal);
        private readonly Budget _otherBudget = new(OtherTotal);
        private IReadOnlyCollection<string> _validators = Array.Empty<string>();
        private long? _validatorsReadAt;
        private long? _readingValidatorsSince;

        /// <param name="readValidators">The addresses (<see cref="RemoteIp.Text"/> form) that have a validator's room; null when they cannot be known now.</param>
        /// <param name="nowMs">Tests only: the clock, in milliseconds.</param>
        internal FrostConnectionLimits(Func<IReadOnlyCollection<string>?> readValidators, Func<long>? nowMs = null)
        {
            _readValidators = readValidators;
            _nowMs = nowMs ?? (() => Environment.TickCount64);
        }

        /// <summary>
        /// Whether <paramref name="address"/> is a validator wherever the FROST port gives a validator a slice of its own: it
        /// holds a locked validator bond at the tip, read as ValidatorService.StopValidating reads it (the bond holds the stake
        /// for a transaction mined in the next block, ValidatorBond.Holds). A registration in the registry's window is not
        /// enough, and neither is a balance: a bond's stake cannot be sent while it is locked, so N addresses with a slice
        /// hold N stakes at once. A bond in its exit wait still holds its stake, so a validator that has just exited keeps its
        /// slice while it does. Before the bond's height there are no bonds, and the validator balance is read, as before.
        /// Throws when the state cannot be read.
        /// </summary>
        public static bool HoldsLockedBond(string? address)
        {
            if (string.IsNullOrEmpty(address)) return false;
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (!VerifiedXCore.Services.ValidatorBond.Active(next)) return VBTCValidatorRegistry.HoldsValidatorBalance(address);
            return VerifiedXCore.Services.ValidatorBond.Holds(VerifiedXCore.Services.ValidatorBond.Row(address), next);
        }

        /// <summary>
        /// <see cref="HoldsLockedBond"/>, answered false when the state cannot be read (logged): for a slice that is only
        /// ever given on top of what every caller has.
        /// </summary>
        public static bool HoldsLockedBondOrFalse(string? address)
        {
            try { return HoldsLockedBond(address); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Whether {address} holds a validator bond could not be read: {ex.Message}", "FrostConnectionLimits.HoldsLockedBondOrFalse");
                return false;
            }
        }

        /// <summary>
        /// Blocks back the registrations and heartbeats are read for the address of a validator the registry no longer lists
        /// (one that exited, or stopped sending heartbeats) whose bond still holds: the registry's window and a bond's exit wait.
        /// </summary>
        public const int BondedAddressBlocks = VBTCValidatorRegistry.SCAN_WINDOW + VerifiedXCore.Services.ValidatorBond.ExitWaitBlocks;

        /// <summary>
        /// The addresses of the vBTC validators that hold a locked bond at the tip (<see cref="HoldsLockedBond"/>), as this
        /// node sees them; null while it is not synced, when the registry says nothing either way. Holding the bond is what
        /// makes an address cost something: a registration alone does not. A validator the registry lists is at its
        /// registered address; one it no longer lists whose bond still holds (it exited, and its stake waits) at the address
        /// it said it is at, or its last registration or heartbeat in <see cref="BondedAddressBlocks"/> named, or the one it
        /// was noted at as a key holder (FrostHolderEndpoints). Throws when the registry cannot be
        /// read: the scan used is the one that reports a failed read instead of answering "nobody".
        /// </summary>
        /// <remarks>
        /// A validator's address has the room only once it has held it for <see cref="AddressSettleBlocks"/> blocks: a
        /// validator the registry named then under another address, or whose registration or heartbeat in any of those
        /// blocks named another address, is not given the room at its current one until that many blocks have passed.
        /// Moving its registered address every few seconds, one funded validator could otherwise hold the validator room
        /// from many addresses in turn; comparing only the two ends of the window, a validator cycling through as many
        /// addresses as the window has blocks matched at both. A validator the registry did not name then (a new one),
        /// and that has named no other address since, has it at once.
        /// </remarks>
        internal static IReadOnlyCollection<string>? FundedValidatorAddresses()
        {
            if (!Globals.IsChainSynced || Globals.LastBlock == null) return null;
            var height = Globals.LastBlock.Height;
            Dictionary<string, string?> earlier;
            var namedWithin = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var lastNamed = new Dictionary<string, string>(StringComparer.Ordinal);
            using (VBTCValidatorRegistry.ReadingAside())
            {
                earlier = VBTCValidatorRegistry.GetActiveValidatorsAt(height - AddressSettleBlocks)
                    .GroupBy(v => v.ValidatorAddress, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().IPAddress, StringComparer.Ordinal);
                foreach (var (at, tx) in VBTCValidatorRegistry.ValidatorTxsWithin(height, BondedAddressBlocks))
                    if (AddressNamedBy(tx) is { } named)
                    {
                        lastNamed[named.Validator] = named.Ip; // in block order: the last one named stands
                        if (at < height - AddressSettleBlocks) continue;
                        if (!namedWithin.TryGetValue(named.Validator, out var list)) namedWithin[named.Validator] = list = new List<string>();
                        list.Add(named.Ip);
                    }
            }
            var addresses = new HashSet<string>(StringComparer.Ordinal);
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var validator in VBTCValidatorRegistry.GetActiveValidatorsAt(height))
            {
                if (validator == null || string.IsNullOrEmpty(validator.ValidatorAddress)) continue;
                listed.Add(validator.ValidatorAddress);
                if (!HoldsLockedBond(validator.ValidatorAddress)) continue;
                if (earlier.TryGetValue(validator.ValidatorAddress, out var before) && !SameAddress(before, validator.IPAddress)) continue;
                if (namedWithin.TryGetValue(validator.ValidatorAddress, out var named) && named.Any(ip => !SameAddress(ip, validator.IPAddress))) continue;
                if (IPAddress.TryParse(validator.IPAddress, out var ip))
                    addresses.Add(RemoteIp.Text(ip)!);
            }
            // A validator the registry no longer lists keeps its room while its bond holds (an exited key holder's stake waits
            // out the key-share hold, months on some keys): at the address it said it is at itself, signed (its newest word,
            // FrostHolderEndpoints), else at the last address it named on chain, else at the one it was noted at while it
            // validated. One address for each, and only for an address whose bond holds.
            var unlisted = lastNamed.Where(n => !listed.Contains(n.Key)).ToDictionary(n => n.Key, n => n.Value, StringComparer.Ordinal);
            try
            {
                foreach (var (holder, at, signed) in FrostHolderEndpoints.KeptAddresses())
                    if (!listed.Contains(holder) && (signed || !unlisted.ContainsKey(holder))) unlisted[holder] = at;
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The holders' kept addresses could not be read: {ex.Message}", "FrostConnectionLimits.FundedValidatorAddresses"); }
            // And a seat that no block of the window carries a heartbeat of, which still takes part in key ceremonies, at the one its seat keeps.
            foreach (var seat in UnlistedSeats.At(height).Values)
                if (!listed.Contains(seat.ValidatorAddress)) unlisted.TryAdd(seat.ValidatorAddress, seat.IPAddress);
            foreach (var (validator, at) in unlisted)
                if (HoldsLockedBond(validator) && IPAddress.TryParse(at, out var ip))
                    addresses.Add(RemoteIp.Text(ip)!);
            return addresses;
        }

        /// <summary>Blocks a validator's registered address must have been its own before it has the validator room (about 20 minutes).</summary>
        public const long AddressSettleBlocks = 100;

        private static bool SameAddress(string? a, string? b) =>
            IPAddress.TryParse(a, out var x) && IPAddress.TryParse(b, out var y) && RemoteIp.Text(x) == RemoteIp.Text(y);

        /// <summary>
        /// The validator and the address a registration or heartbeat sets, read as the registry reads it; null for an exit,
        /// or for one that names no address (a heartbeat without one leaves the registered address as it was).
        /// </summary>
        private static (string Validator, string Ip)? AddressNamedBy(VerifiedXCore.Models.Transaction tx)
        {
            if (tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_REGISTER
                && tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) return null;
            try
            {
                var data = ConsensusData.ParseObjectNoDates(tx.Data);
                var validator = data["ValidatorAddress"]?.ToObject<string>();
                var ip = data["IPAddress"]?.ToObject<string>();
                return string.IsNullOrEmpty(validator) || string.IsNullOrEmpty(ip) ? null : (validator, ip);
            }
            // The registry skips a transaction it cannot read, and so does this.
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or InvalidCastException or FormatException) { return null; }
        }

        /// <summary>
        /// Kestrel connection middleware: a connection its source has no room for ends here, before TLS and before a
        /// byte of a request is read; any other holds its place until it closes.
        /// </summary>
        public ConnectionDelegate Guard(ConnectionDelegate next)
        {
            return async connection =>
            {
                var place = TryAdmit((connection.RemoteEndPoint as IPEndPoint)?.Address, connection);
                if (place == null) return;
                connection.Features.Set(place);
                try { await next(connection); }
                finally { place.Dispose(); }
            };
        }

        /// <summary>
        /// HTTP middleware: marks the connection's place as serving a request for as long as one is, so that only a
        /// connection with nothing on it is ever closed to make room.
        /// </summary>
        public static async Task TrackRequest(HttpContext context, Func<Task> next)
        {
            var place = context.Features.Get<Place>();
            if (place == null) { await next(); return; }
            // A connection whose address no longer has a validator's room, by the time this answer starts or before,
            // serves this request and then closes, so its caller connects again and is placed as what it is now. One
            // whose answer had already started is closed, and gives its place back, once the answer has been sent.
            place.RequestStarted();
            context.Response.OnStarting(() =>
            {
                if (place.IsDemoted) context.Response.Headers.Connection = "close";
                return Task.CompletedTask;
            });
            context.Response.OnCompleted(() =>
            {
                place.CloseIfDemoted();
                return Task.CompletedTask;
            });
            try { await next(); }
            finally { place.RequestEnded(); }
        }

        /// <summary>
        /// A place for a new connection from <paramref name="remote"/>, given back when disposed; null when it has none.
        /// When the source is at its own limit, its connection that has been idle longest gives up its place. When the
        /// source's budget is full, the place comes from the source holding the most, if that is more than this source
        /// holds: again the connection idle longest; failing that, from this source's own connection idle longest. A connection serving a request is not chosen; one whose request
        /// arrives in the instant after it was chosen is closed with it, and its caller connects again.
        /// </summary>
        internal Place? TryAdmit(IPAddress? remote, ConnectionContext? connection = null)
        {
            string source;
            int limit;
            Budget? budget;
            string? validatorAddress = null;
            string? other = null;
            if (remote != null && IPAddress.IsLoopback(remote))
            {
                source = "loopback";
                limit = Loopback;
                budget = null;
            }
            else
            {
                var address = RemoteIp.Text(remote);
                if (address != null && Validators().Contains(address))
                {
                    source = "validator " + address;
                    validatorAddress = address;
                    limit = PerValidator;
                    budget = _validatorBudget;
                }
                else
                {
                    other = address;
                    source = "other " + (RemoteIp.Group(remote) ?? "unknown");
                    limit = PerOtherSource;
                    budget = _otherBudget;
                }
            }

            Place? closed = null;
            Place admitted;
            lock (_gate)
            {
                var now = _nowMs();
                _bySource.TryGetValue(source, out var held);
                var holds = held?.Count ?? 0;
                if (holds >= limit)
                    closed = LongestIdle(held!, now);
                else if (budget != null && budget.Held >= budget.Total)
                    // A source holding more than this one gives a place up; failing that, this source's own idle connection does.
                    closed = LongestIdleOfLargestSource(budget, holds, now) ?? (held == null ? null : LongestIdle(held, now));
                if (closed == null && (holds >= limit || (budget != null && budget.Held >= budget.Total)))
                    return null;
                if (closed != null) ReleaseLocked(closed);

                admitted = new Place(this, source, budget, connection, now) { ValidatorAddress = validatorAddress, OtherAddress = other };
                if (!_bySource.TryGetValue(source, out held)) _bySource[source] = held = new List<Place>();
                held.Add(admitted);
                if (budget != null) budget.Held++;
            }
            // Outside the lock: closing runs the closed connection's own release, which takes it.
            closed?.Close("The connection was idle and its place was needed.");
            return admitted;
        }

        /// <summary>Tests only: connections holding a place now, and how many of them are serving a request.</summary>
        internal (int Held, int Serving) Counts()
        {
            lock (_gate)
            {
                var all = _bySource.Values.SelectMany(p => p).ToList();
                return (all.Count, all.Count(p => p.Requests > 0));
            }
        }

        /// <summary>Reads the validator addresses now. The server reads them in the background; tests call this.</summary>
        internal void ReadValidators()
        {
            IReadOnlyCollection<string>? read = null;
            try { read = _readValidators(); }
            catch (Exception ex)
            {
                // The registry cannot be read (at most one try per ValidatorsFreshForMs): the set already held stands.
                ErrorLogUtility.LogError($"Validator addresses could not be read: {ex.Message}", "FrostConnectionLimits.ReadValidators");
            }
            var closing = new List<Place>();
            lock (_gate)
            {
                // No answer (not synced, or the read failed) keeps what is held; an answer is applied, an empty one too.
                if (read != null)
                {
                    _validators = read;
                    // Connections placed as a validator's whose address no longer has that room give it back: an idle one
                    // is closed now, one serving a request closes once that is answered (TrackRequest), or at the next
                    // read that still finds it serving. Kept counted for as long as a request took, the places of
                    // addresses that had lost the room let one validator moving from address to address hold many.
                    // The other way too: a connection placed as another caller's whose address now has a validator's room
                    // (placed before this node first read the set, after a restart, or before its validator registered)
                    // closes the same way, and its caller connects again into the validator's room. Kept, it was counted
                    // with outsiders for as long as it stayed open.
                    foreach (var held in _bySource.Values.ToList())
                    {
                        foreach (var place in held.ToList())
                        {
                            var placedAsOther = place.OtherAddress != null && read.Contains(place.OtherAddress);
                            if (!placedAsOther && (place.ValidatorAddress == null || read.Contains(place.ValidatorAddress))) continue;
                            if (place.Requests > 0 && !place.Demoted) place.Demoted = true;
                            else
                            {
                                ReleaseLocked(place);
                                closing.Add(place);
                            }
                        }
                    }
                }
                _validatorsReadAt = _nowMs();
                _readingValidatorsSince = null;
            }
            // Outside the lock: closing runs the closed connection's own release, which takes it.
            foreach (var place in closing) place.Close("Its address no longer has the room it was placed in.");
        }

        /// <summary>The validator addresses held now. A stale set is read again in the background, never by the connection that noticed.</summary>
        private IReadOnlyCollection<string> Validators()
        {
            lock (_gate)
            {
                var now = _nowMs();
                var stale = _validatorsReadAt == null || now - _validatorsReadAt.Value >= ValidatorsFreshForMs;
                var reading = _readingValidatorsSince != null && now - _readingValidatorsSince.Value < ValidatorsReadGivenUpAfterMs;
                if (stale && !reading)
                {
                    _readingValidatorsSince = now;
                    _ = Task.Run(ReadValidators);
                }
                return _validators;
            }
        }

        private static Place? LongestIdle(IEnumerable<Place> places, long now)
        {
            Place? longest = null;
            foreach (var place in places)
            {
                if (place.Requests > 0 || now - place.IdleSince < IdleSecondsBeforeMakingRoom * 1000L) continue;
                if (longest == null || place.IdleSince < longest.IdleSince) longest = place;
            }
            return longest;
        }

        private Place? LongestIdleOfLargestSource(Budget budget, int newcomerHolds, long now)
        {
            Place? chosen = null;
            var chosenHolds = newcomerHolds; // only a source holding more than the newcomer gives a place up
            foreach (var held in _bySource.Values)
            {
                if (held.Count <= chosenHolds || held[0].Budget != budget) continue;
                var idle = LongestIdle(held, now);
                if (idle == null) continue;
                chosen = idle;
                chosenHolds = held.Count;
            }
            return chosen;
        }

        private void ReleaseLocked(Place place)
        {
            if (place.Released) return;
            place.Released = true;
            if (_bySource.TryGetValue(place.Source, out var held))
            {
                held.Remove(place);
                if (held.Count == 0) _bySource.Remove(place.Source);
            }
            if (place.Budget != null) place.Budget.Held--;
        }

        /// <summary>One connection's place. Its fields are read and written under the limits' lock.</summary>
        internal sealed class Place : IDisposable
        {
            private readonly FrostConnectionLimits _limits;
            private readonly ConnectionContext? _connection;
            internal readonly string Source;
            internal readonly Budget? Budget;
            internal FrostRequestBodyLimits Bodies => _limits.Bodies;
            internal int Requests;
            internal long IdleSince;
            internal bool Released;
            /// <summary>The registered validator address this connection was placed for; null when placed as another source.</summary>
            internal string? ValidatorAddress;
            /// <summary>The address of a connection placed as another source's (not loopback); null otherwise.</summary>
            internal string? OtherAddress;
            /// <summary>
            /// Its place is no longer the one its address has (a validator's address that lost the room, or another caller's
            /// address that gained it): it closes after the request it serves, or at the next read of the validators if that is sooner.
            /// </summary>
            internal bool Demoted;

            internal Place(FrostConnectionLimits limits, string source, Budget? budget, ConnectionContext? connection, long now)
            {
                _limits = limits;
                Source = source;
                Budget = budget;
                _connection = connection;
                IdleSince = now;
            }

            internal void RequestStarted()
            {
                lock (_limits._gate) Requests++;
            }

            /// <summary>Whether this connection's address lost the validator's room it was placed with.</summary>
            internal bool IsDemoted
            {
                get { lock (_limits._gate) return Demoted; }
            }

            /// <summary>After an answer has been sent: a demoted connection with no request on it gives its place back and closes.</summary>
            internal void CloseIfDemoted()
            {
                lock (_limits._gate)
                {
                    if (!Demoted || Requests > 0 || Released) return;
                    _limits.ReleaseLocked(this);
                }
                Close("Its address no longer has the room it was placed in.");
            }

            internal void RequestEnded()
            {
                lock (_limits._gate)
                {
                    if (Requests > 0) Requests--;
                    IdleSince = _limits._nowMs();
                }
            }

            /// <summary>Closes the connection whose place was given up: to another connection, or because its address lost a validator's room.</summary>
            internal void Close(string why) => _connection?.Abort(new ConnectionAbortedException(why));

            public void Dispose()
            {
                lock (_limits._gate) _limits.ReleaseLocked(this);
            }
        }
    }
}
