namespace GenICam.Net.GigEVision.Gvsp;

/// <summary>
/// Owns a GVSP receive session and publishes decoded frames.
/// </summary>
public interface IGvspStreamSession : IDisposable
{
    /// <summary>
    /// Raised when a complete frame has been reassembled. Not raised while
    /// <see cref="KeepLatestFrameOnly"/> is true.
    /// </summary>
    event EventHandler<GvspFrame>? FrameReceived;

    /// <summary>
    /// Raised for every completely reassembled frame, in either delivery mode, with
    /// the frame's metadata only.
    /// </summary>
    event EventHandler<GvspFrameInfo>? FrameCompleted;

    event EventHandler<GvspPacketStats>? PacketStatsUpdated;

    bool IsStreaming { get; }

    int LocalPort { get; }

    GvspPacketStats PacketStats { get; }

    /// <summary>
    /// When true, <see cref="FrameReceived"/> is not raised; the session holds only the
    /// most recent complete frame until <see cref="TakeLatestFrame"/> collects it.
    /// Takes effect at the next <see cref="Start"/>.
    /// </summary>
    bool KeepLatestFrameOnly { get; set; }

    /// <summary>Frames reassembled completely since the last <see cref="Start"/>.</summary>
    long CompletedFrameCount { get; }

    /// <summary>Frames dropped since the last <see cref="Start"/> because payload packets were lost.</summary>
    long IncompleteFrameCount { get; }

    /// <summary>Frames dropped since the last <see cref="Start"/> because their trailer never arrived.</summary>
    long AbandonedFrameCount { get; }

    /// <summary>
    /// Complete frames since the last <see cref="Start"/> that a newer frame superseded
    /// before <see cref="TakeLatestFrame"/> collected them.
    /// </summary>
    long ReplacedFrameCount { get; }

    /// <summary>
    /// Returns the most recent complete frame and gives up ownership of it, or null
    /// when no new frame has completed since the last call. Only meaningful while
    /// <see cref="KeepLatestFrameOnly"/> is true.
    /// </summary>
    GvspFrame? TakeLatestFrame();

    /// <summary>
    /// Gives a frame's <see cref="GvspFrame.Data"/> buffer back so a later frame can
    /// be received into it. Nothing may read or write the buffer after this call.
    /// </summary>
    void RecycleBuffer(byte[] buffer);

    int Start(int streamPort = 0);

    void Stop();
}
