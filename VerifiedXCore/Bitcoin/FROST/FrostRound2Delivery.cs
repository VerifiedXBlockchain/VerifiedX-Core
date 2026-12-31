using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A Round 2 set sent as a manifest. A leader posted the whole set of Round 1 commitments to every participant, so it
    /// uploaded n copies of a set that itself grows with n (about 48·n³ bytes for a key ceremony: some 6 GB at 512
    /// participants, inside one 90-second request). Here the leader signs, for each participant, the SHA-256 of each
    /// member's commitment and carries only the commitments that participant cannot pull. The participant pulls each
    /// other commitment from the member that made it (its origin) and takes it only when it matches the signed hash; what
    /// it cannot get or what does not match it names in its answer (<see cref="NeedField"/>), and the leader sends just
    /// those. The set a participant uses is therefore the one the leader signed, as before, and an origin that withholds
    /// or answers wrongly costs only its own commitment, sent by the leader; nobody is blamed for it.
    ///
    /// A participant says it takes this form in its Round 1 answer (<see cref="CapabilityField"/>), and an origin that says
    /// so answers a read for its own commitment alone (<see cref="OwnOnlyQuery"/>); every other participant is posted the
    /// whole set as before. Node-local: the signed text carries its own tag (<see cref="ManifestTag"/>), so a signature on
    /// one form never passes for the other.
    /// </summary>
    public static class FrostRound2Delivery
    {
        /// <summary>The header that marks a Round 2 body as a manifest. Not signed itself: the signature's tag is.</summary>
        public const string FormHeader = "X-Frost-Round2-Form";
        public const string ManifestForm = "manifest";
        /// <summary>The tag of the leader's signed text for a manifest (the whole set is signed under "ROUND2").</summary>
        public const string ManifestTag = "ROUND2M";
        /// <summary>The Round 1 answer's field saying its participant takes a manifest and serves its own commitment alone.</summary>
        public const string CapabilityField = "PullsRound2";
        /// <summary>The query that asks an origin's Round 1 read for its own commitment alone.</summary>
        public const string OwnOnlyQuery = "own";
        /// <summary>The answer's field naming the members whose commitments the participant could not get or check.</summary>
        public const string NeedField = "Need";

        /// <summary>How long one origin is waited for.</summary>
        internal static TimeSpan PerOriginWait = TimeSpan.FromSeconds(10);
        /// <summary>
        /// How long all pulls together are waited for. What is not in by then is needed of the leader, so slow origins never
        /// keep a participant past the leader's request and get it counted as failing.
        /// </summary>
        internal static TimeSpan PullBudget = TimeSpan.FromSeconds(12); // inside the leader's 20 s for the manifest exchange (FrostMPCService.ManifestShareOfDkgRound2)
        /// <summary>A signing Round 2 runs inside a 20-second window: its pulls get this much in all, and each origin a part of it.</summary>
        internal static TimeSpan SigningPullBudget = TimeSpan.FromSeconds(5);
        internal static TimeSpan SigningPerOriginWait = TimeSpan.FromSeconds(3);
        /// <summary>
        /// A signing Round 2 set is small (one nonce commitment per signer), so it is posted whole until the set times its
        /// recipients passes this; past it, the round trip a pull adds is worth less than the upload it saves.
        /// </summary>
        internal static long SigningManifestThresholdBytes = 8L * 1024 * 1024;
        /// <summary>The tag of the leader's signed text for a signing Round 2 manifest (FrostDkgLeaderAuth.SigningRound2ManifestMessage).</summary>
        public const string SigningManifestTag = "SIGN-ROUND2M";
        /// <summary>Most origins read at once.</summary>
        public const int ParallelPulls = 32;
        /// <summary>
        /// The longest one commitment may be: one coefficient per participant of the largest ceremony the chain allows, each
        /// written out with its quotes and separator, and its header and proof (FrostRequestBodyLimits' own figures).
        /// </summary>
        public const int MaxCommitmentChars = FrostDkgAttestation.MaxParticipants * FrostRequestBodyLimits.CoefficientBytes + FrostRequestBodyLimits.CommitmentEntryBytes;
        /// <summary>The longest origin answer read: one commitment, escaped inside its envelope, with room for the envelope.</summary>
        public const int MaxOriginAnswerChars = 2 * MaxCommitmentChars + 4096;

        /// <summary>A manifest: a hash for every member, and the commitments carried in it.</summary>
        public sealed class Manifest
        {
            public Dictionary<string, string> Hashes { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, string> Commitments { get; } = new(StringComparer.Ordinal);
        }

        /// <summary>The shape a manifest is held to before it is read: two maps of at most one entry per participant.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape ManifestShape = new(MaxDepth: 4,
            MaxItems: Models.FrostSessionStorage.MAX_PARTICIPANTS + 16, MaxContainers: 8,
            MaxStringBytes: MaxCommitmentChars, ObjectRoot: true);

        /// <summary>The shape a participant's answer naming what it needs is held to: one entry per participant at most.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape AnswerShape = new(MaxDepth: 4,
            MaxItems: Models.FrostSessionStorage.MAX_PARTICIPANTS + 16, MaxContainers: 8, MaxStringBytes: 64 * 1024, ObjectRoot: true);

        /// <summary>The shape an origin's answer is held to: its own commitment, whole, in a small envelope.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape OriginAnswerShape = new(MaxDepth: 8, MaxItems: 64, MaxContainers: 16,
            MaxStringBytes: MaxCommitmentChars, ObjectRoot: true);

        /// <summary>The hash a manifest gives for a commitment: SHA-256 of its text, lower-case hex.</summary>
        public static string Hash(string commitment) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(commitment))).ToLowerInvariant();

        /// <summary>A manifest of <paramref name="set"/> carrying the commitments of <paramref name="carried"/>.</summary>
        public static string Build(IReadOnlyDictionary<string, string> set, IEnumerable<string> carried)
        {
            var carry = new HashSet<string>(carried, StringComparer.Ordinal);
            var hashes = new JObject();
            var commitments = new JObject();
            foreach (var (member, commitment) in set.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                hashes[member] = Hash(commitment);
                if (carry.Contains(member)) commitments[member] = commitment;
            }
            return new JObject { ["Hashes"] = hashes, ["Commitments"] = commitments }.ToString(Formatting.None);
        }

        /// <summary>Whether a Round 2 body is a manifest.</summary>
        public static bool IsManifest(IHeaderDictionary headers) =>
            string.Equals(headers[FormHeader].ToString(), ManifestForm, StringComparison.Ordinal);

        /// <summary>
        /// The manifest in <paramref name="body"/>, or why it is refused: it must give a hash only for
        /// <paramref name="members"/>, for every one of them when <paramref name="everyMember"/> (a key ceremony's set holds
        /// every participant; a signing set holds the signers picked for Round 2), and every commitment it carries must
        /// match its hash.
        /// </summary>
        public static (Manifest? Manifest, string? Refusal) Parse(string body, IReadOnlyCollection<string> members, bool everyMember = true)
        {
            JObject root;
            try
            {
                if (VerifiedXCore.Utilities.BoundedJson.Parse(body, ManifestShape) is not JObject parsed) return (null, "The manifest is not an object.");
                root = parsed;
            }
            catch (Exception ex) { return (null, $"The manifest is not read: {ex.Message}"); }
            if (root["Hashes"] is not JObject hashes) return (null, "The manifest gives no hashes.");
            var memberSet = new HashSet<string>(members, StringComparer.Ordinal);
            var manifest = new Manifest();
            foreach (var entry in hashes.Properties())
            {
                if (!memberSet.Contains(entry.Name)) return (null, "The manifest gives a hash for someone who is not a participant.");
                if (entry.Value.Type != JTokenType.String || entry.Value.Value<string>() is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) || hash.Any(char.IsUpper))
                    return (null, "A manifest hash is not 64 lower-case hex characters.");
                manifest.Hashes[entry.Name] = hash;
            }
            if (everyMember && manifest.Hashes.Count != memberSet.Count) return (null, "The manifest does not give a hash for every participant.");
            if (manifest.Hashes.Count == 0) return (null, "The manifest gives no hashes.");
            if (root["Commitments"] is JObject carried)
                foreach (var entry in carried.Properties())
                {
                    if (!manifest.Hashes.TryGetValue(entry.Name, out var hash)) return (null, "The manifest carries a commitment it gives no hash for.");
                    if (entry.Value.Type != JTokenType.String || entry.Value.Value<string>() is not { } commitment || Hash(commitment) != hash)
                        return (null, $"The commitment carried for {entry.Name} does not match its hash.");
                    manifest.Commitments[entry.Name] = commitment;
                }
            else if (root["Commitments"] is { Type: not JTokenType.Null }) return (null, "The manifest's commitments are not a map.");
            return (manifest, null);
        }

        /// <summary>
        /// The set the manifest stands for: each member's commitment as carried, else <paramref name="local"/>'s (this node's
        /// own), else pulled from its origin by <paramref name="pull"/>, each taken only when it matches its hash. The members
        /// whose commitment could not be got that way are returned as needed, and the set is then incomplete.
        /// </summary>
        public static async Task<(Dictionary<string, string> Set, List<string> Need)> AssembleAsync(
            Manifest manifest, Func<string, string?> local, Func<string, CancellationToken, Task<string?>> pull, CancellationToken cancel = default,
            TimeSpan? budgetFor = null, TimeSpan? perOrigin = null)
        {
            var set = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var toPull = new List<string>();
            foreach (var (member, hash) in manifest.Hashes)
            {
                if (manifest.Commitments.TryGetValue(member, out var carried)) { set[member] = carried; continue; }
                if (local(member) is { } own && Hash(own) == hash) { set[member] = own; continue; }
                toPull.Add(member);
            }
            using var slots = new SemaphoreSlim(ParallelPulls, ParallelPulls);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(budgetFor ?? PullBudget);
            await Task.WhenAll(toPull.Select(async member =>
            {
                try { await slots.WaitAsync(budget.Token); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return; } // out of time: needed
                try
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    wait.CancelAfter(perOrigin ?? PerOriginWait);
                    var pulled = await pull(member, wait.Token);
                    if (pulled != null && Hash(pulled) == manifest.Hashes[member]) set[member] = pulled;
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { } // this origin took too long
                catch (Exception) { } // an origin that fails is needed of the leader, never a reason to fail
                finally { slots.Release(); }
            }));
            cancel.ThrowIfCancellationRequested();
            var need = manifest.Hashes.Keys.Where(m => !set.ContainsKey(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
            return (set.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal), need);
        }

        /// <summary>
        /// Most origin reads one key ceremony session has in flight at once, however many Round 2 requests are being
        /// assembled for it: the same as one request may have (<see cref="ParallelPulls"/>).
        /// </summary>
        public const int MaxReadsInFlightPerSession = ParallelPulls;

        /// <summary>
        /// The origin reads of one key ceremony session's Round 2, shared by every request assembled for it at the same
        /// time. An origin is read once at a time for each hash the leader signed for it, and a commitment read and found
        /// to match is used by every request being assembled meanwhile, so requests sent again add no reads and hold no
        /// further copy of the set. At most <see cref="MaxReadsInFlightPerSession"/> reads are in flight. A request that
        /// joins a read waits for what that read has left of its time; a read no request waits for any more is stopped.
        /// A read that got nothing is not kept, and nothing is kept once no request is being assembled: a request
        /// assembled after that reads afresh.
        /// </summary>
        public sealed class SessionReads
        {
            private sealed class Read
            {
                public readonly TaskCompletionSource<string?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
                public readonly CancellationTokenSource Unwanted = new();
                public int Waiting;
                public bool Stopped;
            }

            private readonly object _lock = new();
            private readonly Dictionary<string, Read> _reads = new(StringComparer.Ordinal);
            private readonly SemaphoreSlim _slots = new(MaxReadsInFlightPerSession, MaxReadsInFlightPerSession);
            private int _assembling;

            /// <summary>Tests only: the reads held, in flight or kept for the requests being assembled.</summary>
            internal int HeldForTests { get { lock (_lock) return _reads.Count; } }

            /// <summary>Counts a request as being assembled until the result is disposed.</summary>
            public IDisposable Assembling()
            {
                lock (_lock) _assembling++;
                return new Done(this);
            }

            private sealed class Done : IDisposable
            {
                private SessionReads? _of;
                public Done(SessionReads of) { _of = of; }
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _of, null) is not { } of) return;
                    lock (of._lock)
                    {
                        if (--of._assembling > 0) return;
                        foreach (var key in of._reads.Where(kv => kv.Value.Result.Task.IsCompleted).Select(kv => kv.Key).ToList()) of._reads.Remove(key);
                    }
                }
            }

            /// <summary>
            /// <paramref name="member"/>'s commitment when it matches <paramref name="hash"/>, else null: the read in flight
            /// or kept for a request being assembled now, or a new one by <paramref name="pull"/>, given
            /// <paramref name="perOrigin"/> in all. <paramref name="cancel"/> ends this caller's wait; the read ends with it
            /// only when no other caller waits for it.
            /// </summary>
            public async Task<string?> ReadAsync(string member, string hash, Func<CancellationToken, Task<string?>> pull, TimeSpan perOrigin, CancellationToken cancel)
            {
                var key = member + "|" + hash;
                while (true)
                {
                    Read? stopping = null;
                    Read? read = null;
                    var start = false;
                    lock (_lock)
                    {
                        _reads.TryGetValue(key, out var held);
                        if (held != null && held.Stopped && !held.Result.Task.IsCompleted) stopping = held;
                        else
                        {
                            if (held == null)
                            {
                                held = new Read();
                                _reads[key] = held;
                                start = true;
                            }
                            held.Waiting++;
                            read = held;
                        }
                    }
                    // A read being stopped ends at once; the origin is then read afresh, so it is never read twice at a time.
                    if (stopping != null) { await stopping.Result.Task.WaitAsync(cancel); continue; }
                    if (start) _ = ReadOnceAsync(key, read!, hash, pull, perOrigin);
                    try { return await read!.Result.Task.WaitAsync(cancel); }
                    finally
                    {
                        var unwanted = false;
                        lock (_lock)
                            if (--read!.Waiting == 0 && !read.Result.Task.IsCompleted) unwanted = read.Stopped = true;
                        if (unwanted) read.Unwanted.Cancel(); // nobody waits for it any more
                    }
                }
            }

            private async Task ReadOnceAsync(string key, Read read, string hash, Func<CancellationToken, Task<string?>> pull, TimeSpan perOrigin)
            {
                string? taken = null;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(read.Unwanted.Token);
                    deadline.CancelAfter(perOrigin);
                    await _slots.WaitAsync(deadline.Token);
                    try
                    {
                        var pulled = await pull(deadline.Token);
                        if (pulled != null && Hash(pulled) == hash) taken = pulled;
                    }
                    finally { _slots.Release(); }
                }
                catch (OperationCanceledException) { } // the origin took too long, or nobody waits for it: needed of the leader
                catch (Exception) { } // an origin that fails is needed of the leader, never a reason to fail
                finally
                {
                    lock (_lock)
                    {
                        if ((taken == null || _assembling == 0) && _reads.TryGetValue(key, out var held) && held == read) _reads.Remove(key);
                        read.Result.TrySetResult(taken);
                    }
                }
            }
        }

        /// <summary>Tests only: the client origin reads are sent with, in place of the network's.</summary>
        internal static HttpClient? PullHttpForTests;
        /// <summary>Tests only: where an origin is reached, in place of the validator registry.</summary>
        internal static Func<string, string?>? OriginIpForTests;
        private static readonly HttpClient _client = FrostPeerHttp.ForCeremonies(TimeSpan.FromSeconds(15), MaxOriginAnswerChars);

        /// <summary>
        /// Where <paramref name="origin"/> is reached: from this node's own list of validators, never from the leader, so a
        /// leader cannot point participants at an address of its choosing.
        /// </summary>
        private static string? OriginIp(string origin)
        {
            if (OriginIpForTests is { } forTests) return forTests(origin);
            return UnlistedSeats.Find(origin) is { } known ? UnlistedSeats.WithAddress(known).IPAddress : null;
        }

        /// <summary>
        /// The commitment <paramref name="origin"/> made for key ceremony <paramref name="sessionId"/>, read from it alone
        /// (<see cref="OwnOnlyQuery"/>) and signed as this node's validator, or null.
        /// </summary>
        public static Task<string?> PullDkgCommitmentAsync(string origin, string sessionId, CancellationToken cancel) =>
            PullOwnAsync(origin, sessionId, "/frost/dkg/round1/", FrostReadAuth.DkgRound1, "Commitments", Globals.ValidatorAddress, cancel);

        /// <summary>
        /// The nonce commitment <paramref name="origin"/> made for signing session <paramref name="sessionId"/>, read from it
        /// alone and signed as <paramref name="me"/> (the holder the session was started as), or null.
        /// </summary>
        public static Task<string?> PullSigningNonceAsync(string origin, string sessionId, string? me, CancellationToken cancel) =>
            PullOwnAsync(origin, sessionId, "/frost/sign/round1/", FrostReadAuth.SignRound1, "Nonces", me, cancel);

        private static async Task<string?> PullOwnAsync(string origin, string sessionId, string route, string op, string field, string? me, CancellationToken cancel)
        {
            using var request = new HttpRequestMessage { Method = HttpMethod.Get };
            // A shared read can outlive its caller. Only the validator lookup and signing need the stores.
            using (var work = VerifiedXCore.Data.DbBackgroundWork.Enter())
            {
                if (!work.Entered) return null;
                var ip = OriginIp(origin);
                if (string.IsNullOrEmpty(ip) || string.IsNullOrEmpty(me)) return null;
                request.RequestUri = new Uri($"http://{ip}:{Globals.FrostValidatorPort}{route}{sessionId}?{OwnOnlyQuery}=1");
                FrostReadAuth.Sign(request, op, sessionId, me, message => ReadSignature(me, message));
            }
            using var response = await (PullHttpForTests ?? _client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!response.IsSuccessStatusCode) return null;
            var text = await ReadAtMostAsync(response, MaxOriginAnswerChars, cancel);
            if (text == null) return null;
            var answer = VerifiedXCore.Utilities.BoundedJson.Parse(text, OriginAnswerShape);
            return answer["Success"]?.Type == JTokenType.Boolean && answer["Success"]!.Value<bool>()
                && answer["SessionId"]?.Value<string>() == sessionId
                && answer[field] is JObject commitments && commitments[origin]?.Type == JTokenType.String
                ? commitments[origin]!.Value<string>() : null;
        }

        /// <summary>
        /// This node's signature on a read as <paramref name="caller"/> (its validator key, or the wallet key of the address a
        /// session was started under), or null: the read then goes unsigned, and its origin judges it so.
        /// </summary>
        private static string? ReadSignature(string caller, string message)
        {
            try
            {
                var signature = caller == Globals.ValidatorAddress
                    ? VerifiedXCore.Services.SignatureService.ValidatorSignature(message)
                    : VerifiedXCore.Services.SignatureService.AddressSignature(caller, message);
                return string.IsNullOrEmpty(signature) || signature == "F" || signature == "ERROR" ? null : signature;
            }
            catch { return null; }
        }

        /// <summary>The answer's text, or null when it is longer than <paramref name="maxChars"/>.</summary>
        private static async Task<string?> ReadAtMostAsync(HttpResponseMessage response, int maxChars, CancellationToken cancel)
        {
            if (response.Content.Headers.ContentLength is long declared && declared > maxChars) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancel);
            var buffer = new byte[maxChars + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancel);
                if (n == 0) break;
                read += n;
            }
            return read > maxChars ? null : Encoding.UTF8.GetString(buffer, 0, read);
        }
    }
}
