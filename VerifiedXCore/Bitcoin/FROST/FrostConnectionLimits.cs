using System.Net;
using Microsoft.AspNetCore.Connections;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.P2P;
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
    /// (<see cref="RemoteIp.Group"/>) at most <see cref="PerOtherSource"/>, and one IPv6 site, which has many such networks
    /// (<see cref="RemoteIp.Site(IPAddress)"/>), at most <see cref="PerOtherIPv6Site"/>;</item>
    /// <item>the node's own operator (loopback) has <see cref="Loopback"/>.</item>
    /// </list>
    /// A connection kept open with no request on it does not keep a caller out: when a source or a budget is full, a
    /// connection that has been idle for <see cref="IdleSecondsBeforeMakingRoom"/> is closed to make room (see
    /// <see cref="TryAdmit"/>). Only when nothing is idle is the new connection closed unanswered. A request counts as
    /// one only while its body arrives at <see cref="MinRequestBodyBytesPerSecond"/> or faster (on the beacon's and the
    /// arbiter's port at Kestrel's own, lower rate); the server drops a slower one.
    /// <see cref="FrostPeerHttp"/> keeps this node's own requests to a validator inside one source's limit.
    /// The node's other HTTP ports count their connections the same way, each with numbers of its own (<see cref="Room"/>).
    /// </summary>
    public sealed class FrostConnectionLimits
    {
        /// <summary>
        /// The connections each kind of caller may hold on one port: the FROST server's, unless given. A port that names
        /// casters (the validators' API) has a budget for them too, apart from everybody else's.
        /// </summary>
        internal sealed class Room
        {
            /// <summary>What the port is called where a caster or validator it turned away is logged; null: it is not logged.</summary>
            public string? LoggedAs { get; init; }
            public int PerCaster { get; init; }
            public int CasterTotal { get; init; }
            public int PerValidator { get; init; } = FrostConnectionLimits.PerValidator;
            public int ValidatorTotal { get; init; } = FrostConnectionLimits.ValidatorTotal;
            public int PerOtherSource { get; init; } = FrostConnectionLimits.PerOtherSource;
            public int PerOtherIPv6Site { get; init; } = FrostConnectionLimits.PerOtherIPv6Site;
            public int OtherTotal { get; init; } = FrostConnectionLimits.OtherTotal;
            public int Loopback { get; init; } = FrostConnectionLimits.Loopback;
            /// <summary>Kestrel's own ceiling for the port (<see cref="FrostConnectionLimits.ServerTotal"/>): above every budget, so that these decide first.</summary>
            public int ServerTotal => CasterTotal + ValidatorTotal + OtherTotal + Loopback + 224;
        }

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
        /// <summary>
        /// Connections the networks of one IPv6 /48 may hold together that are not registered validators' addresses: a site is
        /// handed a /48 and can use every /64 in it.
        /// </summary>
        public const int PerOtherIPv6Site = 4 * PerOtherSource;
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
        public static readonly FrostConnectionLimits Server = new(SharedValidatorAddresses);

        /// <summary>
        /// The room on the validators' API port. A caster runs up to sixteen burn rounds at once, each of which posts to every other
        /// caster, beside the calls of the block round, so it has 64; sixteen casters' worth is several committees. A validator
        /// and any other network have what they have on the FROST port, for 512 validators and for twice the others.
        /// Measured with every place held by the head of a request that is not finished: the process has 950 MB, 55 MB of them for
        /// the 512 others, and 80 MB with none held.
        /// </summary>
        internal static readonly Room CasterApiRoom = new()
        {
            LoggedAs = "validator API", PerCaster = 64, CasterTotal = 16 * 64, ValidatorTotal = 512 * PerValidator, OtherTotal = 512,
        };

        /// <summary>The limits the running validators' API port enforces.</summary>
        internal static readonly FrostConnectionLimits CasterApi = ForCasterApi(SharedValidatorAddresses);

        /// <summary>The validators' API port's limits: <see cref="CasterApiRoom"/>, and its casters.</summary>
        internal static FrostConnectionLimits ForCasterApi(Func<IReadOnlyCollection<string>?> readValidators, Func<long>? nowMs = null) =>
            new(readValidators, nowMs, CasterApiRoom, IsCasterOrSeed);

        /// <summary>
        /// Whether <paramref name="address"/> (<see cref="RemoteIp.Text"/> form) is a caster's, or a bootstrap seed's: both are
        /// in memory, and the seeds are known before this node has learned of any caster.
        /// </summary>
        private static bool IsCasterOrSeed(string address) =>
            VerifiedXCore.Services.BanService.IsCasterIP(address)
            || VerifiedXCore.Services.SeedNodeService.GetBootstrapSeedPeers().Any(seed => seed.PeerIP == address);

        /// <summary>
        /// The room on the arbiter's port, which serves everybody alike: a node asks it one question after the other.
        /// </summary>
        internal static readonly Room ArbiterRoom = new() { ValidatorTotal = 0, PerOtherSource = 32, OtherTotal = 512 };

        /// <summary>
        /// The room on a beacon's file port, which serves everybody alike. A node sends the files of one transfer one after the other,
        /// but of every transfer under way at once: 128 of them. It fetches one file at a time.
        /// </summary>
        internal static readonly Room BeaconRoom = new() { ValidatorTotal = 0, PerOtherSource = 128, PerOtherIPv6Site = 256, OtherTotal = 1024 };

        /// <summary>The limits the running beacon's file server enforces.</summary>
        internal static readonly FrostConnectionLimits BeaconFiles = ForPublicPort(BeaconRoom);
        /// <summary>The limits the running arbiter enforces.</summary>
        internal static readonly FrostConnectionLimits Arbiter = ForPublicPort(ArbiterRoom);

        /// <summary>The limits of a port that serves everybody alike, whoever they are.</summary>
        internal static FrostConnectionLimits ForPublicPort(Room room, Func<long>? nowMs = null) => new(Array.Empty<string>, nowMs, room);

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
        private readonly Room _room;
        private readonly Func<string, bool>? _isCaster;
        private readonly object _gate = new();
        private readonly Dictionary<string, List<Place>> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Place>> _bySite = new(StringComparer.Ordinal);
        private readonly Budget _casterBudget;
        private readonly Budget _validatorBudget;
        private readonly Budget _otherBudget;
        private IReadOnlyCollection<string> _validators = Array.Empty<string>();
        private long? _validatorsReadAt;
        private long? _readingValidatorsSince;
        private long? _turnedAwayLoggedAt;
        private int _turnedAway;

        /// <param name="readValidators">The addresses (<see cref="RemoteIp.Text"/> form) that have a validator's room; null when they cannot be known now.</param>
        /// <param name="nowMs">Tests only: the clock, in milliseconds.</param>
        /// <param name="room">The connections each kind of caller may hold; the FROST server's when none is given.</param>
        /// <param name="isCaster">Whether an address (<see cref="RemoteIp.Text"/> form) has a caster's room; null on a port that has none.</param>
        internal FrostConnectionLimits(Func<IReadOnlyCollection<string>?> readValidators, Func<long>? nowMs = null, Room? room = null, Func<string, bool>? isCaster = null)
        {
            _readValidators = readValidators;
            _nowMs = nowMs ?? (() => Environment.TickCount64);
            _room = room ?? new Room();
            _isCaster = isCaster;
            _casterBudget = new(_room.CasterTotal);
            _validatorBudget = new(_room.ValidatorTotal);
            _otherBudget = new(_room.OtherTotal);
        }

        /// <summary>
        /// The listener of an HTTP port these limits decide for: HTTP/1.1 on every interface, where a connection carries one
        /// request at a time, so that these are limits on requests too. Its pipeline has <see cref="TrackRequest"/>.
        /// </summary>
        internal void Listen(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions options, int port)
        {
            options.Limits.MaxConcurrentConnections = _room.ServerTotal;
            ConnectionEnd.LimitFromTheStart(options);
            options.ListenAnyIP(port, listen =>
            {
                listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listen.Use(Guard);
            });
        }

        /// <summary>
        /// One read for every port that asks: an answer is used for <see cref="ValidatorsFreshForMs"/>, and a port that asks
        /// while another's read runs takes that one's answer. A read that has not returned for
        /// <see cref="ValidatorsReadGivenUpAfterMs"/> holds up nobody: the next to ask starts another.
        /// </summary>
        internal sealed class SharedRead
        {
            private sealed class Running
            {
                internal readonly long Since;
                internal readonly TaskCompletionSource<IReadOnlyCollection<string>?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal Running(long since) { Since = since; }
            }

            private readonly Func<IReadOnlyCollection<string>?> _read;
            private readonly Func<long> _nowMs;
            private readonly object _gate = new();
            private (IReadOnlyCollection<string> Addresses, long At)? _last;
            private Running? _running;

            internal SharedRead(Func<IReadOnlyCollection<string>?> read, Func<long>? nowMs = null)
            {
                _read = read;
                _nowMs = nowMs ?? (() => Environment.TickCount64);
            }

            /// <summary>The addresses; null when they cannot be known now, or when the read waited for failed. Throws when this caller's own read does.</summary>
            internal IReadOnlyCollection<string>? Get()
            {
                Running? others;
                Running own;
                lock (_gate)
                {
                    var now = _nowMs();
                    if (_last is { } last && now - last.At < ValidatorsFreshForMs) return last.Addresses;
                    others = _running != null && now - _running.Since < ValidatorsReadGivenUpAfterMs ? _running : null;
                    own = new Running(now);
                    if (others == null) _running = own;
                }
                // Asked in the background only (Validators()), never by a connection.
                if (others != null) return others.Answer.Task.Wait((int)ValidatorsReadGivenUpAfterMs) ? others.Answer.Task.Result : null;

                IReadOnlyCollection<string>? read = null;
                try { return read = _read(); }
                finally
                {
                    lock (_gate)
                    {
                        // One that was given up on does not replace what a later read found.
                        if (_running == own)
                        {
                            _running = null;
                            if (read != null) _last = (read, _nowMs());
                        }
                    }
                    own.Answer.SetResult(read);
                }
            }
        }

        private static readonly SharedRead _shared = new(FundedValidatorAddresses);

        /// <summary><see cref="FundedValidatorAddresses"/> for the ports that ask for it, read once for all of them (<see cref="SharedRead"/>).</summary>
        private static IReadOnlyCollection<string>? SharedValidatorAddresses() => _shared.Get();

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
        /// byte of a request is read; any other holds its place until its socket is closed (<see cref="ConnectionEnd"/>).
        /// </summary>
        public ConnectionDelegate Guard(ConnectionDelegate next)
        {
            return async connection =>
            {
                var place = TryAdmit((connection.RemoteEndPoint as IPEndPoint)?.Address, connection);
                if (place == null) return;
                connection.Features.Set(place);
                try
                {
                    var end = place.End = ConnectionEnd.Begin(connection, isKnown: place.CasterAddress != null || place.ValidatorAddress != null);
                    try { await next(end.Connection); }
                    finally { await end.FinishAsync(); }
                }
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
            // whose answer had already started ends, and gives its place back, once the answer has arrived.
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
        /// When the source, or the IPv6 site it is in, is at its own limit, its connection that has been idle longest gives up its place. When the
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
            string? caster = null;
            string? site = null;
            if (remote != null && IPAddress.IsLoopback(remote))
            {
                source = "loopback";
                limit = _room.Loopback;
                budget = null;
            }
            else
            {
                var address = RemoteIp.Text(remote);
                var validators = Validators();
                if (address != null && _isCaster?.Invoke(address) == true)
                {
                    source = "caster " + address;
                    caster = address;
                    limit = _room.PerCaster;
                    budget = _casterBudget;
                }
                else if (address != null && validators.Contains(address))
                {
                    source = "validator " + address;
                    validatorAddress = address;
                    limit = _room.PerValidator;
                    budget = _validatorBudget;
                }
                else
                {
                    other = address;
                    site = RemoteIp.Site(remote);
                    source = "other " + (RemoteIp.Group(remote) ?? "unknown");
                    limit = _room.PerOtherSource;
                    budget = _otherBudget;
                }
            }

            Place? closed = null;
            Place? admitted = null;
            var turnedAway = 0;
            lock (_gate)
            {
                var now = _nowMs();
                _bySource.TryGetValue(source, out var held);
                var holds = held?.Count ?? 0;
                List<Place>? atSite = null;
                if (site != null) _bySite.TryGetValue(site, out atSite);
                var siteIsFull = atSite?.Count >= _room.PerOtherIPv6Site;
                if (holds >= limit)
                    closed = LongestIdle(held!, now);
                else if (siteIsFull)
                    closed = LongestIdle(atSite!, now);
                else if (budget != null && budget.Held >= budget.Total)
                    // A source holding more than this one gives a place up; failing that, this source's own idle connection does.
                    closed = LongestIdleOfLargestSource(budget, holds, now) ?? (held == null ? null : LongestIdle(held, now));
                if (closed == null && (holds >= limit || siteIsFull || (budget != null && budget.Held >= budget.Total)))
                    turnedAway = budget == _otherBudget || budget == null ? 0 : TurnedAwayToLogLocked(now);
                else
                {
                    if (closed != null) ReleaseLocked(closed);

                    admitted = new Place(this, source, budget, connection, now) { ValidatorAddress = validatorAddress, OtherAddress = other, CasterAddress = caster, Site = site };
                    if (!_bySource.TryGetValue(source, out held)) _bySource[source] = held = new List<Place>();
                    held.Add(admitted);
                    if (site != null)
                    {
                        if (!_bySite.TryGetValue(site, out atSite)) _bySite[site] = atSite = new List<Place>();
                        atSite.Add(admitted);
                    }
                    if (budget != null) budget.Held++;
                }
            }
            if (turnedAway > 0)
                LogUtility.Log($"The {_room.LoggedAs} port had no room for a connection from {source}, a caster's or validator's address ({turnedAway} such since the last line).",
                    "FrostConnectionLimits.TryAdmit");
            // Outside the lock: closing runs the closed connection's own release, which takes it.
            closed?.Close("The connection was idle and its place was needed.");
            return admitted;
        }

        /// <summary>
        /// Counts a caster's or validator's connection that was turned away. How many there were, once a minute at most, on a
        /// port that logs them: its limits are far above what such a node opens, so one turned away says a limit is too low or
        /// that node holds more than it should. 0 when there is nothing to log now.
        /// </summary>
        private int TurnedAwayToLogLocked(long now)
        {
            if (_room.LoggedAs == null) return 0;
            _turnedAway++;
            if (now - _turnedAwayLoggedAt < 60_000) return 0;
            _turnedAwayLoggedAt = now;
            var count = _turnedAway;
            _turnedAway = 0;
            return count;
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
            var ending = new List<Place>();
            lock (_gate)
            {
                // No answer (not synced, or the read failed) keeps what is held; an answer is applied, an empty one too.
                // Who is a caster is known without it.
                if (read != null) _validators = read;
                if (read != null || _isCaster != null)
                {
                    // Connections placed as a validator's whose address no longer has that room give it back: an idle one
                    // is closed now, one serving a request closes once that is answered (TrackRequest), or at the next
                    // read that still finds it serving. One whose last answer has not arrived yet ends once it has, with
                    // the same limit. Kept counted for as long as a request took, the places of
                    // addresses that had lost the room let one validator moving from address to address hold many.
                    // The other way too: a connection placed as another caller's whose address now has a validator's room
                    // (placed before this node first read the set, after a restart, or before its validator registered)
                    // closes the same way, and its caller connects again into the validator's room. Kept, it was counted
                    // with outsiders for as long as it stayed open.
                    foreach (var held in _bySource.Values.ToList())
                    {
                        foreach (var place in held.ToList())
                        {
                            if (HasItsRoomLocked(place)) continue;
                            if (place.Requests > 0 && !place.Demoted) place.Demoted = true;
                            else if (!place.Demoted && place.End?.IsStillSending == true)
                            {
                                place.Demoted = true;
                                ending.Add(place);
                            }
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
            foreach (var place in ending) place.CloseIfDemoted();
        }

        /// <summary>
        /// Whether a connection still has the room <see cref="TryAdmit"/> would give it: a caster's while its address is one, a
        /// validator's while its address is one and no caster's, and another caller's until its address is either.
        /// </summary>
        private bool HasItsRoomLocked(Place place)
        {
            if (place.CasterAddress != null) return _isCaster!(place.CasterAddress);
            if (place.ValidatorAddress != null) return _validators.Contains(place.ValidatorAddress) && _isCaster?.Invoke(place.ValidatorAddress) != true;
            return place.OtherAddress == null || !(_validators.Contains(place.OtherAddress) || _isCaster?.Invoke(place.OtherAddress) == true);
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
            if (place.Site != null && _bySite.TryGetValue(place.Site, out var atSite))
            {
                atSite.Remove(place);
                if (atSite.Count == 0) _bySite.Remove(place.Site);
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
            /// <summary>How its connection ends; null for a place without one.</summary>
            internal ConnectionEnd? End;
            /// <summary>The registered validator address this connection was placed for; null when placed as another source.</summary>
            internal string? ValidatorAddress;
            /// <summary>The caster's address this connection was placed for; null when placed as another source.</summary>
            internal string? CasterAddress;
            /// <summary>The address of a connection placed as another source's (not loopback); null otherwise.</summary>
            internal string? OtherAddress;
            /// <summary>The IPv6 site (/48) of a connection placed as another source's; null for IPv4 and any other place.</summary>
            internal string? Site;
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

            /// <summary>
            /// After an answer has been sent: a demoted connection with no request on it ends. The answer may still be on its
            /// way, so the connection is not cut off, and keeps its place until it has ended.
            /// </summary>
            internal void CloseIfDemoted()
            {
                lock (_limits._gate)
                    if (!Demoted || Requests > 0 || Released) return;
                if (End?.AskToEnd() != true) Close("Its address no longer has the room it was placed in.");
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
            internal void Close(string why)
            {
                if (_connection != null) ConnectionEnd.CutOff(_connection, new ConnectionAbortedException(why));
            }

            public void Dispose()
            {
                lock (_limits._gate) _limits.ReleaseLocked(this);
            }
        }
    }
}
