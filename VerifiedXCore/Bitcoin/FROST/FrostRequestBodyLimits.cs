using Microsoft.AspNetCore.Http.Features;
using Newtonsoft.Json;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// How much request body the FROST server takes into memory. A route reads its body before it can tell who sent
    /// it, so what it reads is bounded by what the route's own callers send, and by how much is being read at once:
    /// <list type="bullet">
    /// <item>a route takes a body of at most <see cref="MaxBytesFor"/>: <see cref="SmallBodyBytes"/>, except where a
    /// ceremony sends more (<see cref="SigningBodyBytes"/> to start a signing, for its nonce set what its signers make it,
    /// <see cref="ShareBatchBodyBytes"/> for a key ceremony's share batch, and for its commitment set what its own
    /// participants make it, up to <see cref="LargestBodyBytes"/>). A request that announces
    /// more is refused unread, and reading any body ends at that size;</item>
    /// <item>a body over <see cref="SmallBodyBytes"/> is counted as it is read, for as long as its request is served:
    /// one source holds at most <see cref="CountedPerSourceBytes"/> of what has been read, and each kind of caller
    /// (the kinds <see cref="FrostConnectionLimits"/> keeps apart) <see cref="CountedPerKindBytes"/>, their signing bodies
    /// apart from the rest (<see cref="CountedSigningPerSourceBytes"/>, <see cref="CountedSigningPerKindBytes"/>). Reading ends
    /// where there is no room for more. A request that announces a length there is no room for now is answered
    /// "busy" before any of it is read.</item>
    /// </list>
    /// A request whose body is not read to its end for either reason is answered here, whatever its route does with
    /// the ended read: 413 for a body longer than the route takes, 503 ("busy") where there was no room, which a
    /// caller may ask again.
    /// With one request at a time on a connection (both listeners speak HTTP/1.1 only), the bodies held for one kind
    /// of caller are at most its connections times <see cref="SmallBodyBytes"/>, plus <see cref="CountedPerKindBytes"/> and
    /// <see cref="CountedSigningPerKindBytes"/> (for validators, <see cref="CountedValidatorSigningBytes"/> instead of the latter),
    /// and over every kind, the signing bodies of leaders found signed before they were read, <see cref="CountedLeaderSigningBytes"/>.
    /// A key ceremony's Round 2 set or share batch found signed by its leader before it is read is counted in its ceremony's own
    /// memory room instead (<see cref="FrostCeremonyPostAuth"/>).
    /// </summary>
    public sealed class FrostRequestBodyLimits
    {
        /// <summary>The body any route takes; a body up to this size is not counted.</summary>
        public const int SmallBodyBytes = 64 * 1024;
        /// <summary>
        /// The body the signing routes take: a start request carries its transaction with every input's coin and hash
        /// (about 800 KB for the largest transaction Bitcoin relays), a nonce set one entry a signer.
        /// </summary>
        public const int SigningBodyBytes = 1024 * 1024;
        /// <summary>The body the key backup store route takes: the longest encrypted blob a peer keeps, and the fields sent with it.</summary>
        public const int BackupStoreBodyBytes = Models.FrostPeerKeyBackup.MaxBlobChars + 16 * 1024;
        /// <summary>The body a key ceremony's share batch may have: one sealed share from each dealer, a few hundred characters each.</summary>
        public const int ShareBatchBodyBytes = 8 * 1024 * 1024;
        /// <summary>
        /// One coefficient of a commitment as a commitment set carries it: 66 hex digits, its quotes (escaped, the
        /// commitment being a text inside the set) and a comma.
        /// </summary>
        public const int CoefficientBytes = 72;
        /// <summary>The rest of one participant's entry in a commitment set: its address, the package's header and its proof of knowledge.</summary>
        public const int CommitmentEntryBytes = 1024;
        /// <summary>
        /// The longest commitment set a key ceremony of <paramref name="participants"/> sends: every participant's
        /// commitment, each with one coefficient for each signer the key needs, and a key needs at most all of them.
        /// </summary>
        /// <summary>
        /// The longest share batch a key ceremony of <paramref name="participants"/> sends a participant: one entry from
        /// each other dealer, each a sealed share the coordinator relays only up to
        /// <see cref="Services.FrostMPCService.MaxSealedShareLength"/> (an honest one is about 300 characters), taken twice
        /// over for the text it is quoted in, with an entry's address and framing; never more than
        /// <see cref="ShareBatchBodyBytes"/>.
        /// </summary>
        public static int ShareBatchBytes(int participants)
        {
            var n = Math.Clamp(participants, 0, FrostDkgAttestation.MaxParticipants);
            return (int)Math.Min(ShareBatchBodyBytes, 1024L + (long)n * (2L * Services.FrostMPCService.MaxSealedShareLength + CommitmentEntryBytes));
        }

        public static int CommitmentSetBytes(int participants)
        {
            var n = Math.Clamp(participants, 0, FrostDkgAttestation.MaxParticipants);
            return 1024 + n * (n * CoefficientBytes + CommitmentEntryBytes);
        }
        /// <summary>
        /// The server's limit for any body: the commitment set of a key ceremony with as many participants as the chain
        /// takes (<see cref="FrostDkgAttestation.MaxParticipants"/>, <see cref="CommitmentSetBytes"/>), about 18.5 MB. A
        /// session's own commitment set is held to its own participants (<see cref="MaxBytesFor"/>): with 200 it is
        /// about 3 MB.
        /// </summary>
        public const int LargestBodyBytes = 1024 + FrostDkgAttestation.MaxParticipants * (FrostDkgAttestation.MaxParticipants * CoefficientBytes + CommitmentEntryBytes);
        /// <summary>Counted bodies one source may have in progress: two of the largest, or a dozen commitment sets of 200 participants.</summary>
        public const long CountedPerSourceBytes = 2L * LargestBodyBytes;
        /// <summary>Counted bodies one kind of caller may have in progress.</summary>
        public const long CountedPerKindBytes = 4L * LargestBodyBytes;
        /// <summary>
        /// Counted bodies of the signing routes one kind of caller may have in progress, apart from
        /// <see cref="CountedPerKindBytes"/>: a signing start is read before it can be told who sent it, so with one count
        /// for both, signing starts from anyone (1 MB each, in full) held the room a key ceremony's commitment sets need,
        /// and the leader dropped the validators they were refused at. An honest signing start is rarely over
        /// <see cref="SmallBodyBytes"/> (some hundreds of inputs), and then one at a time for a vault.
        /// </summary>
        public const long CountedSigningPerKindBytes = 32L * SigningBodyBytes;
        /// <summary>
        /// Counted signing bodies one source may have in progress. A funded validator's address has this much of its own,
        /// whatever other validators hold (<see cref="CountedValidatorSigningBytes"/>); other sources share
        /// <see cref="CountedSigningPerKindBytes"/>, so holding that takes sixteen networks.
        /// </summary>
        public const long CountedSigningPerSourceBytes = 2L * SigningBodyBytes;
        /// <summary>
        /// Counted signing bodies all funded validators' addresses may have in progress: each one's own part, for as many
        /// validators as a key ceremony can seat (as <see cref="FrostConnectionLimits.ValidatorTotal"/> is for connections).
        /// </summary>
        public const long CountedValidatorSigningBytes = CountedSigningPerSourceBytes * FrostDkgAttestation.MaxParticipants;
        /// <summary>
        /// Counted signing bodies all leaders found signed before their bodies are read (<see cref="FrostSigningPreAuth"/>)
        /// may have in progress: one body for each leader, session and network at a time, for as many bodies as other
        /// callers' connections carry at once (<see cref="FrostConnectionLimits.OtherTotal"/>, 256 MB), so the count is
        /// never full while a leader can connect. It is what those connections could hold anyway: with it, other callers'
        /// signing bodies are at most this and <see cref="CountedSigningPerKindBytes"/> together.
        /// </summary>
        public const long CountedLeaderSigningBytes = (long)FrostConnectionLimits.OtherTotal * SigningBodyBytes;

        /// <summary>
        /// The longest an address, a session id, a vault's or a key's UID, a hash or an outpoint may be in a request:
        /// several times what any of them is, and far below a body's length.
        /// </summary>
        public const int NameBytes = 128;
        /// <summary>The longest a signature may be in a request (one is about 190 characters as this chain writes it).</summary>
        public const int SignatureBytes = 512;
        /// <summary>The longest a payment's reference or a script may be in a request (a bridge exit's reference names its whole burn).</summary>
        public const int ReferenceBytes = 256;

        private const string Busy = "Busy with other requests; ask again.";
        private const string TooLong = "The request body is longer than this route takes.";

        /// <summary>Counts for requests on connections that no <see cref="FrostConnectionLimits"/> placed: together they are one source.</summary>
        private static readonly FrostRequestBodyLimits Unplaced = new();

        private readonly object _gate = new();
        private readonly Dictionary<string, long> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<object, long> _byKind = new();

        /// <summary>
        /// What a body may hold, as well as how long it may be (<see cref="ShapeFor"/>). Most routes take a request with
        /// a list of at most one entry per participant.
        /// </summary>
        public static readonly VerifiedXCore.Utilities.JsonShape SmallShape = new(MaxDepth: 16,
            MaxItems: Models.FrostSessionStorage.MAX_PARTICIPANTS + 16, MaxContainers: 1024, MaxStringBytes: SmallBodyBytes, ObjectRoot: true);
        /// <summary>A key backup to store: a request of a few fields, one of them the encrypted blob.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape BackupStoreShape = SmallShape with { MaxStringBytes = BackupStoreBodyBytes };
        /// <summary>A signing start and nonce set: an entry per input of the largest transaction Bitcoin relays.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape SigningShape = new(MaxDepth: 16,
            MaxItems: 16_384, MaxContainers: 16_448, MaxStringBytes: SigningBodyBytes, ObjectRoot: true);
        /// <summary>
        /// A key ceremony's commitment set and share batch: one text entry per participant, each a package that is
        /// itself held to <see cref="PackageShape"/> before it is read.
        /// </summary>
        public static readonly VerifiedXCore.Utilities.JsonShape CeremonyShape = new(MaxDepth: 8,
            MaxItems: Models.FrostSessionStorage.MAX_PARTICIPANTS + 16, MaxContainers: 64, MaxStringBytes: FrostDkgBlame.MaxDealerEntryLength, ObjectRoot: true);
        /// <summary>One FROST package from another participant: a header, a commitment with one entry per coefficient, a proof or a share.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape PackageShape = new(MaxDepth: 8,
            MaxItems: Models.FrostSessionStorage.MAX_PARTICIPANTS + 16, MaxContainers: 16, MaxStringBytes: Models.FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH);
        /// <summary>A dealer's shares: one package for each participant.</summary>
        public static readonly VerifiedXCore.Utilities.JsonShape PackageMapShape = new(MaxDepth: 8,
            MaxItems: Models.FrostSessionStorage.MAX_PARTICIPANTS + 16, MaxContainers: 3 * (Models.FrostSessionStorage.MAX_PARTICIPANTS + 16) + 8,
            MaxStringBytes: Models.FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH);

        /// <summary>What the body of the route at <paramref name="path"/> may hold.</summary>
        public static VerifiedXCore.Utilities.JsonShape ShapeFor(PathString path)
        {
            if (path.StartsWithSegments("/frost/dkg/round2") || path.StartsWithSegments("/frost/dkg/shares"))
                return CeremonyShape;
            if (path.StartsWithSegments("/frost/sign/start") || path.StartsWithSegments("/frost/sign/round2"))
                return SigningShape;
            if (path.StartsWithSegments("/frost/backup/store"))
                return BackupStoreShape;
            return SmallShape;
        }

        /// <summary>
        /// The request model each route's body is read as. Every text and list of these models declares its own bound
        /// (<see cref="VerifiedXCore.Utilities.JsonBoundAttribute"/>), and the body is held to them before the route
        /// sees it: a route keeps several of a request's fields with its session, and a field left to the body's own
        /// length could be as long as the body. A path is matched in any letter case, as the routes are.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, Type> RequestModels = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            ["/frost/dkg/start"] = typeof(Models.FrostDKGStartRequest),
            ["/frost/dkg/round1"] = typeof(Models.FrostDKGRound1Message),
            ["/frost/dkg/share"] = typeof(Models.FrostDKGShareMessage),
            ["/frost/dkg/round3"] = typeof(Models.FrostDKGRound3Message),
            ["/frost/dkg/abort"] = typeof(Models.FrostDKGAbortRequest),
            ["/frost/sign/start"] = typeof(Models.FrostSigningStartRequest),
            ["/frost/sign/abort"] = typeof(Models.FrostSigningAbortRequest),
            ["/frost/booking/attest"] = typeof(VerifiedXCore.Bitcoin.Attestation.BtcPaymentBookingAttestRequest),
        };

        /// <summary>
        /// Routes whose body is not a model with named fields: a map of one package per participant (held to its shape and,
        /// entry by entry, to <see cref="PackageShape"/>), a key backup read as plain JSON with its own field limits, and
        /// the Bitcoin report routes, which read at most 4,096 characters themselves.
        /// </summary>
        public static readonly IReadOnlyCollection<string> RoutesWithoutAModel = new[]
        {
            "/frost/dkg/round2", "/frost/dkg/shares", "/frost/sign/round2",
            "/frost/backup/store", "/frost/backup/recover", "/frost/backup/check",
            "/frost/btcreport/signature", "/frost/btcreport/headers",
        };

        /// <summary>The model the body of the route at <paramref name="path"/> is read as, or null when it has none.</summary>
        public static Type? ModelFor(PathString path) =>
            RequestModels.TryGetValue((path.Value ?? "").TrimEnd('/'), out var model) ? model : null;

        /// <summary>
        /// Why a posted commitment set may not be read, or null: every entry is a package of <see cref="PackageShape"/>.
        /// A wide entry parses into a large object graph, so the whole set is judged before any entry is parsed.
        /// </summary>
        public static string? CommitmentSetRefusal(IReadOnlyDictionary<string, string>? set)
        {
            if (set == null) return null;
            foreach (var entry in set)
                if (VerifiedXCore.Utilities.BoundedJson.Refusal(entry.Value, PackageShape) is { } refusal)
                    return $"The commitment for {(entry.Key.Length > 64 ? entry.Key.Substring(0, 64) : entry.Key)} is refused: {refusal}.";
            return null;
        }

        /// <summary>The longest body the route at <paramref name="path"/> takes.</summary>
        public static int MaxBytesFor(PathString path)
        {
            // A commitment set is as long as its ceremony's participants make it. A session this node does not hold takes
            // none (its route answers that without reading a body).
            if (path.StartsWithSegments("/frost/dkg/round2", out var session))
                return Models.FrostSessionStorage.DKGSessions.TryGetValue((session.Value ?? "").Trim('/'), out var held)
                    ? Math.Max(SmallBodyBytes, CommitmentSetBytes(held.ParticipantAddresses?.Count ?? 0)) : SmallBodyBytes;
            // A share batch is as long as its ceremony's dealers make it: one sealed entry from each. Every body took the
            // most any ceremony could need, and anyone could send one for any session id, read in full and counted while
            // it trickled in, so a few such bodies held the room every non-validator caller shares (a wallet node leading
            // a vault creation among them). A session this node does not hold takes none (its route answers without one).
            if (path.StartsWithSegments("/frost/dkg/shares", out var batchSession))
                return Models.FrostSessionStorage.DKGSessions.TryGetValue((batchSession.Value ?? "").Trim('/'), out var forBatch)
                    ? Math.Max(SmallBodyBytes, ShareBatchBytes(forBatch.ParticipantAddresses?.Count ?? 0)) : SmallBodyBytes;
            // A nonce set is as long as its session's signers make it; a session this node does not hold takes none (its
            // route answers that without reading a body).
            if (path.StartsWithSegments("/frost/sign/round2", out var signSession))
                return Models.FrostSessionStorage.SigningSessions.TryGetValue((signSession.Value ?? "").Trim('/'), out var forSigning)
                    ? (int)Math.Clamp(forSigning.MaxRound2BodyChars, SmallBodyBytes, SigningBodyBytes) : SmallBodyBytes;
            if (path.StartsWithSegments("/frost/sign/start"))
                return SigningBodyBytes;
            if (path.StartsWithSegments("/frost/backup/store"))
                return BackupStoreBodyBytes;
            return SmallBodyBytes;
        }

        /// <summary>Whether the route at <paramref name="path"/> is a signing route, whose bodies are counted apart (<see cref="CountedSigningPerKindBytes"/>).</summary>
        internal static bool IsSigningRoute(PathString path) =>
            path.StartsWithSegments("/frost/sign/start") || path.StartsWithSegments("/frost/sign/round2");

        /// <summary>The count a kind of caller's signing bodies are held to, apart from its other bodies.</summary>
        private sealed record SigningOf(object Kind);

        /// <summary>The kind of funded validators' signing bodies: each address held to its own part (<see cref="CountedSigningPerSourceBytes"/>), all together to <see cref="CountedValidatorSigningBytes"/>.</summary>
        private static readonly SigningOf OwnSlice = new(new object());

        /// <summary>The kind of signing bodies whose leader was found signed before they were read: one for each leader, session and network at a time, all together held to <see cref="CountedLeaderSigningBytes"/>.</summary>
        private static readonly SigningOf LeaderSlice = new(new object());

        /// <summary>Marks a source's count of signing bodies, held apart from its other bodies (<see cref="CountedSigningPerSourceBytes"/>).</summary>
        private const string SigningSourcePrefix = "signing ";

        /// <summary>
        /// HTTP middleware, ahead of every route: refuses a request that announces a longer body than its route takes
        /// or than there is room for, and has every other body read through the route's size and the counts.
        /// </summary>
        public static async Task Bound(HttpContext context, Func<Task> next)
        {
            var max = MaxBytesFor(context.Request.Path);
            var serverLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (serverLimit != null && !serverLimit.IsReadOnly) serverLimit.MaxRequestBodySize = max;

            // A length is announced by a Content-Length that stands alone: sent in pieces (Transfer-Encoding), a body
            // is as long as its pieces, whatever length is written beside them.
            var announced = context.Request.Headers.ContainsKey("Transfer-Encoding") ? null : context.Request.ContentLength;
            if (announced > max)
            {
                await Refuse(context, StatusCodes.Status413PayloadTooLarge, TooLong);
                return;
            }

            var hasBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? true;
            if (!hasBody || announced <= SmallBodyBytes)
            {
                await next();
                return;
            }

            var place = context.Features.Get<FrostConnectionLimits.Place>();
            object? kind = place?.Budget;
            var source = place?.Source ?? "";
            FrostSigningPreAuth.Outcome signed = default;
            if (kind != null && IsSigningRoute(context.Request.Path))
            {
                // A start or Round 2 whose leader's signature is in its headers is judged before its body is read: one
                // that does not verify is refused unread (FrostSigningPreAuth).
                signed = FrostSigningPreAuth.Check(context, source);
                if (signed.Refusal != null)
                {
                    await Refuse(context, signed.Status, signed.Refusal);
                    return;
                }
                // A funded validator's signing bodies have a slice of their own (its source's part, within a count that
                // holds every validator a ceremony can seat): sixteen validators holding their parts left another
                // validator's signing start no room. So have a leader's found signed, by session and network, wherever
                // they come from. Other callers cannot be told apart before the body is read, and share their kind's count.
                if (place!.ValidatorAddress != null) kind = OwnSlice;
                else if (signed.Reading != null) (kind, source) = (LeaderSlice, signed.Reading);
                else kind = new SigningOf(kind);
                source = SigningSourcePrefix + source;
            }
            FrostCeremonyPostAuth.Outcome post = default;
            if (kind != null && FrostCeremonyPostAuth.StepOf(context.Request.Path) != null)
            {
                // A held key ceremony's Round 2 set or share batch is judged before its body is read: headers that do not
                // verify are refused unread; a body is held to what the ceremony needs, signed by its leader or not, and is
                // counted in the ceremony's own room, not in the room its kind of caller shares (FrostCeremonyPostAuth).
                post = FrostCeremonyPostAuth.Check(context, announced ?? max);
                if (post.Refusal != null)
                {
                    await Refuse(context, post.Status, post.Refusal);
                    return;
                }
                if (post.Admitted != null) (kind, source) = (null, "ceremony post " + Interlocked.Increment(ref _ceremonyPosts));
            }
            try
            {
                var counted = new CountedBody(place?.Bodies ?? Unplaced, source, kind);
                if (announced != null && !counted.HasRoomFor(announced.Value))
                {
                    await Refuse(context, StatusCodes.Status503ServiceUnavailable, Busy);
                    return;
                }
                var body = new CountedAsRead(context, max, counted);
                context.Request.Body = body;
                try { await next(); }
                catch (Exception) when (body.Answered)
                {
                    // The request was answered where its body ended; what its route then made of the ended read (an
                    // answer of its own, which cannot follow the one given) is not the request's outcome.
                }
                finally { counted.Uncount(); }
            }
            finally
            {
                FrostSigningPreAuth.Done(signed);
                post.Admitted?.Dispose();
            }
        }

        /// <summary>Numbers the ceremony posts found signed, each counted as a source of its own (its room is its session's).</summary>
        private static long _ceremonyPosts;

        private static Task Refuse(HttpContext context, int status, string message)
        {
            context.Response.StatusCode = status;
            return context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = message }));
        }

        /// <summary>
        /// Counts <paramref name="bytes"/> of body for <paramref name="source"/>, until <see cref="Uncount"/>; false
        /// when the source or its <paramref name="kind"/> (null: a source that shares with no other) has no room for
        /// them. With <paramref name="count"/> false nothing is counted: the answer is whether there is room now.
        /// </summary>
        internal bool TryCount(string source, object? kind, long bytes, bool count = true)
        {
            lock (_gate)
            {
                _bySource.TryGetValue(source, out var ofSource);
                if (ofSource + bytes > (kind is SigningOf ? CountedSigningPerSourceBytes : CountedPerSourceBytes)) return false;
                long ofKind = 0;
                if (kind != null)
                {
                    _byKind.TryGetValue(kind, out ofKind);
                    if (ofKind + bytes > (ReferenceEquals(kind, OwnSlice) ? CountedValidatorSigningBytes : ReferenceEquals(kind, LeaderSlice) ? CountedLeaderSigningBytes
                        : kind is SigningOf ? CountedSigningPerKindBytes : CountedPerKindBytes)) return false;
                }
                if (!count) return true;
                if (kind != null) _byKind[kind] = ofKind + bytes;
                _bySource[source] = ofSource + bytes;
                return true;
            }
        }

        internal void Uncount(string source, object? kind, long bytes)
        {
            lock (_gate)
            {
                if (_bySource.TryGetValue(source, out var ofSource))
                {
                    if (ofSource > bytes) _bySource[source] = ofSource - bytes;
                    else _bySource.Remove(source);
                }
                if (kind != null && _byKind.TryGetValue(kind, out var ofKind))
                {
                    if (ofKind > bytes) _byKind[kind] = ofKind - bytes;
                    else _byKind.Remove(kind);
                }
            }
        }

        /// <summary>Tests only: the bytes of body counted now, over every source.</summary>
        internal long Counted()
        {
            lock (_gate) return _bySource.Values.Sum();
        }

        /// <summary>Tests only: the bytes of body counted now in the rooms kinds of caller share.</summary>
        internal long CountedInSharedRooms()
        {
            lock (_gate) return _byKind.Values.Sum();
        }

        /// <summary>What one request's body is counted as, given back when the request has been served.</summary>
        private sealed class CountedBody
        {
            private readonly FrostRequestBodyLimits _bodies;
            private readonly string _source;
            private readonly object? _kind;
            public long Bytes { get; private set; }

            public CountedBody(FrostRequestBodyLimits bodies, string source, object? kind)
            {
                _bodies = bodies;
                _source = source;
                _kind = kind;
            }

            public bool HasRoomFor(long bytes) => _bodies.TryCount(_source, _kind, bytes, count: false);

            public bool TryCount(long bytes)
            {
                if (!_bodies.TryCount(_source, _kind, bytes)) return false;
                Bytes += bytes;
                return true;
            }

            public void Uncount()
            {
                if (Bytes > 0) _bodies.Uncount(_source, _kind, Bytes);
                Bytes = 0;
            }
        }

        /// <summary>
        /// A request body as its route reads it: reading ends past the route's size, and once more than
        /// <see cref="SmallBodyBytes"/> has been read, all that has been read is counted, and reading ends where
        /// there is no room. Where reading ends so, the request is answered before the route's read fails.
        /// </summary>
        private sealed class CountedAsRead : Stream
        {
            private readonly HttpContext _context;
            private readonly Stream _body;
            private readonly long _max;
            private readonly CountedBody _counted;
            private long _read;

            /// <summary>Whether the request was answered here, its body not read to the end.</summary>
            public bool Answered { get; private set; }

            public CountedAsRead(HttpContext context, long max, CountedBody counted)
            {
                _context = context;
                _body = context.Request.Body;
                _max = max;
                _counted = counted;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int read;
                try { read = await _body.ReadAsync(buffer, cancellationToken); }
                catch (BadHttpRequestException tooLong) when (tooLong.StatusCode == StatusCodes.Status413PayloadTooLarge)
                {
                    // The server's own limit for this request (the route's size, set in Bound) ended the read.
                    await AnswerAsync(tooLong);
                    throw;
                }
                var refusal = Count(read);
                if (refusal != null)
                {
                    await AnswerAsync(refusal);
                    throw refusal;
                }
                return read;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = _body.Read(buffer, offset, count);
                return Count(read) is { } refusal ? throw refusal : read;
            }

            /// <summary>Counts what was read; the refusal when reading ends here, null when it goes on.</summary>
            private BadHttpRequestException? Count(int read)
            {
                _read += read;
                if (_read > _max) return new BadHttpRequestException(TooLong, StatusCodes.Status413PayloadTooLarge);
                if (_read <= SmallBodyBytes) return null;
                return _counted.TryCount(_read - _counted.Bytes) ? null : new BadHttpRequestException(Busy, StatusCodes.Status503ServiceUnavailable);
            }

            private async Task AnswerAsync(BadHttpRequestException refusal)
            {
                if (_context.Response.HasStarted) return;
                Answered = true;
                await Refuse(_context, refusal.StatusCode, refusal.StatusCode == StatusCodes.Status503ServiceUnavailable ? Busy : TooLong);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
