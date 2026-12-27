# Prospero Themes

A theme manager for the PS5 home screen, as a native homebrew app (title ID `PPSA90210`). Tested on firmware
13.00.

- **Library:** browse your theme packs (`.p5theme`), look at the details (what the theme changes) and a fullscreen
  preview, apply one and restore the original look at any time. The theme the console shows now is marked "Applied"
  and leads the row; Triangle sorts the rest by name or by newest. When you combine parts of several themes, the
  row ends with "Save current look", which keeps that mix as a theme of its own in your library.
- **Themes:** download themes other people published at [themes.darkatek7.com](https://themes.darkatek7.com),
  sort them by top rated, most downloaded or new, and like the ones you enjoy. More themes load as you scroll down.
  Downloads queue up: press X on several themes and they download one after another. Themes already in your library carry
  an "In library" badge; when a creator publishes a new version, the card says "Update". A theme you liked shows a
  heart, and Triangle on it removes the like. The Search chip finds themes by name, author or description.
  Themes with AI-generated pictures carry an "AI" badge; the No AI chip hides them, and the System tab's "AI themes"
  row keeps them hidden for good.
- **Avatars:** profile pictures for the account that starts the app, made in the Avatar Creator on the store website or
  downloaded on the Avatars tab. They sit in the Library under your themes; see [Avatars](#avatars).
- **USB and import folder:** packs on a USB drive (its root or a `prospero-themes` folder) or in
  `/data/prospero-themes/import` are checked and copied into the library. Avatar files (`.p5avatar`) go to your
  avatars. Originals can be placed in `prospero-themes/originals` on the drive or in `/data/prospero-themes/import/originals`.
- **What a theme can change:** the home-screen background, including behind the system tiles (Game Library,
  Media Gallery, All Apps and the rest), the backgrounds behind app tiles, PS4 games included (only apps without their own image, or
  all apps), system icons (top bar, control center and power menu), the system tile icons, the UI sounds and the home music.
- **Volume:** the System tab sets how loud a theme's UI sounds (25 % to start) and its home music (10 % to start)
  play. The app writes them again at that volume, from 10 % to 100 %.
- **No console restart:** new icons and sounds show once the home screen restarts. After an apply or restore the
  app offers that (a changed profile picture too); it takes a few seconds and the app stays open. If the home screen does not come back steadily,
  the helper puts the previous files back. Under OnionHEN the app does not restart the home screen; the changes show after
  the next console restart.
- **Languages:** the app speaks the console's language: English, German, Spanish, French or Brazilian Portuguese, and English
  on any other. The Language row on the System tab picks one by hand.
  [How to add one](ThemeApp/README.md#languages).

## Requirements

- A PS5 with a running jailbreak chain, tested on firmware 13.00.
- [ShadowMountPlus](https://github.com/drakmor/ShadowMountPlus), which registers apps from `/data/homebrew/`.
- An ELF loader on port **9021** (elfldr). The app hands it **ThemeHelper**, a small payload of its own that
  writes the theme files. It listens only on `127.0.0.1` and only writes inside the theme asset folders.
- A network connection for the Themes and Avatars tabs.

## Install

Install it from the homebrew catalog ([homebrew.page](https://homebrew.page/), ProsperoStore), or by hand:

1. Download `PPSA90210.zip` from the [latest release](https://github.com/Darkatek7/ProsperoThemes/releases).
2. Extract it and copy the `PPSA90210` folder to `/data/homebrew/` on the console (FTP or USB).
3. ShadowMountPlus registers it, and Prospero Themes appears on the home screen.

Your library, backups and settings live in `/data/prospero-themes/`, so updating the app keeps them. A release with
a new ThemeHelper (01.000.048 is the latest) needs one console restart after the update, because a running payload cannot
be replaced; the app says so when it finds the old helper.

## Update in the app

When the store knows a newer release, the System tab's **App update** row shows its version. X asks "Update now"; the app
then downloads the release ZIP from the store (checked against the size and SHA-256 the store announced), checks every
file name in it, and replaces its own files in the folder it is installed in. The new version starts the next time you
open the app: close it and start it again.

- It needs [ShadowMountPlus](https://github.com/drakmor/ShadowMountPlus), or a folder install in one of the places
  ShadowMount scans (`/data/homebrew`, `/data/etaHEN/games`, `/mnt/ext0` and `/mnt/ext1`, `/mnt/usb0` to `/mnt/usb7`, each
  also with `/homebrew` or `/etaHEN/games`). The app asks ShadowMount where it is installed; without an answer it looks in
  those places for its own `param.json`, and refuses when it finds none or more than one.
- Writing goes through ThemeHelper, which also sets the file mode the console needs to start an app (0777). Your library,
  backups and settings are not touched, and files in the folder that the release does not contain stay.
- An app **installed as a disk image** cannot be changed in place: the app says so, and you update it by hand.
- A release that comes with a new ThemeHelper (the first release with in-app update is one) needs **one console restart** after the update, because a
  running payload cannot be replaced. If an older helper is still running when you press Update now, the app says "Restart
  the console once, then try the update again."
- Each file is written to a new `.tmp` file first and renamed over the old one, the program (`eboot.bin`) and its
  `param.json` last, so an update that stops half-way still starts the old version and can be run again.

## Controls

| Screen | Buttons |
|---|---|
| Every screen | L1 / R1 switch tab (Library, Themes, Avatars, Import, System). D-pad or left stick moves. Circle goes back to the Library. |
| Library | X opens the details. Square opens the fullscreen preview. Triangle changes the order. Options reloads the library. On the "Save current look" card at the end, X saves the mix. D-pad up reaches the Search chip beside "Your collection": X opens a keyboard, Options filters your themes by name, author and description (no network), X on the chip with a term shows all of them again, Down or Circle goes back. |
| Library, "Your avatars" row | Down from the themes reaches the row (the screen slides up); Left and Right move along it, Up or Circle goes back to the themes. X on an avatar asks "Set as profile picture"; X on Console picture asks to put back the picture the console had before. Triangle removes an avatar (it goes to the attic folder, not deleted). Options reloads the library. The avatar in use is marked "In use". Avatars from the store show the store's name. |
| Details | X applies the theme (it asks first). Square opens the preview. Circle goes back. |
| Apply dialog | D-pad chooses, X confirms, Circle cancels. |
| Preview | Behind the system tiles it shows the theme's real home background, in full resolution once it is decoded. X shows or hides the home overlay. Square plays the theme's music (its preview excerpt, or else the first 30 seconds of its home music). Circle goes back. |
| Themes | X on a theme asks "Download", "Download and apply" or "Cancel" (an update says "Update"); the second goes on to the same apply questions as the Details screen, and nothing is applied before you confirm there. Square previews the theme without adding it to your library (picture, home row, sounds; Square again plays its music, Circle comes back). Triangle likes, or removes your like. Options refreshes the list. D-pad up from the first row reaches the chips (the footer says "Search · Filters"): Left and Right move, X filters, Square changes the sort, Down goes back to the themes. X on Search opens a keyboard; Options searches, and X on the chip with a term shows every theme again. X on No AI hides or shows themes with AI pictures. |
| Avatars | Square changes the sort (Top rated, Most downloaded or New). X on an avatar asks "Download", "Download and set" or "Cancel"; avatars already in your library say "In library". Triangle likes, or removes your like. Options refreshes the list. D-pad up from the first row reaches the Search chip: X opens a keyboard, Options searches the store's avatars, X on the chip with a term shows every avatar again, Down goes back. Circle goes back to the Library. |
| Import | X imports themes, avatars and original system files from USB drives and `/data/prospero-themes/import`. |
| System | D-pad picks a row, X acts on it. On Sound volume and Music volume, Left and Right change the volume. On AI themes, X switches between Show and Hide. On App update, X asks to install a newer release (see "Update in the app"), or asks the store when none is known. |

Results and progress ("Applying theme…", "Download failed (404).") appear as a short message at the bottom of the
screen.

**Applying asks first.** A theme with an app background asks where that background goes: "Apps without their own
image" or "All apps" (Cancel is the third choice). The answer is also saved as the App backgrounds setting on the
System tab, where X switches between the two. Themes without an app background get "Apply theme" or "Cancel".

**Restore defaults** is the last row on the System tab. X opens a dialog that asks first. Cancel is selected at the
start, so choose "Restore defaults" and press X to go ahead. It puts every changed file back from the backups the
app made before the first change. When there is no backup (another tool had themed the console first, or the backup is gone),
the app looks for the original in the **console's own spare system copy**: a console keeps its system files twice, and theme
tools change only the copy in use. The app opens the spare one read-only and takes a file only when its size and SHA-256 are
those of a known original. Tile icons this app changed come back from the firmware's own copy. What is found nowhere stays as it is, and the app
says so. After updating to 01.000.045, restart the console once so the new theme helper can do this. The whole story, with what to
do when originals are missing: [docs/restoring-originals.md](docs/restoring-originals.md).

Applying a theme starts from the defaults too: whatever an earlier theme changed
and the new one does not cover goes back to its original first, so themes never stack.

**Originals from USB or the import folder.** A file stays themed when the console no longer has its original, for example
when a backup was made from a theme's file (a factory reset does not reset the system files). If you have the original
files of your firmware, for example the app's own backups from before (`/data/prospero-themes/backup/original/`), copy
them to a USB drive under `prospero-themes/originals/`, or to `/data/prospero-themes/import/originals/`, in the same
folders (for example `vsh_asset/...`), and run the import on the Import tab. The app takes a file only when its size and SHA-256 are exactly those of your firmware's original (from the
bundled catalog); anything else is skipped and counted. An imported original replaces the backup (the old one is kept
under `backup/replaced/`), and Restore defaults then puts it back. The app can’t include these files: they are
Sony's and copyrighted.

Backgrounds are plain `.dds` files before 13.00 and compressed `.dds.zst` files since. The app also takes those of the other kind when
they are another firmware's known originals of the same size and format (13 of 16 are), and stores them the way this console needs them. Every other file except the icon
container (`Sce.PlayStation.PUI_UI3.rco`) is the same on all firmware the app knows. The icon container differs between firmware, and another firmware's copy
must never be written over this console's. The import still takes it when it is the original of a firmware the app
has a catalog for: Restore defaults then puts back from it, by name, the icons and sounds a theme changed, the way a
theme with the original icons and sounds does. An icon whose length several lost originals share, or one this firmware
drew anew, stays as it is, and the result says how many did. When everything came back and the container is this
firmware's original byte for byte, it becomes the backup.

**Room first.** Each file is written next to the old one as a `.tmp` file and then renamed over it, so its folder needs
room for the whole new file. Before an apply writes anything, the app checks the free space for every file it will
write; when it is short it stops with "not enough space for <file>: X MiB needed, Y MiB free. Nothing was written."
A `.tmp` left by an earlier write that failed is deleted first, and a write that fails deletes its own `.tmp`. When there is
no room for the `.tmp` but the new file has exactly the size of the old one (the icon container, themed or stock),
the app overwrites only the parts that differ in place, which needs no free space, and checks the result as always.

## Other firmware versions

Tested on 13.00, but nothing in the app is tied to it: before anything is written, every file a theme
replaces is compared with the console's own copy (same image size and texture format). What does not fit
this console is skipped and listed, never written. After a system update the app notices files the update
replaced and takes those as the new defaults, so Restore defaults never puts an old firmware's file back.
It then offers to apply your theme again. Before 13.00 the file with the system icons and sounds is about 100 MB; the
app holds files that large outside its own memory, so preparing the backups no longer runs out of memory (issue #13).

On another firmware, please send a report. The System tab's info panel says whether the app has a catalog (the
measured original files) for your firmware: in the app, from the store, or none yet. A firmware measured after a release
does not need a new app version: the app asks the store for its catalog in the background at start, checks it and keeps a
copy (`/data/prospero-themes/catalogs/`). The first time you open the System tab on a firmware this app has no
measurements for, it asks once ("Send report" or "Not now"; it does not ask again for that firmware). You can also
send one yourself: on the System tab, X on the Firmware report row offers "Save" or
"Save and send". It saves `/data/prospero-themes/reports/firmware-<version>.json` (and a copy on a connected USB
drive); "Save and send" also sends it to the store and shows a short code. It only reads, and describes the files
a theme can change (sizes, hashes, formats, the icon list). Open an issue on this repository with the code, or
attach the file; `ThemePackCreator/theme_pack.py catalog-from-report` turns it into a catalog for that firmware. Once
the store serves that catalog, every console on that firmware gets it at its next start, before the next app release
bundles it.

Until then the app goes by the firmware next to yours: the system files a theme can change, except the icon container, are the same on
every firmware measured so far. A file that matches is known as the original, so Restore defaults can also look for it in the spare
system copy. A file that does not match may simply be your firmware's own, so it is never called a theme's for that alone.

## Icons of games

A theme can bring its own icon for single games and apps (since 01.000.048). The app replaces the icon the home screen shows for that
title and leaves out the titles you don't have. They belong to the part "Tile icons", show after the home screen or the console
restarts, and Restore defaults brings the original icons back. Older app versions apply such a theme too, but its game icons only
show for games installed from a package.

## Avatars

An avatar is a profile picture for the account that starts the app. Avatars are kept apart from themes: a theme never
brings one, and setting a picture leaves the home screen's look alone.

- **Making one:** the Avatar Creator on the store website ([themes.darkatek7.com](https://themes.darkatek7.com)) crops a
  picture to a square, shows it round the way the console shows it, and gives you a `.p5avatar` file or publishes it to
  the store.
- **Getting one:** the Avatars tab lists the avatars people published, as a grid sorted by top rated, most downloaded or
  new. X asks "Download" or "Download and set". You can also copy a `.p5avatar` file to a USB drive; USB import takes it
  like a theme.
- **Your avatars:** the Library's second row, "Your avatars", holds the avatars in your library, with the console's own
  picture first. The first time you set one, the app keeps the console's picture, so "Console picture" can put it back.
  The picture in use is marked "In use".
- **Restart:** the home screen shows a new picture after it restarts. The app offers that restart; under OnionHEN it
  offers only "Later", and the picture shows after the next console restart.
- **Likes:** on the Avatars tab, Triangle likes an avatar the same way as a theme, and a second press takes the like back.

## Making themes

- In the browser: the creator at [themes.darkatek7.com](https://themes.darkatek7.com) builds a pack from your
  images and can publish it to the community store.
- On the PC: [`ThemePackCreator/`](ThemePackCreator/README.md) builds packs from the command line, including the
  icon, sound and video layers.

The pack format is described in [`Shared/README.md`](Shared/README.md).

## Repository

| Folder | What it is |
|---|---|
| [`ThemeApp/`](ThemeApp/README.md) | The app: UI, library, apply/restore, community store client, build and release scripts. |
| [`ThemeHelper/`](ThemeHelper/README.md) | The file helper payload the app loads through elfldr. |
| [`Shared/`](Shared/README.md) | The `.p5theme` reader and validator, shared by the app and the tests. |
| [`Shared.Tests/`](Shared.Tests/README.md) | PC unit tests. |
| [`ThemeApp.Preview/`](ThemeApp.Preview/README.md) | Runs the app's UI on the PC in a browser window. |
| [`ThemePackCreator/`](ThemePackCreator/README.md), [`ZstdWrap/`](ZstdWrap/README.md) | PC tools that build packs and handle the console's `.dds.zst` textures. |
| `catalog/`, `docs/` | The measured asset catalogs of each firmware (bundled with the app; the store can serve newer ones) and the screen list for firmware 13.00. |

Some developer notes in these READMEs mention DevProbe and other research payloads from the author's private
research repository. They are not part of this repository, and neither building nor using the app needs them.

## Building

On Linux, `ThemeApp/build.sh` does all of it: it downloads the pinned .NET SDK and PowerShell into a
tools folder, fetches the SDK branch below and takes `libc.prx` from the latest release when
`third_party/modules/` has none.

```bash
ThemeApp/build.sh                          # the app folder in ThemeApp/out/module
ThemeApp/build.sh --release                # dist/PPSA90210.zip and the catalog record
ThemeApp/build.sh --deploy <console-ip>    # build, then put it on the console
```

By hand you need:
- .NET 10 with runtime 10.0.7 (SDK 10.0.107; with 10.0.14 the link fails), PowerShell 7 and Python 3;
- the [SharpProspero](https://github.com/SvenGDK/SharpProspero) SDK, branch
  [`prospero-themes`](https://github.com/Darkatek7/SharpProspero/tree/prospero-themes) of the Darkatek7 fork,
  with `SHARPPROSPERO_ROOT` pointing at it. It adds two things upstream does not have yet: the payload CRT
  for firmware 13.40 and later ([SvenGDK/SharpProspero#6](https://github.com/SvenGDK/SharpProspero/pull/6)),
  without which the theme helper does not start there, and an `mprotect` that walks the range region by
  region, without which the app crashes as it starts;
- a PS5-format `libc.prx` from a game package in `third_party/modules/` (not included here).

```powershell
$env:SHARPPROSPERO_ROOT = '<path to SharpProspero>'
pwsh -File ThemeApp/build.ps1 -Output Folder         # the app folder in ThemeApp/out/module
pwsh -File ThemeApp/package-release.ps1              # dist/PPSA90210.zip and the catalog record
cd Shared.Tests; dotnet test                         # PC tests
```

`python ThemeApp/deploy-shadowmount.py --deploy --ip <console-ip>` uploads a build over FTP and asks
ShadowMountPlus to register it.

## Privacy

The Themes and Avatars tabs talk only to the store address set on the System tab (default
`https://themes.darkatek7.com`). Likes of themes and of avatars are counted once per console through a random ID that
the app creates on first start (`/data/prospero-themes/settings.json`); each like sends that ID to the store. The ID is
anonymous and not linked to your account. The console also keeps its own lists of what it liked, in
`/data/prospero-themes/likes.json` (themes) and `/data/prospero-themes/avatar-likes.json` (avatars), so the hearts show
again after a restart. Those lists stay on the console.

On start the app asks the store for the number of the newest release, to say when an update is out; nothing is
sent with that question. A firmware report goes to the store only when you choose "Save and send".

## License

GPL-3.0, like the SharpProspero SDK it is built with. The Inter font is under the SIL Open Font License
(`ThemeApp/assets/fonts/OFL.txt`).

`Shared/Atrac9Codec.cs` and `Shared/Atrac9Tables.cs` (the home music volume and the music in the preview) are a C# port of the ATRAC9 encoder by
[Blaze414](https://github.com/Blaze414/ps5-theme), GPL-3.0-or-later, which in turn follows the MIT-licensed
[LibAtrac9](https://github.com/Thealexbarney/LibAtrac9) by Alex Barney.

The release ZIP contains a `libc.prx`, the system library every SharpProspero app has to carry, because the app
does not start without it. That file is Sony's and is not covered by this repository's license.

## Credits

- [SharpProspero](https://github.com/SvenGDK/SharpProspero) by SvenGDK: the SDK this app is built with.
- [ShadowMountPlus](https://github.com/drakmor/ShadowMountPlus) by drakmor: app registration.
- [Inter](https://github.com/rsms/inter) by Rasmus Andersson: the UI font.
