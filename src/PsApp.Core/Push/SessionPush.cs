using System.Text;
using System.Text.Json.Nodes;
using PsApp.Core.ShareScreen;

namespace PsApp.Core.Push;

/// <summary>A screen share detected from sessionManager push messages.</summary>
public sealed record ActiveShare(string PartySessionId, string StreamerAccountId, string StreamerOnlineId, BroadcastInfo Broadcast);

/// <summary>A member started sharing but only publishes a preview (no connection data yet).</summary>
public sealed record SharePreview(string PartySessionId, string StreamerAccountId, string StreamerOnlineId, string PreviewId,
    string StreamerPlatform);

/// <summary>
/// Parses party members' customData1 (push "...:customData1:updated" or GET partySessions?view=v3).
/// The streamer writes Streaming.PreviewId when sharing starts (preview only, a "fake broadcast") and
/// adds Streaming.ConnectionInfo (a JSON string with server, hash, sessionID, sfuID) only after a member
/// asks to watch (see PartySessionClient.RequestWatchAsync).
/// </summary>
public static class SessionPush
{
    public static ActiveShare? TryGetActiveShare(JsonNode push)
    {
        if (!IsCustomData1Update(push, out var sessionId, out var members)) return null;
        foreach (var m in members)
            if (m is not null && TryParseActiveShare(m, sessionId) is { } share) return share;
        return null;
    }

    public static SharePreview? TryGetSharePreview(JsonNode push)
    {
        if (!IsCustomData1Update(push, out var sessionId, out var members)) return null;
        foreach (var m in members)
            if (m is not null && TryParsePreview(m, sessionId) is { } preview) return preview;
        return null;
    }

    /// <summary>Extracts a share with connection data from a member node (base64 customData1).</summary>
    public static ActiveShare? TryParseActiveShare(JsonNode member, string sessionId)
    {
        var streaming = DecodeStreaming(member);
        var connInfo = streaming?["ConnectionInfo"]?.GetValue<string>();
        if (connInfo is null) return null;
        try
        {
            var ci = JsonNode.Parse(connInfo)!;
            var info = new BroadcastInfo(
                ci["hash"]!.GetValue<string>(),
                ci["sessionID"]!.GetValue<string>(),
                ci["sfuID"]!.GetValue<string>(),
                ci["signalingServerAddress"]!.GetValue<string>(),
                ci["signalingServerPort"]!.ToString());
            return new ActiveShare(sessionId, member["accountId"]?.ToString() ?? "", member["onlineId"]?.ToString() ?? "", info);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NullReferenceException or InvalidOperationException) { return null; }
    }

    public static SharePreview? TryParsePreview(JsonNode member, string sessionId)
    {
        var previewId = DecodeStreaming(member)?["PreviewId"]?.ToString();
        if (string.IsNullOrEmpty(previewId)) return null;
        return new SharePreview(sessionId, member["accountId"]?.ToString() ?? "", member["onlineId"]?.ToString() ?? "", previewId,
            member["platform"]?.ToString() ?? "PS5");
    }

    private static JsonNode? DecodeStreaming(JsonNode member)
    {
        var cd = member["customData1"]?.ToString();
        if (string.IsNullOrEmpty(cd)) return null;
        try { return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(cd)))?["Streaming"]; }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException) { return null; }
    }

    private static bool IsCustomData1Update(JsonNode push, out string sessionId, out JsonArray members)
    {
        sessionId = ""; members = [];
        var dataType = push["dataType"]?.ToString() ?? "";
        if (!dataType.EndsWith("customData1:updated", StringComparison.Ordinal)) return false;
        var data = push["body"]?["data"];
        if (data?["sessionId"]?.ToString() is not { Length: > 0 } sid || data["members"] is not JsonArray ms) return false;
        sessionId = sid; members = ms;
        return true;
    }
}
