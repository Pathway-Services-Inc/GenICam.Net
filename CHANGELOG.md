# Changelog

All notable changes to this project will be documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- `GvspStreamSession` accepts an optional `ILogger<GvspReceiver>` so frame-reassembly diagnostics reach the caller's log. Previously the receiver always used a `NullLogger`, so frames dropped to packet loss were discarded silently.
- `GvspReceiver` and `GvspStreamSession` expose `CompletedFrameCount`, `IncompleteFrameCount` (trailer arrived, payload short) and `AbandonedFrameCount` (trailer never arrived).
- `KeepLatestFrameOnly` and `TakeLatestFrame()` on `GvspReceiver` and `GvspStreamSession`. In this mode `FrameReceived` is not raised; the receiver holds only the newest complete frame until it is taken and reuses the buffer of any frame that is superseded first, so a free-running camera whose frames are mostly unused creates no garbage. `ReplacedFrameCount` counts the superseded frames.
- `FrameCompleted` event carrying a `GvspFrameInfo` (frame ID, timestamp, format, size, data length) for every reassembled frame in either delivery mode.
- `RecycleBuffer(byte[])` on `GvspReceiver` and `GvspStreamSession` gives a frame's `Data` buffer back so a later frame is received into it instead of into a new array. A consumer that takes every frame and discards most of them unused (for example one that keeps the last few frames of several cameras to pick a set exposed together) can then run without the receiver allocating a buffer per frame. The caller must not touch the buffer after returning it.

### Changed

- **Breaking for implementers of `IGvspStreamSession`:** the interface now includes `FrameCompleted`, `KeepLatestFrameOnly`, `TakeLatestFrame()`, `RecycleBuffer(byte[])`, `CompletedFrameCount`, `IncompleteFrameCount`, `AbandonedFrameCount` and `ReplacedFrameCount`.
- `GvspStreamSession` receives on a dedicated above-normal-priority thread with its own socket instead of an async loop over `IUdpTransport`. `FrameReceived`, `FrameCompleted` and `PacketStatsUpdated` handlers run on that thread and must return quickly. The private `_streamTransport` field no longer exists; code that reached it by reflection to enlarge the receive buffer can be removed (the session sets a 64 MB buffer itself).
- Image payloads are copied straight into a pooled frame-sized buffer as packets arrive, so receiving allocates nothing per packet. The frame size is computed from the bits-per-pixel field of the pixel format code, which covers every standard format. Non-image payloads and vendor-specific formats are still reassembled from per-packet copies, and an information message is logged once when that happens. Some cameras send the final payload packet at the full packet size and zero-fill it past the end of the image (a Teledyne DALSA Nano-C4030 does); that fill is dropped, so `GvspFrame.Data` is exactly the image size where it previously included the fill; a packet that starts beyond the computed frame size is treated as a size mismatch, which drops that frame and switches the stream to per-packet copies so no later frame is cut short.
- A frame whose trailer arrives before its last payload packets is completed when those packets arrive, instead of being dropped. A frame still short when the next frame starts is then counted as incomplete, so `IncompleteFrameCount` can lag by one frame.
- A persistent socket error is logged once and the receive loop backs off instead of retrying continuously.

### Fixed

- Mono10Packed frames were sized at 10 bits per pixel; the format occupies 12.
- `MaskedIntReg` nodes in big-endian registers now number their bits from the most significant end, as GenApi specifies. A field written `LSB 31, MSB 16` (the low 16 bits of a 4-byte register, as `GevSCPSPacketSize` is in the GigE Vision bootstrap registers) used to throw "invalid bit range", and a single `Bit` was read from the wrong end of the register. **This changes the value read from any big-endian `Bit` or `LSB`/`MSB` field.** Little-endian registers are unchanged.
- Writing a `MaskedIntReg` now changes only the node's own bits: the register is read, the field replaced, and the result written back. Previously the unshifted value overwrote the whole register, clearing every other field in it. A value too large for the field throws `ArgumentOutOfRangeException`.
- Packet counters no longer overflow after about 2.1 billion packets, which had made `PacketStatsUpdated` fire for every packet. Each `GvspPacketStats` value now rolls over to 0 after `int.MaxValue` instead of going negative; the counters roll over independently.
- An exception from a `FrameCompleted` handler no longer prevents `FrameReceived` for that frame.

- Dropped-frame warnings are summarized at most once every 5 seconds instead of one warning per dropped frame. Abandoned frames (missing trailer) are now included in the warning; previously they were logged only at Debug level. Per-frame details remain at Debug level.

## [1.0.0] - 2026-05-23

### Added

- Baseline release of `GenICam.Net`, the core GenApi library for XML parsing, node maps, node interfaces, value conversion, register-backed nodes, commands, categories, and formula evaluation.
- Baseline release of `GigEVision.Net`, the GigE Vision library for GVCP discovery/control, GenICam XML loading, register and memory access, GVSP receiving, stream sessions, and display-buffer conversion.
- Baseline release of `GenICam.Net.CameraViewer`, a Windows WPF application for discovering GigE Vision cameras, browsing GenICam features, starting and stopping acquisition, and rendering GVSP frames.
- NuGet package metadata for all source components with shared version `1.0.0`.
