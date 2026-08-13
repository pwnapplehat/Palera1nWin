using Palera1nWin.Core.Releases;

namespace Palera1nWin.Core.Tests;

public sealed class PongoEraMapTests
{
    public PongoEraMapTests()
    {
        PongoEraMap.ResetToBuiltIn();
    }

    [Fact]
    public void Parse_ReadsTagEqualsVersionAndIgnoresComments()
    {
        var text = """
            # comment
            format=1

            v2.4=2.6.3
            v9.9.9-future=2.7.0
            """;

        var parsed = PongoEraMap.Parse(text);

        Assert.True(parsed.Succeeded);
        Assert.Equal("2.6.3", parsed.Eras["v2.4"]);
        Assert.Equal("2.7.0", parsed.Eras["v9.9.9-future"]);
    }

    [Fact]
    public void Parse_ReportsBadLinesButKeepsValidEntries()
    {
        var parsed = PongoEraMap.Parse("""
            v2.4=2.6.3
            not-a-mapping
            v2.3=2.6
            """);

        Assert.False(parsed.Succeeded);
        Assert.Equal(2, parsed.Errors.Count);
        Assert.Equal("2.6.3", parsed.Eras["v2.4"]);
    }

    [Fact]
    public void Rebuild_RemoteOverlaysBuiltIn_LearnedOverlaysRemote()
    {
        PongoEraMap.Rebuild(
            remoteOrCache: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["v9.0.0"] = "2.6.3",
                ["v2.3"] = "2.6.9", // should not happen in prod; proves overlay order
            },
            learned: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["v9.0.0"] = "2.7.1",
            });

        Assert.True(PongoEraMap.TryGet("v2.4", out var builtInStillPresent));
        Assert.Equal("2.6.3", builtInStillPresent);
        Assert.True(PongoEraMap.TryGet("v2.3", out var fromRemote));
        Assert.Equal("2.6.9", fromRemote);
        Assert.True(PongoEraMap.TryGet("v9.0.0", out var fromLearned));
        Assert.Equal("2.7.1", fromLearned);
    }

    [Fact]
    public void CheckTag_UsesActiveMapIncludingRemoteOnlyTags()
    {
        PongoEraMap.Rebuild(
            remoteOrCache: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["v99.0.0-remote"] = "2.6.3",
            },
            learned: null);

        var result = PongoCompatibility.CheckTag("v99.0.0-remote", "2.6.3");

        Assert.Equal(PongoCompatibilityLevel.Compatible, result.Level);
        Assert.Equal("2.6.3", result.DetectedVersion);
    }

    [Fact]
    public void RepoTxtFile_ParsesAndContainsCurrentReleases()
    {
        var repoRoot = FindRepoRoot();
        var path = Path.Combine(repoRoot, "compatibility", "pongo-eras.txt");
        Assert.True(File.Exists(path), $"Missing {path}");

        var parsed = PongoEraMap.Parse(File.ReadAllText(path));
        Assert.True(parsed.HasEntries);
        Assert.Empty(parsed.Errors);
        Assert.Equal("2.6.3", parsed.Eras["v2.4"]);
        Assert.Equal("2.6.3", parsed.Eras["v3.0.0-beta.1"]);
        Assert.Equal("2.6.3", parsed.Eras["v3.0.0-beta.2"]);
    }

    [Fact]
    public void Service_LearnFromBinary_PersistsAndAffectsCheckTag()
    {
        var temp = Path.Combine(Path.GetTempPath(), "Palera1nWin-era-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var service = new PongoEraMapService(runtimeDirectory: temp, cacheDuration: TimeSpan.FromHours(1));
            PongoEraMap.ResetToBuiltIn();

            Assert.Equal(PongoCompatibilityLevel.Unknown,
                PongoCompatibility.CheckTag("v88.0.0-learned", "2.6.3").Level);

            service.LearnFromBinary("v88.0.0-learned", "2.6.3");

            Assert.True(File.Exists(service.LearnedPath));
            Assert.Equal(PongoCompatibilityLevel.Compatible,
                PongoCompatibility.CheckTag("v88.0.0-learned", "2.6.3").Level);
        }
        finally
        {
            PongoEraMap.ResetToBuiltIn();
            try { Directory.Delete(temp, recursive: true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Service_Refresh_UsesDiskCacheWhenRemoteUnavailable()
    {
        var temp = Path.Combine(Path.GetTempPath(), "Palera1nWin-era-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var cachePath = Path.Combine(temp, "pongo-eras-cache.txt");
            File.WriteAllText(cachePath, """
                # cached
                v77.0.0-cached=2.6.3
                """);

            using var service = new PongoEraMapService(
                runtimeDirectory: temp,
                rawUrl: "https://raw.githubusercontent.com/pwnapplehat/Palera1nWin/master/compatibility/does-not-exist-404.txt",
                cacheDuration: TimeSpan.FromHours(1));

            // Force path: fresh cache should be used without needing a successful remote.
            await service.RefreshAsync(forceRemote: false);

            Assert.Equal(PongoCompatibilityLevel.Compatible,
                PongoCompatibility.CheckTag("v77.0.0-cached", "2.6.3").Level);
            Assert.Contains(service.LastSource, new[] { "cache", "stale-cache", "remote", "built-in" });
        }
        finally
        {
            PongoEraMap.ResetToBuiltIn();
            try { Directory.Delete(temp, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "compatibility", "pongo-eras.txt")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        // Test host typically: <repo>/tests/.../bin/Debug/netX/
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    }
}
