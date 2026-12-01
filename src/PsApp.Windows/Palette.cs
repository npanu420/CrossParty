using System.Windows.Media;

namespace PsApp.Windows;

/// <summary>Colors, initials and small visual helpers shared across the UI.</summary>
public static class Palette
{
    public static readonly Brush Online = Freeze(Color.FromRgb(0x3F, 0xC4, 0x6A));
    public static readonly Brush Offline = Freeze(Color.FromRgb(0x4B, 0x54, 0x68));
    public static readonly Brush Live = Freeze(Color.FromRgb(0xFF, 0x6B, 0x5E));
    public static readonly Brush Accent = Freeze(Color.FromRgb(0x2F, 0x6F, 0xEE));
    public static readonly Brush AccentDim = Freeze(Color.FromArgb(0x55, 0x2F, 0x6F, 0xEE));

    // (background, foreground) pairs for initials avatars.
    private static readonly (Color Bg, Color Fg)[] AvatarPairs =
    [
        (Color.FromRgb(0x14, 0x42, 0x5A), Color.FromRgb(0xBD, 0xE8, 0xFF)),
        (Color.FromRgb(0x4A, 0x2A, 0x1E), Color.FromRgb(0xFF, 0xD2, 0xBF)),
        (Color.FromRgb(0x1F, 0x3B, 0x2C), Color.FromRgb(0xBD, 0xF2, 0xD4)),
        (Color.FromRgb(0x3A, 0x2A, 0x45), Color.FromRgb(0xE9, 0xCC, 0xFF)),
        (Color.FromRgb(0x3B, 0x2F, 0x6B), Color.FromRgb(0xD9, 0xCC, 0xFF)),
        (Color.FromRgb(0x4A, 0x3A, 0x14), Color.FromRgb(0xFF, 0xE8, 0xA8)),
    ];

    public static Brush AvatarBackground(string seed) => Freeze(PairFor(seed).Bg);
    public static Brush AvatarForeground(string seed) => Freeze(PairFor(seed).Fg);

    private static (Color Bg, Color Fg) PairFor(string seed)
    {
        var hash = 0;
        foreach (var c in seed) hash = hash * 31 + c;
        var idx = Math.Abs(hash) % AvatarPairs.Length;
        return AvatarPairs[idx];
    }

    public static string Initials(string onlineId)
    {
        if (string.IsNullOrWhiteSpace(onlineId)) return "?";
        var letters = onlineId.Where(char.IsLetterOrDigit).ToArray();
        if (letters.Length == 0) return "?";
        return letters.Length == 1
            ? letters[0].ToString().ToUpperInvariant()
            : (letters[0].ToString() + letters[1]).ToUpperInvariant();
    }

    /// <summary>Extracts the city code from the signaling host name (e.g. "...-fraa-...") to show it
    /// instead of the raw hostname. The list is partial and only covers hostnames seen in traffic captures;
    /// unknown codes are shown as is.</summary>
    private static readonly Dictionary<string, string> CityCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fraa"] = "Francoforte", ["fra"] = "Francoforte",
        ["lhr"] = "Londra", ["lon"] = "Londra",
        ["ams"] = "Amsterdam",
        ["cdg"] = "Parigi", ["par"] = "Parigi",
        ["mxp"] = "Milano", ["mil"] = "Milano",
        ["mad"] = "Madrid",
        ["dub"] = "Dublino",
        ["waw"] = "Varsavia",
        ["arn"] = "Stoccolma", ["sto"] = "Stoccolma",
        ["iad"] = "Virginia (USA)",
        ["sea"] = "Seattle (USA)",
        ["nrt"] = "Tokyo",
    };

    public static string ServerLabel(string? host)
    {
        if (string.IsNullOrEmpty(host)) return "?";
        var parts = host.Split('.', '-');
        foreach (var p in parts)
            if (CityCodes.TryGetValue(p, out var city)) return city;
        return host.Split('.')[0];
    }

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
