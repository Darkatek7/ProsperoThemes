using System;
using System.Collections.Generic;
using System.Text;
using ProsperoThemes.Shared;

namespace ProsperoThemes.App.Library;

/// <summary>
/// The kinds of console file whose original is gone (<see cref="ThemeApplier.NoOriginal"/>), as the app tells the user
/// about them: never by path, only by kind. Most come from a console another tool had already themed before this app
/// made its backups (an icon container without the theme icons' titles, system tiles that share one picture, the home
/// music swapped); a backup deleted from <c>/data</c> gives the same.
/// </summary>
[Flags]
public enum NoOriginalKind
{
    None = 0,
    /// <summary>The home background and the system tiles' backgrounds (<c>vsh_asset/bg_*</c>).</summary>
    Backgrounds = 1,
    /// <summary>A title's own background (<c>pic0.dds</c>).</summary>
    AppBackgrounds = 2,
    /// <summary>The tile icon of a system app (<c>rnps</c>). It comes back from the firmware's own copy, so it is rarely here.</summary>
    TileIcons = 4,
    /// <summary>The icon container: the system icons and the UI sounds, one file.</summary>
    IconsAndSounds = 8,
    /// <summary>A whole sound file (<c>.at9</c>): the home music.</summary>
    Music = 16,
    /// <summary>Anything else (another texture, a video).</summary>
    Other = 32,
}

/// <summary>How looking into the console's spare system copy went.</summary>
public enum SpareState
{
    /// <summary>Nothing to look for: every file the catalog lists is original or has its original as a backup.</summary>
    NotNeeded,
    /// <summary>No catalog of this firmware, so no file could be told from a theme's.</summary>
    NoCatalog,
    /// <summary>The theme helper of an earlier version still runs; a restart of the console brings the one that can look.</summary>
    RestartNeeded,
    /// <summary>The copy could not be opened.</summary>
    Unavailable,
    /// <summary>The copy was read.</summary>
    Read,
}

/// <summary>Which notice about files without an original shows (<see cref="RestoreLimits.NoticeText"/>).</summary>
public enum NoOriginalNotice
{
    /// <summary>An apply met files another tool had themed: there is no backup, and Restore defaults can look for them.</summary>
    NoBackup,
    /// <summary>Restore defaults looked everywhere and found none.</summary>
    NotFound,
    /// <summary>Restore defaults could not look in the spare system copy until the console restarts.</summary>
    RestartNeeded,
}

/// <summary>
/// What Restore defaults can and cannot do on this console, from the files without an original: which kinds they are,
/// which of them still come back without a backup, the texts the app shows, and when it shows its one-time notice.
/// The record of such files (<see cref="FileName"/>, one logical path per line) is kept by the app, not the applier,
/// so the System tab can say it at the next start; the applier's own files stay as they are.
/// </summary>
public static class RestoreLimits
{
    /// <summary>The record under the app's folder: the logical paths known to have no original on this console.</summary>
    public const string FileName = "no-original.txt";

    /// <summary>
    /// The kinds that stay as they are after Restore defaults: all of them. A tile icon comes back from the firmware's copy in
    /// <c>/system_ex/rnps/apps</c>, and what a catalog lists from the spare system copy (<see cref="SpareOriginals"/>), so a file is
    /// only here when even those are gone. No pack with the firmware's own bytes (<see cref="ThemePack.StockLayer"/>) is
    /// published (the store refuses them), so the texts do not point users at one.
    /// </summary>
    public static NoOriginalKind Lost(NoOriginalKind kinds) => kinds;

    /// <summary>The kind of one logical path (as <see cref="ThemeApplier.NoOriginal"/> and the backup index name them).</summary>
    public static NoOriginalKind Of(string logical)
    {
        if (logical.EndsWith(".rco", StringComparison.OrdinalIgnoreCase)) return NoOriginalKind.IconsAndSounds;
        if (logical.EndsWith(".at9", StringComparison.OrdinalIgnoreCase)) return NoOriginalKind.Music;
        if (logical.StartsWith(AssetRoots.Rnps + "/", StringComparison.Ordinal) || AssetRoots.IsTitleIcon(logical)) return NoOriginalKind.TileIcons;
        ThemePart part = ThemeParts.OfLogical(logical);
        if (part == ThemePart.AppBackgrounds) return NoOriginalKind.AppBackgrounds;
        if (part == ThemePart.Background) return NoOriginalKind.Backgrounds;
        return NoOriginalKind.Other;
    }

    /// <summary>The kinds of <paramref name="logicals"/> together.</summary>
    public static NoOriginalKind Of(IEnumerable<string> logicals)
    {
        NoOriginalKind kinds = NoOriginalKind.None;
        foreach (string logical in logicals) kinds |= Of(logical);
        return kinds;
    }

    // ---- the record ---------------------------------------------------------------------------------------------------

    /// <summary>The logical paths of the record, tolerating a missing or broken file (blank lines and duplicates go).</summary>
    public static List<string> Parse(string? text)
    {
        var paths = new List<string>();
        if (string.IsNullOrEmpty(text)) return paths;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in text.Split('\n'))
        {
            string path = line.Trim();
            if (path.Length > 0 && seen.Add(path)) paths.Add(path);
        }
        return paths;
    }

    /// <summary>The record's text: one path per line, sorted, so the same set always gives the same file.</summary>
    public static string Serialize(IEnumerable<string> paths)
    {
        var sorted = new List<string>(new HashSet<string>(paths, StringComparer.Ordinal));
        sorted.Sort(StringComparer.Ordinal);
        var text = new StringBuilder();
        foreach (string path in sorted) text.Append(path).Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// The record after an apply. The apply looked at each file it wrote (<paramref name="written"/>, logical paths): one
    /// it found without an original is in <paramref name="noOriginal"/>, every other one has its original now (a backup, or
    /// the firmware's own bytes from the theme). Files it did not touch keep what the record said.
    /// </summary>
    public static List<string> AfterApply(IEnumerable<string> known, IEnumerable<string> written, IEnumerable<string> noOriginal)
    {
        var drop = new HashSet<string>(written, StringComparer.Ordinal);
        var result = new List<string>();
        foreach (string path in known)
            if (!drop.Contains(path)) result.Add(path);
        result.AddRange(noOriginal);
        return Parse(Serialize(result));
    }

    /// <summary>
    /// The record after Restore defaults of <paramref name="parts"/>. A restore of every part looks at every file the app
    /// changed, so what it found replaces the record; a restore of some parts only replaces the record's files of those
    /// parts (<see cref="ThemeParts.OfLogical"/>; icons and sounds go together, as the restore takes them).
    /// </summary>
    public static List<string> AfterRestore(IEnumerable<string> known, ThemePart parts, IEnumerable<string> noOriginal)
    {
        if ((parts & ThemePart.All) == ThemePart.All) return Parse(Serialize(noOriginal));
        if ((parts & (ThemePart.Icons | ThemePart.Sounds)) != 0) parts |= ThemePart.Icons | ThemePart.Sounds;
        var result = new List<string>();
        foreach (string path in known)
            if ((ThemeParts.OfLogical(path) & parts) == 0) result.Add(path);
        result.AddRange(noOriginal);
        return Parse(Serialize(result));
    }

    // ---- when the app tells -------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the one-time notice shows after a job that found <paramref name="found"/>: only for a kind the user was not
    /// told about yet (<paramref name="told"/>, <see cref="AppSettings.NoOriginalTold"/>). So it comes on the first apply or
    /// restore that meets such a file, and not again on every apply; a kind met later for the first time tells once more.
    /// </summary>
    public static bool ShouldTell(NoOriginalKind found, NoOriginalKind told) => (found & ~told) != NoOriginalKind.None;

    // ---- texts ----------------------------------------------------------------------------------------------------------

    /// <summary>The title of a notice.</summary>
    public static string NoticeTitle(NoOriginalNotice notice) => notice switch
    {
        NoOriginalNotice.NotFound => L.T("Some originals were not found"),
        NoOriginalNotice.RestartNeeded => L.T("Restart the console once"),
        _ => L.T("This console had another theme"),
    };

    /// <summary>
    /// The notice's text, by kind and never by path; empty for no kinds. The app has none of Sony's files to put back: they are
    /// copyrighted, so <see cref="NoOriginalNotice.NotFound"/> says why, and that an own copy can be imported.
    /// </summary>
    public static string NoticeText(NoOriginalKind kinds, NoOriginalNotice notice = NoOriginalNotice.NoBackup)
    {
        if (kinds == NoOriginalKind.None) return "";
        return notice switch
        {
            NoOriginalNotice.NotFound when kinds == NoOriginalKind.AppBackgrounds => L.T("Some games and apps still show a theme’s background, because "
                + "their own picture is not on this console any more. Reinstall such a game or app to get its background back."),
            NoOriginalNotice.NotFound => L.F("No original {0} found on this console. They are Sony’s, so for copyright reasons the app "
                + "can’t include them. You can import your own backup from a USB drive: see the guide on GitHub.", Names(kinds)),
            NoOriginalNotice.RestartNeeded => L.F("The theme helper from before the update is still running. After a restart, use Restore defaults "
                + "again: the app then looks for the original {0} in the console’s own spare system copy.", Names(kinds)),
            _ => L.F("Another tool changed this console before Prospero Themes, so there is no backup of the original {0}."
                + " Restore defaults can look for them in the console’s own spare system copy.", Names(kinds)),
        };
    }

    /// <summary>
    /// The notice after Restore defaults and the kinds it names, or none: files the restore <paramref name="left"/> without an
    /// original, or, when the old helper could not look, everything that was <paramref name="missing"/>.
    /// </summary>
    public static (NoOriginalNotice Notice, NoOriginalKind Kinds) AfterRestoreNotice(SpareState spare, NoOriginalKind missing, NoOriginalKind left) =>
        spare == SpareState.RestartNeeded && (missing | left) != NoOriginalKind.None ? (NoOriginalNotice.RestartNeeded, missing | left)
            : (NoOriginalNotice.NotFound, left);

    /// <summary>
    /// The result of Restore defaults on a console without any backup when none was found either. <paramref name="problem"/>: what went
    /// wrong while the app looked, if anything did; then it doesn't claim there are none.
    /// </summary>
    public static string NothingFound(SpareState spare, string? problem = null) => spare switch
    {
        SpareState.RestartNeeded => L.T("There are no backups yet. Restart the console once and try again: the app then looks in the console’s spare system copy."),
        SpareState.NoCatalog => L.T("There are no backups, and this app doesn’t know the originals of your firmware yet. Please send a firmware report."),
        SpareState.Unavailable => L.T("There are no backups, and the console’s spare system copy could not be read. Nothing was changed."),
        SpareState.Read when problem is not null =>
            L.F("There are no backups, and reading the console’s spare system copy failed: {0}. Nothing was changed.", problem.TrimEnd('.')),
        _ => L.T("There are no backups, and the console’s spare system copy has no originals either. Nothing was changed."),
    };

    /// <summary>
    /// The sentence that leads the result of Restore defaults when files stayed as they are: by kind, never by path. Empty
    /// for none. It ends with a space, as the applier's other notes do.
    /// </summary>
    public static string ResultLine(NoOriginalKind kinds)
    {
        if (kinds == NoOriginalKind.None) return "";
        string names = Capitalized(ShortNames(kinds));
        return (kinds == NoOriginalKind.Music ? L.F("{0} stays as it is: no original found.", names) : L.F("{0} stay as they are: no original found.", names)) + " ";
    }

    /// <summary>The description of the System tab's Restore defaults row on this console (the default one without kinds).</summary>
    public static string RowText(NoOriginalKind kinds) =>
        kinds == NoOriginalKind.None ? L.T("Put every background, icon and sound back to the original")
            : kinds == NoOriginalKind.AppBackgrounds ? L.T("No original of some app backgrounds: reinstall those apps to get it back")
            : L.F("No backup of the {0}: looks in the spare system copy", ShortNames(kinds));

    /// <summary>The text of the Restore defaults question (without parts) on this console.</summary>
    public static string DialogText(NoOriginalKind kinds)
    {
        const string plain = "Puts the original backgrounds, icons and sounds back on this console. Your theme library stays as it is.";
        return kinds == NoOriginalKind.None ? L.T(plain) : L.T("Puts back what Prospero Themes changed; your theme library stays as it is.") + " " + Limit(kinds);
    }

    /// <summary>The text of the Restore defaults question with parts on this console: the parts first, then the limit in one sentence.</summary>
    public static string PartsDialogText(NoOriginalKind kinds)
    {
        const string plainParts = "Tick the parts to put back. System icons and sounds share one file, so they go back together. Your library stays as it is.";
        return kinds == NoOriginalKind.None ? L.T(plainParts) : L.T("Tick the parts to put back. System icons and sounds go back together.") + " " + Limit(kinds);
    }

    // What is special on this console, in one short sentence (the questions show five lines at most).
    private static string Limit(NoOriginalKind kinds) => kinds == NoOriginalKind.AppBackgrounds
        ? L.T("Some apps have no original background any more; reinstalling them brings it back.")
        : L.F("There is no backup of the original {0}, so the app looks in the console’s spare system copy.", ShortNames(kinds));

    /// <summary>The kinds in words, in a fixed order ("backgrounds, tile icons and home music").</summary>
    public static string Names(NoOriginalKind kinds)
    {
        var names = new List<string>(6);
        if ((kinds & NoOriginalKind.Backgrounds) != 0) names.Add(L.T("backgrounds"));
        if ((kinds & NoOriginalKind.AppBackgrounds) != 0) names.Add(L.T("app backgrounds"));
        if ((kinds & NoOriginalKind.TileIcons) != 0) names.Add(L.T("tile icons"));
        if ((kinds & NoOriginalKind.IconsAndSounds) != 0) { names.Add(L.T("icons")); names.Add(L.T("sounds")); }
        if ((kinds & NoOriginalKind.Music) != 0) names.Add(L.T("home music"));
        if ((kinds & NoOriginalKind.Other) != 0) names.Add(L.T("other files"));
        return L.List(names);
    }

    /// <summary>
    /// <see cref="Names"/> for one line: up to two kinds by name, more as the first one "and other files"
    /// ("backgrounds and other files"), so a toast or a row never runs long.
    /// </summary>
    public static string ShortNames(NoOriginalKind kinds)
    {
        int count = 0;
        for (int bits = (int)kinds; bits != 0; bits &= bits - 1) count++;
        if (count <= 2) return Names(kinds);
        NoOriginalKind first = (NoOriginalKind)((int)kinds & -(int)kinds);
        return L.F("{0} and other files", Names(first));
    }

    // ---- the told kinds in settings.json ---------------------------------------------------------------------------------

    private static readonly (NoOriginalKind Kind, string Key)[] Keys =
    [
        (NoOriginalKind.Backgrounds, "backgrounds"), (NoOriginalKind.AppBackgrounds, "app_backgrounds"),
        (NoOriginalKind.TileIcons, "tile_icons"), (NoOriginalKind.IconsAndSounds, "icons_and_sounds"),
        (NoOriginalKind.Music, "music"), (NoOriginalKind.Other, "other"),
    ];

    /// <summary>Kinds as settings.json keeps them: "backgrounds,music". Empty for none.</summary>
    public static string KindsText(NoOriginalKind kinds)
    {
        var keys = new List<string>(Keys.Length);
        foreach (var (kind, key) in Keys)
            if ((kinds & kind) != 0) keys.Add(key);
        return string.Join(",", keys);
    }

    /// <summary>The kinds of <see cref="KindsText"/>; unknown words are ignored.</summary>
    public static NoOriginalKind ParseKinds(string? text)
    {
        NoOriginalKind kinds = NoOriginalKind.None;
        if (string.IsNullOrEmpty(text)) return kinds;
        foreach (string word in text.Split(','))
            foreach (var (kind, key) in Keys)
                if (word.Trim() == key) kinds |= kind;
        return kinds;
    }

    private static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
