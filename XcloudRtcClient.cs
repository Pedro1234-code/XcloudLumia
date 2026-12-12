using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Org.WebRtc;
using Windows.Gaming.Input;
using Windows.UI.Core;
using Windows.Storage;
using Windows.Data.Json;
using Windows.System.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PlaybackSource = Windows.Media.Core.IMediaSource;

namespace GreenVitaUwp
{
    internal sealed class StreamNetworkStats
    {
        public double? RoundTripMilliseconds { get; set; }
        public ulong? DecodedFrames { get; set; }
        public ulong? LostPackets { get; set; }
        public ulong? BytesReceived { get; set; }
        public ulong? AudioBytes { get; set; }
        public string Codec { get; set; }
        public string VideoStatsId { get; set; }
    }

    // The UWP WebRTC wrapper owns RTP/DTLS/SCTP. This class connects that peer
    // to xCloud's HTTP signaling endpoints and implements the channel startup handshake.
    public sealed class XcloudRtcClient : IDisposable
    {
        private const string AccessKey = "4BDB3609-C1F1-4195-9B37-FEFF45DA8B8E";
        private static bool webRtcInitialized;
        private const int GamepadReportSize = 38;
        private const GamepadButtons DirectionButtons = GamepadButtons.DPadUp | GamepadButtons.DPadDown |
            GamepadButtons.DPadLeft | GamepadButtons.DPadRight;
        private readonly XboxClient xbox;
        private readonly CloudSession session;
        private readonly CoreDispatcher dispatcher;
        private readonly RTCPeerConnection peer;
        private readonly IWebRtcFactory factory;
        private readonly IRTCDataChannel chat;
        private readonly IRTCDataChannel control;
        private readonly IRTCDataChannel input;
        private readonly IRTCDataChannel message;
        private readonly RTCDataChannel messageEvents;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly CancellationToken stopToken;
        private readonly RTCPeerConnection_OnIceCandidateDelegate iceHandler;
        private readonly RTCPeerConnection_OnTrackDelegate trackHandler;
        private readonly RTCDataChannel_OnMessageDelegate messageHandler;
        private readonly object iceLock = new object();
        private readonly object inputSequenceLock = new object();
        private readonly object gamepadPumpLock = new object();
        private readonly object virtualPadLock = new object();
        private readonly Stopwatch inputClock = new Stopwatch();
        private long virtualChangeTicks;
        private long lastInputSend, inputDelayTicks, inputGapTicks;
        private int inputSamples, gapSamples;

        internal void ReadInputStats(out double? delay, out double? interval)
        {
            lock (gamepadPumpLock)
            {
                double ms = 1000.0 / Stopwatch.Frequency;
                delay = inputSamples > 0 ? inputDelayTicks * ms / inputSamples : (double?)null;
                interval = gapSamples > 0 ? inputGapTicks * ms / gapSamples : (double?)null;
                ResetInputStats();
            }
        }

        private void ResetInputStats()
        {
            inputDelayTicks = inputGapTicks = 0;
            inputSamples = gapSamples = 0;
        }
        private static readonly TimeSpan GameMenuHold = TimeSpan.FromMilliseconds(3500);
        private readonly List<CloudIceCandidate> localCandidates = new List<CloudIceCandidate>();
        private readonly HashSet<string> remoteIceCandidateKeys = new HashSet<string>();
        private IMediaStreamTrack videoTrack;
        private ThreadPoolTimer gamepadTimer;
        private uint inputSequence;
        private bool receivedHandshakeAck;
        private bool controllerAnnounced;
        private volatile bool gameMenuOpen;
        private volatile bool menuKeyDown;
        private volatile bool leftTriggerKeyDown;
        private volatile bool rightTriggerKeyDown;
        internal volatile bool UseXInputTriggers;
        internal volatile bool SwapTriggers;

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputState
        {
            public uint Packet;
            public ushort Buttons;
            public byte LT, RT;
            public short LX, LY, RX, RY;
        }

        [DllImport("xinput1_4.dll", ExactSpelling = true)]
        private static extern uint XInputGetState(uint index, out XInputState state);

        private int triggerSlot = -1;
        private bool xinputUnavailable;
        private long nextSlotScan;

        private bool TryReadTriggers(long now, ref GamepadReading reading)
        {
            if (xinputUnavailable || now < nextSlotScan) return false;
            try
            {
                XInputState state;
                if (triggerSlot < 0)
                {
                    // Never combine two controllers. XInput slots need not start at zero.
                    nextSlotScan = now + 2000;
                    int found = -1;
                    for (uint i = 0; i < 4; i++)
                    {
                        if (XInputGetState(i, out state) != 0) continue;
                        if (found >= 0) return false;
                        found = (int)i;
                    }
                    if (found < 0) return false;
                    triggerSlot = found;
                    nextSlotScan = 0;
                }
                if (XInputGetState((uint)triggerSlot, out state) != 0)
                {
                    triggerSlot = -1;
                    nextSlotScan = now + 2000;
                    return false;
                }
                reading.LeftTrigger = state.LT / 255.0;
                reading.RightTrigger = state.RT / 255.0;
                return true;
            }
            catch (Exception ex) when (ex is TypeLoadException || ex is BadImageFormatException)
            {
                xinputUnavailable = true;
                Log("gamepad: XInput unavailable, using Windows.Gaming.Input");
                return false;
            }
        }

#if GREENVITA_NATIVE_VIDEO
        [DllImport("Org.WebRtc.dll", ExactSpelling = true)]
        private static extern void GreenVitaAudioStats(out int stage, out int blocks, out int signal);
#endif
        internal static string AudioOutputStats()
        {
#if GREENVITA_NATIVE_VIDEO
            try
            {
                GreenVitaAudioStats(out int stage, out int blocks, out int signal);
                return $"WASAPI game stage={stage}, blocks={blocks}, nonzero probes={signal}";
            }
            catch (TypeLoadException) { return "legacy WASAPI"; }
#else
            return "system WebRTC";
#endif
        }

        internal void SetTriggerKeyDown(bool left, bool down)
        {
            if (left) leftTriggerKeyDown = down;
            else rightTriggerKeyDown = down;
        }

        internal void ClearTriggerKeys()
        {
            leftTriggerKeyDown = rightTriggerKeyDown = false;
        }
        private volatile bool virtualPadEnabled;
        private volatile bool physicalPadPresent;
        private int menuInputReset;
        private GamepadReading virtualPad;
        private GamepadButtons virtualPresses;
        private struct TouchTrigger
        {
            private long expires;
            private int pending;
            public int Presses, Reports;

            public void Update(bool pressed, bool canceled, long now)
            {
                if (canceled) pending = 0;
                else if (pressed)
                {
                    // Cover two input reports even when the tap ends between ticks.
                    pending = 2;
                    expires = now + Stopwatch.Frequency / 10;
                    Presses++;
                }
            }

            public double Sample(double held, long now)
            {
                if (now >= expires) pending = 0;
                if (pending > 0)
                {
                    pending--;
                    held = 1;
                }
                if (held > 0) Reports++;
                return held;
            }
        }

        private TouchTrigger virtualLeft, virtualRight;
        private long virtualPulseStarted;
        private static readonly long VirtualPulseLifetime = Stopwatch.Frequency / 20;
        private bool disposed;
        private DateTime nextKeepaliveUtc = DateTime.UtcNow.AddSeconds(30);
        private DateTime nextIcePollUtc = DateTime.MinValue;
        private DateTime nextErrorStatusUtc = DateTime.MinValue;

        public XcloudRtcClient(XboxClient xbox, CloudSession session, CoreDispatcher dispatcher)
        {
            Log("constructor: begin (background gamepad revision)");
            this.xbox = xbox;
            this.session = session;
            this.dispatcher = dispatcher;
            stopToken = stop.Token;
            if (!dispatcher.HasThreadAccess)
                throw new InvalidOperationException("The WebRTC client must be created on the UI thread.");
            if (!webRtcInitialized)
            {
                Log("constructor: initializing WebRTC event queue");
                WebRtcLib.Setup(new WebRtcLibConfiguration { Queue = EventQueue.GetDefaultForUi() });
                webRtcInitialized = true;
            }
            Log("constructor: creating factory");
            factory = new WebRtcFactory(new WebRtcFactoryConfiguration
            {
                AudioCapturingEnabled = false,
                AudioRenderingEnabled = true
            });

            var iceServers = new List<RTCIceServer> {
                new RTCIceServer { Uri = "stun:stun.l.google.com:19302" }
            };
            Log("constructor: creating peer");
            peer = new RTCPeerConnection(new RTCConfiguration {
                Factory = factory,
                SdpSemantics = RTCSdpSemantics.UnifiedPlan,
                BundlePolicy = RTCBundlePolicy.Balanced,
                PrerendererSmoothing = false,
                IceServers = iceServers
            });
            Log("constructor: subscribing peer events");
            iceHandler = Peer_OnIceCandidate;
            trackHandler = Peer_OnTrack;
            messageHandler = Message_OnMessage;
            try
            {
                peer.OnIceCandidate += iceHandler;
                peer.OnTrack += trackHandler;
                Log("constructor: creating channels");
                chat = CreateChannel("chat", "chatV1", 1);
                control = CreateChannel("control", "controlV1", 3);
                input = CreateChannel("input", "1.0", 5, lowLatency: true);
                message = CreateChannel("message", "messageV1", 7);

                Log("constructor: adding transceivers");
                var videoTransceiver = peer.AddTransceiver("video");
                videoTransceiver.Direction = RTCRtpTransceiverDirection.Recvonly;
                var audioTransceiver = peer.AddTransceiver("audio");
                audioTransceiver.Direction = RTCRtpTransceiverDirection.Recvonly;

                Log("constructor: subscribing message callback");
                messageEvents = message as RTCDataChannel ?? RTCDataChannel.Cast(message);
                if (messageEvents == null)
                    throw new InvalidOperationException("WebRTC created the message data channel but could not expose its events.");
                messageEvents.OnMessage += messageHandler;
                Log("constructor: complete");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal static void Log(string message)
        {
            var line = DateTime.UtcNow.ToString("o") + " " + message + Environment.NewLine;
            Debug.WriteLine(line);
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "xcloud-rtc.log"), line); }
            catch { }
        }

        public event Action<string> StatusChanged;
        public event Action<bool> ControllerStateChanged;
        public event Action GameMenuRequested;

        internal void SetGameMenuOpen(bool open)
        {
            if (gameMenuOpen == open) return;
            // Gate the sender before clearing on open; clear before unblocking it on close.
            if (open) gameMenuOpen = true;
            ClearVirtualPad();
            Interlocked.Exchange(ref menuInputReset, 1);
            if (!open) gameMenuOpen = false;
        }
        internal void SetVirtualPadEnabled(bool enabled)
        {
            virtualPadEnabled = enabled;
            if (!enabled) ClearVirtualPad();
        }

        internal void SetVirtualPadReading(GamepadReading reading, GamepadButtons canceledButtons, bool canceledLeft, bool canceledRight)
        {
            lock (virtualPadLock)
            {
                if (!virtualPadEnabled || physicalPadPresent || gameMenuOpen) return;
                virtualPresses &= ~canceledButtons;
                var now = Stopwatch.GetTimestamp();
                virtualLeft.Update(reading.LeftTrigger > 0 && virtualPad.LeftTrigger == 0, canceledLeft, now);
                virtualRight.Update(reading.RightTrigger > 0 && virtualPad.RightTrigger == 0, canceledRight, now);
                // A tap that finishes between two RTC ticks must still be sent once.
                var presses = reading.Buttons & ~virtualPad.Buttons;
                if (presses != GamepadButtons.None)
                {
                    if (now - virtualPulseStarted >= VirtualPulseLifetime || virtualPresses == GamepadButtons.None)
                    {
                        ClearVirtualPulses();
                        virtualPulseStarted = now;
                    }
                    // The D-pad is one contact; don't replay two opposing directions from a fast slide.
                    if ((presses & DirectionButtons) != GamepadButtons.None) virtualPresses &= ~DirectionButtons;
                    virtualPresses |= presses;
                }
                virtualChangeTicks = now;
                virtualPad = reading;
            }
        }

        private void ClearVirtualPulses()
        {
            virtualPresses = GamepadButtons.None;
            virtualPulseStarted = 0;
        }

        internal void ClearVirtualPad()
        {
            lock (virtualPadLock)
            {
                virtualPad = default(GamepadReading);
                virtualLeft = virtualRight = default(TouchTrigger);
                virtualChangeTicks = 0;
                ClearVirtualPulses();
            }
        }

        private GamepadReading ConsumeVirtualPadReading(long now, out long changedAt)
        {
            lock (virtualPadLock)
            {
                changedAt = 0;
                if (!virtualPadEnabled || physicalPadPresent || gameMenuOpen) return default(GamepadReading);
                changedAt = virtualChangeTicks;
                virtualChangeTicks = 0;
                if (now - virtualPulseStarted >= VirtualPulseLifetime) ClearVirtualPulses();
                var reading = virtualPad;
                var presses = virtualPresses;
                if ((reading.Buttons & DirectionButtons) != GamepadButtons.None) presses &= ~DirectionButtons;
                reading.Buttons |= presses;
                reading.LeftTrigger = virtualLeft.Sample(reading.LeftTrigger, now);
                reading.RightTrigger = virtualRight.Sample(reading.RightTrigger, now);
                ClearVirtualPulses();
                return reading;
            }
        }
        internal void SetMenuKeyDown(bool down)
        {
            if (menuKeyDown == down) return;
            menuKeyDown = down;
            Log("sidebar: GamepadMenu do Windows " + (down ? "pressionado" : "solto"));
        }

        internal async Task<StreamNetworkStats> GetStreamStatsAsync()
        {
            var result = new StreamNetworkStats();
            if (stopToken.IsCancellationRequested) return result;
            var types = new RTCStatsTypeSet(new Dictionary<RTCStatsType, object>
            {
                { RTCStatsType.Transport, true },
                { RTCStatsType.CandidatePair, true },
                { RTCStatsType.InboundRtp, true },
                { RTCStatsType.Codec, true }
            });
            var report = await ((IRTCStatsProvider)peer).GetStats(types);
            if (report == null || stopToken.IsCancellationRequested) return result;

            string videoTransportId = null;
            string videoCodecId = null;
            string defaultSelectedPairId = null;
            RTCIceCandidatePairStats nominatedPair = null;
            foreach (var id in report.StatsIds)
            {
                var entry = report.GetStats(id);
                switch (entry?.StatsType)
                {
                    case RTCStatsType.InboundRtp:
                        var inbound = RTCInboundRtpStreamStats.Cast(entry);
                        if (inbound != null && string.Equals(inbound.Kind, "audio", StringComparison.OrdinalIgnoreCase))
                            result.AudioBytes = result.AudioBytes.GetValueOrDefault() + inbound.BytesReceived;
                        if (inbound != null && string.Equals(inbound.Kind, "video", StringComparison.OrdinalIgnoreCase) &&
                            (videoTransportId == null || inbound.FramesDecoded.GetValueOrDefault() > result.DecodedFrames.GetValueOrDefault()))
                        {
                            videoTransportId = inbound.TransportId;
                            result.DecodedFrames = inbound.FramesDecoded;
                            result.LostPackets = inbound.PacketsLost;
                            result.BytesReceived = inbound.BytesReceived;
                            videoCodecId = inbound.CodecId;
                            result.VideoStatsId = id;
                        }
                        break;
                    case RTCStatsType.Transport:
                        var transport = RTCTransportStats.Cast(entry);
                        if (transport != null && !string.IsNullOrEmpty(transport.SelectedCandidatePairId))
                            defaultSelectedPairId = transport.SelectedCandidatePairId;
                        break;
                    case RTCStatsType.CandidatePair:
                        var pair = RTCIceCandidatePairStats.Cast(entry);
                        if (pair != null && pair.Nominated && pair.State == RTCStatsIceCandidatePairState.Succeeded &&
                            (nominatedPair == null || pair.BytesReceived > nominatedPair.BytesReceived))
                            nominatedPair = pair;
                        break;
                }
            }
            if (!string.IsNullOrEmpty(videoCodecId))
            {
                var entry = report.GetStats(videoCodecId);
                if (entry?.StatsType == RTCStatsType.Codec)
                    result.Codec = RTCCodecStats.Cast(entry)?.MimeType;
            }
            var selectedPairId = defaultSelectedPairId;
            if (!string.IsNullOrEmpty(videoTransportId))
            {
                var entry = report.GetStats(videoTransportId);
                if (entry?.StatsType == RTCStatsType.Transport)
                {
                    var transport = RTCTransportStats.Cast(entry);
                    if (!string.IsNullOrEmpty(transport?.SelectedCandidatePairId))
                        selectedPairId = transport.SelectedCandidatePairId;
                }
            }
            RTCIceCandidatePairStats selected = nominatedPair;
            if (!string.IsNullOrEmpty(selectedPairId))
            {
                var entry = report.GetStats(selectedPairId);
                if (entry?.StatsType == RTCStatsType.CandidatePair)
                    selected = RTCIceCandidatePairStats.Cast(entry) ?? nominatedPair;
            }
            if (selected != null && selected.CurrentRoundTripTime > TimeSpan.Zero)
                result.RoundTripMilliseconds = selected.CurrentRoundTripTime.TotalMilliseconds;
            return result;
        }

        internal async Task<PlaybackSource> StartAsync(NativeVideoSession nativeVideo)
        {
            try
            {
                Log("start: begin");
                StatusChanged?.Invoke(Ui.Text("Offer"));
                var generatedOffer = await peer.CreateOffer(new RTCOfferOptions { UseRtpMux = true });
                stopToken.ThrowIfCancellationRequested();
                Log("start: offer created");
                var offerSdp = PrepareXcloudOffer(generatedOffer.Sdp);
                var offer = new RTCSessionDescription(new RTCSessionDescriptionInit { Type = RTCSdpType.Offer, Sdp = offerSdp });
                await peer.SetLocalDescription(offer);
                stopToken.ThrowIfCancellationRequested();
                var answerSdp = await xbox.SubmitSdpOfferAsync(session, offerSdp);
                stopToken.ThrowIfCancellationRequested();
                Log("start: SDP answer received");
                await peer.SetRemoteDescription(new RTCSessionDescription(new RTCSessionDescriptionInit { Type = RTCSdpType.Answer, Sdp = answerSdp }));
                stopToken.ThrowIfCancellationRequested();
                Log("start: remote description applied");
                StartIcePump();
                await WaitForChannelsAsync();
                StartGamepadPump();
                return await WaitForVideoSourceAsync(nativeVideo);
            }
            catch (Exception ex)
            {
                Log("start: exception " + ex);
                throw;
            }
        }

        internal async Task<PlaybackSource> WaitForVideoSourceAsync(NativeVideoSession nativeVideo = null)
        {
            var elapsed = Stopwatch.StartNew();
            var nextKeyframeRequest = TimeSpan.FromSeconds(1);
            Log("media: waiting for video source after channel startup");
            StatusChanged?.Invoke(Ui.Text("Frame"));
            while (elapsed.Elapsed < TimeSpan.FromSeconds(20))
            {
                stopToken.ThrowIfCancellationRequested();
                if (nativeVideo != null)
                {
                    if (nativeVideo.Failure < 0 || elapsed.Elapsed >= TimeSpan.FromSeconds(4))
                    {
                        Log($"media: falling back from native D3D11 (0x{nativeVideo.Failure:X8})");
                        nativeVideo.Dispose();
                        nativeVideo = null;
                        nextKeyframeRequest = elapsed.Elapsed;
                    }
                    else if (nativeVideo.PresentedFrames > 0)
                    {
                        Log("media: first native D3D11 frame presented");
                        return null;
                    }
                }
                var track = Volatile.Read(ref videoTrack);
                // The wrapper creates this source from the first frame, after it announces the track.
                var source = track?.Source?.Source;
                if (source != null)
                {
                    Log("media: first video frame produced a playback source");
                    return source;
                }

                if (elapsed.Elapsed >= nextKeyframeRequest && control.ReadyState == RTCDataChannelState.Open)
                {
                    nextKeyframeRequest = elapsed.Elapsed + TimeSpan.FromSeconds(2);
                    Log("media: requesting initial keyframe");
                    control.Send("{\"message\":\"videoKeyframeRequested\",\"ifrRequested\":true}");
                }
                await Task.Delay(100, stopToken);
            }
            throw new TimeoutException(Volatile.Read(ref videoTrack) == null
                ? "The WebRTC session did not announce a video track."
                : "The WebRTC session did not produce a playable video source.");
        }

        private async Task WaitForChannelsAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            var sentHandshake = false;
            string previousChannelStates = null;
            Log("channels: waiting for data channels");
            while (DateTime.UtcNow < deadline)
            {
                stopToken.ThrowIfCancellationRequested();
                var messageState = message.ReadyState;
                var controlState = control.ReadyState;
                var inputState = input.ReadyState;
                var channelStates = "message=" + messageState + ", control=" + controlState + ", input=" + inputState;
                if (channelStates != previousChannelStates)
                {
                    Log("channels: " + channelStates);
                    previousChannelStates = channelStates;
                }
                if (!sentHandshake && messageState == RTCDataChannelState.Open)
                {
                    Log("channels: sending handshake");
                    Message_OnOpen();
                    sentHandshake = true;
                }
                if (sentHandshake && receivedHandshakeAck &&
                    controlState == RTCDataChannelState.Open &&
                    inputState == RTCDataChannelState.Open &&
                    messageState == RTCDataChannelState.Open)
                {
                    Log("channels: sending startup messages");
                    CompleteHandshake();
                    Log("channels: startup complete");
                    return;
                }
                await Task.Delay(50, stopToken);
            }
            stopToken.ThrowIfCancellationRequested();
            var iceState = peer.IceConnectionState;
            var reason = "Timed out waiting for the xCloud data channels.";
            if (iceState != RTCIceConnectionState.Connected && iceState != RTCIceConnectionState.Completed)
                reason = "WebRTC ICE did not establish a route to the xCloud server.";
            else if (sentHandshake && !receivedHandshakeAck)
                reason = "xCloud did not acknowledge the data-channel handshake.";
            throw new TimeoutException(reason + " ICE=" + iceState + ", remote candidates applied=" +
                remoteIceCandidateKeys.Count + ", " + previousChannelStates + ".");
        }

        private static string PrepareXcloudOffer(string sdp)
        {
            var lines = new List<string>(sdp.Split(new[] { "\r\n" }, StringSplitOptions.None));
            PreferCodec(lines, "audio", "opus/48000", false);
            PreferCodec(lines, "video", "h264/90000", true);
            return string.Join("\r\n", lines);
        }

        private static void PreferCodec(List<string> lines, string media, string encoding, bool preferPacketizationModeOne)
        {
            var start = -1;
            var end = lines.Count;
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("m=" + media + " ", StringComparison.OrdinalIgnoreCase)) { start = i; break; }
            }
            if (start < 0) throw new InvalidOperationException("The WebRTC offer has no " + media + " media section.");
            for (var i = start + 1; i < lines.Count; i++)
                if (lines[i].StartsWith("m=", StringComparison.Ordinal)) { end = i; break; }
            var payload = (string)null;
            for (var i = start + 1; i < end; i++)
            {
                if (!lines[i].StartsWith("a=rtpmap:", StringComparison.OrdinalIgnoreCase)) continue;
                var space = lines[i].IndexOf(' ');
                if (space < 0 || lines[i].IndexOf(encoding, space + 1, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var offeredPayload = lines[i].Substring(9, space - 9);
                if (payload == null) payload = offeredPayload;
                if (!preferPacketizationModeOne) break;
                var fmtpPrefix = "a=fmtp:" + offeredPayload + " ";
                for (var j = start + 1; j < end; j++)
                {
                    if (!lines[j].StartsWith(fmtpPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var parameters = lines[j].Substring(fmtpPrefix.Length).Split(';');
                    if (Array.Exists(parameters, value => value.Trim() == "packetization-mode=1"))
                    {
                        payload = offeredPayload;
                        i = end;
                    }
                    break;
                }
            }
            if (payload == null) throw new InvalidOperationException("The installed WebRTC library did not offer " + encoding + ".");

            var mParts = lines[start].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var payloadIndex = Array.IndexOf(mParts, payload);
            if (payloadIndex < 0) throw new InvalidOperationException("The " + media + " codec is missing from its SDP media line.");
            if (payloadIndex > 3)
            {
                var ordered = new List<string>(mParts);
                ordered.RemoveAt(payloadIndex);
                ordered.Insert(3, payload);
                lines[start] = string.Join(" ", ordered);
            }

        }

        private IRTCDataChannel CreateChannel(string label, string protocol, ushort fallbackId, bool lowLatency = false)
        {
            var init = new RTCDataChannelInit
            {
                Protocol = protocol,
                Ordered = !lowLatency,
                Negotiated = false,
                Id = null,
                MaxPacketLifetime = null,
                MaxRetransmits = lowLatency ? (uint?)0 : null
            };
            var channel = peer.CreateDataChannel(label, init);
            if (channel == null)
            {
                Log("channels: " + label + " rejected automatic ID; retrying with " + fallbackId);
                init.Id = fallbackId;
                channel = peer.CreateDataChannel(label, init);
            }
            if (channel == null)
                throw new InvalidOperationException("WebRTC returned no " + label + " data channel after automatic and explicit ID attempts.");
            Log("channels: created " + label);
            return channel;
        }

        private void Peer_OnIceCandidate(IRTCPeerConnectionIceEvent evt)
        {
            try { QueueLocalIceCandidate(evt); }
            catch (Exception ex) { Log("ice: local candidate callback failed " + ex); }
        }

        private void QueueLocalIceCandidate(IRTCPeerConnectionIceEvent evt)
        {
            if (stopToken.IsCancellationRequested) return;
            if (evt == null || evt.Candidate == null || string.IsNullOrWhiteSpace(evt.Candidate.Candidate)) return;
            var candidate = evt.Candidate.Candidate.Trim();
            if (candidate.StartsWith("a=", StringComparison.OrdinalIgnoreCase)) candidate = candidate.Substring(2);
            if (!candidate.StartsWith("candidate:", StringComparison.OrdinalIgnoreCase)) return;
            lock (iceLock)
            {
                localCandidates.Add(new CloudIceCandidate {
                    Candidate = candidate,
                    SdpMid = string.IsNullOrEmpty(evt.Candidate.SdpMid) ? "0" : evt.Candidate.SdpMid,
                    SdpMLineIndex = Convert.ToUInt32(evt.Candidate.SdpMLineIndex),
                    UsernameFragment = evt.Candidate.UsernameFragment
                });
            }
        }

        private void Peer_OnTrack(IRTCTrackEvent evt)
        {
            try
            {
                if (stopToken.IsCancellationRequested) return;
                var track = evt?.Track;
                if (track != null && string.Equals(track.Kind, "video", StringComparison.OrdinalIgnoreCase))
                {
                    var selected = Interlocked.CompareExchange(ref videoTrack, track, null) == null;
                    Log((selected ? "media: selected video track" : "media: ignored additional video track") +
                        "; id=" + track.Id + "; mid=" + evt.Transceiver?.Mid);
                }
                else if (track != null && string.Equals(track.Kind, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    Log("media: remote audio track; mid=" + evt.Transceiver?.Mid);
                }
            }
            catch (Exception ex) { Log("media: track callback failed " + ex); }
        }

        private async void StartIcePump()
        {
            RTCIceConnectionState? previousState = null;
            string previousRemoteBatch = null;
            try
            {
                Log("ice: starting exchange");
                while (!stopToken.IsCancellationRequested)
                {
                    await Task.Delay(400, stopToken);
                    stopToken.ThrowIfCancellationRequested();
                    List<CloudIceCandidate> batch;
                    lock (iceLock)
                    {
                        if (localCandidates.Count == 0) batch = null;
                        else { batch = new List<CloudIceCandidate>(localCandidates); localCandidates.Clear(); }
                    }
                    if (batch != null)
                    {
                        try
                        {
                            await xbox.UploadIceCandidatesAsync(session, batch);
                            Log("ice: uploaded local candidates; count=" + batch.Count);
                        }
                        catch (Exception ex)
                        {
                            lock (iceLock) localCandidates.InsertRange(0, batch);
                            ReportTransient("Retrying local ICE candidates: " + ex.Message);
                        }
                    }
                    stopToken.ThrowIfCancellationRequested();

                    if (DateTime.UtcNow >= nextIcePollUtc)
                    {
                        nextIcePollUtc = DateTime.UtcNow.AddSeconds(1);
                        try
                        {
                            var remote = await xbox.PollIceCandidatesAsync(session);
                            if (stopToken.IsCancellationRequested) return;
                            var details = remote.Pending
                                ? "HTTP 204; waiting for server candidates"
                                : "received=" + remote.ReceivedCount + ", usable=" + remote.Candidates.Count +
                                  ", IPv4 Teredo fallbacks=" + remote.TeredoFallbackCount;
                            if (details != previousRemoteBatch)
                            {
                                Log("ice: remote exchange " + details);
                                previousRemoteBatch = details;
                            }
                            foreach (var candidate in remote.Candidates)
                            {
                                if (stopToken.IsCancellationRequested) return;
                                if (candidate.SdpMLineIndex > ushort.MaxValue) continue;
                                var key = candidate.Candidate + "|" + candidate.SdpMid + "|" + candidate.SdpMLineIndex;
                                if (remoteIceCandidateKeys.Contains(key)) continue;
                                try
                                {
                                    Log("ice: creating remote candidate");
                                    var init = new RTCIceCandidateInit
                                    {
                                        Candidate = candidate.Candidate,
                                        SdpMid = candidate.SdpMid,
                                        SdpMLineIndex = (ushort)candidate.SdpMLineIndex
                                    };
                                    if (!string.IsNullOrEmpty(candidate.UsernameFragment))
                                        init.UsernameFragment = candidate.UsernameFragment;
                                    var rtcCandidate = new RTCIceCandidate(init);
                                    Log("ice: adding remote candidate");
                                    await peer.AddIceCandidate(rtcCandidate);
                                    Log("ice: remote candidate added");
                                    remoteIceCandidateKeys.Add(key);
                                }
                                catch (Exception ex) { ReportTransient("Could not add remote ICE candidate: " + ex.Message, ex); }
                            }
                        }
                        catch (Exception ex) { ReportTransient("Retrying remote ICE polling: " + ex.Message, ex); }
                    }
                    if (stopToken.IsCancellationRequested) return;

                    if (DateTime.UtcNow >= nextKeepaliveUtc)
                    {
                        nextKeepaliveUtc = DateTime.UtcNow.AddSeconds(30);
                        try
                        {
                            var response = await xbox.SendKeepaliveAsync(session);
                            if (response.ContainsKey("code"))
                            {
                                var code = response.GetNamedString("code", "");
                                if (code == "SessionNotActive" || code == "SessionNotFound") throw new InvalidOperationException("The xCloud session ended.");
                            }
                        }
                        catch (Exception ex) { ReportTransient("Keepalive failed: " + ex.Message); }
                    }
                    if (stopToken.IsCancellationRequested) return;
                    var state = peer.IceConnectionState;
                    if (state != previousState)
                    {
                        Log("ice: state=" + state);
                        previousState = state;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log("ice: pump failed " + ex);
                if (!stopToken.IsCancellationRequested) StatusChanged?.Invoke("ICE signaling: " + ex.Message);
            }
        }

        private void ReportTransient(string status, Exception exception = null)
        {
            if (stopToken.IsCancellationRequested || DateTime.UtcNow < nextErrorStatusUtc) return;
            nextErrorStatusUtc = DateTime.UtcNow.AddSeconds(5);
            Log(exception == null ? status : status + Environment.NewLine + exception);
            StatusChanged?.Invoke(status);
        }

        private void SendInputMetadata()
        {
            var packet = new byte[15];
            WriteUInt16(packet, 0, 8); // ClientMetadata
            WriteUInt32(packet, 2, NextInputSequence());
            WriteDouble(packet, 6, inputClock.Elapsed.TotalMilliseconds);
            packet[14] = 0; // no touch points
            input.Send(packet);
        }

        private void StartGamepadPump()
        {
            bool? controllerConnected = null;
            var skippedReports = 0;
            var sentReports = 0;
            double maxLeftRead = 0, maxRightRead = 0;
            int maxLeftSent = 0, maxRightSent = 0;
            bool leftAnalogSeen = false, rightAnalogSeen = false;
            int digitalLeftReports = 0, digitalRightReports = 0;
            int xinputReports = 0, triggerChanges = 0, previousTriggers = 0;
            uint triggerHistory = 0;
            ulong maximumQueue = 0;
            var maximumTickGap = TimeSpan.Zero;
            var previousTick = inputClock.Elapsed;
            var windowStart = previousTick;
            var packet = new byte[GamepadReportSize];
            TimeSpan? menuDownAt = null;
            var menuHoldConsumed = false;
            var menuPulseFrames = 0;
            var wasMenuOpen = false;
            var waitForNeutral = false;
            var neutralFramesRemaining = 0;
            Gamepad previousPhysicalPad = null;
            var previousMenuButtons = GamepadButtons.None;
            gamepadTimer = ThreadPoolTimer.CreatePeriodicTimer(timer =>
            {
                // An overdue tick must never queue behind a send or replay stale input.
                if (!Monitor.TryEnter(gamepadPumpLock)) return;
                try
                {
                    if (stopToken.IsCancellationRequested) return;
                    var now = inputClock.Elapsed;
                    var tickGap = now - previousTick;
                    if (tickGap > maximumTickGap) maximumTickGap = tickGap;
                    previousTick = now;
                    var pads = Gamepad.Gamepads;
                    Gamepad physicalPad = null;
                    try { if (pads != null && pads.Count > 0) physicalPad = pads[0]; }
                    catch (ArgumentOutOfRangeException) { }
                    var connected = physicalPad != null;
                    if (!ReferenceEquals(previousPhysicalPad, physicalPad))
                    {
                        physicalPadPresent = connected;
                        ClearVirtualPad();
                        if (controllerConnected.HasValue) neutralFramesRemaining = 2;
                        waitForNeutral = connected && controllerConnected.HasValue;
                        menuDownAt = null;
                        menuHoldConsumed = false;
                        menuPulseFrames = 0;
                        menuKeyDown = false;
                        ClearTriggerKeys();
                        leftAnalogSeen = rightAnalogSeen = false;
                        triggerSlot = -1;
                        nextSlotScan = 0;
                        previousPhysicalPad = physicalPad;
                        lastInputSend = 0;
                        ResetInputStats();
                    }
                    var inputAvailable = connected || virtualPadEnabled;
                    if (!controllerConnected.HasValue || connected != controllerConnected.Value)
                    {
                        controllerConnected = connected;
                        ControllerStateChanged?.Invoke(connected);
                    }
                    if (inputAvailable && !controllerAnnounced && control.ReadyState == RTCDataChannelState.Open)
                    {
                        SendGamepadPresence(true);
                        controllerAnnounced = true;
                    }
                    else if (!inputAvailable && controllerAnnounced && control.ReadyState == RTCDataChannelState.Open)
                    {
                        if (input.ReadyState == RTCDataChannelState.Open)
                            SendGamepadFrame(packet, GamepadButtons.None, 0, 0, 0, 0, 0, 0);
                        SendGamepadPresence(false);
                        controllerAnnounced = false;
                    }
                    if (!connected)
                    {
                        menuDownAt = null;
                        menuHoldConsumed = false;
                        menuPulseFrames = 0;
                    }
                    if (inputAvailable && controllerAnnounced && input.ReadyState == RTCDataChannelState.Open)
                    {
                        // A pad can disappear between Count and indexing. Sample again on the next tick.
                        var reading = default(GamepadReading);
                        long inputStart = 0;
                        if (connected)
                        {
                            inputStart = Stopwatch.GetTimestamp();
                            try { reading = physicalPad.GetCurrentReading(); }
                            catch (ArgumentOutOfRangeException) { return; }
                            maxLeftRead = Math.Max(maxLeftRead, reading.LeftTrigger);
                            maxRightRead = Math.Max(maxRightRead, reading.RightTrigger);
                            leftAnalogSeen |= reading.LeftTrigger > 0;
                            rightAnalogSeen |= reading.RightTrigger > 0;
                            bool useXInput = UseXInputTriggers && pads.Count == 1;
                            if (!useXInput) triggerSlot = -1;
                            bool alternate = useXInput && TryReadTriggers((long)now.TotalMilliseconds, ref reading);
                            if (alternate) xinputReports++;
                            // Don't mix a delayed key event with a valid pair of axes.
                            if (!alternate && !leftAnalogSeen && !rightAnalogSeen && leftTriggerKeyDown)
                            {
                                reading.LeftTrigger = 1;
                                digitalLeftReports++;
                            }
                            if (!alternate && !leftAnalogSeen && !rightAnalogSeen && rightTriggerKeyDown)
                            {
                                reading.RightTrigger = 1;
                                digitalRightReports++;
                            }
                            if (SwapTriggers)
                            {
                                double left = reading.LeftTrigger;
                                reading.LeftTrigger = reading.RightTrigger;
                                reading.RightTrigger = left;
                            }
                        }
                        var menuButtons = reading.Buttons & (GamepadButtons.Menu | GamepadButtons.View);
                        if (menuButtons != previousMenuButtons)
                        {
                            previousMenuButtons = menuButtons;
                            Debug.WriteLine("sidebar: botões lidos do controle = " + menuButtons);
                        }

                        var capture = gameMenuOpen;
                        if (Interlocked.Exchange(ref menuInputReset, 0) != 0)
                        {
                            neutralFramesRemaining = 2;
                            if (!capture) waitForNeutral = connected;
                        }
                        if (wasMenuOpen && !capture) waitForNeutral = true;
                        var sendNeutral = capture || waitForNeutral || neutralFramesRemaining > 0;
                        if (sendNeutral)
                        {
                            // Keep the game neutral while the same pad navigates the sidebar.
                            if (!capture && !menuKeyDown && IsNeutral(reading)) waitForNeutral = false;
                            menuDownAt = null;
                            menuHoldConsumed = false;
                            menuPulseFrames = 0;
                            reading = default(GamepadReading);
                        }
                        else if (connected)
                        {
                            var menuDown = (menuButtons & GamepadButtons.Menu) != 0 || menuKeyDown;
                            if (menuDown)
                            {
                                if (!menuDownAt.HasValue) menuDownAt = now;
                                if (!menuHoldConsumed && now - menuDownAt.Value >= GameMenuHold)
                                {
                                    menuHoldConsumed = true;
                                    SetGameMenuOpen(true);
                                    capture = sendNeutral = true;
                                    reading = default(GamepadReading);
                                    GameMenuRequested?.Invoke();
                                }
                            }
                            else if (menuDownAt.HasValue)
                            {
                                if (!menuHoldConsumed) menuPulseFrames = 2;
                                menuDownAt = null;
                                menuHoldConsumed = false;
                            }
                            // A short press reaches the game on release. A long press is reserved for the sidebar.
                            reading.Buttons &= ~GamepadButtons.Menu;
                            if (!capture && menuPulseFrames != 0) reading.Buttons |= GamepadButtons.Menu;
                        }
                        wasMenuOpen = capture;
                        var queuedBytes = input.BufferedAmount;
                        if (queuedBytes > maximumQueue) maximumQueue = queuedBytes;
                        if (queuedBytes >= 2 * GamepadReportSize)
                        {
                            // The next tick samples the current state instead of extending the backlog.
                            skippedReports++;
                        }
                        else
                        {
                            if (!connected && !sendNeutral) reading = ConsumeVirtualPadReading(Stopwatch.GetTimestamp(), out inputStart);
                            SendGamepadFrame(packet, reading.Buttons, reading.LeftThumbstickX, reading.LeftThumbstickY, reading.RightThumbstickX, reading.RightThumbstickY, reading.LeftTrigger, reading.RightTrigger);
                            if (sendNeutral)
                            {
                                lastInputSend = 0;
                            }
                            else
                            {
                                long sent = Stopwatch.GetTimestamp();
                                if (inputStart > 0)
                                {
                                    inputDelayTicks += sent - inputStart;
                                    inputSamples++;
                                }
                                if (lastInputSend > 0)
                                {
                                    inputGapTicks += sent - lastInputSend;
                                    gapSamples++;
                                }
                                lastInputSend = sent;
                            }
                            maxLeftSent = Math.Max(maxLeftSent, packet[26] | (packet[27] << 8));
                            maxRightSent = Math.Max(maxRightSent, packet[28] | (packet[29] << 8));
                            int triggers = (packet[27] >= 32 ? 1 : 0) | (packet[29] >= 32 ? 2 : 0);
                            if (triggers != previousTriggers)
                            {
                                previousTriggers = triggers;
                                triggerHistory = (triggerHistory << 4) | (uint)triggers;
                                triggerChanges++;
                            }
                            if (sendNeutral && neutralFramesRemaining > 0) neutralFramesRemaining--;
                            if (menuPulseFrames != 0) menuPulseFrames--;
                            sentReports++;
                        }
                    }
                    var window = now - windowStart;
                    if (window >= TimeSpan.FromSeconds(5))
                    {
                        if (sentReports != 0 || skippedReports != 0)
                            Log(FormattableString.Invariant($"gamepad: sent={sentReports / window.TotalSeconds:F0}/s, max poll gap={maximumTickGap.TotalMilliseconds:F0} ms, max queue={maximumQueue} B, skipped={skippedReports}, physical LT/RT peak={maxLeftRead:F3}/{maxRightRead:F3}, packet LT/RT peak={maxLeftSent}/{maxRightSent}"));
                        windowStart = now;
                        sentReports = 0;
                        skippedReports = 0;
                        maxLeftRead = maxRightRead = 0;
                        maxLeftSent = maxRightSent = 0;
                        if (digitalLeftReports != 0 || digitalRightReports != 0)
                            Log($"gamepad: digital trigger samples LT/RT={digitalLeftReports}/{digitalRightReports}");
                        digitalLeftReports = digitalRightReports = 0;
                        if (virtualPadEnabled && !connected)
                        {
                            string touchStats = null;
                            lock (virtualPadLock)
                            {
                                if (virtualLeft.Presses + virtualRight.Presses + virtualLeft.Reports + virtualRight.Reports > 0)
                                    touchStats = $"gamepad: touch LT/RT presses={virtualLeft.Presses}/{virtualRight.Presses}, active reports={virtualLeft.Reports}/{virtualRight.Reports}";
                                virtualLeft.Presses = virtualRight.Presses = virtualLeft.Reports = virtualRight.Reports = 0;
                            }
                            if (touchStats != null) Log(touchStats);
                        }
                        if (triggerChanges > 0 || UseXInputTriggers)
                            Log($"gamepad: XInput samples={xinputReports}, swap={SwapTriggers}, LT/RT transitions={triggerChanges}, last 8 (0=up 1=LT 2=RT 3=both)={triggerHistory:X8}");
                        triggerChanges = xinputReports = 0;
                        triggerHistory = 0;
                        maximumQueue = 0;
                        maximumTickGap = TimeSpan.Zero;
                    }
                }
                catch (Exception ex)
                {
                    timer.Cancel();
                    Log("gamepad: exception " + ex);
                    if (!stopToken.IsCancellationRequested) StatusChanged?.Invoke("Gamepad input: " + ex.Message);
                }
                finally { Monitor.Exit(gamepadPumpLock); }
            }, TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60));
            Log("gamepad: background timer started; target=60 Hz");
        }

        private static bool IsNeutral(GamepadReading reading)
        {
            return reading.Buttons == GamepadButtons.None &&
                Math.Abs(reading.LeftThumbstickX) < 0.25 && Math.Abs(reading.LeftThumbstickY) < 0.25 &&
                Math.Abs(reading.RightThumbstickX) < 0.25 && Math.Abs(reading.RightThumbstickY) < 0.25 &&
                reading.LeftTrigger < 0.15 && reading.RightTrigger < 0.15;
        }

        private void SendGamepadFrame(byte[] packet, GamepadButtons buttons, double leftX, double leftY, double rightX, double rightY, double leftTrigger, double rightTrigger)
        {
            WriteUInt16(packet, 0, 2); // Gamepad report
            WriteUInt32(packet, 2, NextInputSequence());
            WriteDouble(packet, 6, inputClock.Elapsed.TotalMilliseconds);
            packet[14] = 1; // one gamepad frame
            packet[15] = 0;
            ushort mask = 0;
            if ((buttons & GamepadButtons.Menu) != 0) mask |= 4;
            if ((buttons & GamepadButtons.View) != 0) mask |= 8;
            if ((buttons & GamepadButtons.A) != 0) mask |= 16;
            if ((buttons & GamepadButtons.B) != 0) mask |= 32;
            if ((buttons & GamepadButtons.X) != 0) mask |= 64;
            if ((buttons & GamepadButtons.Y) != 0) mask |= 128;
            if ((buttons & GamepadButtons.DPadUp) != 0) mask |= 256;
            if ((buttons & GamepadButtons.DPadDown) != 0) mask |= 512;
            if ((buttons & GamepadButtons.DPadLeft) != 0) mask |= 1024;
            if ((buttons & GamepadButtons.DPadRight) != 0) mask |= 2048;
            if ((buttons & GamepadButtons.LeftShoulder) != 0) mask |= 4096;
            if ((buttons & GamepadButtons.RightShoulder) != 0) mask |= 8192;
            if ((buttons & GamepadButtons.LeftThumbstick) != 0) mask |= 16384;
            if ((buttons & GamepadButtons.RightThumbstick) != 0) mask |= 32768;
            WriteUInt16(packet, 16, mask);
            WriteInt16(packet, 18, NormalizeAxis(leftX));
            // Windows.Gaming.Input already reports positive Y when the stick points up.
            WriteInt16(packet, 20, NormalizeAxis(leftY));
            WriteInt16(packet, 22, NormalizeAxis(rightX));
            WriteInt16(packet, 24, NormalizeAxis(rightY));
            WriteUInt16(packet, 26, NormalizeTrigger(leftTrigger));
            WriteUInt16(packet, 28, NormalizeTrigger(rightTrigger));
            WriteUInt32(packet, 30, 1);
            packet[34] = 0; packet[35] = 0; packet[36] = 0; packet[37] = 1;
            input.Send(packet);
        }

        private static short NormalizeAxis(double value)
        {
            return (short)(Math.Max(-1.0, Math.Min(1.0, value)) * 32767.0);
        }
        private static ushort NormalizeTrigger(double value)
        {
            return (ushort)(Math.Max(0.0, Math.Min(1.0, value)) * 65535.0);
        }

        private uint NextInputSequence()
        {
            lock (inputSequenceLock) return ++inputSequence;
        }

        private void Message_OnOpen()
        {
            message.Send("{\"type\":\"Handshake\",\"version\":\"messageV1\",\"id\":\"be0bfc6d-1e83-4c8a-90ed-fa8601c5a179\",\"cv\":\"0\"}");
        }

        private async void Message_OnMessage(IMessageEvent evt)
        {
            try
            {
                if (evt == null || stopToken.IsCancellationRequested) return;
                var text = evt.Text;
                if (string.IsNullOrEmpty(text) || !JsonObject.TryParse(text, out var payload) ||
                    !payload.ContainsKey("type") || payload["type"].ValueType != JsonValueType.String ||
                    payload.GetNamedString("type") != "HandshakeAck") return;
                await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (stopToken.IsCancellationRequested || receivedHandshakeAck) return;
                    receivedHandshakeAck = true;
                    Log("channels: received HandshakeAck");
                });
            }
            catch (Exception ex) { Log("channels: message callback failed " + ex); }
        }

        private void CompleteHandshake()
        {
            control.Send("{\"message\":\"authorizationRequest\",\"accessKey\":\"" + AccessKey + "\"}");
            var gamepads = Gamepad.Gamepads;
            controllerAnnounced = (gamepads != null && gamepads.Count > 0) || virtualPadEnabled;
            SendGamepadPresence(true);
            if (!controllerAnnounced) SendGamepadPresence(false);
            inputClock.Start();
            Log("channels: sending input metadata");
            SendInputMetadata();
            SendStartupMessage("/streaming/systemUi/configuration", "{\"version\":[0,2,0],\"systemUis\":[]}");
            SendStartupMessage("/streaming/properties/clientappinstallidchanged", "{\"clientAppInstallId\":\"c97d7ee0-73b2-4239-bf1d-9d805a338429\"}");
            SendStartupMessage("/streaming/characteristics/orientationchanged", "{\"orientation\":0}");
            SendStartupMessage("/streaming/characteristics/touchinputenabledchanged", "{\"touchInputEnabled\":false}");
            SendVideoPreferences();
        }

        private void SendVideoPreferences()
        {
            var video = session.Video;
            var width = JsonValue.CreateNumberValue(video.Width);
            var height = JsonValue.CreateNumberValue(video.Height);
            var limits = new JsonObject
            {
                { "width", width }, { "height", height }, { "maxWidth", width }, { "maxHeight", height }
            };
            var capabilities = new JsonObject
            {
                { "supportsCustomResolution", JsonValue.CreateBooleanValue(true) },
                { "supportsHevc", JsonValue.CreateBooleanValue(false) },
                { "supportsHdr", JsonValue.CreateBooleanValue(false) },
                { "supportsFps", JsonValue.CreateNumberValue(video.Fps) },
                { "maxWidth", width }, { "maxHeight", height }, { "video", limits }
            };
            if (video.IsCompact)
            {
                var bitrate = JsonValue.CreateNumberValue(2000);
                capabilities.Add("maxBitrateKbps", bitrate);
                limits.Add("maxBitrateKbps", bitrate);
            }
            var dimensions = new JsonObject
            {
                { "horizontal", width }, { "vertical", height },
                { "preferredWidth", width }, { "preferredHeight", height },
                { "safeAreaLeft", JsonValue.CreateNumberValue(0) },
                { "safeAreaTop", JsonValue.CreateNumberValue(0) },
                { "safeAreaRight", width }, { "safeAreaBottom", height },
                { "supportsCustomResolution", JsonValue.CreateBooleanValue(true) }
            };
            Log(FormattableString.Invariant($"media: requested {video.Width}x{video.Height} at {video.Fps} fps"));
            SendStartupMessage("/streaming/characteristics/clientdevicecapabilities", capabilities.Stringify());
            SendStartupMessage("/streaming/characteristics/dimensionschanged", dimensions.Stringify());
        }

        private void SendGamepadPresence(bool added)
        {
            control.Send("{\"message\":\"gamepadChanged\",\"gamepadIndex\":0,\"wasAdded\":" +
                (added ? "true" : "false") + "}");
        }

        private void SendStartupMessage(string target, string content)
        {
            var envelope = "{\"type\":\"Message\",\"content\":" + QuoteJson(content) + ",\"id\":\"" + Guid.NewGuid().ToString() + "\",\"target\":" + QuoteJson(target) + ",\"cv\":\"\"}";
            message.Send(envelope);
        }

        private static string QuoteJson(string value)
        {
            var builder = new StringBuilder("\"");
            foreach (var ch in value)
            {
                if (ch == '\\' || ch == '"') builder.Append('\\').Append(ch);
                else if (ch == '\n') builder.Append("\\n");
                else if (ch == '\r') builder.Append("\\r");
                else if (ch < 32) builder.Append("\\u").Append(((int)ch).ToString("x4"));
                else builder.Append(ch);
            }
            return builder.Append('"').ToString();
        }

        private static void WriteUInt16(byte[] b, int offset, ushort value)
        {
            b[offset] = (byte)value; b[offset + 1] = (byte)(value >> 8);
        }
        private static void WriteUInt32(byte[] b, int offset, uint value)
        {
            for (var i = 0; i < 4; i++) b[offset + i] = (byte)(value >> (8 * i));
        }
        private static void WriteInt16(byte[] b, int offset, short value)
        {
            WriteUInt16(b, offset, unchecked((ushort)value));
        }
        private static void WriteDouble(byte[] b, int offset, double value)
        {
            var bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(value));
            WriteUInt32(b, offset, (uint)bits);
            WriteUInt32(b, offset + 4, (uint)(bits >> 32));
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            stop.Cancel();
            gamepadTimer?.Cancel();
            // Drain the one possible send before tearing down the native peer.
            lock (gamepadPumpLock) { gamepadTimer = null; }
            try { if (messageEvents != null) messageEvents.OnMessage -= messageHandler; }
            catch (Exception ex) { Log("dispose: message callback " + ex.Message); }
            try { peer.OnTrack -= trackHandler; }
            catch (Exception ex) { Log("dispose: track callback " + ex.Message); }
            try { peer.OnIceCandidate -= iceHandler; }
            catch (Exception ex) { Log("dispose: ICE callback " + ex.Message); }
            try { ((IDisposable)peer).Dispose(); }
            catch (Exception ex) { Log("dispose: peer " + ex.Message); }
            Interlocked.Exchange(ref videoTrack, null);
            stop.Dispose();
        }
    }
}
