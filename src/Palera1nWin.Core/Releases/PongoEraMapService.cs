using System.Net.Http.Headers;
using Palera1nWin.Core.Settings;

namespace Palera1nWin.Core.Releases;

/// <summary>
/// Fetches <c>compatibility/pongo-eras.txt</c> from the Palera1nWin GitHub repo,
/// caches it locally, and merges machine-learned tag→Pongo entries from binary
/// scans so Versions badges stay accurate without an app release for every new
/// palera1n tag.
/// </summary>
public sealed class PongoEraMapService : IDisposable
{
    public const string DefaultRawUrl =
        "https://raw.githubusercontent.com/pwnapplehat/Palera1nWin/master/compatibility/pongo-eras.txt";

    private static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromHours(6);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _remoteCachePath;
    private readonly string _learnedPath;
    private readonly string _rawUrl;
    private readonly TimeSpan _cacheDuration;

    public PongoEraMapService(
        HttpClient? httpClient = null,
        string? runtimeDirectory = null,
        string? rawUrl = null,
        TimeSpan? cacheDuration = null)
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

        var root = runtimeDirectory ?? AppSettings.RuntimeDirectory;
        _remoteCachePath = Path.Combine(root, "pongo-eras-cache.txt");
        _learnedPath = Path.Combine(root, "pongo-eras-learned.txt");
        _rawUrl = string.IsNullOrWhiteSpace(rawUrl) ? DefaultRawUrl : rawUrl;
        _cacheDuration = cacheDuration ?? DefaultCacheDuration;

        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Palera1nWin", "1.0"));
        }
    }

    public string RemoteCachePath => _remoteCachePath;

    public string LearnedPath => _learnedPath;

    public string LastSource { get; private set; } = "built-in";

    /// <summary>
    /// Rebuilds <see cref="PongoEraMap.Active"/> from built-in + remote (fetch or
    /// disk cache) + locally learned entries. Never throws — network failures
    /// fall back silently so Versions refresh still works offline.
    /// </summary>
    public async Task RefreshAsync(
        bool forceRemote = false,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, string>? remote = null;
        var source = "built-in";

        if (!forceRemote && TryReadFreshCache(out var cached) && cached is not null)
        {
            remote = cached;
            source = "cache";
        }
        else
        {
            try
            {
                var fetched = await FetchRemoteAsync(cancellationToken).ConfigureAwait(false);
                if (fetched is not null)
                {
                    remote = fetched;
                    source = "remote";
                }
                else if (TryReadAnyCache(out var stale) && stale is not null)
                {
                    remote = stale;
                    source = "stale-cache";
                }
            }
            catch
            {
                if (TryReadAnyCache(out var stale) && stale is not null)
                {
                    remote = stale;
                    source = "stale-cache";
                }
            }
        }

        var learned = ReadLearned();
        PongoEraMap.Rebuild(remote, learned);
        LastSource = source;
    }

    /// <summary>
    /// Records a tag→Pongo mapping learned from a real downloaded binary so the
    /// next list refresh shows the correct badge even before the repo .txt is
    /// updated. Safe to call repeatedly.
    /// </summary>
    public void LearnFromBinary(string tag, string pongoVersion)
    {
        if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(pongoVersion))
        {
            return;
        }

        var learned = new Dictionary<string, string>(ReadLearned(), StringComparer.OrdinalIgnoreCase)
        {
            [tag.Trim()] = pongoVersion.Trim(),
        };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_learnedPath)!);
            File.WriteAllText(
                _learnedPath,
                PongoEraMap.Serialize(learned, headerComment: "Machine-learned from local binary scans."));
        }
        catch
        {
            // Non-fatal.
        }

        // Rebuild active with existing remote cache + new learned set.
        TryReadAnyCache(out var remote);
        PongoEraMap.Rebuild(remote, learned);
        if (LastSource == "built-in")
        {
            LastSource = "learned";
        }
    }

    private async Task<IReadOnlyDictionary<string, string>?> FetchRemoteAsync(
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(_rawUrl, UriKind.Absolute, out var uri) ||
            (!uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) &&
             !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        using var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = PongoEraMap.Parse(text);
        if (!parsed.HasEntries)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_remoteCachePath)!);
            File.WriteAllText(_remoteCachePath, text);
        }
        catch
        {
            // Cache write is optional.
        }

        return parsed.Eras;
    }

    private bool TryReadFreshCache(out IReadOnlyDictionary<string, string>? eras)
    {
        eras = null;
        try
        {
            if (!File.Exists(_remoteCachePath))
            {
                return false;
            }

            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(_remoteCachePath);
            if (age > _cacheDuration)
            {
                return false;
            }

            return TryReadAnyCache(out eras);
        }
        catch
        {
            return false;
        }
    }

    private bool TryReadAnyCache(out IReadOnlyDictionary<string, string>? eras)
    {
        eras = null;
        try
        {
            if (!File.Exists(_remoteCachePath))
            {
                return false;
            }

            var parsed = PongoEraMap.Parse(File.ReadAllText(_remoteCachePath));
            if (!parsed.HasEntries)
            {
                return false;
            }

            eras = parsed.Eras;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private IReadOnlyDictionary<string, string> ReadLearned()
    {
        try
        {
            if (!File.Exists(_learnedPath))
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            return PongoEraMap.Parse(File.ReadAllText(_learnedPath)).Eras;
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
