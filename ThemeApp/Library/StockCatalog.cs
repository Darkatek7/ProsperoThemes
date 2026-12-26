using System;
using System.Collections.Generic;
using System.Linq;
using ProsperoThemes.Shared;
using SharpProspero.Storage;

namespace ProsperoThemes.App.Library;

/// <summary>
/// The SHA-256 of each stock file a firmware's measured catalog (<c>catalog/&lt;firmware&gt;.json</c>, bundled with the
/// app) lists, by logical path: its <c>assets</c> and its <c>icon_container</c>. The applier asks it whether a file
/// is the console's original, so it never takes a theme's file for one when the backup is gone, and never puts back
/// a backup that is not one. A firmware without a catalog has an empty one: then only the app's own records count.
/// </summary>
public sealed class StockCatalog
{
    /// <summary>Where the app carries the catalogs (ThemeApp/build.ps1 copies every <c>catalog/*.json</c>).</summary>
    public const string Folder = "/app0/sce_sys/prospero-themes/catalog";

    /// <summary>A catalog that knows no file.</summary>
    public static readonly StockCatalog Empty = new(new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, long>(StringComparer.Ordinal), null, 0, [], new Dictionary<string, TextureFacts>(StringComparer.Ordinal),
        new Dictionary<string, string[]>(StringComparer.Ordinal));

    /// <summary>
    /// The SHA-256 of the firmware's own tile icons (<see cref="FirmwareReport.TileIcons"/>): the same on every untouched console from
    /// 10.00 to 14.42 (firmware reports). Two tiles have an older icon too: Welcome (10.00 to 11.60) and Live TV (shipped with 13.00
    /// and 13.20, where the live copy already has the newer one).
    /// </summary>
    private static readonly Dictionary<string, string[]> KnownTiles = new(StringComparer.Ordinal)
    {
        ["rnps/NPXS40016/appdb/NPXS40053/icon0.png"] = ["2ce159d8e62f88092a176443a67c8dc43a580bdbf04f7b6902d21fb7df4eb03f"],
        ["rnps/NPXS40016/appdb/NPXS40054/icon0.png"] = ["e4d86985a1f9b0eafa8b6728e84f0c76b06fb5465c9ed4ada1576bc431343d51"],
        ["rnps/NPXS40016/appdb/NPXS40056/icon0.png"] = ["9f365cbb82331def2877d2d0a938091eedc77c7932cbd477e03d4438e2b5f57a"],
        ["rnps/NPXS40016/appdb/NPXS40305/icon0.png"] =
            ["fb3b48ab820fd8345eeb35699f1d441509c840ba18c05d6b2fac790c067de58b", "d5fb25466d43aaafa53db23a802e5766c84aba0a97d45882c22f6b75c51c929b"],
        ["rnps/NPXS40037/appdb/default/icon0.png"] = ["e588e96321fe979ce7c0bdfc3fb8a057403fd104af81a597e4def8b265acb580"],
        ["rnps/NPXS40047/appdb/default/icon0.png"] = ["83f40783fe87a20026ebf13885c8b8ff6fcf4cc6410eb281019148446fa6710b"],
        ["rnps/NPXS40063/appdb/default/icon0.png"] =
            ["f59902e11cfb512fc2934adeb181f58d0edc2dfd732b1c9582f93265e726b342", "2f282c0437868ad20325ad94026ef0b91cd78a5e3b8212bee913ec6874699262"],
        ["rnps/NPXS40071/appdb/NPXS40139/icon0.png"] = ["c96e519210175afa3c8034198d468df7b3ab52a5ddc4375d61b84523c4a720da"],
        ["rnps/NPXS40071/appdb/default/icon0.png"] = ["aed2443204cf6740c5bdb7d66d82a3a8ec9d8d7ace76b17ee719e8b0f437b2eb"],
        ["rnps/NPXS40075/appdb/default/icon0.png"] = ["9c0e9f73e32d03dad0761168a89cccacceff09e655ebdc634e5b6b12bd82d032"],
    };

    private readonly Dictionary<string, string> _stock;
    private readonly Dictionary<string, long> _bytes;
    private readonly List<(int Index, int Length, string Title)> _titled;

    private readonly Dictionary<string, TextureFacts> _textures;
    private readonly Dictionary<string, string[]> _tiles;

    private StockCatalog(Dictionary<string, string> stock, Dictionary<string, long> bytes, HashSet<int>? untitled, int icons,
        List<(int Index, int Length, string Title)> titled, Dictionary<string, TextureFacts> textures, Dictionary<string, string[]> tiles) =>
        (_stock, _bytes, UntitledIcons, IconCount, _titled, _textures, _tiles) = (stock, bytes, untitled, icons, titled, textures, tiles);

    /// <summary>
    /// Whether this is no measured catalog but what the firmware next to this one have in common (<see cref="Assume"/>). A file that
    /// matches it is an original; one that does not may still be, so the applier only goes by it once the console has shown the
    /// same original itself (<see cref="ThemeApplier"/>).
    /// </summary>
    public bool Assumed { get; private init; }

    /// <summary>
    /// For an <see cref="Assumed"/> one: catalogs on both sides of the firmware agree, so it is as good as certain. With one side only
    /// (older than every catalog, or newer) the firmware may have changed a file.
    /// </summary>
    public bool Between { get; private init; }

    /// <summary>
    /// What to expect on a firmware nobody measured: the files, and the tile icons, that are the same in the catalog
    /// <paramref name="below"/> it and in the one <paramref name="above"/> it (either may be null: then the other's). Every file but
    /// the icon container was the same on all catalogued firmware from 9.60 to 12.70 and again from 13.00 to 14.42, so
    /// the ones next to them most likely have it too. The icon container differs on each and is left out. <see cref="Empty"/> without any catalog.
    /// </summary>
    public static StockCatalog Assume(StockCatalog? below, StockCatalog? above)
    {
        bool between = below is { Count: > 0 } && above is { Count: > 0 };
        if (below is not { Count: > 0 }) below = above;
        if (above is not { Count: > 0 }) above = below;
        if (below is not { Count: > 0 } || above is null) return Empty;
        var stock = below._stock.Where(f => !f.Key.EndsWith(".rco", StringComparison.Ordinal) && above._stock.TryGetValue(f.Key, out string? other) && other == f.Value)
            .ToDictionary(StringComparer.Ordinal);
        if (stock.Count == 0) return Empty;
        return new StockCatalog(stock,
            below._bytes.Where(f => stock.ContainsKey(f.Key)).ToDictionary(StringComparer.Ordinal), null, 0, [],
            below._textures.Where(f => stock.ContainsKey(f.Key)).ToDictionary(StringComparer.Ordinal),
            below._tiles.Where(t => above._tiles.ContainsKey(t.Key)).ToDictionary(StringComparer.Ordinal)) { Assumed = true, Between = between };
    }

    /// <summary>
    /// The names among <paramref name="catalogs"/> (<c>13.60</c>) next to <paramref name="firmware"/>, below and above it; null where
    /// there is none. A name that is no firmware is passed over.
    /// </summary>
    public static (string? Below, string? Above) Neighbours(string firmware, IEnumerable<string> catalogs)
    {
        static int Number(string name) =>
            name.Split('.') is [{ Length: > 0 and <= 3 } major, { Length: 2 } minor] && int.TryParse(major, out int a) && int.TryParse(minor, out int b) ? a * 100 + b : -1;
        int wanted = Number(firmware);
        string? below = null, above = null;
        if (wanted < 0) return (null, null);
        foreach (string name in catalogs)
        {
            int number = Number(name);
            if (number < 0 || number == wanted) continue;
            if (number < wanted && (below is null || number > Number(below))) below = name;
            if (number > wanted && (above is null || number < Number(above))) above = name;
        }
        return (below, above);
    }

    /// <summary>Which icons of this firmware's stock icon container have no title, by position; null when the catalog does not say.</summary>
    public IReadOnlySet<int>? UntitledIcons { get; }

    /// <summary>How many icons this firmware's stock icon container has; 0 when the catalog does not say.</summary>
    public int IconCount { get; }

    /// <summary>
    /// Where this firmware's stock icon container has the icon <paramref name="name"/> (its title is the name or ends in
    /// <c>/name</c>), and its length: the catalog's <c>titled</c> rows, taken from a report of an untouched console. A
    /// theme's icon loses its title but keeps the place and length of the one it replaced, so this finds that icon again
    /// in a themed container when there is no stock copy. False when the catalog has no such row, or more than one.
    /// </summary>
    public bool TryIconSlot(string name, out int index, out int length)
    {
        (index, length) = (-1, 0);
        int matches = 0;
        foreach ((int at, int bytes, string title) in _titled)
        {
            if (title != name && !title.EndsWith("/" + name, StringComparison.Ordinal)) continue;
            (index, length) = (at, bytes);
            matches++;
        }
        return matches == 1;
    }

    /// <summary>How many files the catalog knows.</summary>
    public int Count => _stock.Count;

    /// <summary>The stock SHA-256 of a logical path, when the catalog lists it.</summary>
    public bool TryStock(string logical, out string sha256) => _stock.TryGetValue(logical, out sha256!);

    /// <summary>
    /// The tile icons this firmware has (the catalog's <c>tile_icons</c>) whose original is known. They are kept apart from
    /// <see cref="TryStock"/>: Sony's servers can update the live copies, so an icon that is not known may still be an
    /// original. One is only ever replaced by a known original, never called a theme's for lack of one.
    /// </summary>
    public IEnumerable<string> Tiles => _tiles.Keys.OrderBy(p => p, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="logical"/> is one of <see cref="Tiles"/>.</summary>
    public bool IsTile(string logical) => _tiles.ContainsKey(logical);

    /// <summary>Whether the file with this hash is a known original of <paramref name="logical"/>: the catalog's, or a tile icon's.</summary>
    public bool IsOriginal(string logical, string sha256) =>
        TryStock(logical, out string stock) ? stock == sha256 : _tiles.TryGetValue(logical, out string[]? known) && known.Contains(sha256);

    /// <summary>The size of the stock file in bytes, or 0 when the catalog does not say.</summary>
    public long StockBytes(string logical) => _bytes.TryGetValue(logical, out long bytes) ? bytes : 0;

    // The picture inside a stock background: its size, its format and the bytes of the plain .dds.
    private readonly record struct TextureFacts(int Width, int Height, string Format, long Bytes);

    /// <summary>
    /// Whether <paramref name="dds"/>, a plain <c>.dds</c>, is a picture of the kind the stock background <paramref name="logical"/>
    /// holds: the same size, pixel format and number of bytes (so also the same mipmaps). False when the catalog does not say.
    /// </summary>
    public bool FitsTexture(string logical, ReadOnlySpan<byte> dds)
    {
        if (!_textures.TryGetValue(logical, out TextureFacts stock) || dds.Length != stock.Bytes) return false;
        PayloadFacts facts = PayloadCompat.Read(dds);
        return facts.Kind == "dds" && facts.Width == stock.Width && facts.Height == stock.Height && FormatName(facts.Format) == FormatName(stock.Format);
    }

    // The catalogs name formats as the tools that measured them did; a DDS file says a number or a FourCC.
    private static string FormatName(string format) => format switch
    {
        "dxgi71" or "BC1_UNORM" => "DXT1",
        "dxgi98" => "BC7_UNORM",
        "dxgi99" => "BC7_UNORM_SRGB",
        _ => format,
    };

    /// <summary>Every logical path the catalog has a stock hash for, in order.</summary>
    public IEnumerable<string> Paths => _stock.Keys.OrderBy(p => p, StringComparer.Ordinal);

    /// <summary>
    /// The catalog name of a system software version as the console reports it: "13.000.012" is "13.00", the way
    /// <c>theme_pack.py catalog-from-report</c> names it. Null for anything else.
    /// </summary>
    public static string? FirmwareName(string? version)
    {
        if (version is null) return null;
        string[] parts = version.Split('.');
        if (parts.Length != 3 || parts[1].Length != 3 || !int.TryParse(parts[0], out int major)) return null;
        return $"{major}.{parts[1][..2]}";
    }

    /// <summary>The bundled catalog file of <paramref name="version"/>, or null when it cannot be named.</summary>
    public static string? PathFor(string? version) => FirmwareName(version) is { } name ? $"{Folder}/{name}.json" : null;

    /// <summary>The stock hashes of a catalog file; <see cref="Empty"/> for a missing or broken one.</summary>
    public static StockCatalog Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !JsonValue.TryParse(json, out JsonValue root) || root.Type != JsonType.Object)
            return Empty;
        var stock = new Dictionary<string, string>(StringComparer.Ordinal);
        var bytes = new Dictionary<string, long>(StringComparer.Ordinal);
        var textures = new Dictionary<string, TextureFacts>(StringComparer.Ordinal);
        JsonValue assets = root["assets"];
        if (assets.Type == JsonType.Array)
            for (int i = 0; i < assets.Count; i++)
            {
                JsonValue asset = assets[i];
                Add(stock, bytes, asset);
                if (asset.GetString("path") is not { } path || !IsTexture(path) || asset.GetString("format") is not { Length: > 0 } format) continue;
                long plain = (long)asset.GetNumber(path.EndsWith(".zst", StringComparison.Ordinal) ? "stock_content_bytes" : "stock_bytes");
                textures[path] = new TextureFacts(asset.GetInt("width"), asset.GetInt("height"), format, plain);
            }
        JsonValue container = root["icon_container"];
        if (container.Type == JsonType.Object) Add(stock, bytes, container);
        HashSet<int>? untitled = null;
        if (container["untitled"] is { Type: JsonType.Array } list)
        {
            untitled = new HashSet<int>(list.Count);
            for (int i = 0; i < list.Count; i++) untitled.Add(list[i].AsInt(-1));
        }
        var titled = new List<(int, int, string)>();
        if (container["titled"] is { Type: JsonType.Array } rows)
            for (int i = 0; i < rows.Count; i++)
            {
                JsonValue row = rows[i];
                int index = row[0].AsInt(-1), length = row[1].AsInt(0);
                string title = row[2].AsString();
                if (row.Count == 3 && index >= 0 && length > 0 && title.Length > 0) titled.Add((index, length, title));
            }
        // A row can name an original of its own, should a later firmware change an icon.
        var tiles = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (root["tile_icons"] is { Type: JsonType.Array } icons)
            for (int i = 0; i < icons.Count; i++)
            {
                if (icons[i].GetString("path") is not { Length: > 0 } path || !icons[i].GetBool("exists")) continue;
                string[] known = icons[i].GetString("stock_sha256") is { Length: 64 } own ? [own] : KnownTiles.GetValueOrDefault(path, []);
                if (known.Length > 0) tiles[path] = known;
            }
        return stock.Count == 0 ? Empty : new StockCatalog(stock, bytes, untitled, container.GetInt("icons"), titled, textures, tiles);
    }

    /// <summary>
    /// The icon containers every catalog among <paramref name="catalogs"/> knows, by SHA-256: their path and the firmware
    /// whose original they are. The icon container is the one file whose original differs between firmware; every other
    /// file a catalog lists is the same on all of them. Broken catalogs are skipped.
    /// </summary>
    public static Dictionary<string, (string Path, string Firmware)> Containers(IEnumerable<string> catalogs)
    {
        var found = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (string json in catalogs)
        {
            if (string.IsNullOrWhiteSpace(json) || !JsonValue.TryParse(json, out JsonValue root) || root.Type != JsonType.Object)
                continue;
            JsonValue container = root["icon_container"];
            if (container.Type != JsonType.Object || container.GetString("path") is not { Length: > 0 } path
                || container.GetString("stock_sha256") is not { Length: 64 } sha256)
                continue;
            found.TryAdd(sha256, (path, root.GetString("firmware") is { Length: > 0 } firmware ? firmware : L.T("another firmware")));
        }
        return found;
    }

    /// <summary>A background, plain or compressed.</summary>
    public static bool IsTexture(string logical) =>
        logical.StartsWith("vsh_asset/", StringComparison.Ordinal)
        && (logical.EndsWith(".dds", StringComparison.Ordinal) || logical.EndsWith(".dds.zst", StringComparison.Ordinal));

    /// <summary>
    /// The files Restore defaults may take from another firmware, by SHA-256: every icon container (<see cref="Containers"/>)
    /// and every background of <paramref name="catalogs"/>. Backgrounds are plain <c>.dds</c> before 13.00 and
    /// <c>.dds.zst</c> since, so a console that crossed it has the other kind in its spare system copy.
    /// </summary>
    public static Dictionary<string, (string Path, string Firmware)> Originals(IReadOnlyCollection<string> catalogs)
    {
        Dictionary<string, (string Path, string Firmware)> found = Containers(catalogs);
        foreach (string json in catalogs)
        {
            if (string.IsNullOrWhiteSpace(json) || !JsonValue.TryParse(json, out JsonValue root) || root.Type != JsonType.Object
                || root["assets"] is not { Type: JsonType.Array } assets)
                continue;
            string firmware = root.GetString("firmware") is { Length: > 0 } name ? name : L.T("another firmware");
            for (int i = 0; i < assets.Count; i++)
                if (assets[i].GetString("path") is { } path && IsTexture(path)
                    && assets[i].GetString("stock_sha256") is { Length: 64 } sha256)
                    found.TryAdd(sha256, (path, firmware));
        }
        return found;
    }

    private static void Add(Dictionary<string, string> stock, Dictionary<string, long> bytes, JsonValue entry)
    {
        if (entry.GetString("path") is not { Length: > 0 } path || entry.GetString("stock_sha256") is not { Length: 64 } sha256)
            return;
        stock[path] = sha256;
        double size = entry.GetNumber("stock_bytes");
        if (size > 0 && size == Math.Floor(size)) bytes[path] = (long)size;
    }
}
