using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaskbarPlayer;

readonly record struct LyricLine(TimeSpan Time, string Text);

sealed record LyricsResult(bool Found, bool IsSynced, IReadOnlyList<LyricLine> Lines, string TrackKey);

/// <summary>
/// Fetches time-synced (LRC) and plain lyrics from the open LRCLIB API (no API key required)
/// with in-memory LRU + persistent disk caching, [GeneratedRegex], fallback search, and cancellation support.
/// </summary>
static partial class LyricsService
{
    sealed class DiskCacheEntry
    {
        public bool IsSynced { get; set; }
        public List<DiskLyricLine> Lines { get; set; } = new();
    }

    sealed class DiskLyricLine
    {
        public long Ms { get; set; }
        public string Text { get; set; } = "";
    }

    static readonly HttpClient Http = CreateClient();
    static readonly object CacheLock = new();
    static readonly Dictionary<string, LyricsResult> Cache = new(StringComparer.Ordinal);
    static readonly LinkedList<string> CacheOrder = new();
    const int MaxCacheEntries = 64;
    const int MaxDiskCacheFiles = 200;

    static readonly string DiskCacheDir = Path.Combine(AppSettings.AppDataDir, "lyrics-cache");
    static readonly string OffsetsFilePath = Path.Combine(AppSettings.AppDataDir, "lyrics-offsets.json");
    static readonly object OffsetLock = new();
    static Dictionary<string, int>? _offsets;
    static readonly char[] ArtistSeparators = [',', ';', '&'];

    public static event Action<string>? OffsetChanged;

    [GeneratedRegex(@"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"\s*(\([^)]*(bonus|remaster|deluxe|official|video|audio|feat\.?|ft\.?|explicit|radio|edit|live|version)[^)]*\)|\[[^\]]*\])", RegexOptions.IgnoreCase)]
    private static partial Regex CleanTitleRegex();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"MicroBeat/{Strings.AppVersion.Major}.{Strings.AppVersion.Minor} (Windows Taskbar Media Player)");
        return c;
    }

    public static string BuildKey(string title, string artist) =>
        $"{title.Trim().ToLowerInvariant()}|{artist.Trim().ToLowerInvariant()}";

    public static int GetOffsetMs(string trackKey)
    {
        if (string.IsNullOrEmpty(trackKey)) return 0;
        lock (OffsetLock)
        {
            EnsureOffsetsLoadedLocked();
            return _offsets!.TryGetValue(trackKey, out int ms) ? ms : 0;
        }
    }

    public static int AdjustOffsetMs(string trackKey, int deltaMs)
    {
        if (string.IsNullOrEmpty(trackKey)) return 0;
        int next;
        string snapshot;
        lock (OffsetLock)
        {
            EnsureOffsetsLoadedLocked();
            _offsets!.TryGetValue(trackKey, out int cur);
            next = Math.Clamp(cur + deltaMs, -15000, 15000);
            if (next == 0) _offsets.Remove(trackKey);
            else _offsets[trackKey] = next;
            snapshot = JsonSerializer.Serialize(_offsets);
        }
        _ = Task.Run(() => SaveOffsetsJson(snapshot));
        OffsetChanged?.Invoke(trackKey);
        return next;
    }

    public static void ResetOffsetMs(string trackKey)
    {
        if (string.IsNullOrEmpty(trackKey)) return;
        string? snapshot = null;
        lock (OffsetLock)
        {
            EnsureOffsetsLoadedLocked();
            if (_offsets!.Remove(trackKey))
                snapshot = JsonSerializer.Serialize(_offsets);
        }
        if (snapshot != null)
        {
            _ = Task.Run(() => SaveOffsetsJson(snapshot));
            OffsetChanged?.Invoke(trackKey);
        }
    }

    public static int FindActiveLineIndex(IReadOnlyList<LyricLine> lines, TimeSpan position, int offsetMs = 0)
    {
        if (lines.Count == 0) return -1;
        var pos = position + TimeSpan.FromMilliseconds(200 + offsetMs);
        int lo = 0, hi = lines.Count - 1, active = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (lines[mid].Time <= pos)
            {
                active = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return active;
    }

    static void EnsureOffsetsLoadedLocked()
    {
        if (_offsets != null) return;
        _offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(OffsetsFilePath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(OffsetsFilePath));
                if (loaded != null)
                {
                    foreach (var kv in loaded)
                        if (kv.Value != 0) _offsets[kv.Key] = Math.Clamp(kv.Value, -15000, 15000);
                }
            }
        }
        catch { }
    }

    static void SaveOffsetsJson(string json)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.AppDataDir);
            string tmp = OffsetsFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, OffsetsFilePath, overwrite: true);
        }
        catch { }
    }

    public static bool TryGetCached(string title, string artist, out LyricsResult? result)
    {
        string key = BuildKey(title, artist);
        lock (CacheLock)
        {
            return Cache.TryGetValue(key, out result);
        }
    }

    public static async Task<LyricsResult> GetLyricsAsync(
        string title,
        string artist,
        string album,
        TimeSpan duration,
        CancellationToken ct)
    {
        string key = BuildKey(title, artist);
        if (string.IsNullOrWhiteSpace(title))
            return new LyricsResult(false, false, Array.Empty<LyricLine>(), key);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var cached))
                return cached;
        }

        // Fast persistent disk cache lookup before hitting network
        var fromDisk = await TryReadDiskCacheAsync(key, ct).ConfigureAwait(false);
        if (fromDisk != null)
        {
            PutCache(key, fromDisk);
            return fromDisk;
        }

        LyricsResult result = new(false, false, Array.Empty<LyricLine>(), key);

        try
        {
            // 1. Exact lookup via /api/get
            string cleanTitle = CleanTitle(title);
            string primaryArtist = ExtractPrimaryArtist(artist);

            var exact = await TryFetchExactAsync(title, primaryArtist, album, duration, ct).ConfigureAwait(false);
            if (exact == null && !string.Equals(cleanTitle, title, StringComparison.OrdinalIgnoreCase))
                exact = await TryFetchExactAsync(cleanTitle, primaryArtist, "", duration, ct).ConfigureAwait(false);

            // 2. Fallback fuzzy search via /api/search
            exact ??= await TrySearchAsync(cleanTitle, primaryArtist, duration, ct).ConfigureAwait(false);

            if (exact != null)
                result = ParseJsonElement(exact.Value, key);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return result; // Don't cache transient network errors
        }

        PutCache(key, result);
        if (result.Found && result.Lines.Count > 0)
            _ = Task.Run(() => WriteDiskCache(key, result));

        return result;
    }

    static string GetDiskCachePath(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string name = Convert.ToHexString(hash.AsSpan(0, 12));
        return Path.Combine(DiskCacheDir, name + ".json");
    }

    static async Task<LyricsResult?> TryReadDiskCacheAsync(string key, CancellationToken ct)
    {
        try
        {
            string path = GetDiskCachePath(key);
            if (!File.Exists(path)) return null;
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var dto = await JsonSerializer.DeserializeAsync<DiskCacheEntry>(fs, cancellationToken: ct).ConfigureAwait(false);
            if (dto == null || dto.Lines.Count == 0) return null;

            var lines = new List<LyricLine>(dto.Lines.Count);
            for (int i = 0; i < dto.Lines.Count; i++)
                lines.Add(new LyricLine(TimeSpan.FromMilliseconds(dto.Lines[i].Ms), dto.Lines[i].Text));

            return new LyricsResult(true, dto.IsSynced, lines, key);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    static void WriteDiskCache(string key, LyricsResult res)
    {
        try
        {
            Directory.CreateDirectory(DiskCacheDir);
            var dto = new DiskCacheEntry { IsSynced = res.IsSynced, Lines = new List<DiskLyricLine>(res.Lines.Count) };
            for (int i = 0; i < res.Lines.Count; i++)
                dto.Lines.Add(new DiskLyricLine { Ms = (long)res.Lines[i].Time.TotalMilliseconds, Text = res.Lines[i].Text });

            string path = GetDiskCachePath(key);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto));
            File.Move(tmp, path, overwrite: true);

            // Lightweight cap on disk cache files
            var files = Directory.GetFiles(DiskCacheDir, "*.json");
            if (files.Length > MaxDiskCacheFiles)
            {
                Array.Sort(files, (a, b) => File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b)));
                int removeCount = files.Length - MaxDiskCacheFiles + 16;
                for (int i = 0; i < removeCount && i < files.Length; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                }
            }
        }
        catch { }
    }

    static async Task<JsonElement?> TryFetchExactAsync(string title, string artist, string album, TimeSpan duration, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(artist)) return null;

        string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
        if (!string.IsNullOrWhiteSpace(album))
            url += $"&album_name={Uri.EscapeDataString(album)}";
        if (duration.TotalSeconds >= 10)
            url += $"&duration={(int)Math.Round(duration.TotalSeconds)}";

        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    static async Task<JsonElement?> TrySearchAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        string q = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}";

        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        JsonElement? bestSynced = null;
        double bestSyncedDiff = double.MaxValue;
        JsonElement? bestPlain = null;
        double bestPlainDiff = double.MaxValue;
        double targetSec = duration.TotalSeconds;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            bool hasSynced = item.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sProp.GetString());
            bool hasPlain = item.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pProp.GetString());
            if (!hasSynced && !hasPlain) continue;

            double diff = 0;
            if (targetSec >= 10 && item.TryGetProperty("duration", out var dProp) && dProp.TryGetDouble(out double dSec))
                diff = Math.Abs(dSec - targetSec);

            if (hasSynced && diff < bestSyncedDiff)
            {
                bestSyncedDiff = diff;
                bestSynced = item.Clone();
            }
            else if (hasPlain && diff < bestPlainDiff)
            {
                bestPlainDiff = diff;
                bestPlain = item.Clone();
            }
        }

        return bestSynced ?? bestPlain;
    }

    static LyricsResult ParseJsonElement(JsonElement el, string key)
    {
        if (el.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String)
        {
            string? lrc = sProp.GetString();
            if (!string.IsNullOrWhiteSpace(lrc))
            {
                var lines = ParseLrc(lrc);
                if (lines.Count > 0)
                    return new LyricsResult(true, true, lines, key);
            }
        }

        if (el.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String)
        {
            string? plain = pProp.GetString();
            if (!string.IsNullOrWhiteSpace(plain))
            {
                var rawLines = plain.Split('\n');
                var lines = new List<LyricLine>(rawLines.Length);
                for (int i = 0; i < rawLines.Length; i++)
                {
                    string trimmed = rawLines[i].Trim();
                    if (trimmed.Length > 0)
                        lines.Add(new LyricLine(TimeSpan.Zero, trimmed));
                }
                if (lines.Count > 0)
                    return new LyricsResult(true, false, lines, key);
            }
        }

        return new LyricsResult(false, false, Array.Empty<LyricLine>(), key);
    }

    static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        var tsRegex = TimestampRegex();
        foreach (string rawLine in lrc.Split('\n'))
        {
            var matches = tsRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = tsRegex.Replace(rawLine, "").Trim();
            if (text.Length == 0) text = "♪";

            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min)) continue;
                if (!int.TryParse(m.Groups[2].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec)) continue;
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].ValueSpan;
                    if (frac.Length == 1) ms = int.Parse(frac, CultureInfo.InvariantCulture) * 100;
                    else if (frac.Length == 2) ms = int.Parse(frac, CultureInfo.InvariantCulture) * 10;
                    else ms = int.Parse(frac[..3], CultureInfo.InvariantCulture);
                }
                result.Add(new LyricLine(new TimeSpan(0, 0, min, sec, ms), text));
            }
        }

        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }

    static string CleanTitle(string title)
    {
        string cleaned = CleanTitleRegex().Replace(title, "").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? title.Trim() : cleaned;
    }

    static string ExtractPrimaryArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return "";
        int sep = artist.IndexOfAny(ArtistSeparators);
        string first = sep > 0 ? artist[..sep] : artist;
        int feat = first.IndexOf(" feat", StringComparison.OrdinalIgnoreCase);
        if (feat > 0) first = first[..feat];
        return first.Trim();
    }

    static void PutCache(string key, LyricsResult value)
    {
        lock (CacheLock)
        {
            if (Cache.ContainsKey(key))
            {
                Cache[key] = value;
                return;
            }
            if (CacheOrder.Count >= MaxCacheEntries && CacheOrder.First != null)
            {
                Cache.Remove(CacheOrder.First.Value);
                CacheOrder.RemoveFirst();
            }
            Cache[key] = value;
            CacheOrder.AddLast(key);
        }
    }
}
