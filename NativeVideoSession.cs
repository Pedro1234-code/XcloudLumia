using System;
using Windows.UI.Xaml.Controls;
#if GREENVITA_NATIVE_VIDEO
using System.Runtime.InteropServices;
#endif

namespace GreenVitaUwp
{
    // The renderer is owned by MainPage and used only on its dispatcher.
    internal sealed class NativeVideoSession : IDisposable
    {
        public struct Stats
        {
            public uint Decoded, Busy, Width, Height, Replaced, Deferred;
            public bool Pacing;
        }

        public Stats ReadStats()
        {
            var stats = new Stats();
#if GREENVITA_NATIVE_VIDEO
            if (handle != IntPtr.Zero)
            {
                GreenVitaVideoReadStats(handle, out stats.Decoded, out stats.Busy, out stats.Width, out stats.Height);
                stats.Pacing = GreenVitaVideoReadPacing(handle, out stats.Replaced, out stats.Deferred) != 0;
            }
#endif
            return stats;
        }

#if GREENVITA_NATIVE_VIDEO
        private IntPtr handle;

        private NativeVideoSession(IntPtr handle)
        {
            this.handle = handle;
        }

        public static NativeVideoSession TryCreate(SwapChainPanel panel, CloudVideoPreferences video)
        {
            IntPtr panelUnknown = IntPtr.Zero;
            try
            {
                if (GreenVitaWebRtcNativeVideoVersion() != 2) return null;
                panelUnknown = Marshal.GetIUnknownForObject(panel);
                var status = GreenVitaVideoCreate(panelUnknown, (uint)video.Width,
                    (uint)video.Height, (uint)video.Fps, out var session);
                if (status < 0)
                {
                    XcloudRtcClient.Log($"media: native D3D11 initialization failed (0x{status:X8})");
                    return null;
                }
                return new NativeVideoSession(session);
            }
            catch (Exception ex)
            {
                XcloudRtcClient.Log("media: native D3D11 initialization unavailable " + ex.Message);
                return null;
            }
            finally
            {
                if (panelUnknown != IntPtr.Zero) Marshal.Release(panelUnknown);
            }
        }

        public int Failure => handle == IntPtr.Zero ? 0 : GreenVitaVideoGetFailure(handle);
        public void SetViewport(double width, double height)
        {
            if (handle == IntPtr.Zero) return;
            var result = GreenVitaVideoSetViewport(handle, (float)width, (float)height);
            XcloudRtcClient.Log(FormattableString.Invariant(
                $"media: D3D11 viewport={width:F1}x{height:F1} DIP, transform=0x{result:X8}"));
        }
        public uint PresentedFrames => handle == IntPtr.Zero ? 0 : GreenVitaVideoPresentedFrames(handle);

        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            var session = handle;
            handle = IntPtr.Zero;
            GreenVitaVideoDestroy(session);
        }

        [DllImport("Org.webrtc.dll", ExactSpelling = true)]
        private static extern uint GreenVitaWebRtcNativeVideoVersion();

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern int GreenVitaVideoCreate(IntPtr panel, uint width, uint height, uint fps, out IntPtr session);

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern int GreenVitaVideoGetFailure(IntPtr session);

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern int GreenVitaVideoSetViewport(IntPtr session, float widthDip, float heightDip);

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern uint GreenVitaVideoPresentedFrames(IntPtr session);

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern void GreenVitaVideoReadStats(IntPtr session, out uint decoded,
            out uint busy, out uint width, out uint height);

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern uint GreenVitaVideoReadPacing(IntPtr session, out uint replaced, out uint deferred);

        [DllImport("GreenVitaNativeVideo.dll", ExactSpelling = true)]
        private static extern void GreenVitaVideoDestroy(IntPtr session);
#else
        private NativeVideoSession() { }
        public static NativeVideoSession TryCreate(SwapChainPanel panel, CloudVideoPreferences video) => null;
        public int Failure => 0;
        public void SetViewport(double width, double height) { }
        public uint PresentedFrames => 0;
        public void Dispose() { }
#endif
    }
}
