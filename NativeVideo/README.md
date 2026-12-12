# Native video and WebRTC builds

[Project overview](../README.md) · [Technical guide](../DOCUMENTATION.md)

## Which binary is used

The C# project retains the WinMD from [WebRTC 1.71.0.9](https://www.nuget.org/packages/WebRTC/1.71.0.9). The build selects the runtime DLL in this order.

1. An explicit `GreenVitaPatchedWebRtcDll` property points to a compatible, architecture-matched `Org.WebRtc.dll`.
2. A prepared local SDK supplies the wrapper project and the static library for the selected architecture. MSBuild builds the wrapper and uses its output.
3. A fresh clone uses the precompiled Release binary at `NativeVideo\WebRTC\<platform>\Org.WebRtc.dll` for Debug and Release. MSBuild removes the NuGet runtime from the copy list and reports an error if the selected binary is missing.

### Bundled binaries

| Target | SHA-256 |
| --- | --- |
| [ARM](WebRTC/ARM/Org.WebRtc.dll) | `E7B204134C42E183D9BE8D60EF387F024EB8FC20F2C8E01B25B04F5640084312` |
| [x64](WebRTC/x64/Org.WebRtc.dll) | `9D52F1FA3B127F25D0F88AF7AC465EF1453FE594D1BD3F326A78985F3AE71FA9` |

From the project directory, run `Get-FileHash NativeVideo\WebRTC\*\Org.WebRtc.dll` in PowerShell to verify the copies. Compare with the DLL in `bin\<platform>\<configuration>` when using the bundled runtime. Locally rebuilt binaries can have different hashes.

With a patched DLL, MSBuild defines `GREENVITA_NATIVE_VIDEO` and builds [NativeVideo.vcxproj](NativeVideo.vcxproj). The renderer output is `NativeVideo\bin\<platform>\<configuration>\GreenVitaNativeVideo.dll`. Both native DLLs must reach the app output directory.

## Rebuilding the patched wrapper

The default SDK root is `..\.rtc-source\webrtc` relative to the app project. Override it with `GreenVitaWebRtcSourceDir`. The following paths are relative to that root. Replace `<platform>` with `ARM` or `x64`.

| Role | Path |
| --- | --- |
| Static library input | `xplatform\webrtc\OUTPUT\webrtc\winuwp\<platform>\Release\webrtc.lib` |
| Wrapper project | `windows\projects\msvc\Org.WebRtc.Universal\Org.WebRtc.vcxproj` |
| Wrapper output | `windows\solutions\Build\Output\Org.WebRtc\Release\<platform>\Org.WebRtc.dll` |

Both app configurations use the Release wrapper for their architecture. The app compares wrapper source files, headers, IDL, project files and the static library against the output DLL before launching the nested build. Changes to the WebRTC core require rebuilding and staging the static library separately.

### Source revisions and patches

The development checkout uses [WebRTC UWP SDK 134c00e](https://github.com/webrtc-uwp/webrtc-uwp-sdk/tree/134c00e8320133ba1e8fa1d5fe4e076b211653e5) with these revisions.

| Component | Revision |
| --- | --- |
| Windows | `b0c82a0b039f4755ebc579f948b2d498a7205b2f` |
| WebRTC core | `baa89682df1ab891ae274a1cb2d9be3b1ee7e20b` |
| webrtc-apis | `278a7c2171c4239618afc25a8a9dcbd5f5e9ab17` |

The prepared checkout includes additional compiler compatibility adjustments and generated C++/WinRT sources for MSVC v143 and SDK 22621. The following steps assume a working M71 UWP build environment. The app repository contains the integration patches. The external SDK, its build tools and generated objects live separately.

1. From the app project directory, run the hook installer against the Windows checkout before compiling the static library.

   ```powershell
   .\NativeVideo\Install-WebRtcHook.ps1 ..\.rtc-source\webrtc\windows
   ```

   The [installer](Install-WebRtcHook.ps1) checks [WebRtcM71.patch](WebRtcM71.patch) against the H.264 decoder and installs [GreenVitaRtpVideoHook.h](GreenVitaRtpVideoHook.h).

2. For a clean `xplatform\webrtc-apis` checkout, apply [WebRtcM71Audio.patch](WebRtcM71Audio.patch) and [WebRtcM71Rtt.patch](WebRtcM71Rtt.patch) there. The audio patch connects the capture and playback flags to the appropriate WASAPI endpoints and selects the default game media output. The RTT patch converts ICE times from seconds to milliseconds before rounding and checks that the current sample exists.
3. Build the UWP WebRTC core with GN and Ninja for the target CPU in Release mode. Stage its `webrtc.lib` at the static library input path above. The Visual Studio app build starts at the wrapper stage.
4. Build the app in Visual Studio. Check that the wrapper exports `GreenVitaWebRtcNativeVideoVersion` returning 2 and that the renderer exports `GreenVitaVideoTrySubmitRtp`. To refresh a bundled binary, copy the verified wrapper to `NativeVideo\WebRTC\<platform>\Org.WebRtc.dll` and update its SHA-256 above.

## Playback and recovery

The hook passes H.264 Annex B access units to [NativeVideo.cpp](NativeVideo.cpp). Media Foundation uses a DXGI device manager to decode into NV12 surfaces. The renderer obtains each texture through `IMFDXGIBuffer`, uses the D3D11 video processor and presents through a XAML SwapChainPanel. Keeping the surface on the GPU avoids a CPU conversion from NV12 to I420.

The hook returns success to the [M71 receiver](https://github.com/webrtc-uwp/webrtc/blob/baa89682df1ab891ae274a1cb2d9be3b1ee7e20b/video/video_receive_stream.cc#L439-L454) for accepted frames. If reference frames are lost, recovery waits for a complete keyframe. WebRTC creates its own decoder when the native path declines a complete keyframe. The native session releases its decoder on failure to avoid holding two active decoders.

If initialization fails, the app uses the standard player. During startup it allows four seconds for the first native presentation before trying the standard source. During playback it monitors renderer failures even with statistics hidden. Look for the HRESULT and the fallback message in `xcloud-rtc.log`.

## Frame pacing

In **DXGI sync** mode the renderer checks presentation availability before GPU conversion. When the queue is busy, it keeps only the newest pending NV12 sample. The callback discards pending samples at least 16.7 ms old. Direct mode uses nonblocking presentation when signaling is unavailable or takes too long.

| Mobile log field | Meaning |
| --- | --- |
| `decode fps` | NV12 textures received per second |
| `render fps` | Presentations accepted by DXGI per second. The compositor can still drop frames. |
| `busy drops total` | Frames dropped to avoid blocking on a busy queue |
| `superseded/expired total` | Pending samples replaced by newer frames or discarded for age |
| `deferred presents total` | Frames successfully presented after waiting for availability |

For a sample window, subtract the initial counters from the final counters within the same session. Add the changes in busy drops and superseded or expired samples to estimate renderer discards. Deferred presentations count as successes.
