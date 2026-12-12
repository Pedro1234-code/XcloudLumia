#include <Windows.h>
#include "NativeVideo.h"

#include <codecapi.h>
#include <d3d10_1.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <windows.ui.xaml.media.dxinterop.h>
#include <wrl/client.h>

#include <atomic>
#include <cstring>
#include <new>

using Microsoft::WRL::ComPtr;

// This component never locks or maps a decoded frame. Only compressed input
// is copied into a CPU buffer. The caller owns RTP reassembly and scheduling.
struct GreenVitaVideo
{
    ~GreenVitaVideo()
    {
        // Destroy detaches the session under the lock, then joins outside it.
        if (frameWait)
        {
            SetThreadpoolWait(frameWait, nullptr, nullptr);
            WaitForThreadpoolWaitCallbacks(frameWait, TRUE);
            CloseThreadpoolWait(frameWait);
        }
        if (frameReady) CloseHandle(frameReady);
        ReleaseDecoder();
        if (panel && attached) panel->SetSwapChain(nullptr);
        if (mediaFoundationStarted) MFShutdown();
    }

    void ReleaseDecoder() noexcept
    {
        pending.Reset();
        if (decoder)
        {
            decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            decoder.Reset();
        }
    }

    HRESULT Initialize(IUnknown* target, UINT width, UINT height, UINT fps) noexcept;
    HRESULT ConfigureDecoder(UINT width, UINT height, UINT fps) noexcept;
    HRESULT SelectNv12() noexcept;
    HRESULT Drain() noexcept;
    HRESULT Schedule(IMFSample* sample) noexcept;
    static void CALLBACK OnReady(PTP_CALLBACK_INSTANCE, void*, PTP_WAIT, TP_WAIT_RESULT) noexcept;
    HRESULT Present(IMFSample* sample) noexcept;
    HRESULT Submit(const uint8_t* annexB, uint32_t length, uint32_t rtpTimestamp,
        BOOL keyFrame, BOOL discontinuous) noexcept;

    ComPtr<ISwapChainPanelNative> panel;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11VideoDevice> videoDevice;
    ComPtr<ID3D11VideoContext> videoContext;
    ComPtr<IMFDXGIDeviceManager> deviceManager;
    ComPtr<IMFTransform> decoder;
    ComPtr<IDXGISwapChain1> swapChain;
    HANDLE frameReady = nullptr;
    PTP_WAIT frameWait = nullptr;
    ComPtr<IMFSample> pending;
    bool armed = false;
    bool permit = false;
    LARGE_INTEGER pendingSince{};
    LARGE_INTEGER clockFrequency{};
    std::atomic<bool> pacing{false};
    std::atomic<uint32_t> replaced{0};
    std::atomic<uint32_t> deferredPresents{0};
    ComPtr<ID3D11VideoProcessorEnumerator> processorEnumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorOutputView> outputView;
    std::atomic<uint32_t> presentedFrames{0};
    std::atomic<uint32_t> decodedFrames{0};
    std::atomic<uint32_t> busyFrames{0};
    std::atomic<uint32_t> visibleSize{0};
    RECT sourceRect{};
    DXGI_RATIONAL frameRate{};
    std::atomic<HRESULT> failure{S_OK};
    int64_t frameDuration = 0;
    int64_t presentationTime = 0;
    uint32_t previousRtpTimestamp = 0;
    UINT inputWidth = 0;
    UINT inputHeight = 0;
    UINT outputWidth = 0;
    UINT outputHeight = 0;
    bool mediaFoundationStarted = false;
    bool attached = false;
    bool waitingForKeyFrame = true;
    bool hasTimestamp = false;
};

namespace
{
    SRWLOCK activeVideoLock = SRWLOCK_INIT;
    struct VideoGuard
    {
        VideoGuard() noexcept { AcquireSRWLockExclusive(&activeVideoLock); }
        ~VideoGuard() { ReleaseSRWLockExclusive(&activeVideoLock); }
        VideoGuard(const VideoGuard&) = delete;
        VideoGuard& operator=(const VideoGuard&) = delete;
    };
    GreenVitaVideo* activeVideo = nullptr;
}

#define RETURN_IF_FAILED(expression) \
    do { const HRESULT checkedResult = (expression); if (FAILED(checkedResult)) return checkedResult; } while (false)

HRESULT GreenVitaVideo::Initialize(IUnknown* target, UINT width, UINT height, UINT fps) noexcept
{
    RETURN_IF_FAILED(target->QueryInterface(IID_PPV_ARGS(panel.GetAddressOf())));
    RETURN_IF_FAILED(MFStartup(MF_VERSION, MFSTARTUP_LITE));
    mediaFoundationStarted = true;

    ComPtr<ID3D11DeviceContext> context;
    constexpr UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    RETURN_IF_FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
        nullptr, 0, D3D11_SDK_VERSION, device.GetAddressOf(), nullptr, context.GetAddressOf()));
    RETURN_IF_FAILED(device.As(&videoDevice));
    RETURN_IF_FAILED(context.As(&videoContext));
    ComPtr<ID3D10Multithread> multithread;
    if (SUCCEEDED(context.As(&multithread))) multithread->SetMultithreadProtected(TRUE);

    UINT resetToken = 0;
    RETURN_IF_FAILED(MFCreateDXGIDeviceManager(&resetToken, deviceManager.GetAddressOf()));
    RETURN_IF_FAILED(deviceManager->ResetDevice(device.Get(), resetToken));
    frameRate = {fps, 1};
    RETURN_IF_FAILED(ConfigureDecoder(width, height, fps));
    frameDuration = 10000000 / fps;

    ComPtr<IDXGIDevice1> dxgiDevice;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    RETURN_IF_FAILED(device.As(&dxgiDevice));
    RETURN_IF_FAILED(dxgiDevice->GetAdapter(adapter.GetAddressOf()));
    RETURN_IF_FAILED(adapter->GetParent(IID_PPV_ARGS(factory.GetAddressOf())));
    RETURN_IF_FAILED(dxgiDevice->SetMaximumFrameLatency(1));

    DXGI_SWAP_CHAIN_DESC1 description{};
    description.Width = width;
    description.Height = height;
    description.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    description.SampleDesc.Count = 1;
    description.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    description.BufferCount = 2;
    description.Scaling = DXGI_SCALING_STRETCH;
    description.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
    description.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    description.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    if (SUCCEEDED(factory->CreateSwapChainForComposition(
        device.Get(), &description, nullptr, swapChain.GetAddressOf())))
    {
        ComPtr<IDXGISwapChain2> chain;
        if (SUCCEEDED(swapChain.As(&chain)) && SUCCEEDED(chain->SetMaximumFrameLatency(1)))
        {
            frameReady = chain->GetFrameLatencyWaitableObject();
            if (frameReady) frameWait = CreateThreadpoolWait(OnReady, this, nullptr);
        }
    }
    QueryPerformanceFrequency(&clockFrequency);
    pacing = frameWait != nullptr;
    if (!frameWait)
    {
        // Older mobile drivers may only support the original flip chain.
        swapChain.Reset();
        description.Flags = 0;
        RETURN_IF_FAILED(factory->CreateSwapChainForComposition(
            device.Get(), &description, nullptr, swapChain.GetAddressOf()));
    }
    outputWidth = width;
    outputHeight = height;
    RETURN_IF_FAILED(panel->SetSwapChain(swapChain.Get()));
    attached = true;
    return S_OK;
}

HRESULT GreenVitaVideo::ConfigureDecoder(UINT width, UINT height, UINT fps) noexcept
{
    RETURN_IF_FAILED(CoCreateInstance(CLSID_MSH264DecoderMFT, nullptr,
        CLSCTX_INPROC_SERVER, IID_PPV_ARGS(decoder.GetAddressOf())));
    ComPtr<IMFAttributes> attributes;
    RETURN_IF_FAILED(decoder->GetAttributes(attributes.GetAddressOf()));
    UINT32 d3dAware = FALSE;
    RETURN_IF_FAILED(attributes->GetUINT32(MF_SA_D3D11_AWARE, &d3dAware));
    if (!d3dAware) return MF_E_UNSUPPORTED_D3D_TYPE;
    attributes->SetUINT32(CODECAPI_AVLowLatencyMode, TRUE);
    attributes->SetUINT32(CODECAPI_AVDecVideoAcceleration_H264, TRUE);
    RETURN_IF_FAILED(decoder->ProcessMessage(
        MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(deviceManager.Get())));

    ComPtr<IMFMediaType> input;
    RETURN_IF_FAILED(MFCreateMediaType(input.GetAddressOf()));
    RETURN_IF_FAILED(input->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    RETURN_IF_FAILED(input->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
    RETURN_IF_FAILED(input->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    RETURN_IF_FAILED(MFSetAttributeSize(input.Get(), MF_MT_FRAME_SIZE, width, height));
    RETURN_IF_FAILED(MFSetAttributeRatio(input.Get(), MF_MT_FRAME_RATE, fps, 1));
    RETURN_IF_FAILED(decoder->SetInputType(0, input.Get(), 0));
    RETURN_IF_FAILED(SelectNv12());
    RETURN_IF_FAILED(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
    return decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
}

HRESULT GreenVitaVideo::SelectNv12() noexcept
{
    for (DWORD index = 0; ; ++index)
    {
        ComPtr<IMFMediaType> type;
        RETURN_IF_FAILED(decoder->GetOutputAvailableType(0, index, type.GetAddressOf()));
        GUID format{};
        RETURN_IF_FAILED(type->GetGUID(MF_MT_SUBTYPE, &format));
        if (format != MFVideoFormat_NV12) continue;
        RETURN_IF_FAILED(decoder->SetOutputType(0, type.Get(), 0));
        RETURN_IF_FAILED(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &inputWidth, &inputHeight));
        if (!inputWidth || !inputHeight || inputWidth > 65535 || inputHeight > 65535)
            return MF_E_INVALIDMEDIATYPE;
        UINT32 numerator = 0, denominator = 0;
        if (SUCCEEDED(MFGetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, &numerator, &denominator))
            && numerator && denominator)
            frameRate = {numerator, denominator};
        sourceRect = {0, 0, static_cast<LONG>(inputWidth), static_cast<LONG>(inputHeight)};
        // The coded surface can include padding, e.g. 1088 rows for 1080p.
        MFVideoArea area{};
        UINT32 bytes = 0;
        if (SUCCEEDED(type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE,
            reinterpret_cast<UINT8*>(&area), sizeof(area), &bytes)) && bytes == sizeof(area))
        {
            const LONG x = area.OffsetX.value, y = area.OffsetY.value;
            if (x >= 0 && y >= 0 && area.Area.cx > 0 && area.Area.cy > 0 &&
                area.Area.cx <= sourceRect.right - x && area.Area.cy <= sourceRect.bottom - y)
                sourceRect = {x, y, x + area.Area.cx, y + area.Area.cy};
        }
        if (pending) { pending.Reset(); ++replaced; }
        processor.Reset();
        return S_OK;
    }
}

HRESULT GreenVitaVideo::Drain() noexcept
{
    for (unsigned attempt = 0; attempt < 16; ++attempt)
    {
        MFT_OUTPUT_STREAM_INFO info{};
        RETURN_IF_FAILED(decoder->GetOutputStreamInfo(0, &info));
        if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)))
            return MF_E_UNSUPPORTED_D3D_TYPE;
        MFT_OUTPUT_DATA_BUFFER output{};
        DWORD status = 0;
        const HRESULT result = decoder->ProcessOutput(0, 1, &output, &status);
        ComPtr<IMFSample> sample;
        sample.Attach(output.pSample);
        ComPtr<IMFCollection> events;
        events.Attach(output.pEvents);
        if (result == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_OK;
        if (result == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            RETURN_IF_FAILED(SelectNv12());
            continue;
        }
        RETURN_IF_FAILED(result);
        if (sample) RETURN_IF_FAILED(Schedule(sample.Get()));
        else if (!(output.dwStatus & MFT_OUTPUT_DATA_BUFFER_INCOMPLETE)) return S_OK;
    }
    return S_OK;
}

HRESULT GreenVitaVideo::Schedule(IMFSample* sample) noexcept
{
    ++decodedFrames;
    if (!pacing) return Present(sample);
    if (!armed)
    {
        const DWORD ready = permit ? WAIT_OBJECT_0 : WaitForSingleObjectEx(frameReady, 0, FALSE);
        permit = false;
        if (ready != WAIT_TIMEOUT)
        {
            if (ready != WAIT_OBJECT_0) pacing = false;
            return Present(sample);
        }
    }

    // Keep the MF sample alive until the GPU can consume it. Never build a FIFO.
    if (pending) ++replaced;
    pending = sample;
    QueryPerformanceCounter(&pendingSince);
    if (!armed)
    {
        armed = true;
        LARGE_INTEGER deadline{};
        deadline.QuadPart = -500000; // 50 ms watchdog for a stalled driver.
        FILETIME timeout{deadline.LowPart, static_cast<DWORD>(deadline.HighPart)};
        SetThreadpoolWait(frameWait, frameReady, &timeout);
    }
    return S_OK;
}

void CALLBACK GreenVitaVideo::OnReady(PTP_CALLBACK_INSTANCE, void* context,
    PTP_WAIT, TP_WAIT_RESULT reason) noexcept
{
    VideoGuard guard;
    auto video = static_cast<GreenVitaVideo*>(context);
    if (activeVideo != video || FAILED(video->failure.load())) return;
    video->armed = false;
    ComPtr<IMFSample> sample;
    sample.Swap(video->pending);
    if (reason != WAIT_OBJECT_0) video->pacing = false;
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    if (!sample || now.QuadPart - video->pendingSince.QuadPart >= video->clockFrequency.QuadPart / 60)
    {
        if (sample) ++video->replaced;
        video->permit = reason == WAIT_OBJECT_0;
        return;
    }
    const HRESULT result = video->Present(sample.Get());
    if (result == S_OK) ++video->deferredPresents;
    if (FAILED(result))
    {
        sample.Reset();
        video->ReleaseDecoder();
        video->failure = result;
    }
}

HRESULT GreenVitaVideo::Present(IMFSample* sample) noexcept
{
    ComPtr<IMFMediaBuffer> buffer;
    ComPtr<IMFDXGIBuffer> dxgiBuffer;
    ComPtr<ID3D11Texture2D> texture;
    UINT subresource = 0;
    RETURN_IF_FAILED(sample->GetBufferByIndex(0, buffer.GetAddressOf()));
    RETURN_IF_FAILED(buffer.As(&dxgiBuffer));
    RETURN_IF_FAILED(dxgiBuffer->GetResource(IID_PPV_ARGS(texture.GetAddressOf())));
    RETURN_IF_FAILED(dxgiBuffer->GetSubresourceIndex(&subresource));

    D3D11_TEXTURE2D_DESC textureDescription{};
    texture->GetDesc(&textureDescription);
    if (textureDescription.Format != DXGI_FORMAT_NV12) return MF_E_UNSUPPORTED_D3D_TYPE;
    if (!processor)
    {
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
        content.InputFrameRate = content.OutputFrameRate = frameRate;
        content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        content.InputWidth = inputWidth;
        content.InputHeight = inputHeight;
        content.OutputWidth = outputWidth;
        content.OutputHeight = outputHeight;
        content.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        processorEnumerator.Reset();
        outputView.Reset();
        RETURN_IF_FAILED(videoDevice->CreateVideoProcessorEnumerator(
            &content, processorEnumerator.GetAddressOf()));
        RETURN_IF_FAILED(videoDevice->CreateVideoProcessor(
            processorEnumerator.Get(), 0, processor.GetAddressOf()));
        videoContext->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        videoContext->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &sourceRect);
        const uint32_t width = sourceRect.right - sourceRect.left;
        const uint32_t height = sourceRect.bottom - sourceRect.top;
        visibleSize.store((width << 16) | height, std::memory_order_relaxed);
    }

    if (!outputView)
    {
        ComPtr<ID3D11Texture2D> backBuffer;
        RETURN_IF_FAILED(swapChain->GetBuffer(0, IID_PPV_ARGS(backBuffer.GetAddressOf())));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        RETURN_IF_FAILED(videoDevice->CreateVideoProcessorOutputView(
            backBuffer.Get(), processorEnumerator.Get(), &view, outputView.GetAddressOf()));
    }

    ComPtr<ID3D11VideoProcessorInputView> inputView;
    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC view{};
    view.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    view.Texture2D.MipSlice = subresource % textureDescription.MipLevels;
    view.Texture2D.ArraySlice = subresource / textureDescription.MipLevels;
    RETURN_IF_FAILED(videoDevice->CreateVideoProcessorInputView(
        texture.Get(), processorEnumerator.Get(), &view, inputView.GetAddressOf()));

    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = inputView.Get();
    RETURN_IF_FAILED(videoContext->VideoProcessorBlt(processor.Get(), outputView.Get(), 0, 1, &stream));
    const HRESULT result = swapChain->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
    if (result == DXGI_ERROR_WAS_STILL_DRAWING)
    {
        // No successful Present to produce a new readiness signal.
        permit = true;
        ++busyFrames;
        return S_FALSE;
    }
    if (result == S_OK) ++presentedFrames;
    return result;
}

HRESULT WINAPI GreenVitaVideoCreate(IUnknown* panel, uint32_t width, uint32_t height,
    uint32_t framesPerSecond, GreenVitaVideo** session) noexcept
{
    if (!session) return E_POINTER;
    *session = nullptr;
    if (!panel || !width || !height || !framesPerSecond || framesPerSecond > 120) return E_INVALIDARG;
    VideoGuard guard;
    if (activeVideo) return HRESULT_FROM_WIN32(ERROR_BUSY);
    auto instance = new (std::nothrow) GreenVitaVideo;
    if (!instance) return E_OUTOFMEMORY;
    const HRESULT result = instance->Initialize(panel, width, height, framesPerSecond);
    if (FAILED(result)) delete instance;
    else activeVideo = *session = instance;
    return result;
}

HRESULT GreenVitaVideo::Submit(const uint8_t* annexB, uint32_t length, uint32_t rtpTimestamp,
    BOOL keyFrame, BOOL discontinuous) noexcept
{
    if (!annexB || !length) return E_INVALIDARG;
    if (discontinuous)
    {
        if (pending) { pending.Reset(); ++replaced; }
        RETURN_IF_FAILED(decoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0));
        RETURN_IF_FAILED(decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
        waitingForKeyFrame = true;
    }
    if (waitingForKeyFrame && !keyFrame) return S_FALSE;

    // Subtraction in the 32-bit RTP clock handles rollover. Retain the monotonic
    // decoder timeline across loss or a timestamp reset.
    if (hasTimestamp)
    {
        const uint32_t delta = rtpTimestamp - previousRtpTimestamp;
        presentationTime += delta > 0 && delta <= 90000
            ? static_cast<int64_t>(delta) * 10000000 / 90000 : frameDuration;
    }
    previousRtpTimestamp = rtpTimestamp;
    hasTimestamp = true;

    ComPtr<IMFMediaBuffer> inputBuffer;
    ComPtr<IMFSample> inputSample;
    RETURN_IF_FAILED(MFCreateMemoryBuffer(length, inputBuffer.GetAddressOf()));
    BYTE* destination = nullptr;
    RETURN_IF_FAILED(inputBuffer->Lock(&destination, nullptr, nullptr));
    std::memcpy(destination, annexB, length);
    RETURN_IF_FAILED(inputBuffer->Unlock());
    RETURN_IF_FAILED(inputBuffer->SetCurrentLength(length));
    RETURN_IF_FAILED(MFCreateSample(inputSample.GetAddressOf()));
    RETURN_IF_FAILED(inputSample->AddBuffer(inputBuffer.Get()));
    RETURN_IF_FAILED(inputSample->SetSampleTime(presentationTime));
    RETURN_IF_FAILED(inputSample->SetSampleDuration(frameDuration));
    RETURN_IF_FAILED(inputSample->SetUINT32(MFSampleExtension_CleanPoint, keyFrame != FALSE));
    if (waitingForKeyFrame)
        RETURN_IF_FAILED(inputSample->SetUINT32(MFSampleExtension_Discontinuity, TRUE));

    HRESULT result = decoder->ProcessInput(0, inputSample.Get(), 0);
    if (result == MF_E_NOTACCEPTING)
    {
        RETURN_IF_FAILED(Drain());
        result = decoder->ProcessInput(0, inputSample.Get(), 0);
    }
    RETURN_IF_FAILED(result);
    waitingForKeyFrame = false;
    return Drain();
}

HRESULT WINAPI GreenVitaVideoTrySubmitRtp(const uint8_t* annexB, uint32_t length,
    uint32_t rtpTimestamp, BOOL keyFrame, BOOL discontinuous) noexcept
{
    VideoGuard guard;
    if (!activeVideo || FAILED(activeVideo->failure.load(std::memory_order_relaxed))) return S_FALSE;
    const HRESULT result = activeVideo->Submit(annexB, length, rtpTimestamp, keyFrame, discontinuous);
    if (result == S_FALSE) return HRESULT_FROM_WIN32(ERROR_RETRY);
    if (SUCCEEDED(result)) return S_OK;
    // The original WebRTC decoder can start as soon as this call returns.
    activeVideo->ReleaseDecoder();
    activeVideo->failure.store(result, std::memory_order_relaxed);
    return S_FALSE;
}

HRESULT WINAPI GreenVitaVideoSetViewport(GreenVitaVideo* session,
    float widthDip, float heightDip) noexcept
{
    VideoGuard guard;
    if (!session || activeVideo != session || !(widthDip > 0 && heightDip > 0))
        return E_INVALIDARG;

    // XAML applies its composition scale after this transform. Map the entire
    // fixed-size back buffer to logical panel units, including after rotation.
    ComPtr<IDXGISwapChain2> composition;
    RETURN_IF_FAILED(session->swapChain.As(&composition));
    DXGI_MATRIX_3X2_F transform{};
    transform._11 = widthDip / session->outputWidth;
    transform._22 = heightDip / session->outputHeight;
    return composition->SetMatrixTransform(&transform);
}

uint32_t WINAPI GreenVitaVideoPresentedFrames(GreenVitaVideo* session) noexcept
{
    return session ? session->presentedFrames.load(std::memory_order_relaxed) : 0;
}

void WINAPI GreenVitaVideoReadStats(GreenVitaVideo* session, uint32_t* decoded,
    uint32_t* busy, uint32_t* width, uint32_t* height) noexcept
{
    const auto size = session->visibleSize.load(std::memory_order_relaxed);
    *width = size >> 16;
    *height = size & 0xffff;
    *decoded = session->decodedFrames.load(std::memory_order_relaxed);
    *busy = session->busyFrames.load(std::memory_order_relaxed);
}

uint32_t WINAPI GreenVitaVideoReadPacing(GreenVitaVideo* session,
    uint32_t* replaced, uint32_t* deferred) noexcept
{
    *replaced = session->replaced.load(std::memory_order_relaxed);
    *deferred = session->deferredPresents.load(std::memory_order_relaxed);
    return session->pacing.load(std::memory_order_relaxed) ? 1u : 0u;
}

void WINAPI GreenVitaVideoDestroy(GreenVitaVideo* session) noexcept
{
    {
        VideoGuard guard;
        if (!session || activeVideo != session) return;
        session->ReleaseDecoder();
        activeVideo = nullptr;
    }
    delete session;
}

HRESULT WINAPI GreenVitaVideoGetFailure(GreenVitaVideo* session) noexcept
{
    return session ? session->failure.load(std::memory_order_relaxed) : E_POINTER;
}
