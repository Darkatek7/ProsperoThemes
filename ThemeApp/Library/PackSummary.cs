using System;
using System.Collections.Generic;
using System.Text;
using ProsperoThemes.Shared;

namespace ProsperoThemes.App.Library;

/// <summary>
/// What a theme pack changes, grouped for display: the Library line, the list on Detail, and (through
/// <see cref="Format"/>) the community store's cards, so a local pack and its store card read the same.
/// </summary>
/// <remarks>
/// The counting rules are the store's (<c>summarize</c> in web/server/src/pack-info.ts): the home background is
/// <c>vsh_asset/bg_hub_default.dds.zst</c>, the all-apps background is <c>allapps/pic0.dds</c>, per-app backgrounds
/// match <c>apps/&lt;TID&gt;/pic0.dds</c>, system icons are the targets of the <c>svg</c> layer and tile icons the
/// targets under <c>rnps/</c>; the tile icons of single games are <c>appmeta/&lt;TID&gt;/icon0.png</c>. Sounds count the targets of the sound and vag layers (the store lists the music apart and
/// a card adds it back), video those of its layer, which the store does not list, so a store card never shows it.
/// Every target counts in each group it matches; a target that matches none is <see cref="Other"/>.
/// </remarks>
/// <summary>
/// Which targets of a pack have no file on this console (ThemeApplier.CheckFit): an apply would skip them.
/// <paramref name="Missing"/> holds the manifest's own target objects.
/// </summary>
public sealed record PackFit(IReadOnlyList<ThemePackTarget> Missing);

/// <summary>The groups of <see cref="PackSummary.Groups"/>, in display order.</summary>
public enum PackGroup { Background, AppBackground, AppImages, Icons, Tiles, GameIcons, Sounds, Video }

public sealed class PackSummary
{
    /// <summary>Layer names of the sound and video groups (<see cref="ThemePackManifest.KnownLayers"/>).</summary>
    private const string SoundLayer = "sound", VideoLayer = "video";

    // One group as the text sees it: a flag group ("Background") is written without its number.
    // Counted is the group with its number in the one-line text ("16 icons"); empty for a yes or no.
    private readonly record struct Item(PackGroup Kind, string Label, string Counted, int Count);

    public bool HomeBackground { get; }
    public bool AllApps { get; }
    public int PerApp { get; }
    public int Icons { get; }
    public int Tiles { get; }
    /// <summary>Tile icons of single games and apps (<see cref="AssetRoots.IsAppIcon"/>).</summary>
    public int GameIcons { get; }
    public int Sounds { get; }
    public int Video { get; }
    /// <summary>Targets that belong to none of the groups (glyphs, other backgrounds, plain icons, ...).</summary>
    public int Other { get; }
    /// <summary>Whether the pack brings back every system icon and UI sound (a <see cref="ThemePack.StockLayer"/> target, which names none).</summary>
    public bool Originals { get; }

    /// <summary>
    /// The groups with something in them, in display order: home background, app background, app images, icons,
    /// tile icons, game icons, sounds, video. A group that is a yes or no (the two backgrounds) has a count of 1. The label is
    /// singular for a count of 1 and has no number in it ("Icons", with the count next to it).
    /// </summary>
    public IReadOnlyList<(string Label, int Count)> Groups { get; }

    /// <summary>Which group each entry of <see cref="Groups"/> is.</summary>
    public IReadOnlyList<PackGroup> Kinds { get; }

    /// <summary>How many targets are in <paramref name="group"/> (a background counts 1 when the pack has it).</summary>
    public int Count(PackGroup group) => group switch
    {
        PackGroup.Background => HomeBackground ? 1 : 0,
        PackGroup.AppBackground => AllApps ? 1 : 0,
        PackGroup.AppImages => PerApp,
        PackGroup.Icons => Icons,
        PackGroup.Tiles => Tiles,
        PackGroup.GameIcons => GameIcons,
        PackGroup.Sounds => Sounds,
        _ => Video,
    };

    /// <summary>The groups in one line: "Background · App background · 16 icons · 9 tile icons".</summary>
    public string Text { get; }

    private PackSummary(bool homeBackground, bool allApps, int perApp, int icons, int tiles, int sounds, int video, int other, bool originals = false,
        int gameIcons = 0)
    {
        Originals = originals;
        GameIcons = Math.Max(0, gameIcons);
        HomeBackground = homeBackground;
        AllApps = allApps;
        PerApp = Math.Max(0, perApp);
        Icons = Math.Max(0, icons);
        Tiles = Math.Max(0, tiles);
        Sounds = Math.Max(0, sounds);
        Video = Math.Max(0, video);
        Other = Math.Max(0, other);

        var items = new List<Item>(8);
        if (HomeBackground) items.Add(new Item(PackGroup.Background, L.T("Background"), "", 1));
        if (AllApps) items.Add(new Item(PackGroup.AppBackground, L.T("App background"), "", 1));
        if (PerApp > 0) items.Add(new Item(PackGroup.AppImages, PerApp == 1 ? L.T("App image") : L.T("App images"), L.P(PerApp, "{0} app image", "{0} app images"), PerApp));
        if (Icons > 0) items.Add(new Item(PackGroup.Icons, Icons == 1 ? L.T("Icon") : L.T("Icons"), L.P(Icons, "{0} icon", "{0} icons"), Icons));
        if (Tiles > 0) items.Add(new Item(PackGroup.Tiles, Tiles == 1 ? L.T("Tile icon") : L.T("Tile icons"), L.P(Tiles, "{0} tile icon", "{0} tile icons"), Tiles));
        if (GameIcons > 0) items.Add(new Item(PackGroup.GameIcons, GameIcons == 1 ? L.T("Game icon") : L.T("Game icons"), L.P(GameIcons, "{0} game icon", "{0} game icons"), GameIcons));
        if (Sounds > 0) items.Add(new Item(PackGroup.Sounds, Sounds == 1 ? L.T("Sound") : L.T("Sounds"), L.P(Sounds, "{0} sound", "{0} sounds"), Sounds));
        if (Video > 0) items.Add(new Item(PackGroup.Video, Video == 1 ? L.T("Video") : L.T("Videos"), L.P(Video, "{0} video", "{0} videos"), Video));

        var groups = new List<(string, int)>(items.Count);
        var kinds = new List<PackGroup>(items.Count);
        var text = new StringBuilder();
        foreach (Item item in items)
        {
            groups.Add((item.Label, item.Count));
            kinds.Add(item.Kind);
            if (text.Length > 0) text.Append(" · ");
            text.Append(item.Counted.Length > 0 ? item.Counted : item.Label);
        }
        if (Originals) text.Append(text.Length > 0 ? " · " : "").Append(L.T("all system icons and sounds"));
        Groups = groups;
        Kinds = kinds;
        // A pack the store would call just "Theme" still says how many files it brings, when it brings any.
        Text = text.Length > 0 ? text.ToString() : Other > 0 ? L.P(Other, "{0} file", "{0} files") : L.T("Theme");
    }

    /// <summary>The summary of a pack, counted with the store's rules (see the class remarks).</summary>
    public static PackSummary Of(ThemePackManifest manifest) => Of(manifest.Targets);

    /// <summary>The summary of some targets (the ones of a pack that do not fit a console, see <see cref="PackFit"/>).</summary>
    public static PackSummary Of(IEnumerable<ThemePackTarget> targets)
    {
        bool home = false, allApps = false;
        int perApp = 0, icons = 0, tiles = 0, gameIcons = 0, sounds = 0, video = 0, other = 0;
        bool originals = false;
        foreach (ThemePackTarget t in targets)
        {
            bool counted = false;
            if (t.Path == AssetRoots.HubBackground) { home = true; counted = true; }
            if (t.Path == AssetRoots.AllAppsBackground) { allApps = true; counted = true; }
            if (AssetRoots.IsAppBackground(t.Path, out _)) { perApp++; counted = true; }
            if (t.Layer == ThemePack.SvgLayer) { icons++; counted = true; }
            if (t.Path.StartsWith(AssetRoots.Rnps + "/", StringComparison.Ordinal)) { tiles++; counted = true; }
            if (AssetRoots.IsAppIcon(t.Path, out _)) { gameIcons++; counted = true; }
            if (t.Layer == SoundLayer || t.Layer == ThemePack.VagLayer) { sounds++; counted = true; }
            if (t.Layer == VideoLayer) { video++; counted = true; }
            if (t.Layer == ThemePack.StockLayer) { originals = true; counted = true; }
            if (!counted) other++;
        }
        return new PackSummary(home, allApps, perApp, icons, tiles, sounds, video, other, originals, gameIcons);
    }

    /// <summary>A summary from counts, the way the store lists them (it has no video count).</summary>
    public static PackSummary FromCounts(bool homeBackground, bool allApps, int perApp, int icons, int tiles, int sounds = 0, int video = 0, int gameIcons = 0)
        => new(homeBackground, allApps, perApp, icons, tiles, sounds, video, other: 0, gameIcons: gameIcons);

    /// <summary>The one-line text for counts, shared with the community store's cards (see <see cref="CommunityTheme.Contents"/>).</summary>
    public static string Format(bool homeBackground, bool allApps, int perApp, int icons, int tiles, int sounds = 0, int video = 0, int gameIcons = 0)
        => FromCounts(homeBackground, allApps, perApp, icons, tiles, sounds, video, gameIcons).Text;
}
