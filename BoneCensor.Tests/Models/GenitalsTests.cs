using Xunit;

namespace BoneCensor.Tests;

public class GenitalsTests
{
    [Theory]
    [InlineData(GenitalFilter.Any, Genitalia.Penis, true)]
    [InlineData(GenitalFilter.Penis, Genitalia.Penis, true)]
    [InlineData(GenitalFilter.Penis, Genitalia.Vagina, false)]
    [InlineData(GenitalFilter.Vagina, Genitalia.Vagina, true)]
    [InlineData(GenitalFilter.Vagina, Genitalia.Penis, false)]
    [InlineData(GenitalFilter.Penis, Genitalia.Penis | Genitalia.Vagina, true)]
    [InlineData(GenitalFilter.Vagina, Genitalia.Penis | Genitalia.Vagina, true)]
    public void FilterMatchesWhatTheyHave(GenitalFilter filter, Genitalia g, bool expected) =>
        Assert.Equal(expected, Genitals.Matches(filter, g));

    [Fact]
    public void BodyTypeIsTheGuess()
    {
        Assert.Equal(Genitalia.Penis, Genitals.ByBodyType(0));
        Assert.Equal(Genitalia.Vagina, Genitals.ByBodyType(1));
        Assert.Equal(Genitalia.Penis | Genitalia.Vagina, Genitals.ByBodyType(-1));
    }

    [Fact]
    public void StickersFollowWhatTheyHave()
    {
        Assert.Equal(BodyParts.GenitalsMasculine, BodyPartMap.ForGenitals(Genitalia.Penis));
        Assert.Equal(BodyParts.GenitalsFeminine, BodyPartMap.ForGenitals(Genitalia.Vagina));
        Assert.Equal(BodyParts.GenitalsMasculine | BodyParts.GenitalsFeminine,
                     BodyPartMap.ForGenitals(Genitalia.Penis | Genitalia.Vagina));
    }
}
