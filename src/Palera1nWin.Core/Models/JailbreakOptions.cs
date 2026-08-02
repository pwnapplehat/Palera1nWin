namespace Palera1nWin.Core.Models;

using Palera1nWin.Core.Releases;

public sealed class JailbreakOptions
{
    public bool Rootless { get; init; } = true;

    public bool SafeMode { get; init; }

    public bool VerboseBoot { get; init; } = true;

    public bool DebugLogging { get; init; } = true;

    public string? WslDistro { get; init; }

    public string? ForceBusId { get; init; }

    public bool SkipUsbAttach { get; init; }

    public bool KeepShared { get; init; }

    /// <summary>
    /// Which palera1n CLI generation to target when building argv.
    /// Defaults to LegacyV2 (bundled toolchain). Set from the selected /
    /// installed release so v3 flag remaps and <c>--cli</c> apply correctly.
    /// </summary>
    public Palera1nCliGeneration CliGeneration { get; init; } = Palera1nCliGeneration.LegacyV2;

    public static JailbreakOptions FromSettings(
        Settings.AppSettings settings,
        string? installedVersionBanner = null)
    {
        return new JailbreakOptions
        {
            Rootless = settings.IsRootless,
            SafeMode = settings.SafeMode,
            VerboseBoot = settings.VerboseBoot,
            DebugLogging = settings.DebugLogging,
            WslDistro = settings.WslDistro,
            CliGeneration = Palera1nCliCompat.Resolve(settings.SelectedReleaseTag, installedVersionBanner),
        };
    }

    public IEnumerable<string> BuildPalera1nArguments() =>
        Palera1nCliCompat.BuildJailbreakArguments(this, CliGeneration);
}
