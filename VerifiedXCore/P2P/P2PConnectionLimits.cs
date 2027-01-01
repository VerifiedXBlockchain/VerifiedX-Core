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
    /// shared by provider and then by network (<see cref="TryAdmit"/>): a newcomer whose provider's networks hold fewer
    /// places than another's takes one of that provider's places, and one whose provider holds the most can only take a place
    /// inside it. So neither a few networks nor one provider's many networks, holding every place, keep the rest out.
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
        /// Connections that gave their place to a newcomer and have not ended yet, counted apart until they have: the server
        /// still holds them. With this many, nobody gives a place up until one has ended.
        /// </summary>
        public const int Closing = 64;
        /// <summary>
        /// Kestrel's own ceiling for the port: every budget, those of both kinds of source still closing, and room for
        /// connections being turned away, so that these limits decide before Kestrel's does.
        /// </summary>
        public const int ServerTotal = Total + KnownTotal + 2 * Closing + 64;
        /// <summary>
        /// How long the P2P port keeps a connection open that is waiting for its next request (or its first). An open hub
        /// connection is an upgraded connection, which this does not apply to; it is closed by the hub's own client timeout.
        /// On both ports it is also the time a connection has to open its hub before its place is taken ahead of the others
        /// (<see cref="PlaceToGiveUp"/>); a node gives up on connecting after 8 seconds.
        /// </summary>
        public static readonly TimeSpan WaitingConnectionTimeout = TimeSpan.FromSeconds(10);
        /// <summary>The prefix lengths of the networks that share the total when it is full: an IPv4 /24, an IPv6 /48.</summary>
        private const int ShareV4Bits = 24, ShareV6Bits = 48;
        /// <summary>
        /// The prefix lengths taken as one provider, between which the total is shared first: an IPv4 /16, and an IPv6 /32,
        /// the smallest a provider is handed, which holds 65,536 /48s.
        /// </summary>
        private const int ProviderV4Bits = 16, ProviderV6Bits = 32;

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
        /// <summary><see cref="Closing"/> on the validator port, where each may hold a message of up to 8 MiB.</summary>
        public const int ValidatorPortClosing = 16;

        /// <summary>
        /// The limits the running validator port enforces. A banned address gets no connection there, whoever it is, as
        /// the port's request pipeline already refused it (UseQuietCutOffBodies).
        /// </summary>
        public static readonly P2PConnectionLimits ValidatorPort = new(PerSource, PerIPv6Site, ValidatorPortTotal, ValidatorPortKnownTotal,
            IsKnownValidatorOrCaster, ValidatorPortClosing);

        private readonly int _perSource;
        private readonly int _perIPv6Site;
        private readonly Budget _others;
        private readonly Budget _known;
        private readonly Func<string, bool> _isKnown;
        private readonly int _closing;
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
            /// <summary>Its connections that gave their place up and have not ended.</summary>
            public int Closing;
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
            /// <summary>Whether its place went to a newcomer: the connection is closed, and counted as closing until it has ended.</summary>
            public volatile bool GivenUp;
            /// <summary>The network this place is shared by when the total is full; null for a known address's place.</summary>
            public string? Network;
            /// <summary>The provider <see cref="Network"/> is in; null with it.</summary>
            public string? Provider;
            /// <summary>The order places were admitted in: a lower number is older.</summary>
            public long Order;
            /// <summary>When it was admitted (<see cref="NowMs"/>).</summary>
            public long Since;
            /// <summary>Whether a hub connection has opened on this connection (its WebSocket answered 101).</summary>
            public bool HubOpened;
            /// <summary>
            /// Whether this connection ends with the negotiate being answered over it: its client opens another for its socket.
            /// Nothing the client does keeps it open longer (<see cref="HubTransports"/> marks no other).
            /// </summary>
            public bool Negotiated;
            /// <summary>Whether a request has come over this connection.</summary>
            public volatile bool Asked;
        }

        /// <param name="perSource">Connections one source may hold.</param>
        /// <param name="perIPv6Site">Connections the sources of one IPv6 /48 may hold together.</param>
        /// <param name="total">Connections every source that is not known may hold together.</param>
        /// <param name="knownTotal">Connections the addresses <paramref name="isKnown"/> names may hold together.</param>
        /// <param name="isKnown">Whether an address (<see cref="RemoteIp.Text"/> form) is a known validator's or caster's.</param>
        /// <param name="closing">Connections that may be closing at once after giving their place up, of each kind of source.</param>
        internal P2PConnectionLimits(int perSource, int perIPv6Site, int total, int knownTotal, Func<string, bool>? isKnown = null, int closing = Closing)
        {
            _closing = closing;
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
            options.Limits.MaxConcurrentUpgradedConnections = Total + KnownTotal + Closing;
            options.Limits.KeepAliveTimeout = WaitingConnectionTimeout;
            ConnectionEnd.LimitFromTheStart(options);
            options.ListenAnyIP(port, listen => listen.Use(limits.Guard));
        }

        /// <summary>
        /// The validator port's listener and limits (ValidatorService): HTTP/1.1 and HTTP/2 on <paramref name="port"/> on
        /// every interface, where a connection is admitted by <paramref name="limits"/> before anything is read from it.
        /// Kestrel's own ceilings sit above the budgets as on the P2P port.
        /// </summary>
        public static void ConfigureValidatorKestrel(KestrelServerOptions options, int port, P2PConnectionLimits limits)
        {
            options.Limits.MaxConcurrentConnections = ValidatorPortTotal + ValidatorPortKnownTotal + 2 * ValidatorPortClosing + 64;
            options.Limits.MaxConcurrentUpgradedConnections = ValidatorPortTotal + ValidatorPortKnownTotal + ValidatorPortClosing;
            ConnectionEnd.LimitFromTheStart(options);
            options.ListenAnyIP(port, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.Use(limits.Guard);
            });
        }

        /// <summary>
        /// Kestrel connection middleware: a connection its source or the port has no room for, or one from a banned
        /// address, ends here before a byte of it is read; any other holds its place until its socket is closed.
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
                try
                {
                    var end = ConnectionEnd.Begin(connection, isKnown: place.Budget == _known);
                    try { await next(end.Connection); }
                    // A negotiate's answer is a few hundred bytes. Its connection ends at once, whatever its client reads: its
                    // place may be another's already, and it would fill the room for closing connections.
                    finally { await end.FinishAsync(waitForCaller: !place.Negotiated); }
                }
                finally { Release(place); }
            };
        }

        /// <summary>
        /// A place for a connection from <paramref name="remote"/>, or null when there is none for it. The source is the
        /// host for IPv4 and the /64 network for IPv6 (one IPv6 host is handed a /64 and can use every address in it).
        /// When the total of sources that are not known is full, it is shared by provider (an IPv4 /16, an IPv6 /32) and then by
        /// network (an IPv4 /24, an IPv6 /48): a newcomer whose provider holds fewer places than the provider holding the most
        /// takes a place there, from the network holding the most in it. One whose own provider holds the most takes a place only
        /// inside it, from the network holding the most, if that holds more than its own. Where its own network holds the most,
        /// or its IPv6 site has no room, it takes one from the source holding the most there, if that holds at least two more
        /// than its own: so one host does not keep its neighbours out. The place taken is one whose connection has had
        /// <see cref="WaitingConnectionTimeout"/> and opened no hub first, then the oldest, and its connection is closed. A known
        /// validator's or caster's place is never taken, and a newcomer still needs room under its own source's limit.
        /// Where there is no room under any of these limits, a newcomer first takes the place of a connection of its own
        /// source that has had its negotiate answered. A client opens its socket on a second connection while the port may
        /// still be closing the first, so connecting takes one place, not two. That connection is not cut off: its answer may
        /// still be on its way, to this client or to another behind the same address, and it ends with it.
        /// </summary>
        internal Held? TryAdmit(IPAddress? remote, ConnectionContext? connection = null)
        {
            var address = RemoteIp.Text(remote);
            if (address == null) return null;
            var source = RemoteIp.Source(remote)!;
            var site = RemoteIp.Site(remote);
            var budget = _isKnown(address) ? _known : _others;
            var network = budget == _others ? NetworkOf(remote) : null;
            var provider = budget == _others ? ProviderOf(remote) : null;
            Held? givenUp = null;
            ConnectionContext? toClose = null;
            Held held;
            lock (_gate)
            {
                // Read under the gate CloseAll takes: a ban recorded before this is seen here, and a connection admitted
                // before it is in the list CloseAll closes.
                if (Globals.BannedIPs?.ContainsKey(address) == true) return null;
                _bySource.TryGetValue(source, out var places);
                var sourceFull = places?.Count >= _perSource;
                var siteFull = site != null && _bySite.TryGetValue(site, out var atSite) && atSite >= _perIPv6Site;
                if (sourceFull || siteFull || budget.Held >= budget.Total)
                {
                    if (budget.Closing >= _closing) return null;
                    givenUp = places?.Find(p => p.Negotiated && p.Budget == budget);
                    if (givenUp == null && !sourceFull && network != null)
                        givenUp = siteFull ? PlaceOfANeighbour(network, source) : PlaceToGiveUp(provider!, network, source);
                    if (givenUp == null) return null;
                    ReleaseLocked(givenUp);
                    if (givenUp.Connection != null)
                    {
                        givenUp.GivenUp = true;
                        budget.Closing++;
                        if (!givenUp.Negotiated) toClose = givenUp.Connection;
                    }
                }
                if (!_bySource.TryGetValue(source, out places)) _bySource[source] = places = new List<Held>();
                held = new Held { Source = source, Site = site, Address = address, Connection = connection, Budget = budget, Network = network, Provider = provider, Order = ++_admitted, Since = NowMs() };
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
            if (toClose != null) Close(toClose, "Its place was given to a newcomer.");
            return held;
        }

        /// <summary>
        /// The place a newcomer from <paramref name="itsNetwork"/>, a network of <paramref name="itsProvider"/>, takes when the
        /// total is full: of the providers holding the most places, or of its own if that is one of them, a place of the
        /// network holding the most. If that is its own network, one of a neighbour (<see cref="PlaceOfANeighbour"/>).
        /// </summary>
        private Held? PlaceToGiveUp(string itsProvider, string itsNetwork, string itsSource)
        {
            var held = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var network in _othersByNetwork.Values)
                held[network[0].Provider!] = held.GetValueOrDefault(network[0].Provider!) + network.Count;
            if (held.Count == 0) return null;
            var mostOfAProvider = held.Values.Max();
            var insideItsOwn = held.GetValueOrDefault(itsProvider) == mostOfAProvider;
            var networks = _othersByNetwork.Values
                .Where(n => insideItsOwn ? n[0].Provider == itsProvider : held[n[0].Provider!] == mostOfAProvider).ToList();
            var most = networks.Max(n => n.Count);
            if (insideItsOwn && _othersByNetwork.TryGetValue(itsNetwork, out var own) && own.Count >= most)
                return PlaceOfANeighbour(itsNetwork, itsSource);
            return FirstToGo(networks.Where(n => n.Count == most).SelectMany(n => n));
        }

        /// <summary>
        /// A place of the source holding the most in <paramref name="network"/>, if it holds at least two more than
        /// <paramref name="itsSource"/>: that evens the two out. With one more they would only take turns.
        /// </summary>
        private Held? PlaceOfANeighbour(string network, string itsSource)
        {
            if (!_othersByNetwork.TryGetValue(network, out var places)) return null;
            var most = places.GroupBy(p => p.Source).Max(p => p.Count());
            return most < places.Count(p => p.Source == itsSource) + 2 ? null
                : FirstToGo(places.GroupBy(p => p.Source).Where(p => p.Count() == most).SelectMany(p => p));
        }

        /// <summary>
        /// Of these places the one whose connection has had <see cref="WaitingConnectionTimeout"/> and opened no hub first,
        /// then the oldest. A connection still within that time is not taken ahead of an open hub: it may be a client that is
        /// just connecting. One whose address has become a known validator's or caster's since it came is passed over.
        /// </summary>
        private Held? FirstToGo(IEnumerable<Held> places)
        {
            var now = NowMs();
            bool OpenedNone(Held place) => !place.HubOpened && now - place.Since >= WaitingConnectionTimeout.TotalMilliseconds;
            return places.OrderBy(p => OpenedNone(p) ? 0 : 1).ThenBy(p => p.Order).FirstOrDefault(p => !_isKnown(p.Address!));
        }

        /// <summary>A place's connection has ended: the place is free, or, given up before, no longer closing.</summary>
        internal void Release(Held place)
        {
            lock (_gate)
            {
                if (!place.GivenUp) { ReleaseLocked(place); return; }
                place.GivenUp = false;
                ((Budget)place.Budget!).Closing--;
            }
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

        /// <summary>Marks a connection's place as one that ends with the negotiate being answered: its source's next connection may take it.</summary>
        internal void NegotiatedOn(Held place)
        {
            lock (_gate) place.Negotiated = true;
        }

        /// <summary>Tests only: the places held by sources that are not known, by network.</summary>
        internal Dictionary<string, int> OthersByNetwork()
        {
            lock (_gate) return _othersByNetwork.ToDictionary(e => e.Key, e => e.Value.Count, StringComparer.Ordinal);
        }

        /// <summary>Tests only: the places held by sources that are not known, by source.</summary>
        internal Dictionary<string, int> OthersBySource()
        {
            lock (_gate) return _othersByNetwork.Values.SelectMany(p => p).GroupBy(p => p.Source).ToDictionary(p => p.Key, p => p.Count(), StringComparer.Ordinal);
        }

        /// <summary>Tests only: the network of a source as <see cref="OthersBySource"/> names it, while it holds a place.</summary>
        internal string? NetworkOfSource(string source)
        {
            lock (_gate) return _bySource.TryGetValue(source, out var places) ? places[0].Network : null;
        }

        /// <summary>Tests only: whether <paramref name="place"/> is still held (not given back, nor given up to a newcomer).</summary>
        internal bool IsHeld(Held place)
        {
            lock (_gate) return _bySource.TryGetValue(place.Source, out var places) && places.Contains(place);
        }

        /// <summary>Tests only: connections that gave their place up and have not ended.</summary>
        internal int ClosingCount()
        {
            lock (_gate) return _others.Closing + _known.Closing;
        }

        /// <summary>Tests only: the places <paramref name="remote"/>'s source holds, the oldest first.</summary>
        internal IReadOnlyList<Held> PlacesOf(IPAddress remote)
        {
            lock (_gate) return _bySource.TryGetValue(RemoteIp.Source(remote)!, out var places) ? places.ToList() : new List<Held>();
        }

        /// <summary>The network a source that is not known shares the total by: an IPv4 /24, an IPv6 /48.</summary>
        internal static string? NetworkOf(IPAddress? remote) => RemoteIp.Group(remote, v4Bits: ShareV4Bits, v6Bits: ShareV6Bits);

        /// <summary>The provider a source that is not known shares the total by first: an IPv4 /16, an IPv6 /32.</summary>
        internal static string? ProviderOf(IPAddress? remote) => RemoteIp.Group(remote, v4Bits: ProviderV4Bits, v6Bits: ProviderV6Bits);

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
            try { ConnectionEnd.CutOff(connection, new ConnectionAbortedException(why)); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Closing a connection failed ({why}): {ex.Message}", "P2PConnectionLimits.Close()"); }
        }
    }
}
