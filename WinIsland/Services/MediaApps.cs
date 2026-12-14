namespace WinIsland.Services;

/// <summary>
/// Which apps may drive the island's media (Settings › Media apps). Apps are
/// identified by their media-session AppUserModelId. Choices the user made are
/// stored in AppSettings.MediaApps; apps never configured default to on when
/// they look like a music player and off otherwise (browsers, video players…).
/// </summary>
public static class MediaApps
{
    private static readonly string[] MusicHints =
    {
        "spotify", "applemusic", "apple music", "itunes", "deezer", "tidal", "amazonmusic", "amazon music",
        "zunemusic", "youtube-music", "youtubemusic", "ytmdesktop", "soundcloud", "qobuz", "pandora",
        "foobar2000", "musicbee", "aimp", "winamp", "mediamonkey", "plexamp", "cider", "tauon",
        "strawberry", "clementine", "audacious", "resonance", "dopamine", "music",
    };

    // AUMIDs of browsers (Firefox registers a hash instead of a name).
    private static readonly (string hint, string name)[] Browsers =
    {
        ("308046b0af4a39cb", "Firefox"), ("firefox", "Firefox"), ("chrome", "Google Chrome"),
        ("msedge", "Microsoft Edge"), ("opera", "Opera"), ("brave", "Brave"), ("vivaldi", "Vivaldi"),
        ("arc", "Arc"), ("zen", "Zen"),
    };

    public static bool IsBrowser(string aumid) => BrowserName(aumid) != null;

    private static string? BrowserName(string aumid)
    {
        string id = Key(aumid);
        foreach (var (hint, name) in Browsers)
            if (id == hint || id.StartsWith(hint + ".", StringComparison.Ordinal) || id.StartsWith(hint + "!", StringComparison.Ordinal)
                || id.Contains("\\" + hint + ".exe", StringComparison.Ordinal) || (hint.Length > 6 && id.Contains(hint, StringComparison.Ordinal)))
                return name;
        return null;
    }

    /// <summary>Default for an app the user hasn't configured: on for music players only.</summary>
    public static bool DefaultAllowed(string aumid)
    {
        if (IsBrowser(aumid)) return false;
        string id = Key(aumid);
        return MusicHints.Any(h => id.Contains(h, StringComparison.Ordinal));
    }

    public static bool IsAllowed(AppSettings s, string aumid) =>
        s.MediaApps.TryGetValue(Key(aumid), out bool on) ? on : DefaultAllowed(aumid);

    public static string Key(string aumid) => aumid.Trim().ToLowerInvariant();

    /// <summary>"Spotify.exe" → "Spotify", "SpotifyAB.SpotifyMusic_…!Spotify" → "Spotify", "MSEdge" → "Microsoft Edge".</summary>
    public static string DisplayName(string aumid)
    {
        if (BrowserName(aumid) is { } b) return b;
        string id = aumid.Trim();
        int bang = id.IndexOf('!');
        if (bang >= 0)
        {
            // Packaged app: the part after '!' is the app id ("App" is too generic: use the package name).
            string app = id[(bang + 1)..];
            string family = id[..bang];
            int us = family.IndexOf('_');
            if (us > 0) family = family[..us];
            if (app.Length > 0 && !app.Equals("App", StringComparison.OrdinalIgnoreCase)) id = app;
            else id = family.Contains('.') ? family[(family.LastIndexOf('.') + 1)..] : family;
        }
        id = Path.GetFileName(id);
        if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) id = id[..^4];
        else if (id.Contains('.')) id = id[(id.LastIndexOf('.') + 1)..]; // "Microsoft.ZuneMusic" -> "ZuneMusic"
        if (id.Equals("ZuneMusic", StringComparison.OrdinalIgnoreCase)) return "Media Player";
        if (id.Length > 0 && char.IsLower(id[0])) id = char.ToUpperInvariant(id[0]) + id[1..];
        return id.Length == 0 ? aumid : id;
    }
}
