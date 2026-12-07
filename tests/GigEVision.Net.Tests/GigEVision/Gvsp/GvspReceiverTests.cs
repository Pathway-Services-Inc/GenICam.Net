using GenICam.Net.GigEVision.Gvsp;

namespace GenICam.Net.Tests.GigEVision.Gvsp;

[TestFixture]
public class GvspReceiverTests
{
    private static byte[] BuildLeaderPacket(
        ushort blockId,
        uint sizeX,
        uint sizeY,
        uint pixelFormat = 0x01080001,
        ushort paddingX = 0,
        ushort paddingY = 0)
    {
        var header = new GvspHeader(0, blockId, GvspPacketType.Leader, 0);
        var leader = new GvspImageLeader(GvspPayloadType.Image, 0, pixelFormat, sizeX, sizeY, 0, 0, paddingX, paddingY);

        var headerBytes = header.ToBytes();
        var leaderBytes = leader.ToBytes();

        var packet = new byte[headerBytes.Length + leaderBytes.Length];
        headerBytes.CopyTo(packet, 0);
        leaderBytes.CopyTo(packet, headerBytes.Length);
        return packet;
    }

    private static byte[] BuildPayloadPacket(ushort blockId, uint packetId, byte[] data)
    {
        var header = new GvspHeader(0, blockId, GvspPacketType.Payload, packetId);
        var headerBytes = header.ToBytes();

        var packet = new byte[headerBytes.Length + data.Length];
        headerBytes.CopyTo(packet, 0);
        data.CopyTo(packet, headerBytes.Length);
        return packet;
    }

    private static byte[] BuildTrailerPacket(ushort blockId, uint sizeY)
    {
        var header = new GvspHeader(0, blockId, GvspPacketType.Trailer, 0);
        var trailer = new GvspImageTrailer(GvspPayloadType.Image, sizeY);

        var headerBytes = header.ToBytes();
        var trailerBytes = trailer.ToBytes();

        var packet = new byte[headerBytes.Length + trailerBytes.Length];
        headerBytes.CopyTo(packet, 0);
        trailerBytes.CopyTo(packet, headerBytes.Length);
        return packet;
    }

    private static byte[] BuildMalformedTrailerPacket(ushort blockId)
        => new GvspHeader(0, blockId, GvspPacketType.Trailer, 0).ToBytes();

    [Test]
    public void ProcessPacket_CompleteFrame_RaisesEvent()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        GvspFrame? receivedFrame = null;
        receiver.FrameReceived += (_, frame) => receivedFrame = frame;

        // Send leader
        receiver.ProcessPacket(BuildLeaderPacket(1, 4, 2));

        // Send 2 payload packets (4 bytes each = 4*2 = 8 bytes total for 4x2 image)
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 10, 20, 30, 40 }));
        receiver.ProcessPacket(BuildPayloadPacket(1, 2, new byte[] { 50, 60, 70, 80 }));

        // No frame yet
        Assert.That(receivedFrame, Is.Null);

        // Send trailer → triggers frame assembly
        receiver.ProcessPacket(BuildTrailerPacket(1, 2));

        Assert.That(receivedFrame, Is.Not.Null);
        Assert.That(receivedFrame!.FrameId, Is.EqualTo(1));
        Assert.That(receivedFrame.SizeX, Is.EqualTo(4));
        Assert.That(receivedFrame.SizeY, Is.EqualTo(2));
        Assert.That(receivedFrame.Data, Is.EqualTo(new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 }));
    }

    [Test]
    public void ProcessPacket_OutOfOrderPayload_ReassemblesCorrectly()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        GvspFrame? receivedFrame = null;
        receiver.FrameReceived += (_, frame) => receivedFrame = frame;

        // Leader
        receiver.ProcessPacket(BuildLeaderPacket(1, 2, 1));

        // Send payloads out of order (packet 2 before packet 1)
        receiver.ProcessPacket(BuildPayloadPacket(1, 2, new byte[] { 0xBB }));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0xAA }));

        // Trailer
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        Assert.That(receivedFrame, Is.Not.Null);
        // Should be sorted by packetId: 1 (0xAA) then 2 (0xBB)
        Assert.That(receivedFrame!.Data, Is.EqualTo(new byte[] { 0xAA, 0xBB }));
    }

    [Test]
    public void ProcessPacket_DuplicatePayloadPacket_IgnoresDuplicate()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        GvspFrame? receivedFrame = null;
        receiver.FrameReceived += (_, frame) => receivedFrame = frame;

        receiver.ProcessPacket(BuildLeaderPacket(1, 4, 1));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0x10, 0x11 }));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0xEE, 0xEF }));
        receiver.ProcessPacket(BuildPayloadPacket(1, 2, new byte[] { 0x12, 0x13 }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        Assert.That(receivedFrame, Is.Not.Null);
        Assert.That(receivedFrame!.Data, Is.EqualTo(new byte[] { 0x10, 0x11, 0x12, 0x13 }));
    }

    [Test]
    public void ProcessPacket_TrailerWithoutLeader_NoEvent()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        GvspFrame? receivedFrame = null;
        receiver.FrameReceived += (_, frame) => receivedFrame = frame;

        // Trailer without leader → ignored
        receiver.ProcessPacket(BuildTrailerPacket(99, 100));

        Assert.That(receivedFrame, Is.Null);
    }

    [Test]
    public void ProcessPacket_NewLeaderAfterMissingTrailer_DropsPreviousFrame()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        receiver.ProcessPacket(BuildLeaderPacket(1, 2, 1));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0xAA, 0xBB }));

        receiver.ProcessPacket(BuildLeaderPacket(2, 2, 1));

        Assert.That(frames, Is.Empty);
    }

    [Test]
    public void ProcessPacket_TrailerWithShortPayload_DropsFrame()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        receiver.ProcessPacket(BuildLeaderPacket(1, 4, 2));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0xAA, 0xBB }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 2));

        Assert.That(frames, Is.Empty);
    }

    [Test]
    public void ProcessPacket_MalformedTrailer_DoesNotCompleteFrame()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        receiver.ProcessPacket(BuildLeaderPacket(1, 2, 1));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0xAA, 0xBB }));
        receiver.ProcessPacket(BuildMalformedTrailerPacket(1));

        Assert.That(frames, Is.Empty);
    }

    [Test]
    public void ProcessPacket_Mono12Packed_UsesPackedPayloadLength()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        GvspFrame? receivedFrame = null;
        receiver.FrameReceived += (_, frame) => receivedFrame = frame;

        receiver.ProcessPacket(BuildLeaderPacket(1, 5, 1, pixelFormat: 0x010C0006));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        Assert.That(receivedFrame, Is.Not.Null);
        Assert.That(receivedFrame!.Data, Has.Length.EqualTo(8));
    }

    [Test]
    public void ProcessPacket_PaddedMono8_RequiresPaddingBytes()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        receiver.ProcessPacket(BuildLeaderPacket(1, 4, 2, paddingX: 2));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 2));

        Assert.That(frames, Is.Empty);
    }

    [Test]
    public void ProcessPacket_TooShort_Ignored()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        GvspFrame? receivedFrame = null;
        receiver.FrameReceived += (_, frame) => receivedFrame = frame;

        // Too short to be a valid packet
        receiver.ProcessPacket(new byte[] { 0, 1, 2 });

        Assert.That(receivedFrame, Is.Null);
    }

    [Test]
    public void ProcessPacket_MultipleFrames_RaisesSeparateEvents()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        // Frame 1
        receiver.ProcessPacket(BuildLeaderPacket(1, 2, 1));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0x11, 0x12 }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        // Frame 2
        receiver.ProcessPacket(BuildLeaderPacket(2, 3, 1));
        receiver.ProcessPacket(BuildPayloadPacket(2, 1, new byte[] { 0x22, 0x33, 0x44 }));
        receiver.ProcessPacket(BuildTrailerPacket(2, 1));

        Assert.That(frames, Has.Count.EqualTo(2));
        Assert.That(frames[0].FrameId, Is.EqualTo(1));
        Assert.That(frames[0].Data, Is.EqualTo(new byte[] { 0x11, 0x12 }));
        Assert.That(frames[1].FrameId, Is.EqualTo(2));
        Assert.That(frames[1].Data, Is.EqualTo(new byte[] { 0x22, 0x33, 0x44 }));
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<GvspReceiver>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Test]
    public void ProcessPacket_CountsCompletedIncompleteAndAbandonedFrames()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        using var receiver = new GvspReceiver(transport);

        // Complete frame.
        receiver.ProcessPacket(BuildLeaderPacket(1, 2, 1));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 0x11, 0x12 }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        // Short payload: trailer arrives but a payload packet was lost.
        receiver.ProcessPacket(BuildLeaderPacket(2, 4, 1));
        receiver.ProcessPacket(BuildPayloadPacket(2, 1, new byte[] { 0x22 }));
        receiver.ProcessPacket(BuildTrailerPacket(2, 1));

        // Frame 3 never gets a trailer; leaders for frames 4-7 push it out of the pending window.
        receiver.ProcessPacket(BuildLeaderPacket(3, 2, 1));
        for (ushort id = 4; id <= 7; id++)
            receiver.ProcessPacket(BuildLeaderPacket(id, 2, 1));

        Assert.That(receiver.CompletedFrameCount, Is.EqualTo(1));
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(1));
        Assert.That(receiver.AbandonedFrameCount, Is.EqualTo(1));
    }

    [Test]
    public void ProcessPacket_RepeatedDrops_LogsOneSummarizedWarning()
    {
        var transport = new Tests.GigEVision.Gvcp.FakeUdpTransport();
        var logger = new CapturingLogger();
        using var receiver = new GvspReceiver(transport, logger);

        for (ushort id = 1; id <= 10; id++)
        {
            receiver.ProcessPacket(BuildLeaderPacket(id, 4, 1));
            receiver.ProcessPacket(BuildPayloadPacket(id, 1, new byte[] { 0x01 }));
            receiver.ProcessPacket(BuildTrailerPacket(id, 1));
        }

        // A short frame is given up on when the next frame starts.
        receiver.ProcessPacket(BuildLeaderPacket(11, 4, 1));

        var warnings = logger.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).ToList();
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(10));
        Assert.That(warnings, Has.Count.EqualTo(1), "drops within the warning interval are summarized, not logged per frame");
        Assert.That(warnings[0].Message, Does.Contain("Dropped 1 incomplete frame(s)"));
    }

    private static byte[] Pattern(int length, int seed)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
            data[i] = (byte)(i * 31 + seed);
        return data;
    }

    // Sends a (length x 1) Mono8 frame as packets of packetSize bytes, in the given packet order.
    private static void SendFrame(GvspReceiver receiver, ushort blockId, byte[] image, int packetSize, IEnumerable<int>? order = null)
    {
        var packetCount = (image.Length + packetSize - 1) / packetSize;
        receiver.ProcessPacket(BuildLeaderPacket(blockId, (uint)image.Length, 1));
        foreach (var index in order ?? Enumerable.Range(0, packetCount))
        {
            var offset = index * packetSize;
            var length = Math.Min(packetSize, image.Length - offset);
            receiver.ProcessPacket(BuildPayloadPacket(blockId, (uint)(index + 1), image.AsSpan(offset, length).ToArray()));
        }
        receiver.ProcessPacket(BuildTrailerPacket(blockId, 1));
    }

    [Test]
    public void ProcessPacket_ManyPacketsShuffled_ReassemblesExactly()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        GvspFrame? received = null;
        receiver.FrameReceived += (_, frame) => received = frame;

        var image = Pattern(10_007, 3); // not a multiple of the packet size: short final packet
        var order = Enumerable.Range(0, 101).OrderBy(i => (i * 37) % 101).ToList();
        SendFrame(receiver, 1, image, 100, order);

        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Data, Is.EqualTo(image));
    }

    [Test]
    public void ProcessPacket_ShortFinalPacketArrivesFirst_ReassemblesExactly()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        GvspFrame? received = null;
        receiver.FrameReceived += (_, frame) => received = frame;

        var image = Pattern(250, 9); // packets of 100, 100, 50
        SendFrame(receiver, 1, image, 100, new[] { 2, 0, 1 });

        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Data, Is.EqualTo(image));
    }

    [Test]
    public void ProcessPacket_LostPacketInLargeFrame_DropsFrameAndNextFrameIsClean()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        var first = Pattern(1000, 1);
        SendFrame(receiver, 1, first, 100, Enumerable.Range(0, 10).Where(i => i != 4));

        // The dropped frame's buffer is reused; the next frame must not show its bytes.
        var second = Pattern(1000, 77);
        SendFrame(receiver, 2, second, 100);

        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(1));
        Assert.That(frames, Has.Count.EqualTo(1));
        Assert.That(frames[0].Data, Is.EqualTo(second));
    }

    [Test]
    public void ProcessPacket_DeliveredFramesDoNotShareBuffers()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        var images = Enumerable.Range(0, 6).Select(i => Pattern(500, i * 11)).ToList();
        for (var i = 0; i < images.Count; i++)
            SendFrame(receiver, (ushort)(i + 1), images[i], 64);

        Assert.That(frames, Has.Count.EqualTo(images.Count));
        for (var i = 0; i < images.Count; i++)
            Assert.That(frames[i].Data, Is.EqualTo(images[i]), $"frame {i} was overwritten by a later frame");
    }

    [Test]
    public void KeepLatestFrameOnly_HoldsNewestFrameAndDoesNotRaiseFrameReceived()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport()) { KeepLatestFrameOnly = true };
        var raised = 0;
        var completed = new List<GvspFrameInfo>();
        receiver.FrameReceived += (_, _) => raised++;
        receiver.FrameCompleted += (_, info) => completed.Add(info);

        Assert.That(receiver.TakeLatestFrame(), Is.Null);

        var images = Enumerable.Range(0, 5).Select(i => Pattern(300, i * 7)).ToList();
        for (var i = 0; i < 3; i++)
            SendFrame(receiver, (ushort)(i + 1), images[i], 64);

        var taken = receiver.TakeLatestFrame();
        Assert.That(taken, Is.Not.Null);
        Assert.That(taken!.FrameId, Is.EqualTo(3));
        Assert.That(taken.Data, Is.EqualTo(images[2]));
        Assert.That(receiver.TakeLatestFrame(), Is.Null, "a frame is handed out once");

        // Frames received after the take reuse buffers, but never the taken frame's.
        SendFrame(receiver, 4, images[3], 64);
        SendFrame(receiver, 5, images[4], 64);

        Assert.That(taken.Data, Is.EqualTo(images[2]), "a taken frame must not be overwritten");
        Assert.That(receiver.TakeLatestFrame()!.Data, Is.EqualTo(images[4]));
        Assert.That(raised, Is.EqualTo(0));
        Assert.That(completed.Select(c => c.FrameId), Is.EqualTo(new ushort[] { 1, 2, 3, 4, 5 }));
        Assert.That(receiver.CompletedFrameCount, Is.EqualTo(5));
        Assert.That(receiver.ReplacedFrameCount, Is.EqualTo(3));
    }

    // A consumer that takes every frame and discards most of them unused must be
    // able to run without the receiver allocating a buffer per frame.
    [Test]
    public void RecycleBuffer_TakenFrameGivenBack_NextFrameIsReceivedIntoItsBuffer()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport()) { KeepLatestFrameOnly = true };
        var images = Enumerable.Range(0, 3).Select(i => Pattern(300, i * 7)).ToList();

        SendFrame(receiver, 1, images[0], 64);
        var first = receiver.TakeLatestFrame()!.Data;
        receiver.RecycleBuffer(first);

        SendFrame(receiver, 2, images[1], 64);
        var second = receiver.TakeLatestFrame()!;

        Assert.That(second.Data, Is.SameAs(first));
        Assert.That(second.Data, Is.EqualTo(images[1]));
    }

    [Test]
    public void RecycleBuffer_NotCalled_TakenFrameKeepsItsBuffer()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport()) { KeepLatestFrameOnly = true };
        var images = Enumerable.Range(0, 2).Select(i => Pattern(300, i * 7)).ToList();

        SendFrame(receiver, 1, images[0], 64);
        var first = receiver.TakeLatestFrame()!;
        SendFrame(receiver, 2, images[1], 64);
        var second = receiver.TakeLatestFrame()!;

        Assert.That(second.Data, Is.Not.SameAs(first.Data));
        Assert.That(first.Data, Is.EqualTo(images[0]));
    }

    // The frame size changes when the camera is reconfigured; a buffer of the old
    // size must not be used for a frame of the new size.
    [Test]
    public void RecycleBuffer_BufferOfAnotherSize_IsNotUsed()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport()) { KeepLatestFrameOnly = true };
        var small = Pattern(200, 3);
        var large = Pattern(300, 5);

        SendFrame(receiver, 1, small, 64);
        var first = receiver.TakeLatestFrame()!.Data;
        receiver.RecycleBuffer(first);

        SendFrame(receiver, 2, large, 64);
        var second = receiver.TakeLatestFrame()!;

        Assert.That(second.Data, Is.EqualTo(large));
        Assert.That(second.Data, Is.Not.SameAs(first));
    }

    [Test]
    public void RecycleBuffer_ManyMoreThanAreNeeded_KeepsOnlyAFew()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport()) { KeepLatestFrameOnly = true };
        var returned = Enumerable.Range(0, 50).Select(_ => new byte[300]).ToList();
        foreach (var buffer in returned)
            receiver.RecycleBuffer(buffer);

        // Take every frame so nothing but the recycled buffers can be reused.
        var reused = 0;
        for (var i = 0; i < 50; i++)
        {
            SendFrame(receiver, (ushort)(i + 1), Pattern(300, i), 64);
            var data = receiver.TakeLatestFrame()!.Data;
            if (returned.Any(buffer => ReferenceEquals(buffer, data)))
                reused++;
        }

        Assert.That(reused, Is.InRange(1, 10));
    }

    [Test]
    public void RecycleBuffer_Null_Throws()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());

        Assert.That(() => receiver.RecycleBuffer(null!), Throws.ArgumentNullException);
    }

    [Test]
    public void ProcessPacket_UnknownPixelFormat_JoinsChunksInPacketOrder()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        GvspFrame? received = null;
        receiver.FrameReceived += (_, frame) => received = frame;

        receiver.ProcessPacket(BuildLeaderPacket(1, 4, 1, pixelFormat: 0x7FFF0001));
        receiver.ProcessPacket(BuildPayloadPacket(1, 2, new byte[] { 3, 4, 5 }));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, new byte[] { 1, 2 }));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Data, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
    }

    [TestCase(0x010C0004u, 4u, 6, TestName = "Mono10Packed occupies 12 bits per pixel")]
    [TestCase(0x01100011u, 3u, 6, TestName = "BayerRG12 occupies 16 bits per pixel")]
    [TestCase(0x0210001Fu, 3u, 6, TestName = "YUV422_8_UYVY occupies 16 bits per pixel")]
    public void ProcessPacket_FrameSizeComesFromBitsPerPixel(uint pixelFormat, uint sizeX, int expectedBytes)
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        // One byte short: must be treated as incomplete.
        var data = Pattern(expectedBytes, 5);
        receiver.ProcessPacket(BuildLeaderPacket(1, sizeX, 1, pixelFormat));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, data[..(expectedBytes - 1)]));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));

        // Exactly the expected size: delivered whole.
        receiver.ProcessPacket(BuildLeaderPacket(2, sizeX, 1, pixelFormat));
        receiver.ProcessPacket(BuildPayloadPacket(2, 1, data));
        receiver.ProcessPacket(BuildTrailerPacket(2, 1));

        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(1));
        Assert.That(frames, Has.Count.EqualTo(1));
        Assert.That(frames[0].Data, Is.EqualTo(data));
    }

    [Test]
    public void ProcessPacket_MorePayloadThanLeaderDescribes_IsNeverDeliveredTruncated()
    {
        var logger = new CapturingLogger();
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport(), logger);
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        // The leader describes 4 bytes but the camera sends 6: a whole packet too many.
        var data = new byte[] { 1, 2, 3, 4, 5, 6 };
        for (ushort id = 1; id <= 3; id++)
        {
            receiver.ProcessPacket(BuildLeaderPacket(id, 4, 1));
            receiver.ProcessPacket(BuildPayloadPacket(id, 1, data[..2]));
            receiver.ProcessPacket(BuildPayloadPacket(id, 2, data[2..4]));
            receiver.ProcessPacket(BuildPayloadPacket(id, 3, data[4..]));
            receiver.ProcessPacket(BuildTrailerPacket(id, 1));
        }

        // The first frame exposes the mismatch and is dropped; later frames keep every byte.
        Assert.That(frames.Select(f => f.FrameId), Is.EqualTo(new ushort[] { 2, 3 }));
        Assert.That(frames.Select(f => f.Data), Has.All.EqualTo(data));
        Assert.That(
            logger.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("more payload")),
            Is.EqualTo(1));
    }

    // Seen on a Teledyne DALSA Nano-C4030: the last payload packet is sent at the full
    // packet size, zero-filled past the end of the image.
    [TestCase(false, TestName = "Padded final packet, packets in order")]
    [TestCase(true, TestName = "Padded final packet arrives first")]
    public void ProcessPacket_FinalPacketPaddedPastImage_DeliversImageOnFastPath(bool finalPacketFirst)
    {
        var logger = new CapturingLogger();
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport(), logger);
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        var image = Pattern(250, 8); // packets of 100, 100, then 50 image bytes zero-filled to 100
        var padded = image[200..].Concat(new byte[50]).ToArray();
        for (ushort id = 1; id <= 2; id++)
        {
            receiver.ProcessPacket(BuildLeaderPacket(id, 250, 1));
            if (finalPacketFirst)
                receiver.ProcessPacket(BuildPayloadPacket(id, 3, padded));
            receiver.ProcessPacket(BuildPayloadPacket(id, 1, image[..100]));
            receiver.ProcessPacket(BuildPayloadPacket(id, 2, image[100..200]));
            if (!finalPacketFirst)
                receiver.ProcessPacket(BuildPayloadPacket(id, 3, padded));
            receiver.ProcessPacket(BuildTrailerPacket(id, 1));
        }

        Assert.That(frames, Has.Count.EqualTo(2));
        Assert.That(frames.Select(f => f.Data), Has.All.EqualTo(image));
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(0));
        Assert.That(
            logger.Entries.Any(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Information),
            Is.False,
            "padding must not be reported as a size mismatch or switch the stream to per-packet copies");
    }

    [Test]
    public void ProcessPacket_TrailerArrivesBeforeLastPayload_CompletesWhenPayloadArrives()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        var image = Pattern(250, 4); // packets of 100, 100, 50
        receiver.ProcessPacket(BuildLeaderPacket(1, 250, 1));
        receiver.ProcessPacket(BuildPayloadPacket(1, 1, image[..100]));
        receiver.ProcessPacket(BuildPayloadPacket(1, 2, image[100..200]));
        receiver.ProcessPacket(BuildTrailerPacket(1, 1));
        Assert.That(frames, Is.Empty);

        receiver.ProcessPacket(BuildPayloadPacket(1, 3, image[200..]));

        Assert.That(frames, Has.Count.EqualTo(1));
        Assert.That(frames[0].Data, Is.EqualTo(image));
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(0));

        // A later frame is unaffected.
        SendFrame(receiver, 2, image, 100);
        Assert.That(frames, Has.Count.EqualTo(2));
    }

    [Test]
    public void ProcessPacket_PayloadStillMissingWhenNextFrameStarts_CountsFrameIncompleteOnce()
    {
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport());
        var frames = new List<GvspFrame>();
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        var image = Pattern(250, 4);
        SendFrame(receiver, 1, image, 100, new[] { 0, 1 });
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(0), "the frame waits for a late packet until the next frame starts");

        receiver.ProcessPacket(BuildLeaderPacket(2, 250, 1));
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(1));

        // The missing packet turning up now must not resurrect the frame.
        receiver.ProcessPacket(BuildPayloadPacket(1, 3, image[200..]));
        Assert.That(frames, Is.Empty);
        Assert.That(receiver.IncompleteFrameCount, Is.EqualTo(1));
    }

    [Test]
    public void FrameCompleted_HandlerThrows_FrameIsStillDelivered()
    {
        var logger = new CapturingLogger();
        using var receiver = new GvspReceiver(new Tests.GigEVision.Gvcp.FakeUdpTransport(), logger);
        var frames = new List<GvspFrame>();
        receiver.FrameCompleted += (_, _) => throw new InvalidOperationException("handler bug");
        receiver.FrameReceived += (_, frame) => frames.Add(frame);

        var image = Pattern(250, 6);
        SendFrame(receiver, 1, image, 100);

        Assert.That(frames, Has.Count.EqualTo(1));
        Assert.That(frames[0].Data, Is.EqualTo(image));
        Assert.That(logger.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error), Is.True);
    }
}
