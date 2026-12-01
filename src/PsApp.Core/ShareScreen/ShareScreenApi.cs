using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PsApp.Core.ShareScreen;

/// <summary>broadcastInfo as written by the streamer in its party member customData1.</summary>
public sealed record BroadcastInfo(
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("sessionID")] string SessionID,
    [property: JsonPropertyName("sfuID")] string SfuID,
    [property: JsonPropertyName("signalingServerAddress")] string SignalingServerAddress,
    [property: JsonPropertyName("signalingServerPort")] string SignalingServerPort);

/// <summary>The "shareScreenProd" service (bfe-prod host): viewer session and view authorization.</summary>
public sealed class ShareScreenApi
{
    private const string BaseUrl = "https://bfe-prod.playstation-cloud.com";
    private readonly HttpClient _http;

    public ShareScreenApi(HttpClient? http = null) => _http = http ?? new HttpClient();

    /// <summary>GET /v1/broadcast/sessionId, no authentication required.</summary>
    public async Task<string> GetViewerSessionIdAsync(CancellationToken ct = default)
    {
        var json = await _http.GetFromJsonAsync<JsonObject>($"{BaseUrl}/v1/broadcast/sessionId", ct);
        return json?["sessionId"]?.GetValue<string>() ?? throw new InvalidOperationException("sessionId assente");
    }

    /// <summary>
    /// POST /v3/broadcast/sessions/{viewerSessionId}/authorize/view.
    /// Returns "sessionData", the value of the ?data= parameter in the signaling WebSocket URL.
    /// <paramref name="userToken"/> is the user's PSN JWT access token.
    /// </summary>
    public async Task<string> AuthorizeViewAsync(
        BroadcastInfo info, string partySessionId, string viewerSessionId, string userToken,
        CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["broadcastInfo"] = JsonSerializer.SerializeToNode(info),
            ["npEnvironment"] = "np",
            ["partySessionId"] = partySessionId,
            ["platform"] = "MOBILE_APP",
            ["sessionId"] = viewerSessionId,
            ["userToken"] = userToken,
        };
        using var resp = await _http.PostAsJsonAsync(
            $"{BaseUrl}/v3/broadcast/sessions/{viewerSessionId}/authorize/view", body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"authorize/view -> {(int)resp.StatusCode}: {text}");
        var node = JsonNode.Parse(text);
        return node?["sessionData"]?.GetValue<string>()
               ?? throw new InvalidOperationException("sessionData assente: " + text);
    }
}
