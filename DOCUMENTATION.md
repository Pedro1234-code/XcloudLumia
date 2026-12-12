# GreenVita UWP technical guide

[Project overview](README.md) · [WebRTC and renderer reference](NativeVideo/README.md)

## Session lifecycle

| Component | Responsibilities |
| --- | --- |
| [App.xaml.cs](App.xaml.cs) | Start the app and forward launch arguments, including pinned game IDs. |
| [MainPage.xaml.cs](MainPage.xaml.cs) | Restore settings, display the catalog, manage navigation, start and stop sessions, and update the overlay. |
| [XboxClient.cs](XboxClient.cs) | Authenticate, load titles and metadata, select a cloud endpoint, provision a session and exchange signaling messages. |
| [XcloudRtcClient.cs](XcloudRtcClient.cs) | Manage the peer connection, remote tracks, data channels, input reports and WebRTC statistics. |
| [VirtualGamepad.xaml.cs](VirtualGamepad.xaml.cs) | Track touch contacts and translate them into a Windows gamepad reading. |
| [NativeVideoSession.cs](NativeVideoSession.cs) | Own the native renderer handle and expose presentation, failure and pacing counters. |

### Sign-in and catalog

The app checks for a saved refresh token before showing the sign-in action. It protects the token with Windows Data Protection using the current user scope. When a session needs authorization, the app uses device-code sign-in and exchanges credentials for Xbox, XSTS and cloud-service access.

The catalog combines cloud title IDs with localized display names and artwork. [CatalogCache.cs](CatalogCache.cs) hashes image URLs with SHA-256 and stores the bytes under `LocalCacheFolder/catalog-art`. Concurrent requests for the same URL share a download. A semaphore limits concurrent work to four requests. The UI decodes artwork at the size needed for each view.

Recent titles are stored as IDs in local settings. Opening a title moves it to the front of the list, even if the user leaves before pressing Play. Search hides the recent section. A secondary Start tile uses square artwork when available and carries the title ID back into the app.

### Signaling and playback

1. The client requests a cloud session with the selected locale, region and video preferences. It waits for provisioning before submitting the SDP offer.
2. The peer requests receive-only audio and video, prefers Opus and H.264, applies the remote answer and exchanges ICE candidates.
3. The client opens the Xbox data channels, performs the message handshake, announces controller availability and starts sending input. Session keepalives maintain the connection.
4. When a compatible native renderer is available, the app waits for the first presented frame. Otherwise, it binds the WebRTC playback source to the XAML MediaElement. The client requests keyframes while waiting for a source.
5. Ending the stream stops input and statistics, releases the video session and returns control to the catalog UI.

| Channel | Protocol | Fallback ID | Purpose |
| --- | --- | ---: | --- |
| chat | chatV1 | 1 | Chat channel setup |
| control | controlV1 | 3 | Controller presence and keyframe requests |
| input | 1.0 | 5 | Binary controller reports |
| message | messageV1 | 7 | Startup handshake and session messages |

The client first requests automatic channel IDs. The fallback IDs handle channel creation failures in the M71 wrapper.

## Input and touch

The sender samples at a target of 60 reports per second. If the previous timer callback is still running, the next tick skips work. When the channel already holds at least two reports, the sender waits for a later tick and samples the current state. This limits stale input under load.

Physical and virtual controls use the same 38-byte gamepad report. Offsets are zero-based.

| Bytes | Contents |
| --- | --- |
| 0–13 | Report type, sequence and elapsed time |
| 14–15 | Gamepad count and controller index |
| 16–17 | Button mask |
| 18–25 | Left X/Y and right X/Y as signed 16-bit axes |
| 26–29 | LT then RT as unsigned 16-bit little-endian values from 0 to 65535 |
| 30–37 | Protocol trailer |

Each virtual control captures a pointer independently. Moving a stick recomputes the reading from all active contacts. LT and RT each have a separate pending press. A quick tap can span two input reports, with pending reports expiring after 100 ms. Held triggers remain active until release. Cancellation clears the pending press. Opening the sidebar, hiding touch controls or changing physical controllers clears virtual state.

A short physical Menu press reaches the game on release. A 3.5-second hold opens the sidebar. During menu navigation the client sends neutral input to the game. The physical controller takes precedence when connected.

## Reading the statistics

| Field | Interpretation |
| --- | --- |
| FPS | Presentation rate. On the native path this counts frames accepted by DXGI. |
| DEC / FPS DEC | Decoded frames per second. FPS DEC appears when a presentation count is unavailable. |
| Resolution | Visible decoded dimensions or the media element's natural size. |
| RTT | Current round-trip time for the selected WebRTC ICE candidate pair, in milliseconds. A dash indicates no usable sample. |
| Local input | Average time from physical polling or the latest virtual update through the return of the input channel send call. |
| Interval | Average time between successive active input reports. At 60 reports per second, the expected interval is about 16.7 ms. |
| Video | D3D11 NV12 with the current pacing mode, or the standard player. |

Local input excludes the time before polling, network delivery, server processing, decoding and display. Adding RTT to this value cannot establish button-to-screen latency. For an end-to-end measurement, record the button and the screen together with a high-frame-rate camera and count frames between the press and the first visible response.

## Build and packaging

[GreenVitaUwp.csproj](GreenVitaUwp.csproj) targets SDK 22621. The XAML compiler uses the recognized SDK baseline 14393. [Package.appxmanifest](Package.appxmanifest) declares Windows.Universal minimum 15035. The project disables automatic replacement of the manifest minimum. A successful build alone cannot establish compatibility with every device at that minimum.

The app references Microsoft.NETCore.UniversalWindowsPlatform 6.2.14 and WebRTC 1.71.0.9. The .NET Native build uses [Normalize-IlcImportLibrary.ps1](Normalize-IlcImportLibrary.ps1) to prepare local SDK import libraries for the compiler. Keep the architecture-specific intermediate directories separate. The project builds individual architecture packages by default.

The build replaces the NuGet runtime DLL with the patched `Org.WebRtc.dll` for the target architecture. Both bundled binaries include the H.264 renderer hook, WASAPI changes and ICE RTT correction. The standard player remains available if native video initialization fails. For custom builds and binary verification, see the [native build reference](NativeVideo/README.md).

## Troubleshooting

The app writes `xcloud-rtc.log` under its LocalState folder. On a PC look under `%LOCALAPPDATA%\Packages\<package-family-name>\LocalState`. Include the device, OS build, architecture, game, requested settings and the relevant time window when reporting an issue. Review logs for account and session details before sharing.

| Symptom | Check |
| --- | --- |
| Session stalls before video | Find the last successful provisioning, SDP, ICE, channel or first-frame message. |
| Standard player appears unexpectedly | Look for a native initialization HRESULT or a first-frame timeout. Confirm the deployed WebRTC and renderer DLLs match the package architecture. |
| Silent stream | Compare incoming audio bytes, WASAPI stage, submitted blocks and nonzero probes across successive mobile log entries. A remote track announcement alone only confirms signaling. |
| Missing virtual trigger | Compare touch LT/RT press counts, active reports and packet peaks. The transition history uses 0 for released, 1 for LT, 2 for RT and 3 for both. |
| Low FPS | Compare DEC with FPS and inspect changes in the native drop counters. Record the requested FPS and actual resolution alongside the sample. |

## Verification checklist

- Build Debug and Release for x64 and ARM. Check the architecture of the packaged DLLs and the deployment minimum in the generated manifest.
- Launch twice to exercise session restoration and cached artwork. Search, open a title, go back and launch a pinned game.
- Check 1080p60 on desktop and 720p60 on Mobile with fresh video settings. Save a different preset and confirm it survives restart.
- Test a physical controller, touch only, both triggers together, a stick plus a trigger, a quick tap and a long hold. Connect a controller while touching the screen and check for stuck buttons.
- Open the sidebar during gameplay, toggle statistics and resume. Compare native playback with the standard player on the same title and network. Confirm audio, aspect ratio, frame pacing and recovery after ending and starting a second session.
