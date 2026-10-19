using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace BoneCensor;

/// Reads caption collections (JSON with an "entries" map of { value, chance,
/// tags, onContent }) into the one-option-per-line text a text layer takes.
/// Chance, tags and onContent are not used.
internal static class CaptionImport
{
    /// Largest file read, in bytes.
    private const long MaxBytes = 4L * 1024 * 1024;

    private sealed class CaptionFile
    {
        [JsonProperty("entries")] public Dictionary<string, CaptionEntry?>? Entries { get; set; }
    }

    private sealed class CaptionEntry
    {
        [JsonProperty("value")] public object? Value { get; set; }
    }

    /// The captions in file order, one per line, without repeats. Throws when
    /// the file can't be read or holds none.
    public static List<string> Read(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException("file is larger than 4 MB");
        return Parse(File.ReadAllText(path));
    }

    internal static List<string> Parse(string json)
    {
        CaptionFile? file;
        try { file = JsonConvert.DeserializeObject<CaptionFile>(json); }
        catch (JsonException ex) { throw new InvalidDataException($"not a caption file ({ex.Message})"); }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>();
        foreach (var entry in file?.Entries?.Values ?? (IEnumerable<CaptionEntry?>)Array.Empty<CaptionEntry?>())
        {
            if (entry?.Value is not string value) continue;

            // A text layer takes one option per line.
            var line = value.ReplaceLineEndings(" ").Trim();
            if (line.Length > 0 && seen.Add(line)) lines.Add(line);
        }

        if (lines.Count == 0) throw new InvalidDataException("no captions in the file");
        return lines;
    }
}
