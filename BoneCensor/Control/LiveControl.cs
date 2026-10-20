using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace BoneCensor;

/// Control codes delivered through a relay instead of pasted, so they
/// arrive by themselves. The relay (relay/ in the repository) is a set of
/// mailboxes; its protocol is described in relay/core.js. BoneCensor runs
/// none of its own: players set up theirs and enter its address.
///
/// The controller's key code carries a random pairing secret. From it come
/// the mailbox's id, the key its messages are encrypted with, and the key
/// writes to it are signed with, so the relay sees none of the settings and
/// nothing that links a mailbox to either player or to the controller's own
/// key. The message inside is an ordinary signed control code, checked and
/// applied the same way as a pasted one.
///
/// Receipts, when the player controlled turns them on, go back the same way
/// through a second mailbox from the same secret.
/// Which mailbox of a pairing: codes from the controller, or receipts back.
internal enum Channel { Codes, Receipts }

internal sealed class LiveControl : IDisposable
{
    public const int SecretSize = 32;

    /// Bounds of ControlSettings.PollSeconds.
    public const int MinPollSeconds = 2, MaxPollSeconds = 60;

    /// Longest wait between checks while the relay keeps failing.
    private const int MaxBackoffSeconds = 300;

    /// Seconds after a change before AutoSend sends, so a slider drag or a
    /// few quick edits go out as one code.
    private const int SendDelaySeconds = 2;

    /// How long after sending a code the controller watches for a receipt.
    private const int ReceiptWatchSeconds = 180;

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
    private byte[]? sendSecret;
    private string lastSent = string.Empty;
    private long lastIssued;
    private Task<Fetched?>? receiptPoll;
    private long receiptWatchUntil;
    private long nextReceiptPoll;
    private long receiptSince;

    /// What the last check or send did, for the settings window.
    public string PollStatus { get; private set; } = string.Empty;
    public string SendStatus { get; private set; } = string.Empty;
    public string ReceiptStatus { get; private set; } = string.Empty;
    public long PolledAt { get; private set; }

    public LiveControl(Configuration cfg) => this.cfg = cfg;

    public string Relay => Normalise(cfg.Control.RelayUrl);

    public bool CanReceive => ControlCodes.Paired(cfg) && cfg.Control.ControllerSecret.Length > 0 && Relay.Length > 0;

    private int PollSeconds => Math.Clamp(cfg.Control.PollSeconds, MinPollSeconds, MaxPollSeconds);

    private static HttpClient MakeClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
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
        UpdateReceiptSend();
        UpdateSend(now);
        UpdateReceiptPoll(now);
    }

    public void CheckNow()
    {
        nextPoll = 0;
        failures = 0;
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
        poll = Fetch(Relay, Convert.FromBase64String(cfg.Control.ControllerSecret), cfg.Control.LastIssued, stop.Token);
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
        var secret = Convert.FromBase64String(c.ControllerSecret);
        var relay = Relay;
        var previous = receiptSend;
        receiptSend = Task.Run(async () =>
        {
            if (previous != null) await previous.ContinueWith(_ => { });
            return await Put(relay, secret, receipt, at, stop.Token, Channel.Receipts);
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
    internal static async Task<Fetched?> Fetch(string relay, byte[] secret, long since, CancellationToken ct,
                                               Channel channel = Channel.Codes)
    {
        using var res = await Http.GetAsync($"{relay}/v1/box/{BoxId(secret, channel)}?since={since}", ct);
        if (res.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw new HttpRequestException(await Problem(res, ct));

        var msg = JsonConvert.DeserializeObject<Message>(await res.Content.ReadAsStringAsync(ct));
        return msg?.Data is { } data ? new Fetched(Open(secret, Convert.FromBase64String(data), channel), msg.Ts) : null;
    }

    internal sealed record Fetched(string Text, long Ts);

    // ---- controlling ----

    /// Sends a live code now.
    public void SendNow(Ed25519PrivateKeyParameters key, byte[] secret)
    {
        sendKey = key;
        sendSecret = secret;
        sendAt = 0;
    }

    /// The settings changed: with AutoSend on, send them shortly.
    public void SettingsChanged(Ed25519PrivateKeyParameters? key, byte[]? secret)
    {
        if (!cfg.Control.AutoSend || key == null || secret == null) return;
        sendKey = key;
        sendSecret = secret;
        sendAt = Math.Min(sendAt, Environment.TickCount64 + SendDelaySeconds * 1000L);
    }

    /// A code went out, live or copied: watch for receipts of it for a while.
    public void Sent(long issued, byte[] secret)
    {
        lastIssued = issued;
        sendSecret = secret;
        receiptWatchUntil = Environment.TickCount64 + ReceiptWatchSeconds * 1000L;
        nextReceiptPoll = 0;
        if (Relay.Length > 0) ReceiptStatus = "Waiting for a receipt...";
    }

    /// The code to send now from these settings, or the profile chosen.
    public string MakeCode(Ed25519PrivateKeyParameters key, long issued)
    {
        var c = cfg.Control;
        var until = c.SendMinutes > 0 && issued > 0 ? issued + c.SendMinutes * 60_000L : 0;
        return ControlCodes.Create(key, c.MyName, c.Send, Profiles.CodeSource(cfg), issued, until);
    }

    private void UpdateSend(long now)
    {
        if (send is { IsCompleted: true } done)
        {
            send = null;
            SendStatus = done.IsCompletedSuccessfully ? done.Result : $"Couldn't send: {Reason(done.Exception!)}";
        }

        if (send != null || now < sendAt || sendKey == null || sendSecret == null) return;
        var forced = sendAt == 0;
        sendAt = long.MaxValue;

        if (Relay.Length == 0)
        {
            SendStatus = "No relay is set.";
            return;
        }

        if (cfg.Control.Send == ControlAreas.None) return;

        // Automatic sends skip settings that are the same as last time.
        var same = MakeCode(sendKey, 0) + cfg.Control.SendMinutes;
        if (!forced && same == lastSent) return;
        lastSent = same;

        var issued = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var code = MakeCode(sendKey, issued);
        send = Put(Relay, sendSecret, code, issued, stop.Token);
        Sent(issued, sendSecret);
    }

    private void UpdateReceiptPoll(long now)
    {
        if (receiptPoll is { IsCompleted: true } done)
        {
            receiptPoll = null;
            if (done.IsCompletedSuccessfully && done.Result is { } got &&
                JsonConvert.DeserializeObject<Receipt>(got.Text) is { } r)
            {
                receiptSince = got.Ts;
                var who = r.Name is { Length: > 0 } name ? StyleShare.Clip(name, 32) : "Someone you control";
                var at = DateTimeOffset.FromUnixTimeMilliseconds(r.At).ToLocalTime();
                ReceiptStatus = r.Issued == lastIssued
                    ? $"{who} applied it at {at:HH:mm:ss}."
                    : $"{who} applied an earlier code at {at:HH:mm:ss}.";
                if (r.Issued == lastIssued) receiptWatchUntil = 0;
            }
        }

        if (receiptPoll != null || sendSecret == null || Relay.Length == 0) return;
        if (now >= receiptWatchUntil || now < nextReceiptPoll) return;

        nextReceiptPoll = now + PollSeconds * 1000L;
        receiptPoll = Fetch(Relay, sendSecret, receiptSince, stop.Token, Channel.Receipts);
    }

    /// `ts` orders messages in the mailbox. For codes it's the code's own
    /// Issued time, so once it's applied, checks asking for anything newer
    /// than it find nothing.
    internal static async Task<string> Put(string relay, byte[] secret, string text, long ts, CancellationToken ct,
                                           Channel channel = Channel.Codes)
    {
        var data = Seal(secret, text, channel);
        var (key, sig) = SignForRelay(secret, ts, data, channel);
        var body = JsonConvert.SerializeObject(new Message { Key = key, Ts = ts, Data = Convert.ToBase64String(data), Sig = sig });

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await Http.PutAsync($"{relay}/v1/box/{BoxId(secret, channel)}", content, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException(await Problem(res, ct));
        return $"Sent at {DateTime.Now:HH:mm:ss}. They get it at their next check while they're logged in.";
    }

    private static async Task<string> Problem(HttpResponseMessage res, CancellationToken ct)
    {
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

    /// Each channel has its own keys and mailbox. The codes channel's labels
    /// are those from before receipts, so existing pairings keep working.
    private static byte[] Derive(string purpose, Channel channel, byte[] secret)
    {
        var sha = new Sha256Digest();
        var label = Encoding.UTF8.GetBytes(channel == Channel.Codes ? purpose : $"{purpose}-receipt");
        sha.BlockUpdate(label, 0, label.Length);
        sha.BlockUpdate(secret, 0, secret.Length);
        var hash = new byte[sha.GetDigestSize()];
        sha.DoFinal(hash, 0);
        return hash;
    }

    /// The mailbox's name on the relay: 64 hex characters.
    public static string BoxId(byte[] secret, Channel channel = Channel.Codes)
        => Convert.ToHexString(Derive("bcrelay-box", channel, secret)).ToLowerInvariant();

    /// `text` encrypted with ChaCha20-Poly1305: a random 12-byte nonce, then
    /// the ciphertext with its tag. Bound to the mailbox, so it can't be
    /// moved to another.
    public static byte[] Seal(byte[] secret, string text, Channel channel = Channel.Codes)
    {
        var nonce = new byte[12];
        new SecureRandom().NextBytes(nonce);
        var aead = Cipher(true, secret, nonce, channel);
        var plain = Encoding.UTF8.GetBytes(text);
        var output = new byte[12 + aead.GetOutputSize(plain.Length)];
        nonce.CopyTo(output, 0);
        var n = aead.ProcessBytes(plain, 0, plain.Length, output, 12);
        aead.DoFinal(output, 12 + n);
        return output;
    }

    /// The text in a sealed message. Throws InvalidCipherTextException if it
    /// wasn't sealed with this secret and channel, or was changed.
    public static string Open(byte[] secret, byte[] sealedData, Channel channel = Channel.Codes)
    {
        if (sealedData.Length < 12 + 16) throw new InvalidCipherTextException("too short");
        var aead = Cipher(false, secret, sealedData[..12], channel);
        var plain = new byte[aead.GetOutputSize(sealedData.Length - 12)];
        var n = aead.ProcessBytes(sealedData, 12, sealedData.Length - 12, plain, 0);
        n += aead.DoFinal(plain, n);
        return Encoding.UTF8.GetString(plain, 0, n);
    }

    private static ChaCha20Poly1305 Cipher(bool encrypt, byte[] secret, byte[] nonce, Channel channel)
    {
        var aead = new ChaCha20Poly1305();
        aead.Init(encrypt, new AeadParameters(new KeyParameter(Derive("bcrelay-enc", channel, secret)), 128, nonce,
                                              Encoding.ASCII.GetBytes(BoxId(secret, channel))));
        return aead;
    }

    /// The relay key (base64) and its signature (base64) over a write, as
    /// relay/core.js checks it.
    public static (string Key, string Sig) SignForRelay(byte[] secret, long ts, byte[] data, Channel channel = Channel.Codes)
    {
        var key = new Ed25519PrivateKeyParameters(Derive("bcrelay-sign", channel, secret));
        var head = Encoding.UTF8.GetBytes($"bcrelay1\n{BoxId(secret, channel)}\n{ts}\n");
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(head, 0, head.Length);
        signer.BlockUpdate(data, 0, data.Length);
        return (Convert.ToBase64String(key.GeneratePublicKey().GetEncoded()), Convert.ToBase64String(signer.GenerateSignature()));
    }
}
