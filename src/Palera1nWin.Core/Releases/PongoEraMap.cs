using System.Collections.ObjectModel;

namespace Palera1nWin.Core.Releases;

/// <summary>
/// Parsed / merged tag → PongoOS era map used by <see cref="PongoCompatibility.CheckTag"/>.
/// Seeded from a built-in snapshot, then overlaid by the repo-hosted
/// <c>compatibility/pongo-eras.txt</c> (fetched at runtime) and by locally
/// learned entries from successful binary scans.
/// </summary>
public static class PongoEraMap
{
    public const int FormatVersion = 1;

    /// <summary>
    /// Built-in snapshot shipped with the app. Used offline / before the first
    /// successful fetch. Prefer updating <c>compatibility/pongo-eras.txt</c> on
    /// GitHub for new tags instead of bumping this on every palera1n release.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> BuiltIn =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["v2.0.0-beta.4"] = "2.6.1",
            ["v2.0.0-beta.5"] = "2.6.1",
            ["v2.0.0-beta.6.2"] = "2.6.1",
            ["v2.0.0-beta.7"] = "2.6.1",
            ["v2.0.0-beta.8"] = "2.6.2",
            ["v2.0.0-beta.9"] = "2.6.2",
            ["v2.0.0-beta.9.1"] = "2.6.2",
            ["v2.0.0-beta.9.2"] = "2.6.2",
            ["v2.0"] = "2.6.2",
            ["v2.0.1"] = "2.6.2",
            ["v2.0.2"] = "2.6.3",
            ["v2.1-beta.1"] = "2.6.3",
            ["v2.1-beta.2"] = "2.6.3",
            ["v2.2"] = "2.6.3",
            ["v2.2.1"] = "2.6.3",
            ["v2.3"] = "2.6.3",
            ["v2.4"] = "2.6.3",
            ["v3.0.0-beta.1"] = "2.6.3",
            ["v3.0.0-beta.2"] = "2.6.3",
        };

    private static readonly object Gate = new();
    private static Dictionary<string, string> _active =
        new(BuiltIn, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Live map used by <see cref="PongoCompatibility.CheckTag"/>. Always contains
    /// at least <see cref="BuiltIn"/> entries; remote + learned overlays merge on top.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Active
    {
        get
        {
            lock (Gate)
            {
                return new ReadOnlyDictionary<string, string>(
                    new Dictionary<string, string>(_active, StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    public static void ResetToBuiltIn()
    {
        lock (Gate)
        {
            _active = new Dictionary<string, string>(BuiltIn, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Rebuilds the active map: BuiltIn ← remote/cache ← learned (later wins).
    /// </summary>
    public static void Rebuild(
        IReadOnlyDictionary<string, string>? remoteOrCache,
        IReadOnlyDictionary<string, string>? learned)
    {
        var next = new Dictionary<string, string>(BuiltIn, StringComparer.OrdinalIgnoreCase);
        MergeInto(next, remoteOrCache);
        MergeInto(next, learned);
        lock (Gate)
        {
            _active = next;
        }
    }

    public static bool TryGet(string tag, out string era)
    {
        lock (Gate)
        {
            return _active.TryGetValue(tag, out era!);
        }
    }

    /// <summary>
    /// Parses <c>compatibility/pongo-eras.txt</c> (or a compatible local cache).
    /// </summary>
    public static PongoEraMapParseResult Parse(string text)
    {
        var eras = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var lineNumber = 0;

        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n')
                     .Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // Optional metadata: format=1
            if (line.StartsWith("format=", StringComparison.OrdinalIgnoreCase))
            {
                var formatValue = line["format=".Length..].Trim();
                if (!int.TryParse(formatValue, out var format) || format != FormatVersion)
                {
                    errors.Add($"Line {lineNumber}: unsupported format '{formatValue}' (expected {FormatVersion}).");
                }

                continue;
            }

            var sep = line.IndexOf('=');
            if (sep <= 0 || sep >= line.Length - 1)
            {
                errors.Add($"Line {lineNumber}: expected tag=pongoVersion, got '{line}'.");
                continue;
            }

            var tag = line[..sep].Trim();
            var pongo = line[(sep + 1)..].Trim();
            if (tag.Length == 0 || pongo.Length == 0)
            {
                errors.Add($"Line {lineNumber}: empty tag or version.");
                continue;
            }

            if (pongo.Count(c => c == '.') < 2)
            {
                errors.Add($"Line {lineNumber}: Pongo version '{pongo}' should look like X.Y.Z.");
                continue;
            }

            eras[tag] = pongo;
        }

        return new PongoEraMapParseResult(eras, errors);
    }

    public static string Serialize(IReadOnlyDictionary<string, string> eras, string? headerComment = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# Palera1nWin PongoOS era map (generated)");
        sb.Append("format=").Append(FormatVersion).AppendLine();
        if (!string.IsNullOrWhiteSpace(headerComment))
        {
            foreach (var part in headerComment.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                sb.Append("# ").Append(part.Trim()).AppendLine();
            }
        }

        sb.AppendLine();
        foreach (var pair in eras.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(pair.Key).Append('=').Append(pair.Value).AppendLine();
        }

        return sb.ToString();
    }

    private static void MergeInto(
        Dictionary<string, string> target,
        IReadOnlyDictionary<string, string>? overlay)
    {
        if (overlay is null)
        {
            return;
        }

        foreach (var pair in overlay)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            target[pair.Key] = pair.Value;
        }
    }
}

public sealed record PongoEraMapParseResult(
    IReadOnlyDictionary<string, string> Eras,
    IReadOnlyList<string> Errors)
{
    public bool Succeeded => Errors.Count == 0 && Eras.Count > 0;

    public bool HasEntries => Eras.Count > 0;
}
