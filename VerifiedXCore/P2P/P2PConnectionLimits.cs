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
        /// The limits the running validator port enforces. A known validator's or caster's banned address is still
        /// admitted there: the validator hub lifts such a ban when the address connects (P2PValidatorServer).
        /// </summary>
        public static readonly P2PConnectionLimits ValidatorPort = new(PerSource, PerIPv6Site, ValidatorPortTotal, ValidatorPortKnownTotal,
            IsKnownValidatorOrCaster, admitsBannedKnown: true);

        private readonly int _perSource;
        private readonly int _perIPv6Site;
        private readonly Budget _others;
        private readonly Budget _known;
        private readonly Func<string, bool> _isKnown;
        private readonly bool _admitsBannedKnown;
        private readonly object _gate = new();
        private readonly Dictionary<string, List<Held>> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _bySite = new(StringComparer.Ordinal);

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
        }

        /// <param name="perSource">Connections one source may hold.</param>
        /// <param name="perIPv6Site">Connections the sources of one IPv6 /48 may hold together.</param>
        /// <param name="total">Connections every source that is not known may hold together.</param>
        /// <param name="knownTotal">Connections the addresses <paramref name="isKnown"/> names may hold together.</param>
        /// <param name="isKnown">Whether an address (<see cref="RemoteIp.Text"/> form) is a known validator's or caster's.</param>
        /// <param name="admitsBannedKnown">Whether a banned address that <paramref name="isKnown"/> names is still admitted.</param>
        internal P2PConnectionLimits(int perSource, int perIPv6Site, int total, int knownTotal, Func<string, bool>? isKnown = null, bool admitsBannedKnown = false)
        {
            _admitsBannedKnown = admitsBannedKnown;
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
                // A hub connection negotiated over this connection holds a place of these limits until its socket opens.
                connection.Items[typeof(P2PConnectionLimits)] = this;
                try { await next(connection); }
                finally { Release(place); }
            };
        }

        /// <summary>
        /// A place for a connection from <paramref name="remote"/>, or null when there is none for it. The source is the
        /// host for IPv4 and the /64 network for IPv6 (one IPv6 host is handed a /64 and can use every address in it).
        /// </summary>
        internal Held? TryAdmit(IPAddress? remote, ConnectionContext? connection = null)
        {
            var address = RemoteIp.Text(remote);
            if (address == null) return null;
            var source = RemoteIp.Group(remote, v4Bits: 32, v6Bits: 64)!;
            var site = remote!.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !remote.IsIPv4MappedToIPv6
                ? RemoteIp.Group(remote, v6Bits: 48) : null;
            var known = _isKnown(address);
            var budget = known ? _known : _others;
            lock (_gate)
            {
                // Read under the gate CloseAll takes: a ban recorded before this is seen here, and a connection admitted
                // before it is in the list CloseAll closes.
                if (Globals.BannedIPs?.ContainsKey(address) == true && !(known && _admitsBannedKnown)) return null;
                if (budget.Held >= budget.Total) return null;
                _bySource.TryGetValue(source, out var places);
                if (places?.Count >= _perSource) return null;
                if (site != null && _bySite.TryGetValue(site, out var atSite) && atSite >= _perIPv6Site) return null;
                if (places == null) _bySource[source] = places = new List<Held>();
                var held = new Held { Source = source, Site = site, Address = address, Connection = connection, Budget = budget };
                places.Add(held);
                if (site != null) _bySite[site] = _bySite.TryGetValue(site, out var n) ? n + 1 : 1;
                budget.Held++;
                return held;
            }
        }

        internal void Release(Held place)
        {
            lock (_gate)
            {
                if (!_bySource.TryGetValue(place.Source, out var places) || !places.Remove(place)) return;
                if (places.Count == 0) _bySource.Remove(place.Source);
                if (place.Site != null && _bySite.TryGetValue(place.Site, out var atSite))
                {
                    if (atSite <= 1) _bySite.Remove(place.Site);
                    else _bySite[place.Site] = atSite - 1;
                }
                ((Budget)place.Budget!).Held--;
            }
        }

        /// <summary>Connections held now: from every source, or from the one <paramref name="remote"/> counts against.</summary>
        internal int HeldCount(IPAddress? remote = null)
        {
            lock (_gate)
            {
                if (remote == null) return _others.Held + _known.Held;
                return _bySource.TryGetValue(RemoteIp.Group(remote, v4Bits: 32, v6Bits: 64)!, out var places) ? places.Count : 0;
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
            foreach (var connection in closing)
            {
                try { connection.Abort(new ConnectionAbortedException("The address was banned.")); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Closing a banned address's connection failed: {ex.Message}", "P2PConnectionLimits.CloseAll()"); }
            }
        }
    }
}
