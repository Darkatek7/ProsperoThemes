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
        new Dictionary<string, long>(StringComparer.Ordinal), null, 0, [], new Dictionary<string, TextureFacts>(StringComparer.Ordinal));

    private readonly Dictionary<string, string> _stock;
    private readonly Dictionary<string, long> _bytes;
    private readonly List<(int Index, int Length, string Title)> _titled;

    private readonly Dictionary<string, TextureFacts> _textures;

    private StockCatalog(Dictionary<string, string> stock, Dictionary<string, long> bytes, HashSet<int>? untitled, int icons,
        List<(int Index, int Length, string Title)> titled, Dictionary<string, TextureFacts> textures) =>
        (_stock, _bytes, UntitledIcons, IconCount, _titled, _textures) = (stock, bytes, untitled, icons, titled, textures);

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
        return stock.Count == 0 ? Empty : new StockCatalog(stock, bytes, untitled, container.GetInt("icons"), titled, textures);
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
            found.TryAdd(sha256, (path, root.GetString("firmware") is { Length: > 0 } firmware ? firmware : "another firmware"));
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
            string firmware = root.GetString("firmware") is { Length: > 0 } name ? name : "another firmware";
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
