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
internal sealed class LiveControl : IDisposable
{
    public const int SecretSize = 32;

    /// Bounds of ControlSettings.PollSeconds.
    public const int MinPollSeconds = 2, MaxPollSeconds = 60;

    private int PollSeconds => Math.Clamp(cfg.Control.PollSeconds, MinPollSeconds, MaxPollSeconds);

    /// Seconds after a change before AutoSend sends, so a slider drag or a
    /// few quick edits go out as one code.
    private const int SendDelaySeconds = 2;

    private static readonly HttpClient Http = MakeClient();

    private readonly Configuration cfg;
    private readonly CancellationTokenSource stop = new();

    private Task<string?>? poll;
    private long nextPoll;
    private Task<string>? send;
    private long sendAt = long.MaxValue;
    private Ed25519PrivateKeyParameters? sendKey;
    private byte[]? sendSecret;
    private string lastSent = string.Empty;

    /// What the last check or send did, for the settings window.
    public string PollStatus { get; private set; } = string.Empty;
    public string SendStatus { get; private set; } = string.Empty;
    public long PolledAt { get; private set; }

    public LiveControl(Configuration cfg) => this.cfg = cfg;

    public string Relay => Normalise(cfg.Control.RelayUrl);

    public bool CanReceive => ControlCodes.Paired(cfg) && cfg.Control.ControllerSecret.Length > 0 && Relay.Length > 0;

    private static HttpClient MakeClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"BoneCensor/{typeof(LiveControl).Assembly.GetName().Version}");
        return http;
    }

    private static string Normalise(string url) => url.Trim().TrimEnd('/');

    /// Once a frame, on the game's thread: starts checks and sends when
    /// they're due and applies what arrived.
    public void Update()
    {
        var now = Environment.TickCount64;
        UpdatePoll(now);
        UpdateSend(now);
    }

    public void CheckNow() => nextPoll = 0;

    private void UpdatePoll(long now)
    {
        if (poll is { IsCompleted: true } done)
        {
            poll = null;
            PolledAt = now;
            if (done.IsCompletedSuccessfully && done.Result is { } code)
            {
                if (ControlCodes.TryApply(cfg, code, out var note))
                {
                    cfg.Save();
                    Svc.Chat.Print($"BoneCensor: {ControlCodes.Who(cfg)} changed your settings. {note}");
                }

                PollStatus = note;
            }
            else if (done.Exception is { } ex)
            {
                PollStatus = $"Couldn't reach the relay: {Reason(ex)}";
            }
            else
            {
                PollStatus = "Nothing new.";
            }
        }

        if (poll != null || !cfg.Control.Live || !CanReceive || now < nextPoll) return;
        if (!Svc.ClientState.IsLoggedIn) return;

        nextPoll = now + PollSeconds * 1000L;
        poll = Fetch(Relay, Convert.FromBase64String(cfg.Control.ControllerSecret), cfg.Control.LastIssued, stop.Token);
    }

    /// The control code in the mailbox if it's newer than `since`.
    internal static async Task<string?> Fetch(string relay, byte[] secret, long since, CancellationToken ct)
    {
        using var res = await Http.GetAsync($"{relay}/v1/box/{BoxId(secret)}?since={since}", ct);
        if (res.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw new HttpRequestException(await Problem(res, ct));

        var msg = JsonConvert.DeserializeObject<Message>(await res.Content.ReadAsStringAsync(ct));
        return msg?.Data is { } data ? Open(secret, Convert.FromBase64String(data)) : null;
    }

    // ---- sending ----

    /// Sends the current settings as a live code now.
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

        var c = cfg.Control;
        if (c.Send == ControlAreas.None) return;

        // Automatic sends skip settings that are the same as last time.
        var same = ControlCodes.Create(sendKey, c.MyName, c.Send, cfg, 0);
        if (!forced && same == lastSent) return;
        lastSent = same;

        var issued = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var code = ControlCodes.Create(sendKey, c.MyName, c.Send, cfg, issued);
        send = Put(Relay, sendSecret, code, issued, stop.Token);
    }

    /// `ts` is the code's own Issued time, so once it's applied, checks
    /// asking for anything newer than it find nothing.
    internal static async Task<string> Put(string relay, byte[] secret, string code, long ts, CancellationToken ct)
    {
        var data = Seal(secret, code);
        var (key, sig) = SignForRelay(secret, ts, data);
        var body = JsonConvert.SerializeObject(new Message { Key = key, Ts = ts, Data = Convert.ToBase64String(data), Sig = sig });

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await Http.PutAsync($"{relay}/v1/box/{BoxId(secret)}", content, ct);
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
            InvalidCipherTextException => "a message there isn't from your controller's key",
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

    // ---- crypto, all in managed code (see ControlCodes) ----

    public static byte[] NewSecret()
    {
        var s = new byte[SecretSize];
        new SecureRandom().NextBytes(s);
        return s;
    }

    private static byte[] Derive(string purpose, byte[] secret)
    {
        var sha = new Sha256Digest();
        var label = Encoding.UTF8.GetBytes(purpose);
        sha.BlockUpdate(label, 0, label.Length);
        sha.BlockUpdate(secret, 0, secret.Length);
        var hash = new byte[sha.GetDigestSize()];
        sha.DoFinal(hash, 0);
        return hash;
    }

    /// The mailbox's name on the relay: 64 hex characters.
    public static string BoxId(byte[] secret) => Convert.ToHexString(Derive("bcrelay-box", secret)).ToLowerInvariant();

    /// `code` encrypted with ChaCha20-Poly1305: a random 12-byte nonce, then
    /// the ciphertext with its tag. Bound to the mailbox, so it can't be
    /// moved to another.
    public static byte[] Seal(byte[] secret, string code)
    {
        var nonce = new byte[12];
        new SecureRandom().NextBytes(nonce);
        var aead = Cipher(true, secret, nonce);
        var plain = Encoding.UTF8.GetBytes(code);
        var output = new byte[12 + aead.GetOutputSize(plain.Length)];
        nonce.CopyTo(output, 0);
        var n = aead.ProcessBytes(plain, 0, plain.Length, output, 12);
        aead.DoFinal(output, 12 + n);
        return output;
    }

    /// The code in a sealed message. Throws InvalidCipherTextException if it
    /// wasn't sealed with this secret, or was changed.
    public static string Open(byte[] secret, byte[] sealedData)
    {
        if (sealedData.Length < 12 + 16) throw new InvalidCipherTextException("too short");
        var aead = Cipher(false, secret, sealedData[..12]);
        var plain = new byte[aead.GetOutputSize(sealedData.Length - 12)];
        var n = aead.ProcessBytes(sealedData, 12, sealedData.Length - 12, plain, 0);
        n += aead.DoFinal(plain, n);
        return Encoding.UTF8.GetString(plain, 0, n);
    }

    private static ChaCha20Poly1305 Cipher(bool encrypt, byte[] secret, byte[] nonce)
    {
        var aead = new ChaCha20Poly1305();
        aead.Init(encrypt, new AeadParameters(new KeyParameter(Derive("bcrelay-enc", secret)), 128, nonce,
                                              Encoding.ASCII.GetBytes(BoxId(secret))));
        return aead;
    }

    /// The relay key (base64) and its signature (base64) over a write, as
    /// relay/core.js checks it.
    public static (string Key, string Sig) SignForRelay(byte[] secret, long ts, byte[] data)
    {
        var key = new Ed25519PrivateKeyParameters(Derive("bcrelay-sign", secret));
        var head = Encoding.UTF8.GetBytes($"bcrelay1\n{BoxId(secret)}\n{ts}\n");
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(head, 0, head.Length);
        signer.BlockUpdate(data, 0, data.Length);
        return (Convert.ToBase64String(key.GeneratePublicKey().GetEncoded()), Convert.ToBase64String(signer.GenerateSignature()));
    }
}
