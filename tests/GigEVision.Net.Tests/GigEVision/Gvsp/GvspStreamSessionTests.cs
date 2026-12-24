using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using GenICam.Net.GigEVision.Gvsp;
using Microsoft.Extensions.Logging;

namespace GenICam.Net.Tests.GigEVision.Gvsp;

[TestFixture]
public class GvspStreamSessionTests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    [Test]
    public async Task Start_NoPacketsArrive_LogsWarningAfterDelay()
    {
        var logger = new CapturingLogger<GvspStreamSession>();
        using var session = new GvspStreamSession(logger) { NoPacketWarningDelayMs = 100 };

        session.Start(0);
        await Task.Delay(500);

        Assert.That(
            logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("No GVSP packets received")),
            Is.True,
            "A no-packets warning should be logged when nothing arrives within the delay.");
    }

    [Test]
    public async Task Start_PacketArrives_DoesNotWarnAndLogsFirstPacket()
    {
        var logger = new CapturingLogger<GvspStreamSession>();
        using var session = new GvspStreamSession(logger) { NoPacketWarningDelayMs = 300 };

        var port = session.Start(0);

        using var sender = new UdpClient();
        await sender.SendAsync(new byte[] { 1, 2, 3, 4 }, 4, new IPEndPoint(IPAddress.Loopback, port));

        // Wait for the packet to be counted, then past the warning deadline.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (session.PacketStats.ReceivedPacketCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await Task.Delay(500);

        Assert.That(session.PacketStats.ReceivedPacketCount, Is.GreaterThan(0),
            "The test packet should have been received.");
        Assert.That(
            logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("No GVSP packets received")),
            Is.False,
            "No warning should be logged when a packet arrives in time.");
        Assert.That(
            logger.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("First GVSP packet received")),
            Is.True,
            "The first packet should be logged at information level.");
    }

    [Test]
    public async Task Stop_BeforeWarningDeadline_DoesNotWarn()
    {
        var logger = new CapturingLogger<GvspStreamSession>();
        using var session = new GvspStreamSession(logger) { NoPacketWarningDelayMs = 200 };

        session.Start(0);
        session.Stop();
        await Task.Delay(500);

        Assert.That(
            logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("No GVSP packets received")),
            Is.False,
            "Stopping before the deadline should suppress the no-packets warning.");
    }

    private static byte[] Packet(GvspPacketType type, ushort blockId, uint packetId, byte[] body)
    {
        var header = new GvspHeader(0, blockId, type, packetId).ToBytes();
        return [.. header, .. body];
    }

    // Windows loopback can deliver back-to-back datagrams out of order when the
    // machine is busy, so each packet is sent only once the session has counted the
    // previous one. That keeps the arrival order, and so the test, deterministic.
    private static void SendInOrder(GvspStreamSession session, UdpClient sender, IPEndPoint endPoint, byte[] packet)
    {
        var expected = session.PacketStats.ReceivedPacketCount + 1;
        sender.Send(packet, packet.Length, endPoint);
        Assert.That(
            SpinWait.SpinUntil(() => session.PacketStats.ReceivedPacketCount >= expected, TimeSpan.FromSeconds(5)),
            Is.True,
            "The session should receive every packet sent over loopback.");
    }

    private static void SendFrame(GvspStreamSession session, UdpClient sender, int port, ushort blockId, byte[] image, int packetSize)
    {
        var endPoint = new IPEndPoint(IPAddress.Loopback, port);
        var leader = new GvspImageLeader(GvspPayloadType.Image, blockId, 0x01080001, (uint)image.Length, 1, 0, 0, 0, 0).ToBytes();
        SendInOrder(session, sender, endPoint, Packet(GvspPacketType.Leader, blockId, 0, leader));
        uint id = 1;
        for (var offset = 0; offset < image.Length; offset += packetSize, id++)
        {
            var body = image.AsSpan(offset, Math.Min(packetSize, image.Length - offset)).ToArray();
            SendInOrder(session, sender, endPoint, Packet(GvspPacketType.Payload, blockId, id, body));
        }
        SendInOrder(session, sender, endPoint, Packet(GvspPacketType.Trailer, blockId, id, new GvspImageTrailer(GvspPayloadType.Image, 1).ToBytes()));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    [Test]
    public async Task Start_FramesSentOverUdp_RaisesFrameReceivedWithExactData()
    {
        using var session = new GvspStreamSession { NoPacketWarningDelayMs = 0 };
        var frames = new ConcurrentQueue<GvspFrame>();
        session.FrameReceived += (_, frame) => frames.Enqueue(frame);
        var port = session.Start(0);

        var images = Enumerable.Range(0, 3).Select(i => Enumerable.Range(0, 5000).Select(b => (byte)(b * 7 + i)).ToArray()).ToList();
        using var sender = new UdpClient();
        for (var i = 0; i < images.Count; i++)
            SendFrame(session, sender, port, (ushort)(i + 1), images[i], 1400);

        await WaitUntilAsync(() => frames.Count == images.Count);
        var stats = session.PacketStats;
        var diagnostics = $"packets {stats.ReceivedPacketCount} (leaders {stats.LeaderCount}, payload {stats.PayloadCount}, trailers {stats.TrailerCount}), " +
            $"completed {session.CompletedFrameCount}, incomplete {session.IncompleteFrameCount}, abandoned {session.AbandonedFrameCount}";
        session.Stop();

        Assert.That(frames, Has.Count.EqualTo(images.Count), diagnostics);
        var received = frames.ToArray();
        for (var i = 0; i < images.Count; i++)
            Assert.That(received[i].Data, Is.EqualTo(images[i]));
    }

    [Test]
    public async Task KeepLatestFrameOnly_TakeLatestFrameReturnsNewestAndStatsAreCounted()
    {
        using var session = new GvspStreamSession { NoPacketWarningDelayMs = 0, KeepLatestFrameOnly = true };
        var raised = 0;
        session.FrameReceived += (_, _) => Interlocked.Increment(ref raised);
        var port = session.Start(0);

        var images = Enumerable.Range(0, 4).Select(i => Enumerable.Range(0, 3000).Select(b => (byte)(b * 3 + i)).ToArray()).ToList();
        using var sender = new UdpClient();
        for (var i = 0; i < images.Count; i++)
            SendFrame(session, sender, port, (ushort)(i + 1), images[i], 1000);

        await WaitUntilAsync(() => session.CompletedFrameCount == images.Count);

        var stats = session.PacketStats;
        var latest = session.TakeLatestFrame();
        Assert.That(latest, Is.Not.Null);
        Assert.That(latest!.FrameId, Is.EqualTo(4));
        Assert.That(latest.Data, Is.EqualTo(images[3]));
        Assert.That(session.TakeLatestFrame(), Is.Null);
        Assert.That(raised, Is.EqualTo(0));
        Assert.That(stats.LeaderCount, Is.EqualTo(4));
        Assert.That(stats.TrailerCount, Is.EqualTo(4));
        Assert.That(stats.PayloadCount, Is.EqualTo(12));

        session.Stop();
        Assert.That(session.IsStreaming, Is.False);
        Assert.That(session.TakeLatestFrame(), Is.Null);
    }

    [Test]
    public void Start_AfterStop_ReceivesOnANewPort()
    {
        using var session = new GvspStreamSession { NoPacketWarningDelayMs = 0 };
        Assert.That(session.Start(0), Is.GreaterThan(0));
        Assert.That(session.Start(0), Is.EqualTo(0), "a second Start while streaming is refused");
        session.Stop();
        Assert.That(session.Start(0), Is.GreaterThan(0));
        session.Stop();
    }
}
