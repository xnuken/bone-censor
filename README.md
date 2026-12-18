# BoneCensor

A Dalamud plugin for FINAL FANTASY XIV that draws censor regions on characters, anchored to their skeleton bones. Each region follows its bone as the character moves, and is painted with a stack of effects: blur, pixelate, mosaic, box, bars, sticker, noise, text, glitch and silhouette, combined in any order.

This plugin is **not** on the official Dalamud repository and isn't intended to be. Install it from the releases on Forgejo as a custom plugin repository (see [Installing in game](#installing-in-game)), or build it yourself and load it as a dev plugin.

The code lives on [Forgejo](https://git.ishgard.net/julie/bone-censor), where every build and release is made, and is mirrored on [GitHub](https://github.com/xnuken/bone-censor), which has no releases. To report a bug or ask for something, [open an issue on GitHub](https://github.com/xnuken/bone-censor/issues).

Nearly all of this project's code and documentation was written by AI (Anthropic's Claude), and no person has reviewed the code. The plugin says so in a notice the first time it loads, and again under Settings > About. See [AI usage](#ai-usage).

## Features

- **Bone-anchored rules.** Each rule picks a bone (e.g. `j_mune_l`), an offset and a radius. Give it a second bone and it becomes a capsule between the two.
- **Surface anchors.** Pick a spot on a character's mesh (nipple, eye, mouth, a tattoo) and the rule sits on that spot instead of a bone. The spot is remembered by its texture coordinate, so it is found again on other bodies that use the same textures, and it follows the mesh as it moves. On a body whose texture layout differs, it takes the nearest matching point, then the skin nearest where it was picked, before falling back to the bone; the rule shows which it used. Face bones (eyelids, lips, jaw) are also available to ordinary rules.
- **Effect stacks.** Each region is painted with layers drawn bottom to top: blur, mosaic, box, bars, sticker (a PNG, JPG or animated GIF, or one picked per character from a folder; .pstp sticker packs can be imported into one), noise, text (once, or as a wall of repeated rows, with optional drop shadow), glitch, pixelate and silhouette (the body's own shape in one colour, from the equipped models: the skin under the region, or the whole character). Most layers can be feathered so their edge fades out. Bars, text and stickers can turn with the body. Regions can be circles, rounded squares or squares. Pixelate breaks the real game image into blocks, using a live capture of the frame that only runs while a pixelate layer is on screen; it can average several samples per block so fine detail doesn't flicker, and its grid can stay put on the screen or move with the body. Mosaic (a blur with a grid) and glitch are drawn over the image rather than moving real pixels.
- **Under the game's UI.** By default, the censor is drawn into the game's own frame before its nameplates and UI, so they stay on top, and Pixelate doesn't pixelate them. It's drawn from that frame's own camera and poses, so it doesn't trail moving characters. It hooks the game's renderer (the technique comes from Hearthlight); if that isn't possible, for example right after a game update, the censor stays an overlay. It can be turned off in **Settings** to draw as an overlay over everything. In this mode regions and layers can also take a **silhouette** shape: any layer (a blur, pixelation, noise...) cut to the skin under the region or to the whole character. Silhouettes drawn this way have anti-aliased edges, which can be made soft, and one even shade where the body overlaps itself.
- **Styles.** Named effect stacks that any number of rules link to; editing a style restyles all of them. Any rule can instead have its own custom stack. Styles can be copied to the clipboard as text and imported back, to share them or keep a backup, and there are ready-made styles to start from. Each layer can have its own shape and size, text layers take a list of captions, each one turned on or off with a click (or import them from a caption collection .json) and stickers a folder of images, chosen once, in order or at random on a timer, or each time the region comes back into view, optionally the same on every region at once.
- **Sharing a setup.** The Regions tab's **Copy setup** puts every rule, with the styles they use, on the clipboard as text; **Import setup** adds one. Importing never overwrites what you've tuned: a rule you already have (the same rule, or the same name and Bone A) keeps your bones, offsets, radius, anchor, style and overrides, and only gains race overrides for races you hadn't set. Styles you have stay as they are, and a shared style that differs from yours comes in as a copy. Player overrides are never shared, and the import can be undone.
- **Letting someone control your settings.** In the **Control** tab, under **Being controlled**, pair once with a pairing key they made for you, and choose what they can set: who is censored, which regions there are, and how they look. They then send you control codes as text, any way you like, which you apply from the clipboard. Codes are signed: only ones made with the key you paired with, and for you, are applied, and a code that's been changed, is older than the last one, or was made for someone else (including someone they've since removed) is refused, and the parts they set are locked for you while you're paired. No server is involved, and codes carry settings, never who either of you is. Placement, auto-fit and overrides always stay yours, and so does turning censoring on or off. **Release**, or `/censor release`, ends it at any time and unlocks everything. A history shows what each code changed. With **live control**, codes arrive by themselves through a relay instead of being pasted. The relay only sees encrypted messages, deleted after a week, in mailboxes made for each player from a random pairing secret, which only the controller can put codes in, so the people one controller controls can't read or block each other's; BoneCensor doesn't run a relay itself: the controller runs their own, with Docker or straight from its binary (see [relay/README.md](relay/README.md)), and gives its address to the people they control. Codes can come from a profile instead of the controller's own settings, so they can give someone a different setup, and can say how long control lasts (30 minutes to a week), after which it ends by itself. The player controlled can choose to send receipts back, so their controller sees when a code was applied. When the relay can't be reached, checks back off, up to every five minutes.
- **Profiles.** Save who is censored, the regions and the presets as a profile, and switch between profiles from the top of the settings window. Profiles can be edited without changing what's censored now. Switching never changes what a controller sets.
- **Body parts, chances and packs.** Each rule can say which body part it covers. Sticker folders and captions that say what they're meant for (imported .pstp packs and caption files do) then only use the ones for that part, with face and chest following the character's body type and genitals following what the character has. With mesh cover on, a region whose skin shows prefers stickers and captions meant for the bare part, and one with only cloth over it those meant for the covered part. Each sticker and caption also keeps its chance, which weighs the random picks. A sticker folder's images show as thumbnails that turn on or off with a click, and stickers and captions both have a right-click menu for their chance and parts. Importing a pack that's already there offers to update it in place. Imported packs are listed under **Sticker packs** in the Looks tab, where they can be opened or deleted, and are stored relative to the plugin's folder so shared styles that use them work for anyone who imported the same pack.
- **Offset spaces.** Body frame (fractions of torso length, follows the body's facing), bone local (follows the bone's rotation), or world (metres along the world axes).
- **Scaling.** Regions follow the bone's live scale, so Customize+ and the height slider are taken into account. Chest rules can also follow the vanilla bust slider.
- **Per-race offsets.** Target a character and save an offset just for their race and gender.
- **Per-player overrides.** Give one player their own offset, radius and offset space for any rule, or turn a rule off just for them. This is for players whose body mods or scaling the defaults don't fit. Players are matched by name and home world, and player overrides win over race overrides.
- **Penis or vagina, whatever the body type.** Genital mods skin their parts to IVCS bones of their own, so the plugin reads from each character's models whether they have a penis, a vagina or both: a feminine body with Yet Another Hotdog has a penis. Parts an outfit switches off don't count, and a body without any genital mod, such as a vanilla one, goes by body type. A region can be drawn **only if they have** one or the other, the Scope tab can censor only characters who have one, and a region with Body part on Genitals picks stickers and captions to match.
- **Auto-fit.** Every censored character's regions are fitted to their own model by themselves, as they come into range and again when their outfit changes, by measuring where the model's surface actually is from the per-bone bounding boxes in the equipped models or from the decoded mesh vertices. A fit moves the region onto the surface but keeps its radius within a quarter of the rule's own, so the rule still sets the size. These fits are kept in memory only; a player override still wins, and capsules keep their own offset. Each rule can opt out, and **Accuracy > Auto-fit** turns it off for all of them. Target a character and press **Auto-fit from model** to save a fit into the rule instead.
- **Who gets censored.** Everyone, everyone but you, a whitelist or a blacklist of names, players only or NPCs too, filtered further by race, body type and bust slider. Right-click a player anywhere in the game (in the world, the party list, chat, friends) for a BoneCensor submenu: censor them or leave them uncensored (from Everyone or Everyone but me, leaving someone uncensored switches to a blacklist), turn every region or a single one off just for them as a player override, or open the settings.
- **Moodles (optional, off by default).** With the [Moodles](https://github.com/kawaii/Moodles) plugin installed, **Settings > Moodles** can turn on: censoring characters, or leaving them out, by the moodles they show (matched by title, in the Scope tab, and carried by profiles and control codes like the rest of who is censored); switching profile when you get or lose a moodle; putting one of your own moodles on you while censoring is on or while someone controls your settings; and a stats moodle, a copy of one of yours whose title and description can hold placeholders such as `{people}`, `{time}`, `{streak}` or `{caption}` that BoneCensor fills in and updates (at most once a minute by default; only counts, never names, and nothing about who was censored is stored: how many different people is kept as an estimate that can't be checked against a name, with a key that's only ever in memory, so someone seen again after the game or plugin restarts that day counts twice; it needs Moodles' "Allow applying moodles from everyone."). **Ready-made moodles** (Censor Me, Uncensored, Shy, Kept in Check, Censor Tally, Under Control) can be copied from the same section and imported with Moodles' own import button. A notice explains what it does before it's turned on, and putting a moodle on you asks again: once another plugin has changed the moodles applied to you, Moodles currently takes off every moodle applied to you at logout or a zone change (the moodles and presets you've made are kept). BoneCensor works around that by taking off the mark its own changes leave (it reaches into Moodles' settings to do so, and says so in the settings if a Moodles update stops it working). Off, BoneCensor never calls Moodles.
- **Mesh cover.** Finds the actual skin under each region in the character's equipped models, poses it with their live skeleton every frame, and censors wherever it lands on screen. It follows the real shape from any camera angle, where a fixed sphere can leave edges showing. By default it's drawn on top of the rule's sphere. With **Leave arms in front visible**, an arm or hand passing in front of a region, the character's own or that of anyone within 3 m of them (you included, censored or not), is painted back over the censor from the game frame, so only the skin around it stays censored, whatever the layers. Nothing is shown where something censored could be in front of the arm. **Leave legs in front visible** and **Leave the head and hair in front visible** do the same for legs and feet, and for the head, face and hair. **Leave other people in front visible** (drawing under the game's UI only) paints back anyone else's body standing between the camera and a region; what that person's own regions censor stays censored.
- **Clothing detection (optional, off by default).** Probes each region with rays against the equipped models and checks whether they hit skin or opaque cloth. A region is only skipped when it's confidently covered; anything uncertain is still censored. Each region can also be drawn only when at least a set percentage of it is bare skin.
- **Occlusion (optional).** Skips regions that face away from the camera, or are behind walls or other characters. Whenever it isn't sure, it falls back to censoring.
- **Fail-safe.** If a character's skeleton can't be read, their whole body can be covered instead.
- **Status bar toggle.** A "Censor: on" entry in the server info bar. Left-click turns censoring on or off, right-click opens the settings, and its tooltip shows what censoring is costing.

## Building

### Prerequisites

- FINAL FANTASY XIV with XIVLauncher and Dalamud, run with Dalamud at least once.
  - Windows: Dalamud lives in `%AppData%\XIVLauncher\addon\Hooks\dev`.
  - Linux (XIVLauncher.Core): `~/.xlcore/dalamud/Hooks/dev`.
  - Anywhere else: set the `DALAMUD_HOME` environment variable to that directory.
- The .NET 10 SDK.

### Build

```sh
git clone https://git.ishgard.net/julie/bone-censor.git
cd bone-censor
dotnet build -c Release
```

The plugin ends up at `BoneCensor/bin/x64/Release/BoneCensor.dll`, and a packaged copy at `BoneCensor/bin/x64/Release/BoneCensor/latest.zip`.

You can also open `BoneCensor.slnx` in Visual Studio or JetBrains Rider and build from there.

### Tests

```sh
dotnet test
```

The tests cover the parts that don't need the game: the painter's maths, finding where an arm shows in front of the body, surface-anchor triangle maths, config migration, profiles, style and setup import and export, the ready-made styles, control codes and live control, sticker packs and captions, matching moodles, and GIF decoding (against files written by Pillow; `BoneCensor.Tests/tools/make_gif_fixtures.py` regenerates them). They still need Dalamud installed, as for building.

### Previewing the settings window

```sh
tools/ui-preview.sh              # add --advanced for the advanced settings
```

Draws every tab and sub-tab of the settings window to a PNG in `.context/ui-preview/`, without the game, using Dalamud's own ImGui and the plugin's fonts and theme at your Dalamud UI scale. Each picture is as long as its page (`--fixed` cuts it off at the window's height instead). It shows your own settings from `~/.xlcore/pluginConfigs/BoneCensor.json` (only read, never written), or a fresh install's with `--defaults`; `--only control` draws just the pages whose name contains "control". Game services are stand-ins, so anything that needs a character, a target or the screen shows its empty state, and blurs aren't drawn. It runs `BoneCensor.UiPreview` under XIVLauncher's Wine and .NET (on Windows, run that project directly).

### Where things are

The plugin's source in `BoneCensor/` is split by topic; `BoneCensor.Tests/` uses the same folders for the tests of each part.

- `Plugin.cs`, `Svc.cs`: entry point and Dalamud services.
- `Config/`: the settings and styles, their migration, profiles, ready-made styles, and sharing styles or a setup as text.
- `Characters/`: reading skeletons, matching players and their cutscene copies, and where a rule lands on a bone.
- `Models/`: reading `.mdl` files, mesh cover, auto-fit extents and surface anchors.
- `Rendering/`: the renderer, the effect painter, projection, occlusion and frame cost.
- `Content/`: stickers, sticker packs, GIFs, captions and body parts.
- `Control/`: control codes and live control through a relay.
- `Moodles/`: reading and applying moodles through Moodles' IPC, matching them by title, and the workaround for its logout bug.
- `UI/`: the settings window, one file per tab, the server info bar entry and the right-click player menu.
- `Tracy/`: profiling with the Tracy profiler. Only Debug builds ship its client; without it, it does nothing.

`relay/` is the relay for live control (see [relay/README.md](relay/README.md)).

## Installing in game

### From the releases

1. Type `/xlsettings` in chat, open the **Experimental** tab, and add this under **Custom Plugin Repositories**, then tick it and save:
   `https://git.ishgard.net/julie/dalamud-plugins/raw/branch/main/repo.json`

   That's [our plugin repository](https://git.ishgard.net/julie/dalamud-plugins), which lists all of our plugins. To get only BoneCensor, use `https://git.ishgard.net/julie/bone-censor/releases/download/latest/repo.json` instead.
2. Type `/xlplugins`, search for **BoneCensor** and install it. Dalamud offers updates as new releases come out.

### As a dev plugin

1. Type `/xlsettings` in chat, open the **Experimental** tab, and add the full path to `BoneCensor.dll` under **Dev Plugin Locations**. Save.
2. Type `/xlplugins`, go to **Dev Tools > Installed Dev Plugins**, and enable **BoneCensor**.

You only need to add the path once. After rebuilding, reload the plugin from the same screen.

## Releasing

Builds and releases are made only on [Forgejo](https://git.ishgard.net/julie/bone-censor), by its Actions; GitHub is a mirror and builds nothing. Open **Actions > release.yml > Run workflow**, pick which part of the version to raise (minor, patch or major) and run it. It bumps `<Version>` in `BoneCensor/BoneCensor.csproj` and builds and tests that; only if they pass does it commit the new version to `master`, tag the commit `build-<short hash>` and publish a release with the plugin zip and a `repo.json` for the custom repository above. Tick **Dry run** to build and test without pushing or releasing anything.

You can also do it by hand: bump the version, commit, tag the commit `build-<short hash>` and push the tag; the same workflow releases it. Either way, the release notes and the plugin's in-game changelog list the commits since the previous `build-` tag, leaving out version bumps.

## Usage

| Command | Effect |
| --- | --- |
| `/censor` | Open or close the settings window |
| `/censor toggle` | Turn censoring on or off |
| `/censor recal` | Recalibrate the camera (if occlusion misbehaves) |
| `/censor release` | End control by someone else and unlock everything |

The top of the settings window turns censoring on or off (the pill) and says what it's doing right now (how many characters and regions, or why it's paused). **Advanced settings**, at the top right, shows the settings most setups never need; while it's off they're hidden but still apply. **Settings** sets where the censor is drawn and the window's look (see below). The tabs, named the same as in the screen-censor app where they do the same thing:

- **Scope** – who gets censored (everyone, everyone but you, a whitelist or blacklist, players only), max distance, cutscene and gpose behaviour, and the race, body type and bust filters.
- **Regions** – your regions in a list, with the selected one's settings beside it: **Placement**, **Look** (shape, body part and style), **Your target** (auto-fit, picking a spot, saving an offset for their race or just for them) and **Overrides**. Also copying and importing whole setups.
- **Looks** – the default effect stack and named styles in a list, each with a live preview, plus import from the clipboard, ready-made styles, and your imported sticker packs. A rule's **Style** picker links it to one, or gives it a custom stack of its own.
- **Accuracy** – **Mesh cover** (mesh cover, clothing detection, and what they find on your target), **Occlusion** (occlusion mode and camera status) and **Auto-fit** (fitting every character, and with Advanced settings on, how fits measure).
- **Control** – **Being controlled** (what someone can set, pairing with the pairing key they give you, applying their control codes, live codes and Release), **Controlling others** (the people you control and their pairing keys, what your codes set, sending them, and your key's fingerprint) and **Relay** (the relay live codes go through).
- **Profiles** – save, switch to, edit and update profiles.
- **Settings** – drawing under the game's UI, the server info bar entry, the window's look (see below), Moodles, where the plugin keeps its settings file and its theme files, and **About**, which shows the notice on how BoneCensor is made again.
- **Debug** – what censoring costs per frame, on-screen markers and their legend, logging, and the targeted character's bones (click a name to copy it); with Advanced settings on, also the model cache.

Three default regions (left chest, right chest, groin) are created on first run. The first time the plugin loads, the settings window opens with a notice on how BoneCensor is made (see [AI usage](#ai-usage)); it opens by itself on each load until you press **I understand**.

### The window's look

The **Settings** tab picks a theme: Redaction (the default), Phosphor, Amber, Cold, Paper (light), two colours of your own (a background and an accent), or a theme file. It also sets the window's typefaces: for page titles (Fraunces, Martian Mono, VT323 or Iosevka), for the small spaced capitals (Martian Mono or Iosevka) and for the rest of the text (Dalamud's own, Iosevka or Iosevka Aile), and how a title appears when a tab opens (resolving out of block characters, a bar wiping off, or at once). A theme is a small JSON file of colours; **Copy this theme** puts one on the clipboard, **Paste a theme** adds one (from here or from the screen-censor app, which uses the same files) and **Folder** opens the folder where a file dropped in shows in the list. The plugin's fonts (Fraunces, Martian Mono, VT323, Iosevka, Iosevka Aile and Noto Sans Mono's box characters) are all under the SIL Open Font License, licences in `Fonts/`; Iosevka's are cut down to Latin, punctuation, arrows and box drawing. Text is in Dalamud's font unless you pick another, and a picked one uses Dalamud's for any character it hasn't got, so names and captions in any script still show.

### Tips

- **Placing a rule:** tick **Show markers** in the Regions tab. Yellow is the raw bone, green is the offset point, and the blue line is the body's forward direction.
- **Auto-fit:** target a character standing in a neutral pose, set the rule's offset roughly in the right direction, then press **Auto-fit from model**. The first fit on a character parses all their equipped models, which takes a moment.
- **Censoring a spot with no bone:** target a character, select the rule, press **Pick a spot on them** under Your target, and click the spot in the game. Bone A and Offset are rewritten to the spot as a fallback for bodies where it can't be found. Right-click cancels.
- **Someone's body doesn't fit the defaults:** target them, select the rule, and press **Give them their own offset** under Your target. It starts from what they get now. Adjust it, or press **Auto-fit from model** to refit just their override.
- **Edges still show at some angles:** make sure **Mesh cover** is on (Accuracy > Mesh cover), and with Advanced settings on, raise **Skin search radius** or **Cover padding**. Turn on **Show markers** to see the mesh cover outline and its skin points in magenta.
- **Bone names:** use **Debug**, under Your target's bones. Modded bodies (e.g. IVCS) add extra bones.
- **Stuttering in crowds:** check the cost readout at the top of **Debug** first. Many blur passes point at feathered blurs; many pixelate quads at Smooth pixelation or small cells. Otherwise lower **Max distance**, or set occlusion to **Off** or **Facing only**. It also shows how often **Max regions per frame** (an advanced setting in the Scope tab) is reached; past it, characters get a plain full-body blur (**Cover characters past the cap**, on by default) or nothing.
- **Occlusion hides a censor that should be visible:** with Advanced settings on, raise **Backface slack** or **Hide after N frames** (Accuracy > Occlusion), or set occlusion to **Off** for maximum reliability.

### How clothing detection works, and its limits

Each region is probed with 25 rays: at its centre and a ring around it, straight on and tilted about 35° four ways. Whatever each ray hits first is classified by its material's shader: the game's skin shader (which body mods also use) counts as skin, and the regular character shaders count as cloth. Glass and stocking shaders count as see-through. Parts of a model the game has hidden (e.g. body pieces under boots) are left out.

A region is skipped only when every body slot (top, hands, legs, feet) decoded, at least half the rays met the body, at least 80% of those hit cloth, and no more than **Skin rays tolerated** hit skin. Rays that miss the body (past its edge, or between the legs) don't count either way.

Each region can also be drawn **only if skin shows**: set a percentage under Look, and it's drawn only when at least that share of the rays that meet the body hit skin (anything unclassified counts as skin). This works whether clothing detection is on or not, and until a region is measured, or when a body slot didn't decode, it's drawn. Accuracy > Mesh cover shows the percentage on your target. Vanilla smallclothes need about 3, because bare skin right at a hem catches a grazing ray or two.

It can't see through texture tricks. Lace, mesh, or alpha-cut cloth on an ordinary cloth shader looks opaque to this check, and so does a body mod that paints nudity onto a cloth material. Leave it off if you need certainty.

## Troubleshooting

Logs go to the Dalamud log. Open it with `/xllog` and filter on `BoneCensor`. **Debug** has buttons that dump camera and occlusion diagnostics there.

- **"Camera NOT calibrated"** – occlusion stays off and everything is censored. Try `/censor recal` or change zones.
- **Walls don't block** – in Accuracy > Occlusion, with Advanced settings on, try a **Layer mask** of `2147483647`.
- **Accuracy > Mesh cover says a body slot failed to decode** – that character's region falls back to the sphere and is never treated as clothed. The model's error is in `/xllog`.
- **Auto-fit says no usable vertices** – set **Fit source** to *Auto* or *Bone bounding box* in **Accuracy > Auto-fit**, with Advanced settings on.
- **Settings look wrong after an update** – when an update converts your settings, the old file is kept first as `settings-v<N>.backup.json` in the plugin's config folder (`pluginConfigs/BoneCensor` in Dalamud's config directory). To go back, unload the plugin, copy it over `pluginConfigs/BoneCensor.json`, and load the previous build.
- **Deleted a rule or style by mistake** – the Regions and Looks tabs show an **Undo delete** button for the last one deleted, until you delete another or reload the plugin.

If none of that helps, [open an issue on GitHub](https://github.com/xnuken/bone-censor/issues) with what you did, what happened, the plugin version (in `/xlplugins`) and the `BoneCensor` lines from `/xllog`.

## AI usage

This project is almost entirely AI-generated. To be specific:

- **Code:** the plugin, the tests, the relay and the release workflows were written by AI, nearly all of it by Claude (Opus, with a few commits by Sonnet) through Claude Code. The starting point was Dalamud's SamplePlugin template, which was written by people. The first large commit was also AI-generated, though it doesn't say so in its message; every commit after it that was made with Claude carries a `Co-Authored-By: Claude` line.
- **Documentation:** this README, the relay's README, commit messages and the in-game text were written by AI too.
- **In the plugin:** the first time it loads, BoneCensor opens a notice that says all of this before it's used, and it stays under **Settings > About**. No AI runs in the plugin, and nothing about your game, your screen or other characters is sent to an AI; the only connection it makes is to a live-control relay, if you set one up.
- **What a person does:** the maintainer decides what the plugin should do and how it should behave, directs the AI, and tests changes in game. The maintainer does not write the code and does not review it line by line.
- **What that means for you:** the code hasn't had a human code review. The tests and in-game testing catch a lot, but not everything. Keep that in mind before relying on it, especially for control codes, the live-control relay and their cryptography. Claude reviewed that part and the problems it found were fixed, but that review was by the same kind of AI that wrote the code, and no person has audited it.

## License

[AGPL-3.0](LICENSE.md).
