# XcloudLumia

<img width="720" height="1280" alt="image" src="https://github.com/user-attachments/assets/48320279-dda0-43c0-9591-93d55841c3e7" />

XcloudLumia (initially GreenVita UWP) is an unofficial Xbox Cloud Gaming client for Windows 10 Mobile and x64 Windows PCs. It uses C# and XAML for the interface, WebRTC for streaming, and an optional C++ renderer for hardware-accelerated H.264 playback. Tested on a Lumia 640 XL (Wi-Fi and LTE, both with great results), Lumia 950 XL, Desktop and Xbox Series S

[Technical guide](DOCUMENTATION.md) · [Native video and WebRTC builds](NativeVideo/README.md) · [License](LICENSE)

## Play a game

1. Sign in with Xbox. Follow the device-code prompt using a Microsoft account with access to Xbox Cloud Gaming. The app tries to restore your session on the next launch.
2. Browse the catalog or search by title. Select a cover to open its details, then choose **Play**. Back returns focus to the selected game.
3. Use a physical gamepad, or enable the touch gamepad in Settings and disconnect the physical controller.
4. To open the in-game sidebar, hold **Menu for 3.5 seconds**, tap the menu tab, swipe right from the left edge, or press **Esc** on a keyboard. From there you can resume, open Settings, toggle statistics or touch controls, and end the stream.

The recent games section remembers the last ten distinct titles you opened. Pin a game to Start from its details page to return directly to that page. The app caches artwork locally for subsequent launches.

## Stream settings

| Device | Default resolution | Requested frame rate |
| --- | --- | --- |
| Windows 10 Mobile | 1280 × 720 | 60 FPS |
| Other device families | 1920 × 1080 | 60 FPS |

Saved choices take precedence. Settings also offers 960 × 544 and 30 FPS. The service determines the stream you receive. Open the statistics overlay to check the actual resolution, frame rates, network round-trip time and video path.

The interface follows the system language by default. It includes English, Brazilian Portuguese, German, Spanish and French. Restart the app after changing the interface language. Game language and server region are separate settings.

## Build in Visual Studio

1. Install Visual Studio 2022 with UWP development tools, Windows 10 SDK 10.0.22621.0 and .NET Native support. For native video, install the MSVC v143 C++ UWP tools for your target architecture.
2. Open [GreenVitaUwp.sln](GreenVitaUwp.sln) and restore NuGet packages.
3. Choose **x64** for a PC or **ARM** for a 32-bit Windows phone. Select Debug for development or Release for packaging. Both configurations enable .NET Native.
4. Build and deploy to the target. To create an installable package, use **Publish → Create App Packages** on the project, select the matching Release architecture and configure package signing.

The package declares Windows build **15035** as its minimum. The project uses **14393** for SDK and XAML compatibility. See the [build notes](DOCUMENTATION.md#build-and-packaging) before changing either value.

The repository includes precompiled, patched WebRTC DLLs for [ARM](NativeVideo/WebRTC/ARM/) and [x64](NativeVideo/WebRTC/x64/). A fresh clone uses the matching DLL for Debug and Release. Restore NuGet packages for the WinMD metadata. Visual Studio builds the native renderer alongside the app. See [how the build selects a DLL](NativeVideo/README.md#which-binary-is-used).

## Device testing

A Lumia 640 XL reached roughly 55 FPS at 720p with the native video path in one reported session. Performance varies with the decoder, GPU driver, game and network. Audio output, virtual trigger behavior and end-to-end latency still need device testing. The [verification checklist](DOCUMENTATION.md#verification-checklist) explains how to collect comparable results.

## Credits

The project draws on the GreenVita PS Vita client and the streaming work in [Greenlight](https://github.com/unknownskl/greenlight) and [xbox-xcloud-player](https://github.com/unknownskl/xbox-xcloud-player). [Better xCloud](https://github.com/redphx/better-xcloud) informed the touch-control design.

GreenVita UWP is an independent project. See the [GNU GPL v3 license](LICENSE) for distribution terms.
