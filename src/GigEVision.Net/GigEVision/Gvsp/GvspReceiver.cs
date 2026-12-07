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

    // Buffers handed back through RecycleBuffer. Callers return them from other
    // threads, so unlike _bufferPool (receive thread only) this one is locked.
    private readonly Stack<byte[]> _recycledBuffers = new();
    private readonly object _recycledSync = new();

    private GvspFrame? _latestFrame;
    private long _nextSequence;
    private long _completedFrameCount;
    private long _incompleteFrameCount;
    private long _abandonedFrameCount;
    private long _replacedFrameCount;
    private long _lastDropWarningTick = long.MinValue;
    private long _incompleteSinceWarning;
    private long _abandonedSinceWarning;
    private bool _directCopyDisabled;
    private bool _chunkPathLogged;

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
    /// Gives a frame's <see cref="GvspFrame.Data"/> buffer back so a later frame can
    /// be received into it instead of into a new array. Use it for frames that were
    /// taken or delivered and then discarded without being used, for example by a
    /// consumer that keeps the last few frames and uses only some of them: with
    /// every discarded buffer returned, receiving allocates nothing per frame.
    /// Safe to call from any thread.
    /// </summary>
    /// <remarks>
    /// The caller gives up the buffer: nothing may read or write it after this call,
    /// because the next frame may be written into it at any moment. A buffer that is
    /// not the size the stream currently needs, or that arrives when enough are
    /// already waiting, is simply dropped.
    /// </remarks>
    /// <param name="buffer">The <see cref="GvspFrame.Data"/> array of a frame this
    /// receiver produced.</param>
    public void RecycleBuffer(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.Length == 0)
            return;

        lock (_recycledSync)
        {
            if (_recycledBuffers.Count < MaxPooledBuffers)
                _recycledBuffers.Push(buffer);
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

        // A new frame is starting, so the late packets that frames with a trailer
        // were still waiting for are not coming.
        DropFramesAwaitingLatePackets();

        // A repeated leader for a block that is still pending restarts that block.
        if (_pendingFrames.Remove(header.BlockId, out var previous))
            Recycle(previous);

        var expectedLength = GetExpectedPayloadLength(leader);
        var copyDirectly = expectedLength is not null && !_directCopyDisabled;
        if (!copyDirectly && !_chunkPathLogged)
        {
            _chunkPathLogged = true;
            _logger.LogInformation(
                "GVSP frames are being reassembled from per-packet copies, which is slower and allocates per packet: {Reason} (payload type {PayloadType}, pixel format 0x{PixelFormat:X8})",
                expectedLength is null ? "the frame size cannot be computed from the leader" : "an earlier frame carried more data than its leader described",
                leader.PayloadType,
                leader.PixelFormat);
        }

        var assembly = _assemblyPool.Count > 0 ? _assemblyPool.Pop() : new FrameAssembly();
        assembly.Begin(header.BlockId, ++_nextSequence, leader, expectedLength, copyDirectly);
        _pendingFrames[header.BlockId] = assembly;
        TrimPendingFrames();
    }

    private void ProcessPayload(GvspHeader header, ReadOnlySpan<byte> packetData)
    {
        if (!_pendingFrames.TryGetValue(header.BlockId, out var assembly))
            return;

        var payload = packetData[GvspConstants.GenericHeaderSize..];
        if (!assembly.CopyDirectly)
        {
            // Total size unknown or untrustworthy: keep the individual chunks and
            // join them when the trailer arrives.
            assembly.Chunks ??= [];
            if (!assembly.Chunks.ContainsKey(header.PacketId))
                assembly.Chunks.Add(header.PacketId, payload.ToArray());
            return;
        }

        var expectedLength = assembly.ExpectedLength!.Value;
        assembly.Buffer ??= RentBuffer(expectedLength);
        assembly.AddPacket(header.PacketId, payload);

        if (assembly.Overflowed)
        {
            // The camera sent more than the leader's dimensions and pixel format
            // account for. Cutting the frame to the computed size would silently lose
            // data, so this frame is dropped and later frames keep every byte.
            if (!_directCopyDisabled)
            {
                _directCopyDisabled = true;
                _logger.LogWarning(
                    "Frame {FrameId} carries more payload than the {Expected} bytes its leader describes ({SizeX}x{SizeY}, pixel format 0x{PixelFormat:X8}); dropping it and reassembling later frames from per-packet copies",
                    assembly.BlockId,
                    expectedLength,
                    assembly.Leader.SizeX,
                    assembly.Leader.SizeY,
                    assembly.Leader.PixelFormat);
            }
        }
        else if (assembly.TrailerSeen && assembly.ReceivedBytes >= expectedLength)
        {
            // The packet the trailer overtook has arrived.
            _pendingFrames.Remove(header.BlockId);
            TryCompleteFrame(assembly);
        }
    }

    private void ProcessTrailer(GvspHeader header, ReadOnlySpan<byte> packetData)
    {
        if (!_pendingFrames.TryGetValue(header.BlockId, out var assembly))
            return;

        if (packetData.Length < GvspConstants.GenericHeaderSize + GvspConstants.ImageTrailerPayloadSize)
            return;

        if (assembly.CopyDirectly && assembly.IsValid && assembly.ReceivedBytes < assembly.ExpectedLength)
        {
            // Payload is still missing. The network may have delivered the trailer
            // ahead of the last payload packets, so keep the frame until the next
            // frame starts before giving up on it.
            assembly.TrailerSeen = true;
            return;
        }

        _pendingFrames.Remove(header.BlockId);
        TryCompleteFrame(assembly);
    }

    // Reports as incomplete every frame whose trailer arrived before all of its payload.
    private void DropFramesAwaitingLatePackets()
    {
        while (true)
        {
            FrameAssembly? stale = null;
            foreach (var candidate in _pendingFrames.Values)
            {
                if (candidate.TrailerSeen)
                {
                    stale = candidate;
                    break;
                }
            }

            if (stale is null)
                return;

            _pendingFrames.Remove(stale.BlockId);
            var blockId = stale.BlockId;
            var received = stale.ReceivedBytes;
            var expected = stale.ExpectedLength ?? 0;
            Recycle(stale);
            ReportIncomplete(blockId, received, expected);
        }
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
        if (assembly.CopyDirectly)
        {
            var expectedLength = assembly.ExpectedLength!.Value;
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
            if (assembly.ExpectedLength is { } expectedLength && frameData.Length < expectedLength)
            {
                var blockId = assembly.BlockId;
                Recycle(assembly);
                ReportIncomplete(blockId, frameData.Length, expectedLength);
                return;
            }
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

        // A failing metadata handler must not cost the frame itself.
        try
        {
            FrameCompleted?.Invoke(this, new GvspFrameInfo(frame.FrameId, frame.Timestamp, frame.PixelFormat, frame.SizeX, frame.SizeY, frameData.Length));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A FrameCompleted handler threw for frame {FrameId}", frame.FrameId);
        }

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

        lock (_recycledSync)
        {
            while (_recycledBuffers.Count > 0)
            {
                var buffer = _recycledBuffers.Pop();
                if (buffer.Length == length)
                    return buffer;
            }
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

        // A standard pixel format code is 0xCCBBNNNN: CC is 0x01 (mono) or 0x02
        // (colour), BB is the number of bits each pixel occupies in the stream. That
        // covers every standard format, packed ones included (Mono10Packed occupies
        // 12 bits). Vendor-specific codes (top bit set) do not follow the layout.
        var colorSpace = leader.PixelFormat >> 24;
        var bitsPerPixel = (leader.PixelFormat >> 16) & 0xFF;
        if (colorSpace is not (0x01 or 0x02) || bitsPerPixel is 0 or > 64)
            return null;

        var pixelCount = checked((long)leader.SizeX * leader.SizeY);
        var imageBytes = (pixelCount * bitsPerPixel + 7) / 8;
        var total = imageBytes + ((long)leader.PaddingX * leader.SizeY) + ((long)leader.PaddingY * leader.SizeX);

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

        /// <summary>True when packets are copied straight into <see cref="Buffer"/>; false when they are kept as <see cref="Chunks"/>.</summary>
        public bool CopyDirectly { get; private set; }

        /// <summary>True once the trailer has arrived while payload was still missing.</summary>
        public bool TrailerSeen { get; set; }

        /// <summary>True once a packet did not fit in the size computed from the leader.</summary>
        public bool Overflowed { get; private set; }

        public void Begin(ushort blockId, long sequence, GvspImageLeader leader, long? expectedLength, bool copyDirectly)
        {
            BlockId = blockId;
            Sequence = sequence;
            Leader = leader;
            ExpectedLength = expectedLength;
            CopyDirectly = copyDirectly;
            TrailerSeen = false;
            Overflowed = false;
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
                    if (newOffset >= buffer.Length)
                    {
                        IsValid = false;
                        return;
                    }

                    // Its padding, if any, now falls past the end of the frame.
                    var movedLength = (int)Math.Min(_onlyPacketLength, buffer.Length - newOffset);
                    buffer.AsSpan((int)oldOffset, movedLength).CopyTo(buffer.AsSpan((int)newOffset, movedLength));
                    ReceivedBytes -= _onlyPacketLength - movedLength;
                    _onlyPacketLength = movedLength;
                    MarkReceived(_onlyPacketId);
                }
            }

            var offset = (long)(packetId - 1) * _packetSize;
            if (offset >= buffer.Length)
            {
                // A packet that starts beyond the frame: the camera is sending more
                // image data than the leader accounts for, so the computed size is
                // wrong for this stream and the frame must not be delivered cut short.
                Overflowed = true;
                IsValid = false;
                return;
            }

            if (!MarkReceived(packetId))
                return;

            // Some cameras send every payload packet at the full packet size and
            // zero-fill the final one past the end of the image. A Teledyne DALSA
            // Nano-C4030 does: its 4112 x 2176 8-bit Bayer frame arrives as 999
            // packets of 8964 bytes, the last holding 1640 image bytes and 7324
            // zeros. The fill is not image data and is dropped.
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
