using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Configuration;

namespace BoneCensor;

/// Legacy (v2): how one region was painted before effect stacks. Only read
/// by Migrate. Values are fixed so old configs still deserialize.
public enum CensorMode
{
    Blur = 0,
    Mosaic = 1,
    Solid = 2,
    Sticker = 3,
}

/// Who gets censored. These four names are what CensorRenderer.ShouldCensor
/// switches on -- do not rename them without editing that switch.
public enum TargetFilter
{
    Everyone = 0,
    EveryoneButMe = 1,
    Whitelist = 2,
    Blacklist = 3,
}

/// Which frame a rule's Offset is interpreted in.
public enum OffsetSpace { World, Body, BoneLocal }

/// Whether regions are also drawn around the actual skin under them.
public enum MeshCoverMode
{
    Off = 0,
    /// Draw the mesh cover and the rule's sphere. Safest.
    AddToSphere = 1,
    /// Mesh cover only, sphere as a fallback while it isn't available.
    ReplaceSphere = 2,
}

/// Where an auto-fit measurement comes from.
public enum FitSource
{
    /// Try vertices, fall back to the bone box. Recommended.
    Auto = 0,
    /// The per-bone AABB the game ships in the .mdl. Always available.
    BoneBox = 1,
    /// Decoded mesh vertices. Tighter, but not every model decodes.
    Vertices = 2,
}


[Serializable]
public class Configuration : IPluginConfiguration
{
    /// What Migrate brings older configs up to.
    public const int CurrentVersion = 5;

    public int Version { get; set; } = CurrentVersion;

    // ================= master =================

    public bool Enabled = true;
    public bool DisableInCutscene = true;
    public bool DisableInGpose = false;

    /// Draw the censor into the game's frame before its UI, so hotbars,
    /// chat and nameplates stay on top (UnderUi). Off: an overlay over
    /// everything, as before. Falls back to that when the game's renderer
    /// can't be hooked. On for new installs (2026-12-18), since mesh cover's
    /// GPU paths (what's in front, posed silhouettes) only run this way;
    /// saved settings keep their own value.
    public bool DrawUnderGameUi = true;

    /// With DrawUnderGameUi: under the nameplates too, not only the rest of
    /// the UI (GameRender's two points in the frame).
    public bool UnderNameplates = true;

    /// Draws bone / offset / body-axis markers for calibration.
    public bool DebugMarkers = false;

    /// Debug tab: draws your target's fitted skin points (FitPins).
    public bool ShowFitPoints = false;

    /// Cover the whole character when the skeleton can't be read.
    public bool FailSafeFullBody = true;

    /// On/off entry in the server info bar; click to toggle.
    public bool ShowInStatusBar = true;

    /// Settings window: show the settings most setups never need. Only
    /// changes what's shown; hidden settings still apply.
    public bool ShowAdvanced = false;

    /// The notice about how BoneCensor is made (by AI) has been read and
    /// closed. Until then it opens with the settings window, which opens by
    /// itself when the plugin loads.
    public bool SeenAiNotice = false;

    /// The settings window's look (see Palette): a built-in theme's name,
    /// "file:NAME" for a theme file in the themes folder, or "custom" for the
    /// two colours below.
    public string Theme = "redaction";
    public Vector3 CustomBackground = new(0.082f, 0.075f, 0.11f);
    public Vector3 CustomAccent = new(1f, 0.29f, 0.17f);

    /// The window's typefaces (titles, small capitals, other text), and how
    /// a page's title appears.
    public TitleFont TitleFont = TitleFont.Serif;
    public LabelFont LabelFont = LabelFont.MartianMono;
    public TextFont TextFont = TextFont.Dalamud;
    public RevealMode Reveal = RevealMode.Ascii;


    // ================= debug / logging =================

    /// Periodic one-line occlusion summary in the Dalamud log.
    public bool DebugLogging = false;

    /// Seconds between summary lines.
    public float DebugLogInterval = 2f;

    /// Per-region occlusion decisions, capped at 8 lines per frame. Noisy.
    public bool DebugVerboseOcclusion = false;

    /// Prints the occlusion verdict next to each debug marker on screen.
    public bool DebugShowReasonText = true;

    // ================= mesh auto-fit =================

    /// Fit every censored character's regions to their own model by itself,
    /// for rules with AutoFit on. Fits live in memory only.
    public bool AutoFitEveryone = true;

    public FitSource FitSource = FitSource.Auto;

    /// Bone boxes bound everything weighted to the bone, so they over-cover on
    /// large bones like j_kosi. Pull them in by this factor.
    public float FitBoxShrink = 0.85f;

    /// Select vertices by skin weight rather than proximity.
    public bool FitUseWeights = true;
    public float FitWeightThreshold = 0.15f;

    /// Fall back to a spatial cone when weight selection finds too little.
    public bool FitSpatialFallback = true;
    public float FitGatherRadius = 0.25f;
    public float FitConeDegrees = 35f;

    /// Percentile of the measured distances taken as "the surface".
    public float FitPercentile = 0.9f;

    /// Inflate the fitted radius by this factor.
    public float FitPadding = 1.05f;

    public int FitMinSamples = 12;


    // ================= mesh coverage =================

    public MeshCoverMode MeshCover = MeshCoverMode.AddToSphere;

    /// Skin within Radius x this of the region centre belongs to the region.
    public float MeshSelectScale = 1.3f;

    /// Added around the posed skin points, in metres.
    public float MeshCoverPadding = 0.015f;

    /// Paint arms and hands back over a region they pass in front of, the
    /// character's own or anyone's nearby, so only the skin around them
    /// stays censored.
    public bool MeshCoverShowArms = false;

    /// The same for legs and feet.
    public bool MeshCoverShowLegs = false;

    /// The same for the head and hair.
    public bool MeshCoverShowHead = false;

    /// The same for anyone else's whole body in front of a region (only
    /// drawing under the UI): their own censored regions stay censored.
    public bool MeshCoverShowOthers = false;

    /// The parts of a body painted back when in front of a region.
    internal FrontParts FrontPartsOn()
        => (MeshCoverShowArms ? FrontParts.Arms : FrontParts.None) |
           (MeshCoverShowLegs ? FrontParts.Legs : FrontParts.None) |
           (MeshCoverShowHead ? FrontParts.Head : FrontParts.None);

    /// Whether anything at all is painted back when in front of a region.
    public bool ShowsInFront() => FrontPartsOn() != FrontParts.None || MeshCoverShowOthers;

    /// Under the UI, arms are found on the GPU against the game's own depth.
    /// This finds them on the CPU instead, as on the overlay: against the
    /// posed models near each region.
    public bool ArmsOnCpu = false;

    /// On the GPU: how far (metres) the posed arm may be from the depth the
    /// game drew there and still count as what's on screen.
    public float ArmDepthMatch = 0.03f;

    /// On the GPU: how wide (px) the arm's edge stays censored.
    public float ArmEdge = 3f;

    /// On the GPU: compare with the game's ViewPosition target, not its
    /// depth buffer (for testing which one is right where we draw).
    public bool ArmsReadViewPosition = false;

    /// On the GPU: draw the arms over the frame, coloured by the depth test.
    public bool ArmsDebugView = false;

    /// Don't censor a region when only visible, opaque cloth is under it.
    /// Off by default: it trades certainty for fewer blurs.
    public bool SkipClothedRegions = false;

    /// Rays (of 25) allowed to hit skin in a region that still counts as
    /// clothed. Hems catch a few; 0 is strictest.
    public int ClothedSkinTolerance = 3;


    // ================= who =================

    public TargetFilter Filter = TargetFilter.EveryoneButMe;

    /// Legacy (v1): self-censoring now follows the filter alone. Only read by
    /// Migrate, kept so old configs still deserialize into it.
    public bool CensorSelf = false;

    /// Exact character names for the Whitelist / Blacklist filters.
    /// ShouldCensor uses List.Contains, so matching is case sensitive.
    public List<string> NameList = new();

    /// Only censor player characters, and the copies of them cutscenes and
    /// group pose use; NPCs are skipped before the filter above runs.
    public bool PlayersOnly = true;

    /// Moodle titles: characters showing one are censored whatever the
    /// filter says. Only while Moodles.Enabled is on. See MoodleMatch.
    public List<string> MoodlesCensor = new();

    /// Moodle titles: characters showing one aren't censored, unless they
    /// also show one of MoodlesCensor. Only while Moodles.Enabled is on.
    public List<string> MoodlesSkip = new();

    // ================= performance =================

    public float MaxDistance = 30f;
    public int MaxRegionsPerFrame = 64;

    /// Characters the region cap leaves out, or leaves partly done, get a
    /// plain full-body blur instead of nothing.
    public bool CoverPastCap = true;

    // ================= paint =================

    /// Layers for every rule that has none of its own, bottom first. Starts
    /// empty and is filled by Default() or Migrate: a list field initialiser
    /// would be appended to, not replaced, when the config loads.
    public List<CensorEffect> DefaultEffects = new();

    /// Named stacks rules can link to.
    public List<CensorStyle> Styles = new();

    /// The rule's own layers, else its linked style's, else the default.
    public List<CensorEffect> EffectsFor(CensorRule rule)
    {
        if (rule.Effects.Count > 0) return rule.Effects;
        if (rule.StyleId != Guid.Empty)
            foreach (var st in Styles)
                if (st.Id == rule.StyleId) return st.Effects;
        return DefaultEffects;
    }

    public CensorStyle? StyleById(Guid id) => id == Guid.Empty ? null : Styles.Find(st => st.Id == id);

    // Legacy (v2) shared paint settings below, only read by Migrate.

    public float BlurStrength = 4f;

    /// MUST be Vector4: AddBlurBehind takes tintColor as Vector4 (RGBA 0..1).
    public Vector4 Tint = new(0f, 0f, 0f, 0.25f);

    /// Grain laid over the blur to hide banding. Library default is 0.17.
    public float NoiseOpacity = 0.17f;

    /// Fill for CensorMode.Solid, and the fallback when a sticker won't load.
    /// Stays a packed uint because the renderer passes it to GetColorU32(uint).
    public uint SolidColor = 0xFF000000;

    /// Mosaic cell size in screen pixels.
    public float MosaicCell = 12f;

    /// Alpha of the grid lines drawn between mosaic cells. 0 = none.
    public float MosaicGridAlpha = 0.25f;

    // ================= occlusion =================

    public OcclusionMode Occlusion = OcclusionMode.Backface;

    /// Extra tolerance past the silhouette edge. Higher = more censoring.
    public float BackfaceSlack = 0.10f;

    /// Stop the ray short of the surface so the character's own collision
    /// volume cannot report itself as an occluder.
    public float RayEpsilon = 0.25f;

    /// Consecutive fully-occluded frames before hiding. Revealing is instant.
    public int HideAfterFrames = 3;

    public int RaysPerFrame = 40;

    /// BG collision layer mask. A collider is skipped when mask AND collider
    /// == 0, so try 2147483647 if walls aren't blocking.
    public int RayLayerMask = 1;

    // ================= bodies =================

    public RaceMask Races = RaceMask.All;
    public GenderFilter Gender = GenderFilter.Any;

    /// Censor only characters with this, read from their models. See Genitals.
    public GenitalFilter Genitals = GenitalFilter.Any;

    public byte MinBust = 0;

    /// If the customize array can't be read, censor anyway (safe default).
    public bool SkipUnknownRace = false;


    // ================= rules =================

    public List<CensorRule> Rules = new();

    // ================= control =================

    /// Someone else setting parts of these settings with signed codes.
    public ControlSettings Control = new();

    // ================= moodles =================

    /// Using the Moodles plugin; all off by default.
    public MoodleSettings Moodles = new();

    // ================= profiles =================

    /// Saved who, regions and looks to switch between.
    public List<Profile> Profiles = new();

    /// The profile last switched to, by hand or by moodle; empty for none.
    /// Only for showing which one it was: the settings may have changed since.
    public Guid LastProfile = Guid.Empty;

    public void Save() => Svc.Pi.SavePluginConfig(this);

    /// Brings an older saved config up to the current Version. True when it
    /// changed anything, so the caller saves.
    public bool Migrate()
    {
        if (Version >= CurrentVersion) return false;

        if (Version < 2)
        {
            // v1 required CensorSelf on top of the filter, which made
            // EveryoneButMe + CensorSelf the same as Everyone.
            if (CensorSelf && Filter == TargetFilter.EveryoneButMe) Filter = TargetFilter.Everyone;
            CensorSelf = false;
        }

        if (Version < 3)
        {
            // v3: one mode per rule plus shared settings became effect stacks.
            // Blur rules use the default stack, which is the old blur.
            DefaultEffects.Clear();
            DefaultEffects.Add(LegacyEffect(CensorMode.Blur, string.Empty));
            foreach (var rule in Rules)
            {
                rule.Effects.Clear();
                if (rule.Mode != CensorMode.Blur) rule.Effects.Add(LegacyEffect(rule.Mode, rule.StickerPath));
            }
        }

        if (Version < 4)
        {
            // v4: live control's secret is made for each player controlled,
            // and the relay protocol changed with it, so a secret from
            // before is no use. Pasted codes keep working.
            var c = Control;
            c.IssuedKey = c.ControllerKey;
            if (c.ControllerSecret.Length > 0)
            {
                c.ControllerSecret = string.Empty;
                c.Live = false;
                c.History.Add(new ControlEvent
                {
                    At = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    What = "Live control was updated: ask your controller for a new key and pair with it again " +
                           "to get their codes live. Pasted codes still work.",
                });
            }
        }

        if (Version < 5)
        {
            // v5: pairing keys carry the codes mailbox's key, and codes say
            // who they're for, so an older pairing can't apply new codes.
            // Release it, so nothing stays locked with no way to change it.
            var c = Control;
            if (c.ControllerKey.Length > 0)
            {
                ControlCodes.Release(this, "BoneCensor's pairing changed, so you were released: ask " +
                                           $"{ControlCodes.Who(this)} to update and copy you a new pairing key.");
                c.Live = false;
            }
        }

        Version = CurrentVersion;
        return true;
    }

    private CensorEffect LegacyEffect(CensorMode mode, string stickerPath)
    {
        var solid = new Vector4((SolidColor & 0xFF) / 255f, ((SolidColor >> 8) & 0xFF) / 255f,
                                ((SolidColor >> 16) & 0xFF) / 255f, ((SolidColor >> 24) & 0xFF) / 255f);
        return new CensorEffect
        {
            Kind = mode switch
            {
                CensorMode.Mosaic  => EffectKind.Mosaic,
                CensorMode.Solid   => EffectKind.Box,
                CensorMode.Sticker => EffectKind.Sticker,
                _                  => EffectKind.Blur,
            },
            BlurStrength = BlurStrength,
            Tint = Tint,
            Grain = NoiseOpacity,
            CellSize = MosaicCell,
            GridAlpha = MosaicGridAlpha,
            Color = solid,
            Path = stickerPath,
            KeepAspect = false,
        };
    }

    public static Configuration Default()
    {
        var c = new Configuration();
        c.DefaultEffects.Add(new CensorEffect());

        c.Rules.Add(new CensorRule
        {
            Name = "Chest (left)",
            BoneA = "j_mune_l",
            Space = OffsetSpace.Body,
            Offset = new Vector3(0f, 0f, 0.055f),
            Radius = 0.055f,
            BustSensitivity = 0.4f,
        });

        c.Rules.Add(new CensorRule
        {
            Name = "Chest (right)",
            BoneA = "j_mune_r",
            Space = OffsetSpace.Body,
            Offset = new Vector3(0f, 0f, 0.055f),
            Radius = 0.055f,
            BustSensitivity = 0.4f,
        });

        c.Rules.Add(new CensorRule
        {
            Name = "Groin",
            BoneA = "j_kosi",
            Space = OffsetSpace.Body,
            Offset = new Vector3(0f, -0.06f, 0.05f),
            Radius = 0.07f,
            BustSensitivity = 0f,
        });

        return c;
    }
}

/// MUST be a class, not a struct -- both the UI and the renderer take
/// `var rule = cfg.Rules[i]`, which would hand out copies of a struct.
[Serializable]
public class CensorRule
{
    /// Stable identity for per-region state (occlusion, fit results), so
    /// deleting or reordering rules never hands state to the wrong rule.
    public Guid Id = Guid.NewGuid();

    public string Name = "New region";
    public bool Enabled = true;

    // ---- placement ----

    public string BoneA = "j_mune_l";

    /// Optional. When set and present, the region is drawn as a capsule A->B.
    public string BoneB = string.Empty;

    /// Optional. When set, the region sits on this picked spot of the mesh
    /// instead of at BoneA + Offset, which become the fallback for bodies the
    /// spot can't be found on. BoneB is ignored.
    public SurfaceAnchor? Anchor;

    public OffsetSpace Space = OffsetSpace.Body;
    public Vector3 Offset = new(0f, 0f, 0.05f);
    public float Radius = 0.05f;

    /// Follow the bone's live scale, which already includes Customize+.
    /// Body-space offsets only follow the bone's own scale, since torso length
    /// already tracks character height.
    public bool ScaleWithBone = true;

    /// Flip Offset.X for bones ending in "_r". Leave off when left and right
    /// are defined as separate rules.
    public bool MirrorRight = false;

    /// Covers this body part on both sides and on whichever bones each
    /// skeleton has for it, from Bone A's side and offset. See RuleSides.
    public bool Blanket = false;

    /// Draw this region only on this body type. Any = everyone.
    public GenderFilter BodyType = GenderFilter.Any;

    // ---- a blanket rule's copies only (RuleSides); never saved ----

    /// Offset.X is flipped: the copy is on the side opposite the one the
    /// offset was written for.
    internal bool FlipX;

    /// Bones that, when the skeleton has one, stand in for this copy's.
    internal string[]? Before;

    /// A shallow copy: lists and overrides are shared, for reading only.
    internal CensorRule Copy() => (CensorRule)MemberwiseClone();

    /// Whether this rule is for this character's body type; an unknown
    /// one passes.
    public bool ForBodyType(in CharacterTraits t)
        => BodyType == GenderFilter.Any || !t.Valid ||
           (BodyType == GenderFilter.FeminineOnly ? t.Gender == 1 : t.Gender == 0);

    /// Fitted to each character's model automatically while
    /// Configuration.AutoFitEveryone is on. Bone A only, so not on capsules;
    /// a player override still wins.
    public bool AutoFit = true;

    /// 0 = ignore the vanilla bust slider. ~0.4 works well on chest rules.
    public float BustSensitivity = 0f;

    /// Per-race offset overrides. Key is CharacterTraits.Key ("race:gender").
    /// Stored in this rule's Space.
    public Dictionary<string, Vector3> Overrides = new();

    /// Per-player overrides, which win over race overrides. Key is
    /// PlayerKey.For ("Name@World").
    public Dictionary<string, PlayerOverride> Players = new();

    public Vector3 OffsetFor(in CharacterTraits t)
        => t.Valid && Overrides.TryGetValue(t.Key, out var o) ? o : Offset;

    // ---- appearance ----

    /// This rule's own layers, bottom first. Empty = its style's.
    public List<CensorEffect> Effects = new();

    /// Linked CensorStyle, when Effects is empty. Empty Guid, or a style
    /// that was deleted, means the default stack.
    public Guid StyleId = Guid.Empty;

    public RegionShape Shape = RegionShape.Circle;

    /// What this region covers, so sticker and caption layers can prefer
    /// the ones meant for it. Any = no preference.
    public RulePart Part = RulePart.Any;

    /// Draw this region only on characters who have this. See Genitals.
    public GenitalFilter OnlyIf = GenitalFilter.Any;

    /// Draw this region only when at least this percentage of what's under
    /// it is skin, measured from the equipped models. 0 = always. Until
    /// that's known, it's drawn.
    public int MinSkinPercent = 0;

    /// Legacy (v2), only read by Migrate.
    public CensorMode Mode = CensorMode.Blur;

    /// Legacy (v2), only read by Migrate.
    public string StickerPath = string.Empty;
}

/// One player's version of a rule, for bodies the defaults don't fit. Carries
/// its own Space so refitting the rule never invalidates it.
[Serializable]
public class PlayerOverride
{
    /// Off skips this rule for this player only.
    public bool Enabled = true;

    public OffsetSpace Space = OffsetSpace.Body;
    public Vector3 Offset;
    public float Radius = 0.05f;
}

/// A spot picked on a character's surface. It is found again on any body
/// through its texture coordinate, so it doesn't need a bone of its own.
[Serializable]
public class SurfaceAnchor
{
    /// First UV set at the picked point.
    public Vector2 Uv;

    /// Shader of the picked material (skin.shpk, iris.shpk, ...). Only
    /// triangles drawn with it are searched.
    public string Shader = "skin.shpk";

    /// Model slot it was picked on. Preferred when several models carry the UV.
    public int Slot = -1;

    /// Bind-pose position at pick time, in model space. Decides between
    /// copies of the UV, e.g. mirrored halves sharing one texture.
    public Vector3 BindHint;
}
