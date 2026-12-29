using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.ElectrumX.Request;
using VerifiedXCore.Bitcoin.ElectrumX.Response;
using VerifiedXCore.Bitcoin.ElectrumX.Results;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace VerifiedXCore.Bitcoin.ElectrumX
{
    public class Client : IDisposable
    {
        #region Variables
        public event Action<Client, int, string> OnError;
        protected readonly string Host;
        protected readonly int Port;
        protected readonly bool UseSsl;
        protected readonly string? CertSha256;
        protected TcpClient? TcpClient;
        protected Stream? Stream;
        internal const int MaxResponseSize = 10 * 1024 * 1024; // 10 MB max response size
        public static Version CurrentVersion;
        protected bool IsConnected;
        protected static NBitcoin.Network Network;

        /// <summary>
        /// Default bound on TCP connect plus TLS handshake. The connect used to have no bound at all: a server that
        /// never answered (packets dropped, not refused) hung every call routed to it, and since the attempt never
        /// finished its FailCount never rose, so it was picked again (tester report MTI#11).
        /// </summary>
        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

        /// <summary>Default bound on one request/response once connected.</summary>
        public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);

        public TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;
        public TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;

        /// <summary>
        /// The last command got a well-formed answer without a JSON-RPC error. Commands still return an empty
        /// result on failure (existing callers rely on that), so a caller that must not mistake a failure for a
        /// zero balance or an empty list checks this.
        /// </summary>
        public bool LastCallSucceeded { get; private set; }

        /// <summary>
        /// The server answered the last command, possibly with a JSON-RPC error (an unknown transaction, say).
        /// False means it could not be reached or did not answer in time: the server-health signal.
        /// </summary>
        public bool LastCallAnswered { get; private set; }

        /// <summary>The bytes the server sent for the last command, those of an answer that was given up included.</summary>
        public int LastAnswerBytes { get; private set; }

        /// <summary>The bytes of all answers that were of use, for who asks several things.</summary>
        public int UsefulBytes { get; private set; }

        /// <summary>
        /// Set, before the first command, by who asks several things that have to come from one machine: a server's name can stand for several, and each new
        /// connection can reach another. All commands then go over one connection. Once that is closed (one got no answer, or the client was disposed) the
        /// rest get none either.
        /// </summary>
        public bool OneConnection { get; set; }
        /// <summary>With <see cref="OneConnection"/>: how long it took to connect and get the first answer, which is what a command by itself takes.</summary>
        public long? FirstAnswerMs { get; private set; }
        private Stopwatch? _begun;
        /// <summary>What came after the end of the last answer.</summary>
        private byte[] _ahead = Array.Empty<byte>();

        /// <summary>Why the last command did not succeed, for logs.</summary>
        public string? LastFailure { get; private set; }

        public string ServerLabel => $"{Host}:{Port}";

        public Client(string host, int port, bool useSsl = false, string? certSha256 = null)
        {
            Host = host;
            Port = port;
            UseSsl = useSsl;
            CertSha256 = certSha256;
            Network = Globals.BTCNetwork;
        }

        public Client(ClientSettings settings) : this(settings.Host, settings.Port, settings.UseSsl, settings.CertSha256) { }

        #endregion

        #region Connect/Disconnect/Exchange

        private async Task Connect()
        {
            if (IsConnected)
                return;

            using var cts = new CancellationTokenSource(ConnectTimeout);
            // WaitAsync is the backstop: whether the DNS step inside ConnectAsync honors the token is platform-dependent.
            await Observe(ConnectCore(cts.Token)).WaitAsync(ConnectTimeout);
            IsConnected = true;
        }

        private async Task ConnectCore(CancellationToken token)
        {
            // Locals, not the fields: after a timeout Disconnect() clears the fields while this may still be running.
            var tcp = new TcpClient();
            TcpClient = tcp;
            await tcp.ConnectAsync(Host, Port, token);
            if (UseSsl)
            {
                string? presented = null;
                var accepted = false;
                var ssl = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, errors) =>
                {
                    presented = Fingerprint(certificate);
                    return accepted = CertificateAccepted(CertSha256, presented, errors);
                });
                Stream = ssl;
                try
                {
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host }, token);
                }
                catch (AuthenticationException ex) when (presented != null && !accepted)
                {
                    throw new AuthenticationException(
                        $"certificate not trusted (sha256 {presented}); a server with a self-signed certificate needs that fingerprint after its port in ElectrumServers", ex);
                }
            }
            else
            {
                Stream = tcp.GetStream();
            }
        }

        /// <summary>
        /// A server's certificate is accepted when the system trust store and the host name vouch for it, or when it
        /// is exactly the certificate pinned for that server (how a self-signed server is trusted).
        /// </summary>
        internal static bool CertificateAccepted(string? pinnedSha256, string? presentedSha256, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None)
                return true;
            var pin = NormalizeFingerprint(pinnedSha256);
            return pin.Length == 64 && presentedSha256 != null && pin == presentedSha256;
        }

        /// <summary>Lowercase hex of a fingerprint written with or without colons or spaces.</summary>
        internal static string NormalizeFingerprint(string? fingerprint) =>
            (fingerprint ?? "").Replace(":", "").Replace(" ", "").Trim().ToLowerInvariant();

        private static string? Fingerprint(X509Certificate? certificate) =>
            certificate == null ? null : Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();

        /// <summary>One request, one answer, then the connection is closed (but see <see cref="OneConnection"/>). Empty string on any failure (LastFailure says why).</summary>
        private async Task<string> Exchange(byte[] requestData)
        {
            var keep = false;
            try
            {
                if (OneConnection && _begun != null && !IsConnected)
                    throw new IOException("the connection is closed");
                _begun ??= Stopwatch.StartNew();
                await Connect();
                using var cts = new CancellationTokenSource(RequestTimeout);
                var answer = await Observe(ReadAnswer(requestData, cts.Token)).WaitAsync(RequestTimeout);
                if (OneConnection) FirstAnswerMs ??= _begun.ElapsedMilliseconds;
                keep = OneConnection;
                return answer;
            }
            catch (Exception ex)
            {
                LastFailure = ex is TimeoutException || ex is OperationCanceledException ? "timed out" : ex.Message;
                return string.Empty;
            }
            finally
            {
                if (!keep) Disconnect();
            }
        }

        /// <summary>
        /// An answer is one line: the protocol ends each with a line feed and has none inside. So each piece is looked at once
        /// for the end, and the text is made once, when it is whole: the work grows with the answer's length and no faster.
        /// On a connection that is kept, a server that was asked for its last block also tells of later ones: those lines name a method and are passed over.
        /// </summary>
        private async Task<string> ReadAnswer(byte[] requestData, CancellationToken token)
        {
            var stream = Stream ?? throw new IOException("not connected");
            await stream.WriteAsync(requestData, 0, requestData.Length, token);

            var buffer = new byte[8192];
            using var answer = new MemoryStream();

            while (true)
            {
                var (piece, read) = (_ahead, _ahead.Length);
                _ahead = Array.Empty<byte>();
                if (read == 0)
                {
                    (piece, read) = (buffer, await stream.ReadAsync(buffer, 0, buffer.Length, token));
                    if (read == 0)
                        throw new IOException("connection closed before a complete answer");

                    LastAnswerBytes += read;
                    if (LastAnswerBytes > MaxResponseSize)
                        throw new IOException("answer exceeded the size limit");
                }

                var end = Array.IndexOf(piece, (byte)'\n', 0, read);
                answer.Write(piece, 0, end < 0 ? read : end);
                if (end < 0)
                    continue;
                var line = Encoding.UTF8.GetString(answer.GetBuffer(), 0, (int)answer.Length);
                if (!OneConnection)
                    return line;
                _ahead = piece[(end + 1)..read];
                if (!line.Contains("\"method\"", StringComparison.Ordinal)) // (inside a text those quotes would be escaped)
                    return line;
                answer.SetLength(0);
            }
        }

        /// <summary>A task abandoned by WaitAsync still faults when Disconnect tears its socket down; observe that fault.</summary>
        private static Task<T> Observe<T>(Task<T> task)
        {
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return task;
        }

        private static Task Observe(Task task)
        {
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return task;
        }

        /// <summary>
        /// Sends one request and parses the answer, recording LastCallAnswered / LastCallSucceeded / LastFailure.
        /// Null when nothing usable came back; a JSON-RPC error still returns the response (LastCallSucceeded false).
        /// </summary>
        private async Task<T?> Call<T>(byte[] requestData) where T : class, IElectrumResponse
        {
            LastCallSucceeded = false;
            LastCallAnswered = false;
            LastFailure = null;
            LastAnswerBytes = 0;

            var buff = await Exchange(requestData);
            if (string.IsNullOrEmpty(buff))
                return null;

            T? response;
            try
            {
                response = JsonConvert.DeserializeObject<T>(buff);
            }
            catch (Exception ex)
            {
                LastFailure = $"malformed answer: {ex.Message}";
                return null;
            }

            if (response == null)
            {
                LastFailure = "empty answer";
                return null;
            }

            LastCallAnswered = true;
            if (response.Error != null)
            {
                LastFailure = $"server error {response.Error.Code}: {response.Error.Message}";
                OnError?.Invoke(this, response.Error.Code, response.Error.Message);
                return response;
            }

            LastCallSucceeded = true;
            UsefulBytes += LastAnswerBytes;
            return response;
        }

        /// <summary>A successful call whose answer carried no result is not a success.</summary>
        private T? Succeeded<T>(T? result) where T : class
        {
            if (result == null && LastCallSucceeded)
            {
                LastCallSucceeded = false;
                UsefulBytes -= LastAnswerBytes;
                LastFailure = "answer carried no result";
            }
            return result;
        }

        protected void Disconnect()
        {
            IsConnected = false;
            Stream?.Dispose();
            TcpClient?.Dispose();
            Stream = null;
            TcpClient = null;
        }
        protected void Dispose(bool disposing)
        {
            if (!disposing) return;
            Disconnect();
        }
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
        public static string GetScriptHash(IDestination addr)
        {
            var witBytes = addr.ScriptPubKey.WitHash.ToBytes();
            Array.Reverse(witBytes);
            return witBytes.Aggregate("", (current, c) => current + $"{c:x2}");
        }

        #endregion

        #region Commands

        #region Broadcast
        public async Task<BlockchainTransactionBroadcastResult> Broadcast(string hexTx)
        {
            if (string.IsNullOrEmpty(hexTx))
                return new BlockchainTransactionBroadcastResult();

            var response = await Call<BlockchainTransactionBroadcastResponse>(new BlockchainTransactionBroadcastRequest(hexTx).GetRequestData());
            if (response == null)
            {
                VerifiedXCore.Utilities.ErrorLogUtility.LogError(
                    $"Electrum broadcast: no answer from {Host}:{Port} ({LastFailure})",
                    "Client.Broadcast");
                return new BlockchainTransactionBroadcastResult();
            }
            if (response.Error != null)
            {
                VerifiedXCore.Utilities.ErrorLogUtility.LogError(
                    $"Electrum broadcast REJECTED: code={response.Error.Code}, message={response.Error.Message}, host={Host}:{Port}",
                    "Client.Broadcast");
                return new BlockchainTransactionBroadcastResult { ErrorMessage = response.Error.Message };
            }
            return response.GetResultModel();
        }
        #endregion

        #region Create Address
        private static BitcoinAddress CreateBitcoinAddress(string address)
        {
            var prefix = "";

            return string.IsNullOrEmpty(address) ? null : VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(prefix + address, Globals.BTCNetwork);
        }
        #endregion

        #region Get History
        public async Task<List<BlockchainScripthashGetHistoryResult>> GetHistory(IDestination address)
        {
            if (address == null)
                return new List<BlockchainScripthashGetHistoryResult>();
            return await GetHistoryByScriptHash(GetScriptHash(address));
        }

        public async Task<List<BlockchainScripthashGetHistoryResult>> GetHistory(string baseAddr)
        {
            if (string.IsNullOrEmpty(baseAddr))
                return new List<BlockchainScripthashGetHistoryResult>();
            return await GetHistoryByScriptHash(GetScriptHash(VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(baseAddr, Globals.BTCNetwork)));
        }

        private async Task<List<BlockchainScripthashGetHistoryResult>> GetHistoryByScriptHash(string scriptHash)
        {
            var response = await Call<BlockchainScripthashGetHistoryResponse>(new BlockchainScripthashGetHistoryRequest(scriptHash).GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.GetResultModel() : null) ?? new List<BlockchainScripthashGetHistoryResult>();
        }

        #endregion

        #region Get Confirms
        public async Task<int> GetConfirms(string txHash)
        {
            if (string.IsNullOrEmpty(txHash))
                return -1;
            var response = await Call<BlockchainTransactionGetConfirmsResponse>(new BlockchainTransactionGetRequest(txHash, true).GetRequestData());
            return response?.GetResultModel() ?? -1;
        }
        #endregion

        #region Get Balance
        public async Task<BlockchainScripthashGetBalanceResult> GetBalance(string address, bool isLegacy)
        {
            return await GetBalance(VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork));
        }

        public async Task<BlockchainScripthashGetBalanceResult> GetBalance(IDestination address)
        {
            var response = await Call<BlockchainScripthashGetBalanceResponse>(new BlockchainScripthashGetBalance(GetScriptHash(address)).GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.GetResultModel() : null) ?? new BlockchainScripthashGetBalanceResult();
        }
        #endregion

        #region Get List Unspent
        public async Task<List<BlockchainScripthashListunspentResult>> GetListUnspent(string address, bool isLegacy)
        {

            var bAddr = CreateBitcoinAddress(address);
            return await GetListUnspent(bAddr);
        }
        public async Task<List<BlockchainScripthashListunspentResult>> GetListUnspent(IDestination address)
        {
            var scriptHash = GetScriptHash(address);
            return await GetListUnspent(scriptHash);
        }

        public async Task<List<BlockchainScripthashListunspentResult>> GetListUnspent(string scriptHash)
        {
            var response = await Call<BlockchainScripthashListunspentResponse>(new BlockchainScripthashListunspentRequest(scriptHash).GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.GetResultModel() : null) ?? new List<BlockchainScripthashListunspentResult>();
        }
        #endregion

        #region Get Server Version
        public async Task<ServerVersionResult> GetServerVersion()
        {
            var response = await Call<ServerVersionResponse>(new ServerVersionRequest().GetRequestData());
            var valid = LastCallSucceeded && response!.Result?.Length >= 2;
            return Succeeded(valid ? response!.GetResultModel() : null) ?? new ServerVersionResult();
        }
        #endregion

        #region Get Tip Height
        /// <summary>The server's last block, its height and header (blockchain.headers.subscribe), or null when it did not answer.</summary>
        public async Task<BlockchainHeadersSubscribeResult?> GetTip()
        {
            var response = await Call<BlockchainHeadersTipResponse>(new BlockchainHeadersSubscribeRequest().GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.Result : null);
        }
        #endregion

        #region Get Raw Tx
        public async Task<BlockchainTransactionGetResult> GetRawTx(string txHash)
        {
            if (string.IsNullOrEmpty(txHash))
                return new BlockchainTransactionGetResult();
            var response = await Call<BlockchainTransactionGetResponse>(new BlockchainTransactionGetRequest(txHash).GetRequestData());
            return Succeeded(LastCallSucceeded && response!.Result != null ? response.GetResultModel() : null) ?? new BlockchainTransactionGetResult();
        }
        #endregion

        #region Get Block Header Hex
        public async Task<BlockchainBlockHeaderGetResult> GetBlockHeaderHex(int height)
        {
            var response = await Call<BlockchainBlockHeaderGetResponse>(new BlockchainBlockHeaderGetRequest(height, 1).GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.Result : null);
        }

        /// <summary>Up to <paramref name="count"/> consecutive headers from <paramref name="height"/>, concatenated (80 bytes each).</summary>
        public async Task<BlockchainBlockHeaderGetResult> GetBlockHeadersHex(int height, int count)
        {
            var response = await Call<BlockchainBlockHeaderGetResponse>(new BlockchainBlockHeaderGetRequest(height, count).GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.Result : null);
        }

        #endregion

        #region Get Block Transaction  Merkle
        public async Task<BlockchainTransactionGetMerkleResult> GetBlockchainTransactionGetMerkle(string txId, int height)
        {
            var response = await Call<BlockchainTransactionGetMerkleResponse>(new BlockchainTransactionGetMerkleRequest(txId, height).GetRequestData());
            return Succeeded(LastCallSucceeded ? response!.GetResultModel() : null) ?? new BlockchainTransactionGetMerkleResult();
        }
        #endregion

        #endregion
    }
}
