using System.Collections.Concurrent;
using System.Net;
using LiteDB;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The address this node last saw each key holder at, kept in its own database. A holder that has stopped validating
    /// still has to sign for its keys while they hold coins, but it leaves the active set, and the in-memory list of
    /// validators drops it within hours: leaders then had no address to ask it at, and a replaced key whose holders had
    /// mostly exited could not be signed for. Active holders are noted every few minutes and whenever they are asked to
    /// sign; past the cap, holders of keys that hold coins are kept longest. Local to the node:
    /// nothing on chain reads it.
    /// A holder that no longer validates may move, and a node that started after it left never saw it: such a holder
    /// says where it is itself. It signs its address and the time with its holder key and sends that to the active
    /// validators, which keep it and hand it on to whoever asks (<see cref="KeepFoundAsync"/>). The holder's own word
    /// is believed for where to ask it, and for nothing else: what it is asked to sign is checked as before.
    /// </summary>
    public static class FrostHolderEndpoints
    {
        public const string Collection = "rsrv_frost_holder_endpoints";
        /// <summary>
        /// Entries kept at most. Past it the oldest are dropped: first those of addresses that hold no share of a recorded
        /// key, then those whose keys hold no coins, then the rest.
        /// </summary>
        public static int MaxKept { get; internal set; } = 5_000;

        public sealed class Endpoint
        {
            [BsonId] public string Address { get; set; } = "";
            public string IPAddress { get; set; } = "";
            public DateTime SeenAtUtc { get; set; }
            /// <summary>When the holder signed this address itself (unix seconds); 0 for one read from the registry.</summary>
            public long AnnouncedAt { get; set; }
            /// <summary>The holder's signature over <see cref="Message"/>; empty for an address read from the registry.</summary>
            public string Signature { get; set; } = "";
        }

        private static ILiteCollection<Endpoint>? Rows() => DbContext.DB_vBTC?.GetCollection<Endpoint>(Collection);

        /// <summary>
        /// Every holder's address kept here, with whether the holder signed it itself: its own newest word, or the address
        /// it was noted at while it validated. At most <see cref="MaxKept"/>, and only of holders of recorded keys.
        /// </summary>
        internal static List<(string Holder, string IPAddress, bool Signed)> KeptAddresses() =>
            Rows()?.FindAll().Select(e => (e.Address, e.IPAddress, e.AnnouncedAt > 0)).ToList() ?? new List<(string, string, bool)>();

        /// <summary>
        /// Notes where these validators are now (an active validator's own registered address). A row is written only when
        /// it is new, its address changed, or it was last written an hour ago or more.
        /// </summary>
        public static void Note(IEnumerable<VBTCValidator> seen)
        {
            var rows = Rows();
            if (rows == null) return;
            var now = DateTime.UtcNow;
            foreach (var v in seen)
            {
                if (string.IsNullOrEmpty(v.ValidatorAddress) || string.IsNullOrEmpty(v.IPAddress)) continue;
                var known = rows.FindById(v.ValidatorAddress);
                if (known != null && known.IPAddress == v.IPAddress && now - known.SeenAtUtc < TimeSpan.FromHours(1)) continue;
                rows.Upsert(new Endpoint { Address = v.ValidatorAddress, IPAddress = v.IPAddress, SeenAtUtc = now });
            }
            TrimToCap(rows);
        }

        private static void TrimToCap(ILiteCollection<Endpoint> rows)
        {
            var over = rows.Count() - MaxKept;
            if (over <= 0) return;
            // Kept first: holders of a key that still holds coins, then holders of any recorded key; the oldest go first
            // within each. The table never stays above the cap.
            var live = FrostHolderIdentity.LiveHolders();
            var holders = FrostHolderIdentity.RecordedHolders();
            foreach (var stale in rows.FindAll().OrderBy(e => live.Contains(e.Address) ? 2 : holders.Contains(e.Address) ? 1 : 0).ThenBy(e => e.SeenAtUtc).Take(over).ToList())
                rows.Delete(stale.Address);
        }

        private static DateTime _notedActiveAt = DateTime.MinValue;
        /// <summary>How often <see cref="NoteActiveHolders"/> reads the active set.</summary>
        internal static TimeSpan NoteActiveEvery = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Notes every active validator that holds a share of a recorded vault key, at most once per
        /// <see cref="NoteActiveEvery"/>: a holder's address is known before it exits, whether or not anything was signed
        /// with its key while it was active. Called by the signer loop of every validator and holder.
        /// </summary>
        public static void NoteActiveHolders()
        {
            if (DateTime.UtcNow - _notedActiveAt < NoteActiveEvery) return;
            _notedActiveAt = DateTime.UtcNow;
            var holders = FrostHolderIdentity.RecordedHolders();
            if (holders.Count == 0) return;
            Note(VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators().Where(v => holders.Contains(v.ValidatorAddress)));
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetNotedAtForTests() => _notedActiveAt = DateTime.MinValue;

        /// <summary>
        /// Where to ask each of <paramref name="holders"/> that is not in <paramref name="active"/>: the address the
        /// in-memory validator list still has for it, otherwise the one last noted here, or for a seat the one it keeps on chain.
        /// </summary>
        public static List<VBTCValidator> OfInactive(IEnumerable<string> holders, IReadOnlyCollection<VBTCValidator> active)
        {
            var found = new List<VBTCValidator>();
            var rows = Rows();
            foreach (var holder in holders.Where(a => active.All(r => r.ValidatorAddress != a)).OrderBy(a => a, StringComparer.Ordinal))
            {
                // Where the holder itself said it is comes first: it is said after the holder left, and the node list
                // still holds where it validated.
                var row = rows?.FindById(holder);
                var ip = row is { AnnouncedAt: > 0 } ? row.IPAddress
                    : Globals.NetworkValidators.TryGetValue(holder, out var known) && !string.IsNullOrEmpty(known.IPAddress)
                    ? known.IPAddress
                    : row?.IPAddress ?? VerifiedXCore.Services.ValidatorSeats.Row(holder)?.LastIPAddress;
                if (!string.IsNullOrEmpty(ip))
                    found.Add(new VBTCValidator { ValidatorAddress = holder, IPAddress = ip, IsActive = true });
            }
            return found;
        }
        #region Where a holder that no longer validates says it is

        /// <summary>What a holder signs: its address as a key holder, the network address it is asked at, and when it said so.</summary>
        public static string Message(string address, string ipAddress, long timestamp) => $"VFX-HOLDER-ADDRESS|{address}|{ipAddress}|{timestamp}";

        /// <summary>How often a holder says where it is, and how often a node asks for a holder it has no recent word of.</summary>
        internal static TimeSpan AnnounceEvery = TimeSpan.FromMinutes(10);
        /// <summary>
        /// How far from this node's clock the time in a holder's own request may be (seconds): a recorded one cannot be
        /// sent again later from the address it names. The holder signs a new one every <see cref="AnnounceEvery"/>.
        /// </summary>
        public const long FreshSeconds = 300;
        /// <summary>Active validators asked where a holder is, picked anew each time.</summary>
        public const int LookUpPeers = 8;
        /// <summary>Holders asked for at once: with <see cref="LookUpPeers"/>, at most 32 requests open, one to a validator for each.</summary>
        public const int LookUpsAtOnce = 4;
        /// <summary>The longest a text of these requests is: an address or a network address, and a signature.</summary>
        private const int NameChars = FrostRequestBodyLimits.NameBytes, SignatureChars = FrostRequestBodyLimits.SignatureBytes;

        private static readonly object TakeGate = new();

        /// <summary>
        /// Why a holder's word is not checked once its source has had its signatures of the minute checked
        /// (<see cref="VerifiedXCore.Bitcoin.Attestation.BtcReportSignatureBudget.ChecksPerSourceAMinute"/>), or every caller
        /// not at the address held for the holder named has had theirs
        /// (<see cref="VerifiedXCore.Bitcoin.Attestation.BtcReportSignatureBudget.ChecksAMinuteFromOthers"/>). The route
        /// takes no caller check, so without it one host could keep a validator's cores busy checking junk, and many hosts
        /// as many times more. A holder has one signature checked by each validator every <see cref="AnnounceEvery"/>, and
        /// one more after a restart; it is asked at its address on one port, so one address is one holder's.
        /// </summary>
        public const string NoBudgetReason = "too many signatures to check from this source; send it again later";

        /// <summary>
        /// A network address as it is kept and signed: one a validator may register (a public IPv4 address, the only kind
        /// a ceremony asks a signer at), in its plain form.
        /// </summary>
        private static bool IsPlainAddress(string? text) =>
            !string.IsNullOrEmpty(text) && InputValidationHelper.ValidateValidatorIPAddress(text, out _)
            && IPAddress.TryParse(text, out var ip) && RemoteIp.Text(ip) == text;

        /// <summary>
        /// Keeps where a holder says it is, or says why not (null when kept). Only a holder of a recorded vault key is
        /// kept, only under its own signature, and only its newest word. With <paramref name="arrivedFrom"/> (the holder's
        /// own request) the address it names is the one the request came from, and its time is now: nobody is pointed
        /// at a machine that did not ask for it. Handed on by another node (null), the signature alone decides.
        /// <paramref name="mayCheck"/>, when given, is asked just before the signature would be checked, and a false
        /// answer refuses it unchecked (a caller's budget).
        /// </summary>
        public static string? Take(string? address, string? ipAddress, long timestamp, string? signature, string? arrivedFrom, Func<bool>? mayCheck = null,
            Action<bool>? checkedAs = null)
        {
            var rows = Rows();
            if (rows == null) return "the store is not open";
            if (string.IsNullOrEmpty(address) || address.Length > NameChars || string.IsNullOrEmpty(signature) || signature.Length > SignatureChars)
                return "an address and a signature are required";
            if (!IsPlainAddress(ipAddress)) return "the network address is not one a holder can be asked at";
            if (!FrostHolderIdentity.RecordedHolders().Contains(address)) return "the address holds no share of a recorded vault key";
            var now = TimeUtil.GetTime();
            if (timestamp > now + FreshSeconds) return "the time is ahead of this node's clock";
            if (arrivedFrom != null)
            {
                if (now - timestamp > FreshSeconds) return "the time is too long ago";
                if (!string.Equals(arrivedFrom, ipAddress, StringComparison.Ordinal)) return "the request came from another address";
            }
            if (rows.FindById(address) is { } known && known.AnnouncedAt >= timestamp) return "a word as new is held";
            if (mayCheck != null && !mayCheck()) return NoBudgetReason;
            var verified = VerifiedXCore.Services.SignatureService.VerifySignature(address, Message(address, ipAddress!, timestamp), signature);
            checkedAs?.Invoke(verified);
            if (!verified) return "the signature is not the holder's";
            lock (TakeGate)
            {
                if (rows.FindById(address) is { } newer && newer.AnnouncedAt >= timestamp) return "a word as new is held";
                rows.Upsert(new Endpoint { Address = address, IPAddress = ipAddress!, SeenAtUtc = DateTime.UtcNow, AnnouncedAt = timestamp, Signature = signature });
            }
            TrimToCap(rows);
            return null;
        }

        /// <summary>
        /// POST /frost/holder/address?address=&amp;ip=&amp;timestamp=&amp;signature=: a holder says where it is. The answer names
        /// the address the request came from, so a holder that does not know its own learns it and signs that.
        /// </summary>
        public static async Task HandleAnnounceAsync(HttpContext context)
        {
            var query = context.Request.Query;
            var from = RemoteIp.Text(context.Connection.RemoteIpAddress);
            string? address = query["address"], ip = query["ip"];
            string? refusal;
            if (!IsPlainAddress(from)) refusal = "the request did not come from an address a holder can be asked at";
            else if (string.IsNullOrEmpty(address) || address.Length > NameChars || !FrostHolderIdentity.RecordedHolders().Contains(address))
                refusal = "the address holds no share of a recorded vault key";
            else if (!string.Equals(ip, from, StringComparison.Ordinal))
            {
                // Not kept, and not an error: the holder signs the address named here and asks again.
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Sign the address this request came from.", SeenAt = from }));
                return;
            }
            else
            {
                VerifiedXCore.Bitcoin.Attestation.BtcReportSignatureBudget.HolderWordCheck? taken = null;
                refusal = Take(address, ip, long.TryParse(query["timestamp"], out var at) ? at : 0, query["signature"], from,
                    mayCheck: () => (taken = VerifiedXCore.Bitcoin.Attestation.BtcReportSignatureBudget.TryTakeForHolderWord(context, address, Rows()?.FindById(address)?.IPAddress)) != null,
                    checkedAs: verified => taken?.Settle(verified));
            }
            context.Response.StatusCode = refusal == null ? StatusCodes.Status200OK
                : refusal == NoBudgetReason ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync(JsonConvert.SerializeObject(refusal == null
                ? new { Success = true, Message = "", SeenAt = from }
                : new { Success = false, Message = "Not kept: " + refusal + ".", SeenAt = (string?)null }));
        }

        /// <summary>GET /frost/holder/address/{address}: where the holder last said it is, under its own signature, for the asker to check.</summary>
        public static async Task HandleWhereAsync(HttpContext context)
        {
            var address = context.Request.RouteValues["address"]?.ToString();
            var row = string.IsNullOrEmpty(address) || address.Length > NameChars ? null : Rows()?.FindById(address);
            if (row == null || row.AnnouncedAt <= 0)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "No word of that holder is held." }));
                return;
            }
            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, row.Address, row.IPAddress, Timestamp = row.AnnouncedAt, row.Signature }));
        }

        private static string Url(VBTCValidator peer, string route) => $"http://{peer.IPAddress.Replace("::ffff:", "")}:{Globals.FrostValidatorPort}{route}";

        private static DateTime _keptFoundAt = DateTime.MinValue;
        private static string? _myAddress;
        private static readonly ConcurrentDictionary<string, DateTime> AskedFor = new(StringComparer.Ordinal);

        private static int _keepingFound;
        /// <summary>The pass started last by <see cref="KeepFound"/>, for tests to wait on.</summary>
        internal static Task KeepingFound { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// Starts <see cref="KeepFoundAsync"/> apart from its caller, one pass at a time. Called by the signer loop of
        /// every validator and holder, which never waits for it: validators that do not answer cost this pass their
        /// deadlines, and nothing that is signed.
        /// </summary>
        public static void KeepFound(string me)
        {
            if (DateTime.UtcNow - _keptFoundAt < AnnounceEvery) return;
            if (Interlocked.CompareExchange(ref _keepingFound, 1, 0) != 0) return;
            KeepingFound = Task.Run(async () =>
            {
                try { await KeepFoundAsync(me); }
                finally { Interlocked.Exchange(ref _keepingFound, 0); }
            });
            SafeTask.Forget(KeepingFound, "FrostHolderEndpoints.KeepFound");
        }

        /// <summary>
        /// At most once per <see cref="AnnounceEvery"/>: this node, when it holds shares and no longer validates, says where
        /// it is to every active validator, and it asks a few of them where the other holders that left said they are.
        /// A failure is logged and ends the pass.
        /// </summary>
        internal static async Task KeepFoundAsync(string me)
        {
            if (DateTime.UtcNow - _keptFoundAt < AnnounceEvery) return;
            try
            {
                var peers = UnlistedSeats.WithListed()
                    .Where(v => v.ValidatorAddress != me && !string.IsNullOrEmpty(v.IPAddress)).ToList();
                if (peers.Count == 0) return;   // not synced, or alone: asked again on the next pass
                _keptFoundAt = DateTime.UtcNow;
                if (string.IsNullOrEmpty(Globals.ValidatorAddress)) await AnnounceAsync(me, peers);
                await LookUpAsync(FrostHolderIdentity.LiveHolders().Where(h => h != me), peers);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Keeping the key holders' addresses failed: {ex.Message}", "FrostHolderEndpoints.KeepFoundAsync"); }
        }

        /// <summary>
        /// Says where this holder is to <paramref name="peers"/>; returns how many kept it. The address signed is the one
        /// most of them see its requests come from: when that is not the one just signed, it is signed and sent once more.
        /// What a validator kept this node keeps too, by the same checks: when it leads, it is asked for its own share
        /// like every other holder, at the address held here. Only a node that holds a share filed under the address says
        /// so: another node running a wallet with the same address, but without the share, would draw the signing
        /// requests away from the node that can answer them.
        /// </summary>
        internal static async Task<int> AnnounceAsync(string me, List<VBTCValidator> peers)
        {
            if (!FrostHolderIdentity.RecordedHolders().Contains(me)) return 0;
            if (!FrostHolderIdentity.FiledAddresses().Contains(me, StringComparer.Ordinal)) return 0;
            for (var attempt = 0; ; attempt++)
            {
                var ip = _myAddress ?? "";
                var timestamp = TimeUtil.GetTime();
                var signature = "";
                if (ip.Length > 0)
                {
                    // As the holder: it has no validator address to sign with. A locked wallet signs nothing.
                    try { signature = VerifiedXCore.Services.SignatureService.AddressSignature(me, Message(me, ip, timestamp)); } catch { signature = "ERROR"; }
                    if (string.IsNullOrEmpty(signature) || signature == "ERROR")
                    {
                        ErrorLogUtility.LogError("This key holder could not sign where it is (is the wallet locked?); the validators keep its last address.", "FrostHolderEndpoints.AnnounceAsync");
                        return 0;
                    }
                }
                var route = $"/frost/holder/address?address={Uri.EscapeDataString(me)}&ip={Uri.EscapeDataString(ip)}&timestamp={timestamp}&signature={Uri.EscapeDataString(signature)}";
                var answers = await PeerAsk.AskAsync(peers, async (peer, ct) =>
                {
                    // Asked again on "too many" (429) and "busy" (503), as a ceremony's posts are (FrostMPCService.SendRetryingBusy):
                    // a validator's count of checks full a moment is no answer about this holder.
                    // The reply is read here within NodeHttp.MaxPeerReplyBytes, as it arrives: never held whole first.
                    using var client = FrostPeerHttp.ForShortRequests(System.Threading.Timeout.InfiniteTimeSpan, NodeHttp.MaxPeerReplyBytes);
                    using var response = await VerifiedXCore.Bitcoin.Services.FrostMPCService.SendRetryingBusy(client,
                        () => new HttpRequestMessage(HttpMethod.Post, Url(peer, route)) { Content = new StringContent("", System.Text.Encoding.UTF8, "application/json") }, cancel: ct,
                        completion: HttpCompletionOption.ResponseHeadersRead);
                    var text = response.IsSuccessStatusCode ? await VerifiedXCore.Bitcoin.Attestation.Net.BtcValidatorSource.ReadBoundedAsync(response.Content, NodeHttp.MaxPeerReplyBytes, ct) : null;
                    if (text == null) return (Kept: false, SeenAt: "");
                    var answer = BoundedJson.Parse(text, FrostRequestBodyLimits.SmallShape);
                    return (Kept: answer["Success"]?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean && (bool)answer["Success"]!, SeenAt: BoundedJson.TextOf(answer["SeenAt"], NameChars) ?? "");
                }, a => a.Kept, enough: peers.Count, perPeer: NodeHttp.PeerReplyTimeout, grace: TimeSpan.Zero);
                var seen = answers.Values.Where(a => IsPlainAddress(a.SeenAt)).GroupBy(a => a.SeenAt, StringComparer.Ordinal).OrderByDescending(g => g.Count()).FirstOrDefault();
                if (attempt > 0 || seen == null || seen.Key == ip || seen.Count() * 2 <= answers.Count)
                {
                    var kept = answers.Values.Count(a => a.Kept);
                    if (kept > 0) Take(me, ip, timestamp, signature, arrivedFrom: ip);
                    return kept;
                }
                _myAddress = seen.Key;
            }
        }

        /// <summary>
        /// Asks up to <see cref="LookUpPeers"/> of <paramref name="peers"/> where each of <paramref name="holders"/> that
        /// is not among them said it is, when this node has no word of it from the last two rounds, and keeps what checks
        /// out (<see cref="Take"/>). A node that started after a holder left, or that validators do not send to, finds it so.
        /// One of <see cref="UnlistedSeats"/> is asked for though it is among them: it may be one that stopped validating and moved.
        /// What such a seat said before its last sign of life on chain is not kept: it validated again since, and may be elsewhere.
        /// <see cref="LookUpsAtOnce"/> holders are asked for side by side: one whose validators do not answer holds up
        /// only its own place.
        /// </summary>
        internal static async Task LookUpAsync(IEnumerable<string> holders, List<VBTCValidator> peers)
        {
            var rows = Rows();
            if (rows == null || peers.Count == 0) return;
            var now = DateTime.UtcNow;
            var unlisted = UnlistedSeats.At(Globals.LastBlock?.Height ?? -1);
            var wanted = holders.Where(h => unlisted.ContainsKey(h) || peers.All(p => p.ValidatorAddress != h))
                .Where(h => !AskedFor.TryGetValue(h, out var at) || now - at >= AnnounceEvery)
                .Where(h => !(rows.FindById(h) is { AnnouncedAt: > 0 } known && now - known.SeenAtUtc.ToUniversalTime() < AnnounceEvery + AnnounceEvery))
                .Distinct(StringComparer.Ordinal).ToList();
            if (wanted.Count == 0) return;
            bool SinceItValidated(string holder, long said) => !unlisted.TryGetValue(holder, out var seat)
                || said > (BlockchainData.GetBlockByHeight(seat.LastHeartbeatBlock)?.Timestamp ?? 0);
            var asked = peers.OrderBy(_ => Random.Shared.Next()).Take(LookUpPeers).ToList();
            using var places = new SemaphoreSlim(LookUpsAtOnce);
            await Task.WhenAll(wanted.Select(async holder =>
            {
                await places.WaitAsync();
                try
                {
                    AskedFor[holder] = DateTime.UtcNow;
                    await PeerAsk.AskAsync(asked, async (peer, ct) =>
                    {
                        var text = await NodeHttp.GetForShortReplyAsync(Url(peer, "/frost/holder/address/" + Uri.EscapeDataString(holder)), ct);
                        if (text == null) return false;
                        var answer = BoundedJson.Parse(text, FrostRequestBodyLimits.SmallShape);
                        return string.Equals(BoundedJson.TextOf(answer["Address"], NameChars), holder, StringComparison.Ordinal)
                            && (long?)answer["Timestamp"] is { } said && SinceItValidated(holder, said)
                            && Take(holder, BoundedJson.TextOf(answer["IPAddress"], NameChars), said, BoundedJson.TextOf(answer["Signature"], SignatureChars), arrivedFrom: null) == null;
                    }, kept => kept, enough: 1, perPeer: NodeHttp.PeerReplyTimeout, grace: TimeSpan.FromSeconds(1));
                }
                catch (Exception ex) { ErrorLogUtility.LogError($"Asking where holder {holder} is failed: {ex.Message}", "FrostHolderEndpoints.LookUpAsync"); }
                finally { places.Release(); }
            }));
        }

        /// <summary>Tests only: forgets when this node last announced and asked, and the address it learnt for itself.</summary>
        internal static void ForgetFoundForTests() { _keptFoundAt = DateTime.MinValue; _myAddress = null; AskedFor.Clear(); }

        #endregion
    }
}
