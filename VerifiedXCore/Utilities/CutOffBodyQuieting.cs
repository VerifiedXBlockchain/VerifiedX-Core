using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using VerifiedXCore.Services;

namespace VerifiedXCore
{
    /// <summary>
    /// A request whose body is malformed or ends before its Content-Length is the client's doing (Kestrel throws
    /// BadHttpRequestException). Placed right after UseExceptionHandler, this ends such a request with its status (400, or
    /// 413 for a body over the host's limit) and without the error-and-stack-trace log entry the exception handler writes,
    /// so a sender cannot flood the console. One line a minute says how many there were. Every other exception still
    /// reaches the exception handler and is logged.
    /// An address that sends <see cref="BanAfter"/> of them within a minute is banned (BanService.BanPeer, which never bans
    /// a caster or a known validator), and a banned address's request is dropped before its body is read. Requests from
    /// this machine are never counted.
    /// </summary>
    public static class CutOffBodyQuieting
    {
        public const int BanAfter = 10;

        /// <summary>The window bad requests are counted in; tests shorten it.</summary>
        internal static long WindowMilliseconds = 60_000;

        private static long _count;
        private static long _windowStart = Environment.TickCount64;
        private static readonly ConcurrentDictionary<string, int> _byAddress = new();

        /// <summary>
        /// The address a request is judged by: null for one from this machine, or before startup has loaded the ban list.
        /// </summary>
        private static string? JudgedAddress(HttpContext context)
        {
            var remote = context.Connection.RemoteIpAddress;
            return remote == null || Globals.BannedIPs == null || IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote)
                ? null
                : remote.ToString().Replace("::ffff:", "");
        }

        /// <summary>Whether the request comes from a banned address; such a request is dropped before its body is read.</summary>
        internal static bool FromABannedAddress(HttpContext context) =>
            JudgedAddress(context) is { } address && Globals.BannedIPs!.ContainsKey(address);

        /// <summary>
        /// Drops a banned address's request before anything reads it. Every server pipeline has it: the four that use
        /// <see cref="UseQuietCutOffBodies"/> have it there, and the FROST server, which handles bodies its own way, uses
        /// this alone.
        /// </summary>
        public static IApplicationBuilder UseBanList(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            if (FromABannedAddress(context)) { context.Abort(); return; }
            await next();
        });

        public static IApplicationBuilder UseQuietCutOffBodies(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            var address = JudgedAddress(context);
            if (FromABannedAddress(context))
            {
                context.Abort();
                return;
            }

            try
            {
                await next();
            }
            catch (BadHttpRequestException e) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = e.StatusCode;
                // A window that has run out is closed before this request is counted, so only bad requests within one
                // window add up to a ban.
                var start = Interlocked.Read(ref _windowStart);
                var now = Environment.TickCount64;
                if (now - start >= WindowMilliseconds && Interlocked.CompareExchange(ref _windowStart, now, start) == start)
                {
                    _byAddress.Clear();
                    ConsoleWriterService.Output($"{Interlocked.Exchange(ref _count, 0)} requests with bad or cut-off bodies in the last minute.");
                }
                Interlocked.Increment(ref _count);
                if (address != null && _byAddress.AddOrUpdate(address, 1, (_, n) => n + 1) == BanAfter)
                    BanService.BanPeer(address, $"{BanAfter} requests with bad or cut-off bodies within a minute.", "CutOffBodyQuieting");
            }
        });
    }
}
