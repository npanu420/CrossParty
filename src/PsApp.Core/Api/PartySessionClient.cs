using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PsApp.Core.ShareScreen;

namespace PsApp.Core.Api;

/// <summary>
/// PSN sessionManager client: reads party sessions, manages membership and finds the broadcastInfo
/// that a streaming member publishes in its customData1.
/// </summary>
public sealed class PartySessionClient
{
    private const string BaseUrl = "https://m.np.playstation.com/api/sessionManager";
    private readonly HttpClient _http;

    public PartySessionClient(string accessToken, HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    /// <summary>
    /// Raw session JSON. A direct GET on /v2/partySessions/{id} returns 405, so in that case
    /// the session is taken from the user's own party list.
    /// </summary>
    public async Task<string> GetSessionRawAsync(string partySessionId, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/v2/partySessions/{partySessionId}", ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode) return text;
        if ((int)resp.StatusCode != 405)
            throw new HttpRequestException($"GET partySession -> {(int)resp.StatusCode}: {text}");

        var mine = await GetMyPartiesAsync(ct);
        return mine.FirstOrDefault(p => p.SessionId == partySessionId)?.Raw
               ?? throw new InvalidOperationException("Party non trovato tra i tuoi party (devi esserne membro).");
    }

    /// <summary>GET /v2/users/me/partySessions, then the details of each party.</summary>
    /// <param name="onlyDeviceUniqueId">If set, only parties this device is a member of (the same account
    /// can be in a different party from another device, such as the phone app).</param>
    public async Task<List<PartySummary>> GetMyPartiesAsync(CancellationToken ct = default, string? onlyDeviceUniqueId = null)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/v2/users/me/partySessions", ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GET users/me/partySessions -> {(int)resp.StatusCode}: {text}");
        LastRawMyParties = text;
        var root = JsonNode.Parse(text);
        var arr = root?["v2UserPartySessions"] as JsonArray ?? root?["partySessions"] as JsonArray ?? [];
        var ids = arr
            .Where(n => onlyDeviceUniqueId is null
                        || string.Equals(n?["member"]?["deviceUniqueId"]?.ToString(), onlyDeviceUniqueId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n?["sessionId"]?.ToString()).Where(i => !string.IsNullOrEmpty(i)).Cast<string>().ToList();
        if (ids.Count == 0) return [];

        // Details (members, isOnShareScreen) come from GET /v2/partySessions with the ids in a header.
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v2/partySessions");
        req.Headers.TryAddWithoutValidation("X-PSN-SESSION-MANAGER-SESSION-IDS", string.Join(",", ids));
        using var det = await _http.SendAsync(req, ct);
        var detText = await det.Content.ReadAsStringAsync(ct);
        if (!det.IsSuccessStatusCode)
            return ids.Select(i => new PartySummary(i, [], null, "{}", null, null)).ToList();
        var sessions = JsonNode.Parse(detText)?["v2PartySessions"] as JsonArray ?? [];
        return sessions.Where(n => n is not null).Select(n => PartySummary.From(n!)).ToList();
    }

    /// <summary>customData4 as sent by the mobile app (base64 of ["","","1","0","6.2.0","0","0","0","",""]).</summary>
    private const string MobileCustomData4 = "WyIiLCIiLCIxIiwiMCIsIjYuMi4wIiwiMCIsIjAiLCIwIiwiIiwiIl0=";

    /// <summary>Last raw response from party creation, kept for diagnostics.</summary>
    public string? LastCreateResponse { get; private set; }

    /// <summary>
    /// Creates an invite-only party (like starting a party from a friend's profile in the mobile app)
    /// and invites that friend. Mirrors the app's POST /v2/partySessions body, followed by POST .../invitations.
    /// </summary>
    public async Task<string> CreatePrivatePartyAsync(string inviteeAccountId, string? pushContextId = null, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["v2PartySessions"] = new JsonArray(new JsonObject
            {
                ["joinableUserType"] = "INVITE_ONLY",
                ["maxMembers"] = 16,
                ["members"] = new JsonArray(new JsonObject
                {
                    ["accountId"] = "me",
                    ["customData4"] = MobileCustomData4,
                    ["platform"] = "me",
                    ["pushContexts"] = new JsonArray(new JsonObject { ["contextId"] = pushContextId ?? Guid.NewGuid().ToString() }),
                    ["voiceChatActivated"] = false,
                }),
                ["sessionName"] = "",
                ["sessionType"] = "ROOM",
                ["visibilityType"] = "INVITE_ONLY",
            }),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v2/partySessions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("X-PSN-SESSION-MANAGER-SET-PROFANITY-FILTER-LANGUAGE-CODE", "it-IT");
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        LastCreateResponse = text;
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"creazione party -> {(int)resp.StatusCode}: {text}");

        var root = JsonNode.Parse(text);
        var sessionId = (root?["v2PartySessions"] as JsonArray)?.FirstOrDefault()?["sessionId"]?.ToString()
                        ?? root?["sessionId"]?.ToString()
                        ?? throw new InvalidOperationException("sessionId assente nella risposta: " + text);
        await InviteAsync(sessionId, [inviteeAccountId], ct);
        return sessionId;
    }

    /// <summary>
    /// Full session details: GET /v2/partySessions?view=... with the id in a header
    /// (the mobile app uses view=v3 right after creation and view=v2 afterwards).
    /// </summary>
    public async Task<string> GetSessionDetailsRawAsync(string partySessionId, string view = "v3", CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v2/partySessions?view={view}");
        req.Headers.TryAddWithoutValidation("X-PSN-SESSION-MANAGER-SESSION-IDS", partySessionId);
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GET partySessions?view={view} -> {(int)resp.StatusCode}: {text}");
        return text;
    }

    /// <summary>
    /// Registers a voice bridge in the party: POST /v2/partySessions/{id}/bridges
    /// with X-PSN-SESSION-MANAGER-IGNORE-CONFLICT: true.
    /// If the party already has a bridge the call still succeeds; the raw response may say so.
    /// </summary>
    public async Task<string> RegisterBridgeAsync(string partySessionId, string bridgeId, string bridgeToken, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["bridges"] = new JsonArray(new JsonObject { ["bridgeId"] = bridgeId, ["bridgeToken"] = bridgeToken }),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v2/partySessions/{partySessionId}/bridges")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("X-PSN-SESSION-MANAGER-IGNORE-CONFLICT", "true");
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"registrazione bridge -> {(int)resp.StatusCode}: {text}");
        return text;
    }

    /// <summary>Updates our own member data: PATCH /v2/partySessions/{id}/members/me.</summary>
    public async Task PatchMeAsync(string partySessionId, JsonObject fields, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"{BaseUrl}/v2/partySessions/{partySessionId}/members/me")
        {
            Content = new StringContent(fields.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"PATCH members/me -> {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>
    /// Member customData4 in the same shape the mobile app writes: base64 of a JSON array of 10 strings.
    /// Index 8 holds bridgeId, a newline and peerId while connected to the voice bridge.
    /// </summary>
    public static string BuildCustomData4(string? bridgeId = null, string? peerId = null)
    {
        var bridge = bridgeId is null ? "" : bridgeId + "\n" + peerId;
        var arr = new JsonArray("", "AQAAAA==", "1", "0", "6.2.0", "0", "0", "0", bridge, "");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(arr.ToJsonString()));
    }

    /// <summary>Finds bridgeId/bridgeToken pairs anywhere in a JSON document (registration response or party details).</summary>
    public static List<(string BridgeId, string? BridgeToken)> FindBridges(string json)
    {
        var found = new List<(string, string?)>();
        void Walk(JsonNode? n, int depth)
        {
            if (n is null || depth > 10) return;
            if (n is JsonObject o)
            {
                if (o["bridgeId"]?.ToString() is { Length: > 0 } id) found.Add((id, o["bridgeToken"]?.ToString()));
                foreach (var kv in o) Walk(kv.Value, depth + 1);
            }
            else if (n is JsonArray a) foreach (var x in a) Walk(x, depth + 1);
        }
        try { Walk(JsonNode.Parse(json), 0); } catch (System.Text.Json.JsonException) { }
        return found.GroupBy(b => b.Item1)
            .Select(group => group.FirstOrDefault(b => !string.IsNullOrEmpty(b.Item2), group.First()))
            .ToList();
    }

    /// <summary>
    /// Sends a message to party members through the server: POST /v2/partySessions/{id}/customMessage
    /// {"channel":..., "payload":"ver=1.0, type=binary, body=&lt;base64&gt;", "to":[{accountId,platform}],
    /// "withoutSequenceNumber":true}. Without "to" the server answers 400.
    /// </summary>
    public async Task SendCustomMessageAsync(string partySessionId, string channel, byte[] packet,
        IEnumerable<(string AccountId, string Platform)> to, bool withoutSequenceNumber = true, CancellationToken ct = default)
    {
        var dest = new JsonArray();
        foreach (var (acc, plat) in to) dest.Add(new JsonObject { ["accountId"] = acc, ["platform"] = plat });
        var body = new JsonObject
        {
            ["channel"] = channel,
            ["payload"] = "ver=1.0, type=binary, body=" + Convert.ToBase64String(packet),
            ["to"] = dest,
            ["withoutSequenceNumber"] = withoutSequenceNumber,
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"{BaseUrl}/v2/partySessions/{partySessionId}/customMessage", content, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"customMessage -> {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>The "mobile app" platform value in the Miranda protocol (MirandaMemberAddress.platform).</summary>
    public const ulong MirandaPlatformMobile = 100001;

    /// <summary>
    /// Miranda messaging packet (channel miranda:12), little endian:
    /// [u32 version=1][u32 category][u32 type][u32 0][u64 sender accountId][u64 sender platform]
    /// [u64 0][u32 length][payload]. A member's "address" is just accountId plus platform.
    /// </summary>
    public static byte[] BuildMirandaPacket(uint category, uint type, ulong senderAccountId, ulong senderPlatform, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[44 + payload.Length];
        var s = buf.AsSpan();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(s[0..], 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(s[4..], category);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(s[8..], type);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(s[16..], senderAccountId);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(s[24..], senderPlatform);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(s[40..], (uint)payload.Length);
        payload.CopyTo(s[44..]);
        return buf;
    }

    /// <summary>
    /// Asks the streamer to switch from preview to an actual broadcast. The console answers by publishing
    /// Streaming.ConnectionInfo in its customData1. Packet: category 1, type 4, payload u32 2
    /// (ScreenShareBroadcastRequestSender in libMirandaParty).
    /// </summary>
    public Task RequestWatchAsync(string partySessionId, string myAccountId, string streamerAccountId, string streamerPlatform,
        CancellationToken ct = default)
    {
        Span<byte> payload = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload, 2);
        var packet = BuildMirandaPacket(1, 4, ulong.Parse(myAccountId), MirandaPlatformMobile, payload);
        return SendCustomMessageAsync(partySessionId, "miranda:12", packet, [(streamerAccountId, streamerPlatform)], true, ct);
    }

    /// <summary>
    /// Publishes in our customData1 who we are watching, as the mobile app does once connected
    /// ({"Watching":[accountId],"isPointerSendingReady":false}). Pass null to reset it to "{}".
    /// </summary>
    public Task SetWatchingAsync(string partySessionId, string? streamerAccountId, CancellationToken ct = default)
    {
        var json = streamerAccountId is null
            ? "{}"
            : new JsonObject
            {
                ["Watching"] = new JsonArray(long.Parse(streamerAccountId)),
                ["isPointerSendingReady"] = false,
            }.ToJsonString();
        return PatchMeAsync(partySessionId, new JsonObject { ["customData1"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)) }, ct);
    }

    /// <summary>Members including customData1 (GET partySessions?view=v3), so ConnectionInfo can be read
    /// even if the push notification was missed.</summary>
    public async Task<List<JsonNode>> GetMembersWithCustomDataAsync(string partySessionId, CancellationToken ct = default)
    {
        var raw = await GetSessionDetailsRawAsync(partySessionId, "v3", ct);
        var sessions = JsonNode.Parse(raw)?["v2PartySessions"] as JsonArray;
        return (sessions?.FirstOrDefault()?["members"] as JsonArray)?.Where(m => m is not null).Select(m => m!).ToList() ?? [];
    }

    /// <summary>Leaves the party: DELETE /v2/partySessions/{id}/members/me.</summary>
    public async Task LeaveAsync(string partySessionId, CancellationToken ct = default)
    {
        using var resp = await _http.DeleteAsync($"{BaseUrl}/v2/partySessions/{partySessionId}/members/me", ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"uscita dal party -> {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>Last raw response of <see cref="GetMyPartiesAsync"/>, kept for diagnostics.</summary>
    public string? LastRawMyParties { get; private set; }

    /// <summary>
    /// POST /v2/partySessions/{id}/invitations, same body as the mobile app (answers 201).
    /// </summary>
    public async Task InviteAsync(string partySessionId, IEnumerable<string> accountIds, CancellationToken ct = default)
    {
        var invitations = new JsonArray();
        foreach (var id in accountIds)
            invitations.Add(new JsonObject { ["to"] = new JsonObject { ["accountId"] = id } });
        var body = new JsonObject
        {
            ["invitationType"] = "NORMAL",
            ["invitations"] = invitations,
            ["invitationsToGroups"] = new JsonArray(),
        };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"{BaseUrl}/v2/partySessions/{partySessionId}/invitations", content, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"invito -> {(int)resp.StatusCode}: {text}");
    }

    /// <summary>
    /// Looks for a broadcastInfo object anywhere in the session JSON. customData1 can be plain JSON,
    /// a JSON string or base64 encoded JSON. Returns the first match.
    /// </summary>
    public static BroadcastInfo? FindBroadcastInfo(string sessionJson)
    {
        var root = JsonNode.Parse(sessionJson);
        return root is null ? null : Search(root, 0);
    }

    private static BroadcastInfo? Search(JsonNode node, int depth)
    {
        if (depth > 12) return null;
        switch (node)
        {
            case JsonObject o:
                if (o["broadcastInfo"] is JsonObject bi && TryParse(bi, out var found)) return found;
                if (TryParse(o, out found)) return found;
                foreach (var kv in o)
                    if (kv.Value is not null && Search(kv.Value, depth + 1) is { } r) return r;
                break;
            case JsonArray a:
                foreach (var item in a)
                    if (item is not null && Search(item, depth + 1) is { } r) return r;
                break;
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 40:
                var inner = TryDecode(s);
                if (inner is not null) return Search(inner, depth + 1);
                break;
        }
        return null;
    }

    private static bool TryParse(JsonObject o, out BroadcastInfo info)
    {
        info = null!;
        if (o["hash"] is null || o["sfuID"] is null || o["sessionID"] is null) return false;
        info = new BroadcastInfo(
            o["hash"]!.GetValue<string>(),
            o["sessionID"]!.GetValue<string>(),
            o["sfuID"]!.GetValue<string>(),
            o["signalingServerAddress"]?.GetValue<string>() ?? "",
            o["signalingServerPort"]?.ToString() ?? "3443");
        return true;
    }

    private static JsonNode? TryDecode(string s)
    {
        try { return JsonNode.Parse(s); } catch (JsonException) { }
        try
        {
            var b64 = s.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return null; }
    }
}

/// <summary>
/// A party member as returned by GET /v2/partySessions. customData1 (the share data) is not part
/// of this response: it only arrives via push when sharing starts (see SessionPush).
/// </summary>
public sealed record PartyMemberInfo(
    string AccountId, string OnlineId, string Platform, int JoinOrder,
    bool VoiceChatActivated, bool IsOnShareScreen, DateTimeOffset? JoinTimestamp)
{
    /// <summary>The first member to join is treated as the host; the API has no explicit notion of one.</summary>
    public bool IsHost => JoinOrder == 1;
}

/// <summary>Summary of one of the user's parties and its members.</summary>
public sealed record PartySummary(
    string SessionId, List<PartyMemberInfo> MemberInfos, BroadcastInfo? Share, string Raw,
    long? MaxMembers, long? CreatedTimestamp)
{
    public List<string> Members => MemberInfos.Select(m => m.OnlineId).ToList();
    public bool SomeoneSharing => MemberInfos.Any(m => m.IsOnShareScreen);

    public static PartySummary From(JsonNode node)
    {
        var id = node["sessionId"]?.ToString() ?? node["partySessionId"]?.ToString() ?? node["id"]?.ToString() ?? "";
        var raw = node.ToJsonString();
        long? ParseLong(JsonNode? n) => n is null ? null : (long.TryParse(n.ToString(), out var v) ? v : null);
        DateTimeOffset? ParseEpochMs(JsonNode? n) => ParseLong(n) is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        var members = (node["members"] as JsonArray)?
            .Where(m => m is not null)
            .Select(m => new PartyMemberInfo(
                m!["accountId"]?.ToString() ?? "",
                m["onlineId"]?.ToString() ?? m["accountId"]?.ToString() ?? "?",
                m["platform"]?.ToString() ?? "",
                (int)(m["joinOrder"]?.GetValue<long>() ?? 0),
                m["voiceChatActivated"]?.GetValue<bool>() ?? false,
                m["isOnShareScreen"]?.GetValue<bool>() ?? false,
                ParseEpochMs(m["joinTimestamp"])))
            .ToList() ?? [];
        return new PartySummary(id, members, PartySessionClient.FindBroadcastInfo(raw), raw,
            ParseLong(node["maxMembers"]), ParseLong(node["createdTimestamp"]));
    }
}
