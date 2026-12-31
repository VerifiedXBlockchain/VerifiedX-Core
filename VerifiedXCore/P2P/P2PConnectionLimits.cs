using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// How many connections the node's P2P port holds open at once: from one source, from one IPv6 network, and from
    /// all sources together. The port serves the peer hubs (/blockchain and /beacon, or an adjudicator's), and each open
    /// hub connection may hold a message of up to the hub's receive limit (about 1.2 MB) before the message is complete.
    /// Nothing after the connection counts such a message, so the number of connections is what bounds that memory.
    /// When every source that is not a known validator or caster together holds the whole of their total, the places are
    /// shared by network (<see cref="TryAdmit"/>): a newcomer from a network holding fewer places than the network holding
    /// the most takes one of that network's places, so a few networks holding every place do not keep the rest out.
    /// </summary>
    public sealed class P2PConnectionLimits
    {
        /// <summary>
        /// Connections one source may hold: a peer node keeps one hub connection on /blockchain, one on /beacon, and opens
        /// another for each reconnect while its old one is closing.
        /// </summary>
        public const int PerSource = 8;
        /// <summary>Connections the sources of one IPv6 /48 may hold together: a site is handed a /48 and can use every /64 in it.</summary>
        public const int PerIPv6Site = 4 * PerSource;
        /// <summary>
        /// Connections every source that is not a known validator or caster may hold together. Each node dials
        /// <see cref="Globals.MaxPeers"/> peers, so this serves several hundred peer nodes; held full of incomplete
        /// messages it is about 650 MB.
        /// </summary>
        public const int Total = 512;
        /// <summary>
        /// Connections the addresses of known validators and casters may hold together, apart from <see cref="Total"/>:
        /// many other addresses filling the port do not keep them out.
        /// </summary>
        public const int KnownTotal = 512;
        /// <summary>
        /// Kestrel's own ceiling for the port: every budget plus room for connections being turned away, so that these
        /// limits decide before Kestrel's does.
        /// </summary>
        public const int ServerTotal = Total + KnownTotal + 64;
        /// <summary>
        /// How long the P2P port keeps a connection open that is waiting for its next request (or its first). An open hub
        /// connection is an upgraded connection, which this does not apply to; it is closed by the hub's own client timeout.
        /// On both ports it is also the time a connection has to open its hub before its place is taken ahead of the others
        /// (<see cref="PlaceToGiveUp"/>); a node gives up on connecting after 8 seconds.
        /// </summary>
        public static readonly TimeSpan WaitingConnectionTimeout = TimeSpan.FromSeconds(10);
        /// <summary>The prefix lengths of the networks that share the total when it is full: an IPv4 /24, an IPv6 /48.</summary>
        private const int ShareV4Bits = 24, ShareV6Bits = 48;

        /// <summary>The limits the running P2P port enforces.</summary>
        public static readonly P2PConnectionLimits Server = new(PerSource, PerIPv6Site, Total, KnownTotal, IsKnownValidatorOrCaster);

        /// <summary>
        /// Connections every source that is not a known validator or caster may hold together on the validator port.
        /// That port held 100 connections in all before it had a guard, and each may hold a message of up to 8 MiB
        /// (<see cref="StartupP2PValidator.HubReceiveBufferBytes"/>), so the 512 of the P2P port does not fit: outsiders
        /// share what one IPv6 /48 may hold (<see cref="PerIPv6Site"/>).
        /// </summary>
        public const int ValidatorPortTotal = PerIPv6Site;
        /// <summary>
        /// Connections known validators and casters may hold together on the validator port, apart from
        /// <see cref="ValidatorPortTotal"/>: the 100 the whole port held before.
        /// </summary>
        public const int ValidatorPortKnownTotal = 100;

        /// <summary>
        /// The limits the running validator port enforces. A banned address gets no connection there, whoever it is, as
        /// the port's request pipeline already refused it (UseQuietCutOffBodies).
        /// </summary>
        public static readonly P2PConnectionLimits ValidatorPort = new(PerSource, PerIPv6Site, ValidatorPortTotal, ValidatorPortKnownTotal,
            IsKnownValidatorOrCaster);

        private readonly int _perSource;
        private readonly int _perIPv6Site;
        private readonly Budget _others;
        private readonly Budget _known;
        private readonly Func<string, bool> _isKnown;
        private readonly object _gate = new();
        private readonly Dictionary<string, List<Held>> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _bySite = new(StringComparer.Ordinal);
        /// <summary>The places of sources that are not known, by network (<see cref="ShareV4Bits"/>, <see cref="ShareV6Bits"/>).</summary>
        private readonly Dictionary<string, List<Held>> _othersByNetwork = new(StringComparer.Ordinal);
        private long _admitted;
        /// <summary>The clock, in milliseconds. Tests set their own.</summary>
        internal Func<long> NowMs = () => Environment.TickCount64;

        private sealed class Budget
        {
            public readonly int Total;
            public int Held;
            public Budget(int total) { Total = total; }
        }

        /// <summary>One connection's place: given back when the connection closes.</summary>
        internal sealed class Held
        {
            public string Source = "";
            public string? Site;
            public string? Address;
            public ConnectionContext? Connection;
            public object? Budget;
            /// <summary>The network this place is shared by when the total is full; null for a known address's place.</summary>
            public string? Network;
            /// <summary>The order places were admitted in: a lower number is older.</summary>
            public long Order;
            /// <summary>When it was admitted (<see cref="NowMs"/>).</summary>
            public long Since;
            /// <summary>Whether a hub connection has opened on this connection (its WebSocket answered 101).</summary>
            public bool HubOpened;
            /// <summary>Whether a negotiate was answered over this connection: it is closing, and its client opens another for its socket.</summary>
            public bool Negotiated;
        }

        /// <param name="perSource">Connections one source may hold.</param>
        /// <param name="perIPv6Site">Connections the sources of one IPv6 /48 may hold together.</param>
        /// <param name="total">Connections every source that is not known may hold together.</param>
        /// <param name="knownTotal">Connections the addresses <paramref name="isKnown"/> names may hold together.</param>
        /// <param name="isKnown">Whether an address (<see cref="RemoteIp.Text"/> form) is a known validator's or caster's.</param>
        internal P2PConnectionLimits(int perSource, int perIPv6Site, int total, int knownTotal, Func<string, bool>? isKnown = null)
        {
            _perSource = perSource;
            _perIPv6Site = perIPv6Site;
            _others = new Budget(total);
            _known = new Budget(knownTotal);
            _isKnown = isKnown ?? (_ => false);
        }

        private static bool IsKnownValidatorOrCaster(string address) => BanService.IsCasterIP(address) || BanService.IsValidatorIP(address);

        /// <summary>
        /// The P2P port's listener and limits: plain HTTP on <paramref name="port"/> on every interface, where a
        /// connection is admitted by <paramref name="limits"/> before anything is read from it.
        /// </summary>
        public static void ConfigureKestrel(KestrelServerOptions options, int port, P2PConnectionLimits limits)
        {
            options.Limits.MaxConcurrentConnections = ServerTotal;
            options.Limits.MaxConcurrentUpgradedConnections = Total + KnownTotal;
            options.Limits.KeepAliveTimeout = WaitingConnectionTimeout;
            options.ListenAnyIP(port, listen => listen.Use(limits.Guard));
        }

        /// <summary>
        /// The validator port's listener and limits (ValidatorService): HTTP/1.1 and HTTP/2 on <paramref name="port"/> on
        /// every interface, where a connection is admitted by <paramref name="limits"/> before anything is read from it.
        /// Kestrel's own ceilings sit above the budgets as on the P2P port.
        /// </summary>
        public static void ConfigureValidatorKestrel(KestrelServerOptions options, int port, P2PConnectionLimits limits)
        {
            options.Limits.MaxConcurrentConnections = ValidatorPortTotal + ValidatorPortKnownTotal + 64;
            options.Limits.MaxConcurrentUpgradedConnections = ValidatorPortTotal + ValidatorPortKnownTotal;
            options.ListenAnyIP(port, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.Use(limits.Guard);
            });
        }

        /// <summary>
        /// Kestrel connection middleware: a connection its source or the port has no room for, or one from a banned
        /// address, ends here before a byte of it is read; any other holds its place until it closes.
        /// </summary>
        public ConnectionDelegate Guard(ConnectionDelegate next)
        {
            return async connection =>
            {
                var place = TryAdmit((connection.RemoteEndPoint as IPEndPoint)?.Address, connection);
                if (place == null) return;
                // For the hubs' requests over this connection (HubTransports).
                connection.Items[typeof(P2PConnectionLimits)] = this;
                connection.Items[typeof(Held)] = place;
                try { await next(connection); }
                finally { Release(place); }
            };
        }

        /// <summary>
        /// A place for a connection from <paramref name="remote"/>, or null when there is none for it. The source is the
        /// host for IPv4 and the /64 network for IPv6 (one IPv6 host is handed a /64 and can use every address in it).
        /// When the total of sources that are not known is full, a newcomer from a network (an IPv4 /24, an IPv6 /48)
        /// holding fewer places than the network holding the most takes one of that network's places: one whose connection
        /// has had <see cref="WaitingConnectionTimeout"/> and opened no hub first, then the oldest. That connection is closed. A known validator's or caster's place
        /// is never taken, and a newcomer still needs room under its own source's and IPv6 site's limits.
        /// Where there is no room under any of these limits, a newcomer first takes the place of a connection of its own
        /// source that has had its negotiate answered. A client opens its socket on a second connection while the port may
        /// still be closing the first, so connecting takes one place, not two.
        /// </summary>
        internal Held? TryAdmit(IPAddress? remote, ConnectionContext? connection = null)
        {
            var address = RemoteIp.Text(remote);
            if (address == null) return null;
            var source = RemoteIp.Source(remote)!;
            var site = RemoteIp.Site(remote);
            var budget = _isKnown(address) ? _known : _others;
            var network = budget == _others ? RemoteIp.Group(remote, v4Bits: ShareV4Bits, v6Bits: ShareV6Bits) : null;
            Held? givenUp = null;
            Held held;
            lock (_gate)
            {
                // Read under the gate CloseAll takes: a ban recorded before this is seen here, and a connection admitted
                // before it is in the list CloseAll closes.
                if (Globals.BannedIPs?.ContainsKey(address) == true) return null;
                _bySource.TryGetValue(source, out var places);
                var roomOfItsOwn = !(places?.Count >= _perSource)
                                   && !(site != null && _bySite.TryGetValue(site, out var atSite) && atSite >= _perIPv6Site);
                if (!roomOfItsOwn || budget.Held >= budget.Total)
                {
                    givenUp = places?.Find(p => p.Negotiated && p.Budget == budget);
                    if (givenUp == null && roomOfItsOwn && network != null) givenUp = PlaceToGiveUp(network);
                    if (givenUp == null) return null;
                    ReleaseLocked(givenUp);
                }
                if (!_bySource.TryGetValue(source, out places)) _bySource[source] = places = new List<Held>();
                held = new Held { Source = source, Site = site, Address = address, Connection = connection, Budget = budget, Network = network, Order = ++_admitted, Since = NowMs() };
                places.Add(held);
                if (site != null) _bySite[site] = _bySite.TryGetValue(site, out var n) ? n + 1 : 1;
                if (network != null)
                {
                    if (!_othersByNetwork.TryGetValue(network, out var inNetwork)) _othersByNetwork[network] = inNetwork = new List<Held>();
                    inNetwork.Add(held);
                }
                budget.Held++;
            }
            // Outside the gate: closing runs the closed connection's own release, which takes it.
            if (givenUp?.Connection != null) Close(givenUp.Connection, "Its place was given to a newcomer.");
            return held;
        }

        /// <summary>
        /// The place a newcomer from <paramref name="newcomerNetwork"/> takes when the total is full: of the networks holding
        /// the most places, and only if they hold more than the newcomer's, the one whose connection has had
        /// <see cref="WaitingConnectionTimeout"/> and opened no hub first, then the oldest. A connection still within that time
        /// is not taken ahead of an open hub: it may be a client that is just connecting. Null when no network holds more than
        /// the newcomer's.
        /// </summary>
        private Held? PlaceToGiveUp(string newcomerNetwork)
        {
            var newcomerHolds = _othersByNetwork.TryGetValue(newcomerNetwork, out var own) ? own.Count : 0;
            var most = _othersByNetwork.Count == 0 ? 0 : _othersByNetwork.Values.Max(p => p.Count);
            if (most <= newcomerHolds) return null;
            var now = NowMs();
            bool OpenedNone(Held place) => !place.HubOpened && now - place.Since >= WaitingConnectionTimeout.TotalMilliseconds;
            return _othersByNetwork.Values.Where(p => p.Count == most).SelectMany(p => p)
                .OrderBy(p => OpenedNone(p) ? 0 : 1).ThenBy(p => p.Order).First();
        }

        internal void Release(Held place)
        {
            lock (_gate) ReleaseLocked(place);
        }

        private void ReleaseLocked(Held place)
        {
            if (!_bySource.TryGetValue(place.Source, out var places) || !places.Remove(place)) return;
            if (places.Count == 0) _bySource.Remove(place.Source);
            if (place.Site != null && _bySite.TryGetValue(place.Site, out var atSite))
            {
                if (atSite <= 1) _bySite.Remove(place.Site);
                else _bySite[place.Site] = atSite - 1;
            }
            if (place.Network != null && _othersByNetwork.TryGetValue(place.Network, out var inNetwork)
                && inNetwork.Remove(place) && inNetwork.Count == 0)
                _othersByNetwork.Remove(place.Network);
            ((Budget)place.Budget!).Held--;
        }

        /// <summary>Marks a connection's place as one a hub connection has opened on.</summary>
        internal void HubOpenedOn(Held place)
        {
            lock (_gate) place.HubOpened = true;
        }

        /// <summary>Marks a connection's place as one whose negotiate is answered: its source's next connection may take it.</summary>
        internal void NegotiatedOn(Held place)
        {
            lock (_gate) place.Negotiated = true;
        }

        /// <summary>Tests only: the places held by sources that are not known, by network.</summary>
        internal Dictionary<string, int> OthersByNetwork()
        {
            lock (_gate) return _othersByNetwork.ToDictionary(e => e.Key, e => e.Value.Count, StringComparer.Ordinal);
        }

        /// <summary>Tests only: whether <paramref name="place"/> is still held (not given back, nor given up to a newcomer).</summary>
        internal bool IsHeld(Held place)
        {
            lock (_gate) return _bySource.TryGetValue(place.Source, out var places) && places.Contains(place);
        }

        /// <summary>The network a source that is not known shares the total by: an IPv4 /24, an IPv6 /48.</summary>
        internal static string? NetworkOf(IPAddress? remote) => RemoteIp.Group(remote, v4Bits: ShareV4Bits, v6Bits: ShareV6Bits);

        /// <summary>Connections held now: from every source, or from the one <paramref name="remote"/> counts against.</summary>
        internal int HeldCount(IPAddress? remote = null)
        {
            lock (_gate)
            {
                if (remote == null) return _others.Held + _known.Held;
                return _bySource.TryGetValue(RemoteIp.Source(remote)!, out var places) ? places.Count : 0;
            }
        }

        /// <summary>Closes every connection held from <paramref name="address"/> (as <see cref="RemoteIp.Text"/> writes it).</summary>
        public void CloseAll(string? address)
        {
            if (string.IsNullOrEmpty(address)) return;
            List<ConnectionContext> closing;
            lock (_gate)
                closing = _bySource.Values.SelectMany(p => p).Where(h => h.Address == address && h.Connection != null)
                    .Select(h => h.Connection!).ToList();
            foreach (var connection in closing) Close(connection, "The address was banned.");
        }

        /// <summary>Closes a connection. Never throws: a newcomer whose place is taken already would keep it for good.</summary>
        private static void Close(ConnectionContext connection, string why)
        {
            try { connection.Abort(new ConnectionAbortedException(why)); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Closing a connection failed ({why}): {ex.Message}", "P2PConnectionLimits.Close()"); }
        }
    }
}
