namespace GenICam.Net.GigEVision.Gvsp;

/// <summary>
/// Metadata of a completely reassembled frame, without its pixel data.
/// </summary>
/// <param name="FrameId">Block ID of the frame.</param>
/// <param name="Timestamp">Camera timestamp from the GVSP leader.</param>
/// <param name="PixelFormat">Pixel format as a 32-bit PFNC code.</param>
/// <param name="SizeX">Image width in pixels.</param>
/// <param name="SizeY">Image height in pixels.</param>
/// <param name="DataLength">Number of payload bytes in the frame.</param>
public readonly record struct GvspFrameInfo(
    ushort FrameId,
    ulong Timestamp,
    uint PixelFormat,
    uint SizeX,
    uint SizeY,
    int DataLength);
