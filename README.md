<p align="center">
  <img src="src/Wcc.App/Assets/Wcc/Icons/WCC.png" alt="WCC shield icon" width="64" height="64">
</p>

# WCC — Wesnoth Campaign Creator

**Create or edit Wesnoth packages with visual editors or WML.**

### [⬇ Download WCC for Windows or Linux](https://github.com/Eptine/WCC/releases)

**WCC 0.4 · Windows & Linux x64 · Singleplayer**

[Features](#features) · [Planned features](#planned-features) · [Getting started](#getting-started) · [Build from source](#build-from-source) · [Feedback](#feedback)

WCC helps you create campaigns, scenarios, unit types, stories, map items and events for
[The Battle for Wesnoth](https://www.wesnoth.org/). You can also work with existing
campaigns and add-ons. Supported structures have visual controls; custom or
unsupported WML remains accessible through the RAW editor.

WCC is actively developed. Preview builds are still evolving, so keep backups of
important campaigns and Library content while testing.

## Features

| Area | What you can do |
| --- | --- |
| Campaigns | Create campaigns and chapters, manage dependencies and open existing campaign packages. |
| Scenarios | Edit settings, difficulties, sides, leaders, placed units, music, schedules and story slides. |
| Map decorations & items | Right-click a hex to place a decoration or pickup, choose its difficulties and give it a linked event. Edit still images and animated halos, or reuse a preset on several hexes. |
| Events | Build conversations with player choices, branch on a condition or difficulty, and connect answers to shared actions. Place or remove items, grant an object, change a unit, start an attack or end the scenario. |
| Presets | Search Side, Leader, Unit, Event, Item and WML presets by category and scope. Build a pickup from an existing decoration and reuse artwork and events from supported Core or add-on items. |
| Units & Library | Find units by name, ID or add-on. Choose a base unit, see where traits and movement values come from, and override stats, abilities or attacks for a selected difficulty. |
| Animation Editor | Import a sequence, drag and resize poses on the timeline, and preview sprites, halos, missiles and sounds together. Expand a track to edit its conditional variations. |
| Advancements (AMLA) | See which upgrades a unit can earn. Create inline advancements and reusable presets with prerequisites and ordered effects, such as improving an existing attack or adding an ability. |
| Maps & WML | Preview maps, pick coordinates, inspect source and use WML checks and diagnostic reports. |
| WML Editor | Edit WML in a dedicated text editor and follow macro definitions when a source context is available. |
| Problems & WML Tester | Check a campaign or selected files. Open a finding at the affected field or source line. The standalone Tester offers alternatives to wmllint, wmlindent and wmlscope. |

Changes remain pending until you save. Structured editing depends on the source;
complex imported content may need RAW editing. Map previews are available, while
a full terrain/map editor is planned.

**Try a pickup.** Right-click a hex in the scenario map and choose **Place item**.
Choose a preset or create an inline item. Open the item's card and choose
**Create linked event**. The Event Editor fills in the movement trigger and hex
so you can start with the player's choice or the effect of picking it up.
See the [0.4 changelog](CHANGELOG.md#04) for more.

## Planned features

- Project-wide Undo/Redo and more convenient editing workflows.
- More event actions and conditions.
- More animation tools and a personal Library for reusable AMLA effect combinations.
- Custom terrain and terrain painting.
- Faster validation, saving and refresh for large campaigns.
- Share functionality for WCC library entrys
- Automatic Upgrade Script for Wesnoth Campaigns (backporting possible)
- Post 1.0: Support for popular user solutions, like AMLA/Item System from LotI or Multihex-Maps/Complex-Animations like TLU.

This is a direction for development, not a promised release schedule. Features may
be adjusted as testing and feedback shape the project.

## Getting started

Download a **compiled build** using the link above. Prebuilt releases include .NET.
GitHub also provides [source archives](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases) for building the application yourself.

| Platform | Package | Start |
| --- | --- | --- |
| Windows x64 | ZIP | Extract the entire archive, then run `WCC.exe`. |
| Linux x64 | tar.gz | Extract the entire archive, then run `./WCC` in X11 or XWayland. |

1. Extract WCC into a writable folder and keep all included files together.
2. Open **Settings** and select your local Wesnoth installation.
3. Optionally select the add-ons folder for automatic discovery, or attach required
   dependency folders when prompted. Manual attachments last for the current campaign session.
4. Choose **New campaign**, or open an existing campaign's `_main.cfg`.
5. Edit, save explicitly, and reopen your campaign to check the result.

The current target Version is **Wesnoth 1.20**; its 1.19 development line maps to
that target. Testing currently focuses on **1.19.X**. Older Wesnoth Versions are not supported - yet.

WCC keeps `Library/`, `Cache/` and `settings.json` beside its executable. Close WCC
before moving it, and keep its Library and settings with it. Wesnoth installations
and campaign folders remain separate. For Linux system requirements, installation
routes and portable storage details, see [portable builds](docs/portable-builds.md).

**Updating to 0.4.** Close WCC, extract 0.4 into a fresh writable folder and copy
the entire old `Library/` folder and `settings.json` beside the new executable.
WCC refreshes the index from available sources. Open campaigns from their usual
folders, keeping the complete hidden `.wcc/` directory with each campaign.
Version 0.4 reads 0.3 project metadata directly. Opening a campaign that still
has 0.2 metadata upgrades it and keeps a backup. To continue editing a campaign
in an older WCC, use a separate copy of the complete campaign folder.

## Build from source

Install the .NET SDK pinned in [global.json](global.json), then run:

```sh
dotnet build src/Wcc.App/Wcc.App.csproj
dotnet run --project src/Wcc.App/Wcc.App.csproj --no-build
```

[Wcc.App](src/Wcc.App) contains the Avalonia desktop application;
[Wcc.Core](src/Wcc.Core) contains the WML, Library and editing logic.
See the [architecture guide](docs/architecture.md) for more detail, and the
[portable build guide](docs/portable-builds.md) to create standalone packages.

## Feedback

Bug reports and feature suggestions are welcome through the [official Wesnoth Forum Thread](https://forums.wesnoth.org/viewtopic.php?t=60997) or this repository's Issues.
For a bug, include the WCC version, operating system, Wesnoth version, campaign and
dependencies, steps to reproduce, and what you expected versus what happened.
A screenshot, small example or exported WML Tester report can help when relevant.

## License & acknowledgements

WCC's source is [LGPL-3.0-or-later](LICENSE). Bundled libraries, artwork and fonts
retain their own licenses; see [ThirdPartyNotices/WCC.txt](ThirdPartyNotices/WCC.txt).

WCC uses [Avalonia](https://avaloniaui.net/) and resources from The Battle for Wesnoth.
Thanks to their contributors and to everyone testing WCC and sharing feedback :)
