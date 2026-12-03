# Changelog

All notable changes to this project will be documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- `GvspStreamSession` accepts an optional `ILogger<GvspReceiver>` so frame-reassembly diagnostics reach the caller's log. Previously the receiver always used a `NullLogger`, so frames dropped to packet loss were discarded silently.
- `GvspReceiver` and `GvspStreamSession` expose `CompletedFrameCount`, `IncompleteFrameCount` (trailer arrived, payload short) and `AbandonedFrameCount` (trailer never arrived).

### Changed

- Dropped-frame warnings are summarized at most once every 5 seconds instead of one warning per dropped frame. Abandoned frames (missing trailer) are now included in the warning; previously they were logged only at Debug level. Per-frame details remain at Debug level.

## [1.0.0] - 2026-05-23

### Added

- Baseline release of `GenICam.Net`, the core GenApi library for XML parsing, node maps, node interfaces, value conversion, register-backed nodes, commands, categories, and formula evaluation.
- Baseline release of `GigEVision.Net`, the GigE Vision library for GVCP discovery/control, GenICam XML loading, register and memory access, GVSP receiving, stream sessions, and display-buffer conversion.
- Baseline release of `GenICam.Net.CameraViewer`, a Windows WPF application for discovering GigE Vision cameras, browsing GenICam features, starting and stopping acquisition, and rendering GVSP frames.
- NuGet package metadata for all source components with shared version `1.0.0`.
