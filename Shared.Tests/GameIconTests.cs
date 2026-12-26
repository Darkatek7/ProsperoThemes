using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ProsperoThemes.App.Library;
using ProsperoThemes.Shared;
using SharpProspero.Compression;
using Xunit;

namespace ProsperoThemes.Shared.Tests;

/// <summary>Tile icons of single games and apps: a pack's <c>appmeta/&lt;TID&gt;/icon0.png</c>, written to the file the home screen shows.</summary>
public class GameIconTests
{
    private const string Mounted = "PPSA00001", Package = "PPSA00002", Missing = "PPSA00009";
    private const string MountedIcon = "/user/app/" + Mounted + "/sce_sys/icon0.png", MountedCopy = "/user/appmeta/" + Mounted + "/icon0.png";
    private const string PackageIcon = "/user/appmeta/" + Package + "/icon0.png";
    private const string Backups = "/data/prospero-themes/backup/original/";

    private static byte[] Png(byte red, int size = 4) => PreviewKit.Png(size, size, red, 0, 0);

    private static ThemePack Pack(params (string Title, byte[] Icon)[] icons)
    {
        var zip = new ZipBuilder();
        var entries = new List<string>();
        foreach (var (title, icon) in icons)
        {
            zip.Add($"icons/{title}.png", icon);
            entries.Add($$"""{"path":"appmeta/{{title}}/icon0.png","layer":"icon","file":"icons/{{title}}.png","bytes":{{icon.Length}},"sha256":"{{ThemePack.Hash(icon)}}"}""");
        }
        zip.AddText("theme.json", $$"""
            {"format":2,"id":"icons","name":"Icons","author":"tests","version":"1.0","description":"icons","unmapped":"keep","targets":[{{string.Join(",", entries)}}]}
            """);
        return ThemePack.Open(zip.ToArray());
    }

    private static RcoSvgTests.MemoryDeviceFiles Console()
    {
        var files = new RcoSvgTests.MemoryDeviceFiles();
        files.Files[MountedIcon] = Png(1);
        files.Files[MountedCopy] = Png(1);
        files.Files["/user/app/" + Mounted + "/sce_sys/pic0.dds"] = files.Files["/user/appmeta/" + Mounted + "/pic0.dds"] = Dxt1Kit.Bc7(64, 32, Dxt1Kit.Colour);
        files.Files[PackageIcon] = Png(2);
        return files;
    }

    private static ThemeApplier Applier(IDeviceFiles files) => new(files, () => 0);

    [Fact]
    public void The_icon_goes_to_the_file_the_title_shows_whatever_its_size()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        ApplyResult result = Applier(files).Apply(Pack((Mounted, Png(9, 8)), (Package, Png(9, 8)), (Missing, Png(9, 8))));

        Assert.True(result.Success, result.Message);
        Assert.Equal([MountedIcon, PackageIcon], result.Written);
        Assert.Equal(Png(9, 8), files.Files[MountedIcon]);
        Assert.Equal(Png(1), files.Files[MountedCopy]);   // the second copy stays
        Assert.Equal(Png(9, 8), files.Files[PackageIcon]);
        Assert.DoesNotContain(files.Files.Keys, k => k.StartsWith("/user/", StringComparison.Ordinal) && k.Contains(Missing, StringComparison.Ordinal));
        Assert.Contains("1 game icon(s): not installed on this console", result.Message);
        Assert.StartsWith("Icons change after the next restart", result.Message);
        Assert.All(result.Written, w => Assert.True(ThemeApplier.LoadsWithShell(w)));
        Assert.Empty(Applier(files).ShellBackups(result.Written));   // the helper takes 64 at most, and a console can have more games

        Assert.Equal(ThemePart.Tiles, Look.Restorable(Encoding.UTF8.GetString(files.Files["/data/prospero-themes/look.json"]), Encoding.UTF8.GetString(files.Files["/data/prospero-themes/backup/index.txt"])));
        Assert.True(Applier(files).RestoreOriginals(ThemePart.Tiles).Success);
        Assert.Equal(Png(1), files.Files[MountedIcon]);
        Assert.Equal(Png(2), files.Files[PackageIcon]);
    }

    [Theory]
    [InlineData(true, true, true, true, "app")]        // mounted: 39 titles of the test console
    [InlineData(true, false, false, false, "app")]     // mounted, without the second copy
    [InlineData(false, true, false, true, "meta")]     // from a package
    [InlineData(true, true, false, true, "meta")]      // from a package that has its icon in both places (ASTRO's PLAYROOM)
    [InlineData(true, true, false, false, "app meta")] // no background tells: both
    [InlineData(false, false, false, false, "")]
    public void The_background_tells_which_of_two_icons_a_title_shows(bool appIcon, bool metaIcon, bool appPicture, bool metaPicture, string written)
    {
        var files = new RcoSvgTests.MemoryDeviceFiles();
        if (appIcon) files.Files[MountedIcon] = Png(1);
        if (metaIcon) files.Files[MountedCopy] = Png(1);
        if (appPicture) files.Files["/user/app/" + Mounted + "/sce_sys/pic0.dds"] = [1];
        if (metaPicture) files.Files["/user/appmeta/" + Mounted + "/pic0.dds"] = [1];
        ApplyResult result = Applier(files).Apply(Pack((Mounted, Png(9))));
        Assert.Equal(written.Length > 0, result.Success);
        Assert.Equal(written, string.Join(" ", result.Written.Select(w => w == MountedIcon ? "app" : "meta")));
        if (!result.Success) return;
        Assert.True(Applier(files).RestoreOriginals().Success);
        Assert.All(result.Written, w => Assert.Equal(Png(1), files.Files[w]));
    }

    [Fact]
    public void Without_its_backup_a_mounted_title_gets_the_icon_of_its_second_copy()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        Assert.True(Applier(files).Apply(Pack((Mounted, Png(9)))).Success);
        files.Files.Remove(Backups + "userapp/" + Mounted + "/sce_sys/icon0.png");
        Assert.True(Applier(files).RestoreOriginals().Success);
        Assert.Equal(Png(1), files.Files[MountedIcon]);
    }

    [Fact]
    public void A_second_copy_an_older_app_wrote_is_no_original()
    {
        // 01.000.047 takes the pack's path as it is and writes the copy nobody sees. It was backed up, and comes back from that.
        RcoSvgTests.MemoryDeviceFiles files = Console();
        files.Files[Backups + "appmeta/" + Mounted + "/icon0.png"] = Png(1);
        files.Files[MountedCopy] = Png(9);
        files.Files["/data/prospero-themes/backup/index.txt"] = Encoding.UTF8.GetBytes("appmeta/" + Mounted + "/icon0.png\n");
        files.Files["/data/prospero-themes/backup/written.txt"] = Encoding.UTF8.GetBytes(ThemePack.Hash(Png(9)) + " " + MountedCopy + "\n");

        Assert.True(Applier(files).Apply(Pack((Mounted, Png(8)))).Success);
        files.Files.Remove(Backups + "userapp/" + Mounted + "/sce_sys/icon0.png");
        var restore = Applier(files);
        Assert.True(restore.RestoreOriginals().Success);
        Assert.Equal(Png(1), files.Files[MountedCopy]);
        Assert.NotEqual(Png(9), files.Files[MountedIcon]);
    }

    [Fact]
    public void A_game_update_that_brings_its_icon_again_is_kept()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        Assert.True(Applier(files).Apply(Pack((Mounted, Png(9)))).Success);
        files.Files[MountedIcon] = Png(5);   // written by the console since
        Assert.True(Applier(files).RestoreOriginals().Success);
        Assert.Equal(Png(5), files.Files[MountedIcon]);
        Assert.Equal(Png(5), files.Files[Backups + "userapp/" + Mounted + "/sce_sys/icon0.png"]);
    }

    private sealed class OldHelper(RcoSvgTests.MemoryDeviceFiles inner) : IDeviceFiles
    {
        public bool WritesTitleIcons => false;
        public bool Exists(string path) => inner.Exists(path);
        public long Length(string path) => inner.Length(path);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public string Hash(string path) => inner.Hash(path);
        public void WriteAllBytes(string path, byte[] data) => inner.WriteAllBytes(path, data);
        public void Move(string from, string to) => inner.Move(from, to);
        public void DeleteFile(string path) => inner.DeleteFile(path);
        public void CreateDirectoryRecursive(string path) { }
        public void RemountSystemExRw() { }
        public IReadOnlyList<string> ListDirectories(string path) => inner.ListDirectories(path);
    }

    [Fact]
    public void With_the_helper_from_before_the_update_the_icons_wait_for_a_restart()
    {
        RcoSvgTests.MemoryDeviceFiles files = Console();
        ApplyResult result = Applier(new OldHelper(files)).Apply(Pack((Mounted, Png(9)), (Package, Png(9))));
        Assert.False(result.Success);
        Assert.Contains("2 game icon(s): restart the console once", result.Message);
        Assert.Empty(files.Writes);
    }

    [Fact]
    public void A_pack_counts_its_game_icons_and_the_preview_shows_them()
    {
        ThemePackManifest manifest = Pack((Mounted, Png(9)), (Package, Png(9))).Manifest;
        PackSummary summary = PackSummary.Of(manifest);
        Assert.Equal((2, 0, 0), (summary.GameIcons, summary.Tiles, summary.Other));
        Assert.Equal("2 game icons", summary.Text);
        Assert.Equal([PackGroup.GameIcons], summary.Kinds);
        Assert.Equal(ThemePart.Tiles, ThemeParts.In(manifest));

        PreviewModel model = PreviewModel.Of(manifest);
        Assert.Equal("icons/" + Mounted + ".png", model.Games.Single(t => t.Id == Mounted).IconFile);
    }

    [Fact]
    public void A_store_card_counts_them_too()
    {
        const string json = """{"items":[{"id":"a","name":"A","downloadUrl":"/d","summary":{"tiles":1,"appIcons":12}}],"total":1}""";
        Assert.Equal("1 tile icon · 12 game icons", CommunityList.ParsePage(json, "https://store.example").Items.Single().Contents);
    }
}
