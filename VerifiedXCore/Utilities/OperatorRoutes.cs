using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Marks a route as the node operator's own: clearing signing records, rebuilding a store, recovering a key, a
    /// signature given on the operator's word. The mark is what guards the route. A host that maps marked routes runs
    /// <see cref="OperatorRoutes.UseOperatorRoutes"/> after routing, and that answers 403 unless the request is the
    /// operator's (<see cref="OperatorRoutes.Refusal"/>). A route does not test its caller's address itself: each route
    /// that did tested the connection only, which a web page open on the machine passes as well, and so does a program
    /// run by any other user of the machine.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class OperatorRouteAttribute : Attribute { }

    /// <summary>
    /// Marks a route that is given a private key, seed, recovery phrase or restore code: it answers a program on the node's own
    /// machine only, whatever else the node asks of its callers (an API token, a password). Someone at another machine signs
    /// there and sends the finished transaction, so no key crosses a network. Guarded where the operator's routes are.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ThisMachineOnlyAttribute : Attribute { }

    public static class OperatorRoutes
    {
        public const string NotThisMachine = "Operator endpoint — localhost only.";

        /// <summary>The request header that carries this node's operator token.</summary>
        public const string TokenHeader = "X-Operator-Token";

        /// <summary>The file, in the node's config folder, that holds its operator token.</summary>
        public const string TokenFileName = "operator.token";

        private static readonly object TokenLock = new();
        private static string? _token;
        private static string? _tokenPath;

        /// <summary>Where this node keeps its operator token.</summary>
        public static string TokenPath => Path.Combine(GetPathUtility.GetConfigPath(), TokenFileName);

        /// <summary>
        /// This node's operator token: 32 random bytes in hex, made once and kept in <see cref="TokenPath"/>, a file only
        /// the node's own user can read. A request for an operator route carries it, which shows the caller can read that
        /// file. Null when the file can be neither read nor written: every operator route then refuses.
        /// </summary>
        internal static string? Token
        {
            get
            {
                lock (TokenLock)
                {
                    var path = TokenPath;
                    if (_token == null || !string.Equals(_tokenPath, path, StringComparison.Ordinal))
                    {
                        _token = LoadOrCreate(path);
                        _tokenPath = path;
                    }
                    return _token;
                }
            }
        }

        /// <summary>Makes the token at node start, so the operator finds the file before the first request needs it. Returns its path, or null.</summary>
        public static string? EnsureToken() => Token == null ? null : TokenPath;

        private static bool IsToken(string text) => text.Length == 64 && text.All(Uri.IsHexDigit);

        /// <summary>The token in <paramref name="path"/>, written there first when the file is absent or holds no token.</summary>
        internal static string? LoadOrCreate(string path)
        {
            try
            {
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    if (File.Exists(path))
                    {
                        string held;
                        try { held = File.ReadAllText(path).Trim(); }
                        catch (IOException) when (attempt < 19) { Thread.Sleep(100); continue; }   // still being written by another process of this node
                        if (IsToken(held))
                        {
                            MakePrivate(path);
                            return held;
                        }
                        // Empty: another process of this node has made it and is about to write it. Anything else is not a token.
                        if (held.Length == 0 && attempt < 19) { Thread.Sleep(100); continue; }
                        File.Delete(path);
                    }
                    using var file = CreatePrivate(path);
                    if (file == null) continue;                                      // made by another process meanwhile: read it
                    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    file.Write(Encoding.ASCII.GetBytes(token));
                    return token;
                }
                return null;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The operator token could not be read or written at {path}: {ex.Message}. Operator routes refuse until it can.", "OperatorRoutes.LoadOrCreate()");
                return null;
            }
        }

        /// <summary>
        /// Creates the file private, and private before the token is written: on Windows from its first moment, elsewhere
        /// from the mode open is asked for and then set again with fchmod, which on Apple arm64 is the one that holds.
        /// Null when the file exists already.
        /// </summary>
        private static FileStream? CreatePrivate(string path)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData | FileSystemRights.Synchronize,
                        FileShare.None, 4096, FileOptions.None, PrivateRules());
                // open(2) with O_CREAT | O_EXCL and mode 0600: the process umask can only take bits away from it.
                var flags = OWrOnly | (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 0x200 | 0x800 : 0x40 | 0x80);
                var fd = Open(path, flags, 0x180);
                if (fd < 0)
                {
                    var errno = Marshal.GetLastWin32Error();
                    if (errno == EExist) return null;
                    throw new IOException($"the file could not be created (errno {errno})");
                }
                var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
                // open's mode is a variadic argument, which a P/Invoke does not pass where Apple's arm64 ABI reads one (on
                // the stack), so there the file can be made with other bits. fchmod takes the mode as an ordinary argument:
                // the file is 0600 before the token is written. A file that cannot be made so is not kept.
                if (FChmod(fd, 0x180) != 0)
                {
                    var errno = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    File.Delete(path);
                    throw new IOException($"the new file could not be made private (errno {errno})");
                }
                return new FileStream(handle, FileAccess.Write);
            }
            catch (IOException) when (File.Exists(path)) { return null; }
        }

        private const int OWrOnly = 1;
        private const int EExist = 17;

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

        [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
        private static extern int FChmod(int fd, int mode);

        [SupportedOSPlatform("windows")]
        private static FileSecurity PrivateRules()
        {
            var user = WindowsIdentity.GetCurrent().User ?? throw new IOException("this process has no Windows user");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);   // nothing inherited from the folder
            foreach (var who in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, AccessControlType.Allow));
            return security;
        }

        /// <summary>
        /// Leaves a file read at start readable and writable by the node's own user only (and, on Windows, the system and its
        /// administrators). A file another user owns cannot be changed so, and is then not taken as the token.
        /// </summary>
        internal static void MakePrivate(string path)
        {
            if (OperatingSystem.IsWindows()) MakePrivateOnWindows(path);
            else
            {
                var start = new ProcessStartInfo("chmod") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                start.ArgumentList.Add("600");
                start.ArgumentList.Add(path);
                using var chmod = Process.Start(start) ?? throw new IOException("chmod could not be started");
                if (!chmod.WaitForExit(10_000) || chmod.ExitCode != 0) throw new IOException($"chmod 600 did not succeed on {path}");
            }
        }

        [SupportedOSPlatform("windows")]
        private static void MakePrivateOnWindows(string path) => new FileInfo(path).SetAccessControl(PrivateRules());

        private static bool SameToken(string sent, string held) =>
            sent.Length == held.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sent), Encoding.ASCII.GetBytes(held));

        /// <summary>
        /// Why a request is not taken as the operator's, or null. A connection from this machine is not enough: a page
        /// open in a browser on the machine connects from it too, and so does a page whose own name resolves to it. The
        /// request must also name this machine as its Host and carry no sign of coming from another site's page
        /// (<see cref="ApiRequestGuard.GetRejection"/>, the wallet API's rule with the API never opened to the network).
        /// A command-line client on the machine sends neither Origin nor Sec-Fetch-Site and passes those.
        /// Last, the request carries this node's operator token (<see cref="Token"/>): any program on the machine can
        /// connect from it, whichever user runs it, but only the node's own user can read the token's file.
        /// </summary>
        public static string? Refusal(HttpContext context)
        {
            if (NotFromThisMachine(context) is { } notLocal) return notLocal;
            var token = Token;
            if (token == null) return $"Operator endpoint — this node could not read or write its operator token ({TokenPath}).";
            if (!SameToken(context.Request.Headers[TokenHeader].ToString(), token))
                return $"Operator endpoint — send this node's operator token in the {TokenHeader} header. It is in the file {TokenPath}, which only the node's own user can read.";
            return null;
        }

        /// <summary>
        /// Why a request is not taken for one of a program on this machine, or null: the first two parts of <see cref="Refusal"/>. Whose
        /// program it is stays open, so it opens no route of the operator's: it is for what such a request is to be served before others
        /// (ContractRequestReads), and for the routes that are given a key (<see cref="IsFromThisMachine"/>).
        /// </summary>
        internal static string? NotFromThisMachine(HttpContext context)
        {
            var remote = context.Connection.RemoteIpAddress;
            var mapped = remote != null && remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
            if (mapped == null || !IPAddress.IsLoopback(mapped)) return NotThisMachine;
            return ApiRequestGuard.GetRejection(context.Request.Host.Value, context.Request.Headers["Origin"].ToString(),
                context.Request.Headers["Sec-Fetch-Site"].ToString(), openApi: false);
        }

        /// <summary>What a proxy adds to a request it passes on: one on this machine may name this machine as its host too.</summary>
        private static readonly string[] PassedOn = { "X-Forwarded-For", "Forwarded", "X-Real-IP" };

        /// <summary>Whether a request comes from a program on this machine, and was not passed on by a proxy here for someone elsewhere.</summary>
        internal static bool IsFromThisMachine(HttpContext context) =>
            NotFromThisMachine(context) == null && !PassedOn.Any(context.Request.Headers.ContainsKey);

        public const string KeysStayHere = "This route is given a key, recovery phrase, seed or restore code, so it answers only on the machine the node runs on (at localhost or 127.0.0.1). Call it there. To send from another machine, sign on that machine and send the finished transaction.";

        /// <summary>The command an operator runs for a route of theirs, with the token read from its file.</summary>
        public static string CurlHint(string method, string url) =>
            $"curl -X {method} -H \"{TokenHeader}: <contents of {TokenPath}>\" {url}";

        /// <summary>
        /// Refuses a request for a route marked [OperatorRoute] that is not the operator's, and one for a route marked
        /// [ThisMachineOnly] that is not from this machine, before the route runs. Goes after UseRouting.
        /// </summary>
        public static IApplicationBuilder UseOperatorRoutes(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            var marks = context.GetEndpoint()?.Metadata;
            var why = marks?.GetMetadata<OperatorRouteAttribute>() != null ? Refusal(context)
                : marks?.GetMetadata<ThisMachineOnlyAttribute>() != null && !IsFromThisMachine(context) ? KeysStayHere : null;
            if (why != null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = why }));
                return;
            }
            await next();
        });

        /// <summary>Maps a GET route of the operator's.</summary>
        public static IEndpointConventionBuilder MapOperatorGet(this IEndpointRouteBuilder endpoints, string pattern, RequestDelegate handler) =>
            endpoints.MapGet(pattern, handler).WithMetadata(new OperatorRouteAttribute());

        /// <summary>Maps a POST route of the operator's.</summary>
        public static IEndpointConventionBuilder MapOperatorPost(this IEndpointRouteBuilder endpoints, string pattern, RequestDelegate handler) =>
            endpoints.MapPost(pattern, handler).WithMetadata(new OperatorRouteAttribute());
    }
}
