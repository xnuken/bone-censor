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

    /// Against a running relay, when BONECENSOR_RELAY names one, e.g.
    /// http://localhost:8080 after `npm start` in relay/.
    [Fact]
    public async Task ARelayPassesCodesThrough()
    {
        var relay = Environment.GetEnvironmentVariable("BONECENSOR_RELAY");
        if (string.IsNullOrEmpty(relay)) return;

        var secret = LiveControl.NewSecret();
        Assert.Null(await LiveControl.Fetch(relay, secret, 0, CancellationToken.None));

        var first = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await LiveControl.Put(relay, secret, "BCCTRL1:first", first, CancellationToken.None);
        Assert.Equal("BCCTRL1:first", await LiveControl.Fetch(relay, secret, 0, CancellationToken.None));
        Assert.Null(await LiveControl.Fetch(relay, secret, first, CancellationToken.None));

        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(
            () => LiveControl.Put(relay, secret, "BCCTRL1:older", first - 1, CancellationToken.None));
        await LiveControl.Put(relay, secret, "BCCTRL1:second", first + 1, CancellationToken.None);
        Assert.Equal("BCCTRL1:second", await LiveControl.Fetch(relay, secret, 0, CancellationToken.None));
    }
}
