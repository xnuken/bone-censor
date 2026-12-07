using System;
using System.IO;

namespace BoneCensor;

/// Sticker paths are stored relative to the plugin's settings folder when
/// they're inside it (imported packs always are), so a shared style that
/// uses a pack works for anyone who imported the same pack. Anything else
/// stays a full path.
internal static class StickerPaths
{
    /// The plugin's settings folder; set once on load.
    public static string Root { get; set; } = string.Empty;

    /// Where imported packs go, as a stored (relative) path.
    public const string PacksFolder = "stickers";

    public static string PacksRoot => Resolve(PacksFolder);

    /// The full path a stored path points at.
    public static string Resolve(string path) => Resolve(path, Root);

    internal static string Resolve(string path, string root)
    {
        if (path.Length == 0 || Path.IsPathRooted(path) || root.Length == 0) return path;
        return Path.GetFullPath(Path.Combine(root, path));
    }

    /// `path` from a shared style, setup or control code, or empty when it
    /// names a network location. Those come from other players, and on
    /// Windows reading a path like \\server\share makes the game connect to
    /// that server, giving it the player's IP address and Windows sign-in
    /// hash. Paths on this PC stay: they only show its own images, on its
    /// own screen.
    public static string Shareable(string path)
    {
        var p = path.Replace('\\', '/');
        if (p.StartsWith("//", StringComparison.Ordinal) || p.StartsWith("/??/", StringComparison.Ordinal) ||
            p.Contains("://", StringComparison.Ordinal))
            return string.Empty;
        return path;
    }

    /// The path to store: relative with forward slashes when it's inside the
    /// settings folder, else unchanged.
    public static string Store(string path) => Store(path, Root);

    internal static string Store(string path, string root)
    {
        if (path.Length == 0 || root.Length == 0 || !Path.IsPathRooted(path)) return path;

        var rel = Path.GetRelativePath(root, path);
        if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return path;
        return rel.Replace('\\', '/');
    }
}
