using Microsoft.Extensions.Logging;
using System.Text.Json;
using PsApp.Core.Auth;
using PsApp.Core.Api;

// Test CLI for the PSN authentication pipeline and the social APIs.
// Usage:
//   psapp login <NPSSO>      -> exchanges the NPSSO for tokens and saves them in secrets/tokens.json
//   psapp refresh            -> refreshes the saved tokens
//   psapp whoami             -> profile of the signed-in user
//   psapp friends            -> friends list

var tokensPath = Path.Combine(FindRepoRoot(), "secrets", "tokens.json");

// PSAPP_FIRSTCHANCE=1 prints every exception as soon as it is thrown (useful for errors inside libraries)
if (Environment.GetEnvironmentVariable("PSAPP_FIRSTCHANCE") == "1")
    AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        Console.Error.WriteLine($"[first-chance] {e.Exception.GetType().Name}: {e.Exception.Message}{Environment.NewLine}{e.Exception.StackTrace}");

// PSAPP_SIPLOG=1 sends SIPSorcery's internal logs (ICE/DTLS/SRTP) to the console
if (Environment.GetEnvironmentVariable("PSAPP_SIPLOG") == "1")
    SIPSorcery.LogFactory.Set(LoggerFactory.Create(b => b.SetMinimumLevel(Environment.GetEnvironmentVariable("PSAPP_SIPTRACE") == "1" ? LogLevel.Trace : LogLevel.Debug).AddSimpleConsole(o => o.SingleLine = true)));

if (args.Length == 0)
{
    Console.WriteLine("Comandi: login <NPSSO> | refresh | whoami | friends");
    return 0;
}

try
{
    switch (args[0].ToLowerInvariant())
    {
        case "login":
            if (args.Length < 2) { Console.Error.WriteLine("Serve l'NPSSO: psapp login <NPSSO>"); return 1; }
            await LoginAsync(args[1]);
            break;
        case "refresh":
            await RefreshAsync();
            break;
        case "whoami":
            await WhoAmIAsync();
            break;
        case "push":
            await PushAsync(args.Length > 1 && int.TryParse(args[1], out var ps) ? ps : 60);
            break;
        case "watch-live":
            await WatchLiveAsync(args.Length > 1 && int.TryParse(args[1], out var wl) ? wl : 20);
            break;
        case "party":
            if (args.Length < 2) { Console.Error.WriteLine("Uso: psapp party <partySessionId>"); return 1; }
            await PartyAsync(args[1]);
            break;
        case "watch":
            // psapp watch <partySessionId> [seconds] [--broadcast-file file.json]
            if (args.Length < 2) { Console.Error.WriteLine("Uso: psapp watch <partySessionId> [secondi] [--broadcast-file f.json]"); return 1; }
            var secs = args.Length > 2 && int.TryParse(args[2], out var s0) ? s0 : 20;
            var bf = Array.IndexOf(args, "--broadcast-file") is var bi and >= 0 && bi + 1 < args.Length ? args[bi + 1] : null;
            await WatchAsync(args[1], secs, bf);
            break;
        case "selftest-sdp":
            await SelfTestSdpAsync(args.Length > 1 ? args[1] : Path.Combine(FindRepoRoot(), "re", "samples", "remote.sdp"));
            break;
        case "friends":
            await FriendsAsync();
            break;
        case "create-party":
            // psapp create-party <friend accountId>: creates a private party and invites the friend
            if (args.Length < 2) { Console.Error.WriteLine("Uso: psapp create-party <accountId>"); return 1; }
            {
                var pc = new PartySessionClient(LoadTokens().AccessToken);
                try { Console.WriteLine("party creato: " + await pc.CreatePrivatePartyAsync(args[1])); }
                finally { Console.WriteLine("risposta: " + pc.LastCreateResponse); }
            }
            break;
        case "voice-test":
            // psapp voice-test [seconds]: creates a voice bridge, joins as a peer and checks ICE/DTLS
            await VoiceTestAsync(args.Length > 1 && int.TryParse(args[1], out var vs) ? vs : 15);
            break;
        case "voice":
            // psapp voice <partySessionId> [seconds]: joins the party voice chat
            if (args.Length < 2) { Console.Error.WriteLine("Uso: psapp voice <partySessionId> [secondi]"); return 1; }
            await VoiceAsync(args[1], args.Length > 2 && int.TryParse(args[2], out var vsec) ? vsec : 60);
            break;
        case "p2p-offer-test":
        {
            // prints the SDP offer PartyP2PVoice would send, without sending it (offline check)
            var pc = new SIPSorcery.Net.RTCPeerConnection(new SIPSorcery.Net.RTCConfiguration());
            pc.addTrack(new SIPSorcery.Net.MediaStreamTrack(
                new List<SIPSorceryMedia.Abstractions.AudioFormat> { new(SIPSorceryMedia.Abstractions.AudioCodecsEnum.OPUS, 96, 16000, 2, "minptime=10;stereo=0;useinbandfec=1") },
                SIPSorcery.Net.MediaStreamStatusEnum.SendRecv));
            _ = pc.createDataChannel("miranda");
            await Task.Delay(1500);
            var o = pc.createOffer(null);
            Console.WriteLine(o.sdp);
            pc.Close("test");
            break;
        }
        case "audio-devices":
            foreach (var (i, n) in PsApp.Core.Voice.VoiceAudio.GetInputDevices()) Console.WriteLine($"in  {i}: {n}");
            foreach (var (i, n) in PsApp.Core.Voice.VoiceAudio.GetOutputDevices()) Console.WriteLine($"out {i}: {n}");
            break;
        case "voice-loopback":
            // psapp voice-loopback [seconds]: microphone -> Opus -> decode -> speakers (no network)
            await VoiceLoopbackAsync(args.Length > 1 && int.TryParse(args[1], out var lsec) ? lsec : 8);
            break;
        case "voice-sdp-test":
            // psapp voice-sdp-test <offer.sdp>: offline check of a bridge offer with one extra audio track
            VoiceSdpTest(args.Length > 1 ? args[1] : Path.Combine(FindRepoRoot(), "secrets", "bridge_offer.sdp"));
            break;
        case "decode-test":
            // psapp decode-test <file.h264>: offline test of the decoder and SPS parser (counts decoded frames)
            if (args.Length < 2) { Console.Error.WriteLine("Uso: psapp decode-test <file.h264>"); return 1; }
            await DecodeTestAsync(args[1]);
            break;
        default:
            Console.Error.WriteLine($"Comando sconosciuto: {args[0]}");
            return 1;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"ERRORE: {ex.Message}");
    return 1;
}

async Task LoginAsync(string npsso)
{
    var auth = new PsnAuth(null, LoadOrCreateDuid());
    var tokens = await auth.LoginWithNpssoAsync(npsso);
    SaveTokens(tokens);
    Console.WriteLine("Login OK. Token salvati in secrets/tokens.json");
    Console.WriteLine($"  access token scade:  {tokens.AccessTokenExpiry:u}");
    Console.WriteLine($"  refresh token scade: {tokens.RefreshTokenExpiry:u}");
}

async Task RefreshAsync()
{
    var tokens = LoadTokens();
    var auth = new PsnAuth(null, LoadOrCreateDuid());
    var fresh =await auth.RefreshAsync(tokens.RefreshToken);
    SaveTokens(fresh);
    Console.WriteLine($"Refresh OK. Nuovo access token fino a {fresh.AccessTokenExpiry:u}");
}

async Task WhoAmIAsync()
{
    var client = new PsnClient(LoadTokens().AccessToken);
    var profile = await client.GetOwnProfileAsync();
    Console.WriteLine(JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }));
}

async Task FriendsAsync()
{
    var friends = await new FriendsService(LoadTokens().AccessToken).GetFriendsAsync();
    foreach (var f in friends)
        Console.WriteLine($"{(f.IsOnline ? "*" : " ")} {f.OnlineId,-20} {f.OnlineStatus,-8} {f.Platform} {f.AccountId}");
    Console.WriteLine($"{friends.Count} amici");
    var parties = await new PartySessionClient(LoadTokens().AccessToken).GetMyPartiesAsync();
    Console.WriteLine($"{parties.Count} party attivi");
    foreach (var p in parties)
        Console.WriteLine($"  {p.SessionId} membri: {string.Join(", ", p.Members)}{(p.Share is null ? "" : "  [CONDIVISIONE ATTIVA]")}");
}

async Task PushAsync(int seconds)
{
    var tokens = LoadTokens();
    var outDir = Path.Combine(FindRepoRoot(), "out");
    Directory.CreateDirectory(outDir);
    using var raw = new StreamWriter(Path.Combine(outDir, "push.log")) { AutoFlush = true };
    await using var push = new PsApp.Core.Push.PushClient();
    push.Log += m => Console.WriteLine("[push] " + m);
    push.Message += n =>
    {
        raw.WriteLine(n.ToJsonString());
        Console.WriteLine($"[push] {n["dataType"] ?? n["method"]}");
        var share = PsApp.Core.Push.SessionPush.TryGetActiveShare(n);
        if (share is not null)
            Console.WriteLine($"[push] >>> CONDIVISIONE ATTIVA di {share.StreamerOnlineId} sfu={share.Broadcast.SfuID} party={share.PartySessionId}");
    };
    await push.ConnectAsync(tokens.AccessToken);
    Console.WriteLine($"In ascolto per {seconds}s (messaggi grezzi in out/push.log)...");
    await Task.Delay(TimeSpan.FromSeconds(seconds));
}

async Task WatchLiveAsync(int seconds)
{
    var tokens = LoadTokens();
    var found = new TaskCompletionSource<PsApp.Core.Push.ActiveShare>();
    await using var push = new PsApp.Core.Push.PushClient();
    push.Log += m => Console.WriteLine("[push] " + m);
    push.Message += n =>
    {
        var share = PsApp.Core.Push.SessionPush.TryGetActiveShare(n);
        if (share is not null) found.TrySetResult(share);
    };
    await push.ConnectAsync(tokens.AccessToken);
    Console.WriteLine("In attesa che una condivisione parta (riavviala dalla PS5)...");
    var share = await found.Task.WaitAsync(TimeSpan.FromMinutes(3));
    Console.WriteLine($"Condivisione di {share.StreamerOnlineId}, party {share.PartySessionId}");

    var shareApi = new PsApp.Core.ShareScreen.ShareScreenApi();
    var viewerId = await shareApi.GetViewerSessionIdAsync();
    var data = await shareApi.AuthorizeViewAsync(share.Broadcast, share.PartySessionId, viewerId, tokens.AccessToken);
    Console.WriteLine($"authorize OK, sessionData {data.Length} caratteri");

    var outDir = Path.Combine(FindRepoRoot(), "out");
    Directory.CreateDirectory(outDir);
    using var video = File.Create(Path.Combine(outDir, "video.h264"));
    using var trace = new StreamWriter(Path.Combine(outDir, "signaling.log"));
    int frames = 0, audio = 0;
    var p = new PsApp.Core.ShareScreen.ViewerParameters(
        share.Broadcast.SignalingServerAddress, int.Parse(share.Broadcast.SignalingServerPort), data,
        share.Broadcast.SfuID, share.Broadcast.SessionID, viewerId);
    await using var viewer = new PsApp.Core.ShareScreen.ShareScreenViewer(p);
    viewer.Log += m => Console.WriteLine("[viewer] " + m);
    viewer.SignalingTrace += m => { lock (trace) trace.WriteLine(m.Length > 1500 ? m[..1500] + "..." : m); };
    viewer.VideoFrame += (f, ts) => { lock (video) video.Write(f); Interlocked.Increment(ref frames); };
    viewer.AudioPacket += (pl, ts) => Interlocked.Increment(ref audio);
    await viewer.StartAsync();
    Console.WriteLine($"Ricezione per {seconds}s...");
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    Console.WriteLine($"Fine: {frames} frame video, {audio} pacchetti audio. Video: out/video.h264");
}

async Task PartyAsync(string partyId)
{
    var client = new PsApp.Core.Api.PartySessionClient(LoadTokens().AccessToken);
    var raw = await client.GetSessionRawAsync(partyId);
    var path = Path.Combine(FindRepoRoot(), "secrets", "party.json");
    File.WriteAllText(path, raw);
    Console.WriteLine($"Sessione salvata in {path} ({raw.Length} byte)");
    var info = PsApp.Core.Api.PartySessionClient.FindBroadcastInfo(raw);
    Console.WriteLine(info is null
        ? "broadcastInfo NON trovato nella sessione (nessuno sta condividendo, o formato diverso: guarda party.json)"
        : $"broadcastInfo trovato: sfu={info.SfuID} signaling={info.SignalingServerAddress}:{info.SignalingServerPort}");
}

async Task WatchAsync(string partyId, int seconds, string? broadcastFile)
{
    var tokens = LoadTokens();
    PsApp.Core.ShareScreen.BroadcastInfo info;
    if (broadcastFile is not null)
    {
        info = JsonSerializer.Deserialize<PsApp.Core.ShareScreen.BroadcastInfo>(File.ReadAllText(broadcastFile))
               ?? throw new InvalidOperationException("broadcast file illeggibile");
    }
    else
    {
        var raw = await new PsApp.Core.Api.PartySessionClient(tokens.AccessToken).GetSessionRawAsync(partyId);
        File.WriteAllText(Path.Combine(FindRepoRoot(), "secrets", "party.json"), raw);
        info = PsApp.Core.Api.PartySessionClient.FindBroadcastInfo(raw)
               ?? throw new InvalidOperationException("Nessuna condivisione attiva trovata nel party (vedi secrets/party.json)");
    }

    var shareApi = new PsApp.Core.ShareScreen.ShareScreenApi();
    var viewerId = await shareApi.GetViewerSessionIdAsync();
    Console.WriteLine($"viewer sessionId = {viewerId}");
    var data = await shareApi.AuthorizeViewAsync(info, partyId, viewerId, tokens.AccessToken);
    Console.WriteLine($"authorize OK, sessionData ricevuto ({data.Length} caratteri)");

    var outDir = Path.Combine(FindRepoRoot(), "out");
    Directory.CreateDirectory(outDir);
    using var video = File.Create(Path.Combine(outDir, "video.h264"));
    using var trace = new StreamWriter(Path.Combine(outDir, "signaling.log"));
    int frames = 0, audio = 0;

    var p = new PsApp.Core.ShareScreen.ViewerParameters(
        info.SignalingServerAddress, int.Parse(info.SignalingServerPort), data, info.SfuID, info.SessionID, viewerId);
    await using var viewer = new PsApp.Core.ShareScreen.ShareScreenViewer(p);
    viewer.Log += m => Console.WriteLine("[viewer] " + m);
    viewer.SignalingTrace += m => { lock (trace) trace.WriteLine(m.Length > 1500 ? m[..1500] + "..." : m); };
    viewer.VideoFrame += (f, ts) => { lock (video) video.Write(f); Interlocked.Increment(ref frames); };
    viewer.AudioPacket += (pl, ts) => Interlocked.Increment(ref audio);

    await viewer.StartAsync();
    Console.WriteLine($"In ascolto per {seconds}s...");
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    Console.WriteLine($"Fine: {frames} frame video, {audio} pacchetti audio. Video in out/video.h264 (ffplay out/video.h264)");
}

async Task SelfTestSdpAsync(string remoteSdpPath)
{
    var remote = File.ReadAllText(remoteSdpPath);
    var (offer, result) = await PsApp.Core.ShareScreen.ShareScreenViewer.SelfTestSdpAsync(remote);
    Console.WriteLine("=== OFFER generata (m-line e codec) ===");
    foreach (var l in offer.Replace("\r\n", "\n").Split('\n'))
        if (l.StartsWith("m=") || l.StartsWith("a=rtpmap") || l.StartsWith("a=mid") || l.StartsWith("a=setup") || l.Contains("recvonly"))
            Console.WriteLine("  " + l);
    Console.WriteLine($"=== setRemoteDescription(SDP server catturato) -> {result} ===");
}

async Task VoiceTestAsync(int seconds)
{
    var bridgeApi = new PsApp.Core.Voice.RtcBridgeClient(LoadTokens().AccessToken);
    var bridge = await bridgeApi.CreateBridgeAsync();
    Console.WriteLine($"bridge {bridge.BridgeId} ({bridge.HostingType})");
    try
    {
        var peer = await bridgeApi.AddPeerAsync(bridge);
        Console.WriteLine($"peer {peer.PeerId}, offer {peer.OfferSdp.Length} caratteri");

        var pc = new SIPSorcery.Net.RTCPeerConnection(new SIPSorcery.Net.RTCConfiguration { X_UseRsaForDtlsCertificate = Environment.GetEnvironmentVariable("PSAPP_VOICE_ECDSA") != "1" });
        var audio = new SIPSorcery.Net.MediaStreamTrack(
            new List<SIPSorceryMedia.Abstractions.AudioFormat>
            {
                new(SIPSorceryMedia.Abstractions.AudioCodecsEnum.OPUS, 111, 16000, 2, "minptime=10;stereo=0;useinbandfec=1"),
            },
            SIPSorcery.Net.MediaStreamStatusEnum.SendRecv);
        if (Environment.GetEnvironmentVariable("PSAPP_VOICE_MIXED") == "1")
            Console.WriteLine("certificato client ECDSA: " + PsApp.Core.Voice.DtlsTweaks.UseEcdsaClientCertificate(pc));
        pc.addTrack(audio);
        pc.oniceconnectionstatechange += st => Console.WriteLine("ICE: " + st);
        pc.onconnectionstatechange += st => Console.WriteLine("connessione: " + st);
        pc.ondatachannel += dc =>
        {
            Console.WriteLine($"data channel '{dc.label}'");
            dc.onmessage += (_, _, data) => Console.WriteLine("DC << " + System.Text.Encoding.UTF8.GetString(data));
        };
        int rtp = 0;
        pc.OnRtpPacketReceived += (_, media, pkt) => { if (Interlocked.Increment(ref rtp) <= 3) Console.WriteLine($"RTP {media} ssrc={pkt.Header.SyncSource} pt={pkt.Header.PayloadType}"); };

        var offer = PsApp.Core.Voice.RtcBridgeClient.FixSdp(peer.OfferSdp);
        var rc = pc.setRemoteDescription(new SIPSorcery.Net.RTCSessionDescriptionInit { type = SIPSorcery.Net.RTCSdpType.offer, sdp = offer });
        Console.WriteLine("setRemoteDescription: " + rc);
        if (Environment.GetEnvironmentVariable("PSAPP_VOICE_MIXED") == "1")
            Console.WriteLine("client DTLS misto: " + PsApp.Core.Voice.DtlsTweaks.UseMixedClient(pc));
        if (Environment.GetEnvironmentVariable("PSAPP_VOICE_HASH") is { } h && short.TryParse(h, out var hash))
            Console.WriteLine($"hash certificato client {hash}: " + PsApp.Core.Voice.DtlsTweaks.SetClientCertificateHash(pc, hash, short.TryParse(Environment.GetEnvironmentVariable("PSAPP_VOICE_SIG"), out var sg) ? sg : (short)1));
        var answer = pc.createAnswer(null);
        await pc.setLocalDescription(answer);
        File.WriteAllText(Path.Combine(FindRepoRoot(), "out", "voice_answer.sdp"), answer.sdp);
        await bridgeApi.SendAnswerAsync(bridge, peer.PeerId, answer.sdp);
        Console.WriteLine("answer inviata, attendo...");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"stato finale: {pc.connectionState}, RTP ricevuti: {rtp}");
        pc.Close("fine test");
    }
    finally
    {
        try { await bridgeApi.DeleteBridgeAsync(bridge); Console.WriteLine("bridge eliminato"); } catch (Exception ex) { Console.WriteLine("delete: " + ex.Message); }
    }
}

async Task VoiceAsync(string partyId, int seconds)
{
    var tokens = LoadTokens();
    await using var voice = new PsApp.Core.Voice.PartyVoice(partyId, tokens.AccessToken);
    voice.Log += m => Console.WriteLine("[voce] " + m);
    float lastMic = 0;
    voice.MicLevel += l => lastMic = l;
    var talking = new System.Collections.Concurrent.ConcurrentDictionary<uint, float>();
    voice.RemoteLevel += (ssrc, l) => talking[ssrc] = l;
    await voice.StartAsync();
    Console.WriteLine($"In voce per {seconds}s (bridge {voice.BridgeId}, peer {voice.PeerId}). Parla nel microfono.");
    for (int i = 0; i < seconds; i++)
    {
        await Task.Delay(1000);
        var others = string.Join(" ", talking.Select(kv => $"{kv.Key % 10000}:{kv.Value:0.00}"));
        Console.WriteLine($"  mic {lastMic:0.00}  voci {(others.Length == 0 ? "-" : others)}");
        talking.Clear();
    }
}

async Task VoiceLoopbackAsync(int seconds)
{
    using var audio = new PsApp.Core.Voice.VoiceAudio();
    int frames = 0, bytes = 0;
    audio.EncodedFrame += (opus, _) =>
    {
        frames++; bytes += opus.Length;
        audio.OnRemotePacket(1, opus); // loop back through the same chain used for audio received from the bridge
    };
    audio.Start();
    Console.WriteLine($"Loopback per {seconds}s: dovresti sentire la tua voce con un leggero ritardo...");
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    Console.WriteLine($"Frame Opus: {frames} ({(frames == 0 ? 0 : bytes / frames)} byte medi, ~{bytes * 8 / Math.Max(seconds, 1) / 1000} kbps)");
}

void VoiceSdpTest(string offerPath)
{
    const string CrLf = "\r\n";
    var offer = PsApp.Core.Voice.RtcBridgeClient.FixSdp(File.ReadAllText(offerPath));
    // simulates a remote voice: duplicates the audio section as sendonly with mid 2
    var lines = offer.Replace(CrLf, "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
    int a0 = lines.FindIndex(l => l.StartsWith("m=audio"));
    int a1 = lines.FindIndex(a0 + 1, l => l.StartsWith("m="));
    var extra = lines.GetRange(a0, a1 - a0).Select(l => l switch
    {
        "a=mid:0" => "a=mid:2",
        "a=recvonly" => "a=sendonly",
        _ => l,
    }).ToList();
    extra.Insert(extra.FindIndex(l => l.StartsWith("a=mid")) + 1, "a=ssrc:12345 cname:amico");
    lines.AddRange(extra);
    lines = lines.Select(l => l.StartsWith("a=group:BUNDLE") ? "a=group:BUNDLE 0 1 2" : l).ToList();
    var twoVoices = string.Join(CrLf, lines) + CrLf;

    foreach (var (name, sdp) in new[] { ("offer reale (1 audio)", offer), ("offer con voce remota (2 audio)", twoVoices) })
    {
        var pc = new SIPSorcery.Net.RTCPeerConnection(new SIPSorcery.Net.RTCConfiguration { X_UseRsaForDtlsCertificate = true, X_UseRtpFeedbackProfile = true });
        PsApp.Core.Voice.DtlsTweaks.UseEcdsaClientCertificate(pc);
        int wanted = sdp.Split('\n').Count(l => l.StartsWith("m=audio"));
        for (int i = 0; i < wanted; i++)
            pc.addTrack(new SIPSorcery.Net.MediaStreamTrack(
                new List<SIPSorceryMedia.Abstractions.AudioFormat> { new(SIPSorceryMedia.Abstractions.AudioCodecsEnum.OPUS, 111, 16000, 2, "minptime=10;stereo=0;useinbandfec=1") },
                i == 0 ? SIPSorcery.Net.MediaStreamStatusEnum.SendOnly : SIPSorcery.Net.MediaStreamStatusEnum.RecvOnly));
        var rc = pc.setRemoteDescription(new SIPSorcery.Net.RTCSessionDescriptionInit { type = SIPSorcery.Net.RTCSdpType.offer, sdp = sdp });
        var mixed = PsApp.Core.Voice.DtlsTweaks.UseMixedClient(pc);
        var answer = pc.createAnswer(null);
        Console.WriteLine($"=== {name}: setRemoteDescription {rc}, client misto {mixed}, stream audio {pc.AudioStreamList.Count}");
        foreach (var l in answer.sdp.Replace(CrLf, "\n").Split('\n'))
            if (l.StartsWith("m=") || l.StartsWith("a=mid") || l is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive" || l.StartsWith("a=group") || l.StartsWith("a=fingerprint") || l.StartsWith("a=setup") || l.StartsWith("a=extmap"))
                Console.WriteLine("  " + l);
        pc.Close("test");
    }
}

async Task DecodeTestAsync(string file)
{
    var data = File.ReadAllBytes(file);
    using var decoder = new PsApp.Core.Video.FfmpegH264Decoder();
    decoder.Log += m => Console.WriteLine("[decoder] " + m);
    int frames = 0, w = 0, h = 0;
    decoder.FrameDecoded += (_, fw, fh) => { frames++; w = fw; h = fh; };

    // split the stream into rough "access units": SPS/PPS/IDR together, each slice on its own
    var nals = PsApp.Core.Video.H264Sps.EnumerateNals(data).ToList();
    int fed = 0, start = 0;
    bool hasSlice = false;
    for (int i = 0; i <= nals.Count; i++)
    {
        bool boundary = i == nals.Count
            || (nals[i].Type == 7 && i > start)
            || ((nals[i].Type is 1 or 5) && hasSlice);
        if (boundary && i > start)
        {
            int from = nals[start].Offset - 3, to = i == nals.Count ? data.Length : nals[i].Offset - 3;
            decoder.Feed(data[Math.Max(from, 0)..to]);
            fed++; start = i; hasSlice = false;
        }
        if (i < nals.Count && nals[i].Type is 1 or 5) hasSlice = true;
    }
    Console.WriteLine($"Inviati {fed} access unit, attendo il decode...");
    for (int i = 0; i < 100 && frames < fed; i++) await Task.Delay(100);
    Console.WriteLine($"Frame decodificati: {frames} ({w}x{h})");
}

string LoadOrCreateDuid()
{
    var path = Path.Combine(FindRepoRoot(), "secrets", "device.json");
    if (File.Exists(path))
    {
        var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
        if (d is not null && d.TryGetValue("duid", out var existing)) return existing;
    }
    var duid = PsnAuth.GenerateDuid();
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, string> { ["duid"] = duid }));
    return duid;
}

void SaveTokens(PsnTokens t)
{
    Directory.CreateDirectory(Path.GetDirectoryName(tokensPath)!);
    File.WriteAllText(tokensPath, JsonSerializer.Serialize(t, new JsonSerializerOptions { WriteIndented = true }));
}

PsnTokens LoadTokens()
{
    if (!File.Exists(tokensPath))
        throw new InvalidOperationException("Nessun token salvato. Esegui prima: psapp login <NPSSO>");
    return JsonSerializer.Deserialize<PsnTokens>(File.ReadAllText(tokensPath))
           ?? throw new InvalidOperationException("tokens.json illeggibile.");
}

static string FindRepoRoot()
{
    var dir = AppContext.BaseDirectory;
    var d = new DirectoryInfo(dir);
    while (d is not null && !File.Exists(Path.Combine(d.FullName, ".gitignore")) && !Directory.Exists(Path.Combine(d.FullName, "src")))
        d = d.Parent;
    return d?.FullName ?? Directory.GetCurrentDirectory();
}
