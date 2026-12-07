using System;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto;
using Xunit;

namespace BoneCensor.Tests;

public class LiveControlTests
{
    [Fact]
    public void ASealedCodeOpensOnlyWithItsSecret()
    {
        var secret = LiveControl.NewSecret();
        var sealedCode = LiveControl.Seal(secret, "BCCTRL1:abc.def");

        Assert.Equal("BCCTRL1:abc.def", LiveControl.Open(secret, sealedCode));
        Assert.Throws<InvalidCipherTextException>(() => LiveControl.Open(LiveControl.NewSecret(), sealedCode));

        sealedCode[^1] ^= 1;
        Assert.Throws<InvalidCipherTextException>(() => LiveControl.Open(secret, sealedCode));
    }

    [Fact]
    public void MailboxIdsAreFixedPerSecretAndUnlinkable()
    {
        var secret = LiveControl.NewSecret();
        var id = LiveControl.BoxId(secret);

        Assert.Matches("^[0-9a-f]{64}$", id);
        Assert.Equal(id, LiveControl.BoxId((byte[])secret.Clone()));
        Assert.NotEqual(id, LiveControl.BoxId(LiveControl.NewSecret()));
    }

    [Fact]
    public void ReceiptsUseTheirOwnMailboxAndKeys()
    {
        var secret = LiveControl.NewSecret();
        Assert.NotEqual(LiveControl.BoxId(secret), LiveControl.BoxId(secret, Channel.Receipts));

        var receipt = LiveControl.Seal(secret, "applied", Channel.Receipts);
        Assert.Equal("applied", LiveControl.Open(secret, receipt, Channel.Receipts));
        Assert.Throws<InvalidCipherTextException>(() => LiveControl.Open(secret, receipt));
    }

    /// The same vector is in relay/src/relay.rs, so the two agree on
    /// which mailbox a key owns.
    [Fact]
    public void AMailboxIsNamedAfterTheKeyThatWritesToIt()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)i;
        Assert.Equal("c2c79355ff4c81434f468dbbef945e13475dfecfa61e45306d979a0b2532173b", LiveControl.BoxIdOf(key));

        var secret = LiveControl.NewSecret();
        var (pub, _) = LiveControl.SignForRelay(secret, 1, new byte[] { 1 });
        Assert.Equal(LiveControl.BoxId(secret), LiveControl.BoxIdOf(Convert.FromBase64String(pub)));
    }

    [Fact]
    public void FailedChecksWaitLongerUpToFiveMinutes()
    {
        Assert.Equal(10, LiveControl.Backoff(5, 1));
        Assert.Equal(40, LiveControl.Backoff(5, 3));
        Assert.Equal(300, LiveControl.Backoff(5, 10));
        Assert.Equal(300, LiveControl.Backoff(60, 1000));
    }

    [Fact]
    public void ALiveKeyCodeCarriesItsSecret()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var code = ControlCodes.KeyCode(key, secret);

        Assert.StartsWith(ControlCodes.LiveKeyPrefix, code);
        Assert.True(ControlCodes.TryReadKey(code, out var pub, out var read, out var error), error);
        Assert.Equal(Convert.ToBase64String(secret), read);
        Assert.Equal(ControlCodes.Fingerprint(key), ControlCodes.Fingerprint(pub));

        Assert.False(ControlCodes.TryReadKey(code[..^4], out _, out _, out _));
    }

    private static LiveControl.HealthAnswer Answer(int protocol = LiveControl.Protocol, string storage = "ok",
                                                   bool full = false, string? build = "build-1234567")
        => new() { Service = "bonecensor-relay", Protocol = protocol, Version = "0.1.0", Build = build,
                   Uptime = 90_000, Storage = storage, Full = full };

    [Fact]
    public void AHealthyRelayIsWorkingAndSaysItsBuild()
    {
        var h = LiveControl.Describe(Answer(), 42);
        Assert.Equal(HealthState.Ok, h.State);
        Assert.Equal("Working: build-1234567, up 1d 1h, answered in 42 ms.", h.Text);
        Assert.Contains("version 0.1.0", LiveControl.Describe(Answer(build: null), 42).Text);
    }

    [Fact]
    public void ARelayOnAnotherProtocolOrThatCantSaveFails()
    {
        Assert.Contains("Update BoneCensor", LiveControl.Describe(Answer(protocol: LiveControl.Protocol + 1), 1).Text);
        Assert.Contains("update it", LiveControl.Describe(Answer(protocol: LiveControl.Protocol - 1), 1).Text);
        Assert.Equal(HealthState.Failed, LiveControl.Describe(Answer(protocol: 1), 1).State);
        Assert.Equal(HealthState.Failed, LiveControl.Describe(Answer(storage: "failing"), 1).State);
        Assert.Equal(HealthState.Warning, LiveControl.Describe(Answer(full: true), 1).State);
    }

    /// Against a running relay, when BONECENSOR_RELAY names one, e.g.
    /// http://localhost:8080 after `cargo run` in relay/.
    [Fact]
    public async Task ARelayPassesCodesThrough()
    {
        var relay = Environment.GetEnvironmentVariable("BONECENSOR_RELAY");
        if (string.IsNullOrEmpty(relay)) return;

        var secret = LiveControl.NewSecret();
        Assert.Null(await LiveControl.Fetch(relay, secret, 0, CancellationToken.None));

        var first = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await LiveControl.Put(relay, secret, "BCCTRL1:first", first, CancellationToken.None);
        Assert.Equal("BCCTRL1:first", (await LiveControl.Fetch(relay, secret, 0, CancellationToken.None))?.Text);
        Assert.Null(await LiveControl.Fetch(relay, secret, first, CancellationToken.None));

        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(
            () => LiveControl.Put(relay, secret, "BCCTRL1:older", first - 1, CancellationToken.None));
        await LiveControl.Put(relay, secret, "BCCTRL1:second", first + 1, CancellationToken.None);
        Assert.Equal("BCCTRL1:second", (await LiveControl.Fetch(relay, secret, 0, CancellationToken.None))?.Text);

        // Receipts have a mailbox of their own.
        Assert.Null(await LiveControl.Fetch(relay, secret, 0, CancellationToken.None, Channel.Receipts));
        await LiveControl.Put(relay, secret, "receipt", first + 2, CancellationToken.None, Channel.Receipts);
        Assert.Equal("receipt", (await LiveControl.Fetch(relay, secret, 0, CancellationToken.None, Channel.Receipts))?.Text);
        Assert.Equal("BCCTRL1:second", (await LiveControl.Fetch(relay, secret, 0, CancellationToken.None))?.Text);

        Assert.Equal(HealthState.Ok, (await LiveControl.CheckHealth(relay, CancellationToken.None)).State);
    }
}
