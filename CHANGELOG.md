# Changelog

## 0.4

### Map decorations and pickup presets

- Right-click a hex to place an inline item or a preset and choose which difficulties it appears on. The Items tab shows artwork and linked events. Select a card to find its hex, hide an overlay to work underneath it, or remove a placement and choose which separate events to remove with it.
- Choose a base image, edit a still texture, or arrange a looping halo on the animation timeline. When a preset draws several layers at the same hex, its map card shows them together. The preset editor lets you inspect the individual layers.
- Reuse a decoration across a campaign or chapter. To make a pickup, use the decoration as its base and add a movement event or an existing Event preset. Supported Core and add-on items can supply artwork and handlers too. Updating a shared campaign preset updates its placements.

### Event Editor

- Build a pickup or a conversation on one canvas. A filter has True and False exits, a player choice has an exit for each answer, and a Difficulty node gives each campaign difficulty its own path. Connect branches to a shared action, return an answer to its question, or leave a path open to end it.
- Create or remove map items, give a unit an object with effects, change a unit directly, deal damage or start an attack. **Create linked event** fills in the item's movement trigger and hex. Use the triggering unit as a speaker or choose a random unit that matches a type.
- The icon palette, highlighted missing fields and branch-aware **Arrange** command make larger graphs easier to follow. Click a port to disconnect or rewire it, and pan the canvas with the middle mouse button.

### Other changes

- The Preset Manager has searchable category tabs and artwork previews. Edit Unit and Item presets in the form or create a reusable WML macro with the RAW editor.
- Place units and items and edit their events before a single Save. Middle-drag to pan the map, hover to inspect a hex, or right-click to select it. Updated button icons give consistent hover and click feedback.
- WCC asks the selected Wesnoth executable for its version on Windows and Linux. This fixes detection for installations such as 1.19.30 that report a different version in their Windows file information.

### Updating to 0.4

Close WCC, extract 0.4 into a fresh writable folder and copy the complete old `Library/` and `settings.json` beside the executable. Open your campaign from its usual location with its complete hidden `.wcc/` directory. WCC reads 0.3 project metadata directly and upgrades older 0.2 metadata on open. See the [portable update instructions](docs/portable-builds.md#updating-a-portable-installation).

## 0.3

### Highlights

- **Animation Editor.** Build animations on a timeline with sprite, halo, missile and sound tracks. Import image sequences, drag and resize frames, and align a pose with the previous one. Expand a track to edit just the frames or properties that change with facing, terrain, strike result or another condition. The live preview shows which variation is playing and includes shared frames at their resulting times.
- **After Max Level Advancement (AMLA) editor.** Inspect individual choices from inline WML, macros and base units, including bundles that supply several advancements. Create inline advancements and reusable AMLA presets with icons, prerequisites, exclusions and ordered effects. Pick a target and action to change a stat, modify a weapon, or add an ability or special. Quick controls handle healing, curing and required XP. The editor distinguishes strict AMLAs from choices that can appear alongside a normal advancement.
- **Unit Editor Upgrade.** Search campaign and Library units by name, ID or add-on. Set a base unit and override inherited values for the unit or a particular difficulty. Manage traits, edit terrain defense and damage resistance as gameplay percentages, and set movement, vision and jamming costs. Advanced weapon settings include accuracy, parry, usage costs and attack and defense weights.


### Other changes

- Preview the preprocessor branches used in a Library unit, or select a campaign difficulty or flag to author an override. When cloning a unit into the WCC Library, choose which campaign-dependent values to keep.
- Save related campaign, scenario and unit changes together across difficulties. This includes credits and difficulty cards, sides and leaders, placed units, dialogue, playlists, schedules and RAW edits. For example, you can add a leader and select them as a speaker before saving. Save identifies external source changes and keeps unapplied edits available for review.
- The **Problems** tab checks saved campaign files and links findings to the affected editor or WML range. Open writable source from Problems or WML Tester, repair a missing macro or incorrect call, and recheck the campaign. Independent edits can proceed when a recoverable macro error affects another part of a scenario.
- Large campaigns reuse verified difficulty data across saves and defer work on hidden previews. Browsing the Library preserves the open campaign's pending changes and selection. Story, map and unit previews find more inherited or companion add-on artwork and sounds. Project media imports preserve existing files with the same name.

### Upgrading from 0.2

- Extract 0.3 to a fresh folder and copy the complete old `Library/` and `settings.json` beside the executable. WCC preserves owned entries and resources and rebuilds available analysis.
- Opening an existing campaign upgrades its `.wcc/project.json` and saves a backup of the original metadata. To keep a working 0.2 copy, duplicate the entire campaign folder, including its hidden `.wcc/`, before opening it in 0.3.

## 0.2

### Added

- A visual Image Path Functions editor, available from supported image fields or as
  a standalone tool. Adjust images without changing the original files.
- Image effect layers with drag-and-drop ordering, visibility controls, crop, resize,
  rotation, color and transparency adjustments, palette tools, a color picker, zoom,
  and undo/redo. Compare the result with Wesnoth and export a rendered PNG.
- A campaign-opening notice explaining incomplete imports, with actions to open the
  WML Tester, reload the campaign, or continue using the available fields.
- Controls in Campaign Metadata to pin a campaign to the active Wesnoth installation,
  replace its existing pin, or unpin it to follow the active installation.

### Improved

- Library unit previews resolve more inherited values, races, descriptions and images,
  including content supplied by macros and linked add-ons.
- Library race groups and thumbnails load in the background and update incrementally,
  reducing flicker and scroll jumps. Cached summaries speed up later launches.
- Colored unit notices explain preprocessor preview contexts, unavailable inheritance
  and definitions that are inactive for the selected Wesnoth version.
- The WML Tester detects malformed assignment names and extra macro arguments, with
  clearer source locations. Problems that block campaign reading are marked as Errors.
- Portable update instructions explain how to retain an existing Library, settings
  and campaign metadata. Compatibility with v0.1.1 data has been verified.

### Fixed

- Unit saves in campaigns with bundled add-ons or custom unit loaders, including
  After the Storm/Naia and A Song of Fire.
- RAW editing and saving of local events in scenarios reopened by macros, including
  After the Storm events that previously offered only View WML.
- Difficulty-specific editing blocked by otherwise valid campaign WML, and supported
  singleplayer editing in campaigns that also contain multiplayer code.
- Image Editor access for supported campaign difficulty icons, including the default
  difficulty. Applied icon edits now appear immediately in pending changes.
- External campaign loading when matching Wesnoth content is available, and quoted
  Core unit references incorrectly appearing as unknown units.
- Ordinary unit saves being blocked by missing image or sound files. The Tester
  continues to report missing resources as warnings.

## 0.1.1 — First public release

- Create and edit singleplayer campaigns, scenarios, sides, unit types and stories.
- Build basic events visually and reuse campaign and Library presets.
- Inspect imported WML, dependencies and resources, with RAW editing for unsupported structures.
- Open campaigns directly from a configured Wesnoth installation, with their scenarios and images resolved.
- Edit combined WML assignments in arbitrary key order, including difficulty-specific values, while preserving companion fields.
- Run self-contained Windows x64 and Linux x64 packages with portable Library and settings storage.

WCC targets Wesnoth 1.20 and its 1.19 development line. Custom WML support is still
expanding; structured editing remains limited to source patterns WCC can safely verify.
