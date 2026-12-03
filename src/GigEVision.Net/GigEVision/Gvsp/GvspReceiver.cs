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
/// <para>
/// Image payloads of a known pixel format are copied straight into a frame-sized
/// buffer as each packet arrives, so the receive path allocates nothing per packet.
/// Buffers of frames that are dropped, or replaced in <see cref="KeepLatestFrameOnly"/>
/// mode before anyone took them, are reused for later frames.
/// </para>
/// </remarks>
public class GvspReceiver : IDisposable
{
    private const int MaxPendingFrames = 4;

    /// <summary>Frame buffers kept for reuse: one per pending frame plus the latest-frame slot and a spare.</summary>
    private const int MaxPooledBuffers = MaxPendingFrames + 2;

    /// <summary>
    /// Minimum time between dropped-frame warnings. A stream that loses packets can
    /// drop every frame, so warnings are summarized rather than logged per frame.
    /// </summary>
    private const long DropWarningIntervalMs = 5000;

    private readonly IUdpTransport? _transport;
    private readonly ILogger<GvspReceiver> _logger;
    private readonly Dictionary<ushort, FrameAssembly> _pendingFrames = new();
    private readonly Stack<FrameAssembly> _assemblyPool = new();
    private readonly Stack<byte[]> _bufferPool = new();
    private readonly object _latestSync = new();

    private GvspFrame? _latestFrame;
    private long _nextSequence;
    private long _completedFrameCount;
    private long _incompleteFrameCount;
    private long _abandonedFrameCount;
    private long _replacedFrameCount;
    private long _lastDropWarningTick = long.MinValue;
    private long _incompleteSinceWarning;
    private long _abandonedSinceWarning;

    /// <summary>
    /// Raised when a complete frame has been reassembled. Not raised while
    /// <see cref="KeepLatestFrameOnly"/> is true; use <see cref="FrameCompleted"/> and
    /// <see cref="TakeLatestFrame"/> instead.
    /// </summary>
    public event EventHandler<GvspFrame>? FrameReceived;

    /// <summary>
    /// Raised for every completely reassembled frame, in either delivery mode, with
    /// the frame's metadata only. Runs on the receive thread; keep handlers short.
    /// </summary>
    public event EventHandler<GvspFrameInfo>? FrameCompleted;

    /// <summary>
    /// When true, completed frames are not raised through <see cref="FrameReceived"/>.
    /// Instead the receiver holds only the most recent complete frame until
    /// <see cref="TakeLatestFrame"/> collects it; a frame that is superseded before it
    /// is taken has its buffer reused, so a free-running camera whose frames are mostly
    /// unused creates no garbage. Set before receiving starts.
    /// </summary>
    public bool KeepLatestFrameOnly { get; set; }

    /// <summary>Frames reassembled completely.</summary>
    public long CompletedFrameCount => Interlocked.Read(ref _completedFrameCount);

    /// <summary>Frames whose trailer arrived but whose payload was short (lost payload packets).</summary>
    public long IncompleteFrameCount => Interlocked.Read(ref _incompleteFrameCount);

    /// <summary>
    /// Frames abandoned because their trailer never arrived before newer frames
    /// pushed them out of the pending-frame window (lost trailer or a burst of loss).
    /// </summary>
    public long AbandonedFrameCount => Interlocked.Read(ref _abandonedFrameCount);

    /// <summary>
    /// Complete frames that were superseded by a newer frame before
    /// <see cref="TakeLatestFrame"/> collected them (<see cref="KeepLatestFrameOnly"/> mode).
    /// </summary>
    public long ReplacedFrameCount => Interlocked.Read(ref _replacedFrameCount);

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
    /// Creates a receiver that is fed packets directly through <see cref="ProcessPacket"/>
    /// by an owner that runs its own receive loop.
    /// </summary>
    internal GvspReceiver(ILogger<GvspReceiver>? logger)
    {
        _logger = logger ?? NullLogger<GvspReceiver>.Instance;
    }

    /// <summary>
    /// Returns the most recent complete frame and gives up ownership of it, or null
    /// when no new frame has completed since the last call. Only meaningful while
    /// <see cref="KeepLatestFrameOnly"/> is true. Safe to call from any thread.
    /// </summary>
    public GvspFrame? TakeLatestFrame()
    {
        lock (_latestSync)
        {
            var frame = _latestFrame;
            _latestFrame = null;
            return frame;
        }
    }

    /// <summary>
    /// Starts receiving and reassembling GVSP packets. Runs until cancelled.
    /// </summary>
    /// <param name="cancellationToken">Token to stop receiving.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_transport is null)
            throw new InvalidOperationException("This receiver has no transport; its owner feeds it packets directly.");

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
    /// Processes a single GVSP packet. The packet is not retained, so the caller may
    /// reuse its buffer as soon as this returns. Not thread-safe: call from one thread.
    /// </summary>
    internal void ProcessPacket(ReadOnlySpan<byte> packetData)
    {
        if (packetData.Length < GvspConstants.GenericHeaderSize)
        {
            _logger.LogWarning("Packet too small ({Length} bytes), ignoring", packetData.Length);
            return;
        }

        var header = GvspHeader.FromBytes(packetData);

        switch (header.PacketType)
        {
            case GvspPacketType.Payload:
                ProcessPayload(header, packetData);
                break;

            case GvspPacketType.Leader:
                ProcessLeader(header, packetData);
                break;

            case GvspPacketType.Trailer:
                ProcessTrailer(header, packetData);
                break;
        }
    }

    private void ProcessLeader(GvspHeader header, ReadOnlySpan<byte> packetData)
    {
        var leaderPayload = packetData[GvspConstants.GenericHeaderSize..];
        if (leaderPayload.Length < GvspConstants.ImageLeaderPayloadSize)
            return;

        var leader = GvspImageLeader.FromBytes(leaderPayload);

        // A repeated leader for a block that is still pending restarts that block.
        if (_pendingFrames.Remove(header.BlockId, out var previous))
            Recycle(previous);

        var assembly = _assemblyPool.Count > 0 ? _assemblyPool.Pop() : new FrameAssembly();
        assembly.Begin(header.BlockId, ++_nextSequence, leader, GetExpectedPayloadLength(leader));
        _pendingFrames[header.BlockId] = assembly;
        TrimPendingFrames();
    }

    private void ProcessPayload(GvspHeader header, ReadOnlySpan<byte> packetData)
    {
        if (!_pendingFrames.TryGetValue(header.BlockId, out var assembly))
            return;

        var payload = packetData[GvspConstants.GenericHeaderSize..];
        if (assembly.ExpectedLength is null)
        {
            // Unknown total size (non-image payload or unrecognized pixel format):
            // keep the individual chunks and join them when the trailer arrives.
            assembly.Chunks ??= [];
            if (!assembly.Chunks.ContainsKey(header.PacketId))
                assembly.Chunks.Add(header.PacketId, payload.ToArray());
            return;
        }

        assembly.Buffer ??= RentBuffer(assembly.ExpectedLength.Value);
        assembly.AddPacket(header.PacketId, payload);
    }

    private void ProcessTrailer(GvspHeader header, ReadOnlySpan<byte> packetData)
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

        FrameAssembly? oldest = null;
        foreach (var candidate in _pendingFrames.Values)
        {
            if (oldest is null || candidate.Sequence < oldest.Sequence)
                oldest = candidate;
        }

        if (oldest is null || !_pendingFrames.Remove(oldest.BlockId))
            return;

        var blockId = oldest.BlockId;
        Recycle(oldest);

        Interlocked.Increment(ref _abandonedFrameCount);
        _abandonedSinceWarning++;
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Dropping incomplete frame {FrameId}: pending frame limit exceeded", blockId);
        WarnDroppedFramesIfDue(blockId, null, null);
    }

    // Summarizes drops at most once per DropWarningIntervalMs. Only called from the
    // receive loop, so the since-warning counters need no locking. The description of
    // the latest drop is only formatted when a warning is actually written.
    private void WarnDroppedFramesIfDue(ushort blockId, long? actualLength, long? expectedLength)
    {
        var now = Environment.TickCount64;
        if (_lastDropWarningTick != long.MinValue && now - _lastDropWarningTick < DropWarningIntervalMs)
            return;

        var elapsed = _lastDropWarningTick == long.MinValue ? (long?)null : now - _lastDropWarningTick;
        _lastDropWarningTick = now;

        var latest = actualLength is null
            ? $"frame {blockId} never received its trailer"
            : $"frame {blockId} payload {actualLength} < {expectedLength} bytes";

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
        byte[] frameData;
        if (assembly.ExpectedLength is { } expectedLength)
        {
            if (!assembly.IsValid || assembly.ReceivedBytes < expectedLength)
            {
                var received = assembly.ReceivedBytes;
                var blockId = assembly.BlockId;
                Recycle(assembly);
                ReportIncomplete(blockId, received, expectedLength);
                return;
            }

            // Ownership of the buffer passes to the frame.
            frameData = assembly.Buffer!;
            assembly.Buffer = null;
        }
        else
        {
            frameData = JoinChunks(assembly.Chunks);
        }

        var leader = assembly.Leader;
        var frameId = assembly.BlockId;
        Recycle(assembly);

        var frame = new GvspFrame
        {
            FrameId = frameId,
            PayloadType = leader.PayloadType,
            PixelFormat = leader.PixelFormat,
            SizeX = leader.SizeX,
            SizeY = leader.SizeY,
            OffsetX = leader.OffsetX,
            OffsetY = leader.OffsetY,
            PaddingX = leader.PaddingX,
            PaddingY = leader.PaddingY,
            Timestamp = leader.Timestamp,
            Data = frameData,
        };

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Frame {FrameId} assembled: {SizeX}x{SizeY}, {DataLength} bytes", frame.FrameId, frame.SizeX, frame.SizeY, frameData.Length);
        Interlocked.Increment(ref _completedFrameCount);

        var keepLatestOnly = KeepLatestFrameOnly;
        if (keepLatestOnly)
        {
            GvspFrame? replaced;
            lock (_latestSync)
            {
                replaced = _latestFrame;
                _latestFrame = frame;
            }

            // Nobody took the previous frame, so nothing else references its buffer.
            if (replaced is not null)
            {
                Interlocked.Increment(ref _replacedFrameCount);
                ReturnBuffer(replaced.Data);
            }
        }

        FrameCompleted?.Invoke(this, new GvspFrameInfo(frame.FrameId, frame.Timestamp, frame.PixelFormat, frame.SizeX, frame.SizeY, frameData.Length));

        if (!keepLatestOnly)
            FrameReceived?.Invoke(this, frame);
    }

    private void ReportIncomplete(ushort blockId, long actualLength, long expectedLength)
    {
        Interlocked.Increment(ref _incompleteFrameCount);
        _incompleteSinceWarning++;
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Dropping incomplete frame {FrameId}: payload {Actual} < {Expected} bytes", blockId, actualLength, expectedLength);
        WarnDroppedFramesIfDue(blockId, actualLength, expectedLength);
    }

    private static byte[] JoinChunks(Dictionary<uint, byte[]>? chunks)
    {
        if (chunks is null || chunks.Count == 0)
            return [];

        var totalLength = 0;
        foreach (var data in chunks.Values)
            totalLength += data.Length;

        var frameData = new byte[totalLength];
        var offset = 0;
        foreach (var data in chunks.OrderBy(chunk => chunk.Key).Select(chunk => chunk.Value))
        {
            data.CopyTo(frameData, offset);
            offset += data.Length;
        }

        return frameData;
    }

    private byte[] RentBuffer(long length)
    {
        // A stream's frame size only changes when the camera is reconfigured, so
        // buffers of any other size are simply discarded.
        while (_bufferPool.Count > 0)
        {
            var buffer = _bufferPool.Pop();
            if (buffer.Length == length)
                return buffer;
        }

        return new byte[length];
    }

    private void ReturnBuffer(byte[] buffer)
    {
        if (buffer.Length > 0 && _bufferPool.Count < MaxPooledBuffers)
            _bufferPool.Push(buffer);
    }

    private void Recycle(FrameAssembly assembly)
    {
        if (assembly.Buffer is not null)
        {
            ReturnBuffer(assembly.Buffer);
            assembly.Buffer = null;
        }

        assembly.Chunks = null;
        if (_assemblyPool.Count < MaxPendingFrames + 1)
            _assemblyPool.Push(assembly);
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

        var total = imageBytes.Value + ((long)leader.PaddingX * leader.SizeY) + ((long)leader.PaddingY * leader.SizeX);

        // An empty or absurdly large frame cannot use a preallocated buffer; fall back to chunk joining.
        return total is > 0 and <= int.MaxValue / 2 ? total : null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _transport?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// One frame being reassembled. Instances and their bookkeeping arrays are reused
    /// across frames.
    /// </summary>
    private sealed class FrameAssembly
    {
        private ulong[] _received = [];
        private int _packetSize;
        private int _packetCount;
        private uint _onlyPacketId;
        private int _onlyPacketLength;

        public ushort BlockId { get; private set; }
        public long Sequence { get; private set; }
        public GvspImageLeader Leader { get; private set; }

        /// <summary>Total payload bytes of the frame, or null when it cannot be known up front.</summary>
        public long? ExpectedLength { get; private set; }

        /// <summary>Frame-sized destination buffer (known-length frames only).</summary>
        public byte[]? Buffer { get; set; }

        /// <summary>Per-packet chunks (unknown-length frames only).</summary>
        public Dictionary<uint, byte[]>? Chunks { get; set; }

        public long ReceivedBytes { get; private set; }

        /// <summary>False once the packets seen cannot belong to one consistently sized frame.</summary>
        public bool IsValid { get; private set; }

        public void Begin(ushort blockId, long sequence, GvspImageLeader leader, long? expectedLength)
        {
            BlockId = blockId;
            Sequence = sequence;
            Leader = leader;
            ExpectedLength = expectedLength;
            Buffer = null;
            Chunks = null;
            ReceivedBytes = 0;
            IsValid = true;
            _packetSize = 0;
            _packetCount = 0;
        }

        /// <summary>
        /// Copies one payload packet to its place in <see cref="Buffer"/>. Every payload
        /// packet of a block carries the same number of bytes except the last, so a
        /// packet's offset is (packetId - 1) * packetSize.
        /// </summary>
        public void AddPacket(uint packetId, ReadOnlySpan<byte> payload)
        {
            if (!IsValid || packetId == 0 || payload.Length == 0)
                return;

            var buffer = Buffer!;
            if (_packetSize == 0)
            {
                SetPacketSize(payload.Length, buffer.Length);
            }
            else if (payload.Length > _packetSize)
            {
                // The packet size was learned from a shorter packet. That is only
                // legitimate when the block's final (short) packet arrived first.
                if (_packetCount > 1)
                {
                    IsValid = false;
                    return;
                }

                var oldOffset = (long)(_onlyPacketId - 1) * _packetSize;
                SetPacketSize(payload.Length, buffer.Length);

                if (_packetCount == 1)
                {
                    // Move that packet to where the real packet size puts it.
                    var newOffset = (long)(_onlyPacketId - 1) * _packetSize;
                    if (newOffset + _onlyPacketLength > buffer.Length)
                    {
                        IsValid = false;
                        return;
                    }

                    buffer.AsSpan((int)oldOffset, _onlyPacketLength).CopyTo(buffer.AsSpan((int)newOffset, _onlyPacketLength));
                    MarkReceived(_onlyPacketId);
                }
            }

            var offset = (long)(packetId - 1) * _packetSize;
            if (offset >= buffer.Length)
                return;

            if (!MarkReceived(packetId))
                return;

            // Bytes beyond the expected frame size (which a conforming camera never sends) are ignored.
            var length = (int)Math.Min(payload.Length, buffer.Length - offset);
            payload[..length].CopyTo(buffer.AsSpan((int)offset, length));
            ReceivedBytes += length;
            if (++_packetCount == 1)
            {
                _onlyPacketId = packetId;
                _onlyPacketLength = length;
            }
        }

        // Sizes and clears the received-packet bitmap for the given packet size.
        private void SetPacketSize(int packetSize, int frameLength)
        {
            _packetSize = packetSize;
            var packets = (frameLength + packetSize - 1) / packetSize;
            var words = (packets + 64) / 64;
            if (_received.Length < words)
                _received = new ulong[words];
            else
                Array.Clear(_received, 0, _received.Length);
        }

        /// <summary>Returns false when the packet was already received (or is out of range).</summary>
        private bool MarkReceived(uint packetId)
        {
            var word = (int)(packetId >> 6);
            if (word >= _received.Length)
                return false;

            var bit = 1UL << (int)(packetId & 63);
            if ((_received[word] & bit) != 0)
                return false;

            _received[word] |= bit;
            return true;
        }
    }
}
