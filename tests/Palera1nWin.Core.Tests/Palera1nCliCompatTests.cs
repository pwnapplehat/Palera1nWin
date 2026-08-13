using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Palera1nWin.Core.Models;
using Palera1nWin.Core.Releases;

namespace Palera1nWin.Core.Tests;

public sealed class Palera1nCliCompatTests
{
    [Theory]
    [InlineData("v2.4", Palera1nCliGeneration.LegacyV2)]
    [InlineData("v2.3", Palera1nCliGeneration.LegacyV2)]
    [InlineData("v3.0.0-beta.1", Palera1nCliGeneration.V3)]
    [InlineData("v3.0.0-beta.2", Palera1nCliGeneration.V3)]
    [InlineData("3.0.0", Palera1nCliGeneration.V3)]
    [InlineData("v3.1.0", Palera1nCliGeneration.V3)]
    [InlineData(null, Palera1nCliGeneration.LegacyV2)]
    [InlineData("", Palera1nCliGeneration.LegacyV2)]
    public void FromTag_MapsMajorVersion(string? tag, Palera1nCliGeneration expected)
    {
        Assert.Equal(expected, Palera1nCliCompat.FromTag(tag));
    }

    [Theory]
    [InlineData("palera1n 2.4", Palera1nCliGeneration.LegacyV2)]
    [InlineData("Palera1n beta 3.0.0", Palera1nCliGeneration.V3)]
    [InlineData("palera1n 3.0.0-beta.1", Palera1nCliGeneration.V3)]
    public void FromVersionString_MapsBanner(string banner, Palera1nCliGeneration expected)
    {
        Assert.Equal(expected, Palera1nCliCompat.FromVersionString(banner));
    }

    [Fact]
    public void Resolve_UsesInstalledBannerOverSelectedTag()
    {
        // Installed binary wins: selecting v3 in the UI must not remap flags until
        // that binary is actually active in WSL.
        Assert.Equal(
            Palera1nCliGeneration.LegacyV2,
            Palera1nCliCompat.Resolve("v3.0.0-beta.1", "palera1n: v2.4"));
        Assert.Equal(
            Palera1nCliGeneration.V3,
            Palera1nCliCompat.Resolve("v2.4", "Palera1n beta 3.0.0"));
    }

    [Fact]
    public void Resolve_FallsBackToSelectedTagWhenNotInstalled()
    {
        Assert.Equal(
            Palera1nCliGeneration.V3,
            Palera1nCliCompat.Resolve("v3.0.0-beta.1", null));
    }

    [Fact]
    public void BuildJailbreakArguments_V2_UsesLegacyDebugFlag()
    {
        var options = new JailbreakOptions
        {
            Rootless = true,
            DebugLogging = true,
            VerboseBoot = true,
            SafeMode = false,
        };

        var args = Palera1nCliCompat.BuildJailbreakArguments(options, Palera1nCliGeneration.LegacyV2);

        Assert.Equal(new[] { "-l", "-v", "-V" }, args);
        Assert.False(Palera1nCliCompat.SupportsDfuHelper(Palera1nCliGeneration.V3));
        Assert.True(Palera1nCliCompat.SupportsDfuHelper(Palera1nCliGeneration.LegacyV2));
    }

    [Fact]
    public void BuildJailbreakArguments_V3_AddsCliAndRemapsDebug()
    {
        var options = new JailbreakOptions
        {
            Rootless = true,
            DebugLogging = true,
            VerboseBoot = true,
            SafeMode = true,
        };

        var args = Palera1nCliCompat.BuildJailbreakArguments(options, Palera1nCliGeneration.V3);

        Assert.Equal(new[] { "--cli", "-l", "-d", "-V", "-s" }, args);
    }

    [Fact]
    public void BuildJailbreakArguments_V3_RootfulUsesDashF()
    {
        var options = new JailbreakOptions { Rootless = false, DebugLogging = false, VerboseBoot = false };
        var args = Palera1nCliCompat.BuildJailbreakArguments(options, Palera1nCliGeneration.V3);
        Assert.Equal(new[] { "--cli", "-f" }, args);
    }

    [Fact]
    public void BuildForceRevertArguments_LegacyV2_Rootless_RequiresDashL()
    {
        // The installed v2.3 CLI rejects a bare --force-revert with
        // "Please specify rootful (-f) or rootless (-l)" (confirmed at runtime),
        // contradicting the upstream docs page — the mode flag must always be sent.
        var args = Palera1nCliCompat.BuildForceRevertArguments(rootless: true, Palera1nCliGeneration.LegacyV2);
        Assert.Equal(new[] { "-l", "--force-revert" }, args);
    }

    [Fact]
    public void BuildForceRevertArguments_LegacyV2_Rootful_UsesDashF()
    {
        var args = Palera1nCliCompat.BuildForceRevertArguments(rootless: false, Palera1nCliGeneration.LegacyV2);
        Assert.Equal(new[] { "-f", "--force-revert" }, args);
    }

    [Fact]
    public void BuildForceRevertArguments_V3_AddsCli()
    {
        var rootless = Palera1nCliCompat.BuildForceRevertArguments(rootless: true, Palera1nCliGeneration.V3);
        Assert.Equal(new[] { "--cli", "-l", "--force-revert" }, rootless);

        var rootful = Palera1nCliCompat.BuildForceRevertArguments(rootless: false, Palera1nCliGeneration.V3);
        Assert.Equal(new[] { "--cli", "-f", "--force-revert" }, rootful);
    }
}

public sealed class TarGzExtractionTests
{
    [Fact]
    public void ExtractLinuxBinaryFromTarGz_FindsBinPalera1nAndValidatesElf()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Palera1nWin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var archivePath = Path.Combine(tempRoot, "palera1n-linux-x86_64.tar.gz");
        var destPath = Path.Combine(tempRoot, "palera1n-linux-x86_64");

        try
        {
            WriteFakePalera1nTarGz(archivePath);

            GitHubReleasesClient.ExtractLinuxBinaryFromTarGz(archivePath, destPath);

            Assert.True(File.Exists(destPath));
            var bytes = File.ReadAllBytes(destPath);
            Assert.Equal(0x7F, bytes[0]);
            Assert.Equal((byte)'E', bytes[1]);
            Assert.Equal((byte)'L', bytes[2]);
            Assert.Equal((byte)'F', bytes[3]);
            Assert.Contains("fake-palera1n-payload", Encoding.ASCII.GetString(bytes));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public void PreferredLinuxBinary_PrefersBareOverArchive()
    {
        var release = new Palera1nRelease
        {
            TagName = "v2.4",
            Assets =
            [
                new Palera1nReleaseAsset
                {
                    Name = "palera1n-linux-x86_64.tar.gz",
                    BrowserDownloadUrl = "https://github.com/palera1n/palera1n/releases/download/v2.4/a.tar.gz",
                    Size = 1,
                },
                new Palera1nReleaseAsset
                {
                    Name = "palera1n-linux-x86_64",
                    BrowserDownloadUrl = "https://github.com/palera1n/palera1n/releases/download/v2.4/palera1n-linux-x86_64",
                    Size = 2,
                },
            ],
        };

        Assert.Equal("palera1n-linux-x86_64", release.PreferredLinuxBinary?.Name);
    }

    [Fact]
    public void PreferredLinuxBinary_AcceptsTarGzWhenOnlyArchiveExists()
    {
        var release = new Palera1nRelease
        {
            TagName = "v3.0.0-beta.1",
            Prerelease = true,
            Assets =
            [
                new Palera1nReleaseAsset
                {
                    Name = "palera1n-linux-x86_64.tar.gz",
                    BrowserDownloadUrl = "https://github.com/palera1n/palera1n/releases/download/v3.0.0-beta.1/palera1n-linux-x86_64.tar.gz",
                    Size = 5147791,
                },
            ],
        };

        Assert.Equal("palera1n-linux-x86_64.tar.gz", release.PreferredLinuxBinary?.Name);
        Assert.True(release.Prerelease);
    }

    private static void WriteFakePalera1nTarGz(string archivePath)
    {
        // Minimal ELF-looking payload (magic + marker string).
        var payload = new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F' }
            .Concat(Encoding.ASCII.GetBytes("\0fake-palera1n-payload\0"))
            .ToArray();

        using var file = File.Create(archivePath);
        using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
        using var writer = new TarWriter(gzip);

        var entry = new PaxTarEntry(TarEntryType.RegularFile, "bin/palera1n")
        {
            DataStream = new MemoryStream(payload),
        };
        writer.WriteEntry(entry);
    }
}
