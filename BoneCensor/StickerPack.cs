using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace BoneCensor;

/// Unpacks .pstp sticker packs (JSON with each sticker as a base64 data URL)
/// into a plain folder of images, which sticker layers already know how to
/// cycle through. Each sticker's chance and body parts go in a sidecar file
/// next to the images, read back when the folder is listed.
internal static class StickerPack
{
    /// Largest pack read, in bytes.
    private const long MaxPackBytes = 256L * 1024 * 1024;

    private const int MaxStickers = 2000;

    /// Per-image chance and parts, by file name. Any folder may have one.
    public const string SidecarName = "stickers.json";

    public sealed record Result(string Folder, string Name, int Written, int Skipped);

    /// One image's entry in the sidecar.
    public sealed class SidecarEntry
    {
        [JsonProperty("chance")] public float Chance { get; set; } = 1f;
        [JsonProperty("parts")] public BodyParts Parts { get; set; }
    }

    private sealed class Sidecar
    {
        [JsonProperty("stickers")] public Dictionary<string, SidecarEntry>? Stickers { get; set; }
    }

    private sealed class PackFile
    {
        [JsonProperty("_name")] public string? Name { get; set; }
        [JsonProperty("_stickers")] public List<PackSticker>? Stickers { get; set; }
    }

    private sealed class PackSticker
    {
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("url")] public string? Url { get; set; }
        [JsonProperty("chance")] public float? Chance { get; set; }
        [JsonProperty("klasses")] public List<PackClass?>? Classes { get; set; }

        /// What the pack says it's for; None when it doesn't say.
        public BodyParts Parts()
        {
            var parts = BodyParts.None;
            foreach (var c in Classes ?? new List<PackClass?>())
                if (c != null)
                    parts |= c.Index is >= 0 ? BodyPartMap.FromClass(c.Index.Value) : BodyPartMap.FromKey(c.Key);
            return parts;
        }
    }

    private sealed class PackClass
    {
        [JsonProperty("key")] public string? Key { get; set; }
        [JsonProperty("index")] public int? Index { get; set; }
    }

    /// Writes the pack's images to a new folder under `root`, named after the
    /// pack, and returns it. Throws when the file can't be read or holds no
    /// usable image.
    public static Result Import(string packPath, string root)
    {
        var info = new FileInfo(packPath);
        if (info.Length > MaxPackBytes) throw new InvalidDataException("pack is larger than 256 MB");

        PackFile? pack;
        using (var reader = new JsonTextReader(new StreamReader(packPath, Encoding.UTF8)))
            pack = new JsonSerializer().Deserialize<PackFile>(reader);

        if (pack?.Stickers is not { Count: > 0 } stickers) throw new InvalidDataException("no stickers in the pack");

        var name = SafeName(pack.Name);
        if (name.Length == 0) name = SafeName(Path.GetFileNameWithoutExtension(packPath));
        if (name.Length == 0) name = "pack";

        var folder = FreeFolder(root, name);
        Directory.CreateDirectory(folder);

        var written = 0;
        var skipped = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sidecar = new Dictionary<string, SidecarEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var i = 0; i < stickers.Count && i < MaxStickers; i++)
            {
                var bytes = Decode(stickers[i]?.Url);
                var ext = bytes == null ? null : Extension(bytes);
                if (ext == null) { skipped++; continue; }

                // The index keeps the pack's order (folders are listed by
                // name) and keeps names like "CON" from being device names.
                var stem = $"{i + 1:D3} {SafeName(stickers[i].Name)}".TrimEnd();
                var file = stem + ext;
                for (var n = 2; !used.Add(file); n++) file = $"{stem} ({n}){ext}";

                File.WriteAllBytes(Path.Combine(folder, file), bytes!);
                sidecar[file] = new SidecarEntry
                {
                    Chance = SafeChance(stickers[i].Chance),
                    Parts = stickers[i].Parts(),
                };
                written++;
            }

            skipped += Math.Max(0, stickers.Count - MaxStickers);
            if (written == 0) throw new InvalidDataException("none of the stickers are PNG, JPG or GIF images");

            File.WriteAllText(Path.Combine(folder, SidecarName),
                              JsonConvert.SerializeObject(new Sidecar { Stickers = sidecar }, Formatting.Indented));
        }
        catch
        {
            try { Directory.Delete(folder, true); } catch { /* leave it; the error matters more */ }
            throw;
        }

        return new Result(folder, pack.Name ?? name, written, skipped);
    }

    /// A pack's chance as a usable weight: missing or broken means 1.
    internal static float SafeChance(float? chance)
        => chance is { } c && float.IsFinite(c) ? Math.Clamp(c, 0f, 1000f) : 1f;

    /// Chance and parts of each image in `folder`, by file name; empty when
    /// it has no readable sidecar.
    public static Dictionary<string, SidecarEntry> ReadSidecar(string folder)
    {
        var path = Path.Combine(folder, SidecarName);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length < 4 * 1024 * 1024 &&
                JsonConvert.DeserializeObject<Sidecar>(File.ReadAllText(path))?.Stickers is { } read)
            {
                var safe = new Dictionary<string, SidecarEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in read)
                    if (v != null) safe[k] = new SidecarEntry { Chance = SafeChance(v.Chance), Parts = v.Parts };
                return safe;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable sidecar leaves every image at chance 1, for any part.
        }

        return new Dictionary<string, SidecarEntry>(StringComparer.OrdinalIgnoreCase);
    }

    /// One imported pack in the packs folder.
    public sealed record Installed(string Folder, string Name, int Images, long Bytes);

    /// The packs under `root`, by name. Empty when there are none.
    public static List<Installed> List(string root)
    {
        var list = new List<Installed>();
        if (!Directory.Exists(root)) return list;

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var images = 0;
            var bytes = 0L;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (!IsImage(f.Name)) continue;
                images++;
                bytes += f.Length;
            }

            list.Add(new Installed(dir, Path.GetFileName(dir), images, bytes));
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    /// Deletes a pack's folder. Refuses anything that isn't directly in
    /// `root`, so a bad path can never take more than one pack with it.
    public static void Delete(string folder, string root)
    {
        var full = Path.GetFullPath(folder);
        var parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.Equals(parent, Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                           OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("not a folder in the sticker packs folder");

        Directory.Delete(full, true);
    }

    public static bool IsImage(string file)
        => Path.GetExtension(file).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif";

    /// The bytes of a base64 data URL, or null.
    internal static byte[]? Decode(string? url)
    {
        if (url == null || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;

        var comma = url.IndexOf(',');
        if (comma < 0 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;

        try { return Convert.FromBase64String(url[(comma + 1)..]); }
        catch (FormatException) { return null; }
    }

    /// From the file's own header rather than the URL's claimed type.
    internal static string? Extension(byte[] b)
    {
        if (b is [0x89, (byte)'P', (byte)'N', (byte)'G', ..]) return ".png";
        if (b is [0xFF, 0xD8, 0xFF, ..]) return ".jpg";
        if (b is [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..]) return ".gif";
        return null;
    }

    /// Usable as a file or folder name on Windows.
    internal static string SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);

        var s = sb.ToString().Trim().TrimEnd('.');
        return s.Length > 80 ? s[..80].TrimEnd() : s;
    }

    private static string FreeFolder(string root, string name)
    {
        var folder = Path.Combine(root, name);
        for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++)
            folder = Path.Combine(root, $"{name} ({n})");
        return folder;
    }
}
