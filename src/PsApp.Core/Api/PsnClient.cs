using System.Net.Http.Headers;
using System.Text.Json;

namespace PsApp.Core.Api;

/// <summary>
/// Minimal client for the PSN social APIs (profile, friends, presence, trophies).
/// Endpoints come from public reverse engineering work.
/// </summary>
public sealed class PsnClient
{
    private const string Base = "https://m.np.playstation.com/api";
    private readonly HttpClient _http;

    public PsnClient(string accessToken, HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    /// <summary>Profile of the signed in user ("me").</summary>
    public async Task<JsonElement> GetOwnProfileAsync(CancellationToken ct = default)
    {
        var url = $"{Base}/userProfile/v1/internal/users/me/profiles";
        return await GetJsonAsync(url, ct);
    }

    /// <summary>Account ids of the user's friends.</summary>
    public async Task<JsonElement> GetFriendsAsync(string accountId = "me", CancellationToken ct = default)
    {
        var url = $"{Base}/userProfile/v1/internal/users/{accountId}/friends?limit=1000";
        return await GetJsonAsync(url, ct);
    }

    /// <summary>Presence of an account (online status, current game).</summary>
    public async Task<JsonElement> GetPresenceAsync(string accountId, CancellationToken ct = default)
    {
        var url = $"{Base}/userProfile/v1/internal/users/{accountId}/basicPresences?type=primary";
        return await GetJsonAsync(url, ct);
    }

    /// <summary>
    /// GET /trophy/v1/users/{accountId}/trophySummary. Works for "me"; for other accounts the server
    /// answers 403 "Not permitted by access control" (probably trophy privacy), so the caller should
    /// handle the error and hide the section.
    /// </summary>
    public async Task<TrophySummary> GetTrophySummaryAsync(string accountId = "me", CancellationToken ct = default)
    {
        var json = await GetJsonAsync($"{Base}/trophy/v1/users/{accountId}/trophySummary", ct);
        int Get(string name) => json.TryGetProperty(name, out var v) ? v.GetInt32() : 0;
        var earned = json.TryGetProperty("earnedTrophies", out var e) ? e : default;
        int GetEarned(string name) => earned.ValueKind == JsonValueKind.Object && earned.TryGetProperty(name, out var v) ? v.GetInt32() : 0;
        return new TrophySummary(Get("trophyLevel"), Get("progress"),
            GetEarned("bronze"), GetEarned("silver"), GetEarned("gold"), GetEarned("platinum"));
    }

    private async Task<JsonElement> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GET {url} -> {(int)resp.StatusCode}: {json}");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

public sealed record TrophySummary(int Level, int Progress, int Bronze, int Silver, int Gold, int Platinum)
{
    public int Total => Bronze + Silver + Gold + Platinum;
}
