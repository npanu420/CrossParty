using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PsApp.Core.Api;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace PsApp.Core.Voice;

/// <summary>
/// Party voice chat through Sony's bridge (Jitsi Videobridge), as the PS App does:
/// creates a bridge and registers it in the party (or reuses the one the party already has), joins as a peer,
/// answers the offer, publishes bridge/peer in customData4 and renegotiates when the peers change.
/// Audio is handled by <see cref="VoiceAudio"/>.
/// </summary>
public sealed class PartyVoice : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);

    private readonly string _partyId;
    private readonly RtcBridgeClient _bridgeApi;
    private readonly PartySessionClient _party;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _negotiation = new(1, 1);

    private RTCPeerConnection? _pc;
    private VoiceAudio? _audio;
    private bool _ownsAudio;
    private BridgeInfo? _bridge;
    private BridgePeer? _peer;
    private Task? _poll;
    private int _knownPeers;
    private bool _tweaksApplied;
    private bool _publishedBridge;
    private int _sentAudio;
    private int _receivedAudio;

    public event Action<string>? Log;
    public event Action<float>? MicLevel;
    public event Action<uint, float>? RemoteLevel;
    public event Action<string>? StateChanged;

    public bool Muted
    {
        get => _audio?.Muted ?? false;
        set { if (_audio is not null) _audio.Muted = value; }
    }

    public float OutputVolume
    {
        get => _audio?.OutputVolume ?? 1f;
        set { if (_audio is not null) _audio.OutputVolume = value; }
    }

    public string? BridgeId => _bridge?.BridgeId;
    public string? PeerId => _peer?.PeerId;

    private readonly int _micDevice;
    private readonly int _speakerDevice;

    /// <param name="micDevice">WinMM index of the microphone (see VoiceAudio.GetInputDevices).</param>
    /// <param name="speakerDevice">WinMM index of the output device; -1 means the Windows default.</param>
    public PartyVoice(string partyId, string accessToken, int micDevice = 0, int speakerDevice = -1)
    {
        _partyId = partyId;
        _bridgeApi = new RtcBridgeClient(accessToken);
        _party = new PartySessionClient(accessToken);
        _micDevice = micDevice;
        _speakerDevice = speakerDevice;
    }

    public Task StartAsync(CancellationToken ct = default) => StartAsync(null, ct);

    internal async Task StartAsync(VoiceAudio? sharedAudio, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var token = linked.Token;

        _bridge = await FindOrRegisterBridgeAsync(waitForExisting: sharedAudio is not null, token);

        try { _peer = await _bridgeApi.AddPeerAsync(_bridge, token); }
        catch (HttpRequestException ex) when (sharedAudio is not null && ex.StatusCode == HttpStatusCode.NotFound)
        {
            Log?.Invoke($"bridge {Short(_bridge.BridgeId)} sparito prima dell'ingresso, attendo il sostituto");
            var replacement = await WaitForRegisteredBridgeAsync(token, exceptId: _bridge.BridgeId);
            if (replacement is null) throw;
            _bridge = replacement;
            _peer = await _bridgeApi.AddPeerAsync(_bridge, token);
        }
        Log?.Invoke($"entrato nel bridge {Short(_bridge.BridgeId)} come peer {Short(_peer.PeerId)}");
        _ownsAudio = sharedAudio is null;
        _audio = sharedAudio ?? new VoiceAudio(_micDevice, _speakerDevice);
        _audio.MicLevel += OnMicLevel;
        _audio.RemoteLevel += OnRemoteLevel;
        _audio.EncodedFrame += SendAudio;
        _pc = CreatePeerConnection();
        WatchBridgeDataChannel(await _pc.createDataChannel("bridge"));
        await NegotiateAsync(_peer.OfferSdp, token);
        if (_ownsAudio) _audio.Start();

        // Announce bridge and peer to the members once the offer has been answered.
        try
        {
            await _party.PatchMeAsync(_partyId,
                new JsonObject { ["customData4"] = PartySessionClient.BuildCustomData4(_bridge.BridgeId, _peer.PeerId) }, token);
            _publishedBridge = true;
            Log?.Invoke("bridge e peer pubblicati nel party");
        }
        catch (HttpRequestException ex) { Log?.Invoke("customData4 non aggiornato: " + ex.Message); }

        _knownPeers = 1;
        _poll = Task.Run(() => PollAsync(_cts.Token));
    }

    private async Task<BridgeInfo> FindOrRegisterBridgeAsync(bool waitForExisting, CancellationToken ct)
    {
        // The member that requested the fallback may register the bridge after sending the push.
        if (waitForExisting)
        {
            var existing = await WaitForRegisteredBridgeAsync(ct);
            if (existing is not null) return existing;
        }

        var mine = await _bridgeApi.CreateBridgeAsync(ct);
        Log?.Invoke($"bridge creato {Short(mine.BridgeId)} ({mine.HostingType})");
        string response;
        try
        {
            response = await _party.RegisterBridgeAsync(_partyId, mine.BridgeId, mine.BridgeToken, ct);
        }
        catch (HttpRequestException)
        {
            await DeleteUnusedBridgeAsync(mine);
            throw;
        }
        var registered = SelectBridge(response, mine.BridgeId) ?? await ReadRegisteredBridgeAsync(ct, mine.BridgeId);
        if (registered is null) return mine;

        Log?.Invoke($"uso il bridge già registrato nel party ({Short(registered.BridgeId)})");
        await DeleteUnusedBridgeAsync(mine);
        return registered;
    }

    private async Task<BridgeInfo?> WaitForRegisteredBridgeAsync(CancellationToken ct, string? exceptId = null)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var bridge = await ReadRegisteredBridgeAsync(ct, exceptId);
            if (bridge is not null)
            {
                Log?.Invoke($"uso il bridge già registrato nel party ({Short(bridge.BridgeId)})");
                return bridge;
            }
            if (attempt < 5) await Task.Delay(500, ct);
        }
        return null;
    }

    private async Task<BridgeInfo?> ReadRegisteredBridgeAsync(CancellationToken ct, string? exceptId = null)
    {
        try { return SelectBridge(await _party.GetSessionDetailsRawAsync(_partyId, "v2", ct), exceptId); }
        catch (HttpRequestException ex) { Log?.Invoke("dettagli party non letti: " + ex.Message); return null; }
    }

    private static BridgeInfo? SelectBridge(string response, string? exceptId)
    {
        var bridge = PartySessionClient.FindBridges(response)
            .FirstOrDefault(b => b.BridgeId != exceptId && !string.IsNullOrEmpty(b.BridgeToken));
        return bridge.BridgeId is null ? null : new BridgeInfo(bridge.BridgeId, bridge.BridgeToken!, null);
    }

    private async Task DeleteUnusedBridgeAsync(BridgeInfo bridge)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _bridgeApi.DeleteBridgeAsync(bridge, timeout.Token); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        { Log?.Invoke("rimozione del bridge inutilizzato fallita: " + ex.Message); }
    }

    private void OnMicLevel(float level) => MicLevel?.Invoke(level);

    private void OnRemoteLevel(uint ssrc, float level) => RemoteLevel?.Invoke(ssrc, level);

    private void SendAudio(byte[] opus, uint duration)
    {
        if (_pc is not { connectionState: RTCPeerConnectionState.connected } pc) return;
        pc.SendAudio(duration, opus);
        var count = Interlocked.Increment(ref _sentAudio);
        if (count == 1 || count % 250 == 0) Log?.Invoke($"Frame audio passati a WebRTC: {count}");
    }

    private RTCPeerConnection CreatePeerConnection()
    {
        // ECDSA client certificate with RSA cipher suites: the only combination the bridge accepts (see DtlsTweaks)
        var pc = new RTCPeerConnection(new RTCConfiguration { X_UseRsaForDtlsCertificate = true, X_UseRtpFeedbackProfile = true });
        if (!DtlsTweaks.UseEcdsaClientCertificate(pc))
            Log?.Invoke("attenzione: certificato ECDSA non applicato (versione SIPSorcery diversa?)");
        pc.addTrack(new MediaStreamTrack(
            new List<AudioFormat> { new(AudioCodecsEnum.OPUS, 111, VoiceAudio.SampleRate, 2, "minptime=10;stereo=0;useinbandfec=1") },
            MediaStreamStatusEnum.SendOnly)); // the bridge receives on this track (offer: recvonly)
        pc.onconnectionstatechange += s =>
        {
            Log?.Invoke("voce: " + s);
            StateChanged?.Invoke(s.ToString());
        };
        pc.OnRtpClosed += reason => Log?.Invoke("Chiusura WebRTC: " + reason);
        pc.ondatachannel += WatchBridgeDataChannel;
        pc.OnRtpPacketReceived += (_, media, pkt) =>
        {
            if (media == SDPMediaTypesEnum.audio && pkt.Header.PayloadType == 111)
            {
                var count = Interlocked.Increment(ref _receivedAudio);
                if (count == 1 || count % 250 == 0) Log?.Invoke($"Pacchetti RTP audio ricevuti: {count}");
                _audio?.OnRemotePacket(pkt.Header.SyncSource, pkt.Payload);
            }
        };
        return pc;
    }

    private void WatchBridgeDataChannel(RTCDataChannel channel)
    {
        Log?.Invoke($"canale dati '{channel.label}': {channel.readyState}");
        channel.onopen += () => Log?.Invoke($"canale dati '{channel.label}': aperto");
        channel.onclose += () => Log?.Invoke($"canale dati '{channel.label}': chiuso");
        channel.onerror += error => Log?.Invoke($"canale dati '{channel.label}': {error}");
        channel.onmessage += (_, _, data) =>
        {
            try
            {
                var message = JsonNode.Parse(data.AsSpan()) as JsonObject;
                Log?.Invoke($"evento bridge: {message?["type"] ?? message?["eventType"] ?? message?["event"]} ({data.Length} byte)");
            }
            catch (JsonException) { Log?.Invoke($"messaggio bridge ({data.Length} byte)"); }
        };
    }

    /// <summary>Applies an offer from the bridge and answers it. Extra audio tracks (one per remote voice) are accepted as receive-only.</summary>
    private async Task NegotiateAsync(string offerSdp, CancellationToken ct)
    {
        await _negotiation.WaitAsync(ct);
        try
        {
            var pc = _pc ?? throw new InvalidOperationException("peer connection assente");
            var offer = RtcBridgeClient.FixSdp(offerSdp);
            EnsureReceiveTracks(pc, offer);

            var rc = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offer });
            if (rc != SetDescriptionResultEnum.OK) throw new InvalidOperationException("offer del bridge rifiutata: " + rc);
            if (!_tweaksApplied)
            {
                _tweaksApplied = DtlsTweaks.UseMixedClient(pc);
                if (!_tweaksApplied) Log?.Invoke("attenzione: client DTLS misto non applicato");
            }
            var answer = pc.createAnswer(null);
            await pc.setLocalDescription(answer);
            await _bridgeApi.SendAnswerAsync(_bridge!, _peer!.PeerId, answer.sdp, ct);
            Log?.Invoke($"negoziazione inviata ({CountAudioLines(offer)} tracce audio)");
        }
        finally { _negotiation.Release(); }
    }

    /// <summary>Adds receive-only audio tracks until the peer connection has as many as the offer.</summary>
    private static void EnsureReceiveTracks(RTCPeerConnection pc, string offer)
    {
        int wanted = CountAudioLines(offer);
        while (pc.AudioStreamList.Count < wanted)
        {
            pc.addTrack(new MediaStreamTrack(
                new List<AudioFormat> { new(AudioCodecsEnum.OPUS, 111, VoiceAudio.SampleRate, 2, "minptime=10;stereo=0;useinbandfec=1") },
                MediaStreamStatusEnum.RecvOnly));
        }
    }

    private static int CountAudioLines(string sdp) =>
        sdp.Replace("\r\n", "\n").Split('\n').Count(l => l.StartsWith("m=audio"));

    private async Task PollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, ct);
                var count = await SafePeerCount(ct);
                if (count is null || count == _knownPeers) continue;
                Log?.Invoke($"peer nel bridge: {_knownPeers} -> {count}, rinegozio");
                var offer = await _bridgeApi.RequestOfferAsync(_bridge!, _peer!.PeerId, ct);
                await NegotiateAsync(offer.OfferSdp, ct);
                _knownPeers = count.Value;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log?.Invoke("rinegoziazione fallita: " + ex.Message); }
        }
    }

    private async Task<int?> SafePeerCount(CancellationToken ct)
    {
        try { return (await _bridgeApi.GetPeerIdsAsync(_bridge!, ct)).Count; }
        catch (HttpRequestException ex) { Log?.Invoke("lettura peer del bridge: " + ex.Message); return null; }
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (_poll is not null) await _poll; } catch { }
        if (_audio is { } audio)
        {
            audio.EncodedFrame -= SendAudio;
            audio.MicLevel -= OnMicLevel;
            audio.RemoteLevel -= OnRemoteLevel;
            if (_ownsAudio) audio.Dispose();
        }
        _pc?.Close("uscita dalla voce");
        Log?.Invoke($"Totali audio bridge: tx={Volatile.Read(ref _sentAudio)}, rx={Volatile.Read(ref _receivedAudio)}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        if (_publishedBridge)
        {
            try { await _party.PatchMeAsync(_partyId, new JsonObject { ["customData4"] = PartySessionClient.BuildCustomData4() }, timeout.Token); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            { Log?.Invoke("rimozione del bridge dal membro fallita: " + ex.Message); }
        }
        if (_bridge is not null && _peer is not null)
        {
            try { await _bridgeApi.DeletePeerAsync(_bridge, _peer.PeerId, timeout.Token); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            { Log?.Invoke("rimozione del peer dal bridge fallita: " + ex.Message); }
        }
        _cts.Dispose();
    }
}
