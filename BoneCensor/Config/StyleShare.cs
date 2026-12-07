using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;

namespace BoneCensor;

/// Styles as text to paste between players or keep as a backup: JSON,
/// deflated, base64, behind a tag. Imports are checked and clamped, since
/// the text comes from anyone.
internal static class StyleShare
{
    public const string Prefix = "BCS1:";

    public const int MaxLayers = 32;
    public const int MaxText = 4096;
    private const int MaxInput = 64 * 1024;
    private const int MaxJson = 1024 * 1024;

    private sealed class Shared
    {
        public string Name = string.Empty;
        public List<CensorEffect> Effects = new();
    }

    internal static readonly JsonSerializerSettings Settings = new()
    {
        TypeNameHandling = TypeNameHandling.None,
        MissingMemberHandling = MissingMemberHandling.Ignore,
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        MaxDepth = 16,
    };

    public static string Export(string name, List<CensorEffect> effects)
    {
        // Paths inside the settings folder travel relative to it, so a style
        // using an imported pack works for anyone who imported the same pack.
        var shared = effects.ConvertAll(e =>
        {
            var c = e.Clone();
            c.Path = StickerPaths.Store(c.Path);
            return c;
        });
        var json = JsonConvert.SerializeObject(new Shared { Name = name, Effects = shared }, Settings);

        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(json));
        return Prefix + Convert.ToBase64String(buffer.ToArray());
    }

    /// A new style (fresh Id) from shared text, or why it isn't one.
    public static bool TryImport(string? text, out CensorStyle style, out string error)
    {
        style = new CensorStyle();
        error = string.Empty;

        text = text?.Trim() ?? string.Empty;
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
            return Fail("that isn't a BoneCensor style (it should start with " + Prefix + ")", out error);
        if (text.Length > MaxInput) return Fail("that text is too long to be a style", out error);

        Shared? shared;
        try
        {
            var packed = Convert.FromBase64String(text[Prefix.Length..]);
            using var deflate = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress);
            var json = ReadCapped(deflate, MaxJson);
            if (json == null) return Fail("that style is too large", out error);
            shared = JsonConvert.DeserializeObject<Shared>(json, Settings);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException)
        {
            return Fail("that text is damaged or incomplete - copy it again", out error);
        }

        if (shared?.Effects == null || shared.Effects.Count == 0) return Fail("that style has no layers", out error);

        style.Name = Clip(string.IsNullOrWhiteSpace(shared.Name) ? "Imported style" : shared.Name.Trim(), 64);
        foreach (var e in shared.Effects)
        {
            if (style.Effects.Count == MaxLayers) break;
            if (e != null) style.Effects.Add(Sanitise(e));
        }

        return true;
    }

    private static bool Fail(string why, out string error)
    {
        error = why;
        return false;
    }

    internal static string? ReadCapped(Stream s, int max)
    {
        using var into = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = s.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (into.Length + n > max) return null;
            into.Write(chunk, 0, n);
        }

        return Encoding.UTF8.GetString(into.ToArray());
    }

    /// Every number finite, every enum a known value, text bounded. Ranges
    /// are left to the painter, which clamps what it draws with.
    internal static CensorEffect Sanitise(CensorEffect e)
    {
        SanitiseFields(e, new CensorEffect());

        e.Text = Clip(e.Text, MaxText);
        e.TextOff = Clip(e.TextOff, MaxText);
        e.TextMeta = Clip(e.TextMeta, MaxText * 2);
        e.Path = StickerPaths.Shareable(Clip(e.Path, 260));
        return e;
    }

    /// Puts `fresh`'s value back in every public field of `o` that is null,
    /// not finite, or an enum value that doesn't exist. Only BodyParts may
    /// combine flags.
    internal static void SanitiseFields<T>(T o, T fresh) where T : class
    {
        foreach (var f in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            var v = f.GetValue(o);
            var ok = v switch
            {
                null      => Nullable.GetUnderlyingType(f.FieldType) != null || !f.FieldType.IsClass && !f.FieldType.IsInterface
                                 ? true
                                 : f.GetValue(fresh) == null,
                float x   => float.IsFinite(x),
                Vector2 x => float.IsFinite(x.X) && float.IsFinite(x.Y),
                Vector3 x => Finite(x),
                Vector4 x => float.IsFinite(x.X) && float.IsFinite(x.Y) && float.IsFinite(x.Z) && float.IsFinite(x.W),
                BodyParts x => ((uint)x & ~(uint)BodyPartMap.All) == 0,
                Enum x    => Enum.IsDefined(x.GetType(), x),
                _         => true,
            };
            if (!ok) f.SetValue(o, f.GetValue(fresh));
        }
    }

    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}
