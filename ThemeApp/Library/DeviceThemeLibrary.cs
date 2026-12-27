using System;
using System.Collections.Generic;
using System.Linq;
using SharpProspero.Interop;
using SharpProspero.Storage;
using ProsperoThemes.Shared;

namespace ProsperoThemes.App.Library;

/// <summary>The packs, the scan's message, and when each library pack came in (see <see cref="LibraryOrder"/>).</summary>
public sealed record LibrarySnapshot(IReadOnlyList<ThemeLibraryEntry> Entries, string Message, IReadOnlyDictionary<string, long>? Added = null);

/// <summary>
/// Device file access, called on a worker rather than the frame thread. The library goes through
/// <see cref="AppData.Files"/>, so it works where only ThemeHelper reaches /data; USB drives are read directly.
/// </summary>
public static class DeviceThemeLibrary
{
    public const string Root = "/data/prospero-themes/library";
    /// <summary>Folder in the app's data for packs, avatars and originals copied over FTP: read like a USB drive.</summary>
    public const string ImportFolder = "/data/prospero-themes/import";
    /// <summary>Originals in the app's data, by logical path: the same tree as <see cref="OriginalsFolder"/> on a drive.</summary>
    public const string ImportOriginalsFolder = ImportFolder + "/originals";
    public const string AssetRoot = "/app0/sce_sys/prospero-themes";
    public const string Bundle = AssetRoot + "/blue-hour.p5theme";
    private const int MaxPacks = 128;
    private const int MaxCoverBytes = 16 * 1024 * 1024;
    private static DeviceFiles Files => AppData.Files;

    public static LibrarySnapshot Scan()
    {
        var entries = new List<ThemeLibraryEntry>();
        var errors = new List<string>();
        int covers = 0;
        void Add(string path, bool bundled)
        {
            if (entries.Count >= MaxPacks) return;
            try
            {
                long size = Files.Length(path);
                if (size <= 0 || size > ThemeArchive.MaxArchiveBytes)
                    throw new ThemePackException(L.T("Pack exceeds the file size limit."));
                var entry = ThemeLibraryEntry.Inspect(path, Files.ReadAllBytes(path)) with { Bundled = bundled };
                if (covers + (entry.Preview?.Length ?? 0) > MaxCoverBytes) entry = entry with { Preview = null };
                covers += entry.Preview?.Length ?? 0;
                entries.Add(entry);
            }
            catch (Exception ex) { if (errors.Count < 8) errors.Add(path.Split('/').Last() + ": " + ex.Message); }
        }
        if (FileSystem.Exists(Bundle)) Add(Bundle, true);
        IReadOnlyList<string> names;
        try { names = Files.ListFiles(Root); }
        catch (Exception ex) { names = []; errors.Add(L.F("Can’t read the library: {0}", ex.Message)); }
        foreach (string name in names.Where(IsPack).OrderBy(n => n, StringComparer.Ordinal))
            Add(Root + "/" + name, false);
        entries.Sort((a, b) => string.Compare(a.Manifest.Name, b.Manifest.Name, StringComparison.OrdinalIgnoreCase));
        string message = errors.Count > 0 ? string.Join(" | ", errors) : entries.Count >= MaxPacks ?
            L.T("Library shows the first 128 valid packs.") : L.T("Packs checked. Ready to preview.");
        return new LibrarySnapshot(entries, message, RecordAdded(entries));
    }

    /// <summary>
    /// Where a USB drive holds original system files: by logical path, the same tree as the app's own backups
    /// (<see cref="ThemeApplier.BackupFolder"/>) on the same firmware.
    /// </summary>
    public const string OriginalsFolder = "prospero-themes/originals";

    // The mounted drives an import looks at: the USB mount points, then the extension-storage ones.
    private static IEnumerable<string> MountRoots()
    {
        for (int i = 0; i < 8; i++) yield return $"/mnt/usb{i}";
        yield return "/mnt/ext0";
        yield return "/mnt/ext1";
    }

    // A directory entry's kind, asking the file system when the listing leaves it out (some USB file systems do).
    private static bool IsFileEntry(DirectoryEntry entry, string path) =>
        entry.IsFile || entry.Type == FileEntryType.Unknown && FileSystem.GetEntryType(path) == FileEntryType.File;

    /// <summary>
    /// Copies the theme packs on a connected USB or extension-storage drive and in <see cref="ImportFolder"/> into the library,
    /// its avatar packs (<c>.p5avatar</c>) into the app's avatars (<see cref="AvatarLibrary"/>), and the original system files in
    /// the drive's <see cref="OriginalsFolder"/> (or <see cref="ImportOriginalsFolder"/>) that <paramref name="stock"/> knows into
    /// the backups (<see cref="ImportOriginals"/>).
    /// </summary>
    public static LibrarySnapshot ImportUsb(StockCatalog stock)
    {
        int imported = 0, existing = 0, rejected = 0, found = 0, avatars = 0;
        string? lastError = null;
        Files.CreateDirectoryRecursive(Root);
        try { Files.CreateDirectoryRecursive(ImportFolder); }
        catch (Exception) { /* only there to make it easy to find; importing works without it */ }

        void Take(string name, string path, Func<long> length, Func<byte[]> read)
        {
            bool avatar = AvatarLibrary.IsPack(name);
            if (!avatar && !IsPack(name)) return;
            if (++found > MaxPacks) { lastError = L.T("Maximum of 128 packs per import."); return; }
            try
            {
                long size = length();
                if (avatar)
                {
                    if (size <= 0 || size > AvatarPack.ArchiveCap) throw new ThemePackException(L.T("Avatar too large (1 MiB at most)."));
                    if (AvatarLibrary.Add(Files, read())) avatars++;
                    else existing++;
                    return;
                }
                if (size <= 0 || size > ThemeArchive.MaxArchiveBytes)
                    throw new ThemePackException(L.T("Pack too large (48 MiB at most)."));
                if (AddToLibrary(read(), path)) imported++;
                else existing++;
            }
            catch (Exception ex) { rejected++; lastError = name + ": " + ex.Message; }
        }

        void TakeFromDirectory(string directory, bool data)
        {
            if (found > MaxPacks) return;
            if (data)
            {
                IReadOnlyList<string> names;
                try { names = Files.ListFiles(directory); }
                catch (Exception ex) { lastError = directory + ": " + ex.Message; return; }
                foreach (string name in names)
                {
                    string path = directory.TrimEnd('/') + "/" + name;
                    Take(name, path, () => Files.Length(path), () => Files.ReadAllBytes(path));
                    if (found > MaxPacks) break;
                }
                return;
            }
            if (!FileSystem.TryEnumerateDirectory(directory, out var entries, out int code))
            {
                // A folder that is there but cannot be listed (an unready or unsupported drive) is worth saying.
                if (FileSystem.GetEntryType(directory) == FileEntryType.Directory)
                    lastError = directory + ": " + SceResult.Describe(code);
                return;
            }
            foreach (var entry in entries)
            {
                string path = directory.TrimEnd('/') + "/" + entry.Name;
                if (!IsFileEntry(entry, path)) continue;
                Take(entry.Name, path, () => FileSystem.GetFileSize(path), () => FileSystem.ReadAllBytes(path));
                if (found > MaxPacks) break;
            }
        }

        foreach (string root in MountRoots())
        {
            TakeFromDirectory(root + "/prospero-themes", data: false);
            TakeFromDirectory(root, data: false);
            if (found > MaxPacks) break;
        }
        TakeFromDirectory(ImportFolder, data: true);

        string? originals = ImportOriginals(stock);
        var snapshot = Scan();
        string result = found == 0 ? originals is null ? L.T("No theme packs or avatars found on a USB drive or in the import folder.") : "" :
            L.F("{0} imported · {1} already in library · {2} skipped", imported, existing, rejected);
        if (avatars > 0) result += " · " + L.P(avatars, "{0} avatar imported", "{0} avatars imported");
        if (originals is not null) result += (result.Length > 0 ? " · " : "") + originals;
        if (lastError is not null) result += " · " + lastError;
        return snapshot with { Message = result };
    }

    /// <summary>
    /// Takes the files in <see cref="ImportOriginalsFolder"/> (and, when it has none, in <see cref="OriginalsFolder"/> on a drive) as
    /// the backups of the console's files, through <see cref="ThemeApplier.ImportOriginal"/>: only a file <paramref name="stock"/> lists,
    /// with its size and SHA-256, so nothing but this firmware's own file ever becomes an original. Restore defaults then puts them back.
    /// Another firmware's icon container or background (by the catalogs the app carries) is kept too, and Restore defaults puts
    /// back from it (<see cref="OriginalsImport"/>). Files are read one at a time, a large one outside the managed heap.
    /// Null when neither folder exists.
    /// </summary>
    private static string? ImportOriginals(StockCatalog stock)
    {
        bool dataFolder = Files.Exists(ImportOriginalsFolder);
        if (stock.Count == 0)
            return dataFolder || MountRoots().Any(r => FileSystem.Exists(r + "/" + OriginalsFolder))
                ? L.T("Originals skipped: the app has no catalog of this firmware to check them against.") : null;
        string? firstMissing = null;
        if (dataFolder)
        {
            var (found, message) = TakeOriginals(stock, new DataOriginals(ImportOriginalsFolder), ImportOriginalsFolder);
            if (found) return message;
            firstMissing = message;
        }
        // An empty import/originals folder does not hide originals on a drive: the first source with any wins.
        foreach (string root in MountRoots())
        {
            if (!FileSystem.Exists(root + "/" + OriginalsFolder)) continue;
            var (found, message) = TakeOriginals(stock, new UsbOriginals(root + "/" + OriginalsFolder), OriginalsFolder);
            if (found) return message;
            firstMissing ??= message;
        }
        return firstMissing;
    }

    private static (bool Found, string Message) TakeOriginals(StockCatalog stock, IOriginalsSource source, string label)
    {
        var applier = new ThemeApplier(Files, HelperDeviceFiles.UnixSeconds) { Stock = stock };
        var import = new OriginalsImport(applier, stock, BundledOriginals);
        foreach (string logical in stock.Paths.Concat(stock.Tiles)) import.Take(logical, source);
        if (!import.FoundAny) return (false, L.F("No originals of this firmware in {0}.", label));
        string message = L.F("{0} original(s) imported", import.Imported);
        if (import.AlreadyThere > 0) message += " · " + L.F("{0} already there", import.AlreadyThere);
        if (import.OtherFirmware is { } other) message += " · " + L.F("{0} of {1}: Restore defaults puts back what a theme changed", import.FromOther, other);
        if (import.Wrong > 0) message += " · " + L.F("{0} not this firmware’s original", import.Wrong);
        if (import.Error is { } error) message += " · " + error;
        return (true, message);
    }

    private sealed class UsbOriginals(string folder) : IOriginalsSource
    {
        public long Length(string logical) => FileSystem.Exists(folder + "/" + logical) ? FileSystem.GetFileSize(folder + "/" + logical) : -1;
        public FileBytes Read(string logical) => LargeFile.Read(folder + "/" + logical);
    }

    private sealed class DataOriginals(string folder) : IOriginalsSource
    {
        public long Length(string logical) => Files.Exists(folder + "/" + logical) ? Files.Length(folder + "/" + logical) : -1;
        public FileBytes Read(string logical) => Files.ReadFile(folder + "/" + logical);
    }

    /// <summary>
    /// The catalog to go by on a firmware without one (<see cref="StockCatalog.Assume"/>), from the bundled catalogs next to it;
    /// <see cref="StockCatalog.Empty"/> when they cannot be read.
    /// </summary>
    public static StockCatalog AssumedCatalog(string? firmware)
    {
        if (firmware is null || !FileSystem.TryEnumerateDirectory(StockCatalog.Folder, out var files, out _)) return StockCatalog.Empty;
        var names = new List<string>();
        foreach (var file in files)
            if (IsFileEntry(file, StockCatalog.Folder + "/" + file.Name) && file.Name.EndsWith(".json", StringComparison.Ordinal)) names.Add(file.Name[..^5]);
        static StockCatalog? Read(string? name) => name is null ? null : StockCatalog.Parse(FileSystem.ReadAllText(StockCatalog.Folder + "/" + name + ".json"));
        (string? below, string? above) = StockCatalog.Neighbours(firmware, names);
        return StockCatalog.Assume(Read(below), Read(above));
    }

    /// <summary>
    /// The icon containers and backgrounds of every firmware the app carries a catalog for (<see cref="StockCatalog.Originals"/>):
    /// what Restore defaults may take from another firmware.
    /// </summary>
    public static IReadOnlyDictionary<string, (string Path, string Firmware)> BundledOriginals()
    {
        var catalogs = new List<string>();
        if (FileSystem.TryEnumerateDirectory(StockCatalog.Folder, out var files, out _))
            foreach (var file in files)
                if (IsFileEntry(file, StockCatalog.Folder + "/" + file.Name) && file.Name.EndsWith(".json", StringComparison.Ordinal))
                    try { catalogs.Add(FileSystem.ReadAllText(StockCatalog.Folder + "/" + file.Name)); }
                    catch (Exception) { }
        return StockCatalog.Originals(catalogs);
    }

    /// <summary>
    /// Checks a pack and stores it in the library under its content hash. Returns false when that exact
    /// pack is already there. Shared by the USB import and the community download.
    /// </summary>
    /// <exception cref="ThemePackException">The pack is invalid, or the copy failed its integrity check.</exception>
    public static bool AddToLibrary(byte[] bytes, string label)
    {
        if (bytes.Length <= 0 || bytes.Length > ThemeArchive.MaxArchiveBytes)
            throw new ThemePackException(L.T("Pack too large (48 MiB at most)."));
        ThemeLibraryEntry.Inspect(label, bytes);
        Files.CreateDirectoryRecursive(Root);
        string digest = ThemePack.Hash(bytes);
        string destination = Root + "/" + digest + ".p5theme";
        if (Files.Exists(destination))
        {
            if (Files.Length(destination) == bytes.Length && Files.Hash(destination) == digest)
                return false;
            throw new ThemePackException(L.T("Existing copy is damaged; import skipped."));
        }
        string temporary = destination + ".tmp";
        Files.WriteAllBytes(temporary, bytes);
        if (Files.Length(temporary) != bytes.Length || Files.Hash(temporary) != digest)
            throw new ThemePackException(L.T("The copy failed the integrity check."));
        Files.Move(temporary, destination);
        return true;
    }

    /// <summary>Where an older version of a community theme goes when its update is downloaded.</summary>
    public const string Attic = "/data/prospero-themes/attic";

    /// <summary>
    /// Moves the pack named after <paramref name="digest"/> out of the library into <see cref="Attic"/>; it is
    /// kept there, not deleted. Returns false when the library does not hold it.
    /// </summary>
    public static bool Retire(string digest)
    {
        string source = Root + "/" + digest + ".p5theme";
        if (!Files.Exists(source)) return false;
        Files.CreateDirectoryRecursive(Attic);
        string target = Attic + "/" + digest + ".p5theme";
        for (int n = 2; Files.Exists(target); n++) target = Attic + "/" + digest + "-" + n + ".p5theme";
        Files.Move(source, target);
        return true;
    }

    /// <summary>
    /// Takes a pack out of the library: it is moved into <see cref="Attic"/> under its own file name, not deleted.
    /// Only files directly in the library qualify, never the theme that ships with the app.
    /// </summary>
    public static LibrarySnapshot Remove(string path, string name)
    {
        string file = path[(path.LastIndexOf('/') + 1)..];
        if (path != Root + "/" + file || !IsPack(file))
            throw new InvalidOperationException(L.T("Only themes in the library can be removed."));
        Files.CreateDirectoryRecursive(Attic);
        string stem = file[..file.LastIndexOf('.')], extension = file[file.LastIndexOf('.')..];
        string target = Attic + "/" + file;
        for (int n = 2; Files.Exists(target); n++) target = Attic + "/" + stem + "-" + n + extension;
        Files.Move(path, target);
        return Scan() with { Message = L.F("Removed “{0}” from your library.", name) };
    }

    /// <summary>
    /// When each library pack came in: read from <see cref="LibraryOrder.AddedPath"/>, with the time of this scan for the
    /// packs it does not know yet (so packs from before the file existed start in the order of their first scan).
    /// </summary>
    private static Dictionary<string, long> RecordAdded(List<ThemeLibraryEntry> entries)
    {
        Dictionary<string, long> added;
        try { added = LibraryOrder.ParseAdded(Files.Exists(LibraryOrder.AddedPath) ? Files.ReadAllText(LibraryOrder.AddedPath) : null); }
        catch { added = new Dictionary<string, long>(StringComparer.Ordinal); }
        if (LibraryOrder.Record(added, entries, HelperDeviceFiles.UnixSeconds()))
        {
            try { Files.WriteAllText(LibraryOrder.AddedPath, LibraryOrder.SerializeAdded(added)); }
            catch { /* the order by date lasts until the app quits */ }
        }
        return added;
    }

    private static bool IsPack(string name) => name.EndsWith(".p5theme", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase);
}
