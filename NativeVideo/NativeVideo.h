#pragma once

#include <unknwn.h>
#include <cstdint>

// Create and destroy must run on the XAML UI thread. Only one stream can own
// the decoder at a time. The WebRTC hook submits complete Annex B access units.
extern "C"
{
    struct GreenVitaVideo;

    __declspec(dllexport) HRESULT WINAPI GreenVitaVideoCreate(
        IUnknown* swapChainPanel, uint32_t width, uint32_t height,
        uint32_t framesPerSecond, GreenVitaVideo** session) noexcept;

    // S_OK means the native renderer accepted responsibility for this frame.
    // S_FALSE means WebRTC should decode it using its original path.
    // HRESULT_FROM_WIN32(ERROR_RETRY) means the renderer needs a keyframe.
    __declspec(dllexport) HRESULT WINAPI GreenVitaVideoTrySubmitRtp(
        const uint8_t* annexB, uint32_t length, uint32_t rtpTimestamp,
        BOOL keyFrame, BOOL discontinuous) noexcept;

    __declspec(dllexport) uint32_t WINAPI GreenVitaVideoPresentedFrames(
        GreenVitaVideo* session) noexcept;

    __declspec(dllexport) void WINAPI GreenVitaVideoReadStats(GreenVitaVideo* session,
        uint32_t* decoded, uint32_t* busy, uint32_t* width, uint32_t* height) noexcept;

    __declspec(dllexport) HRESULT WINAPI GreenVitaVideoGetFailure(GreenVitaVideo* session) noexcept;

    __declspec(dllexport) HRESULT WINAPI GreenVitaVideoSetViewport(
        GreenVitaVideo* session, float widthDip, float heightDip) noexcept;

    __declspec(dllexport) uint32_t WINAPI GreenVitaVideoReadPacing(GreenVitaVideo* session,
        uint32_t* replaced, uint32_t* deferred) noexcept;

    __declspec(dllexport) void WINAPI GreenVitaVideoDestroy(GreenVitaVideo* session) noexcept;
}
