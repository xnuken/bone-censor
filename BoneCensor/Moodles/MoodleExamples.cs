using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace BoneCensor;

/// Ready-made moodles to copy into Moodles: its moodle list imports one from
/// the clipboard (the file button), as the JSON of its MyStatus. BoneCensor
/// never adds them itself. Icons are game status icons, checked by eye:
/// 215012 Blind (sunglasses), 213308 Eyes Open, 215673 Concealed (peeking
/// eyes), 215003 Bind, 215986 Glassy-eyed (a watching eye).
internal static class MoodleExamples
{
    /// UIColor row 541, #C05BFE: a purple Moodles has no name for.
    private const string Purple = "541";

    /// Moodles' StatusType.
    private const int Positive = 0, Negative = 1, Special = 2;

    public sealed record Example(string Name, string For, uint Icon, int Type, string Title, string Description);

    public static readonly IReadOnlyList<Example> All = new[]
    {
        new Example("Censor Me", "Scope: \"Also censor anyone showing\"", 215012, Negative,
            "[color=Pink][glow=DarkRed]Censor Me[/glow][/color]",
            "Please keep me [color=Pink]covered[/color]. BoneCensor users who censor this moodle will."),
        new Example("Uncensored", "Scope: \"Don't censor anyone showing\"", 213308, Positive,
            "[color=LightGreen]Uncensored[/color]",
            "I'd rather [color=LightGreen]not[/color] be censored. BoneCensor users who leave this moodle out won't."),
        new Example("Shy", "Switch profile by moodle, e.g. to a stricter profile", 215673, Special,
            "[color=Pink][i]Shy[/i][/color]",
            "Feeling [color=Pink]shy[/color]: everything's a little more [i]covered up[/i] for now."),
        new Example("Kept in Check", "Show a moodle on me: while I'm controlled", 215003, Negative,
            "[color=" + Purple + "]Kept in Check[/color]",
            "Someone else decides what I get to [i]see[/i]."),
        new Example("Censor Tally", "Show a moodle with stats: the template", 215986, Special,
            "Censored [color=Gold]{people}[/color] today",
            "[color=Gold]{regions}[/color] regions on [color=Gold]{people}[/color] people today, " +
            "[color=LightBlue]{time}[/color] in all.\n" +
            "Right now: [color=Orange]{onscreen}[/color] regions on [color=Orange]{nearby}[/color] characters.\n" +
            "Most censored: [color=Pink]{part}[/color]. Streak: [color=Gold]{streak}[/color] days."),
        new Example("Under Control", "Show a moodle with stats: the template, while someone controls you", 215003, Negative,
            "Under [color=" + Purple + "]{controller}[/color]'s control",
            "[color=LightBlue]{control_left}[/color] left. [color=Gold]{codes}[/color] codes from them today."),
    };

    /// What Moodles' import reads: a MyStatus without a GUID (it gets a new
    /// one), without a time limit. "Version": 2 keeps Moodles from migrating
    /// it as a pre-2 moodle, which would write ChainTrigger as a bool.
    public static string Json(Example e) => JsonConvert.SerializeObject(new Dictionary<string, object>
    {
        ["Version"] = 2,
        ["IconID"] = e.Icon,
        ["Title"] = e.Title,
        ["Description"] = e.Description,
        ["CustomFXPath"] = "",
        ["Type"] = e.Type,
        ["Modifiers"] = 0,
        ["Stacks"] = 1,
        ["StackSteps"] = 0,
        ["ChainedStatus"] = Guid.Empty,
        ["ChainTrigger"] = 0,
        ["Applier"] = "",
        ["Dispeller"] = "",
        ["Persistent"] = false,
        ["Days"] = 0,
        ["Hours"] = 0,
        ["Minutes"] = 0,
        ["Seconds"] = 0,
        ["NoExpire"] = true,
        ["AsPermanent"] = false,
    });
}
