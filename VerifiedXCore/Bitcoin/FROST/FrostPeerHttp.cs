namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The HTTP clients this node uses to reach other validators' FROST servers. They share three connection pools, so
    /// that one node never opens more connections to one validator than <see cref="FrostConnectionLimits"/> gives a
    /// source: a request beyond a pool's size waits its turn here instead of being turned away there. Ceremony requests
    /// (key generation and signing rounds, which can take long) have one pool; short requests (pins, backups, Bitcoin
    /// reports and headers) have another, so they never wait behind a ceremony; the reachability probe has its own, so it
    /// never waits behind a slow short request and marks a working validator unreachable. The wait counts
    /// against the request's timeout: a node leading more ceremonies at once than a pool has connections may see the
    /// requests at the back of the line time out, where the validator would otherwise have turned them away.
    /// </summary>
    internal static class FrostPeerHttp
    {
        /// <summary>Connections to one validator that ceremony requests share.</summary>
        public const int CeremonyConnectionsPerValidator = 10;
        /// <summary>Connections to one validator that short requests share.</summary>
        public const int ShortConnectionsPerValidator = 4;
        /// <summary>Connections to one validator the reachability probe has to itself: a probe asks one cheap question.</summary>
        public const int ProbeConnectionsPerValidator = 1;

        private static readonly SocketsHttpHandler Ceremonies = new() { MaxConnectionsPerServer = CeremonyConnectionsPerValidator, AllowAutoRedirect = false };
        private static readonly SocketsHttpHandler Short = new() { MaxConnectionsPerServer = ShortConnectionsPerValidator, AllowAutoRedirect = false };
        private static readonly SocketsHttpHandler Probes = new() { MaxConnectionsPerServer = ProbeConnectionsPerValidator, AllowAutoRedirect = false };

        /// <summary>Tests only: the handler that short-request clients made while it is set go through, in place of the pool.</summary>
        internal static HttpMessageHandler? ShortHandlerForTests;

        /// <summary>
        /// The longest answer read from a validator to a ceremony request: what the longest signing request may be (<see cref="FrostRequestBodyLimits.SigningBodyBytes"/>). The longest honest
        /// answers are one entry a participant (a nonce or share set, a key package, an attestation) or one dealer's
        /// sealed shares, all several times below it.
        /// </summary>
        public const int AnswerBytes = FrostRequestBodyLimits.SigningBodyBytes;
        /// <summary>
        /// The longest answer read to a request for a vault's pins: as long as a share batch the FROST server takes. A
        /// pin names every coin its transaction spends, so the answer grows with the withdrawals a vault has signed
        /// and not yet seen confirmed; this is room for over a hundred thousand coins.
        /// </summary>
        public const int PinsAnswerBytes = FrostRequestBodyLimits.ShareBatchBodyBytes;
        /// <summary>The longest answer read to a request that is only acknowledged: a few fields.</summary>
        public const int ShortAnswerBytes = FrostRequestBodyLimits.SmallBodyBytes;

        /// <summary>
        /// A client for ceremony requests. Its timeout covers the wait for a free connection. An answer longer than
        /// <paramref name="maxResponseBytes"/> fails its request before any of it is handed on to be read.
        /// </summary>
        public static HttpClient ForCeremonies(TimeSpan timeout, long maxResponseBytes = AnswerBytes) =>
            new HttpClient(Ceremonies, disposeHandler: false) { Timeout = timeout, MaxResponseContentBufferSize = maxResponseBytes };

        /// <summary>
        /// A client for the reachability probe (/health), on a pool of its own. Its timeout covers the wait for a free
        /// connection, which only another probe can hold. An answer longer than <see cref="ShortAnswerBytes"/> fails it.
        /// </summary>
        public static HttpClient ForProbes(TimeSpan timeout) =>
            new HttpClient(Probes, disposeHandler: false) { Timeout = timeout, MaxResponseContentBufferSize = ShortAnswerBytes };

        /// <summary>
        /// A client for short requests. Its timeout covers the wait for a free connection. With
        /// <paramref name="maxResponseBytes"/>, an answer longer than that fails its request before any of it is handed
        /// on to be read; a caller without one reads its answers as a stream, to a limit of its own.
        /// </summary>
        public static HttpClient ForShortRequests(TimeSpan timeout, long? maxResponseBytes = null)
        {
            var client = new HttpClient(ShortHandlerForTests ?? Short, disposeHandler: false) { Timeout = timeout };
            if (maxResponseBytes != null) client.MaxResponseContentBufferSize = maxResponseBytes.Value;
            return client;
        }
    }
}
