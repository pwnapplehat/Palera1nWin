using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Palera1nWin.Core.Models;
using Palera1nWin.Core.Settings;
using Palera1nWin.Core.Util;

namespace Palera1nWin.Core.Releases;

public sealed class Palera1nReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

public sealed class Palera1nRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("published_at")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("assets")]
    public List<Palera1nReleaseAsset> Assets { get; set; } = new();

    /// <summary>
    /// Preferred Linux x86_64 payload for WSL. Prefers a bare binary when both a
    /// bare file and a <c>.tar.gz</c> exist (v2.x style). Falls back to the
    /// archive (v3.x packaging) — callers must unpack via
    /// <see cref="GitHubReleasesClient.DownloadReleaseBinaryAsync"/>.
    /// </summary>
    public Palera1nReleaseAsset? PreferredLinuxBinary
    {
        get
        {
            var linux64 = Assets
                .Where(a => a.Name.Contains("palera1n-linux-x86_64", StringComparison.OrdinalIgnoreCase))
                .ToList();

            return linux64.FirstOrDefault(a => !IsArchiveAssetName(a.Name))
                ?? linux64.FirstOrDefault()
                ?? Assets.FirstOrDefault(a =>
                    a.Name.Contains("palera1n", StringComparison.OrdinalIgnoreCase) &&
                    a.Name.Contains("linux", StringComparison.OrdinalIgnoreCase));
        }
    }

    public static bool IsArchiveAssetName(string name) =>
        name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
}

public sealed class GitHubReleasesClient : IDisposable
{
    private const string ReleasesUrl = "https://api.github.com/repos/palera1n/palera1n/releases";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _cachePath;

    public GitHubReleasesClient(HttpClient? httpClient = null, string? cachePath = null)
    {
        if (httpClient is null)
        {
            _httpClient = new HttpClient();
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        _cachePath = cachePath ?? Path.Combine(AppSettings.RuntimeDirectory, "releases-cache.json");

        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Palera1nWin", "1.0"));
        }

        if (!_httpClient.DefaultRequestHeaders.Accept.Any(h => h.MediaType == "application/vnd.github+json"))
        {
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        }
    }

    public async Task<IReadOnlyList<Palera1nRelease>> GetReleasesAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && TryReadCache(out var cached) && cached is not null)
        {
            return cached;
        }

        using var response = await _httpClient.GetAsync(ReleasesUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var releases = await JsonSerializer.DeserializeAsync<List<Palera1nRelease>>(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false) ?? new List<Palera1nRelease>();

        WriteCache(releases);
        return releases;
    }

    public async Task DownloadReleaseBinaryAsync(
        string tag,
        string destinationPath,
        IProgress<ProgressEventArgs>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var releases = await GetReleasesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var release = releases.FirstOrDefault(r =>
            string.Equals(r.TagName, tag, StringComparison.OrdinalIgnoreCase));

        if (release is null)
        {
            throw new InvalidOperationException($"Release tag not found: {tag}");
        }

        var asset = release.PreferredLinuxBinary;
        if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
        {
            throw new InvalidOperationException($"Release {tag} has no palera1n-linux-x86_64 asset.");
        }

        // Supply-chain guard: only download from GitHub's known hosts.
        if (!Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var downloadUri) ||
            (!downloadUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
             !downloadUri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) &&
             !downloadUri.Host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Refusing to download from untrusted host: {asset.BrowserDownloadUrl}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? AppSettings.RuntimeDirectory);

        var downloadToArchive = Palera1nRelease.IsArchiveAssetName(asset.Name);
        var downloadPath = downloadToArchive
            ? Path.Combine(Path.GetTempPath(), "Palera1nWin-" + Guid.NewGuid().ToString("N") + ".tar.gz")
            : destinationPath;

        progress?.Report(new ProgressEventArgs("download", $"Downloading {asset.Name}...", 0));

        try
        {
            using var response = await _httpClient.GetAsync(
                asset.BrowserDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? asset.Size;
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = File.Create(downloadPath))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    readTotal += read;

                    if (total > 0)
                    {
                        var percent = (int)(readTotal * 100 / total);
                        progress?.Report(new ProgressEventArgs("download", $"Downloading {asset.Name}...", percent));
                    }
                }
            }

            if (downloadToArchive)
            {
                progress?.Report(new ProgressEventArgs("download", $"Extracting {asset.Name}...", 95));
                ExtractLinuxBinaryFromArchive(downloadPath, asset.Name, destinationPath);
                progress?.Report(new ProgressEventArgs("download", $"Saved {destinationPath}", 100));
            }
            else
            {
                progress?.Report(new ProgressEventArgs("download", $"Saved {destinationPath}", 100));
            }
        }
        catch
        {
            // Delete partial download so a subsequent run doesn't use a truncated file.
            try { if (File.Exists(downloadPath)) File.Delete(downloadPath); }
            catch { /* best effort */ }

            if (downloadToArchive)
            {
                try { if (File.Exists(destinationPath)) File.Delete(destinationPath); }
                catch { /* best effort */ }
            }

            throw;
        }
        finally
        {
            if (downloadToArchive)
            {
                try { if (File.Exists(downloadPath)) File.Delete(downloadPath); }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// Extracts the Linux <c>palera1n</c> executable from a release archive into
    /// <paramref name="destinationPath"/>. Supports the v3 layout
    /// (<c>bin/palera1n</c> inside <c>.tar.gz</c>).
    /// </summary>
    public static void ExtractLinuxBinaryFromArchive(
        string archivePath,
        string assetName,
        string destinationPath)
    {
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("Release archive not found.", archivePath);
        }

        if (assetName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            assetName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            ExtractLinuxBinaryFromTarGz(archivePath, destinationPath);
            return;
        }

        throw new NotSupportedException(
            $"Unsupported palera1n release archive format: {assetName}. Expected .tar.gz.");
    }

    /// <summary>
    /// Scans a gzip-compressed tar for <c>bin/palera1n</c> (preferred) or any
    /// regular-file entry named <c>palera1n</c>, writes it to
    /// <paramref name="destinationPath"/>, and verifies ELF magic.
    /// </summary>
    public static void ExtractLinuxBinaryFromTarGz(string archivePath, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");

        string? stagedPath = null;
        string? chosenEntry = null;

        try
        {
            using var file = File.OpenRead(archivePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new TarReader(gzip);

            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) is not null)
            {
                if (entry.EntryType is not TarEntryType.RegularFile and not TarEntryType.V7RegularFile)
                {
                    continue;
                }

                var name = entry.Name.Replace('\\', '/').TrimStart('.', '/');
                var fileName = Path.GetFileName(name);
                if (!string.Equals(fileName, "palera1n", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isPreferred = name.Equals("bin/palera1n", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("/bin/palera1n", StringComparison.OrdinalIgnoreCase);

                // Keep the first match; replace if we later find the preferred path.
                if (stagedPath is not null && !isPreferred &&
                    chosenEntry is not null &&
                    (chosenEntry.Equals("bin/palera1n", StringComparison.OrdinalIgnoreCase) ||
                     chosenEntry.EndsWith("/bin/palera1n", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                stagedPath ??= Path.Combine(Path.GetTempPath(), "Palera1nWin-extract-" + Guid.NewGuid().ToString("N"));
                if (File.Exists(stagedPath))
                {
                    File.Delete(stagedPath);
                }

                entry.ExtractToFile(stagedPath, overwrite: true);
                chosenEntry = name;

                if (isPreferred)
                {
                    // Preferred path found — no need to scan further.
                    break;
                }
            }

            if (stagedPath is null || !File.Exists(stagedPath))
            {
                throw new InvalidOperationException(
                    "Archive did not contain a palera1n binary (expected bin/palera1n).");
            }

            AssertElfMagic(stagedPath);

            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }

            File.Move(stagedPath, destinationPath);
            stagedPath = null;
        }
        finally
        {
            if (stagedPath is not null)
            {
                try { File.Delete(stagedPath); }
                catch { /* best effort */ }
            }
        }
    }

    private static void AssertElfMagic(string path)
    {
        Span<byte> header = stackalloc byte[4];
        using (var fs = File.OpenRead(path))
        {
            var read = fs.Read(header);
            if (read < 4 || header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F')
            {
                throw new InvalidOperationException(
                    $"Extracted file is not an ELF binary (bad magic). Path: {path}");
            }
        }
    }

    public static IReadOnlyList<Palera1nRelease> ParseReleasesJson(string json)
    {
        var releases = JsonSerializer.Deserialize<List<Palera1nRelease>>(json);
        return releases ?? new List<Palera1nRelease>();
    }

    private bool TryReadCache(out IReadOnlyList<Palera1nRelease>? releases)
    {
        releases = null;
        try
        {
            if (!File.Exists(_cachePath))
            {
                return false;
            }

            var info = new FileInfo(_cachePath);
            if (DateTimeOffset.UtcNow - info.LastWriteTimeUtc > CacheDuration)
            {
                return false;
            }

            var json = File.ReadAllText(_cachePath);
            releases = ParseReleasesJson(json);
            return releases.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private void WriteCache(IReadOnlyList<Palera1nRelease> releases)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var json = JsonSerializer.Serialize(releases, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_cachePath, json);
        }
        catch
        {
            // Cache write failures are non-fatal.
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
