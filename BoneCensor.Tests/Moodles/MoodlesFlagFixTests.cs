using System.Collections.Generic;
using Xunit;

// Stand-ins shaped like Moodles' own objects, by name: what MoodlesFlagFix
// reaches for (Moodles.Moodles.P.Config.StatusManagers[key].WasTouchedByIPC).
namespace Moodles
{
    public class Moodles
    {
        public static Moodles? P;
        public Config Config = new();
    }

    public class Config
    {
        public Dictionary<string, MyStatusManager> StatusManagers = new();
    }

    public class MyStatusManager
    {
        public bool WasTouchedByIPC;
    }
}

namespace BoneCensor.Tests
{
    public class MoodlesFlagFixTests
    {
        private const string Me = "Some One@Twintania";
        private readonly List<string> warnings = new();

        private MoodlesFlagFix Fix(bool found = true)
            => new(() => new[] { found ? typeof(MoodlesFlagFixTests).Assembly : typeof(string).Assembly }, warnings.Add);

        private static Dictionary<string, global::Moodles.MyStatusManager> Managers()
        {
            global::Moodles.Moodles.P = new global::Moodles.Moodles();
            return global::Moodles.Moodles.P.Config.StatusManagers;
        }

        [Fact]
        public void TheMarkBoneCensorsCallLeavesIsTakenOff()
        {
            var managers = Managers();
            var mine = managers[Me] = new global::Moodles.MyStatusManager();
            var fix = Fix();

            Assert.True(fix.Around(Me, () => mine.WasTouchedByIPC = true));
            Assert.False(mine.WasTouchedByIPC);
            Assert.True(fix.Helped);
            Assert.Equal(string.Empty, fix.Problem);
        }

        [Fact]
        public void AMarkAnotherPluginLeftStays()
        {
            var managers = Managers();
            var mine = managers[Me] = new global::Moodles.MyStatusManager { WasTouchedByIPC = true };
            var fix = Fix();

            fix.Around(Me, () => true);
            Assert.True(mine.WasTouchedByIPC);
            Assert.False(fix.Helped);
        }

        [Fact]
        public void AManagerTheCallMadeIsUnmarkedToo()
        {
            var managers = Managers();
            var fix = Fix();

            fix.Around(Me, () =>
            {
                managers[Me] = new global::Moodles.MyStatusManager { WasTouchedByIPC = true };
                return true;
            });
            Assert.False(managers[Me].WasTouchedByIPC);
        }

        [Fact]
        public void OtherPlayersAreLeftAlone()
        {
            var managers = Managers();
            var them = managers["Someone Else@Twintania"] = new global::Moodles.MyStatusManager();
            Fix().Around(Me, () => them.WasTouchedByIPC = true);
            Assert.True(them.WasTouchedByIPC);
        }

        [Fact]
        public void WithoutMoodlesTheCallStillRunsAndSaysWhy()
        {
            var fix = Fix(found: false);
            var ran = false;
            Assert.True(fix.Around(Me, () => ran = true));
            Assert.True(ran);
            Assert.NotEmpty(fix.Problem);
            Assert.Single(warnings);

            fix.Around(Me, () => true);
            Assert.Single(warnings);   // said once, not on every call
        }
    }
}
