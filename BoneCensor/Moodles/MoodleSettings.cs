using System;
using System.Collections.Generic;

namespace BoneCensor;

/// Using the Moodles plugin (custom status effects), all off unless turned
/// on. Who is censored by moodle lives with the rest of who is censored
/// (Configuration.MoodlesCensor, MoodlesSkip), so profiles and controllers
/// carry it; it only applies while Enabled is on.
[Serializable]
public class MoodleSettings
{
    /// Talk to Moodles at all. Off: BoneCensor never calls it.
    public bool Enabled = false;

    /// The notice about using Moodles was read and accepted once, so turning
    /// it on again doesn't show it; it can still be read from the settings.
    public bool SeenNotice = false;

    /// The same for the warning before ShowOnMe.
    public bool SeenShowOnMeNotice = false;

    /// Switch profile when you get or lose a moodle.
    public List<MoodleTrigger> Triggers = new();

    /// Put one of your own moodles on you while censoring is on, or while
    /// someone controls your settings. Off by default, since Moodles wipes
    /// the moodles of a character another plugin changed (see MoodleWatch).
    public bool ShowOnMe = false;

    /// Undo the mark Moodles leaves on your moodles for each of BoneCensor's
    /// calls, which gets them all deleted at logout (MoodlesFlagFix).
    public bool KeepMyMoodles = true;

    /// Your moodle (by Id, from your Moodles list) to show while censoring
    /// is on; empty for none.
    public Guid WhileCensoring = Guid.Empty;

    /// Your moodle to show while someone controls your settings; empty for none.
    public Guid WhileControlled = Guid.Empty;

    /// The moodles BoneCensor has put on you and not yet taken off, kept
    /// across sessions so one left over is taken off once it's not wanted.
    public List<Guid> PutOn = new();
}

/// When you get a moodle with this title, switch to OnProfile; when it goes,
/// to OffProfile, if one is set.
[Serializable]
public class MoodleTrigger
{
    public Guid Id = Guid.NewGuid();
    public string Title = string.Empty;
    public Guid OnProfile = Guid.Empty;
    public Guid OffProfile = Guid.Empty;
}
