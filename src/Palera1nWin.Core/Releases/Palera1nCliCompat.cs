using System.Text.RegularExpressions;
using Palera1nWin.Core.Models;

namespace Palera1nWin.Core.Releases;

/// <summary>
/// palera1n CLI generations differ enough that the same short flags are not portable.
///
/// Legacy V2 (through v2.4): <c>-v</c> = debug logging, <c>-D</c> = DFU helper,
/// Linux stays CLI by default.
///
/// V3 (v3.0.0-beta.1+): rewritten CLI — Linux defaults to TUI (needs <c>--cli</c>),
/// <c>-v</c> = version, debug is <c>-d</c>, and <c>-D</c>/<c>--dfuhelper</c> were removed
/// (DFU guidance lives in the TUI/GUI only). Verified against the published
/// v3.0.0-beta.1 Linux binary help text on 2026-08-02.
/// </summary>
public enum Palera1nCliGeneration
{
    LegacyV2,
    V3,
}

public static partial class Palera1nCliCompat
{
    /// <summary>
    /// Resolves the CLI generation from a release tag (e.g. "v3.0.0-beta.1", "v2.4").
    /// Unknown / empty tags default to <see cref="Palera1nCliGeneration.LegacyV2"/>
    /// so the bundled toolchain keeps working.
    /// </summary>
    public static Palera1nCliGeneration FromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return Palera1nCliGeneration.LegacyV2;
        }

        var trimmed = tag.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var majorToken = trimmed.Split(['.', '-', '_'], 2)[0];
        return int.TryParse(majorToken, out var major) && major >= 3
            ? Palera1nCliGeneration.V3
            : Palera1nCliGeneration.LegacyV2;
    }

    /// <summary>
    /// Resolves generation from a <c>palera1n --version</c> / banner string
    /// (e.g. "palera1n 2.4", "Palera1n beta 3.0.0").
    /// </summary>
    public static Palera1nCliGeneration FromVersionString(string? versionBanner)
    {
        if (string.IsNullOrWhiteSpace(versionBanner))
        {
            return Palera1nCliGeneration.LegacyV2;
        }

        var match = VersionNumberRegex().Match(versionBanner);
        if (!match.Success)
        {
            return Palera1nCliGeneration.LegacyV2;
        }

        return int.TryParse(match.Groups[1].Value, out var major) && major >= 3
            ? Palera1nCliGeneration.V3
            : Palera1nCliGeneration.LegacyV2;
    }

    /// <summary>
    /// Prefer the installed binary's banner when available (what actually runs in
    /// WSL); otherwise the Versions-tab selected tag.
    /// </summary>
    public static Palera1nCliGeneration Resolve(
        string? selectedReleaseTag,
        string? installedVersionBanner)
    {
        if (!string.IsNullOrWhiteSpace(installedVersionBanner))
        {
            return FromVersionString(installedVersionBanner);
        }

        return FromTag(selectedReleaseTag);
    }

    public static bool SupportsDfuHelper(Palera1nCliGeneration generation) =>
        generation == Palera1nCliGeneration.LegacyV2;

    /// <summary>
    /// Builds the palera1n argv for the hybrid jailbreak payload stage (not DFU helper).
    /// </summary>
    public static IReadOnlyList<string> BuildJailbreakArguments(
        JailbreakOptions options,
        Palera1nCliGeneration generation)
    {
        var args = new List<string>(8);

        if (generation == Palera1nCliGeneration.V3)
        {
            // Linux v3 defaults to TUI; without this the non-interactive WSL path hangs.
            args.Add("--cli");
        }

        args.Add(options.Rootless ? "-l" : "-f");

        if (options.DebugLogging)
        {
            // V2: -v = --debug-logging. V3: -v = --version, debug is -d.
            args.Add(generation == Palera1nCliGeneration.V3 ? "-d" : "-v");
        }

        if (options.VerboseBoot)
        {
            args.Add("-V");
        }

        if (options.SafeMode)
        {
            args.Add("-s");
        }

        return args;
    }

    /// <summary>
    /// Builds the palera1n argv for <c>--force-revert</c> (uninstall jailbreak,
    /// keep user data). Upstream docs show rootless revert as bare
    /// <c>palera1n --force-revert</c>, but the actual v2.3 CLI rejects that with
    /// "Please specify rootful (-f) or rootless (-l)" (confirmed at runtime) — so
    /// the mode flag is always required, same as a normal jailbreak invocation.
    /// Both modes require the same recovery→DFU/Pongo dance as a normal
    /// jailbreak before palera1n performs cleanup.
    /// </summary>
    public static IReadOnlyList<string> BuildForceRevertArguments(
        bool rootless,
        Palera1nCliGeneration generation)
    {
        var args = new List<string>(3);

        if (generation == Palera1nCliGeneration.V3)
        {
            // Linux v3 defaults to TUI; without this the non-interactive WSL path hangs.
            args.Add("--cli");
        }

        args.Add(rootless ? "-l" : "-f");
        args.Add("--force-revert");

        return args;
    }

    [GeneratedRegex(@"\b([0-9]+)\.[0-9]", RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumberRegex();
}
