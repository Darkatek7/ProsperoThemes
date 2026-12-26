using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ProsperoThemes.App.Library;
using ProsperoThemes.Shared;
using SharpProspero.Compression;
using Xunit;

namespace ProsperoThemes.Shared.Tests;

/// <summary>
/// <see cref="ThemeApplier.ApplyLook"/> writes a look in one pass. What counts is that the console ends up with the files it
/// had after applying the themes one after another, so most of these compare the two on a console of made-up files.
/// </summary>
public class ApplyLookTests
{
    private const string Rco = "vsh_asset/Sce.PlayStation.PUI_UI3.rco", RcoDevice = "/system_ex/" + Rco;
    private const string Hub = "vsh_asset/bg_hub_default.dds.zst", Tile = "vsh_asset/bg_NPXS40037.dds.zst", OtherTile = "vsh_asset/bg_NPXS40047.dds.zst";
    private const string Trophy = "vsh_asset/TrophyUAM_Gold.png", Music = "vsh_asset/bgm_home.at9";
    private static readonly string[] Icons = ["iconid_settings", "iconid_notification", "iconid_home"];

    private static byte[] Svg(string title, string fill) =>
        Encoding.UTF8.GetBytes($"<svg viewBox=\"0 0 64 64\"><title>utility/{title}</title><path d=\"M10 10h44v44H10z\" fill=\"{fill}\"/>{new string(' ', 80)}</svg>");

    private static byte[] Container() =>
        new byte[] { 0x52, 0x43, 0x4F, 0x46, 0, 1, 2, 3 }.Concat(Icons.SelectMany(i => Svg(i, "#FFFFFF").Concat(new byte[] { 0, 0, 7 }))).ToArray();

    private static byte[] Zst(string tag)
    {
        byte[] data = Encoding.ASCII.GetBytes("....payload-" + tag);
        new byte[] { 0x28, 0xB5, 0x2F, 0xFD }.CopyTo(data, 0);
        return data;
    }

    private static byte[] Dds(string tag, int width = 3840)
    {
        byte[] file = Dxt1Kit.Bc7(width == 3840 ? 64 : 32, 32, Dxt1Kit.Colour);
        BitConverter.GetBytes(tag.Aggregate(17, (h, c) => h * 31 + c)).CopyTo(file, file.Length - 4);
        return file;
    }

    private sealed record Item(string Path, string Layer, string? Resource, byte[] Data);

    private static ThemePack Pack(string id, IEnumerable<Item> items)
    {
        var zip = new ZipBuilder();
        var entries = new List<string>();
        int n = 0;
        foreach (Item item in items)
        {
            string file = $"payloads/{n++}.bin";
            zip.Add(file, item.Data);
            string resource = item.Resource is null ? "" : $"\"resource\":\"{item.Resource}\",";
            entries.Add($$"""{"path":"{{item.Path}}","layer":"{{item.Layer}}",{{resource}}"file":"{{file}}","bytes":{{item.Data.Length}},"sha256":"{{ThemePack.Hash(item.Data)}}"}""");
        }
        zip.AddText("theme.json", $$"""
            {"format":2,"id":"{{id}}","name":"{{id}}","author":"tests","version":"1.0","description":"look","unmapped":"keep","targets":[{{string.Join(",", entries)}}]}
            """);
        return ThemePack.Open(zip.ToArray());
    }

    private static RcoSvgTests.MemoryDeviceFiles Console(bool plainBackgrounds = false)
    {
        var files = new RcoSvgTests.MemoryDeviceFiles();
        files.Files[RcoDevice] = Container();
        foreach (string path in new[] { Hub, Tile, OtherTile })
            files.Files["/system_ex/" + (plainBackgrounds ? path[..^4] : path)] = plainBackgrounds ? Dds("stock " + path) : Zst("stock " + path);
        files.Files["/system_ex/" + Trophy] = PreviewKit.Png(4, 4, 1, 2, 3);
        files.Files["/system_ex/" + Music] = Encoding.ASCII.GetBytes("RIFF stock music");
        files.Files["/user/app/PPSA00001/sce_sys/pic0.dds"] = Dds("own 1");
        files.Files["/user/appmeta/PPSA00001/pic0.dds"] = Dds("own 1");
        files.Files["/user/appmeta/PPSA00002/pic0.dds"] = Dds("own 2");
        return files;
    }

    private static ThemeApplier Applier(RcoSvgTests.MemoryDeviceFiles files, bool allApps, ThemeApplier.Layer? layer = null, bool keep = false) =>
        layer is null ? new ThemeApplier(files, () => 0) { IncludeAllApps = allApps }
            : new ThemeApplier(files, () => 0) { IncludeAllApps = allApps, KeepEarlierThemes = keep, Parts = layer.Parts, SourcePath = layer.Source };

    private static void OneByOne(RcoSvgTests.MemoryDeviceFiles files, IReadOnlyList<ThemeApplier.Layer> layers, bool allApps)
    {
        for (int i = 0; i < layers.Count; i++)
        {
            ApplyResult result = Applier(files, allApps, layers[i], keep: i > 0).Apply(layers[i].Pack);
            Assert.True(result.Success, result.Message);
        }
    }

    // Everything on the console and in the app's folder, but state.json: it names the files of the last apply.
    private static SortedDictionary<string, string> Everything(RcoSvgTests.MemoryDeviceFiles files)
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach ((string path, byte[] data) in files.Files)
        {
            if (path.EndsWith("/state.json", StringComparison.Ordinal)) continue;
            // The records are sets of lines; what was written first comes first in them.
            all[path] = path.EndsWith(".txt", StringComparison.Ordinal)
                ? string.Join("\n", Encoding.UTF8.GetString(data).Split('\n').OrderBy(l => l, StringComparer.Ordinal))
                : ThemePack.Hash(data);
        }
        return all;
    }

    private static List<ThemeApplier.Layer> RandomLook(Random random)
    {
        var layers = new List<ThemeApplier.Layer>();
        int count = random.Next(2, 5);
        for (int i = 0; i < count; i++)
        {
            string id = "theme-" + i;
            var items = new List<Item> { new(Hub, "background", null, Zst(id + " hub")) };
            bool Some() => random.Next(2) == 0;
            if (Some()) items.Add(new Item(Tile, "background", null, Zst(id + " tile")));
            if (Some()) items.Add(new Item(OtherTile, "background", null, Zst(id + " other tile")));
            // A picture in another size does not fit the console's: this theme's is skipped, and an earlier theme's stays.
            if (Some()) items.Add(new Item(Trophy, "icon", null, PreviewKit.Png(Some() ? 4 : 8, 4, (byte)i, 9, 9)));
            if (Some()) items.Add(new Item(AssetRoots.AllAppsBackground, "background", null, Dds(id + " all")));
            if (Some()) items.Add(new Item("appmeta/PPSA00001/pic0.dds", "background", null, Dds(id + " one")));
            if (Some()) items.Add(new Item("appmeta/PPSA00002/pic0.dds", "background", null, Dds(id + " two")));
            if (Some()) items.Add(new Item("appmeta/PPSA00009/pic0.dds", "background", null, Dds(id + " not installed")));
            foreach (string icon in Icons)
                if (Some()) items.Add(new Item(Rco, "svg", icon, Svg(icon, "#00" + i + i + "00")));
            // Some themes only show some of their parts.
            ThemePart parts = random.Next(3) == 0 ? ThemePart.Background | ThemePart.Icons : ThemePart.All;
            layers.Add(new ThemeApplier.Layer(Pack(id, items), "/lib/" + id + ".p5theme", parts));
        }
        return layers;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_look_in_one_pass_leaves_the_console_as_its_themes_one_by_one_do(bool allApps, bool plainBackgrounds)
    {
        int compared = 0;
        for (int seed = 0; seed < 60; seed++)
        {
            List<ThemeApplier.Layer> look = RandomLook(new Random(seed));
            if (plainBackgrounds) look = look.ConvertAll(l => l with { Parts = l.Parts & ~ThemePart.Background | ThemePart.AppBackgrounds });
            RcoSvgTests.MemoryDeviceFiles one = Console(plainBackgrounds), other = Console(plainBackgrounds);
            // Both start with another theme on the console: the look starts from the defaults.
            ThemePack before = Pack("before", [new Item(Trophy, "icon", null, PreviewKit.Png(4, 4, 200, 0, 0)), new Item(Rco, "svg", Icons[0], Svg(Icons[0], "#ABCDEF"))]);
            Assert.True(Applier(one, allApps).Apply(before).Success);
            Assert.True(Applier(other, allApps).Apply(before).Success);
            if (plainBackgrounds && look.Any(l => (ThemeParts.In(l.Pack.Manifest) & l.Parts & (ThemePart.AppBackgrounds | ThemePart.Icons)) == 0)) continue;

            string? refused = null;
            try { OneByOne(one, look, allApps); }
            catch (Xunit.Sdk.TrueException ex) { refused = ex.Message; }   // a theme with nothing for this console ends the old way
            if (refused is not null) continue;
            ApplyResult? result = Applier(other, allApps).ApplyLook(look);

            Assert.NotNull(result);
            Assert.True(result.Success, $"seed {seed}: {result.Message}");
            Assert.Equal(Everything(one), Everything(other));
            Assert.True(other.Writes.Count <= one.Writes.Count);
            compared++;
        }
        Assert.InRange(compared, 40, 60);
    }

    private static ThemeApplier.Layer Layer(string id, params Item[] items) => new(Pack(id, items), "/lib/" + id, ThemePart.All);

    [Fact]
    public void Each_file_is_written_once_and_the_top_theme_that_fits_has_it()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        byte[] fits = PreviewKit.Png(4, 4, 9, 9, 9);
        ApplyResult? result = Applier(files, false).ApplyLook([
            Layer("a", new Item(Hub, "background", null, Zst("a")), new Item(Trophy, "icon", null, fits)),
            Layer("b", new Item(Hub, "background", null, Zst("b")), new Item(Rco, "svg", Icons[0], Svg(Icons[0], "#111111"))),
            Layer("c", new Item(Hub, "background", null, Zst("c")), new Item(Trophy, "icon", null, PreviewKit.Png(8, 8, 9, 9, 9)), new Item(Rco, "svg", Icons[1], Svg(Icons[1], "#222222")))]);

        Assert.True(result!.Success, result.Message);
        Assert.Equal(Zst("c"), files.Files["/system_ex/" + Hub]);
        Assert.Equal(fits, files.Files["/system_ex/" + Trophy]);
        string container = Encoding.UTF8.GetString(files.Files[RcoDevice]);
        Assert.Contains("#111111", container);
        Assert.Contains("#222222", container);
        Assert.Contains(Trophy, result.Message);   // the picture that did not fit is named
        foreach (string file in new[] { Hub, Trophy, Rco }) Assert.Single(files.Writes, "/system_ex/" + file + ".tmp");
        Assert.Equal(["a", "b", "c"], Look.Parse(Encoding.UTF8.GetString(files.Files["/data/prospero-themes/look.json"]))!.Select(l => l.Id));
        Assert.Contains("\"id\": \"c\"", Encoding.UTF8.GetString(files.Files["/data/prospero-themes/state.json"]));
    }

    [Fact]
    public void A_saved_look_gives_the_system_tiles_what_the_look_shows_there()
    {
        // The second theme's main background replaced the first one's picture of a system tile; the third has its own for another.
        var layers = new[]
        {
            Layer("a", new Item(Tile, "background", null, Zst("a tile")), new Item(OtherTile, "background", null, Zst("a other"))),
            Layer("b", new Item(Hub, "background", null, Zst("b"))),
            Layer("c", new Item(OtherTile, "background", null, Zst("c other"))),
        };
        RcoSvgTests.MemoryDeviceFiles look = Console(), saved = Console();
        Assert.True(Applier(look, false).ApplyLook(layers)!.Success);
        LookPack.Mix mix = LookPack.Build(layers.Select(l => new LookLayer(l.Source, l.Pack.Manifest.Id, l.Pack.Manifest.Name, l.Parts)).ToList(),
            layer => layers.Single(l => l.Source == layer.Pack).Pack, "My mix 1");
        Assert.True(Applier(saved, false).Apply(ThemePack.Open(mix.Archive)).Success);
        foreach (string file in new[] { Hub, Tile, OtherTile }) Assert.Equal(look.Files["/system_ex/" + file], saved.Files["/system_ex/" + file]);
        Assert.Equal(Zst("b"), saved.Files["/system_ex/" + Tile]);
    }

    [Fact]
    public void A_look_that_fails_is_taken_back_and_not_recorded()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        files.CorruptMoveTo = "/system_ex/" + Trophy;
        ApplyResult? result = Applier(files, false).ApplyLook([
            Layer("a", new Item(Hub, "background", null, Zst("a"))), Layer("b", new Item(Trophy, "icon", null, PreviewKit.Png(4, 4, 9, 9, 9)))]);

        Assert.False(result!.Success);
        foreach ((string path, byte[] stock) in Console().Files) Assert.Equal(stock, files.Files[path]);
        Assert.DoesNotContain("/data/prospero-themes/look.json", files.Files.Keys);
    }

    [Fact]
    public void Original_icons_in_a_look_go_theme_by_theme()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        byte[] blob = RcoStockTests.AllOf(Container());
        var stock = new Item(Rco, "stock", ThemePack.Hash(Container()), blob);
        var layers = new[] { Layer("a", new Item(Rco, "svg", Icons[0], Svg(Icons[0], "#111111"))), Layer("b", stock) };
        Assert.False(layers[1].Pack.Validate().HasErrors);
        Assert.Null(Applier(files, false).ApplyLook(layers));
        Assert.Empty(files.Writes);
    }

    [Fact]
    public void A_theme_applied_over_itself_is_checked_but_not_written_again()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        ThemePack pack = Pack("a", [new Item(Hub, "background", null, Zst("a")), new Item(Rco, "svg", Icons[0], Svg(Icons[0], "#111111"))]);
        Assert.True(Applier(files, false).Apply(pack).Success);
        files.Writes.Clear();
        Assert.True(Applier(files, false).Apply(pack).Success);
        Assert.DoesNotContain(files.Writes, w => w.StartsWith("/system_ex/", StringComparison.Ordinal));

        // A file someone else changed is written.
        files.Files["/system_ex/" + Hub] = Zst("other");
        Assert.True(Applier(files, false).Apply(pack).Success);
        Assert.Equal(Zst("a"), files.Files["/system_ex/" + Hub]);
    }

    [Fact]
    public void When_nothing_of_the_top_theme_is_left_the_one_below_is_the_applied_one()
    {
        var files = Console();
        ThemePack below = Pack("below", [new Item(Hub, "background", null, Zst("below"))]);
        ThemePack top = Pack("top", [new Item(Music, "sound", null, Encoding.ASCII.GetBytes("RIFF top music"))]);
        Assert.True(Applier(files, false, new ThemeApplier.Layer(below, "/below", ThemePart.All)).Apply(below).Success);
        Assert.True(Applier(files, false, new ThemeApplier.Layer(top, "/top", ThemePart.All), keep: true).Apply(top).Success);
        string State() => AppliedTheme.Read(Encoding.UTF8.GetString(files.Files[AppliedTheme.Path])) ?? "none";
        Assert.Equal("top", State());

        Assert.True(Applier(files, false).RestoreOriginals(ThemePart.Sounds).Success);
        Assert.Equal("below", State());
        Assert.True(Applier(files, false).RestoreOriginals(ThemePart.Background).Success);
        Assert.Equal("none", State());
    }
}
