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
