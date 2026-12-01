using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace PsApp.Core.Api;

/// <summary>Profile of a user (friend or party member) with the data the UI needs.</summary>
public sealed record Friend(
    string AccountId,
    string OnlineId,
    string? AvatarUrl,
    string OnlineStatus,   // "online", "offline" or "" if unknown
    string? Platform,
    string? AboutMe = null,
    string? GameTitle = null) // from presence
{
    public bool IsOnline => OnlineStatus == "online";
}

/// <summary>
/// Full friend list: GET friends (account ids only), then profiles and presences in batches
/// (/users/profiles?accountIds=..., /users/basicPresences?accountIds=...&amp;type=primary).
/// </summary>
public sealed class FriendsService
{
    private const string Base = "https://m.np.playstation.com/api/userProfile/v1/internal/users";
    private const int BatchSize = 100;
    private readonly HttpClient _http;

    public FriendsService(string accessToken, HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    public async Task<List<Friend>> GetFriendsAsync(CancellationToken ct = default)
    {
        var list = await GetAsync($"{Base}/me/friends?limit=1000", ct);
        var ids = (list["friends"] as JsonArray)?.Select(n => n!.ToString()).ToList() ?? [];
        var profiles = await GetProfilesAsync(ids, ct);
        return ids.Select(id => profiles.TryGetValue(id, out var f) ? f : new Friend(id, id, null, "", null))
            .OrderByDescending(f => f.IsOnline)
            .ThenBy(f => f.OnlineId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Profile and presence for any list of account ids (friends or party members).
    /// Only accounts that were found are returned; the caller handles missing ones.
    /// </summary>
    public async Task<Dictionary<string, Friend>> GetProfilesAsync(IEnumerable<string> accountIds, CancellationToken ct = default)
    {
        var ids = accountIds.Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
        var profiles = new Dictionary<string, JsonNode>();
        var presences = new Dictionary<string, JsonNode>();
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            var csv = string.Join(",", chunk);
            var p = await GetAsync($"{Base}/profiles?accountIds={csv}", ct);
            if (p["profiles"] is JsonArray pa)
                for (int i = 0; i < pa.Count && i < chunk.Length; i++)
                    if (pa[i] is { } node) profiles[chunk[i]] = node; // same order as the requested accountIds

            try
            {
                var s = await GetAsync($"{Base}/basicPresences?accountIds={csv}&type=primary", ct);
                if (s["basicPresences"] is JsonArray sa)
                    foreach (var node in sa)
                        if (node?["accountId"]?.ToString() is { } acc) presences[acc] = node;
            }
            catch (HttpRequestException) { /* presence is optional: without it the user shows as offline */ }
        }

        var result = new Dictionary<string, Friend>();
        foreach (var id in ids)
        {
            profiles.TryGetValue(id, out var prof);
            presences.TryGetValue(id, out var pres);
            var avatar = (prof?["avatars"] as JsonArray)?
                .FirstOrDefault(a => a?["size"]?.ToString() == "m")?["url"]?.ToString()
                ?? (prof?["avatars"] as JsonArray)?.FirstOrDefault()?["url"]?.ToString();
            // "gameTitleInfoList" follows the publicly documented format (psn-api). If the field is missing,
            // GameTitle just stays null.
            var gameTitle = (pres?["gameTitleInfoList"] as JsonArray)?.FirstOrDefault()?["titleName"]?.ToString();
            result[id] = new Friend(
                id,
                prof?["onlineId"]?.ToString() ?? id,
                avatar?.Replace("http://", "https://"),
                pres?["primaryPlatformInfo"]?["onlineStatus"]?.ToString() ?? "",
                pres?["primaryPlatformInfo"]?["platform"]?.ToString(),
                prof?["aboutMe"]?.ToString(),
                gameTitle);
        }
        return result;
    }

    private async Task<JsonNode> GetAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"GET {url} -> {(int)resp.StatusCode}: {text}");
        return JsonNode.Parse(text) ?? new JsonObject();
    }
}
