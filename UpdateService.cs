using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace TaskbarPlayer;

enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NoReleasesYet,
    Error
}

sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string TagName = "",
    Version? LatestVersion = null,
    string? DownloadUrl = null,
    string? AssetName = null,
    string? ReleasePageUrl = null);

/// <summary>
/// Checks GitHub Releases (Zfex/MicroBeat) for newer versions, streams the MicroBeat-Setup.exe
/// installer to %TEMP% with live progress reporting, and launches it for seamless self-upgrade.
/// </summary>
static class UpdateService
{
    const string RepoOwner = "Zfex";
    const string RepoName = "MicroBeat";
    const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    const string ReleasesPageFallback = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"MicroBeat/{Strings.AppVersion.Major}.{Strings.AppVersion.Minor}");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(LatestReleaseApiUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheckResult(UpdateCheckStatus.NoReleasesYet, ReleasePageUrl: ReleasesPageFallback);
            if (!resp.IsSuccessStatusCode)
                return new UpdateCheckResult(UpdateCheckStatus.Error);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "").Trim() : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? (urlProp.GetString() ?? ReleasesPageFallback) : ReleasesPageFallback;
            if (!TryParseTagVersion(tag, out var latest))
                return new UpdateCheckResult(UpdateCheckStatus.Error, ReleasePageUrl: htmlUrl);

            var current = NormalizeVersion(Strings.AppVersion);
            if (latest <= current)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, TagName: tag, LatestVersion: latest, ReleasePageUrl: htmlUrl);

            string? dlUrl = null;
            string? assetName = null;
            int bestPriority = 0;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsProp.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? "") : "";
                    string url = a.TryGetProperty("browser_download_url", out var dProp) ? (dProp.GetString() ?? "") : "";
                    if (!IsTrustedDownloadUrl(url)) continue;

                    int priority = name.Equals("MicroBeat-Setup.exe", StringComparison.OrdinalIgnoreCase) ? 3
                        : name.Equals("MicroBeat-Setup-standalone.exe", StringComparison.OrdinalIgnoreCase) ? 2
                        : name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 1
                        : 0;

                    if (priority > bestPriority)
                    {
                        bestPriority = priority;
                        dlUrl = url;
                        assetName = name;
                    }
                }
            }

            return new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                TagName: string.IsNullOrEmpty(tag) ? $"v{latest}" : tag,
                LatestVersion: latest,
                DownloadUrl: dlUrl,
                AssetName: assetName,
                ReleasePageUrl: htmlUrl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new UpdateCheckResult(UpdateCheckStatus.Error);
        }
    }

    public static async Task<bool> DownloadAndLaunchInstallerAsync(
        UpdateCheckResult info,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(info.DownloadUrl) || !IsTrustedDownloadUrl(info.DownloadUrl))
        {
            OpenUrl(info.ReleasePageUrl ?? ReleasesPageFallback);
            return true;
        }

        try
        {
            string updateDir = Path.Combine(Path.GetTempPath(), "MicroBeat-Update");
            Directory.CreateDirectory(updateDir);

            string safeName = string.IsNullOrWhiteSpace(info.AssetName) ? "MicroBeat-Setup.exe" : Path.GetFileName(info.AssetName);
            string destPath = Path.Combine(updateDir, safeName);
            string partPath = destPath + ".part";

            using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"MicroBeat/{Strings.AppVersion.Major}.{Strings.AppVersion.Minor}");
                using var resp = await dlClient.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return false;

                long total = resp.Content.Headers.ContentLength ?? -1;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var buf = new byte[65536];
                    long readTotal = 0;
                    int lastPct = -1;
                    int n;
                    while ((n = await netStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        readTotal += n;
                        if (total > 0)
                        {
                            int pct = Math.Clamp((int)(readTotal * 100 / total), 0, 100);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                progress?.Report(pct);
                            }
                        }
                    }
                }
            }

            File.Move(partPath, destPath, overwrite: true);
            progress?.Report(100);

            Process.Start(new ProcessStartInfo(destPath) { UseShellExecute = true });
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    static bool IsTrustedDownloadUrl(string url) =>
        url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("https://release-assets.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);

    static bool TryParseTagVersion(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string s = tag.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        if (!Version.TryParse(s, out var parsed)) return false;
        version = NormalizeVersion(parsed);
        return true;
    }

    static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
