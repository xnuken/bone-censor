using System;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto;
using Xunit;

namespace BoneCensor.Tests;

public class LiveControlTests
{
    [Fact]
    public void ASealedCodeOpensOnlyInItsMailbox()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var box = LiveControl.Codes(key, secret);
        var sealedCode = LiveControl.Seal(box, "BCCTRL1:abc.def");

        Assert.Equal("BCCTRL1:abc.def", LiveControl.Open(box, sealedCode));
        Assert.Throws<InvalidCipherTextException>(() => LiveControl.Open(LiveControl.Codes(key, LiveControl.NewSecret()), sealedCode));

        sealedCode[^1] ^= 1;
        Assert.Throws<InvalidCipherTextException>(() => LiveControl.Open(box, sealedCode));
    }

    [Fact]
    public void ThePlayerFindsTheMailboxTheirControllerWrites()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var mine = LiveControl.Codes(key, secret);
        var theirs = LiveControl.CodesAt(LiveControl.CodesBoxKey(key, secret), secret);

        Assert.Matches("^[0-9a-f]{64}$", mine.Id);
        Assert.Equal(mine.Id, theirs.Id);
        Assert.Null(theirs.Writer);
        Assert.Equal("hi", LiveControl.Open(theirs, LiveControl.Seal(mine, "hi")));

        // Another person, or another controller with the same secret, gets
        // another mailbox: the secret alone can't write there.
        Assert.NotEqual(mine.Id, LiveControl.Codes(key, LiveControl.NewSecret()).Id);
        Assert.NotEqual(mine.Id, LiveControl.Codes(ControlCodes.NewKey(), secret).Id);
        Assert.NotEqual(mine.Id, LiveControl.Receipts(secret).Id);
        Assert.Throws<InvalidOperationException>(() => LiveControl.SignForRelay(theirs, 1, new byte[] { 1 }));
    }

    [Fact]
    public void ReceiptsUseTheirOwnMailboxAndKeys()
    {
        var secret = LiveControl.NewSecret();
        var receipts = LiveControl.Receipts(secret);
        var codes = LiveControl.CodesAt(LiveControl.CodesBoxKey(ControlCodes.NewKey(), secret), secret);

        var receipt = LiveControl.Seal(receipts, "applied");
        Assert.Equal("applied", LiveControl.Open(receipts, receipt));
        Assert.Throws<InvalidCipherTextException>(() => LiveControl.Open(codes, receipt));
    }

    [Fact]
    public void TagsAreFixedPerSecretAndShort()
    {
        var secret = LiveControl.NewSecret();
        Assert.Equal(LiveControl.Tag(secret), LiveControl.Tag((byte[])secret.Clone()));
        Assert.NotEqual(LiveControl.Tag(secret), LiveControl.Tag(LiveControl.NewSecret()));
        Assert.Equal(12, LiveControl.Tag(secret).Length);
    }

    /// The same vector is in relay/src/relay.rs, so the two agree on
    /// which mailbox a key owns.
    [Fact]
    public void AMailboxIsNamedAfterTheKeyThatWritesToIt()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)i;
        Assert.Equal("c2c79355ff4c81434f468dbbef945e13475dfecfa61e45306d979a0b2532173b", LiveControl.BoxIdOf(key));

        var box = LiveControl.Codes(ControlCodes.NewKey(), LiveControl.NewSecret());
        var (pub, _) = LiveControl.SignForRelay(box, 1, new byte[] { 1 });
        Assert.Equal(box.Id, LiveControl.BoxIdOf(Convert.FromBase64String(pub)));
    }

    [Fact]
    public void ALiveKeyCodeCarriesItsSecret()
    {
        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var code = ControlCodes.KeyCode(key, secret);

        Assert.StartsWith(ControlCodes.LiveKeyPrefix, code);
        Assert.True(ControlCodes.TryReadKey(code, out var pub, out var read, out var box, out var error), error);
        Assert.Equal(Convert.ToBase64String(secret), read);
        Assert.Equal(Convert.ToBase64String(LiveControl.CodesBoxKey(key, secret)), box);
        Assert.Equal(ControlCodes.Fingerprint(key), ControlCodes.Fingerprint(pub));

        Assert.False(ControlCodes.TryReadKey(code[..^4], out _, out _, out _, out _));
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

        var key = ControlCodes.NewKey();
        var secret = LiveControl.NewSecret();
        var codes = LiveControl.Codes(key, secret);
        var reader = LiveControl.CodesAt(LiveControl.CodesBoxKey(key, secret), secret);
        var receipts = LiveControl.Receipts(secret);
        Assert.Null(await LiveControl.Fetch(relay, reader, 0, CancellationToken.None));

        var first = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await LiveControl.Put(relay, codes, "BCCTRL1:first", first, CancellationToken.None);
        Assert.Equal("BCCTRL1:first", (await LiveControl.Fetch(relay, reader, 0, CancellationToken.None))?.Text);
        Assert.Null(await LiveControl.Fetch(relay, reader, first, CancellationToken.None));

        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(
            () => LiveControl.Put(relay, codes, "BCCTRL1:older", first - 1, CancellationToken.None));
        await LiveControl.Put(relay, codes, "BCCTRL1:second", first + 1, CancellationToken.None);
        Assert.Equal("BCCTRL1:second", (await LiveControl.Fetch(relay, reader, 0, CancellationToken.None))?.Text);

        // Receipts have a mailbox of their own.
        Assert.Null(await LiveControl.Fetch(relay, receipts, 0, CancellationToken.None));
        await LiveControl.Put(relay, receipts, "receipt", first + 2, CancellationToken.None);
        Assert.Equal("receipt", (await LiveControl.Fetch(relay, receipts, 0, CancellationToken.None))?.Text);
        Assert.Equal("BCCTRL1:second", (await LiveControl.Fetch(relay, reader, 0, CancellationToken.None))?.Text);

        Assert.Equal(HealthState.Ok, (await LiveControl.CheckHealth(relay, CancellationToken.None)).State);
    }
}
