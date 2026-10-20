using Xunit;

namespace BoneCensor.Tests;

public class PlayerCopiesTests
{
    [Fact]
    public void SameAppearanceGivesTheSameLook()
    {
        var a = new byte[26];
        var b = new byte[26];
        a[0] = b[0] = 4;
        a[0x17] = b[0x17] = 50;
        Assert.Equal(PlayerCopies.Look(a), PlayerCopies.Look(b));
    }

    [Fact]
    public void AnyChangedByteChangesTheLook()
    {
        var a = new byte[26];
        var before = PlayerCopies.Look(a);
        for (var i = 0; i < a.Length; i++)
        {
            a[i] = 1;
            Assert.NotEqual(before, PlayerCopies.Look(a));
            a[i] = 0;
        }
    }
}
