using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WinIsland.Services;

/// <summary>
/// Fetches lyrics for the current track from LRCLIB (https://lrclib.net, free,
/// no key) and publishes them as AppState.Lyrics. Synced (LRC) lyrics are
/// preferred; plain lyrics are the fallback. Results, including misses, are
/// cached on disk so a track is only looked up once.
/// </summary>
public sealed class LyricsService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(3);

    private readonly AppState _state;
    private readonly Action _notify;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CacheEntry> _memory = new();
    private CancellationTokenSource? _cts;

    private static string CacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland", "lyrics");

    public LyricsService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // LRCLIB asks clients to identify themselves.
        c.DefaultRequestHeaders.UserAgent.ParseAdd("WinIsland (https://github.com/zHeuzy2/WinIsland)");
        return c;
    }

    /// <summary>Called by MediaService when a new track appears.</summary>
    public void OnTrackChanged(MediaSnapshot track)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _state.Lyrics = new LyricsSnapshot { Key = track.ArtKey, Status = LyricsStatus.Loading };
        _notify();
        _ = LoadAsync(track.ArtKey, cts.Token);
    }

    private async Task LoadAsync(string key, CancellationToken ct)
    {
        try
        {
            // Wait a beat: skipping through tracks shouldn't fire a request per
            // track, and players publish the duration a moment after the title.
            await Task.Delay(700, ct);
            var media = _state.Media;
            if (media.ArtKey != key) return;

            var entry = await LookupAsync(media, ct);
            if (ct.IsCancellationRequested) return;
            _state.Lyrics = entry.ToSnapshot(key);
            _notify();
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && _state.Lyrics.Key == key)
            {
                _state.Lyrics = new LyricsSnapshot { Key = key, Status = LyricsStatus.NotFound };
                _notify();
            }
        }
    }

    // ---- lookup ----

    private async Task<CacheEntry> LookupAsync(MediaSnapshot media, CancellationToken ct)
    {
        var (title, artist) = CleanUp(media.Title, media.Artist);
        string cacheKey = Hash(Norm(title) + "|" + Norm(artist));

        if (_memory.TryGetValue(cacheKey, out var hit)) return hit;
        var disk = ReadDisk(cacheKey);
        if (disk != null && (disk.Found || DateTime.UtcNow - disk.SavedUtc < MissTtl))
        {
            _memory[cacheKey] = disk;
            return disk;
        }

        double dur = media.DurationSec;
        LrcRecord? rec = null;

        // Exact lookup first (LRCLIB matches the duration within ±2 s).
        if (dur > 0)
        {
            string url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(title)
                + "&artist_name=" + Uri.EscapeDataString(artist)
                + (string.IsNullOrWhiteSpace(media.Album) ? "" : "&album_name=" + Uri.EscapeDataString(media.Album))
                + "&duration=" + Math.Round(dur).ToString(CultureInfo.InvariantCulture);
            rec = await GetAsync<LrcRecord>(url, ct);
            if (rec != null && !rec.HasAny) rec = null;
        }

        // Fuzzy search: best match by title, then synced-ness, then duration.
        if (rec == null)
        {
            string url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(title)
                + (artist.Length > 0 ? "&artist_name=" + Uri.EscapeDataString(artist) : "");
            var list = await GetAsync<LrcRecord[]>(url, ct);
            rec = PickBest(list, title, dur);
        }

        var entry = new CacheEntry
        {
            SavedUtc = DateTime.UtcNow,
            Synced = rec?.syncedLyrics,
            Plain = rec?.plainLyrics,
            Instrumental = rec?.instrumental ?? false,
        };
        _memory[cacheKey] = entry;
        WriteDisk(cacheKey, entry);
        return entry;
    }

    private static LrcRecord? PickBest(LrcRecord[]? list, string title, double dur)
    {
        if (list == null || list.Length == 0) return null;
        string nt = Norm(title);
        LrcRecord? best = null;
        double bestScore = double.MinValue;
        foreach (var r in list)
        {
            if (!r.HasAny) continue;
            double diff = dur > 0 && r.duration > 0 ? Math.Abs(r.duration - dur) : 0;
            if (dur > 0 && r.duration > 0 && diff > 8) continue; // a different cut of the song
            double score = 0;
            if (Norm(r.trackName ?? "") == nt) score += 4;
            if (!string.IsNullOrWhiteSpace(r.syncedLyrics)) score += 3;
            score -= diff * 0.3;
            if (score > bestScore) { bestScore = score; best = r; }
        }
        return best;
    }

    private static async Task<T?> GetAsync<T>(string url, CancellationToken ct) where T : class
    {
        using var resp = await Http.GetAsync(url, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync<T>(s, cancellationToken: ct);
    }

    // ---- title cleanup (YouTube & co.) ----

    private static readonly Regex Noise = new(
        @"\s*[\(\[][^\)\]]*\b(official|video|audio|lyrics?|letra|visualizer|clipe|hd|4k|remaster(ed)?|live|ao vivo|mv)\b[^\)\]]*[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Feat = new(@"\s*[\(\[]?\s*\b(feat\.?|ft\.?|featuring)\s[^\)\]]*[\)\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Remaster = new(@"\s+-\s+(\d{4}\s+)?(remaster(ed)?|mono|stereo|single version|radio edit)\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static (string title, string artist) CleanUp(string title, string artist)
    {
        title = title.Trim();
        artist = artist.Trim();
        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) artist = artist[..^8];
        if (artist.EndsWith("VEVO", StringComparison.Ordinal) && artist.Length > 4) artist = artist[..^4];

        title = Noise.Replace(title, "");
        title = Remaster.Replace(title, "");
        title = Feat.Replace(title, "");

        // Video titles often read "Artist - Song" with the channel as the artist.
        int dash = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            string left = title[..dash].Trim(), right = title[(dash + 3)..].Trim();
            if (artist.Length == 0 || Norm(left).Contains(Norm(artist)) || Norm(artist).Contains(Norm(left)))
            {
                artist = left;
                title = right;
            }
        }

        // Spotify lists every artist ("A, B"); LRCLIB usually stores the first.
        int comma = artist.IndexOf(", ", StringComparison.Ordinal);
        if (comma > 0) artist = artist[..comma];
        return (title.Trim().Trim('"', '\''), artist.Trim());
    }

    private static string Norm(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    // ---- LRC parsing ----

    private static readonly Regex Stamp = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]", RegexOptions.Compiled);

    internal static LyricLine[] ParseLrc(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            var stamps = new List<double>();
            int pos = 0;
            Match m;
            // A line may carry several leading timestamps (repeated chorus).
            while ((m = Stamp.Match(line, pos)).Success && m.Index == pos)
            {
                double min = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double sec = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
                stamps.Add(min * 60 + sec);
                pos = m.Index + m.Length;
            }
            if (stamps.Count == 0) continue; // metadata ([ar:], [offset:]) or junk
            string text = line[pos..].Trim();
            foreach (var t in stamps) lines.Add(new LyricLine(t, text));
        }
        lines.Sort((a, b) => a.Time.CompareTo(b.Time));

        // Collapse runs of empty lines; drop a leading empty line.
        var result = new List<LyricLine>(lines.Count);
        foreach (var l in lines)
        {
            if (l.Text.Length == 0 && (result.Count == 0 || result[^1].Text.Length == 0)) continue;
            result.Add(l);
        }
        return result.ToArray();
    }

    // ---- cache ----

    private sealed class CacheEntry
    {
        public DateTime SavedUtc { get; set; }
        public string? Synced { get; set; }
        public string? Plain { get; set; }
        public bool Instrumental { get; set; }

        [JsonIgnore]
        public bool Found => !string.IsNullOrWhiteSpace(Synced) || !string.IsNullOrWhiteSpace(Plain);

        public LyricsSnapshot ToSnapshot(string key)
        {
            if (!string.IsNullOrWhiteSpace(Synced))
            {
                var lines = ParseLrc(Synced);
                if (lines.Length > 0)
                    return new LyricsSnapshot { Key = key, Status = LyricsStatus.Synced, Lines = lines };
            }
            if (!string.IsNullOrWhiteSpace(Plain))
            {
                var plain = Plain.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToArray();
                return new LyricsSnapshot { Key = key, Status = LyricsStatus.Plain, PlainLines = plain };
            }
            return new LyricsSnapshot { Key = key, Status = LyricsStatus.NotFound };
        }
    }

    private sealed class LrcRecord
    {
        public string? trackName { get; set; }
        public string? artistName { get; set; }
        public double duration { get; set; }
        public bool instrumental { get; set; }
        public string? plainLyrics { get; set; }
        public string? syncedLyrics { get; set; }

        [JsonIgnore]
        public bool HasAny => !string.IsNullOrWhiteSpace(syncedLyrics) || !string.IsNullOrWhiteSpace(plainLyrics);
    }

    private static string Hash(string s) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..20].ToLowerInvariant();

    private static CacheEntry? ReadDisk(string key)
    {
        try
        {
            string path = Path.Combine(CacheDir, key + ".json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private static void WriteDisk(string key, CacheEntry entry)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(Path.Combine(CacheDir, key + ".json"), JsonSerializer.Serialize(entry));
        }
        catch { /* cache is best effort */ }
    }
}
