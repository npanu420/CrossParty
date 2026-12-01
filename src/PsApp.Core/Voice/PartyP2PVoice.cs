using System.Text;
using System.Text.Json.Nodes;
using PsApp.Core.Api;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace PsApp.Core.Voice;

/// <summary>
/// Party voice chat over a direct P2P connection with each member, as the PS App does.
/// The SDP offer/answer travels as a Miranda message (type 1, payload "1/1/1\n{json}")
/// sent via POST customMessage on the miranda:12 channel; the reply arrives as a "customMessage:noSeq:created" push.
/// Audio: Opus 16 kHz mono, 40 ms frames (PT 96, rtpmap opus/16000/2 like the PS App).
/// </summary>
public sealed class PartyP2PVoice : IAsyncDisposable
{
    private const int OpusPt = 96;
    private const string StunServer = "stun:stn.np.community.playstation.net:3478";
    private static readonly byte[] ControlHello = "hello"u8.ToArray();

    /// <summary>Platform numbers used by the Miranda protocol (PS3=1, PS4=3, PS5=5).</summary>
    public static int PlatformNumber(string platform) => platform.ToUpperInvariant() switch
    {
        "PS5" or "PROSPERO" => 5,
        "PS4" => 3,
        "PS3" => 1,
        _ => 100001, // MOBILE_APP
    };

    private readonly string _partyId;
    private readonly string _myAccountId;
    private readonly string _accessToken;
    private readonly PartySessionClient _party;
    private readonly int _micDevice, _speakerDevice;
    private readonly Dictionary<string, Peer> _peers = new();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _bridgeGate = new(1, 1);
    private VoiceAudio? _audio;
    private PartyVoice? _bridge;
    private int _globalSeq;
    private int _micFrames;
    private int _remoteSignalSeen;
    private bool _voiceStatePublished;

    public event Action<string>? Log;
    public event Action<float>? MicLevel;
    public event Action<string, string>? PeerStateChanged; // onlineId/accountId, state
    public event Action<string>? BridgeStateChanged;

    public bool Muted
    {
        get => _audio?.Muted ?? false;
        set { if (_audio is not null) _audio.Muted = value; }
    }

    public string PartyId => _partyId;

    public PartyP2PVoice(string partyId, string accessToken, string myAccountId, int micDevice = 0, int speakerDevice = -1)
    {
        _partyId = partyId;
        _myAccountId = myAccountId;
        _accessToken = accessToken;
        _party = new PartySessionClient(accessToken);
        _micDevice = micDevice;
        _speakerDevice = speakerDevice;
    }

    public async Task PublishVoiceStateAsync(CancellationToken ct = default)
    {
        // A Windows party starts with voiceChatActivated=false. Publishing the state before the offer
        // lets the other members know this device wants to join voice.
        try
        {
            await _party.PatchMeAsync(_partyId, new JsonObject { ["voiceChatActivated"] = true }, ct);
            _voiceStatePublished = true;
            Log?.Invoke("Server accepted voiceChatActivated=true");
        }
        catch (HttpRequestException ex)
        {
            Log?.Invoke("Could not publish voiceChatActivated=true: " + ex.Message);
            return;
        }

        try
        {
            var members = await _party.GetMembersWithCustomDataAsync(_partyId, ct);
            var me = members.FirstOrDefault(m => m["accountId"]?.ToString() == _myAccountId);
            Log?.Invoke($"PC state before offer: voiceChatActivated={me?["voiceChatActivated"]?.ToString() ?? "missing"}");
            foreach (var remote in members.Where(m => m != me))
                Log?.Invoke($"State of {remote["onlineId"] ?? remote["accountId"]} ({remote["platform"]}): "
                    + $"voiceChatActivated={remote["voiceChatActivated"]?.ToString() ?? "missing"}");
        }
        catch (HttpRequestException ex) { Log?.Invoke("Reading voice state failed: " + ex.Message); }
    }

    public void StartAudio()
    {
        _audio = new VoiceAudio(_micDevice, _speakerDevice);
        _audio.MicLevel += l => MicLevel?.Invoke(l);
        _audio.RemoteLevel += (ssrc, level) =>
        {
            if (level <= 0.08f || Interlocked.Exchange(ref _remoteSignalSeen, 1) != 0) return;
            Log?.Invoke($"First remote audio decoded, SSRC={ssrc}");
        };
        _audio.EncodedFrame += (opus, duration) =>
        {
            if (Interlocked.Increment(ref _micFrames) == 1)
                Log?.Invoke($"First Opus frame from mic ({opus.Length} bytes)");
            List<Peer> peers;
            lock (_lock)
            {
                if (_bridge is not null) return;
                peers = _peers.Values.ToList();
            }
            foreach (var p in peers)
            {
                if (p.Pc.connectionState != RTCPeerConnectionState.connected) continue;
                p.Pc.SendAudio(duration, opus);
                var sent = Interlocked.Increment(ref p.AudioSent);
                if (sent == 1 || sent % 250 == 0)
                    Log?.Invoke($"Audio frames sent to WebRTC for {p.AccountId}: {sent}");
            }
        };
        _audio.Start();
    }

    /// <summary>Opens the connection to a member (unless one already exists) by sending them an offer.</summary>
    public async Task ConnectToAsync(string accountId, string platform, CancellationToken ct = default)
    {
        Peer peer;
        lock (_lock)
        {
            if (_bridge is not null || _lifetime.IsCancellationRequested) return;
            if (_peers.TryGetValue(accountId, out var existing) && !existing.Pc.IsClosed) return;
            peer = CreatePeer(accountId, platform, offerer: true);
            _peers[accountId] = peer;
        }
        await WaitGatheringAsync(peer.Pc, ct);
        if (peer.Pc.IsClosed) return;
        var offer = peer.Pc.createOffer(null);
        await peer.Pc.setLocalDescription(offer);
        await SendSdpAsync(peer, "offer", peer.Pc.localDescription?.sdp.ToString() ?? offer.sdp, ct);
        Log?.Invoke($"SDP offer sent to {accountId} ({platform})");
    }

    /// <summary>Handles "customMessage" pushes: SDP answers (and offers) from other members.</summary>
    public async Task HandlePushAsync(JsonNode push)
    {
        var dataType = push["dataType"]?.ToString() ?? "";
        if (!dataType.Contains("customMessage", StringComparison.Ordinal)) return;
        var data = (push["body"] as JsonObject)?["data"] as JsonObject;
        if (data?["sessionId"]?.ToString() is { } partyId && partyId != _partyId) return;

        var packet = ExtractPacket(push);
        if (packet is null || packet.Length < 44) { Log?.Invoke("customMessage without a readable packet"); return; }

        var sequence = BitConverter.ToUInt32(packet, 4);
        var type = BitConverter.ToUInt32(packet, 8);
        var fromAccount = BitConverter.ToUInt64(packet, 16).ToString();
        var fromPlatform = BitConverter.ToUInt64(packet, 24);
        var length = BitConverter.ToUInt32(packet, 40);
        Log?.Invoke($"customMessage from {fromAccount}/{fromPlatform}: sequence {sequence}, type {type}, {length} bytes");
        if (type != 1 || length > (uint)(packet.Length - 44)) return;

        var text = Encoding.UTF8.GetString(packet, 44, (int)length);
        var separator = text.IndexOf('\n');
        if (separator < 0) { Log?.Invoke("Signaling message without prefix"); return; }
        var prefix = text[..separator];
        JsonObject? msg;
        try { msg = JsonNode.Parse(text[(separator + 1)..]) as JsonObject; }
        catch (System.Text.Json.JsonException) { Log?.Invoke("Invalid signaling JSON"); return; }
        var sdpType = msg?["type"]?.ToString();
        var sdp = msg?["sdp"]?.ToString();
        Log?.Invoke($"Signaling from {fromAccount}: prefix={prefix}; type={sdpType ?? "-"}; {DescribeSdp(sdp)}");
        if (prefix == "3/1/1" && sdpType == "bridge_fallback")
        {
            Log?.Invoke($"Fallback from {fromAccount}: retry={msg?["retry_count"]}; P2P error={msg?["p2p_error_code"]}");
            await StartBridgeFallbackAsync(fromAccount);
            return;
        }
        if (sdp is null) return;

        Peer? peer;
        lock (_lock)
        {
            if (_bridge is not null || _lifetime.IsCancellationRequested) return;
            _peers.TryGetValue(fromAccount, out peer);
        }

        if (sdpType == "answer" && peer is not null && !peer.Pc.IsClosed)
        {
            var rc = peer.Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = sdp });
            Log?.Invoke($"SDP answer from {fromAccount}: {rc}");
        }
        else if (sdpType == "offer")
        {
            var platform = fromPlatform switch { 5 => "PS5", 3 => "PS4", 1 => "PS3", _ => "MOBILE_APP" };
            lock (_lock)
            {
                if (peer is null || peer.Pc.IsClosed)
                {
                    peer = CreatePeer(fromAccount, platform, offerer: false);
                    _peers[fromAccount] = peer;
                }
            }
            var rc = peer.Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp });
            Log?.Invoke($"SDP offer from {fromAccount}: {rc}");
            if (rc != SetDescriptionResultEnum.OK) return;
            await WaitGatheringAsync(peer.Pc, default);
            var answer = peer.Pc.createAnswer(null);
            await peer.Pc.setLocalDescription(answer);
            await SendSdpAsync(peer, "answer", answer.sdp, default);
            Log?.Invoke($"SDP answer sent to {fromAccount}");
        }
        else Log?.Invoke($"Signaling not applied: type={sdpType ?? "-"}; known peer={peer is not null}");
    }

    private async Task StartBridgeFallbackAsync(string fromAccount)
    {
        await _bridgeGate.WaitAsync();
        try
        {
            if (_lifetime.IsCancellationRequested || _audio is not { } audio) return;

            PartyVoice bridge;
            List<Peer> peers;
            lock (_lock)
            {
                if (_bridge is not null || !_peers.ContainsKey(fromAccount)) return;
                bridge = new PartyVoice(_partyId, _accessToken);
                _bridge = bridge;
                peers = _peers.Values.ToList();
            }
            bridge.Log += message => Log?.Invoke("[bridge] " + message);
            bridge.StateChanged += state => BridgeStateChanged?.Invoke(state);
            Log?.Invoke($"Fallback requested by {fromAccount}: joining the party bridge");
            BridgeStateChanged?.Invoke("connecting");
            foreach (var peer in peers) peer.Pc.Close("switching to voice bridge");

            try { await bridge.StartAsync(audio, _lifetime.Token); }
            catch (Exception ex)
            {
                await bridge.DisposeAsync();
                lock (_lock) _bridge = null;
                if (!_lifetime.IsCancellationRequested)
                {
                    Log?.Invoke("[bridge] Fallback failed: " + ex.Message);
                    BridgeStateChanged?.Invoke("failed");
                }
            }
        }
        finally { _bridgeGate.Release(); }
    }

    private Peer CreatePeer(string accountId, string platform, bool offerer)
    {
        // UDP/TLS/RTP/SAVPF like the PS App (with SAVP the libwebrtc on the other side may reject the m-line)
        // Without a STUN server only LAN addresses end up in the SDP, so voice works only when the console
        // is on the same network. This is the STUN server the PS App uses (libMirandaParty: stun:stn.%s.community.playstation.net).
        var pc = new RTCPeerConnection(new RTCConfiguration
        {
            X_UseRtpFeedbackProfile = true,
            iceServers = [new RTCIceServer { urls = StunServer }],
        });
        pc.addTrack(new MediaStreamTrack(
            new List<AudioFormat> { new(AudioCodecsEnum.OPUS, OpusPt, 16000, 2, "minptime=10;stereo=0;useinbandfec=1") },
            MediaStreamStatusEnum.SendRecv));
        // The offerer opens "control"; the answerer starts the binary "hello" exchange on the same channel.
        if (offerer) _ = CreateControlChannelAsync(pc, accountId);
        pc.ondatachannel += channel => WatchDataChannel(channel, accountId, "remote", offerer);
        var peer = new Peer(accountId, platform, pc);
        pc.onconnectionstatechange += s =>
        {
            Log?.Invoke($"voice with {accountId}: {s}");
            PeerStateChanged?.Invoke(accountId, s.ToString());
        };
        pc.oniceconnectionstatechange += s => Log?.Invoke($"ICE with {accountId}: {s}");
        pc.onicegatheringstatechange += s => Log?.Invoke($"Candidate gathering for {accountId}: {s}");
        pc.OnRtpClosed += reason => Log?.Invoke($"WebRTC closed with {accountId}: {reason ?? "no reason"}");
        pc.OnRtcpBye += reason => Log?.Invoke($"RTCP BYE from {accountId}: {reason ?? "no reason"}");
        pc.sctp.OnStateChanged += state => Log?.Invoke($"SCTP with {accountId}: {state}");
        pc.OnRtpPacketReceived += (_, media, pkt) =>
        {
            if (media != SDPMediaTypesEnum.audio) return;
            var received = Interlocked.Increment(ref peer.AudioReceived);
            var pt = pkt.Header.PayloadType;
            if (received == 1 || received % 250 == 0)
                Log?.Invoke($"RTP audio from {accountId}: {received} packets, PT={pt}, SSRC={pkt.Header.SyncSource}");
            if (pt == OpusPt) _audio?.OnRemotePacket(pkt.Header.SyncSource, pkt.Payload);
        };
        return peer;
    }

    private async Task CreateControlChannelAsync(RTCPeerConnection pc, string accountId)
    {
        try { WatchDataChannel(await pc.createDataChannel("control"), accountId, "local", offerer: true); }
        catch (Exception ex) { Log?.Invoke($"Local data channel with {accountId}: {ex.Message}"); }
    }

    private void WatchDataChannel(RTCDataChannel channel, string accountId, string direction, bool offerer)
    {
        var description = $"{direction} data channel '{channel.label}' with {accountId}";
        Log?.Invoke($"{description}: {channel.readyState}");
        channel.onclose += () => Log?.Invoke($"{description}: closed");
        channel.onerror += error => Log?.Invoke($"{description}: {error}");
        var opened = 0;
        var receivedHello = 0;
        channel.onopen += OnOpen;
        if (channel.label == "control")
        {
            channel.onmessage += (_, _, data) =>
            {
                if (!data.AsSpan().SequenceEqual(ControlHello)) return;
                if (Interlocked.Exchange(ref receivedHello, 1) == 0) Log?.Invoke($"{description}: hello received");
                if (offerer) SendControlHello(channel, description);
            };
        }
        if (channel.readyState == RTCDataChannelState.open) OnOpen();

        void OnOpen()
        {
            if (Interlocked.Exchange(ref opened, 1) != 0) return;
            Log?.Invoke($"{description}: open");
            if (channel.label == "control" && !offerer) _ = SendControlHeartbeatAsync(channel, description);
        }
    }

    private async Task SendControlHeartbeatAsync(RTCDataChannel channel, string description)
    {
        while (channel.readyState == RTCDataChannelState.open && !_lifetime.IsCancellationRequested)
        {
            if (!SendControlHello(channel, description)) return;
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
    }

    private bool SendControlHello(RTCDataChannel channel, string description)
    {
        if (channel.readyState != RTCDataChannelState.open) return false;
        try
        {
            channel.send(ControlHello);
            Log?.Invoke($"{description}: hello sent");
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"{description}: sending hello failed ({ex.Message})");
            return false;
        }
    }

    private static async Task WaitGatheringAsync(RTCPeerConnection pc, CancellationToken ct)
    {
        if (pc.iceGatheringState == RTCIceGatheringState.complete) return;
        var tcs = new TaskCompletionSource();
        pc.onicegatheringstatechange += s => { if (s == RTCIceGatheringState.complete) tcs.TrySetResult(); };
        await Task.WhenAny(tcs.Task, Task.Delay(3000, ct));
    }

    private async Task SendSdpAsync(Peer peer, string type, string sdp, CancellationToken ct)
    {
        Log?.Invoke($"Preparing SDP {type} for {peer.AccountId} ({peer.Platform}): {DescribeSdp(sdp)}");
        var me = new JsonObject { ["account_id"] = _myAccountId, ["platform"] = (int)PartySessionClient.MirandaPlatformMobile };
        var msg = new JsonObject
        {
            ["from"] = me.DeepClone(),
            ["global_seq_num"] = Interlocked.Increment(ref _globalSeq),
            ["medias"] = new JsonArray(new JsonObject
            {
                ["media_records"] = new JsonArray(new JsonObject { ["media_identifier"] = "voice_chat", ["mid"] = "0" }),
                ["msids"] = new JsonArray("0"),
                ["user"] = me.DeepClone(),
            }),
            ["sdp"] = sdp,
            ["sdp_sequence_number"] = "1",
            ["to"] = new JsonObject { ["account_id"] = peer.AccountId, ["platform"] = PlatformNumber(peer.Platform) },
            ["type"] = type,
            ["users"] = new JsonArray(me.DeepClone()),
        };
        var payload = Encoding.UTF8.GetBytes("1/1/1\n" + msg.ToJsonString());
        var packet = PartySessionClient.BuildMirandaPacket(0, 1, ulong.Parse(_myAccountId), PartySessionClient.MirandaPlatformMobile, payload);
        await _party.SendCustomMessageAsync(_partyId, "miranda:12", packet, [(peer.AccountId, peer.Platform)], true, ct);
    }

    private static string DescribeSdp(string? sdp)
    {
        if (sdp is null) return "no SDP";
        var lines = sdp.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var candidates = lines.Count(line => line.StartsWith("a=candidate:", StringComparison.Ordinal));
        var media = lines.Where(line => line.StartsWith("m=", StringComparison.Ordinal)
            || line.StartsWith("a=rtpmap:", StringComparison.Ordinal)
            || line.StartsWith("a=setup:", StringComparison.Ordinal));
        return $"SDP {sdp.Length} chars, candidates={candidates}; {string.Join("; ", media)}";
    }

    /// <summary>The binary packet inside a customMessage push ("payload" field: "ver=1.0, type=binary, body=...").</summary>
    private static byte[]? ExtractPacket(JsonNode push)
    {
        string? payload = null;
        void Walk(JsonNode? n, int depth)
        {
            if (n is null || depth > 8 || payload is not null) return;
            if (n is JsonObject o) { foreach (var kv in o) { if (kv.Key == "payload" && kv.Value is JsonValue) payload = kv.Value.ToString(); else Walk(kv.Value, depth + 1); } }
            else if (n is JsonArray a) foreach (var x in a) Walk(x, depth + 1);
        }
        Walk(push, 0);
        if (payload is null) return null;
        var i = payload.IndexOf("body=", StringComparison.Ordinal);
        var b64 = i >= 0 ? payload[(i + 5)..].Trim() : payload.Trim();
        try { return Convert.FromBase64String(b64); } catch (FormatException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _bridgeGate.WaitAsync();
        try
        {
            if (_bridge is { } bridge) await bridge.DisposeAsync();
        }
        finally { _bridgeGate.Release(); }

        List<Peer> peers;
        lock (_lock) { peers = _peers.Values.ToList(); _peers.Clear(); }
        foreach (var p in peers)
        {
            Log?.Invoke($"Audio totals with {p.AccountId}: tx={Volatile.Read(ref p.AudioSent)}, rx={Volatile.Read(ref p.AudioReceived)}");
            try { p.Pc.Close("leaving voice"); } catch { }
        }
        Log?.Invoke($"Voice ended: mic frames={Volatile.Read(ref _micFrames)}, peers={peers.Count}");
        _audio?.Dispose();
        if (!_voiceStatePublished) return;
        try
        {
            await _party.PatchMeAsync(_partyId, new JsonObject { ["voiceChatActivated"] = false });
            Log?.Invoke("Server accepted voiceChatActivated=false");
        }
        catch (HttpRequestException ex) { Log?.Invoke("Could not publish voiceChatActivated=false: " + ex.Message); }
    }

    private sealed record Peer(string AccountId, string Platform, RTCPeerConnection Pc)
    {
        public int AudioSent;
        public int AudioReceived;
    }
}
