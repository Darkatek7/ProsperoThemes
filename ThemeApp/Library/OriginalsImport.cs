using System;
using System.Collections.Generic;
using System.Linq;
using ProsperoThemes.Shared;

namespace ProsperoThemes.App.Library;

/// <summary>A folder with original system files by logical path: a USB drive's, or the console's spare system copy.</summary>
public interface IOriginalsSource
{
    /// <summary>The file's size, -1 when there is none.</summary>
    long Length(string logical);

    FileBytes Read(string logical);
}

/// <summary>
/// Takes original system files from a source as what Restore defaults puts back. A file only counts when a catalog knows it: this
/// firmware's own by <see cref="ThemeApplier.ImportOriginal"/>, or, for the icon container and the backgrounds, another
/// firmware's (<see cref="ThemeApplier.ImportOtherFirmware"/>, <see cref="ThemeApplier.ImportOtherTexture"/>). Files are read one
/// at a time. One that fails is noted (<see cref="Error"/>) and the others go on.
/// </summary>
public sealed class OriginalsImport(ThemeApplier applier, StockCatalog stock, Func<IReadOnlyDictionary<string, (string Path, string Firmware)>> others)
{
    private IReadOnlyDictionary<string, (string Path, string Firmware)>? _others;

    /// <summary>Files taken as this firmware's originals, and those that already were.</summary>
    public int Imported { get; private set; }
    public int AlreadyThere { get; private set; }

    /// <summary>Files the source has that no catalog knows as an original.</summary>
    public int Wrong { get; private set; }

    /// <summary>Files taken from another firmware, and which one it was last.</summary>
    public int FromOther { get; private set; }
    public string? OtherFirmware { get; private set; }

    /// <summary>The first problem, naming the file; null when there was none.</summary>
    public string? Error { get; private set; }

    /// <summary>Whether the source had any file at all.</summary>
    public bool FoundAny => Imported + AlreadyThere + Wrong + FromOther > 0 || Error is not null;

    // The name the same background has on the other side of 13.00.
    private static string Sibling(string texture) => texture.EndsWith(".zst", StringComparison.Ordinal) ? texture[..^4] : texture + ".zst";

    /// <summary>True when the source had an original for <paramref name="logical"/>.</summary>
    public bool Take(string logical, IOriginalsSource source)
    {
        try
        {
            bool wrong = false;
            if (Try(logical, logical, source, ref wrong)) return true;
            if (StockCatalog.IsTexture(logical) && Try(logical, Sibling(logical), source, ref wrong)) return true;
            if (wrong) Wrong++;
        }
        catch (Exception ex) { Error ??= logical.Split('/').Last() + ": " + ex.Message; }
        return false;
    }

    // True when the source's file at <name> settled <logical>; <wrong> when there is one that is no known original.
    private bool Try(string logical, string name, IOriginalsSource source, ref bool wrong)
    {
        long size = source.Length(name);
        if (size < 0) return false;
        wrong = true;
        bool own = name == logical, foreign = logical.EndsWith(".rco", StringComparison.Ordinal) || StockCatalog.IsTexture(logical);
        long expected = stock.StockBytes(logical);
        bool fits = own && (expected <= 0 || size == expected);
        if (size > applier.MaxFileBytes || !fits && !foreign) return false;
        using FileBytes data = source.Read(name);
        ThemeApplier.OriginalImport result = fits ? applier.ImportOriginal(logical, data.Span) : ThemeApplier.OriginalImport.NotStock;
        if (result == ThemeApplier.OriginalImport.Imported) { Imported++; return true; }
        if (result == ThemeApplier.OriginalImport.AlreadyThere) { AlreadyThere++; return true; }
        if (result != ThemeApplier.OriginalImport.NotStock || !foreign) return false;
        _others ??= others();
        if (!_others.TryGetValue(ThemePack.Hash(data.Span), out var known) || known.Path != name) return false;
        result = StockCatalog.IsTexture(logical) ? applier.ImportOtherTexture(logical, name, data.Span) : applier.ImportOtherFirmware(logical, data.Span);
        if (result is not (ThemeApplier.OriginalImport.OtherFirmware or ThemeApplier.OriginalImport.AlreadyThere)) return false;
        FromOther++;
        OtherFirmware = known.Firmware;
        return true;
    }
}

/// <summary>
/// The console's spare system copy: a console keeps <c>/system_ex</c> twice and uses one of them; the other holds the firmware from
/// before the last update (or one prepared since). No theme tool writes to it, so it usually has the originals. The helper
/// (v12) mounts it read-only while the app looks.
/// </summary>
public interface ISpareSystem : IOriginalsSource
{
    /// <summary><see cref="SpareState.Read"/> when it is open, else why not (<paramref name="problem"/> in words).</summary>
    SpareState Open(out string? problem);

    void Close();
}

/// <summary>
/// What <see cref="SpareOriginals.Fetch"/> did. <see cref="Missing"/>: the files it looked for, by logical path;
/// <see cref="NotFound"/>: those of them it has no original of.
/// </summary>
public sealed record SpareResult(SpareState State, IReadOnlyList<string> Missing, IReadOnlyList<string> NotFound, int Found = 0, string? Problem = null);

/// <summary>
/// Restore defaults with the originals the console still has itself: files without a backup come from the spare system copy first
/// (issues #17 and #19: "there are no on-console backups"), then everything goes back as before.
/// </summary>
public static class SpareOriginals
{
    /// <summary>Takes the originals that <paramref name="parts"/> lack from <paramref name="spare"/>. Never throws: a restore goes on without.</summary>
    public static SpareResult Fetch(ThemeApplier applier, StockCatalog stock, ThemePart parts, ISpareSystem spare,
        Func<IReadOnlyDictionary<string, (string Path, string Firmware)>> others)
    {
        if (stock.Count == 0) return new SpareResult(SpareState.NoCatalog, [], []);
        List<string> missing = [];
        // Without a measured catalog a file that is not the expected original may be this firmware's own: it is looked for, but only
        // one that is known to be a theme's counts as missing.
        SpareResult Known(SpareResult result)
        {
            if (!stock.Assumed || result.NotFound.Count == 0) return result;
            List<string> themed = result.NotFound.Where(applier.ShowsTheme).ToList();
            var unclear = result.NotFound.Except(themed).ToHashSet(StringComparer.Ordinal);
            if (unclear.Count == 0) return result;
            SpareState state = result.State == SpareState.Read && result.Found == 0 && themed.Count == 0 ? SpareState.NoCatalog : result.State;
            return result with { State = state, NotFound = themed, Missing = result.Missing.Where(m => !unclear.Contains(m)).ToList() };
        }
        try
        {
            missing = applier.MissingOriginals(parts);
            missing.RemoveAll(applier.ImportShipped);   // needs no spare copy
            if (missing.Count == 0) return new SpareResult(SpareState.NotNeeded, missing, []);
            try
            {
                SpareState state = spare.Open(out string? problem);
                if (state != SpareState.Read) return Known(new SpareResult(state, missing, missing, Problem: problem));
                var import = new OriginalsImport(applier, stock, others);
                var notFound = new List<string>();
                for (int i = 0; i < missing.Count; i++)
                {
                    applier.Progress?.Report(ThemeApplier.StepRecover, i + 1, missing.Count);
                    if (!import.Take(missing[i], spare)) notFound.Add(missing[i]);
                }
                return Known(new SpareResult(SpareState.Read, missing, notFound, import.Imported + import.AlreadyThere + import.FromOther, import.Error));
            }
            finally { spare.Close(); }
        }
        catch (Exception ex)
        {
            var failed = new SpareResult(SpareState.Unavailable, missing, missing, Problem: ex.Message);
            try { return Known(failed); }
            catch { return stock.Assumed ? failed with { Missing = [], NotFound = [] } : failed; }   // unclear files are not called missing
        }
    }

    /// <summary><see cref="Fetch"/>, then <see cref="ThemeApplier.RestoreOriginals(ThemePart)"/>, with one message for both.</summary>
    public static (ApplyResult Result, SpareResult Spare) Restore(ThemeApplier applier, StockCatalog stock, ThemePart parts, ISpareSystem spare,
        Func<IReadOnlyDictionary<string, (string Path, string Firmware)>> others)
    {
        SpareResult found = Fetch(applier, stock, parts, spare, others);
        // With the old helper nothing was looked for yet: the notice asks for a restart instead.
        ApplyResult result = applier.RestoreOriginals(parts, found.State == SpareState.RestartNeeded ? null : found.NotFound);
        if (applier.NothingBackedUp)
            return (found.State == SpareState.NotNeeded
                ? new ApplyResult(true, L.T("Nothing to restore: there are no backups, and the system files the app knows are the originals already."), [])
                : new ApplyResult(false, RestoreLimits.NothingFound(found.State, found.Problem), []), found);
        string note = found.Found > 0 ? L.F("{0} original(s) came from the console’s spare system copy.", found.Found) + " " : "";
        if (found.Problem is { } problem) note += L.F("Spare system copy: {0}.", problem.TrimEnd('.')) + " ";
        return (note.Length > 0 ? result with { Message = note + result.Message } : result, found);
    }
}
