#pragma once

#include <Windows.h>
#include <cstdint>

// Compiled into the M71 H.264 decoder translation unit by Install-WebRtcHook.ps1.
extern "C" __declspec(dllexport) uint32_t WINAPI GreenVitaWebRtcNativeVideoVersion() noexcept
{
    return 2;
}

namespace
{
    HRESULT GreenVitaSubmitAccessUnit(const uint8_t* annexB, size_t length,
        uint32_t timestamp, bool keyFrame, bool discontinuous) noexcept
    {
        using Submit = HRESULT(WINAPI*)(const uint8_t*, uint32_t, uint32_t, BOOL, BOOL);
        // Keep the packaged module loaded for the lifetime of the decoder.
        static const auto submit = []() -> Submit
        {
            const HMODULE module = LoadPackagedLibrary(L"GreenVitaNativeVideo.dll", 0);
            if (!module) return nullptr;
            return reinterpret_cast<Submit>(GetProcAddress(module, "GreenVitaVideoTrySubmitRtp"));
        }();
        if (!submit || !annexB || !length || length > UINT32_MAX) return S_FALSE;
        return submit(annexB, static_cast<uint32_t>(length), timestamp, keyFrame, discontinuous);
    }
}
