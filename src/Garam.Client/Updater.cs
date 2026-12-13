// Auto-update from GitHub releases.
//
// At startup the UI asks Check whether the repository has a newer release. Download fetches
// the release's installer, verifies the SHA-256 GitHub publishes for the asset, and the caller
// records the changelog in the config so the new build can show it, then starts the installer
// in passive mode. The installer closes this process and starts the new version (/P /R).

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Garam.Client;

public sealed record UpdateCommit(string Sha, string Message, string Author);

public sealed record UpdateInfo(
    string Version,
    string CurrentVersion,
    string Tag,
    string Name,
    string? PublishedAt,
    long Size,
    string AssetName,
    IReadOnlyList<UpdateCommit> Commits,
    string Notes);

/// <summary>Saved before the installer starts, shown by the updated build once.</summary>
public sealed record PendingUpdate(string Version, string Name, string Notes, IReadOnlyList<UpdateCommit> Commits);

public sealed record AvailableUpdate(UpdateInfo Info, string DownloadUrl, string Sha256, long ExpectedSize)
{
    public PendingUpdate Pending() => new(Info.Version, Info.Name, Info.Notes, Info.Commits);
}

public static partial class Updater
{
    private const string Repo = "dontlookgit/garam-client";
    private const string Api = "https://api.github.com";
    private const string DownloadPrefix = "https://github.com/dontlookgit/garam-client/releases/download/";
    private static readonly string[] InstallerArgs = ["/P", "/R"];

    private static readonly Lazy<HttpClient> Client = new(() =>
    {
        var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"garam-client/{AppInfo.Version}");
        return http;
    });

    /// <summary>Looks for a stable release newer than <paramref name="current"/>.</summary>
    public static async Task<AvailableUpdate?> Check(SemVer current)
    {
        var release = await GetJson($"{Api}/repos/{Repo}/releases/latest");
        var tag = J.Str(release, "tag_name") ?? throw new AppException("the latest GitHub release has no tag");
        var version = ParseTag(tag);
        if (version.CompareTo(current) <= 0) return null;

        var assets = (release?["assets"] as JsonArray ?? []).OfType<JsonNode>().ToList();
        var asset = PickInstaller(assets) ?? throw new AppException($"the {tag} release has no Windows installer");
        var assetName = AssetName(asset);
        var downloadUrl = J.Str(asset, "browser_download_url") ?? "";
        if (!downloadUrl.StartsWith(DownloadPrefix, StringComparison.Ordinal))
            throw new AppException($"the {tag} release's installer is not hosted on GitHub");
        var expectedSize = J.Long(asset, "size") ?? 0;

        // GitHub stores a sha256 digest for uploaded assets; older releases may only have the SHA256SUMS file.
        var sha256 = ParseSha256(J.Str(asset, "digest")) ?? await ChecksumFromSums(assets, assetName)
            ?? throw new AppException($"the {tag} release does not publish a SHA-256 checksum for {assetName}");

        var name = J.Str(release, "name") ?? tag;
        var notes = ServerApi.Truncate(J.Str(release, "body") ?? "", 20_000);
        var publishedAt = J.Str(release, "published_at");
        // A release is still offered if the compare endpoint fails.
        IReadOnlyList<UpdateCommit> commits;
        try
        {
            commits = await FetchCommits(current, tag);
        }
        catch (Exception error)
        {
            Debug.WriteLine($"update changelog: {error.Message}");
            commits = [];
        }

        return new AvailableUpdate(
            new UpdateInfo(version.ToString(), current.ToString(), tag, name, publishedAt, expectedSize, assetName, commits, notes),
            downloadUrl, sha256, expectedSize);
    }

    /// <summary>Downloads the installer to the temp folder and verifies its checksum.</summary>
    public static async Task<string> Download(AvailableUpdate update, Progress progress)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, update.DownloadUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        HttpResponseMessage response;
        try
        {
            response = await Client.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            throw new AppException($"download {update.Info.AssetName}: {error.Message}", error);
        }
        using var _ = response;
        if (!response.IsSuccessStatusCode)
            throw new AppException($"GitHub returned {(int)response.StatusCode} {response.ReasonPhrase} for the installer download");
        var total = response.Content.Headers.ContentLength ?? update.ExpectedSize;

        var dir = Path.Combine(Path.GetTempPath(), "garam-client-update");
        Directory.CreateDirectory(dir);
        var fileName = SafeFileName(update.Info.AssetName);
        var target = Path.Combine(dir, fileName);
        var part = target + ".part";
        ServerApi.TryDelete(part);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        var lastEmit = Stopwatch.StartNew();
        try
        {
            await using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            await using var body = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[256 * 1024];
            int read;
            while ((read = await body.ReadAsync(buffer, cts.Token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                hash.AppendData(buffer, 0, read);
                done += read;
                if (lastEmit.ElapsedMilliseconds >= 100 || (total > 0 && done >= total))
                {
                    progress(done, Math.Max(total, done));
                    lastEmit.Restart();
                }
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            ServerApi.TryDelete(part);
            throw new AppException($"read the installer download: {error.Message}", error);
        }

        if (update.ExpectedSize > 0 && done != update.ExpectedSize)
        {
            ServerApi.TryDelete(part);
            throw new AppException($"the installer download is {done} bytes, expected {update.ExpectedSize}");
        }
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!actual.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            ServerApi.TryDelete(part);
            throw new AppException("the installer download failed its SHA-256 check");
        }

        progress(done, Math.Max(total, done));
        ServerApi.TryDelete(target);
        File.Move(part, target);
        return target;
    }

    /// <summary>Runs the installer without questions and restarts Garam afterwards.</summary>
    public static void LaunchInstaller(string path)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (var arg in InstallerArgs) start.ArgumentList.Add(arg);
        try
        {
            Process.Start(start)?.Dispose();
        }
        catch (Exception error)
        {
            throw new AppException($"start the installer at {path}: {error.Message}", error);
        }
    }

    private static async Task<JsonNode?> GetJson(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        HttpResponseMessage response;
        try
        {
            response = await Client.Value.SendAsync(request, cts.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            throw new AppException($"GET {url}: {error.Message}", error);
        }
        using var _ = response;
        if (!response.IsSuccessStatusCode)
        {
            var rateLimited = response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0";
            if (rateLimited) throw new AppException("GitHub's API rate limit was reached; try again in a little while");
            var body = "";
            try { body = await response.Content.ReadAsStringAsync(cts.Token); } catch { }
            throw new AppException($"GitHub returned {(int)response.StatusCode} {response.ReasonPhrase}: {ServerApi.Truncate(body, 300)}");
        }
        try
        {
            return await response.Content.ReadFromJsonAsync<JsonNode>(cts.Token);
        }
        catch (Exception error)
        {
            throw new AppException($"read GitHub's response: {error.Message}", error);
        }
    }

    private static async Task<IReadOnlyList<UpdateCommit>> FetchCommits(SemVer current, string tag)
    {
        // Released tags normally have a v prefix, but a hand-made tag may not.
        Exception? last = null;
        foreach (var start in new[] { $"v{current}", current.ToString() })
        {
            try
            {
                return ParseCommits(await GetJson($"{Api}/repos/{Repo}/compare/{start}...{tag}"));
            }
            catch (AppException error)
            {
                last = error;
            }
        }
        throw last!;
    }

    internal static List<UpdateCommit> ParseCommits(JsonNode? compare)
    {
        if (compare?["commits"] is not JsonArray commits) return [];
        return commits
            .Reverse()
            .Take(100)
            .Select(commit =>
            {
                var message = J.Str(commit?["commit"], "message") ?? "";
                var subject = message.Split('\n')[0].Trim();
                var author = J.Str(commit?["author"], "login")
                             ?? J.Str(commit?["commit"]?["author"], "name")
                             ?? "unknown";
                return new UpdateCommit(J.Str(commit, "sha") ?? "", ServerApi.Truncate(subject, 300), author);
            })
            .ToList();
    }

    private static async Task<string?> ChecksumFromSums(List<JsonNode> assets, string installer)
    {
        var sums = assets.FirstOrDefault(a => AssetName(a).Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        var url = J.Str(sums, "browser_download_url");
        if (url is null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) return null;
        string text;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            text = await Client.Value.GetStringAsync(url, cts.Token);
        }
        catch
        {
            return null;
        }
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].TrimStart('*') == installer) return ParseSha256(parts[0]);
        }
        return null;
    }

    internal static SemVer ParseTag(string tag)
    {
        tag = tag.Trim();
        var version = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        return SemVer.TryParse(version, out var parsed)
            ? parsed
            : throw new AppException($"GitHub release tag \"{tag}\" is not a version");
    }

    internal static string? ParseSha256(string? value)
    {
        if (value is null) return null;
        value = value.Trim();
        var hash = value.StartsWith("sha256:", StringComparison.Ordinal) ? value["sha256:".Length..] : value;
        return hash.Length == 64 && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : null;
    }

    private static string AssetName(JsonNode? asset) => J.Str(asset, "name") ?? "";

    internal static JsonNode? PickInstaller(IEnumerable<JsonNode> assets) =>
        assets
            .Where(asset =>
            {
                var name = AssetName(asset).ToLowerInvariant();
                return name.EndsWith(".exe", StringComparison.Ordinal) && name.Contains("setup") && !name.Contains("arm64");
            })
            .OrderBy(asset =>
            {
                var name = AssetName(asset).ToLowerInvariant();
                return !name.Contains("x64") && !name.Contains("x86_64");
            })
            .FirstOrDefault();

    internal static string SafeFileName(string name)
    {
        var cleaned = string.Concat(Path.GetFileName(name).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        return cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !cleaned.StartsWith('.')
            ? cleaned
            : "Garam-update-setup.exe";
    }
}

/// <summary>A semantic version (major.minor.patch[-pre][+build]), as release tags use.</summary>
public sealed partial record SemVer(int Major, int Minor, int Patch, string Pre = "") : IComparable<SemVer>
{
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex Pattern();

    public static bool TryParse(string text, out SemVer version)
    {
        version = null!;
        var match = Pattern().Match(text);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out var major)
            || !int.TryParse(match.Groups[2].Value, out var minor)
            || !int.TryParse(match.Groups[3].Value, out var patch))
            return false;
        version = new SemVer(major, minor, patch, match.Groups[4].Value);
        return true;
    }

    public int CompareTo(SemVer? other)
    {
        if (other is null) return 1;
        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0) return core;
        // A pre-release sorts before its release.
        if (Pre.Length == 0 || other.Pre.Length == 0) return (Pre.Length == 0).CompareTo(other.Pre.Length == 0);
        var mine = Pre.Split('.');
        var theirs = other.Pre.Split('.');
        for (var i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
        {
            var aNum = long.TryParse(mine[i], out var a);
            var bNum = long.TryParse(theirs[i], out var b);
            var c = (aNum, bNum) switch
            {
                (true, true) => a.CompareTo(b),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(mine[i], theirs[i]),
            };
            if (c != 0) return c;
        }
        return mine.Length.CompareTo(theirs.Length);
    }

    public override string ToString() => Pre.Length == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Pre}";
}
