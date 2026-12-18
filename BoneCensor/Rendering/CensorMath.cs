using System;
using System.Collections.Generic;
using System.Numerics;

namespace BoneCensor;

/// One screen-space piece of a region: a rounded rectangle. A circle is a
/// square rounded by half its size.
internal readonly record struct Blob(Vector2 Min, Vector2 Max, float Rounding)
{
    public Vector2 Centre => (Min + Max) * 0.5f;
    public Vector2 Half => (Max - Min) * 0.5f;

    public static Blob Of(Vector2 centre, float r, RegionShape shape)
        => new(centre - new Vector2(r), centre + new Vector2(r), r * RoundingFor(shape));

    public static float RoundingFor(RegionShape shape)
        => shape switch { RegionShape.Circle => 1f, RegionShape.Rounded or RegionShape.Silhouette => 0.35f, _ => 0f };
}

/// What a whole region looks like on screen, for the layers that are drawn
/// once per region (stickers, text) or have to line up across its blobs
/// (bars, glitch bands). Seed is stable per character and rule. Parts is
/// what the region covers on this character, None when it doesn't say, and
/// Skin whether mesh cover found it bare or clothed. For Silhouette
/// layers: Owner is the character, SkinTris the skin under the region and
/// BodyTris their whole body on screen, each null when not known. Drawing
/// under the UI they aren't projected: SkinMesh and BodyMesh are posed on
/// the GPU with Live, the character's bones.
internal readonly record struct PaintTarget(Vector2 Origin, float Extent, float BodyAngle, int Seed,
                                            BodyParts Parts = BodyParts.None, Exposure Skin = Exposure.Unknown,
                                            ulong Owner = 0, ScreenTris? SkinTris = null, ScreenTris? BodyTris = null,
                                            RegionShape Shape = RegionShape.Circle, PinnedTris? SkinMesh = null,
                                            PinnedTris? BodyMesh = null,
                                            IReadOnlyDictionary<string, BoneXf>? Live = null);

/// The pure maths behind the painter: no ImGui, no game, so it can be tested.
internal static class CensorMath
{
    /// Points per quarter-circle of a rounded outline.
    public const int ArcSegments = 8;

    /// Points in a rounded outline from Arcs.
    public const int ShapeMax = 4 * (ArcSegments + 1);

    /// Random order without repeats: each run of n steps is a fresh shuffle
    /// of all options, and a shuffle never starts on the option the
    /// previous one ended on.
    internal static int Shuffled(int seed, long step, int n)
    {
        if (n > 256) return (int)(Rand(seed, step, 997) * n);

        // Two options without a repeat can only take turns. (The swap below
        // would also move the round's last pick, which the next round
        // doesn't see.)
        if (n == 2) return (int)((step + (Rand(seed, 0, 499) < 0.5f ? 0 : 1)) % 2);

        var round = step / n;
        var pos = (int)(step % n);
        Span<int> cur = stackalloc int[n];
        Shuffle(seed, round, cur);

        if (round > 0)
        {
            Span<int> prev = stackalloc int[n];
            Shuffle(seed, round - 1, prev);
            if (cur[0] == prev[n - 1]) (cur[0], cur[1]) = (cur[1], cur[0]);
        }

        return cur[pos];
    }

    /// The option `u` (0..1) lands on when each takes up its weight's share.
    internal static int Weighted(float u, ReadOnlySpan<float> weights)
    {
        var total = 0f;
        foreach (var w in weights) total += MathF.Max(w, 0f);
        if (total <= 0f) return 0;

        var at = Math.Clamp(u, 0f, 1f) * total;
        for (var i = 0; i < weights.Length; i++)
        {
            at -= MathF.Max(weights[i], 0f);
            if (at < 0f) return i;
        }

        // u == 1, or rounding: the last option with any weight.
        for (var i = weights.Length - 1; i > 0; i--)
            if (weights[i] > 0f) return i;
        return 0;
    }

    /// A weighted random option per step that tries not to repeat the last
    /// step's: on a repeat it draws once more.
    internal static int WeightedStep(int seed, long step, ReadOnlySpan<float> weights)
    {
        var pick = Weighted(Rand(seed, step, 997), weights);
        if (step <= 0 || weights.Length < 2) return pick;
        return pick == Weighted(Rand(seed, step - 1, 997), weights) ? Weighted(Rand(seed, step, 998), weights) : pick;
    }

    internal static void Shuffle(int seed, long round, Span<int> into)
    {
        for (var i = 0; i < into.Length; i++) into[i] = i;
        for (var i = into.Length - 1; i > 0; i--)
        {
            var j = (int)(Rand(seed, round, 500 + i) * (i + 1));
            (into[i], into[j]) = (into[j], into[i]);
        }
    }

    internal static bool InsideRounded(Vector2 p, in Blob b, float r)
    {
        var q = Vector2.Abs(p - b.Centre) - (b.Half - new Vector2(r));
        if (q.X <= 0f || q.Y <= 0f) return q.X <= r + 1e-3f && q.Y <= r + 1e-3f;
        return q.LengthSquared() <= r * r + 1e-3f;
    }

    internal static int Mod(int a, int n) => (a % n + n) % n;

    /// A rounded rect as ShapeMax points, clockwise on screen from the
    /// top-left arc. Always that many, even unrounded (each corner's points
    /// then coincide), so two of them pair up point for point.
    internal static int Arcs(Vector2[] into, Vector2 min, Vector2 max, float r)
    {
        Span<Vector2> corners = stackalloc Vector2[4]
        {
            new(min.X + r, min.Y + r), new(max.X - r, min.Y + r),
            new(max.X - r, max.Y - r), new(min.X + r, max.Y - r),
        };

        var n = 0;
        for (var c = 0; c < 4; c++)
        {
            var a0 = MathF.PI + c * MathF.PI / 2f;
            for (var s = 0; s <= ArcSegments; s++)
            {
                var a = a0 + s * (MathF.PI / 2f) / ArcSegments;
                into[n++] = corners[c] + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
        }

        return n;
    }

    /// 1 deep inside the blob, falling to 0 at its edge over `w` pixels.
    /// Under a pixel of feather it is just inside (1) or out (0).
    internal static float EdgeAlpha(in Blob b, float r, float w, Vector2 p)
    {
        var q = Vector2.Abs(p - b.Centre) - (b.Half - new Vector2(r));
        var dist = Vector2.Max(q, Vector2.Zero).Length() + MathF.Min(MathF.Max(q.X, q.Y), 0f) - r;
        return w < 0.75f ? (dist <= 0.5f ? 1f : 0f) : Math.Clamp(-dist / w, 0f, 1f);
    }

    /// Which colour a copy under text takes.
    internal enum CopyOf { Shadow, Outline }

    /// The most copies TextCopies makes: a soft shadow (9) and an outline (8).
    internal const int MaxTextCopies = 17;

    /// The copies drawn under text for its shadow and outline, bottom
    /// first, as they land on screen once the text is turned by `angle`:
    /// each one's offset from the text, which colour it takes, and how much
    /// of that colour's opacity. Returns how many were written to `into`.
    internal static int TextCopies(bool shadow, Vector2 shadowOffset, float shadowSoftness, float outlineWidth,
                                   float size, float angle, Span<(Vector2 Offset, CopyOf Of, float Alpha)> into)
    {
        var n = 0;
        if (shadow)
        {
            // Laid out turned back by -angle, then turned with the text: the
            // shadow falls the same way on screen whatever the angle.
            var off = shadowOffset * size;
            var soft = Math.Clamp(shadowSoftness, 0f, 1f) * size * 0.15f;
            if (soft < 0.5f)
            {
                into[n++] = (off, CopyOf.Shadow, 1f);
            }
            else
            {
                // A faint ring of copies round a half-strength one reads as a blur.
                into[n++] = (off, CopyOf.Shadow, 0.5f);
                for (var i = 0; i < 8; i++)
                    into[n++] = (off + Rotate(Ring(i) * soft, angle), CopyOf.Shadow, 0.2f);
            }
        }

        if (outlineWidth > 0f)
            for (var i = 0; i < 8; i++)
                into[n++] = (Rotate(Ring(i) * outlineWidth, angle), CopyOf.Outline, 1f);

        return n;
    }

    /// How much to fade each of `n` stacked copies, each drawn at
    /// `copyAlpha`, so that together they show `a` times as much as
    /// unfaded. Fading every copy by `a` instead leaves a stack of 8 nearly
    /// solid (1 - 0.5^8 at half), so a feathered outline kept its strength
    /// while the text over it faded.
    internal static float CopyFade(float a, int n, float copyAlpha)
    {
        a = Math.Clamp(a, 0f, 1f);
        if (n <= 1 || copyAlpha <= 0f || a >= 1f) return a;
        copyAlpha = MathF.Min(copyAlpha, 1f);
        var whole = 1f - MathF.Pow(1f - copyAlpha, n);
        var each = 1f - MathF.Pow(1f - a * whole, 1f / n);
        return Math.Clamp(each / copyAlpha, 0f, 1f);
    }

    private static Vector2 Ring(int i)
    {
        var a = i * MathF.PI / 4f;
        return new Vector2(MathF.Cos(a), MathF.Sin(a));
    }

    internal static uint Faded(uint col, float a)
        => (col & 0x00FFFFFFu) | ((uint)MathF.Round((col >> 24) * Math.Clamp(a, 0f, 1f)) << 24);

    /// Sutherland-Hodgman against one half-plane: keeps dot(p, axis) >= d.
    internal static int ClipHalf(Vector2[] src, int n, Vector2[] dst, Vector2 axis, float d)
    {
        var m = 0;
        for (var i = 0; i < n; i++)
        {
            var a = src[i];
            var b = src[(i + 1) % n];
            var da = Vector2.Dot(a, axis) - d;
            var db = Vector2.Dot(b, axis) - d;

            if (da >= 0f) dst[m++] = a;
            if ((da >= 0f) != (db >= 0f) && m < dst.Length)
                dst[m++] = a + (b - a) * (da / (da - db));
            if (m >= dst.Length) break;
        }

        return m;
    }

    internal static Vector2 Rotate(Vector2 v, float a)
    {
        var (s, c) = MathF.SinCos(a);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    internal static float Radians(float degrees) => degrees * (MathF.PI / 180f);

    /// Keeps text and stickers the right way up when the body axis points
    /// screen-left (a character facing away).
    internal static float Upright(float a)
    {
        a = MathF.IEEERemainder(a, 2f * MathF.PI);
        if (a > MathF.PI / 2f) a -= MathF.PI;
        else if (a < -MathF.PI / 2f) a += MathF.PI;
        return a;
    }

    /// Deterministic 0..1 from (seed, step, index).
    internal static float Rand(int seed, long step, int index)
    {
        var h = (uint)seed * 0x9E3779B1u ^ (uint)step * 0x85EBCA77u ^ (uint)index * 0xC2B2AE3Du;
        h ^= h >> 16; h *= 0x7FEB352Du;
        h ^= h >> 15; h *= 0x846CA68Bu;
        h ^= h >> 16;
        return (h & 0xFFFFFF) / (float)0x1000000;
    }
}
