using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PsApp.Core.Auth;

/// <summary>
/// PSN authentication using the official mobile app's OAuth flow. The client constants are
/// publicly known (psn-api, PSNAWP).
/// Steps: NPSSO (cookie from the Sony web login) -> authorization code -> access/refresh token.
/// </summary>
public sealed class PsnAuth
{
    /// <summary>
    /// Reads the signed in user's accountId from the access token JWT ("account_id" claim) without
    /// a network call. Useful because some endpoints accept "me" and others don't.
    /// </summary>
    public static string? GetAccountIdFromToken(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("account_id", out var v) ? v.GetString() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    // OAuth client of the PlayStation mobile app (public values, well known in the community).
    private const string ClientId = "09515159-7237-4370-9b40-3806e67c0891";
    private const string ClientSecret = "ucPjka5tntB2KqsP";
    private const string RedirectUri = "com.scee.psxandroid.scecompcall://redirect";
    private const string Scope = "psn:mobile.v2.core psn:clientapp";

    private const string AuthorizeUrl = "https://ca.account.sony.com/api/authz/v3/oauth/authorize";
    private const string TokenUrl = "https://ca.account.sony.com/api/authz/v3/oauth/token";

    private readonly HttpClient _http;
    private readonly string? _duid;

    /// <summary>
    /// Generates a "duid" (device unique id). Sony validates its structure: the 8 byte device id can be
    /// random, but the rest must look like a real Android device. The push channel and party sessions
    /// require a token bound to a device.
    /// </summary>
    public static string GenerateDuid()
    {
        const string template =
            "00000007000801a80000000000000000000000000000003a2020202020486f6e6f723a20204f58462d414e303000000000000000000000000000000000";
        // Characters 30..45 (8 bytes) are the device id: always random, never a real device's.
        var id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        return template[..30] + id + template[46..];
    }

    /// <param name="duid">Device id (see <see cref="GenerateDuid"/>). Without it the token is not bound to a device and the push channel rejects the connection (403).</param>
    public PsnAuth(HttpClient? http = null, string? duid = null)
    {
        _duid = duid;
        if (http is not null)
        {
            _http = http;
        }
        else
        {
            // Don't follow redirects: the OAuth code arrives in the Location header of the 302.
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            _http = new HttpClient(handler);
        }
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Linux; Android 13) AppleWebKit/537.36 (KHTML, like Gecko) PSApp-Win/0.1");
        }
    }

    /// <summary>
    /// Exchanges the NPSSO cookie for an OAuth authorization code.
    /// </summary>
    public async Task<string> NpssoToAuthCodeAsync(string npsso, CancellationToken ct = default)
    {
        var query =
            $"access_type=offline&client_id={ClientId}&response_type=code" +
            $"&scope={Uri.EscapeDataString(Scope)}" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}";
        if (_duid is not null)
            query += $"&duid={_duid}&device_type=ANDROID_APP";

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{AuthorizeUrl}?{query}");
        req.Headers.TryAddWithoutValidation("Cookie", $"npsso={npsso}");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (resp.StatusCode != HttpStatusCode.Found && resp.StatusCode != HttpStatusCode.Redirect)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new PsnAuthException(
                $"NPSSO non valido o scaduto (atteso 302, ricevuto {(int)resp.StatusCode}). " +
                $"Rigenera l'NPSSO dal login web Sony. Corpo: {Truncate(body, 300)}");
        }

        var location = resp.Headers.Location?.ToString() ?? "";
        // Location: com.scee.psxandroid.scecompcall://redirect/?code=v3....&cid=...
        // On error: ...?error=invalid_request&error_code=4150&... (for example an invalid duid)
        if (location.Contains("error=", StringComparison.Ordinal))
            throw new PsnAuthException("Autorizzazione rifiutata da Sony: " + Uri.UnescapeDataString(Truncate(location, 300)));
        var marker = "code=";
        var idx = location.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new PsnAuthException(
                $"Authorization code assente nel redirect. Location: {Truncate(location, 300)}");
        }
        var code = location[(idx + marker.Length)..];
        var amp = code.IndexOf('&');
        if (amp >= 0) code = code[..amp];
        return code;
    }

    /// <summary>
    /// Exchanges the authorization code for an access token and a refresh token.
    /// </summary>
    public Task<PsnTokens> AuthCodeToTokensAsync(string code, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["grant_type"] = "authorization_code",
            ["token_format"] = "jwt",
        };
        return PostTokenAsync(form, ct);
    }

    /// <summary>
    /// Renews the tokens using the refresh token (valid for about two months).
    /// </summary>
    public Task<PsnTokens> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
            ["token_format"] = "jwt",
            ["scope"] = Scope,
        };
        return PostTokenAsync(form, ct);
    }

    /// <summary>Full flow: NPSSO -> tokens.</summary>
    public async Task<PsnTokens> LoginWithNpssoAsync(string npsso, CancellationToken ct = default)
    {
        var code = await NpssoToAuthCodeAsync(npsso, ct);
        return await AuthCodeToTokensAsync(code, ct);
    }

    private async Task<PsnTokens> PostTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent(form),
        };
        var basic = Convert.ToBase64String(
            System.Text.Encoding.ASCII.GetBytes($"{ClientId}:{ClientSecret}"));
        req.Headers.TryAddWithoutValidation("Authorization", $"Basic {basic}");

        using var resp = await _http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new PsnAuthException(
                $"Scambio token fallito ({(int)resp.StatusCode}): {Truncate(json, 400)}");
        }

        var dto = JsonSerializer.Deserialize<TokenResponse>(json)
                  ?? throw new PsnAuthException("Risposta token vuota.");
        return new PsnTokens(
            dto.AccessToken,
            dto.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds(dto.ExpiresIn),
            DateTimeOffset.UtcNow.AddSeconds(dto.RefreshTokenExpiresIn));
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "...";

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("refresh_token_expires_in")] public int RefreshTokenExpiresIn { get; set; }
    }
}

public sealed record PsnTokens(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiry,
    DateTimeOffset RefreshTokenExpiry);

public sealed class PsnAuthException(string message) : Exception(message);
