using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Palera1nWin.Core.Tests;

public sealed partial class ReleasePackagingTests
{
    private const string ExpectedLauncherSha256 =
        "E7E83B578242651263CC69D89B200772E628EDCE4231DB9DFD446AF26025E6D1";

    [Fact]
    public void TrackedLauncher_ContainsFastPathAndHasPinnedNormalizedHash()
    {
        var repoRoot = FindRepoRoot();
        var launcherPath = Path.Combine(
            repoRoot,
            "vendor",
            "palera1n-windows",
            "windows",
            "palera1n.ps1");
        Assert.True(File.Exists(launcherPath), $"Missing {launcherPath}");

        var launcher = File.ReadAllText(launcherPath)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        Assert.Contains("$dev.Pid -ieq '4141'", launcher, StringComparison.Ordinal);
        Assert.Contains("ConvertTo-NativeProcessArgument", launcher, StringComparison.Ordinal);

        var hash = Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(launcher)));
        Assert.Equal(ExpectedLauncherSha256, hash);
    }

    [Fact]
    public void ToolchainManifest_HasUniqueWellFormedEntries()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(
            repoRoot,
            "vendor",
            "palera1n-windows",
            "toolchain-manifest.sha256");
        Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");

        var entries = File.ReadLines(manifestPath)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => ManifestEntryRegex().Match(line))
            .ToList();

        Assert.Equal(17, entries.Count);
        Assert.All(entries, match => Assert.True(match.Success, $"Invalid manifest line: {match.Value}"));

        var paths = entries.Select(match => match.Groups[1].Value).ToList();
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void BundleScript_UsesPinnedManifestAndTrackedLauncher()
    {
        var repoRoot = FindRepoRoot();
        var bundleScript = File.ReadAllText(Path.Combine(repoRoot, "tools", "bundle-release.ps1"));

        Assert.Contains("toolchain-manifest.sha256", bundleScript, StringComparison.Ordinal);
        Assert.Contains(
            "vendor\\palera1n-windows\\windows\\palera1n.ps1",
            bundleScript,
            StringComparison.Ordinal);
        Assert.Contains("Get-FileHash $s -Algorithm SHA256", bundleScript, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Palera1nWin.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Palera1nWin repository root.");
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}\\s{2}(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ManifestEntryRegex();
}
