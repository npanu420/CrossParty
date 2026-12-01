using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace PsApp.Core.Voice;

public sealed record BridgeInfo(string BridgeId, string BridgeToken, string? HostingType);

public sealed record BridgePeer(string PeerId, string OfferSdp, JsonArray? Mids);

/// <summary>
/// rtcBridge service (party voice chat through Sony's bridge). Request flow, as used by the PS App:
/// POST /v1/bridges {} -> {bridge:{bridgeId,bridgeToken,bridgeHostingType}};
/// POST /v1/bridges/{id}/peers?allow_duid_duplication=false&amp;g=2 (X-PSN-BRIDGE-TOKEN) -> {peer:{peerId,offer:{sdp,mids}}};
/// POST /v1/bridges/{id}/peers/{peerId}/answer {answer:{sdp}};
/// POST /v1/bridges/{id}/peers/{peerId}/offer (same body as peers) -> new offer (renegotiation).
/// </summary>
public sealed class RtcBridgeClient
{
    private const string BaseUrl = "https://m.np.playstation.com/api/rtcBridge";
    private const string TitleId = "METROPOL_AND";

    /// <summary>Media as declared by the PS App: Opus audio (CELT mode) mono 16 kHz, 40 kbps, ptime 40, plus a data channel.</summary>
    private static JsonObject MediaTypes() => new()
    {
        ["mediaTypes"] = new JsonObject
        {
            ["application"] = new JsonObject { ["isRequired"] = true },
            ["audio"] = new JsonObject
            {
                ["isRequired"] = true,
                ["opus"] = new JsonArray(new JsonObject
                {
                    ["bitrate"] = 40, ["channels"] = 1, ["codec"] = "CELT", ["ptime"] = 40,
                    ["samplingRates"] = new JsonArray(16000),
                }),
            },
        },
    };

    private readonly HttpClient _http;

    public RtcBridgeClient(string accessToken, HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-PSN-RTC-TITLE-ID", TitleId);
    }

    public async Task<BridgeInfo> CreateBridgeAsync(CancellationToken ct = default)
    {
        var b = (await SendAsync(HttpMethod.Post, "/v1/bridges", new JsonObject(), null, ct))["bridge"]
                ?? throw new InvalidOperationException("response without bridge");
        return new BridgeInfo(b["bridgeId"]!.ToString(), b["bridgeToken"]!.ToString(), b["bridgeHostingType"]?.ToString());
    }

    public async Task<BridgePeer> AddPeerAsync(BridgeInfo bridge, CancellationToken ct = default)
    {
        var r = await SendAsync(HttpMethod.Post,
            $"/v1/bridges/{bridge.BridgeId}/peers?allow_duid_duplication=false&g=2", MediaTypes(), bridge.BridgeToken, ct);
        return ParsePeer(r["peer"] ?? throw new InvalidOperationException("response without peer"));
    }

    /// <summary>Requests a new offer (e.g. when other members join the bridge).</summary>
    public async Task<BridgePeer> RequestOfferAsync(BridgeInfo bridge, string peerId, CancellationToken ct = default)
    {
        var r = await SendAsync(HttpMethod.Post, $"/v1/bridges/{bridge.BridgeId}/peers/{peerId}/offer", MediaTypes(), null, ct);
        return ParsePeer(r["peer"] ?? r);
    }

    public Task SendAnswerAsync(BridgeInfo bridge, string peerId, string sdp, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, $"/v1/bridges/{bridge.BridgeId}/peers/{peerId}/answer",
            new JsonObject { ["answer"] = new JsonObject { ["sdp"] = sdp } }, null, ct);

    /// <summary>
    /// Peers currently in the bridge: GET /v1/bridges/{id}?fields=peer.peerId. Returns the ids found.
    /// </summary>
    public async Task<List<string>> GetPeerIdsAsync(BridgeInfo bridge, CancellationToken ct = default)
    {
        var r = await SendAsync(HttpMethod.Get, $"/v1/bridges/{bridge.BridgeId}?fields=peer.peerId", null, bridge.BridgeToken, ct);
        var ids = new List<string>();
        void Walk(JsonNode? n, int depth)
        {
            if (n is null || depth > 8) return;
            if (n is JsonObject o)
            {
                if (o["peerId"]?.ToString() is { Length: > 0 } id) ids.Add(id);
                foreach (var kv in o) Walk(kv.Value, depth + 1);
            }
            else if (n is JsonArray a) foreach (var x in a) Walk(x, depth + 1);
        }
        Walk(r, 0);
        return ids.Distinct().ToList();
    }

    public Task DeleteBridgeAsync(BridgeInfo bridge, CancellationToken ct = default)
        => SendAsync(HttpMethod.Delete, $"/v1/bridges/{bridge.BridgeId}", null, bridge.BridgeToken, ct);

    public Task DeletePeerAsync(BridgeInfo bridge, string peerId, CancellationToken ct = default)
        => SendAsync(HttpMethod.Delete, $"/v1/bridges/{bridge.BridgeId}/peers/{peerId}", null, null, ct);

    private static BridgePeer ParsePeer(JsonNode p)
    {
        var offer = p["offer"];
        return new BridgePeer(
            p["peerId"]?.ToString() ?? offer?["mids"]?[0]?["peerId"]?.ToString() ?? "",
            offer?["sdp"]?.ToString() ?? throw new InvalidOperationException("offer without sdp"),
            offer?["mids"] as JsonArray);
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body, string? bridgeToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, BaseUrl + path);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (bridgeToken is not null) req.Headers.TryAddWithoutValidation("X-PSN-BRIDGE-TOKEN", bridgeToken);
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"{method} rtcBridge{path} -> {(int)resp.StatusCode}: {text}", null, resp.StatusCode);
        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text) ?? new JsonObject();
    }

    /// <summary>
    /// The bridge writes the c= line with address and family swapped ("c=IN 172.30.10.66 IP4"): this normalizes it.
    /// </summary>
    public static string FixSdp(string sdp)
    {
        var lines = sdp.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var parts = lines[i].Split(' ');
            if (lines[i].StartsWith("c=IN ") && parts.Length == 3 && parts[2] is "IP4" or "IP6")
                lines[i] = $"c=IN {parts[2]} {parts[1]}";
        }
        return string.Join("\r\n", lines.Where(l => l.Length > 0)) + "\r\n";
    }
}
