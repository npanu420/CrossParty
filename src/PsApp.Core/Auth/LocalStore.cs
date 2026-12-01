using System.Reflection;
using System.Text.Json;

namespace PsApp.Core.Auth;

/// <summary>
/// Local storage for tokens, duid and settings in <c>secrets/</c>. Files are stored in plain text
/// (no DPAPI yet), so the folder must stay out of git.
/// </summary>
public static class LocalStore
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static string RepoRoot()
    {
        var publishedRoot = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "PsApp.DataRoot")?.Value;
        if (publishedRoot is not null)
        {
            if (Path.IsPathFullyQualified(publishedRoot) && Directory.Exists(publishedRoot)) return publishedRoot;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Party Viewer");
        }

        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, ".gitignore")) && !Directory.Exists(Path.Combine(d.FullName, "src")))
            d = d.Parent;
        return d?.FullName ?? Directory.GetCurrentDirectory();
    }

    public static string SecretsPath(string file) => Path.Combine(RepoRoot(), "secrets", file);

    public static PsnTokens? LoadTokens()
    {
        var path = SecretsPath("tokens.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<PsnTokens>(File.ReadAllText(path)) : null;
    }

    public static void SaveTokens(PsnTokens t)
    {
        var path = SecretsPath("tokens.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(t, Pretty));
    }

    /// <summary>Audio devices chosen for voice: microphone (null = first) and output (null = Windows
    /// default). Stored by name because WinMM indices change when devices are plugged or unplugged.</summary>
    public sealed record VoiceDevices(string? MicName, string? SpeakerName, float StreamVolume = 1f,
        string? StreamCaptureDeviceId = null);

    public static VoiceDevices LoadVoiceDevices()
    {
        var path = SecretsPath("voice.json");
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<VoiceDevices>(File.ReadAllText(path)) ?? new VoiceDevices(null, null)
                : new VoiceDevices(null, null);
        }
        catch (JsonException) { return new VoiceDevices(null, null); }
    }

    public static void SaveVoiceDevices(VoiceDevices d)
    {
        var path = SecretsPath("voice.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(d, Pretty));
    }

    /// <summary>Deletes the saved tokens (logout). device.json is kept so we stay the same device.</summary>
    public static void ClearTokens()
    {
        var path = SecretsPath("tokens.json");
        if (File.Exists(path)) File.Delete(path);
    }

    public static string LoadOrCreateDuid()
    {
        var path = SecretsPath("device.json");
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

    /// <summary>Returns valid tokens, refreshing and saving them if they expire within 2 minutes.</summary>
    public static async Task<PsnTokens> GetFreshTokensAsync(CancellationToken ct = default)
    {
        var t = LoadTokens() ?? throw new InvalidOperationException("Nessun token salvato: fai prima il login con l'NPSSO.");
        if (t.AccessTokenExpiry > DateTimeOffset.UtcNow.AddMinutes(2)) return t;
        if (t.RefreshTokenExpiry <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Refresh token scaduto: serve un nuovo login con l'NPSSO.");
        var fresh = await new PsnAuth(null, LoadOrCreateDuid()).RefreshAsync(t.RefreshToken, ct);
        SaveTokens(fresh);
        return fresh;
    }
}
