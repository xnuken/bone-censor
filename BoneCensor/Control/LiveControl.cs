using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace BoneCensor;

/// Control codes delivered through a relay instead of pasted, so they
/// arrive by themselves. The relay (relay/ in the repository) is a set of
/// mailboxes; its protocol is described in relay/src/relay.rs. BoneCensor
/// runs none of its own: players set up theirs and enter its address.
///
/// The controller makes a pairing key for each player they control, each
/// with a random pairing secret of its own. Messages are encrypted with a key
/// from that secret, so the relay sees none of the settings and nothing that
/// links a mailbox to either player or to the controller's own key, and the
/// players one controller controls can't read each other's codes. A mailbox
/// is named after the key that writes to it (see relay/src/relay.rs). For a
/// player's codes, that key comes from the controller's own key and the
/// secret together, and the pairing key carries its public half: so only the
/// controller can write there, and someone who sees the pairing key can't
/// block their codes. The message inside is an ordinary signed control code,
/// checked and applied the same way as a pasted one.
///
/// Receipts, when the player controlled turns them on, go back through a
/// second mailbox whose write key comes from the secret alone, since the
/// player has nothing else the controller knows. Anyone with the secret can
/// read the codes and write receipts; that can't be helped without the
/// player sending something back before live control starts.
/// Which mailbox of a pairing: codes from the controller, or receipts back.
internal enum Channel { Codes, Receipts }

/// One mailbox on the relay: its id, the key its messages are encrypted
/// with, and the key that writes to it, on the side that writes.
internal sealed record Mailbox(string Id, byte[] Enc, Ed25519PrivateKeyParameters? Writer);

/// How the relay is doing, from its health answer: whether live control
/// works through it, and what to do if not.
internal enum HealthState { Ok, Warning, Failed }

internal sealed record RelayHealth(HealthState State, string Text);

/// Someone this player controls, and the pairing secret made for them.
[Serializable]
public class ControlledPerson
{
    /// What the controller calls them; only shown to the controller.
    public string Label = string.Empty;

    /// The pairing secret, base64.
    public string Secret = string.Empty;

    /// When their key code was made, Unix ms.
    public long Made;
}

internal sealed class LiveControl : IDisposable
{
    public const int SecretSize = 32;

    /// The relay protocol this BoneCensor speaks: the relay's /v2/ paths.
    public const int Protocol = 2;

    /// How often the relay's health is checked again while it's shown.
    private const int HealthSeconds = 60;

    /// How long the relay address must stay the same before it's checked,
    /// so typing one doesn't check every part of it.
    private const int HealthSettleMs = 800;

    /// Bounds of ControlSettings.PollSeconds.
    public const int MinPollSeconds = 2, MaxPollSeconds = 60;

    /// Longest wait between checks while the relay keeps failing.
    private const int MaxBackoffSeconds = 300;

    /// Seconds after a change before AutoSend sends, so a slider drag or a
    /// few quick edits go out as one code.
    private const int SendDelaySeconds = 2;

    /// How long after sending a code the controller watches for a receipt.
    private const int ReceiptWatchSeconds = 180;

    /// Largest answer read from a relay. A message is at most 256 KB.
    private const int MaxResponseBytes = 1024 * 1024;

    /// What the relay says for a mailbox with nothing in it.
    private const string NoMessage = "no message";

    private static readonly HttpClient Http = MakeClient();

    private readonly Configuration cfg;
    private readonly CancellationTokenSource stop = new();

    // Being controlled: checking for codes, and receipts going back.
    private Task<Fetched?>? poll;
    private long nextPoll;
    private int failures;
    private Task<string>? receiptSend;
    private long expireCheck;

    // Controlling: sending codes, and watching for receipts.
    private Task<string>? send;
    private long sendAt = long.MaxValue;
    private Ed25519PrivateKeyParameters? sendKey;
    private IReadOnlyList<ControlledPerson> sendTo = Array.Empty<ControlledPerson>();
    private string lastSent = string.Empty;
    private long lastIssued;
    private IReadOnlyList<ControlledPerson> watching = Array.Empty<ControlledPerson>();
    private Task<List<(ControlledPerson Person, Fetched? Got, Exception? Error)>>? receiptPoll;
    private long receiptWatchUntil;
    private long nextReceiptPoll;
    private readonly Dictionary<string, long> receiptSince = new();
    private readonly Dictionary<string, string> receiptStatus = new();

    // The relay's health, while the settings window shows it.
    private Task<RelayHealth>? healthCheck;
    private string healthRelay = string.Empty;
    private long healthRelaySince;
    private long nextHealth;

    /// The last health check of the relay set now, or null before one.
    public RelayHealth? Health { get; private set; }

    /// What the last check or send did, for the settings window.
    public string PollStatus { get; private set; } = string.Empty;
    public string SendStatus { get; private set; } = string.Empty;
    public long PolledAt { get; private set; }

    /// What the last receipt from `person` said, or empty.
    public string ReceiptStatus(ControlledPerson person)
        => receiptStatus.TryGetValue(person.Secret, out var s) ? s : string.Empty;

    public LiveControl(Configuration cfg) => this.cfg = cfg;

    public string Relay => Normalise(cfg.Control.RelayUrl);

    public bool CanReceive => ControlCodes.Paired(cfg) && cfg.Control.ControllerSecret.Length > 0 &&
                              cfg.Control.ControllerBox.Length > 0 && Relay.Length > 0;

    private int PollSeconds => Math.Clamp(cfg.Control.PollSeconds, MinPollSeconds, MaxPollSeconds);

    private static HttpClient MakeClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxResponseBytes };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"BoneCensor/{typeof(LiveControl).Assembly.GetName().Version}");
        return http;
    }

    private static string Normalise(string url) => url.Trim().TrimEnd('/');

    /// Once a frame, on the game's thread: ends control when its time is up,
    /// starts checks and sends when they're due, and applies what arrived.
    public void Update()
    {
        var now = Environment.TickCount64;
        if (now >= expireCheck)
        {
            expireCheck = now + 1000;
            if (ControlCodes.Expire(cfg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                cfg.Save();
                Svc.Chat.Print("BoneCensor: the time your controller set is up, so their control has ended. " +
                               "Everything is yours again.");
            }
        }

        UpdatePoll(now);
        UpdateHealth(now);
        UpdateReceiptSend();
        UpdateSend(now);
        UpdateReceiptPoll(now);
    }

    public void CheckNow()
    {
        nextPoll = 0;
        failures = 0;
    }

    // ---- the relay's health ----

    /// Called each frame the relay's health is shown: checks it once its
    /// address has settled, and again every minute.
    public void WatchHealth()
    {
        var relay = Relay;
        var now = Environment.TickCount64;
        if (relay != healthRelay)
        {
            healthRelay = relay;
            healthRelaySince = now;
            Health = null;
            nextHealth = 0;
            return;
        }

        if (relay.Length == 0 || healthCheck != null || now < nextHealth) return;
        if (now - healthRelaySince < HealthSettleMs) return;

        nextHealth = long.MaxValue;
        healthCheck = CheckHealth(relay, stop.Token);
    }

    /// Checks the relay again at the next WatchHealth.
    public void CheckHealthNow()
    {
        if (healthCheck == null) nextHealth = 0;
    }

    public bool CheckingHealth => healthCheck != null;

    private void UpdateHealth(long now)
    {
        if (healthCheck is not { IsCompleted: true } done) return;
        healthCheck = null;
        nextHealth = now + HealthSeconds * 1000L;
        // The address changed while it was checked: that answer is stale.
        if (healthRelay != Relay) return;
        Health = done.IsCompletedSuccessfully
            ? done.Result
            : new RelayHealth(HealthState.Failed, $"Can't reach the relay: {Reason(done.Exception!)}.");
    }

    /// What the relay at `relay` says about itself, and what that means here.
    internal static async Task<RelayHealth> CheckHealth(string relay, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        using var res = await Http.GetAsync($"{relay}/v2/health", ct);
        var ms = timer.ElapsedMilliseconds;
        var body = await res.Content.ReadAsStringAsync(ct);
        HealthAnswer? h = null;
        try
        {
            h = JsonConvert.DeserializeObject<HealthAnswer>(body);
        }
        catch (JsonException)
        {
            // Not a relay's answer; told apart below.
        }

        if (h?.Service == "bonecensor-relay") return Describe(h, ms);

        if (res.StatusCode == HttpStatusCode.TooManyRequests)
            return new RelayHealth(HealthState.Warning,
                                   "The relay is turning away requests from you for a minute (too many at once). " +
                                   "It checks again by itself.");

        // Relays from before the health check answer their root with their name.
        if (res.StatusCode == HttpStatusCode.NotFound)
        {
            using var root = await Http.GetAsync($"{relay}/", ct);
            if ((await root.Content.ReadAsStringAsync(ct)).Trim() == "BoneCensor relay")
                return new RelayHealth(HealthState.Warning,
                                       $"Reachable ({ms} ms), but too old to say its version or whether it can save " +
                                       "messages. Live control should work; whoever runs it can update it.");
        }

        return new RelayHealth(HealthState.Failed,
                               $"That address answers ({(int)res.StatusCode}), but not as a BoneCensor relay. " +
                               "Check the address.");
    }

    internal static RelayHealth Describe(HealthAnswer h, long ms)
    {
        if (h.Protocol > Protocol)
            return new RelayHealth(HealthState.Failed,
                                   $"The relay speaks a newer protocol (v{h.Protocol}) than this BoneCensor " +
                                   $"(v{Protocol}). Update BoneCensor.");
        if (h.Protocol < Protocol)
            return new RelayHealth(HealthState.Failed,
                                   $"The relay speaks an older protocol (v{h.Protocol}) than this BoneCensor " +
                                   $"(v{Protocol}). Whoever runs it needs to update it.");
        if (h.Storage != "ok")
            return new RelayHealth(HealthState.Failed,
                                   "The relay is up, but can't save messages (its disk may be full), so codes sent " +
                                   "through it are lost. Tell whoever runs it.");

        var about = $"{(h.Build is { Length: > 0 } b ? b : $"version {h.Version}")}, up {Uptime(h.Uptime)}, " +
                    $"answered in {ms} ms";
        return h.Full
            ? new RelayHealth(HealthState.Warning,
                              $"Working, but full ({about}): pairings it hasn't seen before can't use it until " +
                              "older ones expire.")
            : new RelayHealth(HealthState.Ok, $"Working: {about}.");
    }

    private static string Uptime(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
             : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
             : $"{Math.Max(1, (int)t.TotalMinutes)}m";
    }

    /// The relay's health answer; see relay/src/relay.rs.
    internal sealed class HealthAnswer
    {
        [JsonProperty("service")] public string? Service;
        [JsonProperty("protocol")] public int Protocol;
        [JsonProperty("version")] public string? Version;
        [JsonProperty("build")] public string? Build;
        [JsonProperty("uptime")] public long Uptime;
        [JsonProperty("storage")] public string? Storage;
        [JsonProperty("full")] public bool Full;
    }

    // ---- being controlled ----

    private void UpdatePoll(long now)
    {
        if (poll is { IsCompleted: true } done)
        {
            poll = null;
            PolledAt = now;
            if (done.IsCompletedSuccessfully)
            {
                failures = 0;
                if (done.Result is { } got)
                {
                    if (ControlCodes.TryApply(cfg, got.Text, out var note))
                    {
                        cfg.Save();
                        Applied();
                        Svc.Chat.Print($"BoneCensor: {ControlCodes.Who(cfg)} changed your settings. {note}");
                    }

                    PollStatus = note;
                }
                else
                {
                    PollStatus = "Nothing new.";
                }
            }
            else
            {
                // Wait longer after each failure in a row, so a relay that's
                // down isn't asked every few seconds.
                failures++;
                var wait = Backoff(PollSeconds, failures);
                nextPoll = now + wait * 1000L;
                PollStatus = $"Couldn't reach the relay: {Reason(done.Exception!)}. Trying again in {wait}s.";
            }
        }

        if (poll != null || !cfg.Control.Live || !CanReceive || now < nextPoll) return;
        if (!Svc.ClientState.IsLoggedIn) return;

        nextPoll = now + PollSeconds * 1000L;
        var box = CodesAt(Convert.FromBase64String(cfg.Control.ControllerBox), Convert.FromBase64String(cfg.Control.ControllerSecret));
        poll = Fetch(Relay, box, cfg.Control.LastIssued, stop.Token);
    }

    /// Seconds to wait after `failures` failed checks in a row.
    internal static int Backoff(int pollSeconds, int failures)
        => (int)Math.Min(MaxBackoffSeconds, pollSeconds * Math.Pow(2, Math.Min(failures, 16)));

    /// A code was applied, pasted or live: send a receipt if they're on.
    public void Applied()
    {
        var c = cfg.Control;
        if (!c.Receipts || c.ControllerSecret.Length == 0 || Relay.Length == 0) return;

        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var receipt = JsonConvert.SerializeObject(new Receipt { Issued = c.LastIssued, At = at, Name = c.ReceiptName });
        var box = Receipts(Convert.FromBase64String(c.ControllerSecret));
        var relay = Relay;
        var previous = receiptSend;
        receiptSend = Task.Run(async () =>
        {
            if (previous != null) await previous.ContinueWith(_ => { });
            return await Put(relay, box, receipt, at, stop.Token);
        });
    }

    private void UpdateReceiptSend()
    {
        if (receiptSend is not { IsCompleted: true } done) return;
        receiptSend = null;
        if (!done.IsCompletedSuccessfully)
            PollStatus = $"Couldn't send the receipt: {Reason(done.Exception!)}";
    }

    /// The text in a mailbox if it's newer than `since`.
    internal static async Task<Fetched?> Fetch(string relay, Mailbox box, long since, CancellationToken ct)
    {
        using var res = await Http.GetAsync($"{relay}/v2/box/{box.Id}?since={since}", ct);
        if (res.StatusCode == HttpStatusCode.NoContent) return null;
        if (res.StatusCode == HttpStatusCode.NotFound && (await res.Content.ReadAsStringAsync(ct)).Trim() == NoMessage)
            return null;
        if (!res.IsSuccessStatusCode) throw new HttpRequestException(await Problem(res, ct));

        var msg = JsonConvert.DeserializeObject<Message>(await res.Content.ReadAsStringAsync(ct));
        return msg?.Data is { } data ? new Fetched(Open(box, Convert.FromBase64String(data)), msg.Ts) : null;
    }

    internal sealed record Fetched(string Text, long Ts);

    // ---- controlling ----

    /// Sends a live code now to everyone in `to`.
    public void SendNow(Ed25519PrivateKeyParameters key, IReadOnlyList<ControlledPerson> to)
    {
        sendKey = key;
        sendTo = to;
        sendAt = 0;
    }

    /// The settings changed: with AutoSend on, send them shortly.
    public void SettingsChanged(Ed25519PrivateKeyParameters? key, IReadOnlyList<ControlledPerson> to)
    {
        if (!cfg.Control.AutoSend || key == null || to.Count == 0) return;
        sendKey = key;
        sendTo = to;
        sendAt = Math.Min(sendAt, Environment.TickCount64 + SendDelaySeconds * 1000L);
    }

    /// A code went out, live or copied: watch for receipts of it for a while.
    public void Sent(long issued, IReadOnlyList<ControlledPerson> to)
    {
        lastIssued = issued;
        watching = new List<ControlledPerson>(to);
        receiptWatchUntil = Environment.TickCount64 + ReceiptWatchSeconds * 1000L;
        nextReceiptPoll = 0;
        foreach (var p in to)
            if (Relay.Length > 0) receiptStatus[p.Secret] = "Waiting for a receipt...";
    }

    /// The code for `to` to send now from these settings, or the profile chosen.
    public string MakeCode(Ed25519PrivateKeyParameters key, long issued, IReadOnlyList<ControlledPerson> to)
    {
        var c = cfg.Control;
        var until = c.SendMinutes > 0 && issued > 0 ? issued + c.SendMinutes * 60_000L : 0;
        var secrets = new List<byte[]>();
        foreach (var p in to) secrets.Add(Convert.FromBase64String(p.Secret));
        return ControlCodes.Create(key, c.MyName, c.Send, Profiles.CodeSource(cfg), issued, secrets, until);
    }

    private void UpdateSend(long now)
    {
        if (send is { IsCompleted: true } done)
        {
            send = null;
            SendStatus = done.IsCompletedSuccessfully ? done.Result : $"Couldn't send: {Reason(done.Exception!)}";
        }

        if (send != null || now < sendAt || sendKey == null) return;
        var forced = sendAt == 0;
        sendAt = long.MaxValue;

        if (Relay.Length == 0)
        {
            SendStatus = "No relay is set.";
            return;
        }

        if (sendTo.Count == 0)
        {
            SendStatus = "There's nobody to send to yet: add someone above and give them their key.";
            return;
        }

        if (cfg.Control.Send == ControlAreas.None) return;

        // Automatic sends skip settings that are the same as last time.
        var same = MakeCode(sendKey, 0, sendTo) + cfg.Control.SendMinutes;
        if (!forced && same == lastSent) return;
        lastSent = same;

        var issued = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var to = new List<ControlledPerson>(sendTo);
        var code = MakeCode(sendKey, issued, to);
        send = PutAll(Relay, sendKey, to, code, issued, stop.Token);
        Sent(issued, to);
    }

    /// Puts `code` in each person's mailbox, and says how that went.
    private static async Task<string> PutAll(string relay, Ed25519PrivateKeyParameters key,
                                             IReadOnlyList<ControlledPerson> to, string code, long issued,
                                             CancellationToken ct)
    {
        var tries = new List<Task>();
        foreach (var p in to) tries.Add(Put(relay, Codes(key, Convert.FromBase64String(p.Secret)), code, issued, ct));
        try
        {
            await Task.WhenAll(tries);
        }
        catch
        {
            // Each one's outcome is read below.
        }

        var failed = new List<string>();
        for (var i = 0; i < to.Count; i++)
            if (!tries[i].IsCompletedSuccessfully)
                failed.Add($"{Label(to[i])} ({Reason(tries[i].Exception!)})");

        var at = DateTime.Now.ToString("HH:mm:ss");
        if (failed.Count == 0)
            return $"Sent to {(to.Count == 1 ? Label(to[0]) : $"all {to.Count}")} at {at}. " +
                   "They get it at their next check while they're logged in.";
        if (failed.Count == to.Count && to.Count == 1) throw tries[0].Exception!.InnerException ?? tries[0].Exception!;
        return $"Sent to {to.Count - failed.Count} of {to.Count} at {at}. Couldn't send to {string.Join(", ", failed)}.";
    }

    private static string Label(ControlledPerson p) => p.Label.Length > 0 ? p.Label : "someone unnamed";

    private void UpdateReceiptPoll(long now)
    {
        if (receiptPoll is { IsCompleted: true } done)
        {
            receiptPoll = null;
            if (done.IsCompletedSuccessfully)
            {
                var waiting = false;
                foreach (var (person, got, error) in done.Result)
                {
                    if (error != null)
                    {
                        receiptStatus[person.Secret] = $"Couldn't check for a receipt: {Reason(error)}";
                        waiting = true;
                        continue;
                    }

                    if (got == null)
                    {
                        waiting |= receiptStatus.GetValueOrDefault(person.Secret)?.StartsWith("Waiting", StringComparison.Ordinal) == true;
                        continue;
                    }

                    receiptSince[person.Secret] = got.Ts;
                    Receipt? r = null;
                    try
                    {
                        r = JsonConvert.DeserializeObject<Receipt>(got.Text);
                    }
                    catch (JsonException)
                    {
                        // Shown as damaged below.
                    }

                    if (r == null)
                    {
                        receiptStatus[person.Secret] = "A receipt from them was damaged.";
                        waiting = true;
                        continue;
                    }

                    var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(r.At, 0, 253402300799999)).ToLocalTime();
                    receiptStatus[person.Secret] = r.Issued == lastIssued
                        ? $"Applied it at {at:HH:mm:ss}."
                        : $"Applied an earlier code at {at:HH:mm:ss}.";
                    waiting |= r.Issued != lastIssued;
                }

                if (!waiting) receiptWatchUntil = 0;
            }
        }

        if (receiptPoll != null || watching.Count == 0 || Relay.Length == 0) return;
        if (now >= receiptWatchUntil || now < nextReceiptPoll) return;

        nextReceiptPoll = now + PollSeconds * 1000L;
        var relay = Relay;
        var checks = new List<(ControlledPerson, long)>();
        foreach (var p in watching) checks.Add((p, receiptSince.GetValueOrDefault(p.Secret)));
        receiptPoll = FetchReceipts(relay, checks, stop.Token);
    }

    private static async Task<List<(ControlledPerson Person, Fetched? Got, Exception? Error)>> FetchReceipts(
        string relay, List<(ControlledPerson Person, long Since)> checks, CancellationToken ct)
    {
        var results = new List<(ControlledPerson, Fetched?, Exception?)>();
        foreach (var (person, since) in checks)
        {
            try
            {
                results.Add((person, await Fetch(relay, Receipts(Convert.FromBase64String(person.Secret)), since, ct), null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                results.Add((person, null, ex));
            }
        }

        return results;
    }

    /// `ts` orders messages in the mailbox. For codes it's the code's own
    /// Issued time, so once it's applied, checks asking for anything newer
    /// than it find nothing.
    internal static async Task<string> Put(string relay, Mailbox box, string text, long ts, CancellationToken ct)
    {
        var data = Seal(box, text);
        var (key, sig) = SignForRelay(box, ts, data);
        var body = JsonConvert.SerializeObject(new Message { Key = key, Ts = ts, Data = Convert.ToBase64String(data), Sig = sig });

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await Http.PutAsync($"{relay}/v2/box/{box.Id}", content, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException(await Problem(res, ct));
        return $"Sent at {DateTime.Now:HH:mm:ss}. They get it at their next check while they're logged in.";
    }

    private static async Task<string> Problem(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.StatusCode == HttpStatusCode.NotFound)
            return "this relay is too old for this BoneCensor; whoever runs it needs to update it";
        var text = await res.Content.ReadAsStringAsync(ct);
        return $"{(int)res.StatusCode} {StyleShare.Clip(text.ReplaceLineEndings(" "), 120)}".Trim();
    }

    private static string Reason(Exception ex)
        => (ex is AggregateException { InnerException: { } inner } ? inner : ex) switch
        {
            TaskCanceledException => "it took too long to answer",
            HttpRequestException h => h.Message,
            InvalidCipherTextException => "a message there isn't from your pairing's key",
            JsonException => "a receipt there is damaged",
            var other => other.Message,
        };

    public void Dispose() => stop.Cancel();

    private sealed class Message
    {
        [JsonProperty("key")] public string? Key;
        [JsonProperty("ts")] public long Ts;
        [JsonProperty("data")] public string? Data;
        [JsonProperty("sig")] public string? Sig;
    }

    /// What a receipt says: which code was applied, when, and by whom if
    /// they gave a name.
    private sealed class Receipt
    {
        public long Issued;
        public long At;
        public string Name = string.Empty;
    }

    // ---- crypto, all in managed code (see ControlCodes) ----

    public static byte[] NewSecret()
    {
        var s = new byte[SecretSize];
        new SecureRandom().NextBytes(s);
        return s;
    }

    /// A key for one purpose and channel, from `ikm` by HKDF-SHA256.
    private static byte[] Derive(string purpose, Channel channel, byte[] ikm, byte[]? salt = null)
    {
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        var info = Encoding.ASCII.GetBytes($"bcrelay2/{purpose}/{(channel == Channel.Codes ? "codes" : "receipts")}");
        hkdf.Init(new HkdfParameters(ikm, salt, info));
        var key = new byte[32];
        hkdf.GenerateBytes(key, 0, key.Length);
        return key;
    }

    /// The key that writes a player's codes: from the controller's own key,
    /// with their pairing secret as salt, so it's theirs alone and only the
    /// controller can make it.
    private static Ed25519PrivateKeyParameters CodesWriter(Ed25519PrivateKeyParameters controller, byte[] secret)
        => new(Derive("sign-by-controller", Channel.Codes, controller.GetEncoded(), secret));

    /// The public key of a player's codes mailbox, for their pairing key.
    public static byte[] CodesBoxKey(Ed25519PrivateKeyParameters controller, byte[] secret)
        => CodesWriter(controller, secret).GeneratePublicKey().GetEncoded();

    /// A player's codes mailbox, as their controller writes to it.
    public static Mailbox Codes(Ed25519PrivateKeyParameters controller, byte[] secret)
    {
        var writer = CodesWriter(controller, secret);
        return new Mailbox(BoxIdOf(writer.GeneratePublicKey().GetEncoded()), Derive("enc", Channel.Codes, secret), writer);
    }

    /// A player's codes mailbox, as they read it: its key from their pairing key.
    public static Mailbox CodesAt(byte[] boxKey, byte[] secret)
        => new(BoxIdOf(boxKey), Derive("enc", Channel.Codes, secret), null);

    /// A pairing's receipts mailbox, which the player writes and the
    /// controller reads; both from the secret alone.
    public static Mailbox Receipts(byte[] secret)
    {
        var writer = new Ed25519PrivateKeyParameters(Derive("sign", Channel.Receipts, secret));
        return new Mailbox(BoxIdOf(writer.GeneratePublicKey().GetEncoded()), Derive("enc", Channel.Receipts, secret), writer);
    }

    /// What a control code lists to say it's for the player with `secret`:
    /// 72 bits from the secret, which tells nobody else who they are.
    public static string Tag(byte[] secret)
    {
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(new HkdfParameters(secret, null, Encoding.ASCII.GetBytes("bccode2/to")));
        var tag = new byte[9];
        hkdf.GenerateBytes(tag, 0, tag.Length);
        return Convert.ToBase64String(tag);
    }

    /// The mailbox `publicKey` owns, as the relay works it out.
    internal static string BoxIdOf(byte[] publicKey)
    {
        var sha = new Sha256Digest();
        var label = Encoding.ASCII.GetBytes("bcrelay2-box\n");
        sha.BlockUpdate(label, 0, label.Length);
        sha.BlockUpdate(publicKey, 0, publicKey.Length);
        var hash = new byte[sha.GetDigestSize()];
        sha.DoFinal(hash, 0);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// `text` encrypted with ChaCha20-Poly1305: a random 12-byte nonce, then
    /// the ciphertext with its tag. Bound to the mailbox, so it can't be
    /// moved to another.
    public static byte[] Seal(Mailbox box, string text)
    {
        var nonce = new byte[12];
        new SecureRandom().NextBytes(nonce);
        var aead = Cipher(true, box, nonce);
        var plain = Encoding.UTF8.GetBytes(text);
        var output = new byte[12 + aead.GetOutputSize(plain.Length)];
        nonce.CopyTo(output, 0);
        var n = aead.ProcessBytes(plain, 0, plain.Length, output, 12);
        aead.DoFinal(output, 12 + n);
        return output;
    }

    /// The text in a sealed message. Throws InvalidCipherTextException if it
    /// wasn't sealed for this mailbox, or was changed.
    public static string Open(Mailbox box, byte[] sealedData)
    {
        if (sealedData.Length < 12 + 16) throw new InvalidCipherTextException("too short");
        var aead = Cipher(false, box, sealedData[..12]);
        var plain = new byte[aead.GetOutputSize(sealedData.Length - 12)];
        var n = aead.ProcessBytes(sealedData, 12, sealedData.Length - 12, plain, 0);
        n += aead.DoFinal(plain, n);
        return Encoding.UTF8.GetString(plain, 0, n);
    }

    private static ChaCha20Poly1305 Cipher(bool encrypt, Mailbox box, byte[] nonce)
    {
        var aead = new ChaCha20Poly1305();
        aead.Init(encrypt, new AeadParameters(new KeyParameter(box.Enc), 128, nonce, Encoding.ASCII.GetBytes(box.Id)));
        return aead;
    }

    /// The relay key (base64) and its signature (base64) over a write, as
    /// relay/src/relay.rs checks it.
    public static (string Key, string Sig) SignForRelay(Mailbox box, long ts, byte[] data)
    {
        var key = box.Writer ?? throw new InvalidOperationException("this side doesn't write to that mailbox");
        var head = Encoding.UTF8.GetBytes($"bcrelay2\n{box.Id}\n{ts}\n");
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(head, 0, head.Length);
        signer.BlockUpdate(data, 0, data.Length);
        return (Convert.ToBase64String(key.GeneratePublicKey().GetEncoded()), Convert.ToBase64String(signer.GenerateSignature()));
    }
}
