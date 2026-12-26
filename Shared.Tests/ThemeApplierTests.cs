using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ProsperoThemes.App.Library;
using ProsperoThemes.Shared;
using SharpProspero.Compression;
using Xunit;

namespace ProsperoThemes.Shared.Tests;

public class ThemeApplierTests
{
    private const string Dev1 = "/system_ex/vsh_asset/bg_hub_default.dds.zst";
    private const string Dev2 = "/system_ex/vsh_asset/bg_hub_second.dds.zst";
    private const string Backup1 = "/data/prospero-themes/backup/original/vsh_asset/bg_hub_default.dds.zst";
    private const string Backup2 = "/data/prospero-themes/backup/original/vsh_asset/bg_hub_second.dds.zst";
    private const string StatePath = "/data/prospero-themes/state.json";
    private const string Path1 = "vsh_asset/bg_hub_default.dds.zst";
    private const string Path2 = "vsh_asset/bg_hub_second.dds.zst";

    private static readonly long FixedNow = new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    // ---- helpers ----------------------------------------------------------

    private static byte[] Zst(string tag)
    {
        var data = Encoding.ASCII.GetBytes("payload-" + tag + new string('.', 256));
        new byte[] { 0x28, 0xB5, 0x2F, 0xFD }.CopyTo(data, 0);
        return data;
    }

    private static byte[] Live(string tag) => Encoding.ASCII.GetBytes("live-" + tag);

    private static string Sha(byte[] data) => ThemePack.Hash(data);

    /// <summary>A valid format-2 pack; <paramref name="badHashFor"/> corrupts one manifest hash.</summary>
    private static ThemePack MakePack(string? badHashFor, params (string Path, byte[] Payload)[] targets)
    {
        var zip = new ZipBuilder();
        var entries = new List<string>();
        foreach (var (path, payload) in targets)
        {
            string file = "payloads/" + path;
            zip.Add(file, payload);
            string hash = path == badHashFor ? new string('0', 64) : Sha(payload);
            entries.Add($$"""
                {"path":"{{path}}","layer":"background","file":"{{file}}",
                 "bytes":{{payload.LongLength}},"sha256":"{{hash}}"}
                """);
        }

        string manifest = $$"""
            {"format":2,"id":"t-apply","name":"Test Pack","author":"tests","version":"1.0",
             "description":"applier tests","unmapped":"keep","targets":[{{string.Join(",", entries)}}]}
            """;
        zip.AddText("theme.json", manifest);
        return ThemePack.Open(zip.ToArray());
    }

    private static ThemePack SingleTargetPack() => MakePack(null, (Path1, Zst("one")));

    private static FakeDeviceFiles DeviceWithLive(params (string Device, byte[] Bytes)[] live)
    {
        var fake = new FakeDeviceFiles();
        foreach (var (device, bytes) in live)
            fake.Files[device] = bytes;
        return fake;
    }

    private static ThemeApplier Applier(FakeDeviceFiles fake) => new(fake, () => FixedNow);

    /// <summary>A Zstandard frame header recording <paramref name="decodedSize"/>, then a tag that tells copies apart.</summary>
    private static byte[] Frame(uint decodedSize, string tag)
    {
        var data = new byte[64];
        new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0xA0 }.CopyTo(data, 0);   // single segment, 4-byte content size
        BitConverter.GetBytes(decodedSize).CopyTo(data, 5);
        Encoding.ASCII.GetBytes(tag).CopyTo(data, 9);
        return data;
    }

    // ---- tests ------------------------------------------------------------

    [Fact]
    public void Apply_writes_payload_backs_up_live_file_and_records_state()
    {
        byte[] live = Live("one");
        byte[] payload = Zst("one");
        var fake = DeviceWithLive((Dev1, live));

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { Dev1 }, result.Written);
        Assert.Equal(payload, fake.Files[Dev1]);
        Assert.Equal(live, fake.Files[Backup1]);
        Assert.Equal(1, fake.Remounts);

        string expected = """
            {
              "pack": {
                "id": "t-apply",
                "name": "Test Pack",
                "version": "1.0"
              },
              "action": "apply",
              "when_utc": "2026-10-13T12:00:00Z",
              "targets": [
                {
                  "path": "/system_ex/vsh_asset/bg_hub_default.dds.zst",
                  "backup": "/data/prospero-themes/backup/original/vsh_asset/bg_hub_default.dds.zst"
                }
              ]
            }
            """.ReplaceLineEndings("\n");
        Assert.Equal(expected, Encoding.UTF8.GetString(fake.Files[StatePath]));
    }

    private sealed class RecordedProgress : IApplyProgress
    {
        public List<string> Steps { get; } = new();
        public void Report(string step, int index, int total) => Steps.Add($"{step} {index}/{total}");
    }

    [Fact]
    public void Apply_and_restore_report_each_file_of_each_step()
    {
        var fake = DeviceWithLive((Dev1, Live("one")), (Dev2, Live("two")));
        var progress = new RecordedProgress();
        var applier = new ThemeApplier(fake, () => FixedNow) { Progress = progress };

        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("a1")), (Path2, Zst("a2")))).Success);
        Assert.Equal(new[] { "Backing up 1/2", "Backing up 2/2", "Writing 1/2", "Writing 2/2" }, progress.Steps);

        // The second apply starts from the defaults: each backed-up file it does not write is looked at once.
        progress.Steps.Clear();
        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("b1")))).Success);
        Assert.Equal(new[] { "Backing up 1/1", "Resetting 1/1", "Writing 1/1" }, progress.Steps);

        progress.Steps.Clear();
        Assert.True(applier.RestoreOriginals().Success);
        Assert.Equal(new[] { "Restoring 1/2", "Restoring 2/2" }, progress.Steps);
    }

    [Fact]
    public void CheckFit_names_the_targets_the_console_has_no_file_for_and_writes_nothing()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        ThemePack pack = MakePack(null, (Path1, Zst("a1")), (Path2, Zst("a2")));
        int files = fake.Files.Count;

        PackFit fit = Applier(fake).CheckFit(pack.Manifest);

        Assert.Equal(new[] { Path2 }, fit.Missing.Select(t => t.Path));
        Assert.Same(pack.Manifest.Targets[1], fit.Missing[0]);
        Assert.Empty(fake.Writes);
        Assert.Equal(files, fake.Files.Count);
        Assert.Equal(0, fake.Remounts);
    }

    [Fact]
    public void CheckFit_counts_the_all_apps_background_as_fitting_unless_it_reaches_every_title()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        ThemePack pack = MakePack(null, (Path1, Zst("a1")), (AssetRoots.AllAppsBackground, Zst("all")), ("apps/PPSA01650/pic0.dds", Zst("app")));

        // Without the all-apps scope it reaches titles through bg_hub_default; the title is not installed.
        PackFit fit = Applier(fake).CheckFit(pack.Manifest);
        Assert.Equal(new[] { "apps/PPSA01650/pic0.dds" }, fit.Missing.Select(t => t.Path));

        // With it, it needs titles with their own background, and this console has none.
        fit = new ThemeApplier(fake, () => FixedNow) { IncludeAllApps = true }.CheckFit(pack.Manifest);
        Assert.Equal(new[] { AssetRoots.AllAppsBackground, "apps/PPSA01650/pic0.dds" }, fit.Missing.Select(t => t.Path));
    }

    [Fact]
    public void The_state_file_names_the_applied_pack_until_a_restore()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        var applier = Applier(fake);
        Assert.Null(AppliedTheme.Read(fake.Files.TryGetValue(StatePath, out byte[]? none) ? Encoding.UTF8.GetString(none) : null));

        Assert.True(applier.Apply(SingleTargetPack()).Success);
        Assert.Equal("t-apply", AppliedTheme.Read(Encoding.UTF8.GetString(fake.Files[StatePath])));

        Assert.True(applier.Restore(SingleTargetPack()).Success);
        Assert.Null(AppliedTheme.Read(Encoding.UTF8.GetString(fake.Files[StatePath])));

        Assert.True(applier.Apply(SingleTargetPack()).Success);
        Assert.Equal("t-apply", AppliedTheme.Read(Encoding.UTF8.GetString(fake.Files[StatePath])));
        Assert.True(applier.RestoreOriginals().Success);
        Assert.Null(AppliedTheme.Read(Encoding.UTF8.GetString(fake.Files[StatePath])));
    }

    [Fact]
    public void RestoreOriginals_undoes_every_pack_applied_since_the_backup()
    {
        byte[] live1 = Live("one"), live2 = Live("two");
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        ThemeApplier applier = Applier(fake);

        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("a1")), (Path2, Zst("a2")))).Success);
        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("b1")))).Success);

        ApplyResult result = applier.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Equal(live1, fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
        Assert.Contains("\"action\": \"restore-originals\"", Encoding.UTF8.GetString(fake.Files[StatePath]));
    }

    [Fact]
    public void Apply_starts_from_the_defaults_so_themes_do_not_stack()
    {
        byte[] live1 = Live("one"), live2 = Live("two");
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        ThemeApplier applier = Applier(fake);
        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("a1")), (Path2, Zst("a2")))).Success);

        ApplyResult result = applier.Apply(MakePack(null, (Path1, Zst("b1"))));

        Assert.True(result.Success, result.Message);
        Assert.StartsWith("Put 1 earlier change(s) back to default.", result.Message);
        Assert.Equal(Zst("b1"), fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
        Assert.Equal(2, fake.Remounts);   // one per apply, never a second remount inside one
    }

    [Fact]
    public void Kept_earlier_themes_combine_with_the_next_one_and_restore_undoes_both()
    {
        byte[] live1 = Live("one"), live2 = Live("two");
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        Assert.True(Applier(fake).Apply(MakePack(null, (Path2, Zst("a2")))).Success);

        var keep = new ThemeApplier(fake, () => FixedNow) { KeepEarlierThemes = true };
        ApplyResult result = keep.Apply(MakePack(null, (Path1, Zst("b1"))));

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("back to default", result.Message);
        Assert.Equal(Zst("b1"), fake.Files[Dev1]);
        Assert.Equal(Zst("a2"), fake.Files[Dev2]);   // the first theme's change is still there

        Assert.True(keep.RestoreOriginals().Success);
        Assert.Equal(live1, fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
    }

    [Fact]
    public void System_tiles_get_the_main_background_unless_the_pack_names_them()
    {
        const string gallery = "/system_ex/vsh_asset/bg_NPXS40056.dds.zst", allApps = "/system_ex/vsh_asset/bg_NPXS40139.dds.zst";
        var fake = DeviceWithLive((Dev1, Live("hub")), (gallery, Live("gallery")), (allApps, Live("all")));
        ThemeApplier applier = Applier(fake);

        ApplyResult result = applier.Apply(MakePack(null, (Path1, Zst("main")), ("vsh_asset/bg_NPXS40139.dds.zst", Zst("own"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Zst("main"), fake.Files[gallery]);
        Assert.Equal(Zst("own"), fake.Files[allApps]);
        Assert.False(fake.Files.ContainsKey("/system_ex/vsh_asset/bg_NPXS40071.dds.zst"));   // not on this console: skipped
        Assert.True(applier.RestoreOriginals().Success);
        Assert.Equal(Live("gallery"), fake.Files[gallery]);
    }

    [Fact]
    public void Files_already_at_their_default_are_not_rewritten()
    {
        var fake = DeviceWithLive((Dev1, Live("one")), (Dev2, Live("two")));
        ThemeApplier applier = Applier(fake);
        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("a1")), (Path2, Zst("a2")))).Success);
        Assert.True(applier.RestoreOriginals().Success);
        fake.Writes.Clear();

        ApplyResult result = applier.Apply(MakePack(null, (Path1, Zst("b1"))));

        Assert.True(result.Success, result.Message);
        Assert.StartsWith("Applied and verified 1", result.Message);
        Assert.DoesNotContain(Dev2 + ".tmp", fake.Writes);
    }

    [Fact]
    public void A_default_that_cannot_be_put_back_stops_the_apply()
    {
        var fake = DeviceWithLive((Dev1, Live("one")), (Dev2, Live("two")));
        ThemeApplier applier = Applier(fake);
        Assert.True(applier.Apply(MakePack(null, (Path1, Zst("a1")), (Path2, Zst("a2")))).Success);
        fake.CorruptNextMoveTo = Dev2;

        ApplyResult result = applier.Apply(MakePack(null, (Path1, Zst("b1"))));

        Assert.False(result.Success);
        Assert.Contains("not applied", result.Message);
        Assert.Equal(Zst("a1"), fake.Files[Dev1]);
    }

    [Fact]
    public void Backup_made_before_the_index_is_restored_once_a_pack_touches_it()
    {
        byte[] original = Live("original");
        var fake = DeviceWithLive((Dev1, Live("modded")));
        fake.Files[Backup1] = original;   // left by an earlier tool, not in the index
        ThemeApplier applier = Applier(fake);

        Assert.True(applier.Apply(SingleTargetPack()).Success);
        ApplyResult result = applier.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Equal(original, fake.Files[Dev1]);
    }

    [Fact]
    public void RestoreOriginals_without_backups_writes_nothing()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));

        ApplyResult result = Applier(fake).RestoreOriginals();

        Assert.False(result.Success);
        Assert.Empty(fake.Writes);
        Assert.Equal(0, fake.Remounts);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(951782400L)]      // 2000-02-29, leap day
    [InlineData(1791892800L)]     // 2026-10-13 12:00
    [InlineData(4102444799L)]     // 2099-12-31 23:59:59
    public void FormatUtc_matches_the_runtime_calendar(long seconds)
    {
        string expected = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, ThemeApplier.FormatUtc(seconds));
    }

    [Fact]
    public void Existing_backup_is_never_overwritten()
    {
        byte[] original = Live("original");
        var fake = DeviceWithLive((Dev1, Live("already-modded")));
        fake.Files[Backup1] = original;

        ApplyResult result = Applier(fake).Apply(SingleTargetPack());

        Assert.True(result.Success, result.Message);
        Assert.Equal(original, fake.Files[Backup1]);
        Assert.Equal(Zst("one"), fake.Files[Dev1]);
    }

    [Fact]
    public void Invalid_pack_writes_nothing_and_never_remounts()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        ThemePack bad = MakePack(Path1, (Path1, Zst("one")));

        ApplyResult result = Applier(fake).Apply(bad);

        Assert.False(result.Success);
        Assert.Contains("invalid", result.Message);
        Assert.Empty(fake.Writes);
        Assert.Equal(0, fake.Remounts);
        Assert.Equal(Live("one"), fake.Files[Dev1]);
        Assert.False(fake.Files.ContainsKey(Backup1));
    }

    [Fact]
    public void A_file_the_system_replaced_becomes_the_new_default_instead_of_being_overwritten()
    {
        var fake = DeviceWithLive((Dev1, Live("stock-13")));
        Assert.True(Applier(fake).Apply(SingleTargetPack()).Success);
        fake.Files[Dev1] = Live("stock-14");   // a system update replaces the themed file

        ApplyResult result = Applier(fake).RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Contains("replaced by a system update", result.Message);
        Assert.Equal(Live("stock-14"), fake.Files[Dev1]);
        Assert.Equal(Live("stock-14"), fake.Files[Backup1]);
        Assert.Contains(fake.Files, f => f.Key.StartsWith("/data/prospero-themes/backup/replaced/", StringComparison.Ordinal)
            && f.Value.SequenceEqual(Live("stock-13")));
    }

    [Fact]
    public void Applying_after_a_system_update_backs_up_the_new_file_first()
    {
        var fake = DeviceWithLive((Dev1, Live("stock-13")));
        Assert.True(Applier(fake).Apply(SingleTargetPack()).Success);
        fake.Files[Dev1] = Live("stock-14");

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("two"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Zst("two"), fake.Files[Dev1]);
        Assert.Equal(Live("stock-14"), fake.Files[Backup1]);
    }

    [Fact]
    public void The_clean_apply_leaves_a_file_the_system_replaced_alone()
    {
        var fake = DeviceWithLive((Dev1, Live("one")), (Dev2, Live("two")));
        Assert.True(Applier(fake).Apply(MakePack(null, (Path1, Zst("a")), (Path2, Zst("b")))).Success);
        fake.Files[Dev2] = Live("two-new");
        fake.Writes.Clear();

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("c"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Live("two-new"), fake.Files[Dev2]);
        Assert.DoesNotContain(Dev2 + ".tmp", fake.Writes);
        Assert.Equal(Live("two-new"), fake.Files[Backup2]);
    }

    [Fact]
    public void Files_written_by_an_older_build_still_count_as_the_apps_own()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        Assert.True(Applier(fake).Apply(SingleTargetPack()).Success);
        Assert.True(fake.Files.Remove("/data/prospero-themes/" + ThemeApplier.WrittenRecord));

        Assert.True(Applier(fake).RestoreOriginals().Success);
        Assert.Equal(Live("one"), fake.Files[Dev1]);
    }

    [Fact]
    public void A_target_this_console_does_not_have_is_skipped_before_anything_is_written()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("a")), (Path2, Zst("b"))));

        Assert.True(result.Success, result.Message);
        Assert.Contains("bg_hub_second.dds.zst: this console has no such file", result.Message);
        Assert.False(fake.Files.ContainsKey(Dev2));
        Assert.Equal(Zst("a"), fake.Files[Dev1]);
    }

    [Fact]
    public void A_payload_in_another_format_than_the_consoles_file_is_skipped()
    {
        var fake = DeviceWithLive((Dev1, Frame(8_294_548, "stock")), (Dev2, Frame(4_147_328, "stock")));

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Frame(8_294_548, "a")), (Path2, Frame(8_294_548, "b"))));

        Assert.True(result.Success, result.Message);
        Assert.Contains("zst 4147328 bytes decoded", result.Message);
        Assert.Equal(Frame(4_147_328, "stock"), fake.Files[Dev2]);
        Assert.Equal(Frame(8_294_548, "a"), fake.Files[Dev1]);
    }

    [Fact]
    public void Nothing_is_written_when_no_target_fits()
    {
        var fake = DeviceWithLive((Dev1, Frame(4_147_328, "stock")));

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Frame(8_294_548, "a"))));

        Assert.False(result.Success);
        Assert.Contains("nothing in this theme fits", result.Message);
        Assert.Equal(0, fake.Remounts);
        Assert.Equal(Frame(4_147_328, "stock"), fake.Files[Dev1]);
    }

    /// <summary>A small DX10 DDS: header for <paramref name="width"/>x<paramref name="height"/> BC7, then a tag.</summary>
    private static byte[] Dds(int width, int height, string tag)
    {
        var data = new byte[148 + 64];
        "DDS "u8.CopyTo(data);
        BitConverter.GetBytes(height).CopyTo(data, 12);
        BitConverter.GetBytes(width).CopyTo(data, 16);
        "DX10"u8.CopyTo(data.AsSpan(84));
        BitConverter.GetBytes(98u).CopyTo(data, 128);
        Encoding.ASCII.GetBytes(tag).CopyTo(data, 148);
        return data;
    }

    /// <summary>A real Zstandard frame holding <paramref name="content"/> in one raw block.</summary>
    private static byte[] RawFrame(byte[] content)
    {
        var frame = new List<byte> { 0x28, 0xB5, 0x2F, 0xFD, 0xA0 };   // single segment, 4-byte content size
        frame.AddRange(BitConverter.GetBytes((uint)content.Length));
        int header = 1 | content.Length << 3;                           // last block, raw
        frame.AddRange([(byte)header, (byte)(header >> 8), (byte)(header >> 16)]);
        frame.AddRange(content);
        return frame.ToArray();
    }

    [Fact]
    public void A_console_with_plain_dds_backgrounds_gets_the_payload_unpacked()
    {
        // Firmware before 13.00: bg_hub_default.dds and the tiles' bg_*.dds, no .dds.zst at all.
        const string hub = "/system_ex/vsh_asset/bg_hub_default.dds", gallery = "/system_ex/vsh_asset/bg_NPXS40056.dds";
        var fake = DeviceWithLive((hub, Dds(64, 32, "stock")), (gallery, Dds(64, 32, "gallery")));
        ThemeApplier applier = Applier(fake);
        ThemePack pack = MakePack(null, (Path1, RawFrame(Dds(64, 32, "theme"))));

        ApplyResult result = applier.Apply(pack);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Dds(64, 32, "theme"), fake.Files[hub]);
        Assert.Equal(Dds(64, 32, "theme"), fake.Files[gallery]);
        Assert.Equal(Dds(64, 32, "stock"), fake.Files["/data/prospero-themes/backup/original/vsh_asset/bg_hub_default.dds"]);
        Assert.False(fake.Files.ContainsKey(Dev1));
        Assert.Equal(1, fake.Remounts);

        Assert.True(applier.Restore(pack).Success);
        Assert.Equal(Dds(64, 32, "stock"), fake.Files[hub]);
        Assert.Equal(Dds(64, 32, "gallery"), fake.Files[gallery]);
    }

    private const string StoreTile = "rnps/NPXS40047/appdb/default/icon0.png";
    private const string LiveStoreTile = "/mnt/rnps/apps/NPXS40047/appdb/default/icon0.png";
    private const string ShippedStoreTile = "/system_ex/rnps/apps/NPXS40047/appdb/default/icon0.png";

    [Fact]
    public void A_console_without_the_live_rnps_copy_gets_the_tile_icon_in_the_shipped_app()
    {
        // 13.60 and 10.01: /mnt/rnps/apps is empty, app.db points the tiles at /system_ex/rnps/apps (issue 8).
        byte[] stock = PreviewKit.Png(4, 4, 0, 0, 255), theme = PreviewKit.Png(4, 4, 255, 0, 0);
        var fake = DeviceWithLive((ShippedStoreTile, stock));
        ThemeApplier applier = Applier(fake);

        ApplyResult result = applier.Apply(MakePack(null, (StoreTile, theme)));

        Assert.True(result.Success, result.Message);
        Assert.StartsWith("Icons change after the next restart", result.Message);
        Assert.Equal(theme, fake.Files[ShippedStoreTile]);
        Assert.False(fake.Files.ContainsKey(LiveStoreTile));
        Assert.Equal(stock, fake.Files["/data/prospero-themes/backup/original/" + StoreTile]);

        Assert.True(applier.RestoreOriginals().Success);
        Assert.Equal(stock, fake.Files[ShippedStoreTile]);
    }

    [Fact]
    public void A_home_screen_restart_is_offered_only_for_tile_icons_and_the_icon_container_with_their_backups()
    {
        byte[] stock = PreviewKit.Png(4, 4, 0, 0, 255), theme = PreviewKit.Png(4, 4, 255, 0, 0);
        var fake = DeviceWithLive((ShippedStoreTile, stock), (Dev1, Live("one")));
        ThemeApplier applier = Applier(fake);

        ApplyResult result = applier.Apply(MakePack(null, (StoreTile, theme), (Path1, Zst("one"))));

        Assert.True(result.Success, result.Message);
        Assert.True(ThemeApplier.LoadsWithShell(ShippedStoreTile));
        Assert.True(ThemeApplier.LoadsWithShell(LiveStoreTile));
        Assert.True(ThemeApplier.LoadsWithShell("/system_ex/vsh_asset/Sce.PlayStation.PUI_UI3.rco"));
        Assert.False(ThemeApplier.LoadsWithShell(Dev1));
        Assert.False(ThemeApplier.LoadsWithShell("/system_ex/vsh_asset/bgm_home.at9"));
        // The background shows without a restart, so only the tile icon's backup goes with it.
        Assert.Equal(new[] { ("/data/prospero-themes/backup/original/" + StoreTile, ShippedStoreTile) }, applier.ShellBackups(result.Written));
        Assert.Empty(applier.ShellBackups([Dev1]));
    }

    [Fact]
    public void A_console_with_the_live_rnps_copy_keeps_the_shipped_app_unchanged()
    {
        // 13.00: app.db points at /mnt/rnps/apps, a file written to /system_ex/rnps changes nothing.
        byte[] stock = PreviewKit.Png(4, 4, 0, 0, 255), theme = PreviewKit.Png(4, 4, 255, 0, 0);
        var fake = DeviceWithLive((LiveStoreTile, stock), (ShippedStoreTile, stock));
        fake.Directories.Add("/mnt/rnps/apps/NPXS40047");

        ApplyResult result = Applier(fake).Apply(MakePack(null, (StoreTile, theme)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(theme, fake.Files[LiveStoreTile]);
        Assert.Equal(stock, fake.Files[ShippedStoreTile]);
    }

    [Theory]
    [InlineData("rnps/NPXS40047/appdb/default/icon0.png", "/mnt/rnps/apps/NPXS40047", "/system_ex/rnps/apps/NPXS40047/appdb/default/icon0.png")]
    [InlineData("rnps/NPXS40047", null, null)]
    [InlineData("rnps/NPXS40047/../x.png", null, null)]
    [InlineData("vsh_asset/bg_hub_default.dds.zst", null, null)]
    public void Shipped_maps_only_rnps_files(string logical, string? liveApp, string? shipped)
    {
        bool mapped = AssetRoots.Shipped(logical, out string app, out string file);
        Assert.Equal(liveApp is not null, mapped);
        if (mapped)
        {
            Assert.Equal(liveApp, app);
            Assert.Equal(shipped, file);
        }
    }

    [Fact]
    public void A_plain_dds_in_another_size_is_skipped()
    {
        const string hub = "/system_ex/vsh_asset/bg_hub_default.dds";
        var fake = DeviceWithLive((hub, Dds(128, 64, "stock")));

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, RawFrame(Dds(64, 32, "theme")))));

        Assert.False(result.Success);
        Assert.Contains("vsh_asset/bg_hub_default.dds: the console's file is dds 128x64", result.Message);
        Assert.Equal(Dds(128, 64, "stock"), fake.Files[hub]);
        Assert.Equal(0, fake.Remounts);
    }

    [Fact]
    public void State_records_the_firmware()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Firmware = "13.000.000" }.Apply(SingleTargetPack()).Success);
        Assert.Contains("\"firmware\": \"13.000.000\"", Encoding.UTF8.GetString(fake.Files[StatePath]));
    }

    [Fact]
    public void Remount_failure_writes_nothing_on_the_system_side()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        fake.RemountThrows = true;

        ApplyResult result = Applier(fake).Apply(SingleTargetPack());

        Assert.False(result.Success);
        Assert.Contains("remount denied", result.Message);
        // Only the backup under /data was made, before the remount.
        Assert.All(fake.Writes, w => Assert.StartsWith("/data/prospero-themes/", w));
        Assert.Equal(Live("one"), fake.Files[Dev1]);
    }

    [Fact]
    public void Second_target_failing_verification_rolls_the_first_back_to_its_backup()
    {
        byte[] live1 = Live("one");
        byte[] live2 = Live("two");
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        fake.CorruptNextMoveTo = Dev2;

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("one")), (Path2, Zst("two"))));

        Assert.False(result.Success);
        Assert.Contains("verification failed", result.Message);
        Assert.Contains(Path2, result.Message);
        Assert.Contains("Rolled back", result.Message);
        Assert.Empty(result.Written);
        Assert.Equal(live1, fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
        Assert.False(fake.Files.ContainsKey(StatePath));
    }

    [Fact]
    public void A_write_refused_before_the_rename_is_not_rolled_back()
    {
        byte[] live1 = Live("one"), live2 = Live("two");
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        fake.RefusedWrites.Add(Dev2 + ".tmp");

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("one")), (Path2, Zst("two"))));

        Assert.False(result.Success);
        Assert.Contains("Rolled back 1 target(s)", result.Message);
        Assert.DoesNotContain("FAILED", result.Message);
        Assert.Empty(result.Written);
        Assert.Equal(live1, fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
    }

    // ---- free space (issue #13) ---------------------------------------------

    private static IEnumerable<string> Temporaries(FakeDeviceFiles fake) =>
        fake.Files.Keys.Where(k => k.EndsWith(".tmp", StringComparison.Ordinal));

    private static Dictionary<string, byte[]> SystemSide(FakeDeviceFiles fake) =>
        fake.Files.Where(f => f.Key.StartsWith("/system_ex/", StringComparison.Ordinal))
            .ToDictionary(f => f.Key, f => (byte[])f.Value.Clone(), StringComparer.Ordinal);

    [Fact]
    public void A_write_that_fails_half_way_leaves_no_temporary_file_and_is_rolled_back()
    {
        byte[] live1 = Live("one"), live2 = Live("two");
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        fake.FailWriteTo = Dev2 + ".tmp";

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("one")), (Path2, Zst("two"))));

        Assert.False(result.Success);
        Assert.Contains("no space left on device", result.Message);
        Assert.Contains("Rolled back 1 target(s)", result.Message);
        Assert.Contains(Dev2 + ".tmp", fake.Writes);   // the half file was written, then removed
        Assert.Empty(Temporaries(fake));
        Assert.Equal(live1, fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
        Assert.False(fake.Files.ContainsKey(StatePath));
    }

    [Fact]
    public void A_single_write_that_fails_half_way_keeps_the_old_file_and_leaves_no_temporary_file()
    {
        byte[] live = Live("one");
        var fake = DeviceWithLive((Dev1, live));
        fake.FailWriteTo = Dev1 + ".tmp";

        ApplyResult result = Applier(fake).Apply(SingleTargetPack());

        Assert.False(result.Success);
        Assert.Contains("no space left on device", result.Message);
        Assert.Contains("Nothing had been written yet", result.Message);
        Assert.Empty(Temporaries(fake));
        Assert.Equal(live, fake.Files[Dev1]);
    }

    [Fact]
    public void A_temporary_file_an_earlier_failed_write_left_is_gone_after_a_successful_apply()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));
        fake.Files[Dev1 + ".tmp"] = new byte[1000];   // half a file from the earlier attempt

        ApplyResult result = Applier(fake).Apply(SingleTargetPack());

        Assert.True(result.Success, result.Message);
        Assert.Contains(Dev1 + ".tmp", fake.Deleted);   // removed before the new write, not only replaced by it
        Assert.Empty(Temporaries(fake));
        Assert.Equal(Zst("one"), fake.Files[Dev1]);
    }

    [Fact]
    public void A_target_that_cannot_fit_stops_the_apply_before_anything_is_written()
    {
        byte[] live = Live("one");
        byte[] payload = Zst("one");
        var fake = DeviceWithLive((Dev1, live));
        fake.Free = payload.Length + ThemeApplier.SpaceMargin - 1;
        Dictionary<string, byte[]> before = SystemSide(fake);

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.False(result.Success);
        Assert.Contains("not enough space", result.Message);
        Assert.Contains(Dev1, result.Message);
        Assert.Contains("Nothing was written", result.Message);
        Assert.Equal(0, fake.Remounts);
        Assert.DoesNotContain(fake.Writes, w => w.StartsWith("/system_ex/", StringComparison.Ordinal));
        Assert.Empty(Temporaries(fake));
        Assert.Equal(before.Keys.OrderBy(k => k, StringComparer.Ordinal), SystemSide(fake).Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(live, fake.Files[Dev1]);
        // The backup, made before the room is checked, is a copy of the file that is still live.
        if (fake.Files.TryGetValue(Backup1, out byte[]? backup)) Assert.Equal(live, backup);
        Assert.False(fake.Files.ContainsKey(StatePath));
    }

    [Fact]
    public void A_second_target_that_cannot_fit_stops_the_apply_before_the_first_is_written()
    {
        byte[] live1 = Live("one"), live2 = Live("two");
        byte[] big = new byte[3 * 1024 * 1024];
        new byte[] { 0x28, 0xB5, 0x2F, 0xFD }.CopyTo(big, 0);
        var fake = DeviceWithLive((Dev1, live1), (Dev2, live2));
        fake.Free = 2 * 1024 * 1024;   // room for the small payload, not for the big one

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, Zst("one")), (Path2, big)));

        Assert.False(result.Success);
        Assert.Contains("not enough space for " + Dev2, result.Message);
        Assert.Contains("Nothing was written", result.Message);
        Assert.Equal(live1, fake.Files[Dev1]);
        Assert.Equal(live2, fake.Files[Dev2]);
        Assert.DoesNotContain(fake.Writes, w => w.StartsWith("/system_ex/", StringComparison.Ordinal));
        Assert.Equal(0, fake.Remounts);
    }

    [Fact]
    public void With_enough_free_space_the_apply_succeeds()
    {
        byte[] payload = Zst("one");
        var fake = DeviceWithLive((Dev1, Live("one")));
        fake.Free = payload.Length + ThemeApplier.SpaceMargin;   // exactly the room a write needs

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(payload, fake.Files[Dev1]);
        Assert.Empty(Temporaries(fake));
    }

    [Fact]
    public void With_unknown_free_space_nothing_is_checked_and_the_apply_succeeds()
    {
        byte[] payload = Zst("one");
        var fake = DeviceWithLive((Dev1, Live("one")));
        Assert.Equal(-1, fake.Free);

        ApplyResult result = Applier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(payload, fake.Files[Dev1]);
    }

    [Fact]
    public void RestoreOriginals_on_a_console_with_too_little_space_reports_the_file_and_leaves_no_temporary_file()
    {
        byte[] live = Live("one");
        var fake = DeviceWithLive((Dev1, live));
        ThemeApplier applier = Applier(fake);
        Assert.True(applier.Apply(SingleTargetPack()).Success);
        fake.Free = 1000;   // less than the margin alone

        ApplyResult result = applier.RestoreOriginals();

        Assert.False(result.Success);
        Assert.Contains("not enough space", result.Message);
        Assert.Contains(Dev1, result.Message);
        Assert.Empty(Temporaries(fake));
        Assert.Equal(Zst("one"), fake.Files[Dev1]);   // still the theme's file, whole

        fake.Free = -1;
        Assert.True(applier.RestoreOriginals().Success);
        Assert.Equal(live, fake.Files[Dev1]);
    }

    [Fact]
    public void Restore_puts_the_backup_bytes_back()
    {
        byte[] live = Live("one");
        var fake = DeviceWithLive((Dev1, live));
        var applier = Applier(fake);
        Assert.True(applier.Apply(SingleTargetPack()).Success);

        ApplyResult result = applier.Restore(SingleTargetPack());

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { Dev1 }, result.Written);
        Assert.Equal(live, fake.Files[Dev1]);
        Assert.Contains("\"action\": \"restore\"", Encoding.UTF8.GetString(fake.Files[StatePath]));
    }

    [Fact]
    public void Restore_with_a_missing_backup_writes_nothing()
    {
        var fake = DeviceWithLive((Dev1, Live("one")));

        ApplyResult result = Applier(fake).Restore(SingleTargetPack());

        Assert.False(result.Success);
        Assert.Contains("no on-console backup", result.Message);
        Assert.Empty(fake.Writes);
        Assert.Equal(0, fake.Remounts);
        Assert.Equal(Live("one"), fake.Files[Dev1]);
    }

    // ---- in place when there is no room for a .tmp (issue #13, helper v11) ----------

    private const int PieceBytes = 64;

    /// <summary>
    /// A console file and a payload of one size that differ in pieces 0, 5, 6 and 12 only (of <see cref="PieceBytes"/>): the
    /// first four bytes are the Zstandard magic every payload needs.
    /// </summary>
    private static (byte[] Live, byte[] Payload) SameSizePair()
    {
        var live = new byte[1000];
        Array.Fill(live, (byte)'L');
        byte[] payload = (byte[])live.Clone();
        new byte[] { 0x28, 0xB5, 0x2F, 0xFD }.CopyTo(payload, 0);
        payload[330] = (byte)'P';
        payload[400] = (byte)'P';
        payload[800] = (byte)'P';
        return (live, payload);
    }

    private static ThemeApplier PatchingApplier(FakeDeviceFiles fake) =>
        new(fake, () => FixedNow) { PatchChunkBytes = PieceBytes };

    private static bool OnSystemSide(string path) => path.StartsWith("/system_ex/", StringComparison.Ordinal);

    [Fact]
    public void RestoreOriginals_with_no_room_for_a_temporary_file_patches_the_file_in_place()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        ThemeApplier applier = PatchingApplier(fake);
        Assert.True(applier.Apply(MakePack(null, (Path1, payload))).Success);
        Assert.Empty(fake.Patches);   // room enough then: the normal path
        Assert.Equal(payload, fake.Files[Dev1]);
        fake.Free = 1000;   // less than the margin alone
        fake.Writes.Clear();

        ApplyResult result = applier.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Equal(live, fake.Files[Dev1]);
        Assert.Equal(live, fake.Files[Backup1]);
        Assert.DoesNotContain(fake.Writes, OnSystemSide);   // no .tmp, no whole-file write
        Assert.Empty(Temporaries(fake));
        Assert.NotEmpty(fake.Patches);
    }

    [Fact]
    public void An_in_place_write_sends_only_the_pieces_that_differ_and_neighbours_together()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        fake.Free = 1000;

        ApplyResult result = PatchingApplier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(payload, fake.Files[Dev1]);
        Assert.Equal(live, fake.Files[Backup1]);
        Assert.Equal(new[] { (Dev1, 0L, 64), (Dev1, 320L, 128), (Dev1, 768L, 64) }, fake.Patches);
        Assert.DoesNotContain(fake.Writes, OnSystemSide);
        Assert.Empty(Temporaries(fake));
    }

    [Fact]
    public void An_in_place_patch_is_cut_at_the_most_one_patch_carries()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        fake.Free = 1000;

        var applier = new ThemeApplier(fake, () => FixedNow) { PatchChunkBytes = PieceBytes, PatchRunBytes = PieceBytes };
        Assert.True(applier.Apply(MakePack(null, (Path1, payload))).Success);

        Assert.Equal(new[] { (Dev1, 0L, 64), (Dev1, 320L, 64), (Dev1, 384L, 64), (Dev1, 768L, 64) }, fake.Patches);
        Assert.Equal(payload, fake.Files[Dev1]);
    }

    [Fact]
    public void A_file_that_already_holds_the_data_is_not_patched_at_all()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        ThemeApplier applier = PatchingApplier(fake);
        Assert.True(applier.Apply(MakePack(null, (Path1, payload))).Success);
        fake.Free = 1000;

        Assert.True(applier.Apply(MakePack(null, (Path1, payload))).Success);

        Assert.Empty(fake.Patches);
        Assert.Equal(payload, fake.Files[Dev1]);
    }

    [Fact]
    public void With_no_room_and_a_file_of_another_size_the_message_is_not_enough_space()
    {
        byte[] live = Live("one");   // 8 bytes; the theme's file is longer
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        ThemeApplier applier = PatchingApplier(fake);
        Assert.True(applier.Apply(SingleTargetPack()).Success);
        fake.Free = 1000;

        ApplyResult result = applier.RestoreOriginals();

        Assert.False(result.Success);
        Assert.Contains("not enough space for " + Dev1, result.Message);
        Assert.Empty(fake.Patches);
        Assert.Empty(Temporaries(fake));
        Assert.Equal(Zst("one"), fake.Files[Dev1]);

        ApplyResult apply = applier.Apply(MakePack(null, (Path1, Zst("three"))));
        Assert.False(apply.Success);
        Assert.Contains("not enough space for " + Dev1, apply.Message);
        Assert.Empty(fake.Patches);
    }

    [Fact]
    public void With_no_room_and_a_device_that_cannot_patch_the_message_is_not_enough_space()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.Free = 1000;
        Assert.False(fake.CanPatch);

        ApplyResult result = PatchingApplier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.False(result.Success);
        Assert.Contains("not enough space for " + Dev1, result.Message);
        Assert.Empty(fake.Patches);
        Assert.Equal(live, fake.Files[Dev1]);
    }

    [Fact]
    public void With_room_the_normal_path_is_used_even_on_a_device_that_can_patch()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        fake.Free = 10 * 1024 * 1024;
        ThemeApplier applier = PatchingApplier(fake);

        Assert.True(applier.Apply(MakePack(null, (Path1, payload))).Success);
        Assert.Contains(Dev1 + ".tmp", fake.Writes);
        Assert.True(applier.RestoreOriginals().Success);

        Assert.Empty(fake.Patches);
        Assert.Equal(live, fake.Files[Dev1]);
    }

    [Fact]
    public void A_patch_that_fails_half_way_is_finished_by_running_the_restore_again()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        ThemeApplier applier = PatchingApplier(fake);
        Assert.True(applier.Apply(MakePack(null, (Path1, payload))).Success);
        fake.Free = 1000;
        fake.FailPatchNumber = 2;   // the first range is back, the second is not

        ApplyResult result = applier.RestoreOriginals();

        Assert.False(result.Success);
        Assert.Contains("patch", result.Message);
        Assert.NotEqual(live, fake.Files[Dev1]);
        Assert.NotEqual(payload, fake.Files[Dev1]);   // old and new ranges mixed
        Assert.Equal(live, fake.Files[Backup1]);

        ApplyResult again = PatchingApplier(fake).RestoreOriginals();

        Assert.True(again.Success, again.Message);
        Assert.Equal(live, fake.Files[Dev1]);
        // The mix was not taken for a file the system replaced, so it never became the backup.
        Assert.Equal(live, fake.Files[Backup1]);
        Assert.DoesNotContain(fake.Files.Keys, k => k.Contains("/backup/replaced/", StringComparison.Ordinal));
        Assert.Empty(Temporaries(fake));
    }

    [Fact]
    public void A_patch_that_fails_during_an_apply_is_rolled_back_in_place()
    {
        var (live, payload) = SameSizePair();
        var fake = DeviceWithLive((Dev1, (byte[])live.Clone()));   // the fake patches its own copy
        fake.CanPatch = true;
        fake.Free = 1000;
        fake.FailPatchNumber = 2;

        ApplyResult result = PatchingApplier(fake).Apply(MakePack(null, (Path1, payload)));

        Assert.False(result.Success);
        Assert.Contains("Rolled back 1 target(s)", result.Message);
        Assert.Equal(live, fake.Files[Dev1]);
        Assert.DoesNotContain(fake.Writes, OnSystemSide);
        Assert.Empty(Temporaries(fake));
    }

    [Fact]
    public void A_patch_never_goes_past_the_end_of_the_file()
    {
        var fake = DeviceWithLive((Dev1, new byte[100]));
        fake.CanPatch = true;

        Assert.Throws<InvalidOperationException>(() => ((IDeviceFiles)fake).PatchFile(Dev1, 90, new byte[11]));
        ((IDeviceFiles)fake).PatchFile(Dev1, 90, new byte[10]);

        Assert.Equal(100, fake.Files[Dev1].Length);
    }

    // ---- music volume -------------------------------------------------------

    [Fact]
    public void The_home_music_is_written_at_the_music_volume_and_other_files_as_they_are()
    {
        const string bgm = "/system_ex/vsh_asset/bgm_home.at9";
        byte[] music = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "atrac9", "synth-6ch.at9"));
        var fake = DeviceWithLive((bgm, music), (Dev1, Live("one")));

        var applier = new ThemeApplier(fake, () => FixedNow) { MusicVolume = 0.5 };
        ApplyResult result = applier.Apply(MakePack(null, ("vsh_asset/bgm_home.at9", music), (Path1, Zst("one"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Zst("one"), fake.Files[Dev1]);
        byte[] written = fake.Files[bgm];
        Assert.Equal(music.Length, written.Length);
        Assert.NotEqual(music, written);
        Assert.Equal(Atrac9Codec.ScaleVolume(music, 0.5), written);

        var full = DeviceWithLive((bgm, Live("stock")));
        Assert.True(Applier(full).Apply(MakePack(null, ("vsh_asset/bgm_home.at9", music))).Success);
        Assert.Equal(music, full.Files[bgm]);
    }

    [Fact]
    public void Music_the_codec_cannot_read_is_written_as_it_is_with_a_note()
    {
        const string bgm = "/system_ex/vsh_asset/bgm_home.at9";
        byte[] broken = Encoding.ASCII.GetBytes("RIFF not really an at9 file");
        var fake = DeviceWithLive((bgm, Live("stock")));

        ApplyResult result = new ThemeApplier(fake, () => FixedNow) { MusicVolume = 0.1 }
            .Apply(MakePack(null, ("vsh_asset/bgm_home.at9", broken)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(broken, fake.Files[bgm]);
        Assert.Contains("the music is at its own volume", result.Message);
    }

    // ---- originals without a backup ----------------------------------------

    private static StockCatalog CatalogWith(string logical, byte[] stock) => StockCatalog.Parse(
        $$"""{"firmware":"13.00","assets":[{"path":"{{logical}}","stock_sha256":"{{Sha(stock)}}"}]}""");

    // ---- a container's original bytes (the stock layer) ---------------------

    private static byte[] StockRco() => StockLookTests.StockContainer();

    /// <summary>The stock container with some of its bytes changed the way a theme changes them: in place.</summary>
    private static byte[] ThemedRco(int at = 40)
    {
        byte[] themed = StockRco();
        for (int i = at; i < at + 8; i++) themed[i] ^= 0xFF;
        return themed;
    }

    private static readonly (int Offset, int Length)[] ThemedPlace = [(40, 8)];

    private static ThemePack StockPack(params (string Resource, byte[] Payload)[] targets)
    {
        var zip = new ZipBuilder();
        var entries = new List<string>();
        foreach (var (resource, payload) in targets)
        {
            string file = "originals/" + resource + ".bin";
            zip.Add(file, payload);
            entries.Add($$"""
                {"path":"{{Rco}}","layer":"stock","resource":"{{resource}}","file":"{{file}}",
                 "bytes":{{payload.LongLength}},"sha256":"{{Sha(payload)}}"}
                """);
        }
        zip.AddText("theme.json", $$"""
            {"format":2,"id":"t-stock","name":"Originals","author":"tests","version":"1.0",
             "description":"stock tests","unmapped":"keep","targets":[{{string.Join(",", entries)}}]}
            """);
        return ThemePack.Open(zip.ToArray());
    }

    private static ThemeApplier StockApplier(FakeDeviceFiles fake) =>
        new(fake, () => FixedNow) { Stock = CatalogWith(Rco, StockRco()) };

    [Fact]
    public void A_themed_container_without_a_backup_gets_its_original_back()
    {
        var fake = DeviceWithLive((RcoDevice, ThemedRco()));
        ThemeApplier applier = StockApplier(fake);

        ApplyResult result = applier.Apply(StockPack((Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(StockRco(), fake.Files[RcoDevice]);
        Assert.Empty(applier.NoOriginal);
        Assert.Empty(applier.Skipped);
        Assert.Contains("Icons and sounds change", result.Message);
        Assert.DoesNotContain("no original", result.Message);
    }

    [Fact]
    public void The_next_theme_finds_the_put_back_container_as_the_original_again()
    {
        var fake = DeviceWithLive((RcoDevice, ThemedRco()));
        ThemePack pack = StockPack((Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace)));
        Assert.True(StockApplier(fake).Apply(pack).Success);
        Assert.False(fake.Files.ContainsKey(RcoBackup));

        Assert.True(StockApplier(fake).Apply(pack).Success);

        Assert.Equal(StockRco(), fake.Files[RcoBackup]);
    }

    [Fact]
    public void Original_bytes_of_another_firmware_put_back_what_a_theme_changed()
    {
        (byte[] theirs, byte[] stock, byte[] themed) = RcoStockTests.Firmwares();
        var fake = DeviceWithLive((RcoDevice, themed));
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = RcoStockTests.Catalog(Rco, stock) };

        ApplyResult result = applier.Apply(StockPack((Sha(theirs), RcoStockTests.AllOf(theirs))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(stock, fake.Files[RcoDevice]);
        Assert.Contains("1 icon(s) and 1 sound(s) came back", result.Message);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void Original_bytes_of_another_firmware_leave_an_original_container_alone()
    {
        (byte[] theirs, byte[] stock, _) = RcoStockTests.Firmwares();
        var fake = DeviceWithLive((RcoDevice, stock));
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = RcoStockTests.Catalog(Rco, stock) };

        Assert.True(applier.Apply(StockPack((Sha(theirs), RcoStockTests.AllOf(theirs)))).Success);

        Assert.Equal(stock, fake.Files[RcoDevice]);
    }

    [Fact]
    public void A_backup_of_this_firmware_is_written_whatever_firmware_the_bytes_are_of()
    {
        (byte[] theirs, byte[] stock, byte[] themed) = RcoStockTests.Firmwares();
        var fake = DeviceWithLive((RcoDevice, themed));
        fake.Files[RcoBackup] = stock;
        Index(fake, Rco);
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = RcoStockTests.Catalog(Rco, stock), KeepEarlierThemes = true };

        Assert.True(applier.Apply(StockPack((Sha(theirs), RcoStockTests.AllOf(theirs)))).Success);

        Assert.Equal(stock, fake.Files[RcoDevice]);
    }

    [Fact]
    public void Nothing_to_put_back_by_name_writes_nothing()
    {
        byte[] themed = ThemedRco();
        var fake = DeviceWithLive((RcoDevice, themed));
        ThemeApplier applier = StockApplier(fake);

        ApplyResult result = applier.Apply(StockPack((new string('a', 64), RcoStockTests.Payload(StockRco(), ThemedPlace))));

        Assert.False(result.Success);
        Assert.Equal(themed, fake.Files[RcoDevice]);
    }

    [Fact]
    public void Original_bytes_need_a_catalog_to_be_checked_against()
    {
        byte[] themed = ThemedRco();
        var fake = DeviceWithLive((RcoDevice, themed));

        ApplyResult result = Applier(fake).Apply(StockPack((Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace))));

        Assert.False(result.Success);
        Assert.Equal(themed, fake.Files[RcoDevice]);
    }

    [Fact]
    public void A_container_changed_outside_the_listed_places_is_left_as_it_is()
    {
        byte[] other = ThemedRco();
        other[^1] ^= 0xFF;   // what a tool that does more than a theme would leave behind
        var fake = DeviceWithLive((RcoDevice, other));
        ThemeApplier applier = StockApplier(fake);

        ApplyResult result = applier.Apply(StockPack((Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace))));

        Assert.False(result.Success);
        Assert.Contains("would not make it this firmware's original", result.Message);
        Assert.Equal(other, fake.Files[RcoDevice]);
        Assert.Equal(new[] { Rco }, applier.NoOriginal);
    }

    [Fact]
    public void Places_past_the_end_of_the_container_are_refused_before_anything_changes()
    {
        byte[] themed = ThemedRco();
        var fake = DeviceWithLive((RcoDevice, themed));
        byte[] longer = new byte[themed.Length + 8];
        ThemePack pack = StockPack((Sha(StockRco()), RcoStockTests.Payload(longer, [(40, 8), (themed.Length, 8)])));

        ApplyResult result = StockApplier(fake).Apply(pack);

        Assert.False(result.Success);
        Assert.Contains("past the end", result.Message);
        Assert.Equal(themed, fake.Files[RcoDevice]);
    }

    [Fact]
    public void A_pack_with_several_firmwares_uses_the_one_of_this_console()
    {
        var fake = DeviceWithLive((RcoDevice, ThemedRco()));
        ThemeApplier applier = StockApplier(fake);
        byte[] wrong = RcoStockTests.Payload(new byte[StockRco().Length], ThemedPlace);

        ApplyResult result = applier.Apply(StockPack(
            (new string('a', 64), wrong),
            (Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(StockRco(), fake.Files[RcoDevice]);
        Assert.Empty(applier.Skipped);
    }

    [Fact]
    public void Original_bytes_also_clear_what_an_earlier_theme_left_when_earlier_themes_are_kept()
    {
        var fake = DeviceWithLive((RcoDevice, ThemedRco()));
        fake.Files[RcoBackup] = StockRco();
        Index(fake, Rco);
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWith(Rco, StockRco()), KeepEarlierThemes = true };

        ApplyResult result = applier.Apply(StockPack((Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(StockRco(), fake.Files[RcoDevice]);
    }

    [Fact]
    public void Leaving_out_icons_and_sounds_leaves_out_the_original_bytes()
    {
        byte[] themed = ThemedRco();
        var fake = DeviceWithLive((RcoDevice, themed), (Dev1, Live("one")));
        ThemePack pack = StockPack((Sha(StockRco()), RcoStockTests.Payload(StockRco(), ThemedPlace)));
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWith(Rco, StockRco()), Parts = ThemePart.Background };

        Assert.False(applier.Apply(pack).Success);

        Assert.Equal(themed, fake.Files[RcoDevice]);
        Assert.Equal(ThemePart.Icons | ThemePart.Sounds, ThemeParts.In(pack.Manifest));
    }

    [Fact]
    public void A_file_with_the_firmwares_own_bytes_is_written_as_it_is_and_counts_as_put_back()
    {
        const string bgmPath = "vsh_asset/bgm_home.at9", bgm = "/system_ex/" + bgmPath;
        byte[] music = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "atrac9", "synth-6ch.at9"));
        var fake = DeviceWithLive((bgm, Atrac9Codec.ScaleVolume(music, 0.5)));
        var applier = new ThemeApplier(fake, () => FixedNow) { MusicVolume = 0.1, Stock = CatalogWith(bgmPath, music) };

        ApplyResult result = applier.Apply(MakePack(null, (bgmPath, music)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(music, fake.Files[bgm]);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void A_deleted_backup_never_makes_the_themes_file_the_original()
    {
        byte[] original = Live("original");
        var fake = DeviceWithLive((Dev1, original));
        Assert.True(Applier(fake).Apply(MakePack(null, (Path1, Frame(1000, "one")))).Success);
        fake.Files.Remove(Backup1);

        ThemeApplier again = Applier(fake);
        ApplyResult apply = again.Apply(MakePack(null, (Path1, Frame(1000, "two"))));

        Assert.True(apply.Success, apply.Message);
        Assert.Equal(Frame(1000, "two"), fake.Files[Dev1]);
        Assert.False(fake.Files.ContainsKey(Backup1));
        Assert.Equal(new[] { Path1 }, again.NoOriginal);
        // An apply does not say it every time (the app tells once); a restore does, by kind and without paths.
        Assert.DoesNotContain("no original", apply.Message);

        ThemeApplier restorer = Applier(fake);
        ApplyResult restore = restorer.RestoreOriginals();
        Assert.Equal(Frame(1000, "two"), fake.Files[Dev1]);
        Assert.Equal(new[] { Path1 }, restorer.NoOriginal);
        Assert.StartsWith("Backgrounds stay as they are: no original found. ", restore.Message);
        Assert.DoesNotContain(Path1, restore.Message);
    }

    [Fact]
    public void A_file_the_app_put_back_still_counts_as_the_original_after_its_backup_is_gone()
    {
        byte[] original = Live("original");
        var fake = DeviceWithLive((Dev1, original));
        Assert.True(Applier(fake).Apply(SingleTargetPack()).Success);
        Assert.True(Applier(fake).RestoreOriginals().Success);
        fake.Files.Remove(Backup1);

        ThemeApplier again = Applier(fake);
        Assert.True(again.Apply(SingleTargetPack()).Success);

        Assert.Empty(again.NoOriginal);
        Assert.Equal(original, fake.Files[Backup1]);
    }

    [Fact]
    public void With_every_record_gone_the_catalog_tells_the_themes_file_from_the_original()
    {
        byte[] original = Live("original");
        var fake = DeviceWithLive((Dev1, original));
        Assert.True(Applier(fake).Apply(MakePack(null, (Path1, Frame(1000, "one")))).Success);
        foreach (string path in fake.Files.Keys.Where(k => k.StartsWith("/data/prospero-themes/backup/", StringComparison.Ordinal)).ToList())
            fake.Files.Remove(path);

        var again = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWith(Path1, original) };
        Assert.True(again.Apply(MakePack(null, (Path1, Frame(1000, "two")))).Success);

        Assert.Equal(new[] { Path1 }, again.NoOriginal);
        Assert.False(fake.Files.ContainsKey(Backup1));
    }

    [Fact]
    public void A_backup_that_is_not_the_stock_file_is_never_put_back()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));
        fake.Files[Backup1] = Zst("older-theme");
        fake.Files["/data/prospero-themes/backup/index.txt"] = Encoding.UTF8.GetBytes(Path1 + "\n");

        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWith(Path1, stock) };
        ApplyResult result = applier.RestoreOriginals();

        Assert.Equal(Zst("theme"), fake.Files[Dev1]);
        Assert.Equal(new[] { Path1 }, applier.NoOriginal);
        Assert.Contains("Backgrounds stay", result.Message);

        // Once the console has the stock file again, it becomes the backup.
        fake.Files[Dev1] = stock;
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWith(Path1, stock) }.RestoreOriginals().Success);
        Assert.Equal(stock, fake.Files[Backup1]);
    }

    // ---- originals imported from USB ----------------------------------------

    private static StockCatalog CatalogWithSize(string logical, byte[] stock) => StockCatalog.Parse(
        $$"""{"firmware":"12.40","assets":[{"path":"{{logical}}","stock_bytes":{{stock.Length}},"stock_sha256":"{{Sha(stock)}}"},{"path":"unknown/thing.bin","stock_bytes":{{stock.Length}},"stock_sha256":"{{Sha(stock)}}"}]}""");

    // The issue #13 console: a theme's file is live, and the app's backup was made from it (after a factory reset).
    private static FakeDeviceFiles ThemedWithThemedBackup()
    {
        var fake = DeviceWithLive((Dev1, Zst("theme")));
        fake.Files[Backup1] = Zst("theme");
        fake.Files["/data/prospero-themes/backup/index.txt"] = Encoding.UTF8.GetBytes(Path1 + "\n");
        return fake;
    }

    [Fact]
    public void An_imported_original_makes_restore_put_back_the_stock_file()
    {
        byte[] stock = Live("stock");
        var fake = ThemedWithThemedBackup();
        StockCatalog catalog = CatalogWithSize(Path1, stock);

        ThemeApplier before = new(fake, () => FixedNow) { Stock = catalog };
        before.RestoreOriginals();
        Assert.Equal(new[] { Path1 }, before.NoOriginal);
        Assert.Equal(Zst("theme"), fake.Files[Dev1]);

        Assert.Equal(ThemeApplier.OriginalImport.Imported, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOriginal(Path1, stock));
        Assert.Equal(stock, fake.Files[Backup1]);
        Assert.Contains(fake.Files, f => f.Key.StartsWith("/data/prospero-themes/backup/replaced/", StringComparison.Ordinal)
            && f.Key.EndsWith(Path1, StringComparison.Ordinal) && f.Value.SequenceEqual(Zst("theme")));

        ThemeApplier after = new(fake, () => FixedNow) { Stock = catalog };
        ApplyResult restore = after.RestoreOriginals();
        Assert.True(restore.Success, restore.Message);
        Assert.Empty(after.NoOriginal);
        Assert.Equal(stock, fake.Files[Dev1]);
    }

    [Fact]
    public void Only_this_firmwares_stock_file_is_imported()
    {
        byte[] stock = Live("stock");
        var fake = ThemedWithThemedBackup();
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWithSize(Path1, stock) };

        Assert.Equal(ThemeApplier.OriginalImport.NotStock, applier.ImportOriginal(Path1, Live("stocK")));
        Assert.Equal(ThemeApplier.OriginalImport.NotStock, applier.ImportOriginal(Path1, Live("stock-longer")));
        Assert.Equal(ThemeApplier.OriginalImport.NotListed, applier.ImportOriginal("vsh_asset/bg_image_load_error.dds.zst", stock));
        // Listed, but no console file it could restore: the import would only promise a restore that never comes.
        Assert.Equal(ThemeApplier.OriginalImport.NotListed, applier.ImportOriginal("unknown/thing.bin", stock));
        Assert.Equal(Zst("theme"), fake.Files[Backup1]);
        Assert.DoesNotContain(fake.Files, f => f.Key.Contains("/backup/replaced/", StringComparison.Ordinal));

        Assert.Equal(ThemeApplier.OriginalImport.Imported, applier.ImportOriginal(Path1, stock));
        Assert.Equal(ThemeApplier.OriginalImport.AlreadyThere, applier.ImportOriginal(Path1, stock));
        Assert.Equal(stock, fake.Files[Backup1]);
    }

    [Fact]
    public void A_stock_backup_stays_and_is_put_back_whatever_the_written_record_says()
    {
        byte[] stock = Live("stock");
        var fake = ThemedWithThemedBackup();
        StockCatalog catalog = CatalogWithSize(Path1, stock);
        // A record older than the theme now on the console: on its own it would make the live file a system update's.
        fake.Files["/data/prospero-themes/backup/written.txt"] = Encoding.UTF8.GetBytes($"{Sha(Zst("earlier"))} {Dev1}\n");
        Assert.Equal(ThemeApplier.OriginalImport.Imported, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOriginal(Path1, stock));

        ApplyResult apply = new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.Apply(MakePack(null, (Path1, Frame(1000, "two"))));
        Assert.True(apply.Success, apply.Message);
        Assert.Equal(stock, fake.Files[Backup1]);

        fake.Files["/data/prospero-themes/backup/written.txt"] = Encoding.UTF8.GetBytes($"{Sha(Zst("earlier"))} {Dev1}\n");
        ApplyResult restore = new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.RestoreOriginals();
        Assert.True(restore.Success, restore.Message);
        Assert.Equal(stock, fake.Files[Dev1]);
        Assert.Equal(stock, fake.Files[Backup1]);
    }

    [Fact]
    public void The_stock_catalog_knows_each_files_size()
    {
        string json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog", "12.40.json"));
        StockCatalog catalog = StockCatalog.Parse(json);
        Assert.Equal(105_968_720, catalog.StockBytes("vsh_asset/Sce.PlayStation.PUI_UI3.rco"));
        Assert.Contains("vsh_asset/bg_hub_default.dds", catalog.Paths);
        Assert.Equal(0, CatalogWith(Path1, Live("x")).StockBytes(Path1));
    }

    [Fact]
    public void The_bundled_catalogs_place_the_icons_themes_change()
    {
        // #20 on 11.00: an earlier theme's icons are found by these places when no stock copy is left.
        string folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog");
        StockCatalog fw1100 = StockCatalog.Parse(File.ReadAllText(Path.Combine(folder, "11.00.json")));
        Assert.True(fw1100.TryIconSlot("iconid_app_library_game", out int index, out int length));
        Assert.Equal((134, 1895), (index, length));
        Assert.Equal(1015, fw1100.IconCount);

        foreach (string file in Directory.GetFiles(folder, "*.json"))
        {
            StockCatalog catalog = StockCatalog.Parse(File.ReadAllText(file));
            if (!catalog.TryIconSlot("iconid_settings", out index, out _)) continue;   // a catalog without places
            Assert.False(catalog.UntitledIcons!.Contains(index), file);
            foreach (string icon in StockLook.ThemeIcons)
                Assert.True(catalog.TryIconSlot(icon, out index, out _) && index < catalog.IconCount, $"{file}: {icon}");
        }
    }

    // ---- another firmware's icon container from USB --------------------------

    [Fact]
    public void The_bundled_catalogs_name_the_firmware_of_each_original_icon_container()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog");
        var containers = StockCatalog.Containers(Directory.GetFiles(folder, "*.json").Select(File.ReadAllText));

        Assert.Equal((Rco, "13.60"), containers["ed0e9ef531a816b0b5e01a9fee23022a82b406d878b19205ed95515546354f24"]);
        Assert.Equal("13.00", containers[StockCatalog.Parse(File.ReadAllText(Path.Combine(folder, "13.00.json"))).TryStock(Rco, out string s) ? s : ""].Firmware);
        Assert.Empty(StockCatalog.Containers(["", "{", """{"firmware":"1.00","assets":[]}"""]));
    }

    [Fact]
    public void Another_firmwares_container_puts_back_what_a_theme_changed_after_a_factory_reset()
    {
        // A factory reset took the backups and the index; the theme's container is still on the console.
        (byte[] theirs, byte[] stock, byte[] themed) = RcoStockTests.Firmwares();
        var fake = DeviceWithLive((RcoDevice, themed));
        StockCatalog catalog = RcoStockTests.Catalog(Rco, stock);

        Assert.Equal(ThemeApplier.OriginalImport.NotStock, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOriginal(Rco, theirs));
        Assert.Equal(ThemeApplier.OriginalImport.OtherFirmware, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOtherFirmware(Rco, theirs));
        Assert.Equal(ThemeApplier.OriginalImport.AlreadyThere, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOtherFirmware(Rco, theirs));
        Assert.Equal(themed, fake.Files[RcoDevice]);   // the import writes only the data root
        Assert.False(fake.Files.ContainsKey(RcoBackup));

        var restore = new ThemeApplier(fake, () => FixedNow) { Stock = catalog };
        ApplyResult result = restore.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Equal(stock, fake.Files[RcoDevice]);
        Assert.Empty(restore.NoOriginal);
        Assert.Contains("1 icon(s) and 1 sound(s) came back from another firmware's originals", result.Message);
        // Byte for byte this firmware's original again, so it is the backup from now on.
        Assert.Equal(stock, fake.Files[RcoBackup]);
    }

    [Fact]
    public void Another_firmwares_container_also_replaces_what_a_backup_made_from_a_theme_cannot()
    {
        (byte[] theirs, byte[] stock, byte[] themed) = RcoStockTests.Firmwares();
        var fake = DeviceWithLive((RcoDevice, themed));
        fake.Files[RcoBackup] = themed;
        Index(fake, Rco);
        StockCatalog catalog = RcoStockTests.Catalog(Rco, stock);
        Assert.Equal(ThemeApplier.OriginalImport.OtherFirmware, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOtherFirmware(Rco, theirs));

        var restore = new ThemeApplier(fake, () => FixedNow) { Stock = catalog };
        ApplyResult result = restore.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Equal(stock, fake.Files[RcoDevice]);
        Assert.Equal(stock, fake.Files[RcoBackup]);
        Assert.Empty(restore.NoOriginal);
        Assert.Contains(fake.Files, f => f.Key.Contains("/backup/replaced/", StringComparison.Ordinal) && f.Value.SequenceEqual(themed));
    }

    [Fact]
    public void What_another_firmware_cannot_put_back_stays_and_says_so()
    {
        // The theme's icon has a length no lost icon of the other firmware has: it stays.
        (byte[] other, byte[] stock, _) = RcoStockTests.Firmwares();
        byte[] themed = (byte[])stock.Clone();
        var slots = RcoSvg.Slots(themed);
        (int offset, int length, _) = slots[1];
        byte[] icon = Encoding.ASCII.GetBytes("<svg>" + new string(' ', length - 11) + "</svg>");
        icon.CopyTo(themed, offset);
        var fake = DeviceWithLive((RcoDevice, themed));
        StockCatalog catalog = RcoStockTests.Catalog(Rco, stock);
        // An "other firmware" whose home icon has another length than this one's.
        byte[] longer = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(other).Replace("<title>g/iconid_home</title>", "<title>g/iconid_home</title>  "));
        Assert.Equal(ThemeApplier.OriginalImport.OtherFirmware, new ThemeApplier(fake, () => FixedNow) { Stock = catalog }.ImportOtherFirmware(Rco, longer));

        var restore = new ThemeApplier(fake, () => FixedNow) { Stock = catalog };
        ApplyResult result = restore.RestoreOriginals();

        Assert.Equal(themed, fake.Files[RcoDevice]);
        Assert.Equal(new[] { Rco }, restore.NoOriginal);
        Assert.False(fake.Files.ContainsKey(RcoBackup));
    }

    [Fact]
    public void Only_an_icon_container_is_taken_from_another_firmware()
    {
        byte[] stock = Live("stock");
        var fake = ThemedWithThemedBackup();
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWithSize(Path1, stock) };

        Assert.Equal(ThemeApplier.OriginalImport.NotListed, applier.ImportOtherFirmware(Path1, RcoStockTests.Firmwares().Theirs));
        Assert.DoesNotContain(fake.Files, f => f.Key.Contains("/" + ThemeApplier.OtherFirmwareFolder + "/", StringComparison.Ordinal));
    }

    // ---- originals from the console's spare system copy (#17, #19) -----------

    private sealed class FakeSpare(params (string Logical, byte[] Data)[] files) : ISpareSystem
    {
        private readonly Dictionary<string, byte[]> _files = files.ToDictionary(f => f.Logical, f => f.Data);
        public SpareState State { get; init; } = SpareState.Read;
        public string? Failing { get; init; }
        public int Opened { get; private set; }
        public int Closed { get; private set; }
        public List<string> Reads { get; } = new();

        public SpareState Open(out string? problem) { Opened++; problem = State == SpareState.Unavailable ? "it could not be opened (SPARE rc=-1)" : null; return State; }
        public void Close() => Closed++;
        public long Length(string logical) => _files.TryGetValue(logical, out byte[]? data) ? data.Length : -1;
        public FileBytes Read(string logical)
        {
            Reads.Add(logical);
            return logical == Failing ? throw new InvalidOperationException("connection lost") : FileBytes.Of((byte[])_files[logical].Clone());
        }
    }

    private static readonly Func<IReadOnlyDictionary<string, (string Path, string Firmware)>> NoOthers =
        () => new Dictionary<string, (string, string)>();

    private static (ApplyResult Result, SpareResult Spare, ThemeApplier Applier) RestoreWithSpare(FakeDeviceFiles fake, StockCatalog catalog,
        FakeSpare spare, Func<IReadOnlyDictionary<string, (string Path, string Firmware)>>? others = null, ThemePart parts = ThemePart.All)
    {
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = catalog };
        var (result, found) = SpareOriginals.Restore(applier, catalog, parts, spare, others ?? NoOthers);
        return (result, found, applier);
    }

    [Fact]
    public void Without_any_backup_the_spare_copy_brings_the_original_back()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));   // no backup, no index: another tool's theme
        var spare = new FakeSpare((Path1, stock));

        var (result, found, applier) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), spare);

        Assert.True(result.Success, result.Message);
        Assert.StartsWith("1 original(s) came from the console’s spare system copy. ", result.Message);
        Assert.Equal((SpareState.Read, 1), (found.State, found.Found));
        Assert.Equal(stock, fake.Files[Dev1]);
        Assert.Equal(stock, fake.Files[Backup1]);
        Assert.Empty(applier.NoOriginal);
        Assert.Equal((1, 1), (spare.Opened, spare.Closed));
    }

    // ---- tile icons (issue 25: Game Library, App Library and Media Gallery kept a theme's icons) ---

    private const string GalleryTile = "rnps/NPXS40075/appdb/default/icon0.png";
    private const string ShippedGalleryTile = "/system_ex/rnps/apps/NPXS40075/appdb/default/icon0.png";
    private const string TileBackups = "/data/prospero-themes/backup/original/";
    private static readonly byte[] TileOriginal = PreviewKit.Png(4, 4, 0, 0, 255), TileTheme = PreviewKit.Png(4, 4, 255, 0, 0), TileOlder = PreviewKit.Png(4, 4, 0, 255, 0);

    private static StockCatalog TileCatalog(bool exists = true) => StockCatalog.Parse(
        $$"""{"firmware":"14.42","assets":[{"path":"{{Path1}}","stock_sha256":"{{Sha(Live("stock"))}}"}],"tile_icons":[{"path":"{{StoreTile}}","exists":{{(exists ? "true" : "false")}},"stock_sha256":"{{Sha(TileOriginal)}}"},{"path":"{{GalleryTile}}","exists":{{(exists ? "true" : "false")}},"stock_sha256":"{{Sha(TileOriginal)}}"}]}""");

    // No live copies in /mnt/rnps, a theme in the shipped apps; the Store's backup was made from an earlier theme, the Gallery has none.
    private static FakeDeviceFiles ThemedShippedTiles()
    {
        var fake = DeviceWithLive((Dev1, Live("stock")), (ShippedStoreTile, TileTheme), (ShippedGalleryTile, TileTheme));
        fake.Files[TileBackups + StoreTile] = TileOlder;
        Index(fake, StoreTile);
        return fake;
    }

    [Fact]
    public void Tile_icons_a_theme_left_in_the_shipped_apps_come_back_from_the_spare_copy()
    {
        FakeDeviceFiles fake = ThemedShippedTiles();
        var spare = new FakeSpare((StoreTile, TileOriginal), (GalleryTile, TileOriginal));

        var (result, found, applier) = RestoreWithSpare(fake, TileCatalog(), spare);

        Assert.True(result.Success, result.Message);
        Assert.Equal((SpareState.Read, 2), (found.State, found.Found));
        Assert.Equal(TileOriginal, fake.Files[ShippedStoreTile]);
        Assert.Equal(TileOriginal, fake.Files[ShippedGalleryTile]);
        Assert.Equal(TileOriginal, fake.Files[TileBackups + StoreTile]);
        Assert.Equal(TileOriginal, fake.Files[TileBackups + GalleryTile]);
        Assert.Contains(fake.Files, f => f.Key.Contains("/backup/replaced/", StringComparison.Ordinal) && f.Value.SequenceEqual(TileOlder));
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void A_spare_copy_with_a_themed_tile_icon_is_not_used_and_the_user_is_told()
    {
        FakeDeviceFiles fake = ThemedShippedTiles();
        var spare = new FakeSpare((StoreTile, TileTheme), (GalleryTile, TileTheme));

        var (_, found, applier) = RestoreWithSpare(fake, TileCatalog(), spare);

        Assert.Equal(new[] { StoreTile, GalleryTile }, found.NotFound);
        Assert.Equal(TileOlder, fake.Files[ShippedStoreTile]);   // the backup it has, as before
        Assert.Equal(TileTheme, fake.Files[ShippedGalleryTile]);
        Assert.Equal(2, applier.NoOriginal.Count);
        Assert.Equal(NoOriginalKind.TileIcons, RestoreLimits.Of(applier.NoOriginal));
    }

    [Fact]
    public void A_live_tile_icon_comes_back_from_the_shipped_app_when_its_backup_is_a_themes()
    {
        var fake = DeviceWithLive((Dev1, Live("stock")), (LiveStoreTile, TileTheme), (ShippedStoreTile, TileOriginal));
        fake.Directories.Add("/mnt/rnps/apps/NPXS40047");
        fake.Files[TileBackups + StoreTile] = TileOlder;
        Index(fake, StoreTile);
        var spare = new FakeSpare();

        var (result, _, applier) = RestoreWithSpare(fake, TileCatalog(), spare);

        Assert.True(result.Success, result.Message);
        Assert.Equal(TileOriginal, fake.Files[LiveStoreTile]);
        Assert.Equal(TileOriginal, fake.Files[TileBackups + StoreTile]);
        Assert.Equal(0, spare.Opened);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void An_original_tile_icon_is_not_overwritten_by_a_themes_backup()
    {
        var fake = DeviceWithLive((Dev1, Live("stock")), (ShippedStoreTile, TileOriginal), (ShippedGalleryTile, TileOriginal));
        fake.Files[TileBackups + StoreTile] = TileTheme;
        Index(fake, StoreTile);

        var (result, found, _) = RestoreWithSpare(fake, TileCatalog(), new FakeSpare());

        Assert.True(result.Success, result.Message);
        Assert.Equal(SpareState.NotNeeded, found.State);
        Assert.Equal(TileOriginal, fake.Files[ShippedStoreTile]);
        Assert.Equal(TileOriginal, fake.Files[TileBackups + StoreTile]);
    }

    [Fact]
    public void Without_measured_tile_icons_a_restore_uses_the_backup_as_before()
    {
        FakeDeviceFiles fake = ThemedShippedTiles();
        var spare = new FakeSpare((StoreTile, TileOriginal), (GalleryTile, TileOriginal));

        var (_, found, applier) = RestoreWithSpare(fake, TileCatalog(exists: false), spare);

        Assert.Equal(SpareState.NotNeeded, found.State);
        Assert.Equal(TileOlder, fake.Files[ShippedStoreTile]);
        Assert.Equal(TileTheme, fake.Files[ShippedGalleryTile]);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void Every_catalog_with_measured_tile_icons_knows_their_originals()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog");
        foreach (string file in Directory.GetFiles(folder, "*.json"))
        {
            string json = File.ReadAllText(file);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            string[] present = doc.RootElement.TryGetProperty("tile_icons", out var rows)
                ? rows.EnumerateArray().Where(r => r.GetProperty("exists").GetBoolean()).Select(r => r.GetProperty("path").GetString()!).Order(StringComparer.Ordinal).ToArray()
                : [];
            Assert.Equal(present, StockCatalog.Parse(json).Tiles);
        }
        StockCatalog catalog = StockCatalog.Parse(File.ReadAllText(Path.Combine(folder, "14.42.json")));
        Assert.Equal(FirmwareReport.TileIcons.Order(StringComparer.Ordinal), catalog.Tiles);
        Assert.False(catalog.TryStock(GalleryTile, out _));
        Assert.True(catalog.IsOriginal(GalleryTile, "9c0e9f73e32d03dad0761168a89cccacceff09e655ebdc634e5b6b12bd82d032"));
        Assert.False(catalog.IsOriginal(GalleryTile, Sha(TileTheme)));
        // Sony's older Live TV icon, on untouched 13.00 and 13.20 consoles.
        Assert.True(catalog.IsOriginal("rnps/NPXS40016/appdb/NPXS40305/icon0.png", "d5fb25466d43aaafa53db23a802e5766c84aba0a97d45882c22f6b75c51c929b"));
    }

    [Theory]
    [InlineData("rnps/NPXS40071/appdb/NPXS40139/icon0.png", "rnps/apps/NPXS40071/appdb/NPXS40139/icon0.png")]
    [InlineData("vsh_asset/bgm_home.at9", "vsh_asset/bgm_home.at9")]
    public void A_copy_of_system_ex_has_the_tile_icons_under_rnps_apps(string logical, string path) =>
        Assert.Equal(path, AssetRoots.InSystemEx(logical));

    [Fact]
    public void The_spare_copy_is_not_opened_when_the_backups_have_everything()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));
        fake.Files[Backup1] = stock;
        Index(fake, Path1);
        var spare = new FakeSpare((Path1, stock));

        var (result, found, _) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), spare);

        Assert.True(result.Success, result.Message);
        Assert.Equal(SpareState.NotNeeded, found.State);
        Assert.Equal(0, spare.Opened);
        Assert.Equal(stock, fake.Files[Dev1]);
    }

    [Fact]
    public void An_untouched_console_has_nothing_to_restore_and_that_is_fine()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, stock));

        var (result, _, _) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), new FakeSpare());

        Assert.True(result.Success);
        Assert.Contains("originals already", result.Message);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void A_themed_spare_copy_changes_nothing()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));

        var (result, found, applier) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), new FakeSpare((Path1, Zst("other"))));

        Assert.False(result.Success);
        // The notice (copyright, own backup from USB, guide) names it.
        Assert.Equal(new[] { Path1 }, applier.NoOriginal);
        Assert.Equal((NoOriginalNotice.NotFound, RestoreLimits.Of(Path1)),
            RestoreLimits.AfterRestoreNotice(found.State, RestoreLimits.Of(found.Missing), RestoreLimits.Of(applier.NoOriginal)));
        Assert.Contains("has no originals either", result.Message);
        Assert.Equal(new[] { Path1 }, found.Missing);
        Assert.Equal(Zst("theme"), fake.Files[Dev1]);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void An_older_helper_leads_to_a_restart_and_the_rest_is_restored()
    {
        byte[] stock = Live("stock");
        var fake = ThemedWithThemedBackup();
        var spare = new FakeSpare((Path1, stock)) { State = SpareState.RestartNeeded };

        var (_, found, applier) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), spare);

        Assert.Equal(SpareState.RestartNeeded, found.State);
        Assert.Equal(new[] { Path1 }, applier.NoOriginal);
        Assert.Empty(spare.Reads);
        Assert.Equal(1, spare.Closed);
    }

    [Fact]
    public void A_read_that_fails_is_reported_and_the_copy_is_closed()
    {
        byte[] stock = Live("stock");
        var fake = ThemedWithThemedBackup();
        var spare = new FakeSpare((Path1, stock)) { Failing = Path1 };

        var (result, _, _) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), spare);

        Assert.Contains("connection lost", result.Message);
        Assert.Equal(1, spare.Closed);
        Assert.Equal(Zst("theme"), fake.Files[Dev1]);
    }

    [Fact]
    public void Only_the_chosen_parts_are_looked_for()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));
        var spare = new FakeSpare((Path1, stock));

        var (_, found, _) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), spare, parts: ThemePart.Tiles);

        Assert.Equal(SpareState.NotNeeded, found.State);
        Assert.Equal(0, spare.Opened);
    }

    [Fact]
    public void Without_a_catalog_the_spare_copy_is_not_trusted()
    {
        var spare = new FakeSpare((Path1, Live("stock")));
        var (result, found, _) = RestoreWithSpare(DeviceWithLive((Dev1, Zst("theme"))), StockCatalog.Empty, spare);

        Assert.Equal(SpareState.NoCatalog, found.State);
        Assert.Contains("firmware report", result.Message);
        Assert.Equal(0, spare.Opened);
    }

    // ---- a firmware without a catalog: what the ones next to it have in common -----------

    // Two catalogs that agree on the first file, differ on the second and both have a container.
    private static StockCatalog AssumedCatalog(byte[] stock)
    {
        static string Json(byte[] first, byte[] second) => $$"""
            {"assets":[{"path":"{{Path1}}","stock_bytes":{{first.Length}},"stock_sha256":"{{Sha(first)}}"},
                       {"path":"{{Path2}}","stock_bytes":{{second.Length}},"stock_sha256":"{{Sha(second)}}"}],
             "icon_container":{"path":"{{Rco}}","stock_bytes":5,"stock_sha256":"{{Sha(first)}}","icons":3} }
            """;
        return StockCatalog.Assume(StockCatalog.Parse(Json(stock, Live("older"))), StockCatalog.Parse(Json(stock, Live("newer"))));
    }

    [Fact]
    public void An_assumed_catalog_has_what_both_neighbours_agree_on_but_no_container()
    {
        StockCatalog assumed = AssumedCatalog(Live("stock"));
        Assert.True(assumed.Assumed);
        Assert.Equal([Path1], assumed.Paths);
        StockCatalog one = CatalogWithSize(Path1, Live("stock"));
        Assert.Equal(one.Paths, StockCatalog.Assume(null, one).Paths);
        Assert.Equal(one.Paths, StockCatalog.Assume(one, null).Paths);
        Assert.Equal(0, StockCatalog.Assume(null, null).Count);
        Assert.False(StockCatalog.Assume(StockCatalog.Empty, StockCatalog.Empty).Assumed);
    }

    [Theory]
    [InlineData("4.50", null, "9.60")]
    [InlineData("14.20", "14.10", "14.22")]
    [InlineData("15.00", "14.42", null)]
    [InlineData("9.60", null, "10.00")]
    [InlineData("nonsense", null, null)]
    public void The_neighbours_are_the_catalogs_next_to_a_firmware(string firmware, string? below, string? above) =>
        Assert.Equal((below, above), StockCatalog.Neighbours(firmware, ["14.42", "9.60", "10.00", "14.10", "14.22", "readme"]));

    [Fact]
    public void The_bundled_catalogs_say_what_a_firmware_between_them_has()
    {
        static StockCatalog Read(string name) => StockCatalog.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog", name + ".json")));
        Assert.Equal(Read("14.10").Count - 1, StockCatalog.Assume(Read("14.10"), Read("14.22")).Count);   // all but the icon container
        Assert.Equal(Read("9.60").Count - 1, StockCatalog.Assume(null, Read("9.60")).Count);
        Assert.NotEmpty(StockCatalog.Assume(null, Read("10.00")).Tiles);
    }

    [Fact]
    public void Without_a_catalog_the_spare_copy_brings_back_an_original_other_firmware_share()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));
        var (result, found, applier) = RestoreWithSpare(fake, AssumedCatalog(stock), new FakeSpare((Path1, stock)));

        Assert.True(result.Success, result.Message);
        Assert.Equal((SpareState.Read, 1), (found.State, found.Found));
        Assert.Equal(stock, fake.Files[Dev1]);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void Without_a_catalog_a_file_that_differs_is_not_called_a_themes()
    {
        // It may be this firmware's own. The spare copy has nothing known either: the report is what helps.
        var fake = DeviceWithLive((Dev1, Live("this firmware's own")));
        var (result, found, applier) = RestoreWithSpare(fake, AssumedCatalog(Live("stock")), new FakeSpare((Path1, Live("this firmware's own"))));
        Assert.Equal(SpareState.NoCatalog, found.State);
        Assert.Contains("firmware report", result.Message);
        Assert.Empty(applier.NoOriginal);
        Assert.Equal(Live("this firmware's own"), fake.Files[Dev1]);

        // An apply backs it up and a restore puts it back, as on any firmware nobody knows.
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = AssumedCatalog(Live("stock")) }.Apply(SingleTargetPack()).Success);
        Assert.Equal(Live("this firmware's own"), fake.Files[Backup1]);
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = AssumedCatalog(Live("stock")) }.RestoreOriginals().Success);
        Assert.Equal(Live("this firmware's own"), fake.Files[Dev1]);
    }

    [Fact]
    public void Without_a_catalog_the_app_s_own_file_without_a_backup_is_missing_its_original()
    {
        var fake = DeviceWithLive((Dev1, Live("own")));
        Assert.True(Applier(fake).Apply(SingleTargetPack()).Success);
        fake.Files.Remove(Backup1);
        var (_, found, applier) = RestoreWithSpare(fake, AssumedCatalog(Live("stock")), new FakeSpare());
        Assert.Equal(SpareState.Read, found.State);
        Assert.Equal([Path1], found.NotFound);
        Assert.Equal([Path1], applier.NoOriginal);
    }

    // A firmware newer than every catalog.
    private static StockCatalog NewerCatalog(byte[] stock) => StockCatalog.Assume(CatalogWithSize(Path1, stock), null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_an_update_to_a_firmware_nobody_knows_its_own_file_is_the_original(bool apply)
    {
        // The backup is the old firmware's, which the assumed catalog expects; the update brought another file.
        byte[] old = Live("old"), own = Live("new firmware");
        var fake = DeviceWithLive((Dev1, old));
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWithSize(Path1, old) }.Apply(SingleTargetPack()).Success);
        fake.Files[Dev1] = own;

        ThemeApplier Now() => new(fake, () => FixedNow) { Stock = NewerCatalog(old) };
        if (apply) Assert.True(Now().Apply(SingleTargetPack()).Success);
        Assert.True(Now().RestoreOriginals().Success);
        Assert.Equal(own, fake.Files[Dev1]);
        Assert.Equal(own, fake.Files[Backup1]);
    }

    [Fact]
    public void On_a_firmware_newer_than_every_catalog_the_spare_copy_only_replaces_a_themes_file()
    {
        byte[] old = Live("old"), own = Live("new firmware");
        // The console's own file, never themed: the spare copy has the firmware from before the update.
        var fake = DeviceWithLive((Dev1, own));
        var (_, found, _) = RestoreWithSpare(fake, NewerCatalog(old), new FakeSpare((Path1, old)));
        Assert.Equal(SpareState.NoCatalog, found.State);
        Assert.Equal(own, fake.Files[Dev1]);
        Assert.False(fake.Files.ContainsKey(Backup1));

        // Themed, with this firmware's own file as the backup: that one goes back.
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = NewerCatalog(old) }.Apply(SingleTargetPack()).Success);
        RestoreWithSpare(fake, NewerCatalog(old), new FakeSpare((Path1, old)));
        Assert.Equal(own, fake.Files[Dev1]);

        // Themed and the backup gone: the older firmware's file is the best there is.
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = NewerCatalog(old) }.Apply(SingleTargetPack()).Success);
        fake.Files.Remove(Backup1);
        RestoreWithSpare(fake, NewerCatalog(old), new FakeSpare((Path1, old)));
        Assert.Equal(old, fake.Files[Dev1]);
    }

    [Fact]
    public void A_theme_that_brings_the_expected_file_proves_nothing()
    {
        byte[] own = Live("own"), expected = Zst("expected");
        var fake = DeviceWithLive((Dev1, own));
        ThemeApplier Now() => new(fake, () => FixedNow) { Stock = NewerCatalog(expected) };
        Assert.True(Now().Apply(MakePack(null, (Path1, expected))).Success);
        Assert.True(Now().RestoreOriginals().Success);
        Assert.Equal(own, fake.Files[Dev1]);
        Assert.Equal(own, fake.Files[Backup1]);
    }

    [Fact]
    public void Once_the_console_shows_the_expected_original_an_assumed_catalog_counts_for_that_file()
    {
        // The backup was made from a theme's file, and the console shows the original again: the backup is put right.
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, stock), (Backup1, Zst("theme")));
        Index(fake, Path1);
        Assert.True(new ThemeApplier(fake, () => FixedNow) { Stock = AssumedCatalog(stock) }.RestoreOriginals().Success);
        Assert.Equal(stock, fake.Files[Dev1]);
        Assert.Equal(stock, fake.Files[Backup1]);
    }

    [Fact]
    public void The_spare_copys_icon_container_of_another_firmware_puts_the_icons_back()
    {
        (byte[] theirs, byte[] stock, byte[] themed) = RcoStockTests.Firmwares();
        var fake = DeviceWithLive((RcoDevice, themed));

        var (result, found, applier) = RestoreWithSpare(fake, RcoStockTests.Catalog(Rco, stock), new FakeSpare((Rco, theirs)),
            () => new Dictionary<string, (string, string)> { [Sha(theirs)] = (Rco, "13.20") });

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, found.Found);
        Assert.Equal(stock, fake.Files[RcoDevice]);
        Assert.Empty(applier.NoOriginal);
    }

    // A small BC7 texture: only its header is compared with the console's.
    private static byte[] PlainDds(byte fill, int width = 3840)
    {
        var dds = new byte[400];
        Array.Fill(dds, fill);
        "DDS "u8.CopyTo(dds);
        BitConverter.GetBytes(2160).CopyTo(dds, 12);
        BitConverter.GetBytes(width).CopyTo(dds, 16);
        "DX10"u8.CopyTo(dds.AsSpan(84));
        BitConverter.GetBytes(98).CopyTo(dds, 128);
        return dds;
    }

    private const string PlainHub = "vsh_asset/bg_hub_default.dds", PackedHub = PlainHub + ".zst";

    // A catalog with one background and what it says about the picture.
    private static StockCatalog TextureCatalog(string logical, byte[] stock, string format = "BC7_UNORM", long bytes = 400) => StockCatalog.Parse(
        $$"""{"firmware":"13.00","assets":[{"path":"{{logical}}","stock_bytes":{{stock.Length}},"stock_content_bytes":{{bytes}},"width":3840,"height":2160,"format":"{{format}}","stock_sha256":"{{Sha(stock)}}"}]}""");

    [Theory]
    [InlineData(true)]    // 13.x with 12.x in the spare copy
    [InlineData(false)]   // 12.x with 13.x in the spare copy
    public void Backgrounds_come_back_across_the_firmware_that_compressed_them(bool consolePacked)
    {
        string mine = consolePacked ? PackedHub : PlainHub, theirs = consolePacked ? PlainHub : PackedHub;
        byte[] InFormat(byte[] dds, string path) => path.EndsWith(".zst", StringComparison.Ordinal) ? Zstd.Store(dds) : dds;
        byte[] stock = InFormat(PlainDds(1), mine), theme = InFormat(PlainDds(2), mine), other = InFormat(PlainDds(3), theirs);
        var fake = DeviceWithLive(("/system_ex/" + mine, theme));
        StockCatalog catalog = TextureCatalog(mine, stock);
        Func<IReadOnlyDictionary<string, (string, string)>> known = () => new Dictionary<string, (string, string)> { [Sha(other)] = (theirs, "12.40") };

        var (result, found, applier) = RestoreWithSpare(fake, catalog, new FakeSpare((theirs, other)), known);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, found.Found);
        Assert.Contains("1 background(s) came back from another firmware's originals", result.Message);
        Assert.Equal(InFormat(PlainDds(3), mine), fake.Files["/system_ex/" + mine]);
        Assert.Empty(applier.NoOriginal);

        // Again: it already shows, so the spare copy is not needed and nothing is written.
        var spare = new FakeSpare((theirs, other));
        var (again, second, after) = RestoreWithSpare(fake, catalog, spare, known);
        Assert.True(again.Success, again.Message);
        Assert.Equal((SpareState.NotNeeded, 0), (second.State, spare.Opened));
        Assert.Empty(after.NoOriginal);

        // A theme over it, then this firmware's own original turns up: that one wins.
        fake.Files["/system_ex/" + mine] = theme;
        var (own, _, _) = RestoreWithSpare(fake, catalog, new FakeSpare((mine, stock)), known);
        Assert.True(own.Success, own.Message);
        Assert.Equal(stock, fake.Files["/system_ex/" + mine]);
    }

    [Fact]
    public void Another_firmwares_background_of_another_size_is_not_taken()
    {
        byte[] stock = Zstd.Store(PlainDds(1)), theme = Zstd.Store(PlainDds(2)), unknown = PlainDds(4);
        byte[] longer = [.. PlainDds(3), 0, 0];
        var fake = DeviceWithLive(("/system_ex/" + PackedHub, theme));
        foreach (byte[] candidate in new[] { longer, unknown })
        {
            var (result, found, _) = RestoreWithSpare(fake, TextureCatalog(PackedHub, stock), new FakeSpare((PlainHub, candidate)),
                () => new Dictionary<string, (string, string)> { [Sha(longer)] = (PlainHub, "12.40") });
            Assert.False(result.Success);
            Assert.Equal(0, found.Found);
            Assert.Equal(theme, fake.Files["/system_ex/" + PackedHub]);
        }
    }

    private static Func<IReadOnlyDictionary<string, (string, string)>> Known(string path, byte[] file) =>
        () => new Dictionary<string, (string, string)> { [Sha(file)] = (path, "12.40") };

    [Theory]
    [InlineData("DXT1", 400)]        // the same bytes in another format (Library_BG_blue_Low_Angle_001)
    [InlineData("BC7_UNORM", 300)]   // with mipmaps this firmware's file does not have (bg_NPXS40053)
    [InlineData("BC7_UNORM", 0)]     // the catalog does not say
    public void The_catalog_decides_whether_another_firmwares_background_fits_not_the_theme(string format, long bytes)
    {
        byte[] stock = Zstd.Store(PlainDds(1)), theme = Zstd.Store(PlainDds(2)), other = PlainDds(3);
        var fake = DeviceWithLive(("/system_ex/" + PackedHub, theme));

        var (_, found, _) = RestoreWithSpare(fake, TextureCatalog(PackedHub, stock, format, bytes), new FakeSpare((PlainHub, other)), Known(PlainHub, other));

        Assert.Equal(new[] { PackedHub }, found.NotFound);
        Assert.Equal(theme, fake.Files["/system_ex/" + PackedHub]);
    }

    [Fact]
    public void A_smaller_theme_does_not_keep_the_right_background_out()
    {
        byte[] stock = Zstd.Store(PlainDds(1)), theme = Zstd.Store(PlainDds(2, width: 1920)[..300]), other = PlainDds(3);
        var fake = DeviceWithLive(("/system_ex/" + PackedHub, theme));

        var (result, _, _) = RestoreWithSpare(fake, TextureCatalog(PackedHub, stock), new FakeSpare((PlainHub, other)), Known(PlainHub, other));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Zstd.Store(other), fake.Files["/system_ex/" + PackedHub]);
    }

    [Fact]
    public void A_background_of_another_firmware_is_not_put_over_a_firmware_no_catalog_knows()
    {
        byte[] stock = Zstd.Store(PlainDds(1)), theme = Zstd.Store(PlainDds(2)), other = PlainDds(3), next = Zstd.Store(PlainDds(5));
        var fake = DeviceWithLive(("/system_ex/" + PackedHub, theme));
        RestoreWithSpare(fake, TextureCatalog(PackedHub, stock), new FakeSpare((PlainHub, other)), Known(PlainHub, other));

        fake.Files["/system_ex/" + PackedHub] = next;   // a system update wrote its own file
        RestoreWithSpare(fake, StockCatalog.Empty, new FakeSpare());

        Assert.Equal(next, fake.Files["/system_ex/" + PackedHub]);
    }

    [Fact]
    public void A_damaged_copy_of_another_firmwares_background_is_not_written_but_fetched_again()
    {
        byte[] stock = Zstd.Store(PlainDds(1)), theme = Zstd.Store(PlainDds(2)), other = PlainDds(3);
        var fake = DeviceWithLive(("/system_ex/" + PackedHub, theme));
        StockCatalog catalog = TextureCatalog(PackedHub, stock);
        RestoreWithSpare(fake, catalog, new FakeSpare((PlainHub, other)), Known(PlainHub, other));
        string kept = fake.Files.Keys.Single(k => k.EndsWith(".p5stock", StringComparison.Ordinal));
        fake.Files[kept][200] ^= 1;
        fake.Files["/system_ex/" + PackedHub] = theme;

        var (_, _, applier) = RestoreWithSpare(fake, catalog, new FakeSpare());
        Assert.Equal(theme, fake.Files["/system_ex/" + PackedHub]);
        Assert.Equal(new[] { PackedHub }, applier.NoOriginal);

        RestoreWithSpare(fake, catalog, new FakeSpare((PlainHub, other)), Known(PlainHub, other));
        Assert.Equal(Zstd.Store(other), fake.Files["/system_ex/" + PackedHub]);
    }

    [Fact]
    public void Files_found_nowhere_are_told_also_when_others_came_back()
    {
        const string Second = "vsh_asset/bgm_home.at9";
        byte[] stock = Live("stock"), music = Encoding.UTF8.GetBytes("music");
        var fake = DeviceWithLive((Dev1, Zst("theme")), ("/system_ex/" + Second, Encoding.UTF8.GetBytes("other tool's music")));
        StockCatalog catalog = StockCatalog.Parse(
            $$"""{"firmware":"13.00","assets":[{"path":"{{Path1}}","stock_bytes":{{stock.Length}},"stock_sha256":"{{Sha(stock)}}"},{"path":"{{Second}}","stock_bytes":{{music.Length}},"stock_sha256":"{{Sha(music)}}"}]}""");

        var (result, found, applier) = RestoreWithSpare(fake, catalog, new FakeSpare((Path1, stock)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(stock, fake.Files[Dev1]);
        Assert.Equal(new[] { Second }, found.NotFound);
        Assert.Equal(new[] { Second }, applier.NoOriginal);
        Assert.Contains("no original found", result.Message);
    }

    [Fact]
    public void Without_backups_a_read_that_fails_does_not_claim_there_are_no_originals()
    {
        byte[] stock = Live("stock");
        var fake = DeviceWithLive((Dev1, Zst("theme")));

        var (result, _, _) = RestoreWithSpare(fake, CatalogWithSize(Path1, stock), new FakeSpare((Path1, stock)) { Failing = Path1 });

        Assert.False(result.Success);
        Assert.Contains("connection lost", result.Message);
        Assert.DoesNotContain("no originals either", result.Message);
    }

    [Fact]
    public void The_bundled_catalogs_say_which_backgrounds_survive_the_step_to_13()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog");
        StockCatalog thirteen = StockCatalog.Parse(File.ReadAllText(Path.Combine(folder, "13.00.json")));
        byte[] Dds(int bytes, int dxgi)
        {
            byte[] dds = new byte[bytes];
            PlainDds(0)[..148].CopyTo(dds, 0);
            BitConverter.GetBytes(dxgi).CopyTo(dds, 128);
            return dds;
        }

        Assert.True(thirteen.FitsTexture(PackedHub, Dds(8294548, 98)));
        Assert.True(thirteen.FitsTexture("vsh_asset/bg_NPXS40037.dds.zst", Dds(8294548, 98)));
        Assert.False(thirteen.FitsTexture(PackedHub, Dds(8294548, 71)));
        Assert.False(thirteen.FitsTexture("vsh_asset/bg_NPXS40053.dds.zst", Dds(11060772, 98)));
        Assert.False(thirteen.FitsTexture("vsh_asset/bg_image_load_error.dds.zst", Dds(8294548, 99)));
    }

    [Fact]
    public void The_bundled_catalogs_know_the_backgrounds_of_both_formats()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog");
        var known = StockCatalog.Originals(Directory.GetFiles(folder, "*.json").Select(File.ReadAllText).ToList());

        Assert.Contains(known.Values, v => v.Path == PlainHub);
        Assert.Contains(known.Values, v => v.Path == PackedHub);
        Assert.Contains(known.Values, v => v.Path == Rco);
        Assert.DoesNotContain(known.Values, v => v.Path.EndsWith(".at9", StringComparison.Ordinal));
    }

    // ---- backups that look like a theme's (no catalog) ------------------------

    private const string Rco = "vsh_asset/Sce.PlayStation.PUI_UI3.rco";
    private const string RcoDevice = "/system_ex/" + Rco;
    private const string RcoBackup = "/data/prospero-themes/backup/original/" + Rco;
    private const string TileA = "vsh_asset/bg_NPXS40037.dds.zst", TileB = "vsh_asset/bg_NPXS40047.dds.zst";

    private static void Index(FakeDeviceFiles fake, params string[] logicals) =>
        fake.Files["/data/prospero-themes/backup/index.txt"] = Encoding.UTF8.GetBytes(string.Join("\n", logicals) + "\n");

    [Fact]
    public void An_icon_container_backup_without_the_theme_icons_titles_is_never_put_back()
    {
        byte[] themed = StockLookTests.Container([]);
        var fake = DeviceWithLive((RcoDevice, StockLookTests.Container(["utility/iconid_extra"])));
        fake.Files[RcoBackup] = themed;
        Index(fake, Rco);

        ThemeApplier applier = Applier(fake);
        ApplyResult result = applier.RestoreOriginals();

        Assert.Equal(StockLookTests.Container(["utility/iconid_extra"]), fake.Files[RcoDevice]);
        Assert.Equal(new[] { Rco }, applier.NoOriginal);
        Assert.StartsWith("Icons and sounds stay as they are: no original found. ", result.Message);
        Assert.False(fake.Files.ContainsKey("/data/prospero-themes/backup/originals.txt")
            && Encoding.UTF8.GetString(fake.Files["/data/prospero-themes/backup/originals.txt"]).Contains(Sha(themed)));
    }

    [Fact]
    public void A_stock_looking_icon_container_backup_is_put_back()
    {
        byte[] stock = StockLookTests.StockContainer();
        var fake = DeviceWithLive((RcoDevice, StockLookTests.Container([])));
        fake.Files[RcoBackup] = stock;
        Index(fake, Rco);

        ThemeApplier applier = Applier(fake);
        Assert.True(applier.RestoreOriginals().Success);

        Assert.Equal(stock, fake.Files[RcoDevice]);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void Tile_background_backups_with_one_picture_are_never_put_back()
    {
        byte[] theme = Frame(1000, "other-tool");
        var fake = DeviceWithLive(("/system_ex/" + TileA, Frame(1000, "live-a")), ("/system_ex/" + TileB, Frame(1000, "live-b")));
        fake.Files["/data/prospero-themes/backup/original/" + TileA] = theme;
        fake.Files["/data/prospero-themes/backup/original/" + TileB] = theme;
        Index(fake, TileA, TileB);

        ThemeApplier applier = Applier(fake);
        ApplyResult result = applier.RestoreOriginals();

        Assert.Equal(Frame(1000, "live-a"), fake.Files["/system_ex/" + TileA]);
        Assert.Equal(new[] { TileA, TileB }, applier.NoOriginal.OrderBy(p => p, StringComparer.Ordinal));
        // Two tiles are one kind: the result names backgrounds once and no path.
        Assert.StartsWith("Backgrounds stay as they are: no original found. ", result.Message);
        Assert.DoesNotContain("bg_NPXS", result.Message);
    }

    [Fact]
    public void A_first_apply_on_another_tools_theme_does_not_name_the_files_in_its_result()
    {
        byte[] theme = Frame(1000, "other-tool");
        var fake = DeviceWithLive(("/system_ex/" + TileA, theme), ("/system_ex/" + TileB, theme));

        ThemeApplier applier = Applier(fake);
        ApplyResult result = applier.Apply(MakePack(null, (TileA, Frame(1000, "ours"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(NoOriginalKind.Backgrounds, RestoreLimits.Of(applier.NoOriginal));
        Assert.DoesNotContain(TileA, result.Message);
        Assert.DoesNotContain("another tool", result.Message);
    }

    [Fact]
    public void A_first_apply_keeps_no_backup_of_tile_backgrounds_another_tool_gave_one_picture()
    {
        byte[] theme = Frame(1000, "other-tool");
        var fake = DeviceWithLive(("/system_ex/" + TileA, theme), ("/system_ex/" + TileB, theme));

        ThemeApplier applier = Applier(fake);
        ApplyResult result = applier.Apply(MakePack(null, (TileA, Frame(1000, "ours"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Frame(1000, "ours"), fake.Files["/system_ex/" + TileA]);
        Assert.False(fake.Files.ContainsKey("/data/prospero-themes/backup/original/" + TileA));
        Assert.Equal(new[] { TileA }, applier.NoOriginal);
    }

    [Fact]
    public void A_main_background_backup_with_the_tiles_picture_is_never_put_back()
    {
        byte[] theme = Frame(1000, "other-tool");
        var fake = DeviceWithLive(("/system_ex/" + AssetRoots.HubBackground, Frame(1000, "live-hub")));
        foreach (string logical in new[] { AssetRoots.HubBackground, TileA, TileB })
            fake.Files["/data/prospero-themes/backup/original/" + logical] = theme;
        Index(fake, AssetRoots.HubBackground);

        ThemeApplier applier = Applier(fake);
        applier.RestoreOriginals();

        Assert.Equal(Frame(1000, "live-hub"), fake.Files["/system_ex/" + AssetRoots.HubBackground]);
        Assert.Equal(new[] { AssetRoots.HubBackground }, applier.NoOriginal);
    }

    [Fact]
    public void A_main_background_backup_like_one_single_tile_is_put_back()
    {
        byte[] picture = Frame(1000, "picture");
        var fake = DeviceWithLive(("/system_ex/" + AssetRoots.HubBackground, Frame(1000, "live-hub")));
        fake.Files["/data/prospero-themes/backup/original/" + AssetRoots.HubBackground] = picture;
        fake.Files["/data/prospero-themes/backup/original/" + TileA] = picture;
        Index(fake, AssetRoots.HubBackground);

        ThemeApplier applier = Applier(fake);
        applier.RestoreOriginals();

        Assert.Equal(picture, fake.Files["/system_ex/" + AssetRoots.HubBackground]);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void A_first_apply_keeps_no_backup_of_a_main_background_with_the_tiles_picture()
    {
        byte[] theme = Frame(1000, "other-tool");
        var fake = DeviceWithLive(("/system_ex/" + AssetRoots.HubBackground, theme), ("/system_ex/" + TileA, theme), ("/system_ex/" + TileB, theme));

        ThemeApplier applier = Applier(fake);
        ApplyResult result = applier.Apply(MakePack(null, (AssetRoots.HubBackground, Frame(1000, "ours"))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(Frame(1000, "ours"), fake.Files["/system_ex/" + AssetRoots.HubBackground]);
        Assert.False(fake.Files.ContainsKey("/data/prospero-themes/backup/original/" + AssetRoots.HubBackground));
        Assert.Contains(AssetRoots.HubBackground, applier.NoOriginal);
    }

    [Fact]
    public void A_catalog_hash_wins_over_the_look()
    {
        byte[] themed = StockLookTests.Container([]);
        var fake = DeviceWithLive((RcoDevice, StockLookTests.StockContainer()));
        fake.Files[RcoBackup] = themed;
        Index(fake, Rco);

        // A catalog that (wrongly or not) lists this container as the stock one: it decides, not the titles.
        var applier = new ThemeApplier(fake, () => FixedNow) { Stock = CatalogWith(Rco, themed) };
        Assert.True(applier.RestoreOriginals().Success);

        Assert.Equal(themed, fake.Files[RcoDevice]);
        Assert.Empty(applier.NoOriginal);
    }

    [Fact]
    public void A_tile_icon_without_a_backup_comes_back_from_the_shipped_app()
    {
        // 13.00: the tile icons live in /mnt/rnps/apps, the firmware keeps its own copy in /system_ex/rnps/apps.
        byte[] stock = PreviewKit.Png(4, 4, 0, 0, 255), theme = PreviewKit.Png(4, 4, 255, 0, 0);
        var fake = DeviceWithLive((LiveStoreTile, stock), (ShippedStoreTile, stock));
        fake.Directories.Add("/mnt/rnps/apps/NPXS40047");
        Assert.True(Applier(fake).Apply(MakePack(null, (StoreTile, theme))).Success);
        foreach (string path in fake.Files.Keys.Where(k => k.StartsWith("/data/prospero-themes/backup/original/", StringComparison.Ordinal)).ToList())
            fake.Files.Remove(path);

        ApplyResult result = Applier(fake).RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Equal(stock, fake.Files[LiveStoreTile]);
        Assert.Equal(stock, fake.Files["/data/prospero-themes/backup/original/" + StoreTile]);
        Assert.DoesNotContain("no original", result.Message);
    }

    [Fact]
    public void A_tile_icon_applied_again_without_its_backup_backs_up_the_shipped_copy()
    {
        byte[] stock = PreviewKit.Png(4, 4, 0, 0, 255), theme = PreviewKit.Png(4, 4, 255, 0, 0), other = PreviewKit.Png(4, 4, 0, 255, 0);
        var fake = DeviceWithLive((LiveStoreTile, stock), (ShippedStoreTile, stock));
        fake.Directories.Add("/mnt/rnps/apps/NPXS40047");
        Assert.True(Applier(fake).Apply(MakePack(null, (StoreTile, theme))).Success);
        fake.Files.Remove("/data/prospero-themes/backup/original/" + StoreTile);

        ThemeApplier again = Applier(fake);
        Assert.True(again.Apply(MakePack(null, (StoreTile, other))).Success);

        Assert.Empty(again.NoOriginal);
        Assert.Equal(stock, fake.Files["/data/prospero-themes/backup/original/" + StoreTile]);
    }

    [Theory]
    [InlineData("13.000.012", "13.00")]
    [InlineData("9.600.004", "9.60")]
    [InlineData("13.600.007", "13.60")]
    [InlineData("13.00", null)]
    [InlineData(null, null)]
    public void The_catalog_of_a_firmware_is_named_like_theme_pack_names_it(string? version, string? name) =>
        Assert.Equal(name, StockCatalog.FirmwareName(version));

    [Fact]
    public void The_stock_catalog_knows_the_assets_and_the_icon_container()
    {
        string json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog", "13.00.json"));
        StockCatalog catalog = StockCatalog.Parse(json);
        Assert.True(catalog.TryStock("vsh_asset/bgm_home.at9", out _));
        Assert.True(catalog.TryStock("vsh_asset/Sce.PlayStation.PUI_UI3.rco", out string rco));
        Assert.StartsWith("6050861c", rco);
        Assert.Equal(0, StockCatalog.Parse("not json").Count);
    }

    [Theory]
    [InlineData("/system_ex/vsh_asset/bgm_home.at9", "vsh_asset/bgm_home.at9")]
    [InlineData("/mnt/rnps/apps/NPXS40047/appdb/default/icon0.png", "rnps/NPXS40047/appdb/default/icon0.png")]
    [InlineData("/system_ex/rnps/apps/NPXS40047/appdb/default/icon0.png", "rnps/NPXS40047/appdb/default/icon0.png")]
    [InlineData("/user/app/PPSA01650/sce_sys/pic0.dds", "userapp/PPSA01650/sce_sys/pic0.dds")]
    [InlineData("/system_ex/vsh_asset/../x", null)]
    [InlineData("/data/prospero-themes/state.json", null)]
    public void TryLogical_is_the_inverse_of_TryResolve(string device, string? logical)
    {
        Assert.Equal(logical is not null, AssetRoots.TryLogical(device, out string found));
        if (logical is not null) Assert.Equal(logical, found);
    }

    // ---- titles whose backup was made from a theme's file (issue 27) ---------------------

    private static string Mounted(string tid) => $"/user/app/{tid}/sce_sys/pic0.dds";
    private static string MountedBackup(string tid) => $"/data/prospero-themes/backup/original/userapp/{tid}/sce_sys/pic0.dds";

    /// <summary>
    /// Two games ShadowMount registered (each picture is there twice) and two installed from a package, all showing one theme's picture.
    /// </summary>
    private static FakeDeviceFiles ThemedTitles(out byte[] theme)
    {
        theme = BackgroundKit.Dds(128, 64, 10, 20, 30);
        var fake = new FakeDeviceFiles();
        for (int i = 1; i <= 2; i++)
        {
            fake.Files[Mounted($"PPSA0000{i}")] = theme;
            fake.Files[TitleFile($"PPSA0000{i}")] = BackgroundKit.Dds(128, 64, (byte)(50 * i), 8, 8);
            fake.Files[TitleFile($"PPSA0001{i}")] = theme;
        }
        return fake;
    }

    private static void BackUpAsTheyAre(FakeDeviceFiles fake)
    {
        string[] mounted = ["PPSA00001", "PPSA00002"], packages = ["PPSA00011", "PPSA00012"];
        foreach (string tid in mounted) fake.Files[MountedBackup(tid)] = fake.Files[Mounted(tid)];
        foreach (string tid in packages) fake.Files[TitleBackup(tid)] = fake.Files[TitleFile(tid)];
        fake.Files["/data/prospero-themes/backup/index.txt"] = Encoding.UTF8.GetBytes(string.Join('\n',
            mounted.Select(t => $"userapp/{t}/sce_sys/pic0.dds").Concat(packages.Select(t => $"appmeta/{t}/pic0.dds"))) + "\n");
    }

    [Fact]
    public void Restore_takes_a_titles_background_from_its_second_copy_when_the_backup_is_a_themes_picture()
    {
        FakeDeviceFiles fake = ThemedTitles(out byte[] theme);
        BackUpAsTheyAre(fake);
        var applier = new ThemeApplier(fake, () => FixedNow);

        ApplyResult result = applier.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        foreach (string tid in new[] { "PPSA00001", "PPSA00002" })
        {
            Assert.Equal(fake.Files[TitleFile(tid)], fake.Files[Mounted(tid)]);
            Assert.Equal(fake.Files[TitleFile(tid)], fake.Files[MountedBackup(tid)]);
        }
        // A title from a package has no second copy: it stays, and the app says so.
        Assert.Equal(theme, fake.Files[TitleFile("PPSA00011")]);
        Assert.Equal(new[] { "appmeta/PPSA00011/pic0.dds", "appmeta/PPSA00012/pic0.dds" }, applier.NoOriginal.OrderBy(p => p, StringComparer.Ordinal));
        Assert.StartsWith("App backgrounds stay as they are: no original found.", result.Message);
        Assert.Equal(2, result.Written.Count);

        // The second time the backups are right.
        Assert.True(applier.RestoreOriginals().Success);
        Assert.Equal(fake.Files[TitleFile("PPSA00001")], fake.Files[Mounted("PPSA00001")]);
    }

    [Fact]
    public void Restore_keeps_the_picture_of_a_game_that_was_installed_again()
    {
        FakeDeviceFiles fake = ThemedTitles(out byte[] theme);
        BackUpAsTheyAre(fake);
        byte[] own = BackgroundKit.Dds(128, 64, 60, 160, 60);
        fake.Files[TitleFile("PPSA00011")] = own;
        var applier = new ThemeApplier(fake, () => FixedNow);

        Assert.True(applier.RestoreOriginals().Success);

        Assert.Equal(own, fake.Files[TitleFile("PPSA00011")]);
        Assert.Equal(own, fake.Files[TitleBackup("PPSA00011")]);
        Assert.Equal(theme, fake.Files[TitleFile("PPSA00012")]);
        Assert.Equal(new[] { "appmeta/PPSA00012/pic0.dds" }, applier.NoOriginal);

        // Only one such backup is left now, like no other one: a later start of the app still knows what it is.
        var later = new ThemeApplier(fake, () => FixedNow);
        fake.Hashes.Clear();
        Assert.False(string.IsNullOrEmpty(later.RestoreOriginals().Message));
        Assert.Equal(new[] { "appmeta/PPSA00012/pic0.dds" }, later.NoOriginal);
        Assert.Equal(own, fake.Files[TitleFile("PPSA00011")]);
        Assert.Single(fake.Hashes, p => p == TitleBackup("PPSA00011"));   // 8 MB each on a console

        // That game is installed again as well.
        fake.Files[TitleFile("PPSA00012")] = BackgroundKit.Dds(128, 64, 60, 60, 160);
        var last = new ThemeApplier(fake, () => FixedNow);
        Assert.True(last.RestoreOriginals().Success);
        Assert.Empty(last.NoOriginal);
        Assert.Equal(BackgroundKit.Dds(128, 64, 60, 60, 160), fake.Files[TitleFile("PPSA00012")]);
    }

    [Fact]
    public void Restore_keeps_a_picture_two_titles_really_share()
    {
        FakeDeviceFiles fake = ThemedTitles(out byte[] theme);
        byte[] shared = BackgroundKit.Dds(128, 64, 70, 70, 70);
        fake.Files.Remove(TitleFile("PPSA00011"));
        fake.Files.Remove(TitleFile("PPSA00012"));
        foreach (string tid in new[] { "PPSA00001", "PPSA00002" })
        {
            fake.Files[TitleFile(tid)] = shared;
            fake.Files[MountedBackup(tid)] = shared;
        }
        fake.Files["/data/prospero-themes/backup/index.txt"] = "userapp/PPSA00001/sce_sys/pic0.dds\nuserapp/PPSA00002/sce_sys/pic0.dds\n"u8.ToArray();
        var applier = new ThemeApplier(fake, () => FixedNow);

        ApplyResult result = applier.RestoreOriginals();

        Assert.True(result.Success, result.Message);
        Assert.Empty(applier.NoOriginal);
        Assert.Equal(shared, fake.Files[Mounted("PPSA00001")]);
        Assert.Equal(shared, fake.Files[Mounted("PPSA00002")]);
    }

    [Fact]
    public void Apply_backs_up_the_second_copy_when_a_theme_is_on_the_titles_and_the_backups_are_gone()
    {
        FakeDeviceFiles fake = ThemedTitles(out _);
        ThemeApplier applier = AllApps(fake);

        ApplyResult result = applier.Apply(MakePack(null, (AssetRoots.AllAppsBackground, BackgroundKit.Dds(128, 64, 200, 0, 0))));

        Assert.True(result.Success, result.Message);
        Assert.Equal(fake.Files[TitleFile("PPSA00001")], fake.Files[MountedBackup("PPSA00001")]);
        Assert.Equal(fake.Files[TitleFile("PPSA00002")], fake.Files[MountedBackup("PPSA00002")]);
        Assert.NotEqual(fake.Files[TitleFile("PPSA00001")], fake.Files[Mounted("PPSA00001")]);
    }

    [Fact]
    public void A_second_copy_is_not_taken_over_a_picture_that_is_no_themes()
    {
        // A game update replaced one copy: the shown picture is the title's own, although the copies differ.
        FakeDeviceFiles fake = new();
        byte[] own = BackgroundKit.Dds(128, 64, 40, 40, 40);
        fake.Files[Mounted("PPSA00001")] = own;
        fake.Files[TitleFile("PPSA00001")] = BackgroundKit.Dds(128, 64, 90, 90, 90);
        ThemeApplier applier = AllApps(fake);

        Assert.True(applier.Apply(MakePack(null, (AssetRoots.AllAppsBackground, BackgroundKit.Dds(128, 64, 200, 0, 0)))).Success);

        Assert.Equal(own, fake.Files[MountedBackup("PPSA00001")]);
        // Without its backup the app's own record says that the shown picture is a theme's, so the second copy goes back.
        fake.Files.Remove(MountedBackup("PPSA00001"));
        fake.Files.Remove("/data/prospero-themes/backup/originals.txt");
        ThemeApplier later = new(fake, () => FixedNow);
        Assert.True(later.RestoreOriginals().Success);
        Assert.Equal(fake.Files[TitleFile("PPSA00001")], fake.Files[Mounted("PPSA00001")]);
    }

    // ---- PS4 titles: the theme's BC7 background becomes their DXT1 one ------------

    private const string Ps5Title = "PPSA01650", Cusa = "CUSA01127";
    private static string TitleFile(string tid) => $"/user/appmeta/{tid}/pic0.dds";
    private static string TitleBackup(string tid) => $"/data/prospero-themes/backup/original/appmeta/{tid}/pic0.dds";

    // A 64x32 BC7 picture: halved, it fills the 32x16 DXT1 file the fake PS4 titles have (the real sizes are 3840x2160 and 1920x1080).
    private static byte[] ThemePicture() => Dxt1Kit.Bc7(64, 32, Dxt1Kit.Colour);

    /// <summary>A console with one PS5 title (a BC7 background of its own) and PS4 titles (32x16 DXT1, each file marked differently).</summary>
    private static FakeDeviceFiles Ps4Console(params string[] ps4Titles)
    {
        var fake = new FakeDeviceFiles();
        fake.Files[TitleFile(Ps5Title)] = BackgroundKit.Dds(128, 64, 200, 100, 40);
        for (int i = 0; i < ps4Titles.Length; i++)
            fake.Files[TitleFile(ps4Titles[i])] = Dxt1Kit.Console(32, 16, (byte)(0x10 * (i + 1)));
        return fake;
    }

    private static ThemeApplier AllApps(FakeDeviceFiles fake) => new(fake, () => FixedNow) { IncludeAllApps = true };

    [Fact]
    public void The_all_apps_background_is_converted_to_dxt1_for_a_ps4_title_and_written_as_it_is_for_a_ps5_title()
    {
        FakeDeviceFiles fake = Ps4Console(Cusa);
        byte[] ps5Original = fake.Files[TitleFile(Ps5Title)], ps4Original = fake.Files[TitleFile(Cusa)];
        byte[] picture = ThemePicture();
        ThemeApplier applier = AllApps(fake);

        ApplyResult result = applier.Apply(MakePack(null, (AssetRoots.AllAppsBackground, picture)));

        Assert.True(result.Success, result.Message);
        Assert.Empty(applier.Skipped);
        Assert.Equal(new[] { TitleFile(Cusa), TitleFile(Ps5Title) }.Order(), result.Written.Order());
        Assert.Equal(picture, fake.Files[TitleFile(Ps5Title)]);

        byte[] written = fake.Files[TitleFile(Cusa)];
        Assert.Equal(ps4Original.Length, written.Length);
        Assert.Equal(ps4Original.AsSpan(0, 128).ToArray(), written.AsSpan(0, 128).ToArray());
        Assert.Equal(TitleBackground.ToDxt1(picture, ps4Original, out _), written);
        Assert.NotEqual(ps4Original, written);

        // Both are backed up, and the record holds what was really written.
        Assert.Equal(ps5Original, fake.Files[TitleBackup(Ps5Title)]);
        Assert.Equal(ps4Original, fake.Files[TitleBackup(Cusa)]);
        string record = Encoding.UTF8.GetString(fake.Files["/data/prospero-themes/backup/written.txt"]);
        Assert.Contains($"{Sha(written)} {TitleFile(Cusa)}", record);
    }

    [Fact]
    public void Restoring_puts_the_original_dxt1_file_back_byte_for_byte()
    {
        FakeDeviceFiles fake = Ps4Console(Cusa);
        byte[] ps4Original = fake.Files[TitleFile(Cusa)];
        ThemePack pack = MakePack(null, (AssetRoots.AllAppsBackground, ThemePicture()));
        ThemeApplier applier = AllApps(fake);
        Assert.True(applier.Apply(pack).Success);
        Assert.NotEqual(ps4Original, fake.Files[TitleFile(Cusa)]);

        ApplyResult result = applier.Restore(pack);
        Assert.True(result.Success, result.Message);
        Assert.Equal(ps4Original, fake.Files[TitleFile(Cusa)]);

        Assert.True(applier.Apply(pack).Success);
        Assert.NotEqual(ps4Original, fake.Files[TitleFile(Cusa)]);
        result = applier.RestoreOriginals();
        Assert.True(result.Success, result.Message);
        Assert.Equal(ps4Original, fake.Files[TitleFile(Cusa)]);
    }

    [Fact]
    public void Applying_again_keeps_the_original_as_the_backup_and_writes_the_same_file()
    {
        FakeDeviceFiles fake = Ps4Console(Cusa);
        byte[] ps4Original = fake.Files[TitleFile(Cusa)];
        ThemePack pack = MakePack(null, (AssetRoots.AllAppsBackground, ThemePicture()));
        ThemeApplier applier = AllApps(fake);
        Assert.True(applier.Apply(pack).Success);
        byte[] first = fake.Files[TitleFile(Cusa)];

        ApplyResult second = applier.Apply(pack);

        Assert.True(second.Success, second.Message);
        Assert.Empty(applier.Skipped);
        Assert.Empty(applier.Refreshed);
        Assert.Equal(first, fake.Files[TitleFile(Cusa)]);
        Assert.Equal(ps4Original, fake.Files[TitleBackup(Cusa)]);
    }

    [Fact]
    public void Several_ps4_titles_share_one_conversion()
    {
        string[] titles = ["CUSA00001", "CUSA00002", "CUSA00003", "CUSA01127"];
        FakeDeviceFiles fake = Ps4Console(titles);
        byte[] picture = ThemePicture();
        ThemeApplier applier = AllApps(fake);

        ApplyResult result = applier.Apply(MakePack(null, (AssetRoots.AllAppsBackground, picture)));

        Assert.True(result.Success, result.Message);
        Assert.Empty(applier.Skipped);
        Assert.Equal(1, applier.Conversions);
        byte[] expected = TitleBackground.ToDxt1(picture, fake.Files[TitleBackup(titles[0])], out _)!;
        foreach (string tid in titles)
            Assert.Equal(expected, fake.Files[TitleFile(tid)]);
    }

    [Fact]
    public void A_per_app_background_of_a_ps4_title_converts_too_and_leaves_the_other_titles_alone()
    {
        FakeDeviceFiles fake = Ps4Console(Cusa, "CUSA00001");
        byte[] ps5Original = fake.Files[TitleFile(Ps5Title)], otherOriginal = fake.Files[TitleFile("CUSA00001")];
        byte[] picture = ThemePicture();
        var applier = new ThemeApplier(fake, () => FixedNow);

        ApplyResult result = applier.Apply(MakePack(null, ($"apps/{Cusa}/pic0.dds", picture)));

        Assert.True(result.Success, result.Message);
        Assert.Empty(applier.Skipped);
        Assert.Equal(new[] { TitleFile(Cusa) }, result.Written);
        Assert.Equal(TitleBackground.ToDxt1(picture, fake.Files[TitleBackup(Cusa)], out _), fake.Files[TitleFile(Cusa)]);
        Assert.Equal(ps5Original, fake.Files[TitleFile(Ps5Title)]);
        Assert.Equal(otherOriginal, fake.Files[TitleFile("CUSA00001")]);
    }

    [Fact]
    public void A_picture_the_conversion_cannot_fit_skips_the_ps4_title_and_says_why()
    {
        FakeDeviceFiles fake = Ps4Console(Cusa);
        byte[] ps4Original = fake.Files[TitleFile(Cusa)];
        byte[] odd = Dxt1Kit.Bc7(48, 24, Dxt1Kit.Colour);   // 1.5 times the console's 32x16
        ThemeApplier applier = AllApps(fake);

        ApplyResult result = applier.Apply(MakePack(null, (AssetRoots.AllAppsBackground, odd)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(odd, fake.Files[TitleFile(Ps5Title)]);
        Assert.Equal(ps4Original, fake.Files[TitleFile(Cusa)]);
        string skipped = Assert.Single(applier.Skipped);
        Assert.StartsWith("appmeta/CUSA01127/pic0.dds:", skipped);
        Assert.Contains("48x24", skipped);
        Assert.Equal(0, applier.Conversions);
        Assert.DoesNotContain(TitleFile(Cusa), result.Written);

        // Nothing fits when the console has only the PS4 title.
        fake = Ps4Console(Cusa);
        fake.Files.Remove(TitleFile(Ps5Title));
        result = AllApps(fake).Apply(MakePack(null, (AssetRoots.AllAppsBackground, odd)));
        Assert.False(result.Success);
        Assert.Contains("48x24", result.Message);
    }

    // ---- fake -------------------------------------------------------------

    private sealed class FakeDeviceFiles : IDeviceFiles
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);
        public List<string> Writes { get; } = new();
        public int Remounts { get; private set; }
        public bool RemountThrows { get; set; }

        /// <summary>The next Move onto this path stores corrupted bytes, so read-back verification fails once.</summary>
        public string? CorruptNextMoveTo { get; set; }

        public bool Exists(string path) => Files.ContainsKey(path) || Directories.Contains(path);

        /// <summary>Paths whose reported size is this instead of their real one (a file too large for the helper).</summary>
        public Dictionary<string, long> Sizes { get; } = new(StringComparer.Ordinal);

        /// <summary>Paths read with ReadAllBytes, in order.</summary>
        public List<string> Reads { get; } = new();

        public long Length(string path) =>
            Sizes.TryGetValue(path, out long size) ? size : Files.TryGetValue(path, out byte[]? bytes) ? bytes.Length : -1;

        public byte[] ReadAllBytes(string path)
        {
            Reads.Add(path);
            return Files.TryGetValue(path, out byte[]? bytes) ? (byte[])bytes.Clone() : throw new FileNotFoundException(path);
        }

        /// <summary>Paths hashed with Hash (streamed on the console, never held whole), in order.</summary>
        public List<string> Hashes { get; } = new();

        public string Hash(string path)
        {
            Hashes.Add(path);
            return Files.TryGetValue(path, out byte[]? bytes) ? Sha(bytes) : throw new FileNotFoundException(path);
        }

        /// <summary>Writes to these paths throw, as the helper's refusal of a file over its write limit does.</summary>
        public HashSet<string> RefusedWrites { get; } = new(StringComparer.Ordinal);

        /// <summary>Bytes free that <see cref="FreeBytes"/> reports for every path; -1 is unknown, then nothing is checked.</summary>
        public long Free { get; set; } = -1;

        /// <summary>A write to this path stores the first half of the data, then throws as a full disk does.</summary>
        public string? FailWriteTo { get; set; }

        /// <summary>Paths deleted with DeleteFile that existed, in order.</summary>
        public List<string> Deleted { get; } = new();

        public long FreeBytes(string path) => Free;

        /// <summary>Whether the device patches files in place (ThemeHelper v11); off by default, as for a device that cannot.</summary>
        public bool CanPatch { get; set; }

        /// <summary>Every in-place patch as (path, offset, length), in order.</summary>
        public List<(string Path, long Offset, int Length)> Patches { get; } = new();

        /// <summary>The nth patch (from 1) throws before it writes anything, once, as a helper that stops half-way would.</summary>
        public int FailPatchNumber { get; set; }

        private int _patchCalls;

        void IDeviceFiles.PatchFile(string path, long offset, ReadOnlySpan<byte> data)
        {
            if (!Files.TryGetValue(path, out byte[]? bytes) || offset < 0 || offset + data.Length > bytes.Length)
                throw new InvalidOperationException($"patch {path} at {offset} failed: PATCH rc=-22");
            if (FailPatchNumber > 0 && ++_patchCalls == FailPatchNumber)
            {
                FailPatchNumber = 0;
                _patchCalls = 0;
                throw new InvalidOperationException($"patch {path} at {offset} failed: connection lost");
            }
            data.CopyTo(bytes.AsSpan((int)offset));
            Patches.Add((path, offset, data.Length));
        }

        bool IDeviceFiles.CanPatch => CanPatch;

        public void WriteAllBytes(string path, byte[] data)
        {
            if (RefusedWrites.Contains(path))
                throw new InvalidOperationException($"write {path} failed: refused");
            Writes.Add(path);
            if (FailWriteTo == path)
            {
                Files[path] = data[..(data.Length / 2)];
                throw new IOException("no space left on device");
            }
            Files[path] = (byte[])data.Clone();
        }

        public void Move(string from, string to)
        {
            if (!Files.Remove(from, out byte[]? bytes))
                throw new FileNotFoundException(from);

            if (CorruptNextMoveTo == to)
            {
                CorruptNextMoveTo = null;
                bytes = bytes.Select(b => (byte)(b ^ 0xFF)).ToArray();
            }

            Files[to] = bytes;
        }

        public void DeleteFile(string path)
        {
            if (Files.Remove(path)) Deleted.Add(path);
        }

        public void CreateDirectoryRecursive(string path)
        {
            string current = string.Empty;
            foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current += "/" + segment;
                Directories.Add(current);
            }
        }

        public IReadOnlyList<string> ListDirectories(string path) =>
            Files.Keys.Where(k => k.StartsWith(path, StringComparison.Ordinal) && k.IndexOf('/', path.Length) > path.Length)
                .Select(k => k.Substring(path.Length, k.IndexOf('/', path.Length) - path.Length)).Distinct().ToList();

        public void RemountSystemExRw()
        {
            Remounts++;
            if (RemountThrows)
                throw new InvalidOperationException("remount denied");
        }
    }
}
