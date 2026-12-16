using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BoneCensor;

/// A character's skeleton drawn as a stick figure that can be turned and
/// zoomed, for choosing a rule's bones by where they are instead of by name.
///
/// The figure is drawn in the character's own frame, so Front is always
/// their front whichever way they face in the world. The view is
/// orthographic: a region's radius is drawn at its true size.
internal sealed class SkeletonView
{
    /// A rule's region in world space: a sphere at A, or a capsule from A to B.
    public readonly record struct Region(Vector3 A, Vector3? B, float Radius);

    /// What a click chose: a bone, for Bone A or for Bone B.
    public readonly record struct Picked(string Bone, bool AsB);

    private float yaw, pitch;       // radians; 0, 0 is the front
    private float zoom = 1f;
    private Vector2 pan;
    private bool dragged;
    public bool ShowFace, ShowHelpers;
    public string Filter = string.Empty;

    /// A bone to ring besides A and B, such as the one chosen in a list.
    public string Highlight = string.Empty;

    // Per draw, reused.
    private readonly List<Vector3> body = new(512);       // (left, up, forward) from the centre, metres
    private readonly List<(Vector2 Screen, float Depth, int Node)> dots = new(512);
    private readonly Dictionary<string, int> byName = new(512, StringComparer.Ordinal);
    private readonly List<int> order = new(512);

    /// Turns the view to face the character from this side.
    public void Face(float yawDeg)
    {
        yaw = yawDeg * MathF.PI / 180f;
        pitch = 0f;
    }

    public void Reset()
    {
        zoom = 1f;
        pan = Vector2.Zero;
    }

    /// The view's buttons, filters and (if `find`) its search box, above
    /// the figure. `help` explains what clicking a bone does here.
    public void DrawToolbar(string who, string help, bool find)
    {
        ImGui.TextDisabled(who);
        ImGui.SameLine();
        if (ImGui.SmallButton("Front")) Face(0f);
        ImGui.SameLine();
        if (ImGui.SmallButton("Their left")) Face(-90f);
        ImGui.SameLine();
        if (ImGui.SmallButton("Their right")) Face(90f);
        ImGui.SameLine();
        if (ImGui.SmallButton("Back")) Face(180f);
        ImGui.SameLine();
        if (ImGui.SmallButton("Fit")) Reset();
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 22f);
            ImGui.TextUnformatted("Drag to turn the figure, right-drag to move it, and use the wheel to zoom. " +
                                  "Hover a bone for its name and what it is. Blue bones are on their left, " +
                                  "orange on their right. Every playable race works, with IVCS and other " +
                                  "body mods. " + help);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }

        ImGui.Checkbox("Face, hair & tail", ref ShowFace);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Bones of the extra skeletons a body wears: face, hair, tail, ears.");
        ImGui.SameLine();
        ImGui.Checkbox("Helper bones", ref ShowHelpers);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("n_ bones: twist and attachment helpers, rarely what a region should follow.");
        if (!find) return;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 9f);
        ImGui.InputTextWithHint("##skelfind", "Find bone", ref Filter, 64);
    }

    /// Draws the figure in a box `size` big and returns the bone clicked, if
    /// any. `facing` is the character's forward direction on the ground, for
    /// telling front from back.
    /// `marksA` and `marksB` are the bones marked A and B (a blanket rule
    /// has one per side), `regions` the shapes shaded under them.
    public Picked? Draw(string id, IReadOnlyList<BoneNode> bones, Vector3 facing, IReadOnlyList<string> marksA,
                        IReadOnlyList<string> marksB, IReadOnlyList<Region> regions, Vector2 size, bool canPick)
    {
        // In a child window that neither scrolls nor passes the wheel on, so
        // the wheel zooms the figure instead of scrolling the settings.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var open = ImGui.BeginChild(id + "##box", size, false,
                                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoScrollbar);
        ImGui.PopStyleVar();
        try
        {
            return open ? DrawInside(id, bones, facing, marksA, marksB, regions, size, canPick) : null;
        }
        finally
        {
            ImGui.EndChild();
        }
    }

    private Picked? DrawInside(string id, IReadOnlyList<BoneNode> bones, Vector3 facing, IReadOnlyList<string> marksA,
                               IReadOnlyList<string> marksB, IReadOnlyList<Region> regions, Vector2 size, bool canPick)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton(id, size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        var dl = ImGui.GetWindowDrawList();
        var p = ThemeStyle.P;
        dl.AddRectFilled(origin, origin + size, ImGui.GetColorU32(p.Ink), 4f);
        dl.AddRect(origin, origin + size, ImGui.GetColorU32(p.Line), 4f);
        dl.PushClipRect(origin, origin + size, true);

        Picked? picked = null;
        try
        {
            if (!Frame(bones, facing, out var centre, out var left, out var up, out var fwd, out var height))
            {
                dl.AddText(origin + new Vector2(10f, 10f), ImGui.GetColorU32(p.Paper3), "No bones to draw.");
                return null;
            }

            HandleInput(hovered, active, size);

            // Body coordinates, then the view's turn.
            body.Clear();
            byName.Clear();
            for (var i = 0; i < bones.Count; i++)
            {
                var d = bones[i].Xf.Pos - centre;
                body.Add(new Vector3(Vector3.Dot(d, left), Vector3.Dot(d, up), Vector3.Dot(d, fwd)));
                byName.TryAdd(bones[i].Name, i);
            }

            var scale = MathF.Min(size.X, size.Y) * 0.9f / MathF.Max(height, 0.05f) * zoom;
            var mid = origin + size * 0.5f + pan;
            Vector2 ToScreen(Vector3 b, out float depth)
            {
                var v = Turn(b, out depth);
                return mid + new Vector2(v.X, -v.Y) * scale;
            }

            // Region first, so bones stay readable on top of it.
            foreach (var r in regions)
            {
                var col = ImGui.GetColorU32(p.Signal with { W = 0.22f });
                var edge = ImGui.GetColorU32(p.Signal with { W = 0.85f });
                var a = ToScreen(ToBody(r.A), out _);
                var rad = r.Radius * scale;
                dl.AddCircleFilled(a, rad, col, 48);
                dl.AddCircle(a, rad, edge, 48, 1.5f);
                if (r.B is { } rb)
                {
                    var b = ToScreen(ToBody(rb), out _);
                    dl.AddCircleFilled(b, rad, col, 48);
                    dl.AddCircle(b, rad, edge, 48, 1.5f);
                    var n = b - a;
                    if (n.LengthSquared() > 1f)
                    {
                        n = Vector2.Normalize(new Vector2(-n.Y, n.X)) * rad;
                        dl.AddQuadFilled(a + n, b + n, b - n, a - n, col);
                        dl.AddLine(a + n, b + n, edge, 1.5f);
                        dl.AddLine(a - n, b - n, edge, 1.5f);
                    }
                }
            }

            Vector3 ToBody(Vector3 w)
            {
                var d = w - centre;
                return new Vector3(Vector3.Dot(d, left), Vector3.Dot(d, up), Vector3.Dot(d, fwd));
            }

            // Bones shown, and their lines to the nearest shown bone above them.
            dots.Clear();
            var mouse = ImGui.GetMousePos();
            for (var i = 0; i < bones.Count; i++)
            {
                if (!Shown(bones[i])) continue;
                var s = ToScreen(body[i], out var depth);
                dots.Add((s, depth, i));

                var parent = ShownParent(bones, i);
                if (parent < 0) continue;
                var ps = ToScreen(body[parent], out var pd);
                var fade = Fade((depth + pd) * 0.5f, height);
                dl.AddLine(ps, s, ImGui.GetColorU32(p.Paper3 with { W = 0.35f + 0.45f * fade }), 1.5f);
            }

            // Nearest dot under the mouse; in a tie the one in front.
            var hot = -1;
            var hotScreen = Vector2.Zero;
            if (hovered)
            {
                var best = 9f * 9f;
                var hotDepth = float.MinValue;
                foreach (var (s, depth, node) in dots)
                {
                    var d2 = Vector2.DistanceSquared(s, mouse);
                    if (d2 < best - 4f || (d2 < best + 4f && depth > hotDepth))
                    {
                        best = d2;
                        hot = node;
                        hotDepth = depth;
                        hotScreen = s;
                    }
                }
            }

            // Back to front.
            order.Clear();
            for (var k = 0; k < dots.Count; k++) order.Add(k);
            order.Sort((x, y) => dots[x].Depth.CompareTo(dots[y].Depth));

            var filter = Filter.Trim();
            foreach (var k in order)
            {
                var (s, depth, node) = dots[k];
                var bone = bones[node];
                var fade = Fade(depth, height);
                var tint = Side(bone.Name) switch
                {
                    < 0 => LeftColour,
                    > 0 => RightColour,
                    _   => new Vector4(p.Paper.X, p.Paper.Y, p.Paper.Z, 1f),
                };
                var match = filter.Length > 0 && bone.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
                var radius = (bone.Partial > 0 || IsHelper(bone.Name) ? 2.2f : 3.2f) + (match ? 2f : 0f);
                dl.AddCircleFilled(s, radius, ImGui.GetColorU32(tint with { W = 0.3f + 0.7f * fade }), 12);
                if (match) dl.AddCircle(s, radius + 3f, ImGui.GetColorU32(p.Warn), 16, 1.5f);
            }

            var highlightMarked = false;
            foreach (var m in marksA) highlightMarked |= m == Highlight;
            foreach (var m in marksB) highlightMarked |= m == Highlight;
            if (Highlight.Length > 0 && !highlightMarked) Mark(dl, bones, Highlight, "", ToScreen, p, p.Warn);
            foreach (var m in marksA) Mark(dl, bones, m, "A", ToScreen, p);
            foreach (var m in marksB) Mark(dl, bones, m, "B", ToScreen, p);

            if (hot >= 0)
            {
                dl.AddCircle(hotScreen, 7f, ImGui.GetColorU32(p.Paper), 16, 2f);
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(bones[hot].Name);
                var what = Describe(bones[hot].Name);
                if (what.Length > 0) ImGui.TextDisabled(what);
                if (canPick) ImGui.TextDisabled("Click: Bone A    Right-click: Bone B");
                ImGui.EndTooltip();

                if (canPick && !dragged)
                {
                    if (ImGui.IsMouseReleased(ImGuiMouseButton.Left)) picked = new Picked(bones[hot].Name, false);
                    else if (ImGui.IsMouseReleased(ImGuiMouseButton.Right)) picked = new Picked(bones[hot].Name, true);
                }
            }

            SideLabels(dl, origin, size, p);
        }
        finally
        {
            dl.PopClipRect();
        }

        return picked;
    }

    private static readonly Vector4 LeftColour = new(0.35f, 0.70f, 1.00f, 1f);
    private static readonly Vector4 RightColour = new(1.00f, 0.60f, 0.30f, 1f);

    /// Which side of the figure the screen's left and right edges show.
    private void SideLabels(ImDrawListPtr dl, Vector2 origin, Vector2 size, Palette p)
    {
        // Their left points along screen x by cos(yaw).
        var c = MathF.Cos(yaw);
        var view = MathF.Abs(c) < 0.38f ? (MathF.Sin(yaw) > 0 ? "their right side" : "their left side")
                 : c > 0 ? "front" : "back";
        dl.AddText(origin + new Vector2(8f, 6f), ImGui.GetColorU32(p.Paper3), $"Looking at: {view}");

        if (MathF.Abs(c) < 0.38f) return;
        var rightEdge = c > 0 ? ("their left", LeftColour) : ("their right", RightColour);
        var leftEdge  = c > 0 ? ("their right", RightColour) : ("their left", LeftColour);
        var y = origin.Y + size.Y - ImGui.GetTextLineHeight() - 6f;
        dl.AddText(new Vector2(origin.X + 8f, y), ImGui.GetColorU32(leftEdge.Item2), leftEdge.Item1);
        var w = ImGui.CalcTextSize(rightEdge.Item1).X;
        dl.AddText(new Vector2(origin.X + size.X - w - 8f, y), ImGui.GetColorU32(rightEdge.Item2), rightEdge.Item1);
    }

    private delegate Vector2 Projector(Vector3 b, out float depth);

    private void Mark(ImDrawListPtr dl, IReadOnlyList<BoneNode> bones, string name, string label,
                      Projector toScreen, Palette p, Vector4? colour = null)
    {
        if (string.IsNullOrEmpty(name) || !byName.TryGetValue(name, out var i)) return;
        var s = toScreen(body[i], out _);
        var col = ImGui.GetColorU32(colour ?? p.Signal);
        dl.AddCircleFilled(s, 5f, col, 16);
        dl.AddCircle(s, 9f, col, 20, 2f);
        var tag = label.Length > 0 ? $"{label}  {bones[i].Name}" : bones[i].Name;
        var at = s + new Vector2(11f, -ImGui.GetTextLineHeight() - 2f);
        var ts = ImGui.CalcTextSize(tag);
        dl.AddRectFilled(at - new Vector2(3f, 1f), at + ts + new Vector2(3f, 1f), ImGui.GetColorU32(p.Ink with { W = 0.85f }), 3f);
        dl.AddText(at, col, tag);
    }

    private void HandleInput(bool hovered, bool active, Vector2 size)
    {
        var io = ImGui.GetIO();
        if (ImGui.IsItemActivated()) dragged = false;

        // A drag turns (left) or moves (right) the view; a click without one picks.
        if (active && (ImGui.IsMouseDragging(ImGuiMouseButton.Left, 3f) || ImGui.IsMouseDragging(ImGuiMouseButton.Right, 3f)))
        {
            dragged = true;
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                yaw += io.MouseDelta.X * 0.01f;
                pitch = Math.Clamp(pitch + io.MouseDelta.Y * 0.01f, -1.4f, 1.4f);
            }
            else
            {
                pan += io.MouseDelta;
            }
        }

        if (hovered && io.MouseWheel != 0f)
        {
            // Zoom about the mouse.
            var mid = ImGui.GetItemRectMin() + size * 0.5f;
            var at = ImGui.GetMousePos() - mid - pan;
            var next = Math.Clamp(zoom * MathF.Pow(1.15f, io.MouseWheel), 0.5f, 12f);
            pan -= at * (next / zoom - 1f);
            zoom = next;
        }
    }

    /// Body coordinates to (screen right, screen up, towards the viewer).
    /// At yaw 0 the viewer faces the character, so their left is on screen
    /// right; turning the yaw walks the viewer round to their right side.
    private Vector3 Turn(Vector3 b, out float depth)
    {
        float cy = MathF.Cos(yaw), sy = MathF.Sin(yaw);
        var x = b.X * cy + b.Z * sy;
        var z = -b.X * sy + b.Z * cy;
        float cp = MathF.Cos(pitch), sp = MathF.Sin(pitch);
        var y = b.Y * cp - z * sp;
        depth = b.Y * sp + z * cp;
        return new Vector3(x, y, depth);
    }

    private static float Fade(float depth, float height) => Math.Clamp(0.5f + depth / MathF.Max(height * 0.25f, 0.05f), 0f, 1f);

    private bool Shown(in BoneNode b)
        => (ShowFace || b.Partial == 0) && (ShowHelpers || !IsHelper(b.Name));

    private int ShownParent(IReadOnlyList<BoneNode> bones, int i)
    {
        var name = bones[i].Parent;
        for (var guard = 0; name != null && guard < 64; guard++)
        {
            if (!byName.TryGetValue(name, out var j)) return -1;
            if (Shown(bones[j])) return j;
            name = bones[j].Parent;
        }

        return -1;
    }

    private static bool IsHelper(string name) => name.StartsWith("n_", StringComparison.Ordinal);

    /// -1 their left, 1 their right, 0 the middle, by the bone's name.
    private static int Side(string name)
        => name.EndsWith("_l", StringComparison.OrdinalIgnoreCase) ? -1
         : name.EndsWith("_r", StringComparison.OrdinalIgnoreCase) ? 1
         : 0;

    /// The centre, axes and size to draw in. Left is the character's own
    /// left and forward where they face. Works for any skeleton: humanoid
    /// bones (spine, shoulders) are used where present, and anything else
    /// falls back to the world's up and to whichever left/right bone pairs
    /// it has. `extent` is the figure's largest span, so long bodies
    /// (mounts, monsters) fit as well as tall ones.
    internal static bool Frame(IReadOnlyList<BoneNode> bones, Vector3 facing, out Vector3 centre,
                              out Vector3 left, out Vector3 up, out Vector3 fwd, out float extent)
    {
        centre = left = up = fwd = default;
        extent = 0f;
        if (bones.Count == 0) return false;

        Vector3? Find(params string[] names)
        {
            foreach (var n in names)
                foreach (var b in bones)
                    if (b.Name == n) return b.Xf.Pos;
            return null;
        }

        // Up along the spine for anything with one, so a figure lying or
        // sitting down is still drawn upright; the world's up otherwise.
        up = Vector3.UnitY;
        if (Find("j_kosi", "n_hara", "j_sebo_a") is { } hip && Find("j_kubi", "j_sebo_c", "j_sebo_b") is { } neck &&
            (neck - hip).LengthSquared() > 1e-4f)
            up = Vector3.Normalize(neck - hip);

        // Their left: the sum of every left-minus-right pair of the main
        // skeleton, which every race and most monsters have some of.
        var lr = Vector3.Zero;
        var pos = new Dictionary<string, Vector3>(bones.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var b in bones)
            if (b.Partial == 0) pos.TryAdd(b.Name, b.Xf.Pos);
        foreach (var (name, at) in pos)
            if (Side(name) < 0 && pos.TryGetValue(name[..^1] + (name[^1] == 'L' ? "R" : "r"), out var other))
                lr += at - other;
        lr -= up * Vector3.Dot(lr, up);

        fwd = facing - up * Vector3.Dot(facing, up);
        if (fwd.LengthSquared() < 1e-6f) fwd = Vector3.Cross(lr, up);
        if (fwd.LengthSquared() < 1e-6f) fwd = MathF.Abs(up.Z) < 0.9f ? Vector3.Cross(up, Vector3.UnitZ) : Vector3.UnitX;
        fwd = Vector3.Normalize(fwd);

        // Square to the other two, on the side the names say when they say.
        var square = Vector3.Normalize(Vector3.Cross(up, fwd));
        left = lr.LengthSquared() > 1e-8f && Vector3.Dot(lr, square) < 0f ? -square : square;

        // The box around the main skeleton (every bone, if it has none).
        var any = false;
        foreach (var b in bones) any |= b.Partial == 0;
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (var b in bones)
        {
            if (any && b.Partial != 0) continue;
            var d = b.Xf.Pos;
            var v = new Vector3(Vector3.Dot(d, left), Vector3.Dot(d, up), Vector3.Dot(d, fwd));
            lo = Vector3.Min(lo, v);
            hi = Vector3.Max(hi, v);
        }

        var c = (lo + hi) * 0.5f;
        centre = left * c.X + up * c.Y + fwd * c.Z;
        var span = hi - lo;
        // A little room for the head and the dots past the outermost bones.
        extent = MathF.Max(span.Y, MathF.Max(span.X, span.Z)) * 1.08f;
        return extent > 0.01f;
    }

    // ================= names =================

    private static readonly (string Prefix, string What)[] Parts =
    {
        ("j_kosi", "Waist / pelvis"),
        ("n_hara", "Body root (belly)"),
        ("j_sebo_a", "Spine, lower"),
        ("j_sebo_b", "Spine, middle"),
        ("j_sebo_c", "Spine, upper"),
        ("j_kubi", "Neck"),
        ("j_kao", "Head"),
        ("j_sako", "Collarbone"),
        ("j_mune", "Breast"),
        ("j_ude_a", "Upper arm"),
        ("j_ude_b", "Forearm"),
        ("n_hkata", "Shoulder helper"),
        ("n_hhiji", "Elbow helper"),
        ("n_hte", "Wrist helper"),
        ("j_te", "Hand"),
        ("j_oya", "Thumb"),
        ("j_hito", "Index finger"),
        ("j_naka", "Middle finger"),
        ("j_kusu", "Ring finger"),
        ("j_ko_", "Little finger"),
        ("j_asi_a", "Thigh"),
        ("j_asi_b", "Knee"),
        ("j_asi_c", "Shin"),
        ("j_asi_d", "Foot"),
        ("j_asi_e", "Toes"),
        ("j_sk_", "Skirt or cloth"),
        ("j_kami", "Hair"),
        ("j_mimi", "Ear"),
        ("j_f_", "Face"),
        ("iv_shiri", "Buttock (IVCS)"),
        ("iv_c_mune", "Breast (IVCS)"),
        ("iv_kuritto", "Clitoris (IVCS)"),
        ("iv_omanko", "Vulva (IVCS)"),
        ("iv_inshin", "Labia (IVCS)"),
        ("iv_ochinko", "Penis (IVCS)"),
        ("iv_funyachin", "Penis, soft (IVCS)"),
        ("iv_kougan", "Testicles (IVCS)"),
        ("iv_", "IVCS body bone"),
        ("n_", "Helper bone"),
    };

    /// A plain description of a bone, such as "Thigh, their left"; empty
    /// when the name isn't one we know.
    public static string Describe(string name)
    {
        // Tails are named n_sippo_* or j_sippo_*: before the helper rule.
        var what = name.Contains("sippo", StringComparison.Ordinal) ? "Tail" : string.Empty;
        if (what.Length == 0)
            foreach (var (prefix, w) in Parts)
                if (name.StartsWith(prefix, StringComparison.Ordinal)) { what = w; break; }
        if (what.Length == 0) return string.Empty;

        return Side(name) switch
        {
            < 0 => $"{what}, their left",
            > 0 => $"{what}, their right",
            _   => what,
        };
    }
}
