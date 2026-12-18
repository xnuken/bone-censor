using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace BoneCensor;

/// Parts of the settings a controller can own.
[Flags]
public enum ControlAreas
{
    None = 0,
    /// Who and when: the filter, name list, players only, body filters,
    /// cutscene and group pose, and whole-body cover.
    Who = 1,
    /// Which regions there are and whether each is on, and its body part.
    /// Placement and overrides always stay the player's.
    Regions = 2,
    /// The default stack, styles, and each region's shape and style.
    Looks = 4,
    All = Who | Regions | Looks,
}

/// Letting someone else set parts of your settings, with nothing but text
/// pasted between the two players and no server.
///
/// The controller has a key pair; the player they control trusts its public
/// half once ("pairing"), along with a pairing secret made for them alone.
/// The controller's control codes carry settings and an Ed25519 signature
/// over them, so only codes made with the paired key are applied, and a code
/// that's been edited, is older than the last one applied, or says it was
/// made more than a day from now, is refused. Each code also lists a tag for
/// each person it was made for (LiveControl.Tag), so it can't be passed on to
/// someone else the same controller controls, or to someone they removed.
/// Codes hold settings only, never who either player is.
///
/// The crypto is BouncyCastle's, in managed code: .NET's ECDsa goes through
/// Windows' CNG, which Wine doesn't implement for it, so it fails on Linux
/// and macOS.
internal static class ControlCodes
{
    /// A pairing key: the controller's public key, the pairing secret made
    /// for one player alone, and the public key of their codes mailbox on
    /// the relay (see LiveControl), which only the controller can write to.
    public const string LiveKeyPrefix = "BCKEY4:";

    /// Pairing keys from older BoneCensors, no longer accepted: a key alone
    /// (1), with a secret shared by everyone a controller controlled (2), and
    /// with a secret of their own but a mailbox anyone with it could write
    /// to (3).
    public static readonly string[] OldKeyPrefixes = { "BCKEY1:", "BCKEY2:", "BCKEY3:" };
    public const string Prefix = "BCCTRL1:";

    /// The code format: 2 lists who each code is for.
    private const int CodeVersion = 2;

    /// Codes issued further ahead than this are refused, so a controller
    /// whose clock is wrong can't make every later code look older.
    public const long MaxFutureMs = 24 * 3600 * 1000;

    private const int MaxInput = 1024 * 1024;
    private const int MaxJson = 8 * 1024 * 1024;
    private const int MaxNames = 256;
    private const int MaxHistory = 20;

    internal sealed class Payload
    {
        public int V = CodeVersion;
        public string From = string.Empty;

        /// LiveControl.Tag of each person the code is for.
        public List<string> To = new();
        public long Issued;
        public ControlAreas Areas;

        /// When control ends (Unix ms), or 0 for when it's released. Each
        /// code applied sets it again.
        public long Until;

        public WhoSettings? Who;
        public List<CensorRule> Rules = new();
        public List<CensorStyle> Styles = new();
        public List<CensorEffect> DefaultEffects = new();
    }

    // ---- keys ----

    public static Ed25519PrivateKeyParameters NewKey() => new(new SecureRandom());

    /// A key saved with SaveKey.
    public static Ed25519PrivateKeyParameters LoadKey(byte[] saved) => new(saved);

    public static byte[] SaveKey(Ed25519PrivateKeyParameters key) => key.GetEncoded();

    private static string Public(Ed25519PrivateKeyParameters key)
        => Convert.ToBase64String(key.GeneratePublicKey().GetEncoded());

    /// The pairing key to give one player being controlled: the public half
    /// of `key`, their pairing secret, and their codes mailbox's key.
    public static string KeyCode(Ed25519PrivateKeyParameters key, byte[] secret)
        => LiveKeyPrefix + Public(key) + "." + Convert.ToBase64String(secret) + "." +
           Convert.ToBase64String(LiveControl.CodesBoxKey(key, secret));

    /// A pairing key, checked: the controller's key, the pairing secret and
    /// the codes mailbox's key, each in base64.
    public static bool TryReadKey(string? text, out string key, out string secret, out string box, out string error)
    {
        key = secret = box = error = string.Empty;
        text = text?.Trim() ?? string.Empty;
        foreach (var old in OldKeyPrefixes)
            if (text.StartsWith(old, StringComparison.Ordinal))
            {
                error = "that key is from an older BoneCensor - ask them to update and copy you a new one";
                return false;
            }

        if (!text.StartsWith(LiveKeyPrefix, StringComparison.Ordinal))
        {
            error = text.StartsWith(Prefix, StringComparison.Ordinal)
                ? "that's a control code, not a pairing key - pair with their pairing key first, then apply codes"
                : "that isn't a pairing key (it should start with " + LiveKeyPrefix + ")";
            return false;
        }

        try
        {
            var parts = text[LiveKeyPrefix.Length..].Split('.');
            if (parts.Length != 3) throw new FormatException();
            PublicKey(parts[0]);
            if (Convert.FromBase64String(parts[1]).Length != LiveControl.SecretSize) throw new FormatException();
            PublicKey(parts[2]);
            (key, secret, box) = (parts[0], parts[1], parts[2]);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            error = "that key is damaged or incomplete - copy it again";
            return false;
        }
    }

    /// Short and readable, for two players to compare by eye that they
    /// have the same key.
    public static string Fingerprint(string key)
    {
        try
        {
            var bytes = Convert.FromBase64String(key);
            var sha = new Sha256Digest();
            sha.BlockUpdate(bytes, 0, bytes.Length);
            var hash = new byte[sha.GetDigestSize()];
            sha.DoFinal(hash, 0);
            var hex = Convert.ToHexString(hash, 0, 8);
            return $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..]}";
        }
        catch (FormatException)
        {
            return "????";
        }
    }

    public static string Fingerprint(Ed25519PrivateKeyParameters key) => Fingerprint(Public(key));

    /// Throws ArgumentException for anything but a 32-byte key.
    private static Ed25519PublicKeyParameters PublicKey(string key)
    {
        var bytes = Convert.FromBase64String(key);
        if (bytes.Length != Ed25519PublicKeyParameters.KeySize) throw new ArgumentException("not an Ed25519 key");
        return new Ed25519PublicKeyParameters(bytes);
    }

    // ---- codes ----

    /// A control code for the people with these pairing secrets, setting
    /// `areas` of their settings to those in `cfg`, with control ending at
    /// `until` (Unix ms), or 0 for never.
    public static string Create(Ed25519PrivateKeyParameters key, string from, ControlAreas areas, Configuration cfg,
                                long issued, IEnumerable<byte[]> to, long until = 0)
    {
        var p = new Payload
        {
            From = StyleShare.Clip(from.Trim(), 32), Issued = issued, Areas = areas & ControlAreas.All,
            Until = Math.Max(0, until),
        };
        foreach (var secret in to) p.To.Add(LiveControl.Tag(secret));
        // Sorted, so the order doesn't tell anyone where they are in the list.
        p.To.Sort(StringComparer.Ordinal);

        if ((areas & ControlAreas.Who) != 0) p.Who = WhoSettings.From(cfg);

        if ((areas & (ControlAreas.Regions | ControlAreas.Looks)) != 0)
        {
            // Rules travel as setup sharing has them, without player
            // overrides, with every style when looks are sent and otherwise
            // only those the rules link to.
            var linked = new HashSet<Guid>();
            foreach (var r in cfg.Rules)
            {
                var copy = SetupShare.Copy(r);
                copy.Players.Clear();
                foreach (var e in copy.Effects) e.Path = StickerPaths.Store(e.Path);
                p.Rules.Add(copy);
                if (r.Effects.Count == 0) linked.Add(r.StyleId);
            }

            foreach (var st in cfg.Styles)
            {
                if ((areas & ControlAreas.Looks) == 0 && !linked.Contains(st.Id)) continue;
                var copy = SetupShare.Copy(st);
                foreach (var e in copy.Effects) e.Path = StickerPaths.Store(e.Path);
                p.Styles.Add(copy);
            }
        }

        if ((areas & ControlAreas.Looks) != 0)
            foreach (var e in cfg.DefaultEffects)
            {
                var c = e.Clone();
                c.Path = StickerPaths.Store(c.Path);
                p.DefaultEffects.Add(c);
            }

        var json = JsonConvert.SerializeObject(p, StyleShare.Settings);
        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(json));
        var packed = buffer.ToArray();

        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(packed, 0, packed.Length);
        return Prefix + Convert.ToBase64String(packed) + "." + Convert.ToBase64String(signer.GenerateSignature());
    }

    /// The code in `text`, if it was signed with `controllerKey`, is for the
    /// player with pairing secret `secret` (base64), is newer than
    /// `lastIssued` and not from more than a day after `nowMs`, and its time
    /// isn't up; checked and clamped. Or why it can't be used.
    public static bool TryRead(string? text, string controllerKey, string secret, long lastIssued, long nowMs,
                               out Payload payload, out string error)
    {
        payload = new Payload();
        error = string.Empty;

        text = text?.Trim() ?? string.Empty;
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = text.StartsWith("BCKEY", StringComparison.Ordinal)
                ? "that's a pairing key, not a control code"
                : "that isn't a control code (it should start with " + Prefix + ")";
            return false;
        }

        if (text.Length > MaxInput)
        {
            error = "that text is too long to be a control code";
            return false;
        }

        if (controllerKey.Length == 0)
        {
            error = "you aren't paired with a controller";
            return false;
        }

        string myTag;
        try
        {
            var bytes = Convert.FromBase64String(secret);
            if (bytes.Length != LiveControl.SecretSize) throw new FormatException();
            myTag = LiveControl.Tag(bytes);
        }
        catch (FormatException)
        {
            error = "your pairing is from an older BoneCensor - Release, and pair again with a new key from them";
            return false;
        }

        var dot = text.IndexOf('.', Prefix.Length);
        byte[] packed, signature;
        try
        {
            if (dot < 0) throw new FormatException();
            packed = Convert.FromBase64String(text[Prefix.Length..dot]);
            signature = Convert.FromBase64String(text[(dot + 1)..]);
        }
        catch (FormatException)
        {
            error = "that code is damaged or incomplete - copy it again";
            return false;
        }

        // The signature is checked before anything in the code is read.
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, PublicKey(controllerKey));
            verifier.BlockUpdate(packed, 0, packed.Length);
            if (!verifier.VerifySignature(signature))
            {
                error = "that code wasn't made by your controller, or was changed after they made it";
                return false;
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            error = "your controller's key is damaged - pair again";
            return false;
        }

        Payload? read;
        try
        {
            using var deflate = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress);
            var json = StyleShare.ReadCapped(deflate, MaxJson);
            if (json == null)
            {
                error = "that code is too large";
                return false;
            }

            read = JsonConvert.DeserializeObject<Payload>(json, StyleShare.Settings);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            error = "that code is damaged - ask for a new one";
            return false;
        }

        if (read == null || read.V > CodeVersion)
        {
            error = "that code is from a newer BoneCensor - update the plugin";
            return false;
        }

        if (read.V < CodeVersion)
        {
            error = "that code is from an older BoneCensor - ask them to update";
            return false;
        }

        if (read.To?.Contains(myTag) != true)
        {
            error = "that code wasn't made for you";
            return false;
        }

        if (read.Issued > nowMs + MaxFutureMs)
        {
            error = "that code says it was made more than a day from now - their clock or yours is wrong";
            return false;
        }

        if (read.Issued <= lastIssued)
        {
            error = "that code is already applied, or older than the last one";
            return false;
        }

        if (read.Until > 0 && read.Until <= nowMs)
        {
            error = "the time that code set is already up";
            return false;
        }

        payload = Sanitise(read);
        return true;
    }

    private static Payload Sanitise(Payload p)
    {
        var clean = new Payload
        {
            From = StyleShare.Clip(p.From ?? string.Empty, 32),
            Issued = p.Issued,
            Areas = p.Areas & ControlAreas.All,
            Until = Math.Max(0, p.Until),
        };

        if ((clean.Areas & ControlAreas.Who) != 0 && p.Who is { } w)
        {
            var names = new List<string>();
            foreach (var n in w.NameList ?? new List<string>())
                if (n is { Length: > 0 } && names.Count < MaxNames && !names.Contains(n)) names.Add(StyleShare.Clip(n, 64));

            clean.Who = new WhoSettings
            {
                Filter = Enum.IsDefined(w.Filter) ? w.Filter : TargetFilter.EveryoneButMe,
                NameList = names,
                PlayersOnly = w.PlayersOnly,
                Races = w.Races & RaceMask.All,
                Gender = Enum.IsDefined(w.Gender) ? w.Gender : GenderFilter.Any,
                Genitals = Enum.IsDefined(w.Genitals) ? w.Genitals : GenitalFilter.Any,
                MinBust = Math.Min(w.MinBust, (byte)100),
                SkipUnknownRace = w.SkipUnknownRace,
                FailSafeFullBody = w.FailSafeFullBody,
                DisableInCutscene = w.DisableInCutscene,
                DisableInGpose = w.DisableInGpose,
                MoodlesCensor = MoodleMatch.Clean(w.MoodlesCensor),
                MoodlesSkip = MoodleMatch.Clean(w.MoodlesSkip),
            };
        }
        else
        {
            clean.Areas &= ~ControlAreas.Who;
        }

        foreach (var r in p.Rules ?? new List<CensorRule>())
            if (r != null && clean.Rules.Count < SetupShare.MaxRules) clean.Rules.Add(SetupShare.Sanitise(r));
        foreach (var st in p.Styles ?? new List<CensorStyle>())
            if (st != null && clean.Styles.Count < SetupShare.MaxStyles) clean.Styles.Add(SetupShare.Sanitise(st));
        foreach (var e in p.DefaultEffects ?? new List<CensorEffect>())
            if (e != null && clean.DefaultEffects.Count < StyleShare.MaxLayers) clean.DefaultEffects.Add(StyleShare.Sanitise(e));
        return clean;
    }

    /// Sets the areas of `cfg` that are in `p` and that the player locked
    /// for their controller, and says what changed. Placement, overrides and
    /// rules the code doesn't have are always left as they are.
    public static string Apply(Configuration cfg, Payload p)
    {
        var areas = p.Areas & cfg.Control.Locked;
        var done = new List<string>();

        if ((areas & ControlAreas.Who) != 0 && p.Who is { } w)
        {
            w.ApplyTo(cfg);
            done.Add("who is censored");
        }

        var regions = (areas & ControlAreas.Regions) != 0;
        var looks = (areas & ControlAreas.Looks) != 0;

        // Styles by Id are the controller's: theirs replace the same style
        // here. New ones are only needed when looks are set, or for new rules.
        int stylesSet = 0;
        if (looks || regions)
            foreach (var st in p.Styles)
            {
                var at = cfg.Styles.FindIndex(x => x.Id == st.Id);
                if (at >= 0 && !looks) continue;
                if (at >= 0) cfg.Styles[at] = st;
                else cfg.Styles.Add(st);
                stylesSet++;
            }

        if (looks)
        {
            if (p.DefaultEffects.Count > 0)
            {
                cfg.DefaultEffects.Clear();
                cfg.DefaultEffects.AddRange(p.DefaultEffects);
            }

            done.Add(stylesSet == 1 ? "1 style" : $"{stylesSet} styles");
        }

        int added = 0, updated = 0;
        if (regions || looks)
            foreach (var r in p.Rules)
            {
                var mine = cfg.Rules.Find(x => x.Id == r.Id) ??
                           cfg.Rules.Find(x => string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase) &&
                                               string.Equals(x.BoneA, r.BoneA, StringComparison.Ordinal));
                if (mine == null)
                {
                    if (!regions) continue;
                    r.Players.Clear();
                    cfg.Rules.Add(r);
                    added++;
                    continue;
                }

                if (regions)
                {
                    mine.Enabled = r.Enabled;
                    mine.Part = r.Part;
                    mine.OnlyIf = r.OnlyIf;
                    mine.BodyType = r.BodyType;
                    mine.MinSkinPercent = Math.Clamp(r.MinSkinPercent, 0, 100);
                    foreach (var (race, offset) in r.Overrides) mine.Overrides.TryAdd(race, offset);
                }

                if (looks)
                {
                    mine.Shape = r.Shape;
                    mine.Effects = r.Effects;
                    mine.StyleId = r.StyleId;
                }

                updated++;
            }

        if (regions) done.Add($"{added} regions added, {updated} set");
        else if (looks && updated > 0) done.Add($"the look of {updated} regions");

        return done.Count == 0 ? "nothing you've locked" : string.Join(", ", done);
    }

    // ---- the player being controlled ----

    public static bool Paired(Configuration cfg) => cfg.Control.ControllerKey.Length > 0;

    /// Whether the controller owns `area` right now. Nothing is locked once
    /// the end time a code set has passed, even before Expire releases it.
    public static bool Locked(Configuration cfg, ControlAreas area)
        => Paired(cfg) && (cfg.Control.Locked & area) != 0 &&
           (cfg.Control.Until == 0 || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < cfg.Control.Until);

    /// Releases the player when the end time their controller set has
    /// passed. True when it did.
    public static bool Expire(Configuration cfg, long nowMs)
    {
        if (!Paired(cfg) || cfg.Control.Until == 0 || nowMs < cfg.Control.Until) return false;
        Release(cfg, $"Control by {Who(cfg)} ended: the time they set is up");
        return true;
    }

    /// How many earlier controllers' keys are remembered with their last code.
    private const int MaxKeysRemembered = 32;

    public static void Pair(Configuration cfg, string key, string secret, string box, string name)
    {
        var c = cfg.Control;
        c.ControllerKey = key;
        c.ControllerSecret = secret;
        c.ControllerBox = box;
        c.ControllerName = StyleShare.Clip(name.Trim(), 32);
        c.Until = 0;

        // Pairing with a key paired with before keeps refusing the codes it
        // had already applied, so an old one can't be applied a second time,
        // even after pairing with someone else in between.
        if (c.IssuedKey != key)
        {
            if (c.IssuedKey.Length > 0 && c.LastIssued > 0) c.IssuedBefore[c.IssuedKey] = c.LastIssued;
            c.LastIssued = c.IssuedBefore.Remove(key, out var was) ? was : 0;
            c.IssuedKey = key;
            while (c.IssuedBefore.Count > MaxKeysRemembered)
            {
                var oldest = string.Empty;
                var at = long.MaxValue;
                foreach (var (k, issued) in c.IssuedBefore)
                    if (issued < at) (oldest, at) = (k, issued);
                c.IssuedBefore.Remove(oldest);
            }
        }

        Log(cfg, $"Paired with {Who(cfg)} ({Fingerprint(key)})");
    }

    /// Ends the pairing and unlocks everything. Always possible, without
    /// the controller.
    public static void Release(Configuration cfg, string? why = null)
    {
        if (!Paired(cfg)) return;
        Log(cfg, why ?? $"Released from {Who(cfg)}");
        var c = cfg.Control;
        c.Until = 0;
        c.ControllerKey = string.Empty;
        c.ControllerSecret = string.Empty;
        c.ControllerBox = string.Empty;
        c.ControllerName = string.Empty;
    }

    /// Checks and applies a pasted code. Its note says what happened.
    public static bool TryApply(Configuration cfg, string? text, out string note)
    {
        var c = cfg.Control;
        if (!TryRead(text, c.ControllerKey, c.ControllerSecret, c.LastIssued,
                     DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var p, out var error))
        {
            note = $"Not applied: {error}.";
            return false;
        }

        c.LastIssued = p.Issued;
        c.Until = p.Until;
        if (p.From.Length > 0) c.ControllerName = p.From;
        var what = Apply(cfg, p);
        var ends = p.Until == 0 ? "" : $", until {DateTimeOffset.FromUnixTimeMilliseconds(p.Until).ToLocalTime():MMM d HH:mm}";
        Log(cfg, $"{Who(cfg)} set {what}{ends}");
        note = $"Applied: {what}{ends}.";
        return true;
    }

    public static string Who(Configuration cfg)
        => cfg.Control.ControllerName.Length > 0 ? cfg.Control.ControllerName : "your controller";

    private static void Log(Configuration cfg, string what)
    {
        var h = cfg.Control.History;
        h.Add(new ControlEvent { At = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), What = what });
        if (h.Count > MaxHistory) h.RemoveRange(0, h.Count - MaxHistory);
    }
}

/// Control settings: being controlled, and controlling someone else.
[Serializable]
public class ControlSettings
{
    // ---- being controlled ----

    /// The controller's public key (base64), or empty while not paired.
    public string ControllerKey = string.Empty;

    /// What the controller calls themself, as their codes say.
    public string ControllerName = string.Empty;

    /// The pairing secret (base64) from their pairing key, made for this
    /// player alone: which codes are for them, and their live mailboxes.
    public string ControllerSecret = string.Empty;

    /// The public key (base64) of this player's codes mailbox on the relay,
    /// from their pairing key. Only the controller can write to it.
    public string ControllerBox = string.Empty;

    /// Fetch their codes from the relay by themselves.
    public bool Live = false;

    /// Seconds between checks of the relay while live.
    public int PollSeconds = 5;

    /// What the controller owns while paired. Chosen before pairing.
    public ControlAreas Locked = ControlAreas.All;

    /// Issued time (Unix ms) of the last code applied; older ones are refused.
    public long LastIssued;

    /// The key LastIssued is for. It outlasts Release, so pairing with the
    /// same key again doesn't let its old codes be applied again.
    public string IssuedKey = string.Empty;

    /// LastIssued for keys paired with before IssuedKey, so pairing with one
    /// of them again keeps refusing its old codes too.
    public Dictionary<string, long> IssuedBefore = new();

    /// When control ends (Unix ms), as the last code applied set it; 0 =
    /// when released.
    public long Until;

    /// Tell the controller, through the relay, when a code has been applied.
    public bool Receipts = false;

    /// The name receipts carry. Empty = none.
    public string ReceiptName = string.Empty;

    public List<ControlEvent> History = new();

    // ---- controlling someone ----

    /// The name codes are signed as, shown to the player controlled.
    public string MyName = string.Empty;

    /// What codes made here carry.
    public ControlAreas Send = ControlAreas.All;

    /// Send a live code by itself a few seconds after these settings change.
    public bool AutoSend = false;

    /// What codes carry: these settings (empty), or a profile's by Id.
    public Guid SendProfile = Guid.Empty;

    /// How long control lasts from each code, in minutes; 0 = until released.
    public int SendMinutes = 0;

    // ---- both ----

    /// The relay live codes go through. Empty = none, so no live control.
    public string RelayUrl = string.Empty;
}

[Serializable]
public class ControlEvent
{
    /// Unix seconds, UTC.
    public long At;
    public string What = string.Empty;
}

/// Who is censored and when: what ControlAreas.Who covers.
[Serializable]
public class WhoSettings
{
    public TargetFilter Filter;
    public List<string> NameList = new();
    public bool PlayersOnly;
    public RaceMask Races;
    public GenderFilter Gender;
    public GenitalFilter Genitals;
    public byte MinBust;
    public bool SkipUnknownRace;
    public bool FailSafeFullBody;
    public bool DisableInCutscene;
    public bool DisableInGpose;

    /// Moodle titles that censor, or leave out, whoever shows one.
    public List<string> MoodlesCensor = new();
    public List<string> MoodlesSkip = new();

    public static WhoSettings From(Configuration cfg) => new()
    {
        Filter = cfg.Filter,
        NameList = new List<string>(cfg.NameList),
        PlayersOnly = cfg.PlayersOnly,
        Races = cfg.Races,
        Gender = cfg.Gender,
        Genitals = cfg.Genitals,
        MinBust = cfg.MinBust,
        SkipUnknownRace = cfg.SkipUnknownRace,
        FailSafeFullBody = cfg.FailSafeFullBody,
        DisableInCutscene = cfg.DisableInCutscene,
        DisableInGpose = cfg.DisableInGpose,
        MoodlesCensor = new List<string>(cfg.MoodlesCensor),
        MoodlesSkip = new List<string>(cfg.MoodlesSkip),
    };

    public void ApplyTo(Configuration cfg)
    {
        cfg.Filter = Filter;
        cfg.NameList = new List<string>(NameList);
        cfg.PlayersOnly = PlayersOnly;
        cfg.Races = Races;
        cfg.Gender = Gender;
        cfg.Genitals = Genitals;
        cfg.MinBust = MinBust;
        cfg.SkipUnknownRace = SkipUnknownRace;
        cfg.FailSafeFullBody = FailSafeFullBody;
        cfg.DisableInCutscene = DisableInCutscene;
        cfg.DisableInGpose = DisableInGpose;
        cfg.MoodlesCensor = new List<string>(MoodlesCensor ?? new List<string>());
        cfg.MoodlesSkip = new List<string>(MoodlesSkip ?? new List<string>());
    }
}
