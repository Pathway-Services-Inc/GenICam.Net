using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GenICam.Net.GigEVision.Gvsp;

/// <summary>
/// Owns the UDP socket and GVSP receive loop for one stream channel.
/// </summary>
/// <remarks>
/// Packets are read on a dedicated thread into a single reused buffer and copied
/// straight into the frame being reassembled, so receiving allocates nothing per
/// packet. <see cref="FrameReceived"/>, <see cref="FrameCompleted"/> and
/// <see cref="PacketStatsUpdated"/> are raised on that thread: handlers must return
/// quickly or packets will back up in the socket buffer.
/// </remarks>
public sealed class GvspStreamSession : IGvspStreamSession
{
    private const int ReceiveBufferBytes = 64 * 1024 * 1024;

    /// <summary>Largest possible UDP datagram.</summary>
    private const int MaxDatagramBytes = 65536;

    /// <summary>Consecutive socket errors tolerated before the receive loop pauses between attempts.</summary>
    private const int MaxErrorsBeforeBackoff = 10;

    private const int ErrorBackoffMs = 50;

    private readonly ILogger<GvspStreamSession> _logger;
    private readonly ILogger<GvspReceiver> _receiverLogger;
    private readonly object _lifecycleSync = new();
    private Socket? _socket;
    private Thread? _receiveThread;
    private PacketCounters? _counters;
    private GvspReceiver? _receiver;
    private CancellationTokenSource? _cts;

    /// <param name="logger">Logger for session lifecycle and packet diagnostics.</param>
    /// <param name="receiverLogger">
    /// Logger for frame reassembly, including dropped-frame warnings. Without one,
    /// frames lost to packet loss are discarded silently.
    /// </param>
    public GvspStreamSession(ILogger<GvspStreamSession>? logger = null, ILogger<GvspReceiver>? receiverLogger = null)
    {
        _logger = logger ?? NullLogger<GvspStreamSession>.Instance;
        _receiverLogger = receiverLogger ?? NullLogger<GvspReceiver>.Instance;
    }

    /// <summary>Frames reassembled completely since the last <see cref="Start"/>; 0 after <see cref="Stop"/>.</summary>
    public long CompletedFrameCount => _receiver?.CompletedFrameCount ?? 0;

    /// <summary>Frames dropped since the last <see cref="Start"/> because payload packets were lost; 0 after <see cref="Stop"/>.</summary>
    public long IncompleteFrameCount => _receiver?.IncompleteFrameCount ?? 0;

    /// <summary>Frames dropped since the last <see cref="Start"/> because their trailer never arrived; 0 after <see cref="Stop"/>.</summary>
    public long AbandonedFrameCount => _receiver?.AbandonedFrameCount ?? 0;

    /// <summary>
    /// Complete frames since the last <see cref="Start"/> that a newer frame superseded before
    /// <see cref="TakeLatestFrame"/> collected them (<see cref="KeepLatestFrameOnly"/> mode); 0 after <see cref="Stop"/>.
    /// </summary>
    public long ReplacedFrameCount => _receiver?.ReplacedFrameCount ?? 0;

    /// <summary>
    /// Raised when a complete frame has been reassembled. Not raised while
    /// <see cref="KeepLatestFrameOnly"/> is true.
    /// </summary>
    public event EventHandler<GvspFrame>? FrameReceived;

    /// <summary>
    /// Raised for every completely reassembled frame, in either delivery mode, with
    /// the frame's metadata only.
    /// </summary>
    public event EventHandler<GvspFrameInfo>? FrameCompleted;

    public event EventHandler<GvspPacketStats>? PacketStatsUpdated;

    public bool IsStreaming { get; private set; }

    public int LocalPort { get; private set; }

    /// <summary>
    /// How long after <see cref="Start"/> to wait before warning that no GVSP
    /// packets have arrived. The receiver cannot distinguish "camera not sending"
    /// from "packets blocked before reaching the socket", so the warning lists
    /// the common causes. Set to 0 or a negative value to disable the warning.
    /// </summary>
    public int NoPacketWarningDelayMs { get; set; } = 5000;

    /// <summary>
    /// When true, <see cref="FrameReceived"/> is not raised. The session instead holds
    /// only the most recent complete frame until <see cref="TakeLatestFrame"/> collects
    /// it, and reuses the buffer of any frame that is superseded first. Use this when a
    /// camera free-runs faster than frames are consumed: unused frames then cost one
    /// copy and no garbage. Takes effect at the next <see cref="Start"/>.
    /// </summary>
    public bool KeepLatestFrameOnly { get; set; }

    public GvspPacketStats PacketStats => _counters?.Snapshot() ?? new GvspPacketStats(0, 0, 0, 0, 0);

    /// <summary>
    /// Returns the most recent complete frame and gives up ownership of it, or null
    /// when no new frame has completed since the last call or the session is stopped.
    /// Only meaningful while <see cref="KeepLatestFrameOnly"/> is true. Safe to call
    /// from any thread.
    /// </summary>
    public GvspFrame? TakeLatestFrame() => _receiver?.TakeLatestFrame();

    /// <summary>
    /// Gives a frame's <see cref="GvspFrame.Data"/> buffer back so a later frame can
    /// be received into it instead of into a new array. Use it for frames that were
    /// taken or delivered and then discarded without being used; with every discarded
    /// buffer returned, receiving allocates nothing per frame. Nothing may read or
    /// write the buffer after this call. Does nothing while the session is stopped.
    /// Safe to call from any thread.
    /// </summary>
    /// <param name="buffer">The <see cref="GvspFrame.Data"/> array of a frame this
    /// session produced.</param>
    public void RecycleBuffer(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        _receiver?.RecycleBuffer(buffer);
    }

    public int Start(int streamPort = 0)
    {
        lock (_lifecycleSync)
        {
            if (IsStreaming)
            {
                _logger.LogWarning("Start called while already streaming");
                return 0;
            }

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.ReceiveBufferSize = ReceiveBufferBytes;
                socket.Bind(new IPEndPoint(IPAddress.Any, streamPort));
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var receiver = new GvspReceiver(_receiverLogger) { KeepLatestFrameOnly = KeepLatestFrameOnly };
            receiver.FrameReceived += OnFrameReceived;
            receiver.FrameCompleted += OnFrameCompleted;
            var counters = new PacketCounters();

            _socket = socket;
            _receiver = receiver;
            _counters = counters;
            _cts = new CancellationTokenSource();
            LocalPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            IsStreaming = true;
            _logger.LogInformation("GVSP receiver started on local port {Port}", LocalPort);

            var port = LocalPort;
            _receiveThread = new Thread(() => ReceiveLoop(socket, receiver, counters, port))
            {
                IsBackground = true,
                Name = $"GVSP receive :{port}",
                // The loop only ever blocks in the socket, and falling behind costs whole frames.
                Priority = ThreadPriority.AboveNormal,
            };
            _receiveThread.Start();

            if (NoPacketWarningDelayMs > 0)
                _ = WarnIfNoPacketsArriveAsync(LocalPort, NoPacketWarningDelayMs, _cts.Token);
            return LocalPort;
        }
    }

    public void Stop()
    {
        Thread? receiveThread;
        lock (_lifecycleSync)
        {
            if (!IsStreaming)
                return;

            _logger.LogInformation("Stopping GVSP streaming");
            _cts?.Cancel();
            if (_receiver is not null)
            {
                _receiver.FrameReceived -= OnFrameReceived;
                _receiver.FrameCompleted -= OnFrameCompleted;
                _receiver = null;
            }

            // Closing the socket unblocks the receive thread.
            _socket?.Dispose();
            _socket = null;
            _counters = null;
            receiveThread = _receiveThread;
            _receiveThread = null;
            _cts?.Dispose();
            _cts = null;
            IsStreaming = false;
            LocalPort = 0;
        }

        // Stop may be called from a frame handler, which runs on the receive thread itself.
        if (receiveThread is not null && receiveThread != Thread.CurrentThread)
            receiveThread.Join(TimeSpan.FromSeconds(2));
    }

    private void ReceiveLoop(Socket socket, GvspReceiver receiver, PacketCounters counters, int port)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(MaxDatagramBytes, pinned: true);
        var consecutiveErrors = 0;
        var lastError = SocketError.Success;
        try
        {
            while (true)
            {
                int length;
                try
                {
                    length = socket.Receive(buffer, 0, buffer.Length, SocketFlags.None, out var error);
                    if (error != SocketError.Success)
                    {
                        if (IsSocketClosed(error))
                            break;

                        // E.g. a datagram larger than the buffer, or an ICMP error
                        // surfaced on the socket: skip it and keep receiving. An error
                        // that persists would otherwise spin this thread, so log each
                        // new error once and back off while it lasts.
                        consecutiveErrors++;
                        if (error != lastError)
                        {
                            lastError = error;
                            _logger.LogWarning("GVSP socket on port {Port} reported {Error}; continuing to receive", port, error);
                        }

                        if (consecutiveErrors >= MaxErrorsBeforeBackoff)
                            Thread.Sleep(ErrorBackoffMs);
                        continue;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                consecutiveErrors = 0;
                lastError = SocketError.Success;

                var packet = new ReadOnlySpan<byte>(buffer, 0, length);
                var count = counters.Count(packet);
                if (count <= 5 || count % 500 == 0)
                    OnUdpPacketReceived(counters.Snapshot(), length, port);

                try
                {
                    receiver.ProcessPacket(packet);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing GVSP packet");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GVSP receive loop terminated with error");
        }
    }

    private static bool IsSocketClosed(SocketError error) => error is
        SocketError.OperationAborted or
        SocketError.Interrupted or
        SocketError.NotSocket or
        SocketError.Shutdown or
        SocketError.InvalidArgument;

    private void OnFrameReceived(object? sender, GvspFrame frame)
    {
        FrameReceived?.Invoke(this, frame);
    }

    private void OnFrameCompleted(object? sender, GvspFrameInfo info)
    {
        FrameCompleted?.Invoke(this, info);
    }

    private void OnUdpPacketReceived(GvspPacketStats stats, int packetLength, int port)
    {
        if (stats.ReceivedPacketCount == 1)
            _logger.LogInformation("First GVSP packet received on port {Port} ({Length} bytes)", port, packetLength);
        else if (stats.ReceivedPacketCount <= 5 && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("GVSP UDP packet {PacketCount}: {Length} bytes", stats.ReceivedPacketCount, packetLength);

        PacketStatsUpdated?.Invoke(this, stats);
    }

    private async Task WarnIfNoPacketsArriveAsync(int localPort, int delayMs, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delayMs, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return; // Session stopped before the deadline — nothing to warn about.
        }

        if (IsStreaming && PacketStats.ReceivedPacketCount == 0)
        {
            _logger.LogWarning(
                "No GVSP packets received on local port {Port} within {DelayMs} ms of starting the receiver. " +
                "Common causes: an inbound UDP firewall rule is missing or blocked for this process; " +
                "a vendor GigE Vision filter driver (e.g. Sapera LT, Vimba) is bound to the adapter and intercepting the stream; " +
                "the camera's GevSCPSPacketSize exceeds the network path MTU (jumbo frames not enabled end-to-end); " +
                "or acquisition was never started on the camera.",
                localPort,
                delayMs);
        }
    }

    public void Dispose() => Stop();

    /// <summary>Per-start packet counters, written only by the receive thread.</summary>
    /// <remarks>
    /// Counted in 64 bits: a camera sends about 10,000 packets a second, which would
    /// overflow 32 bits within days. <see cref="GvspPacketStats"/> reports 32-bit
    /// values, so each value in a snapshot rolls over to 0 after <see cref="int.MaxValue"/>
    /// and never goes negative. Each counter rolls over on its own, so around a
    /// rollover the per-type counts need not add up to the total.
    /// </remarks>
    private sealed class PacketCounters
    {
        private long _receivedPacketCount;
        private long _leaderCount;
        private long _trailerCount;
        private long _payloadCount;
        private long _otherCount;

        public GvspPacketStats Snapshot() => new(
            Wrap(Volatile.Read(ref _receivedPacketCount)),
            Wrap(Volatile.Read(ref _leaderCount)),
            Wrap(Volatile.Read(ref _payloadCount)),
            Wrap(Volatile.Read(ref _trailerCount)),
            Wrap(Volatile.Read(ref _otherCount)));

        // 0 .. int.MaxValue, then 0 again.
        internal static int Wrap(long value) => (int)(value % ((long)int.MaxValue + 1));

        /// <summary>Counts one packet and returns the total received so far.</summary>
        public long Count(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < GvspConstants.GenericHeaderSize)
            {
                _otherCount++;
            }
            else
            {
                switch ((GvspPacketType)packet[4])
                {
                    case GvspPacketType.Payload:
                        _payloadCount++;
                        break;
                    case GvspPacketType.Leader:
                        _leaderCount++;
                        break;
                    case GvspPacketType.Trailer:
                        _trailerCount++;
                        break;
                    default:
                        _otherCount++;
                        break;
                }
            }

            return ++_receivedPacketCount;
        }
    }
}
