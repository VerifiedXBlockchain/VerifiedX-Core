using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Options;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// One connection of a port with limits, from its admission until its socket is closed. The server is done with a
    /// connection's requests before its caller has the answers: up to 64 KB wait in the server, and as much as the send
    /// buffer takes in the system, for as long as the caller does not read. A port's connection guard
    /// (<see cref="P2PConnectionLimits.Guard"/>, <see cref="Bitcoin.FROST.FrostConnectionLimits.Guard"/>) therefore
    /// gives a place back only after <see cref="FinishAsync"/>, when the answers have arrived or were dropped and nothing
    /// of the connection is left. On Linux the system says what has arrived. Elsewhere the server's own part is waited for
    /// and up to one send buffer stays with the system, uncounted.
    /// How much the system holds for a connection is limited too, where it grew to several MB each way when left to itself: of
    /// its answers, and of its requests that the server has not read, 256 KB each, and 416 KB each for a known caster's or
    /// validator's (<see cref="BufferBytes"/>, <see cref="KnownBufferBytes"/>). The server itself takes up to
    /// <see cref="ReadAheadBytes"/> of requests. A port whose every place is held by callers that send and do not read takes no
    /// more than that for each: 0.5 MB of the system, 0.8 MB for a known one, and 0.3 MB of the server.
    /// </summary>
    internal sealed class ConnectionEnd
    {
        /// <summary>How long a caller may take nothing of what still waits for it once its requests are done.</summary>
        internal static readonly TimeSpan NothingReadFor = TimeSpan.FromSeconds(5);
        /// <summary>The slowest a caller may read what still waits, after <see cref="NothingReadFor"/> of grace: what a FROST answer asks for too.</summary>
        internal const int SlowestBytesPerSecond = 16 * 1024;
        /// <summary>
        /// What the system takes of an answer before its caller has read any of it, and of a request before the server has. Linux
        /// sets aside twice as much, for its own bookkeeping. A caller 200 ms away still gets about 0.6 MB a second or more over
        /// one connection, and sends about 0.45.
        /// </summary>
        internal const int BufferBytes = 128 * 1024;
        /// <summary>
        /// The same for a known caster's or validator's connection, so that a block between distant ones is not held up: the
        /// most that Linux allows without a change to its settings.
        /// </summary>
        internal const int KnownBufferBytes = 208 * 1024;
        /// <summary>What the server takes of a connection's requests before it gets to them, where it took 1 MB. No request line or header is as long.</summary>
        internal const int ReadAheadBytes = 256 * 1024;
        /// <summary>What the server keeps of an answer that the system does not take yet: its own default. A request is done when no more than that is left.</summary>
        private const int ServersPartBytes = 64 * 1024;
        /// <summary>How long a server that stops waits for what a connection still has inside it.</summary>
        private const int StoppingMs = 1000;

        /// <summary>Whether the system says how much of what was sent has arrived. Tests set it to false.</summary>
        internal static bool SystemKnowsWhatArrived = OperatingSystem.IsLinux();

        /// <summary>The connection for the server to serve: the one taken over, as <see cref="ServedConnection"/>.</summary>
        internal ConnectionContext Connection { get; }

        private readonly ConnectionContext _connection;
        private readonly Socket? _socket;
        private readonly IDuplexPipe? _transport;
        private readonly CountedOutput? _output;
        private readonly int _bufferBytes;
        private readonly OwnLifetime? _lifetime;

        private ConnectionEnd(ConnectionContext connection, bool isKnown)
        {
            Connection = _connection = connection;
            if (connection.Features.Get<IConnectionLifetimeNotificationFeature>() is { } servers)
                connection.Features.Set<IConnectionLifetimeNotificationFeature>(_lifetime = new OwnLifetime(servers.ConnectionClosedRequested));
            _socket = connection.Features.Get<IConnectionSocketFeature>()?.Socket;
            if (_socket == null) return;
            _bufferBytes = isKnown ? KnownBufferBytes : BufferBytes;
            LimitWhatTheSystemHolds(_socket, _bufferBytes);
            _transport = connection.Transport;
            _output = new CountedOutput(_transport.Output);
            connection.Transport = new CountedTransport(_transport.Input, _output);
            Connection = new ServedConnection(this);
        }

        /// <summary>
        /// For a port whose guard uses this class: its connections have the limits of <see cref="BufferBytes"/> and
        /// <see cref="ReadAheadBytes"/> from their first byte on. The server reads from a connection before the guard has it, and
        /// on a busy machine a caller could send several MB in between, which no later limit takes back.
        /// </summary>
        internal static void LimitFromTheStart(KestrelServerOptions options)
        {
            var transport = options.ApplicationServices.GetRequiredService<IOptions<SocketTransportOptions>>().Value;
            transport.MaxReadBufferSize = ReadAheadBytes;
            transport.CreateBoundListenSocket = endpoint =>
            {
                var listener = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                LimitWhatTheSystemHolds(listener, BufferBytes); // each connection it accepts begins with its settings
                return listener;
            };
        }

        private static void LimitWhatTheSystemHolds(Socket socket, int bytes)
        {
            const int Tcp = 6, WindowClamp = 10;
            try
            {
                socket.SendBufferSize = bytes;
                socket.ReceiveBufferSize = bytes;
                // With its receive buffer set, a connection lets its caller send no more ahead than the first 64 KB. This opens
                // it to what the buffer has room for: without it a distant caller sends at half the speed.
                if (OperatingSystem.IsLinux()) socket.SetRawSocketOption(Tcp, WindowClamp, BitConverter.GetBytes(bytes));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // closed already
        }

        /// <summary>
        /// Takes a connection over that has just been admitted, before anything is read from it or sent: as a known caster's or
        /// validator's (<paramref name="isKnown"/>), or as anybody else's.
        /// </summary>
        internal static ConnectionEnd Begin(ConnectionContext connection, bool isKnown) => new(connection, isKnown);

        /// <summary>
        /// Ends the connection once nothing is served on it any more, and returns when its socket is closed. What still waits
        /// for the caller is sent, for as long as the caller reads it: when it takes nothing for <see cref="NothingReadFor"/>, or
        /// takes longer than that and <see cref="SlowestBytesPerSecond"/> give it, the rest is dropped. A server that stops does
        /// not wait. Never throws.
        /// </summary>
        /// <param name="waitForCaller">
        /// False for a connection whose one answer is so small that the system may keep it: the server closes the socket itself, as
        /// soon as this returns, whatever its caller reads.
        /// </param>
        internal async Task FinishAsync(bool waitForCaller = true)
        {
            if (_socket == null || !waitForCaller) return;
            var stopping = _lifetime?.ServerStops ?? default;

            SendWhatWasWritten();
            var began = Environment.TickCount64;
            var lastTaken = began;
            long arrivedBefore = -1, longest = 0;
            for (var round = 0; !stopping.IsCancellationRequested; round++)
            {
                if (!TryLook(out var open, out var arrived) || !open) break;
                var left = _output!.Written - arrived;
                if (left <= 0) break;
                var now = Environment.TickCount64;
                if (arrivedBefore < 0) longest = (long)NothingReadFor.TotalMilliseconds + left * 1000 / SlowestBytesPerSecond;
                if (arrived != arrivedBefore) (arrivedBefore, lastTaken) = (arrived, now);
                if (now - lastTaken >= NothingReadFor.TotalMilliseconds || now - began >= longest)
                {
                    CutOff();
                    return;
                }
                try { await PauseAsync(round, stopping); }
                catch (OperationCanceledException) { }
            }
            await CloseInOrderAsync(stopping.IsCancellationRequested ? StoppingMs : (int)NothingReadFor.TotalMilliseconds);
        }

        /// <summary>
        /// Lets the connection end by itself: after the answer it is serving, or now if it serves none. What it has sent still
        /// arrives, which it does not when the connection is cut off. False when there is no server to ask.
        /// </summary>
        internal bool AskToEnd()
        {
            _lifetime?.RequestClose();
            return _lifetime != null;
        }

        /// <summary>Whether something that was sent has not arrived yet. False where the system does not say.</summary>
        internal bool IsStillSending => _socket != null && TryLook(out var open, out var arrived) && open && _output!.Written > arrived;

        /// <summary>Closes the socket as soon as the system has everything, and cuts the connection off if that takes longer than <paramref name="withinMs"/>.</summary>
        private async Task CloseInOrderAsync(int withinMs)
        {
            _transport!.Output.Complete(); // the server closes the socket after the last of it
            var began = Environment.TickCount64;
            for (var round = 0; !_socket!.SafeHandle.IsClosed; round++)
            {
                if (Environment.TickCount64 - began >= withinMs)
                {
                    CutOff();
                    return;
                }
                await PauseAsync(round);
            }
        }

        /// <summary>Between two looks: hardly any time at first, when the server needs a moment to send, and up to a tenth of a second later.</summary>
        private static async Task PauseAsync(int round, CancellationToken until = default)
        {
            const int AtOnce = 10;
            if (round < AtOnce) await Task.Yield();
            else await Task.Delay(Math.Min(1 << Math.Min(round - AtOnce, 7), 100), until);
        }

        private void CutOff() => CutOff(_connection, new ConnectionAbortedException("The end of its answers was not read."));

        /// <summary>Closes a connection at once, whatever it is doing. What still waits for its caller is dropped, so nothing is left of it.</summary>
        internal static void CutOff(ConnectionContext connection, ConnectionAbortedException why)
        {
            // Without this the system may keep what waits, and go on sending it after the socket is closed.
            try { if (connection.Features.Get<IConnectionSocketFeature>()?.Socket is { } socket) socket.LingerState = new LingerOption(true, 0); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // closed already
            connection.Abort(why);
        }

        /// <summary>
        /// The caller has ended its own sending, or the whole connection. The server writes no more then, and would close the
        /// socket. An answer that is done, or nearly, stays for <see cref="FinishAsync"/> instead. One with more left than the
        /// buffers hold would not get there whole, and would stay in memory for longer than its request: it is dropped.
        /// </summary>
        private void CallerEnded()
        {
            if (!TryLook(out var open, out var arrived) || !open) _connection.Abort(null!);
            else if (_output!.Written - arrived > _bufferBytes + ServersPartBytes) CutOff();
            else _output.WaitNoMore();
        }

        /// <summary>What was written and not sent on its way goes out, as it would when the server ends the output itself.</summary>
        private void SendWhatWasWritten()
        {
            // Not waited for: a caller that does not read holds it up. Its result says nothing more than TryLook does.
            try { if (_transport!.Output.UnflushedBytes > 0) _ = _transport.Output.FlushAsync(); }
            catch (InvalidOperationException) { } // the output has ended: the socket is closed
        }

        /// <summary>
        /// Whether the connection is <paramref name="open"/>, and how many bytes have <paramref name="arrived"/> at its other side
        /// (Linux: TCP_INFO, tcpi_state and tcpi_bytes_acked). False where the system does not say.
        /// </summary>
        private bool TryLook(out bool open, out long arrived)
        {
            const int Tcp = 6, TcpInfo = 11, StateClosed = 7, BytesAckedAt = 120;
            (open, arrived) = (false, 0);
            if (!SystemKnowsWhatArrived) return false;
            Span<byte> info = stackalloc byte[BytesAckedAt + sizeof(long)];
            try
            {
                if (_socket!.GetRawSocketOption(Tcp, TcpInfo, info) < info.Length) return false;
            }
            catch (ObjectDisposedException) { return true; }
            catch (SocketException) { return false; }
            open = info[0] != StateClosed;
            arrived = BitConverter.ToInt64(info[BytesAckedAt..]);
            return true;
        }

        /// <summary>
        /// What tells the server to take no more requests of a connection: <see cref="AskToEnd"/>, or that the server stops. The
        /// connection comes with one signal for both, which could not say afterwards that the server stops as well.
        /// </summary>
        private sealed class OwnLifetime : IConnectionLifetimeNotificationFeature
        {
            private readonly CancellationTokenSource _ends;

            internal OwnLifetime(CancellationToken serverStops)
            {
                ServerStops = serverStops;
                ConnectionClosedRequested = (_ends = CancellationTokenSource.CreateLinkedTokenSource(serverStops)).Token;
            }

            internal CancellationToken ServerStops { get; }
            public CancellationToken ConnectionClosedRequested { get; set; }
            public void RequestClose() => _ends.Cancel();
        }

        /// <summary>
        /// The connection as the server sees it. When a caller has ended its own sending, the server closes the socket at once
        /// (Abort without a reason), with the end of an answer still on its way and uncounted: <see cref="CallerEnded"/> decides.
        /// </summary>
        private sealed class ServedConnection : ConnectionContext
        {
            private readonly ConnectionEnd _end;
            private readonly ConnectionContext _connection;

            internal ServedConnection(ConnectionEnd end) { (_end, _connection) = (end, end._connection); }

            public override void Abort(ConnectionAbortedException? abortReason)
            {
                if (abortReason != null) CutOff(_connection, abortReason);
                else _end.CallerEnded();
            }

            public override string ConnectionId { get => _connection.ConnectionId; set => _connection.ConnectionId = value; }
            public override IFeatureCollection Features => _connection.Features;
            public override IDictionary<object, object?> Items { get => _connection.Items; set => _connection.Items = value; }
            public override IDuplexPipe Transport { get => _connection.Transport; set => _connection.Transport = value; }
            public override CancellationToken ConnectionClosed { get => _connection.ConnectionClosed; set => _connection.ConnectionClosed = value; }
            public override EndPoint? LocalEndPoint { get => _connection.LocalEndPoint; set => _connection.LocalEndPoint = value; }
            public override EndPoint? RemoteEndPoint { get => _connection.RemoteEndPoint; set => _connection.RemoteEndPoint = value; }
            public override ValueTask DisposeAsync() => _connection.DisposeAsync();
        }

        private sealed record CountedTransport(PipeReader Input, PipeWriter Output) : IDuplexPipe;

        /// <summary>The connection's output, with a count of what was written to it. Only <see cref="FinishAsync"/> ends it.</summary>
        private sealed class CountedOutput : PipeWriter
        {
            private readonly PipeWriter _to;
            private long _written;
            private volatile bool _waitsNoMore;

            internal CountedOutput(PipeWriter to) { _to = to; }
            internal long Written => Interlocked.Read(ref _written);

            /// <summary>
            /// From now on, and for a flush that waits already, the server is not held up by a caller that does not read. It takes
            /// the output for ended, as when the socket is closed. What it still writes goes out in <see cref="FinishAsync"/>.
            /// </summary>
            internal void WaitNoMore()
            {
                _waitsNoMore = true;
                _to.CancelPendingFlush();
            }

            public override void Advance(int bytes)
            {
                Interlocked.Add(ref _written, bytes);
                _to.Advance(bytes);
            }

            public override Memory<byte> GetMemory(int sizeHint = 0) => _to.GetMemory(sizeHint);
            public override Span<byte> GetSpan(int sizeHint = 0) => _to.GetSpan(sizeHint);
            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
                _waitsNoMore ? new(new FlushResult(isCanceled: false, isCompleted: true)) : _to.FlushAsync(cancellationToken);
            public override void CancelPendingFlush() => _to.CancelPendingFlush();
            public override void Complete(Exception? exception = null) { }
            public override bool CanGetUnflushedBytes => _to.CanGetUnflushedBytes;
            public override long UnflushedBytes => _to.UnflushedBytes;
        }
    }
}
