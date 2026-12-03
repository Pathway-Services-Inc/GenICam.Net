using GenICam.Net.GigEVision.Gvcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GenICam.Net.GigEVision.Gvsp;

/// <summary>
/// Receives GVSP packets over UDP and reassembles them into complete image frames.
/// Raises <see cref="FrameReceived"/> when a full frame (leader + payload + trailer) is assembled.
/// </summary>
/// <remarks>
/// <para><b>Usage:</b></para>
/// <code>
/// var receiver = new GvspReceiver(udpTransport);
/// receiver.FrameReceived += (sender, frame) =&gt;
///     Console.WriteLine($"Frame {frame.FrameId}: {frame.SizeX}x{frame.SizeY}");
/// await receiver.StartAsync(cancellationToken);
/// </code>
/// </remarks>
public class GvspReceiver : IDisposable
{
    private const int MaxPendingFrames = 4;

    /// <summary>
    /// Minimum time between dropped-frame warnings. A stream that loses packets can
    /// drop every frame, so warnings are summarized rather than logged per frame.
    /// </summary>
    private const long DropWarningIntervalMs = 5000;

    private readonly IUdpTransport _transport;
    private readonly ILogger<GvspReceiver> _logger;
    private readonly Dictionary<ushort, FrameAssembly> _pendingFrames = new();

    private long _completedFrameCount;
    private long _incompleteFrameCount;
    private long _abandonedFrameCount;
    private long _lastDropWarningTick = long.MinValue;
    private long _incompleteSinceWarning;
    private long _abandonedSinceWarning;

    /// <summary>Raised when a complete frame has been reassembled.</summary>
    public event EventHandler<GvspFrame>? FrameReceived;

    /// <summary>Frames reassembled completely and raised through <see cref="FrameReceived"/>.</summary>
    public long CompletedFrameCount => Interlocked.Read(ref _completedFrameCount);

    /// <summary>Frames whose trailer arrived but whose payload was short (lost payload packets).</summary>
    public long IncompleteFrameCount => Interlocked.Read(ref _incompleteFrameCount);

    /// <summary>
    /// Frames abandoned because their trailer never arrived before newer frames
    /// pushed them out of the pending-frame window (lost trailer or a burst of loss).
    /// </summary>
    public long AbandonedFrameCount => Interlocked.Read(ref _abandonedFrameCount);

    /// <summary>
    /// Creates a new GVSP receiver.
    /// </summary>
    /// <param name="transport">UDP transport for receiving stream packets.</param>
    /// <param name="logger">Optional logger instance.</param>
    public GvspReceiver(IUdpTransport transport, ILogger<GvspReceiver>? logger = null)
    {
        _transport = transport;
        _logger = logger ?? NullLogger<GvspReceiver>.Instance;
    }

    /// <summary>
    /// Starts receiving and reassembling GVSP packets. Runs until cancelled.
    /// </summary>
    /// <param name="cancellationToken">Token to stop receiving.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("GVSP receive loop started");
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await _transport.ReceiveAsync(cancellationToken);
                ProcessPacket(result.Buffer);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("GVSP receive loop cancelled");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error receiving GVSP packet");
            }
        }
    }

    /// <summary>
    /// Processes a single GVSP packet. Can be called directly for testing without async receive loop.
    /// </summary>
    internal void ProcessPacket(byte[] packetData)
    {
        if (packetData.Length < GvspConstants.GenericHeaderSize)
        {
            _logger.LogWarning("Packet too small ({Length} bytes), ignoring", packetData.Length);
            return;
        }

        var header = GvspHeader.FromBytes(packetData);

        switch (header.PacketType)
        {
            case GvspPacketType.Leader:
                ProcessLeader(header, packetData);
                break;

            case GvspPacketType.Payload:
                ProcessPayload(header, packetData);
                break;

            case GvspPacketType.Trailer:
                ProcessTrailer(header, packetData);
                break;
        }
    }

    private void ProcessLeader(GvspHeader header, byte[] packetData)
    {
        var leaderPayload = packetData.AsSpan(GvspConstants.GenericHeaderSize);
        if (leaderPayload.Length < GvspConstants.ImageLeaderPayloadSize)
            return;

        var leader = GvspImageLeader.FromBytes(leaderPayload);

        _pendingFrames[header.BlockId] = new FrameAssembly
        {
            BlockId = header.BlockId,
            Leader = leader,
        };
        TrimPendingFrames();
    }

    private void ProcessPayload(GvspHeader header, byte[] packetData)
    {
        if (!_pendingFrames.TryGetValue(header.BlockId, out var assembly))
            return;

        if (assembly.PayloadChunks.ContainsKey(header.PacketId))
            return;

        var payloadData = packetData.AsSpan(GvspConstants.GenericHeaderSize).ToArray();
        assembly.PayloadChunks.Add(header.PacketId, payloadData);
    }

    private void ProcessTrailer(GvspHeader header, byte[] packetData)
    {
        if (!_pendingFrames.TryGetValue(header.BlockId, out var assembly))
            return;

        if (packetData.Length < GvspConstants.GenericHeaderSize + GvspConstants.ImageTrailerPayloadSize)
            return;

        _pendingFrames.Remove(header.BlockId);
        TryCompleteFrame(assembly);
    }

    private void TrimPendingFrames()
    {
        if (_pendingFrames.Count <= MaxPendingFrames)
            return;

        var oldest = _pendingFrames.Values.MinBy(assembly => assembly.Sequence);
        if (oldest is null)
            return;

        if (_pendingFrames.Remove(oldest.BlockId))
        {
            Interlocked.Increment(ref _abandonedFrameCount);
            _abandonedSinceWarning++;
            _logger.LogDebug(
                "Dropping incomplete frame {FrameId}: pending frame limit exceeded",
                oldest.BlockId);
            WarnDroppedFramesIfDue($"frame {oldest.BlockId} never received its trailer");
        }
    }

    // Summarizes drops at most once per DropWarningIntervalMs. Only called from the
    // receive loop, so the since-warning counters need no locking.
    private void WarnDroppedFramesIfDue(string latest)
    {
        var now = Environment.TickCount64;
        if (_lastDropWarningTick != long.MinValue && now - _lastDropWarningTick < DropWarningIntervalMs)
            return;

        var elapsed = _lastDropWarningTick == long.MinValue ? (long?)null : now - _lastDropWarningTick;
        _lastDropWarningTick = now;

        _logger.LogWarning(
            "Dropped {Incomplete} incomplete frame(s) (short payload) and {Abandoned} frame(s) missing their trailer {Window}; latest: {Latest}. Totals: {Completed} completed, {TotalIncomplete} incomplete, {TotalAbandoned} abandoned",
            _incompleteSinceWarning,
            _abandonedSinceWarning,
            elapsed is null ? "since the stream started" : $"in the last {elapsed.Value / 1000.0:0.0} s",
            latest,
            CompletedFrameCount,
            IncompleteFrameCount,
            AbandonedFrameCount);

        _incompleteSinceWarning = 0;
        _abandonedSinceWarning = 0;
    }

    private void TryCompleteFrame(FrameAssembly assembly)
    {
        var totalLength = 0;
        foreach (var data in assembly.PayloadChunks.Values)
            totalLength += data.Length;

        var frameData = new byte[totalLength];
        var offset = 0;
        foreach (var data in assembly.PayloadChunks.OrderBy(chunk => chunk.Key).Select(chunk => chunk.Value))
        {
            data.CopyTo(frameData, offset);
            offset += data.Length;
        }

        var expectedLength = GetExpectedPayloadLength(assembly.Leader);
        if (expectedLength is not null && frameData.Length < expectedLength.Value)
        {
            Interlocked.Increment(ref _incompleteFrameCount);
            _incompleteSinceWarning++;
            _logger.LogDebug("Dropping incomplete frame {FrameId}: payload {Actual} < {Expected} bytes",
                assembly.BlockId, frameData.Length, expectedLength.Value);
            WarnDroppedFramesIfDue($"frame {assembly.BlockId} payload {frameData.Length} < {expectedLength.Value} bytes");
            return;
        }

        var frame = new GvspFrame
        {
            FrameId = assembly.BlockId,
            PayloadType = assembly.Leader.PayloadType,
            PixelFormat = assembly.Leader.PixelFormat,
            SizeX = assembly.Leader.SizeX,
            SizeY = assembly.Leader.SizeY,
            OffsetX = assembly.Leader.OffsetX,
            OffsetY = assembly.Leader.OffsetY,
            PaddingX = assembly.Leader.PaddingX,
            PaddingY = assembly.Leader.PaddingY,
            Timestamp = assembly.Leader.Timestamp,
            Data = frameData,
        };

        _logger.LogDebug("Frame {FrameId} assembled: {SizeX}x{SizeY}, {DataLength} bytes", frame.FrameId, frame.SizeX, frame.SizeY, frameData.Length);
        Interlocked.Increment(ref _completedFrameCount);
        FrameReceived?.Invoke(this, frame);
    }

    private static long? GetExpectedPayloadLength(GvspImageLeader leader)
    {
        if (leader.PayloadType != GvspPayloadType.Image)
            return null;

        var pixelCount = checked((long)leader.SizeX * leader.SizeY);
        var imageBytes = leader.PixelFormat switch
        {
            0x01080001 or 0x01080008 or 0x01080009 or 0x0108000A or 0x0108000B => pixelCount,
            0x01100003 or 0x01100005 or 0x01100007 => pixelCount * 2,
            0x010C0004 => (pixelCount * 10 + 7) / 8,
            0x010C0006 => (pixelCount * 12 + 7) / 8,
            0x02180014 or 0x02180015 => pixelCount * 3,
            0x02200016 or 0x02200017 => pixelCount * 4,
            _ => (long?)null,
        };

        if (imageBytes is null)
            return null;

        return imageBytes.Value + ((long)leader.PaddingX * leader.SizeY) + ((long)leader.PaddingY * leader.SizeX);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _transport.Dispose();
        GC.SuppressFinalize(this);
    }

    private class FrameAssembly
    {
        private static long _nextSequence;

        public ushort BlockId { get; init; }
        public long Sequence { get; } = Interlocked.Increment(ref _nextSequence);
        public GvspImageLeader Leader { get; set; }
        public Dictionary<uint, byte[]> PayloadChunks { get; } = [];
    }
}
