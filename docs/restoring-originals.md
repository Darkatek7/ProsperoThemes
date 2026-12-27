# Getting the original look back

**Restore defaults** (last row on the System tab) puts the console's own backgrounds, icons and sounds back. This page says where
the app takes them from, and what to do when it finds none.

## Why the app does not bring Sony's files

The original files belong to Sony and are copyrighted. That is why they are not in the app, not on the website and not in this
repository, and why we don't send them on request. The app uses the copies that are on your own console.

## Where Restore defaults looks

1. **The app's backups.** Before a theme changes a file, the app keeps the original.
2. **The console's spare system copy** (since 01.000.045). A console keeps its system files twice and uses one copy; the other
   one holds an earlier or later firmware. Theme tools don't change it, so the originals are normally still there,
   even when another tool themed the console first or a backup is gone. The app reads it and never writes to it.
3. **Your own files from a USB drive or the import folder** (below).

The icons of the system tiles (Game Library, App Library, Media Gallery and so on) are looked for in the spare copy since 01.000.046.

Every file is compared with the known original of your firmware (size and SHA-256) before it is used. The icon file and the
backgrounds may also come from another firmware, when they are that firmware's known originals.

If your console went from 12.x to 13.x or later with its last update, 13 of the 16 system backgrounds come back this way. The other three
have another format since 13.00; the app then says that they were not found.

## Do this

1. After updating the app to 01.000.045 or later, **restart the console once** and start your jailbreak again.
2. Open Prospero Themes, go to System, choose **Restore defaults** and confirm.
3. Choose "Show now", or restart the console, to see the original icons and sounds.

## When some originals are not found

This happens when the spare system copy was changed too, holds an incomplete system, or has a firmware the app does not know.

- **Import your own backup.** Copy your original files to a USB drive under `prospero-themes/originals/`, or to
  `/data/prospero-themes/import/originals/`, in the same folders as on the console, for example `vsh_asset/bgm_home.at9`.
  A backup this app made earlier is in `/data/prospero-themes/backup/original/` and already has the right folders. Then
  press X on the **Import** tab, and use Restore defaults again. The app only takes files it recognises as originals,
  so a wrong file does no harm.
- **Send a firmware report** (System tab) when the app says it doesn't know the originals of your firmware yet.
- **A system update** by Sony also writes the original files again. Don't update just for this: a newer firmware may not be
  supported by your jailbreak.

## Backgrounds of games and apps

The background of a game or app (`pic0.dds`) belongs to the game, not to the system. It comes back from the app's backups. If such a
backup was made while a theme was already on the console (for example because `/data/prospero-themes` had been deleted), it holds
the theme's picture. Since 01.000.047 the app notices this when several games have the same backup. For games registered by
ShadowMountPlus it then takes the original from the second copy the console keeps in `/user/appmeta/<title ID>/`. For a game that has no
such copy, reinstall it to get its background back.

## Can they be taken from an update file (PUP)?

Not on a PC: update files are encrypted, and only a console can decrypt them. The spare system copy holds the same files already
unpacked, so there is no need for it.
