using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace BoneCensor;

/// Unpacks .pstp sticker packs (JSON with each sticker as a base64 data URL)
/// into a plain folder of images, which sticker layers already know how to
/// cycle through. Per-sticker chance and body-part classes are not used.
internal static class StickerPack
{
    /// Largest pack read, in bytes.
    private const long MaxPackBytes = 256L * 1024 * 1024;

    private const int MaxStickers = 2000;

    public sealed record Result(string Folder, string Name, int Written, int Skipped);

    private sealed class PackFile
    {
        [JsonProperty("_name")] public string? Name { get; set; }
        [JsonProperty("_stickers")] public List<PackSticker>? Stickers { get; set; }
    }

    private sealed class PackSticker
    {
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("url")] public string? Url { get; set; }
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
                written++;
            }

            skipped += Math.Max(0, stickers.Count - MaxStickers);
            if (written == 0) throw new InvalidDataException("none of the stickers are PNG, JPG or GIF images");
        }
        catch
        {
            try { Directory.Delete(folder, true); } catch { /* leave it; the error matters more */ }
            throw;
        }

        return new Result(folder, pack.Name ?? name, written, skipped);
    }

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
