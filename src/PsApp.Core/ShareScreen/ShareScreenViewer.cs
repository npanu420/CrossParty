using System.Net;
using System.Text.Json.Nodes;
using PsApp.Core.Signaling;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace PsApp.Core.ShareScreen;

/// <summary>Everything needed to watch a share.</summary>
public sealed record ViewerParameters(
    string SignalingHost,        // broadcastInfo.signalingServerAddress
    int SignalingPort,           // broadcastInfo.signalingServerPort
    string SessionData,          // "sessionData" from authorize/view (the ?data= of the WS URL)
    string SfuId,                // broadcastInfo.sfuID
    string BroadcasterSessionId, // broadcastInfo.sessionID  (broadcastId = "nativeStreamer-" + this)
    string ViewerSessionId,      // GET /v1/broadcast/sessionId  (peerId)
    string? PreferredLayer = null); // simulcast layer (s0..s3); null = highest available

/// <summary>
/// Receiver for a PSN screen share: protoo/mediasoup signaling plus recvonly WebRTC (H.264 + Opus).
/// Emits H.264 frames in Annex B format and raw Opus packets.
/// </summary>
public sealed class ShareScreenViewer : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly ViewerParameters _p;
    private readonly ProtooClient _signaling = new();
    private RTCPeerConnection? _pc;
    private readonly HashSet<uint> _videoSsrcs = [];
    private Timer? _rembTimer;

    /// <summary>Bandwidth announced to the SFU via REMB. Kept high to push it to the best layer (1080p is about 7.5 Mbps).</summary>
    public long AnnouncedBitrateBps { get; set; } = 20_000_000;

    /// <summary>Complete H.264 frame (Annex B) and its RTP timestamp.</summary>
    public event Action<byte[], uint>? VideoFrame;

    /// <summary>Opus payload of an audio RTP packet and its RTP timestamp.</summary>
    public event Action<byte[], uint>? AudioPacket;

    public event Action<string>? Log;

    /// <summary>Simulcast profiles offered by the streamer (getProfileInfo), lowest to highest.</summary>
    public IReadOnlyList<LayerProfile> Profiles { get; private set; } = [];

    /// <summary>Layer requested when connecting (s0..s3).</summary>
    public string? RequestedLayer { get; private set; }

    /// <summary>Layer the SFU is actually sending (consumerEffectiveProfileChanged notification).</summary>
    public string? EffectiveLayer { get; private set; }

    public event Action<string>? EffectiveLayerChanged;

    public ShareScreenViewer(ViewerParameters p) => _p = p;

    /// <summary>Raw signaling messages, for debugging.</summary>
    public event Action<string>? SignalingTrace
    {
        add => _signaling.Trace += value;
        remove => _signaling.Trace -= value;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        var broadcastId = "nativeStreamer-" + _p.BroadcasterSessionId;

        // Local peer connection: recvonly offer with H.264 + Opus
        _pc = CreatePeerConnection();
        var offer = _pc.createOffer(null);
        await _pc.setLocalDescription(offer);
        var localSdp = offer.sdp;

        var url = new Uri($"wss://{_p.SignalingHost}:{_p.SignalingPort}/?data={_p.SessionData}");
        Log?.Invoke($"WS connect -> {url.Host}:{url.Port}");
        _signaling.Notification += n =>
        {
            Log?.Invoke("server notification: " + n["data"]?["method"]);
            if (n["data"]?["method"]?.ToString() == "consumerEffectiveProfileChanged" && n["data"]?["profile"]?.ToString() is { } prof)
            {
                EffectiveLayer = prof;
                EffectiveLayerChanged?.Invoke(prof);
            }
        };
        await _signaling.ConnectAsync(url, ct);

        JsonObject Base(string method) => new()
        {
            ["broadcastId"] = broadcastId,
            ["method"] = method,
            ["peerId"] = _p.ViewerSessionId,
        };

        var profile = await _signaling.RequestAsync(_p.SfuId,
            new JsonObject { ["broadcastId"] = broadcastId, ["method"] = "getProfileInfo" }, RequestTimeout, ct);
        Log?.Invoke("profiles: " + profile["data"]?["profiles"]?.ToJsonString());
        Profiles = ParseProfiles(profile["data"]?["profiles"] as JsonArray);
        var layer = PickLayer(profile["data"]?["profiles"] as JsonArray, _p.PreferredLayer);
        RequestedLayer = layer;
        Log?.Invoke("requested profile: " + layer);

        var create = Base("createTransport");
        create["initProfile"] = layer;
        create["kind"] = "audio_video";
        create["localSDP"] = localSdp;
        create["preferredProfile"] = layer;
        var created = await _signaling.RequestAsync(_p.SfuId, create, RequestTimeout, ct);
        var transport = created["data"]?.DeepClone() ?? throw new InvalidOperationException("createTransport without data");

        var remote = Base("createRemoteSDPChrome");
        remote["kinds"] = new JsonArray("video", "audio");
        remote["localSDP"] = localSdp;
        remote["transportRemoteParameters"] = transport;
        var remoteResp = await _signaling.RequestAsync(_p.SfuId, remote, RequestTimeout, ct);
        var remoteSdp = remoteResp["data"]?["remoteSDP"]?.GetValue<string>()
                        ?? throw new InvalidOperationException("remoteSDP missing");

        // The server SDP needs a few tweaks before SIPSorcery accepts it.
        var answer = new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = SdpAdapter.ForSipSorcery(remoteSdp) };
        var rc = _pc.setRemoteDescription(answer);
        Log?.Invoke("setRemoteDescription: " + rc);
        if (rc != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException("setRemoteDescription failed: " + rc);

        // updateTransport is sent as a *notification*, but the server still replies.
        var update = Base("updateTransport");
        update["localSDP"] = _pc.localDescription?.sdp.ToString() ?? localSdp;
        await _signaling.RequestAsync(_p.SfuId, update, RequestTimeout, ct, outerMethod: "mediasoup-notification");

        // enableConsumer makes the server start sending RTP.
        var enable = Base("enableConsumer");
        enable["kind"] = "audio_video";
        await _signaling.RequestAsync(_p.SfuId, enable, RequestTimeout, ct);
        Log?.Invoke("consumer active, waiting for RTP");

        // The SFU picks the simulcast layer from the receiver's estimated bandwidth, so announce a high one.
        _rembTimer = new Timer(_ => SendRemb(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
    }

    private static List<LayerProfile> ParseProfiles(JsonArray? profiles) =>
        profiles?.Where(p => p?["layerId"] is not null)
            .Select(p => new LayerProfile(
                p!["layerId"]!.ToString(),
                p["widthPx"]?.GetValue<int>() ?? 0,
                p["heightPx"]?.GetValue<int>() ?? 0,
                p["fps"]?.GetValue<int>() ?? 0,
                p["bitrateKbps"]?.GetValue<int>() ?? 0))
            .OrderBy(l => l.Width * l.Height)
            .ToList() ?? [];

    /// <summary>Picks the simulcast layer: the requested one if available, otherwise the one with the most pixels.</summary>
    private static string PickLayer(JsonArray? profiles, string? preferred)
    {
        var layers = profiles?.Where(p => p?["layerId"] is not null)
            .Select(p => (Id: p!["layerId"]!.ToString(),
                          Pixels: (p["widthPx"]?.GetValue<int>() ?? 0) * (p["heightPx"]?.GetValue<int>() ?? 0)))
            .ToList() ?? [];
        if (preferred is not null && layers.Any(l => l.Id == preferred)) return preferred;
        return layers.Count == 0 ? "s0" : layers.MaxBy(l => l.Pixels).Id;
    }

    /// <summary>
    /// Offline test: creates our offer and tries to apply a recorded remote SDP.
    /// Returns the offer and the setRemoteDescription result.
    /// </summary>
    public static async Task<(string Offer, SetDescriptionResultEnum Result)> SelfTestSdpAsync(string remoteSdp)
    {
        var viewer = new ShareScreenViewer(new ViewerParameters("", 0, "", "", "", ""));
        var pc = viewer.CreatePeerConnection();
        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);
        var rc = pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = SdpAdapter.ForSipSorcery(remoteSdp),
        });
        var sdp = offer.sdp;
        pc.Close("selftest");
        return (sdp, rc);
    }

    private RTCPeerConnection CreatePeerConnection()
    {
        // Sony's mediasoup server rejects an ECDSA DTLS certificate with handshake_failure(40), so use RSA.
        var config = new RTCConfiguration { X_UseRsaForDtlsCertificate = true };
        var pc = new RTCPeerConnection(config);

        var video = new MediaStreamTrack(
            new List<VideoFormat>
            {
                new(VideoCodecsEnum.H264, 101, 90000,
                    "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"),
            },
            MediaStreamStatusEnum.RecvOnly);
        var audio = new MediaStreamTrack(
            new List<AudioFormat>
            {
                new(AudioCodecsEnum.OPUS, 100, 48000, 2, "minptime=10;useinbandfec=1"),
            },
            MediaStreamStatusEnum.RecvOnly);
        pc.addTrack(video);
        pc.addTrack(audio);

        pc.OnVideoFrameReceived += (ep, ts, frame, fmt) => VideoFrame?.Invoke(frame, ts);
        pc.OnRtpPacketReceived += (ep, media, pkt) =>
        {
            if (media == SDPMediaTypesEnum.audio)
                AudioPacket?.Invoke(pkt.Payload, pkt.Header.Timestamp);
            else if (media == SDPMediaTypesEnum.video)
                lock (_videoSsrcs) _videoSsrcs.Add(pkt.Header.SyncSource);
        };
        pc.onconnectionstatechange += s => Log?.Invoke("connection: " + s);
        pc.oniceconnectionstatechange += s => Log?.Invoke("ICE: " + s);
        return pc;
    }

    /// <summary>RTCP PSFB REMB (draft-alvestrand-rmcat-remb): FMT 15, PT 206, "REMB", exp/mantissa, SSRC list.</summary>
    private void SendRemb()
    {
        var pc = _pc;
        if (pc is null || pc.connectionState != RTCPeerConnectionState.connected) return;
        uint[] ssrcs;
        lock (_videoSsrcs) ssrcs = _videoSsrcs.ToArray();
        if (ssrcs.Length == 0) return;

        ulong bitrate = (ulong)AnnouncedBitrateBps;
        int exp = 0;
        while (bitrate > 0x3FFFF) { bitrate >>= 1; exp++; }

        var buf = new byte[20 + 4 * ssrcs.Length];
        buf[0] = 0x8F;                                   // V=2, P=0, FMT=15
        buf[1] = 206;                                    // PSFB
        var words = (ushort)(buf.Length / 4 - 1);
        buf[2] = (byte)(words >> 8); buf[3] = (byte)words;
        WriteU32(buf, 4, 1);                             // sender SSRC (receive only, so a fixed value)
        WriteU32(buf, 8, 0);                             // media source: always 0 for REMB
        buf[12] = (byte)'R'; buf[13] = (byte)'E'; buf[14] = (byte)'M'; buf[15] = (byte)'B';
        buf[16] = (byte)ssrcs.Length;
        buf[17] = (byte)((exp << 2) | (int)(bitrate >> 16));
        buf[18] = (byte)(bitrate >> 8);
        buf[19] = (byte)bitrate;
        for (int i = 0; i < ssrcs.Length; i++) WriteU32(buf, 20 + 4 * i, ssrcs[i]);
        try { pc.SendRtcpRaw(SDPMediaTypesEnum.video, buf); }
        catch (Exception ex) { Log?.Invoke("REMB not sent: " + ex.Message); }
    }

    private static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    public async ValueTask DisposeAsync()
    {
        _rembTimer?.Dispose();
        _pc?.Close("bye");
        await _signaling.DisposeAsync();
    }
}

/// <summary>A simulcast quality layer of the share, e.g. s3 = 1920x1080 at 30 fps, about 7.5 Mbps.</summary>
public sealed record LayerProfile(string LayerId, int Width, int Height, int Fps, int BitrateKbps)
{
    public string Label => $"{Height}p";
}

/// <summary>
/// Adapts the server's mediasoup SDP to what SIPSorcery expects: mids that match our offer
/// and a passive DTLS role on the server side.
/// </summary>
public static class SdpAdapter
{
    public static string ForSipSorcery(string remoteSdp)
    {
        var lines = remoteSdp.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var result = new List<string>();
        foreach (var l in lines)
        {
            var line = l;
            // mid "audio-0"/"video-1" -> "0"/"1" to match our offer
            if (line.StartsWith("a=mid:audio-0")) line = "a=mid:0";
            else if (line.StartsWith("a=mid:video-1")) line = "a=mid:1";
            else if (line.StartsWith("a=group:BUNDLE")) line = "a=group:BUNDLE 0 1";
            // The server acts as DTLS server (with "active" it just waits), we are the client.
            else if (line.StartsWith("a=setup:actpass")) line = "a=setup:passive";
            result.Add(line);
        }
        return string.Join("\r\n", result) + "\r\n";
    }
}
