using System.Globalization;

namespace Silksong_Rando_Logic_Manager.Services;

public enum SceneFishingSourceKind { Water, Lava }

public static class SceneFishingSource
{
    public const string Prefix = "fishing:v1:";
    private const string LavaDiscriminator = "lava:";
    public const string NoCatch = "No Reelbugs";
    public static StringComparer IdentityComparer => StringComparer.Ordinal;
    public static StringComparer NameComparer => StringComparer.OrdinalIgnoreCase;

    // Length of the complete indexed path in UTF-16 code units, then the path
    // and exact group. No delimiter is reserved in a Unity name or group label.
    public static string Key(SceneFishingSourceKind kind, string path, string group) =>
        $"{Prefix}{(kind == SceneFishingSourceKind.Lava ? LavaDiscriminator : "")}{path.Length.ToString(CultureInfo.InvariantCulture)}:{path}{group}";

    public static string RequirementsFor(SceneFishingSourceKind kind) => kind switch
    {
        SceneFishingSourceKind.Water => "go fishing OR go plasmium fishing",
        SceneFishingSourceKind.Lava => "go lava fishing",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static bool IsReserved(string? key) => TryRead(key, out _, out _, out _);

    public static (SceneFishingSourceKind Kind, string Path)? PoolIdentity(string? key) =>
        TryRead(key, out var kind, out var path, out _) ? (kind, path) : null;

    public static bool TryRead(string? key, out SceneFishingSourceKind kind, out string path, out string group)
    {
        kind = SceneFishingSourceKind.Water;
        path = group = "";
        if (key is null || !key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var remaining = key.AsSpan(Prefix.Length);
        var lava = remaining.StartsWith(LavaDiscriminator, StringComparison.Ordinal);
        if (lava) remaining = remaining[LavaDiscriminator.Length..];
        var separator = remaining.IndexOf(':');
        if (separator < 1 || remaining[0] == '0' || remaining[..separator].ContainsAnyExceptInRange('0', '9') ||
            !int.TryParse(remaining[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length <= 0 || length >= remaining.Length - separator - 1) return false;
        remaining = remaining[(separator + 1)..];
        if (!IndexedPath(remaining[..length], requireSplashSurface: !lava)) return false;
        var label = remaining[length..];
        if (label.IsWhiteSpace() || label.SequenceEqual(NoCatch)) return false;
        kind = lava ? SceneFishingSourceKind.Lava : SceneFishingSourceKind.Water;
        path = remaining[..length].ToString();
        group = label.ToString();
        return true;
    }

    private static bool IndexedPath(ReadOnlySpan<char> path, bool requireSplashSurface)
    {
        while (!path.IsEmpty && path[0] == '"')
        {
            int end = 1;
            for (; end < path.Length && path[end] != '"'; end++)
                if (path[end] == '\\' && (++end >= path.Length || path[end] is not ('\\' or '"'))) return false;
            if (end <= 1 || end + 2 >= path.Length || path[end + 1] != '[') return false;
            var close = path[(end + 2)..].IndexOf(']');
            if (close < 1) return false;
            var digits = path.Slice(end + 2, close);
            if (digits.Length > 1 && digits[0] == '0' || digits.ContainsAnyExceptInRange('0', '9') ||
                !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;
            int next = end + close + 3;
            if (next == path.Length) return !requireSplashSurface || path[1..end].SequenceEqual("Splash Surface");
            if (path[next] != '/') return false;
            path = path[(next + 1)..];
        }
        return false;
    }

    public static string CheckNameKey(string name) => RoomPresentationRules.CanonicalSegment(name) ?? name.Trim();
    public static bool ReferenceMatches(string? authored, string reference) =>
        !string.IsNullOrWhiteSpace(authored) && NameComparer.Equals(authored.Trim(), reference.Trim());
}
