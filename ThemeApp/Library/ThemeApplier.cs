using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ProsperoThemes.Shared;

namespace ProsperoThemes.App.Library;

/// <summary>
/// The console file operations the applier needs. The production implementation is
/// <see cref="DeviceFiles"/>; tests substitute an in-memory fake. Paths are absolute console paths.
/// </summary>
public interface IDeviceFiles
{
    bool Exists(string path);

    /// <summary>Size of the file in bytes, -1 when there is none.</summary>
    long Length(string path);
    byte[] ReadAllBytes(string path);

    /// <summary>
    /// Lower-case hex SHA-256 of the file, streamed: the file is never held whole. Used to compare and verify
    /// files without a second copy in memory (the icon container is about 100 MB before firmware 13.00).
    /// </summary>
    string Hash(string path);
    void WriteAllBytes(string path, byte[] data);

    /// <summary>Renames <paramref name="from"/> to <paramref name="to"/>, replacing the destination.</summary>
    void Move(string from, string to);
    void DeleteFile(string path);
    void CreateDirectoryRecursive(string path);
    void RemountSystemExRw();

    /// <summary>Names of the sub-folders of <paramref name="path"/> (only /user/app/ and /user/appmeta/ are asked).</summary>
    IReadOnlyList<string> ListDirectories(string path);

    /// <summary>
    /// The whole file, which the caller disposes. For files that may be large: the console keeps a large one outside the
    /// managed heap (<see cref="FileBytes"/>). By default a managed copy from <see cref="ReadAllBytes"/>.
    /// </summary>
    FileBytes ReadFile(string path) => FileBytes.Of(ReadAllBytes(path));

    /// <summary><see cref="WriteAllBytes"/> from any memory, such as a <see cref="FileBytes"/>. By default through a managed copy.</summary>
    void WriteFile(string path, ReadOnlySpan<byte> data) => WriteAllBytes(path, data.ToArray());

    /// <summary>
    /// Bytes free for a new file next to <paramref name="path"/> (on its filesystem), or -1 when unknown. By default
    /// unknown: then nothing is checked.
    /// </summary>
    long FreeBytes(string path) => -1;

    /// <summary>
    /// Whether <see cref="PatchFile"/> works. The helper does it from v11; by default not, then a file is only ever
    /// replaced through a new ".tmp".
    /// </summary>
    bool CanPatch => false;

    /// <summary>Whether the titles' tile icons can be written (ThemeHelper v13); an older helper refuses their paths.</summary>
    bool WritesTitleIcons => true;

    /// <summary>
    /// Overwrites <paramref name="data"/> at <paramref name="offset"/> of an existing file, which keeps its size. Needs no
    /// free space, unlike <see cref="WriteFile"/> plus <see cref="Move"/> (issue #13).
    /// </summary>
    void PatchFile(string path, long offset, ReadOnlySpan<byte> data) => throw new NotSupportedException("this device cannot patch files in place");
}

/// <summary>
/// A whole file's bytes from <see cref="IDeviceFiles.ReadFile"/>; the reader disposes them. On the console a large file
/// sits outside the managed heap: the icon container is about 100 MB before firmware 13.00, and inside the 256 MiB heap
/// one such array could fail and a second one in a row did (issue #13, "Arg_OutOfMemoryException" on 12.40).
/// </summary>
public abstract class FileBytes : IDisposable
{
    public abstract Span<byte> Span { get; }

    public int Length => Span.Length;

    public abstract void Dispose();

    /// <summary>Bytes in a managed array; disposing them does nothing.</summary>
    public static FileBytes Of(byte[] data) => new Managed(data);

    private sealed class Managed(byte[] data) : FileBytes
    {
        public override Span<byte> Span => data;
        public override void Dispose() { }
    }
}

/// <summary>Outcome of an apply or restore.</summary>
/// <param name="Success">Whether every target was written and verified.</param>
/// <param name="Message">Human-readable summary, or the failure reason including rollback status.</param>
/// <param name="Written">
/// On success, the device paths written. On failure, the device paths that still hold pack (or restored)
/// bytes because they could not be rolled back; empty when nothing was left changed.
/// </param>
public sealed record ApplyResult(bool Success, string Message, IReadOnlyList<string> Written);

/// <summary>
/// What a running apply or restore is doing, for the app's progress notice. Called on the thread the applier runs on,
/// once as each file of a step starts. An interface rather than a delegate, like the other worker hooks.
/// </summary>
public interface IApplyProgress
{
    /// <summary>File <paramref name="index"/> (from 1) of <paramref name="total"/> of <paramref name="step"/> starts.</summary>
    void Report(string step, int index, int total);
}

/// <summary>
/// Applies a theme pack to the console, or restores the on-console originals. Mirrors DevProbe/apply-pack.ps1:
/// validate, resolve, remount, back up once, write <c>.tmp</c>, rename, read back and compare hashes, then
/// record state.
/// </summary>
public sealed class ThemeApplier
{
    /// <summary>Folder under the data root holding the original files, keyed by logical path.</summary>
    public const string BackupFolder = "backup/original";

    /// <summary>
    /// One logical path per line for every file under <see cref="BackupFolder"/>. Kept because an app module
    /// cannot list directories under /data (getdents answers EINVAL), so the backups are found through it.
    /// </summary>
    public const string BackupIndex = "backup/index.txt";

    /// <summary>
    /// "sha256 path" per line: what the app last wrote to each console file. A live file that matches neither
    /// this nor its backup was replaced by someone else, normally a system update (or Sony's servers, which
    /// update the /mnt/rnps bundles on their own); then the backup is out of date, see <see cref="Refreshed"/>.
    /// </summary>
    public const string WrittenRecord = "backup/written.txt";

    /// <summary>
    /// "sha256 logical" per line: the hash of each original the app backed up or put back. It outlives a deleted
    /// backup, so a file that still matches is known to be the original, also one the app wrote itself (a restore
    /// records its write in <see cref="WrittenRecord"/> as well).
    /// </summary>
    public const string OriginalsRecord = "backup/originals.txt";

    /// <summary>
    /// Pictures found in the backups of several titles at once, so a theme's (<see cref="SharedTitles"/>), by the title they were found
    /// at. Kept, because after the others are put right the last such backup is no longer like another one.
    /// </summary>
    public const string TitlePicturesRecord = "backup/title-pictures.txt";

    /// <summary>Where a backup goes when the system replaced its file: <c>backup/replaced/&lt;time&gt;/&lt;logical&gt;</c>.</summary>
    public const string ReplacedFolder = "backup/replaced";

    /// <summary>
    /// Another firmware's original icon container, brought in by <see cref="ImportOtherFirmware"/>, as the icons and clips
    /// Restore defaults puts back by name: <c>backup/other-firmware/&lt;logical&gt;.p5stock</c>.
    /// </summary>
    public const string OtherFirmwareFolder = "backup/other-firmware";

    private readonly IDeviceFiles _files;
    private readonly string _dataRoot;
    // Seconds since 1970-01-01 UTC. Deliberately not a Func<DateTime>: in the native build that delegate
    // keeps a boxed DateTime and with it the time-zone loader, which needs runtime file calls (getegid,
    // seteuid) the console does not provide, so the app would not link.
    private readonly Func<long> _clock;

    /// <summary>
    /// Whether an <see cref="AssetRoots.AllAppsBackground"/> target reaches titles that ship their own entry
    /// background. Off by default: then a theme's background only shows on titles without one (through
    /// <c>bg_hub_default</c>), and every other title keeps its own artwork. A user setting in the app.
    /// </summary>
    public bool IncludeAllApps { get; init; }

    /// <summary>
    /// Whether an apply keeps what earlier themes changed and this one does not write, so themes combine (a
    /// background theme, then an icon theme). Off: every apply starts from the defaults, so themes replace each
    /// other. Icons in the same container combine too: the new ones are patched onto the container as the app
    /// last wrote it. A user setting in the app, which keeps by default.
    /// </summary>
    public bool KeepEarlierThemes { get; init; }

    /// <summary>
    /// The parts of a theme an apply writes (<see cref="ThemeParts.Of"/>); targets of other parts are left out as if the
    /// pack did not have them. The user picks them when applying; sounds are left out by default when they are turned off.
    /// </summary>
    public ThemePart Parts { get; init; } = ThemePart.All;

    /// <summary>
    /// The console's system software version as it reports it (e.g. "13.000.000"), recorded in state.json.
    /// Null when not known (PC tests). It decides nothing: every check compares the console's own files.
    /// </summary>
    public string? Firmware { get; init; }

    /// <summary>
    /// The library path of the pack an apply or restore works on, recorded in <see cref="Look"/> so the look can be
    /// applied again or saved as a theme. Null when not known (PC tests that do not ask).
    /// </summary>
    public string? SourcePath { get; init; }

    /// <summary>
    /// Largest console file the applier reads or writes as a whole: ThemeHelper's write limit (MaxWrite, the same
    /// number). A larger file is left alone without being read; the app cannot have written it, so it still holds
    /// its original. The icon container is about 100 MB on firmware before 13.00: the applier reads whole files as
    /// <see cref="FileBytes"/> (outside the managed heap on the console), holds one copy of a file at a time and
    /// compares and verifies by streamed hashes (<see cref="IDeviceFiles.Hash"/>), because the heap could not hold it.
    /// </summary>
    public long MaxFileBytes { get; init; } = 160L * 1024 * 1024;

    /// <summary>
    /// How loud the theme's UI sounds (<see cref="ThemePack.VagLayer"/> targets) play, as an amplitude from 0 (silent) to 1
    /// (as the theme made them, which is written byte for byte). A lower value decodes each sound, scales it and
    /// encodes it again (<see cref="VagCodec.ScaleVolume"/>) just before it is patched into the container. The
    /// written and verified file is the container, so verification and <see cref="WrittenRecord"/> hold what was
    /// really written. Sounds that are whole files (music) are not changed.
    /// </summary>
    public double UiSoundVolume { get; init; } = 1.0;

    /// <summary>
    /// The stock hashes of this firmware (<see cref="StockCatalog"/>): a file with a catalog hash is the console's
    /// original only when it matches it. Empty: only <see cref="WrittenRecord"/> tells a theme's file from an original.
    /// </summary>
    public StockCatalog Stock { get; init; } = StockCatalog.Empty;

    /// <summary>
    /// How loud the theme's home music (a whole <c>bgm_*.at9</c> file) plays, as an amplitude from 0 to 1 (as the theme
    /// made it, written byte for byte). A lower value decodes the music, scales it and encodes it again
    /// (<see cref="Atrac9Codec.ScaleVolume"/>) just before it is written; that takes seconds per minute of music, reported
    /// as <see cref="StepMusic"/>. Music the codec cannot read is written as it is, with a note.
    /// </summary>
    public double MusicVolume { get; init; } = 1.0;

    /// <summary>
    /// The piece a file is compared in when it is written in place (<see cref="WriteInPlace"/>): only pieces that differ are
    /// sent, and neighbouring ones together up to <see cref="PatchRunBytes"/> in one patch.
    /// </summary>
    public int PatchChunkBytes { get; init; } = 1024 * 1024;

    /// <summary>The most one in-place patch carries (ThemeHelper accepts 32 MiB).</summary>
    public int PatchRunBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    /// Logical paths of files this run found changed with no original on the console: the backup is gone and the
    /// live file is a theme's (<see cref="WrittenRecord"/> or <see cref="Stock"/> says so), and there is no shipped
    /// copy to take instead. An apply still writes them; a restore leaves them as they are and names them.
    /// </summary>
    public List<string> NoOriginal { get; } = new();

    /// <summary>Told as each file of each step starts (backing up, resetting, writing, restoring). Null: nobody asks.</summary>
    public IApplyProgress? Progress { get; init; }

    /// <summary>Step names <see cref="Progress"/> reports.</summary>
    public const string StepBackup = "Backing up", StepReset = "Resetting", StepWrite = "Writing", StepRestore = "Restoring",
        StepMusic = "Music volume", StepCheck = "Checking", StepRecover = "Recovering";

    /// <summary>
    /// Targets the last plan could not place: a per-app background for a title without one, a file this console
    /// does not have, or a payload in another size or format than the console's file (another firmware).
    /// </summary>
    public List<string> Skipped { get; } = new();

    /// <summary>
    /// Logical paths whose backup the last operation replaced with the console's current file, because the system
    /// had replaced that file since the app last wrote it. The old backups are kept under <see cref="ReplacedFolder"/>.
    /// </summary>
    public List<string> Refreshed { get; } = new();

    // What PutBackByName brought back in this apply, for its message.
    private string _putBack = "";
    // How many backgrounds came back from another firmware's original (ImportOtherTexture).
    private int _putBackTextures;

    private Dictionary<string, string>? _written;
    private Dictionary<string, string>? _originals;
    private Dictionary<string, string>? _titlePictures;
    // During a restore: the hashes SharedTitles took, by path, so that RestoreOne does not read the same 8 MB again. Each is used once.
    private Dictionary<string, string>? _titleHashes;
    // The hashes two or more system tile backgrounds share (StockLook), among the backups and among the live files; found
    // once per operation, the live ones before anything is written.
    private HashSet<string>? _sharedBackupTiles, _sharedLiveTiles;
    // The same for the titles' own backgrounds (SharedTitles).
    private HashSet<string>? _sharedBackupTitles, _sharedLiveTitles;
    // Where each named icon or sound of the current apply sits in its container, found in the stock copy by Prepare.
    // Rate is a sound's sample rate (0 for an icon).
    private readonly Dictionary<(string Device, string Layer, string Resource), (int Offset, int Length, int Rate)> _slots = new();

    public ThemeApplier(IDeviceFiles files, Func<long> unixSecondsClock, string dataRoot = "/data/prospero-themes")
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _dataRoot = dataRoot.TrimEnd('/');
        _clock = unixSecondsClock ?? throw new ArgumentNullException(nameof(unixSecondsClock));
    }

    /// <summary>One theme of a look for <see cref="ApplyLook"/>: its pack, where it is in the library and the parts of it that show.</summary>
    public sealed record Layer(ThemePack Pack, string Source, ThemePart Parts);

    /// <summary>Replaces every target of <paramref name="pack"/> with its payload.</summary>
    public ApplyResult Apply(ThemePack pack) => Apply([new Layer(pack, SourcePath ?? "", Parts)], KeepEarlierThemes)!;

    /// <summary>
    /// Applies a whole look from the defaults in one pass: the same files as applying its themes one after another with
    /// <see cref="KeepEarlierThemes"/>, bottom first, but each file is backed up, written and checked once. Where several themes have
    /// a file, the top one whose file fits this console wins. <see cref="Parts"/>, <see cref="SourcePath"/> and
    /// <see cref="KeepEarlierThemes"/> are the layers' own. Null, with nothing written, for a look that has to go theme by theme:
    /// a pack that puts original icons and sounds back, or a whole container under or over single icons.
    /// </summary>
    public ApplyResult? ApplyLook(IReadOnlyList<Layer> layers) => Apply(layers, keepEarlier: false);

    private ApplyResult? Apply(IReadOnlyList<Layer> layers, bool keepEarlier)
    {
        // The stock copies of the containers with named icons or sounds, until each is written.
        Dictionary<string, FileBytes>? containers = null;
        try
        {
            foreach (Layer layer in layers)
            {
                PackReport report = layer.Pack.Validate();
                if (report.HasErrors)
                    return Fail((layers.Count > 1 ? L.F("“{0}”", layer.Pack.Manifest.Name) + ": " : "")
                        + L.F("pack is invalid, nothing was written: {0}", string.Join("; ", report.Errors.Select(e => e.Message))));
            }

            if (!TryPlan(layers, out List<Plan> plans, out string planError))
                return Fail(planError + ". " + L.T("Nothing was written."));
            if (layers.Count > 1 && !Mergeable(plans))
                return null;
            Refreshed.Clear();
            NoOriginal.Clear();
            _sharedBackupTiles = _sharedLiveTiles = null;
            _sharedBackupTitles = _sharedLiveTitles = null;
            _putBack = "";

            // Before anything on the system side is written: every target is backed up and its payload is checked
            // against the console's own file, so a target that does not fit is skipped instead of failing halfway.
            try
            {
                containers = Prepare(plans, keepEarlier);
            }
            catch (Exception ex)
            {
                return Fail(L.F("preparing the backups failed, nothing was written: {0}", ex.Message));
            }
            if (plans.Count == 0)
                return Fail(L.F("nothing in this theme fits this console, so nothing was written. Skipped: {0}", string.Join("; ", Skipped)));
            if (Unroomy(plans) is { } room)
                return Fail(room + ". " + L.T("Nothing was written."));

            try
            {
                _files.RemountSystemExRw();
            }
            catch (Exception ex)
            {
                return Fail(L.F("remount failed, nothing was written: {0}", ex.Message));
            }

            // Unless earlier themes are kept, every theme starts from the defaults: what an earlier theme changed
            // and this one does not write goes back to its original first, so themes replace each other instead
            // of stacking. Files that already hold their original are left alone, and so are files the system
            // replaced meanwhile.
            var planned = new HashSet<string>(plans.Select(p => p.Device), StringComparer.Ordinal);
            var reset = new List<string>();
            List<(string Device, string Backup, string Logical)> earlier =
                keepEarlier ? [] : BackedUp().Where(b => !planned.Contains(b.Device)).ToList();
            int resetIndex = 0;
            foreach (var (device, backup, logical) in earlier)
            {
                Progress?.Report(StepReset, ++resetIndex, earlier.Count);
                if (!_files.Exists(device) || _files.Length(device) > MaxFileBytes)
                    continue;
                try
                {
                    // Compared by streamed hashes; only the copy that is written or kept is read whole.
                    string liveHash = _files.Hash(device), originalHash = _files.Hash(backup);
                    if (liveHash == originalHash)
                        continue;
                    if (IsReplaced(device, liveHash))
                    {
                        RefreshFromLive(logical, backup, device);
                        continue;
                    }
                    using (FileBytes original = _files.ReadFile(backup))
                        WriteVerified(device, original.Span, originalHash);
                    reset.Add(device);
                }
                catch (Exception ex)
                {
                    return new ApplyResult(false,
                        L.F("Could not put {0} back to its default ({1}), so the theme was not applied.", device, ex.Message) + " " +
                        L.F("{0} other file(s) were already back to default.", reset.Count),
                        reset);
                }
            }

            var touched = new List<Plan>();
            Plan? current = null;
            try
            {
                List<IGrouping<string, Plan>> files = plans.GroupBy(p => p.Device, StringComparer.Ordinal).ToList();
                for (int i = 0; i < files.Count; i++)
                {
                    IGrouping<string, Plan> file = files[i];
                    Progress?.Report(StepWrite, i + 1, files.Count);
                    var patches = file.Where(p => ThemePack.IsPatchLayer(p.Target.Layer)).ToList();
                    foreach (Plan plan in file.Where(p => !ThemePack.IsPatchLayer(p.Target.Layer)))
                    {
                        current = plan;
                        byte[] payload = PayloadFor(plan);
                        byte[] music = MusicAtVolume(plan, payload);
                        WriteVerified(plan.Device, music, Converted(plan) || music != payload ? ThemePack.Hash(music) : plan.Target.Sha256,
                            () => touched.Add(plan));
                        if (IsFirmwaresOwn(plan)) NoOriginal.Remove(plan.Logical);
                    }
                    if (patches.Count == 0)
                        continue;

                    // Named icons and sounds inside one container: patched onto the stock copy from the backup, so a
                    // second theme replaces the first one's, or with KeepEarlierThemes onto the copy the app last
                    // wrote, so they combine. Icons and sounds of one container go in one write, so neither undoes
                    // the other. The slots were found in the stock copy; a patch keeps every slot where it is. Taken
                    // out of the dictionary and let go after this write, so no copy of it outlives it.
                    current = patches[0];
                    using FileBytes container = containers[patches[0].Device];
                    containers.Remove(patches[0].Device);
                    foreach (Plan patch in patches)
                    {
                        if (patch.Target.Layer == ThemePack.StockLayer)
                            continue;   // already in the copy: Prepare wrote them to check the result
                        (int offset, int length, int rate) = _slots[(patch.Device, patch.Target.Layer, patch.Target.Resource!)];
                        byte[] fitted = patch.Target.Layer == ThemePack.VagLayer
                            ? RcoVag.Fit(SoundAtVolume(patch.Payload), container.Span.Slice(offset, length), rate)
                            : RcoSvg.Fit(patch.Payload, length);
                        fitted.CopyTo(container.Span[offset..]);
                    }
                    WriteVerified(patches[0].Device, container.Span, ThemePack.Hash(container.Span), () => touched.Add(patches[0]));
                }
            }
            catch (Exception ex)
            {
                // The rollback reads each original whole: no stock container may still be held next to it.
                Release(containers);
                return RollBack(current?.Target.Path ?? L.T("(unknown target)"), ex.Message, touched);
            }

            var written = plans.Select(p => p.Device).ToList();
            try
            {
                WriteState("apply", PackOf(layers[^1].Pack.Manifest), plans.Select(p => (p.Device, p.Backup)));
            }
            catch (Exception ex)
            {
                return new ApplyResult(false,
                    L.F("Applied and verified {0} target(s), but state.json could not be written: {1}", written.Count, ex.Message),
                    written);
            }
            List<LookLayer>? look = keepEarlier ? ReadLook() : null;
            foreach (Layer layer in layers)
            {
                ThemePackManifest shown = layer.Pack.Manifest;
                look = Look.Applied(look, new LookLayer(layer.Source, shown.Id, shown.Name, layer.Parts & ThemeParts.In(shown)), combine: look is not null);
            }
            WriteLook(look!);

            string skipped = Skipped.Count == 0 ? "" : " " + L.F("Skipped: {0}.", string.Join("; ", Skipped));
            string defaults = reset.Count == 0 ? "" : L.F("Put {0} earlier change(s) back to default.", reset.Count) + " ";
            return new ApplyResult(true,
                (ApplyRestartNote(plans, reset) + RefreshedNote() + _putBack + defaults + L.F("Applied and verified {0} target(s).", written.Count) + skipped).TrimEnd(), written);
        }
        catch (Exception ex)
        {
            return Fail(L.F("apply failed: {0}", ex.Message));
        }
        finally
        {
            _unpacked = null;
            ForgetDxt1();
            if (containers is not null) Release(containers);
        }
    }

    /// <summary>
    /// Why a file of <paramref name="plans"/> would not fit next to its old one, or null. Each write needs room for its
    /// whole new file before the old one goes, so this catches what can never fit (a 106 MB icon container on a full
    /// /system_ex) before anything is written; the check before each write (<see cref="EnsureRoom"/>) stays the rule.
    /// </summary>
    private string? Unroomy(List<Plan> plans)
    {
        var freeIn = new Dictionary<string, long>(StringComparer.Ordinal);   // one question per folder
        foreach (IGrouping<string, Plan> file in plans.GroupBy(p => p.Device, StringComparer.Ordinal))
        {
            Plan plan = file.First();
            // A container patch, an unpacked background and a DXT1 title background keep the console file's size; other payloads are their own.
            long bytes = Converted(plan) || file.Any(p => ThemePack.IsPatchLayer(p.Target.Layer))
                ? _files.Length(plan.Device)
                : plan.Payload.Length;
            string folder = ParentOf(plan.Device);
            if (!freeIn.TryGetValue(folder, out long free)) freeIn[folder] = free = _files.FreeBytes(plan.Device);
            // No room for a new file is no problem for a file of the same size on a device that can patch (WriteInPlace).
            if (free >= 0 && free < bytes + SpaceMargin && !CanWriteInPlace(plan.Device, bytes))
                return NoRoom(plan.Device, bytes, free);
        }
        return null;
    }

    private static void Release(Dictionary<string, FileBytes> containers)
    {
        foreach (FileBytes container in containers.Values) container.Dispose();
        containers.Clear();
    }

    /// <summary>Puts every target of <paramref name="pack"/> back to its on-console original.</summary>
    public ApplyResult Restore(ThemePack pack)
    {
        try
        {
            PackReport report = pack.Validate();
            if (report.HasErrors)
                return Fail(L.F("pack is invalid, nothing was written: {0}", string.Join("; ", report.Errors.Select(e => e.Message))));

            if (!TryPlan([new Layer(pack, SourcePath ?? "", Parts)], out List<Plan> plans, out string planError))
                return Fail(planError + ". " + L.T("Nothing was written."));
            Refreshed.Clear();
            NoOriginal.Clear();
            _sharedBackupTiles = _sharedLiveTiles = null;
            _sharedBackupTitles = _sharedLiveTitles = null;

            // One plan per file: the icons of one container share it.
            plans = plans.GroupBy(p => p.Device, StringComparer.Ordinal).Select(g => g.First()).ToList();
            foreach (Plan plan in plans)
            {
                if (!_files.Exists(plan.Backup))
                    return Fail(L.F("no on-console backup at {0} for {1}, so nothing was written.", plan.Backup, plan.Target.Path));
            }

            try
            {
                _files.RemountSystemExRw();
            }
            catch (Exception ex)
            {
                return Fail(L.F("remount failed, nothing was written: {0}", ex.Message));
            }

            var restored = new List<string>();
            for (int i = 0; i < plans.Count; i++)
            {
                Plan plan = plans[i];
                Progress?.Report(StepRestore, i + 1, plans.Count);
                try
                {
                    if (_files.Length(plan.Device) > MaxFileBytes) continue;   // never written by the app
                    if (RestoreOne(plan.Device, plan.Backup, plan.Logical))
                        restored.Add(plan.Device);
                }
                catch (Exception ex)
                {
                    return new ApplyResult(false,
                        L.F("Restore stopped at {0}: {1}.", plan.Target.Path, ex.Message) + " " +
                        L.F("{0} target(s) were restored before it and are listed in Written; no rollback is attempted.", restored.Count),
                        restored);
                }
            }

            try
            {
                WriteState("restore", PackOf(pack.Manifest), plans.Select(p => (p.Device, p.Backup)));
            }
            catch (Exception ex)
            {
                return new ApplyResult(false,
                    L.F("Restored and verified {0} target(s), but state.json could not be written: {1}", restored.Count, ex.Message),
                    restored);
            }
            if (SourcePath is { Length: > 0 } source && ReadLook() is { } look) WriteLook(Look.WithoutPack(look, source));

            return new ApplyResult(true, RestartNote(restored) + RefreshedNote() + L.F("Restored and verified {0} target(s).", restored.Count), restored);
        }
        catch (Exception ex)
        {
            return Fail(L.F("restore failed: {0}", ex.Message));
        }
    }

    /// <summary>
    /// Puts back every file that has an on-console backup, whichever pack replaced it. Walks the backup
    /// index rather than one pack's targets, so applying A, then B, then restoring leaves nothing of A.
    /// Backups whose path no longer maps to a theme root are skipped; one failure does not stop the rest.
    /// </summary>
    public ApplyResult RestoreOriginals() => RestoreOriginals(ThemePart.All);

    /// <summary>
    /// Puts back the backed-up files of <paramref name="parts"/> (by <see cref="ThemeParts.OfLogical"/>); with every part
    /// the same as <see cref="RestoreOriginals()"/>. The system icons and the UI sounds share one container, so either of
    /// them brings back both, the music too. Some parts leave the theme applied (state "restore-parts" keeps its pack)
    /// unless the look shows nothing any more.
    /// </summary>
    /// <param name="notFound">
    /// Files known to be changed that no original was found for (<see cref="SpareOriginals"/>): the ones this restore has no backup,
    /// record or replacement of are listed in <see cref="NoOriginal"/> too.
    /// </param>
    public ApplyResult RestoreOriginals(ThemePart parts, IReadOnlyList<string>? notFound = null)
    {
        bool all = (parts & ThemePart.All) == ThemePart.All;
        if ((parts & (ThemePart.Icons | ThemePart.Sounds)) != 0) parts |= ThemePart.Icons | ThemePart.Sounds;
        NothingBackedUp = false;
        try
        {
            List<(string Device, string Backup, string Logical)> plans = BackedUp();
            List<(string Device, string Logical)> orphans = WithoutBackup(plans);
            if (!all)
            {
                plans = plans.Where(p => (ThemeParts.OfLogical(p.Logical) & parts) != 0).ToList();
                orphans = orphans.Where(p => (ThemeParts.OfLogical(p.Logical) & parts) != 0).ToList();
            }
            if (plans.Count == 0 && orphans.Count == 0)
            {
                NothingBackedUp = true;
                NoOriginal.Clear();
                NoOriginal.AddRange(notFound ?? []);
                return Fail(all ? L.T("there are no on-console backups, so nothing was written.")
                    : L.T("nothing of the chosen parts has a backup, so nothing was written."));
            }
            Refreshed.Clear();
            NoOriginal.Clear();
            _putBack = "";
            _putBackTextures = 0;
            _titleHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            _sharedBackupTiles = _sharedLiveTiles = null;
            _sharedBackupTitles = _sharedLiveTitles = null;
            // The pack the state names, read before the state is written again.
            StatePack? kept = all ? null : ReadStatePack();
            List<LookLayer>? look = ReadLook();

            try
            {
                _files.RemountSystemExRw();
            }
            catch (Exception ex)
            {
                return Fail(L.F("remount failed, nothing was written: {0}", ex.Message));
            }

            var restored = new List<string>();
            var errors = new List<string>();
            int missing = 0;
            int index = 0;
            int total = plans.Count + orphans.Count;
            foreach (var (device, backup, logical) in plans)
            {
                Progress?.Report(StepRestore, ++index, total);
                try
                {
                    // A per-app image of a title that was deleted since: nothing to put back.
                    if (!_files.Exists(device)) { missing++; continue; }
                    if (_files.Length(device) > MaxFileBytes) continue;   // never written by the app
                    if (RestoreOne(device, backup, logical))
                        restored.Add(device);
                }
                catch (Exception ex)
                {
                    errors.Add($"{device}: {ex.Message}");
                }
            }
            foreach (var (device, logical) in orphans)
            {
                Progress?.Report(StepRestore, ++index, total);
                try
                {
                    if (!_files.Exists(device)) { missing++; continue; }
                    if (_files.Length(device) > MaxFileBytes) continue;
                    if (RestoreWithoutBackup(device, logical))
                        restored.Add(device);
                }
                catch (Exception ex)
                {
                    errors.Add($"{device}: {ex.Message}");
                }
            }

            var visited = new HashSet<string>(plans.Select(p => p.Logical).Concat(orphans.Select(o => o.Logical)), StringComparer.Ordinal);
            foreach (string logical in notFound ?? [])
                // A tile icon counts even when its backup went back: that backup is no known original either.
                if ((visited.Add(logical) || Stock.IsTile(logical)) && !NoOriginal.Contains(logical)) NoOriginal.Add(logical);

            List<LookLayer> left = all || look is null ? new List<LookLayer>() : Look.Without(look, parts);
            try
            {
                // Some parts: the theme stays applied with what is left of it, unless the look shows nothing any more. When nothing
                // of it is left but earlier themes still show, the top one of those is the applied one.
                if (kept is { } gonePack && left.Count > 0 && !left.Exists(l => l.Id == gonePack.Id))
                    kept = new StatePack(left[^1].Id, left[^1].Name, "");
                if (all) WriteState("restore-originals", null, plans.Select(p => (p.Device, p.Backup)));
                else WriteState("restore-parts", look is not null && left.Count == 0 ? null : kept, plans.Select(p => (p.Device, p.Backup)));
            }
            catch (Exception ex)
            {
                errors.Add($"state.json: {ex.Message}");
            }
            if (all || look is not null) WriteLook(left);

            string gone = missing == 0 ? "" : " " + L.F("{0} file(s) no longer exist on the console and were left out.", missing);
            string done = all ? L.F("Restored and verified {0} original(s).", restored.Count) : L.F("Restored and verified {0} original(s) of {1}.", restored.Count, string.Join(", ", ThemeParts.List(parts & ThemePart.All).ConvertAll(p => L.T(ThemeParts.Label(p)))));
            return errors.Count == 0
                ? new ApplyResult(true, NoOriginalNote() + RestartNote(restored) + RefreshedNote() + _putBack + PutBackTexturesNote() + done + gone, restored)
                : new ApplyResult(false,
                    NoOriginalNote() + RestartNote(restored) + L.F("Restored {0} of {1} original(s); failed: {2}.", restored.Count, total, string.Join("; ", errors)), restored);
        }
        catch (Exception ex)
        {
            return Fail(L.F("restore failed: {0}", ex.Message));
        }
    }

    /// <summary>True when the last <see cref="RestoreOriginals(ThemePart)"/> wrote nothing because nothing it covers was ever backed up.</summary>
    public bool NothingBackedUp { get; private set; }

    /// <summary>
    /// The catalog's files of <paramref name="parts"/> that are not this firmware's original on the console and have no backup
    /// that is: what Restore defaults cannot bring back on its own (<see cref="SpareOriginals"/> looks for them). A file that already
    /// shows another firmware's original is not one of them. Reads only.
    /// </summary>
    public List<string> MissingOriginals(ThemePart parts)
    {
        if ((parts & (ThemePart.Icons | ThemePart.Sounds)) != 0) parts |= ThemePart.Icons | ThemePart.Sounds;
        var missing = new List<string>();
        List<string> paths = Stock.Paths.Where(p => (ThemeParts.OfLogical(p) & parts) != 0).ToList();
        for (int i = 0; i < paths.Count; i++)
        {
            Progress?.Report(StepCheck, i + 1, paths.Count);
            string logical = paths[i];
            if (!Stock.TryStock(logical, out string stock) || !AssetRoots.TryResolve(logical, out string device, out _)) continue;
            string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
            long expected = Stock.StockBytes(logical), kept = _files.Length(backup);
            if (kept >= 0 && (expected <= 0 || kept == expected) && _files.Hash(backup) == stock) continue;
            long size = _files.Length(device);
            if (size < 0 || size > MaxFileBytes) continue;
            string live = _files.Hash(device);
            if (live == stock) continue;
            string other = OtherFirmwarePath(logical);
            if (StockCatalog.IsTexture(logical) && _files.Exists(other) && _files.Hash(other) == live) continue;
            missing.Add(logical);
        }
        if ((parts & ThemePart.Tiles) != 0)
            foreach (string logical in Stock.Tiles)
            {
                if (!AssetRoots.TryResolve(logical, out string device, out _)) continue;
                device = OnDevice(_files, logical, device);   // a console without the live copy shows the shipped one (issue 25)
                string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
                if (_files.Exists(backup) && Stock.IsOriginal(logical, _files.Hash(backup))) continue;
                if (!_files.Exists(device) || _files.Length(device) > MaxFileBytes || Stock.IsOriginal(logical, _files.Hash(device))) continue;
                missing.Add(logical);
            }
        return missing;
    }

    /// <summary>
    /// Takes the firmware's own copy of a tile icon (<see cref="AssetRoots.Shipped"/>) as its backup when that copy is a known
    /// original. False when a theme changed that one too, and for any other file. Only the backup folder is written.
    /// </summary>
    public bool ImportShipped(string logical)
    {
        if (!Stock.IsTile(logical) || !AssetRoots.Shipped(logical, out _, out string shipped) || !_files.Exists(shipped)
            || _files.Length(shipped) > MaxFileBytes || !Stock.IsOriginal(logical, _files.Hash(shipped)))
            return false;
        using FileBytes data = _files.ReadFile(shipped);
        return ImportOriginal(logical, data.Span, firmwares: true) is OriginalImport.Imported or OriginalImport.AlreadyThere;
    }

    /// <summary>What <see cref="ImportOriginal"/> did with a file.</summary>
    public enum OriginalImport { Imported, AlreadyThere, NotListed, NotStock, OtherFirmware }

    /// <summary>
    /// Takes <paramref name="data"/> as the backup of <paramref name="logical"/> when it is this firmware's stock file: the
    /// catalog (<see cref="Stock"/>) lists the path, the console has a file for it, and size and SHA-256 match. Then a later
    /// Restore defaults puts it back, also where the app's own backup was made from a theme's file (one another tool, or
    /// a theme before a factory reset, left on the console). A different backup is kept under <see cref="ReplacedFolder"/>.
    /// Only the backup folder is written; the console's own files are left to the restore.
    /// </summary>
    /// <remarks>
    /// With a catalog that is only assumed from firmware on one side, the file may be another firmware's while the console has its
    /// own: then it is only taken when the console shows a theme's file and has no backup that could be the original.
    /// <paramref name="firmwares"/> says that the running firmware itself brought the file.
    /// </remarks>
    public OriginalImport ImportOriginal(string logical, ReadOnlySpan<byte> data, bool firmwares = false)
    {
        if (!Stock.TryStock(logical, out _) && !Stock.IsTile(logical) || !AssetRoots.TryResolve(logical, out _, out _))
            return OriginalImport.NotListed;
        long bytes = Stock.StockBytes(logical);
        string stock = ThemePack.Hash(data);
        if (bytes > 0 && data.Length != bytes || !Stock.IsOriginal(logical, stock)) return OriginalImport.NotStock;
        if (Stock.Assumed && !Stock.Between && !firmwares && !(ShowsTheme(logical) && !HasOwnBackup(logical, stock))) return OriginalImport.NotStock;
        string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
        OriginalImport result = OriginalImport.Imported;
        if (_files.Exists(backup))
        {
            if (_files.Hash(backup) == stock) result = OriginalImport.AlreadyThere;
            else
            {
                string stamp = FormatUtc(_clock()).Replace(":", "").Replace("-", "");
                string aside = $"{_dataRoot}/{ReplacedFolder}/{stamp}/{logical}";
                _files.CreateDirectoryRecursive(ParentOf(aside));
                _files.Move(backup, aside);
            }
        }
        if (result == OriginalImport.Imported) WriteBackup(logical, backup, data);
        else RecordOriginal(logical, stock);
        _proven[logical] = true;
        AddToIndex(logical);
        return result;
    }

    /// <summary>
    /// Keeps <paramref name="data"/>, another firmware's original icon container (the caller checked it against that
    /// firmware's catalog), as the source Restore defaults puts back icons and sounds from by name
    /// (<see cref="RcoStock.PutBackByName"/>), the way a theme with the original icons and sounds does. Its bytes are never
    /// written over this console's container: the layout differs between firmware. Only the data root is written.
    /// </summary>
    public OriginalImport ImportOtherFirmware(string logical, ReadOnlySpan<byte> data)
    {
        if (!logical.EndsWith(".rco", StringComparison.Ordinal) || !TryStock(logical, out _)
            || !AssetRoots.TryResolve(logical, out _, out _))
            return OriginalImport.NotListed;
        byte[] payload;
        try
        {
            payload = RcoStock.FromContainer(data);
        }
        catch (ThemePackException)
        {
            return OriginalImport.NotStock;
        }
        string path = OtherFirmwarePath(logical);
        if (_files.Exists(path) && _files.Hash(path) == ThemePack.Hash(payload)) return OriginalImport.AlreadyThere;
        KeepOther(path, payload, ThemePack.Hash(payload));
        AddToIndex(logical);   // so Restore defaults visits the container also when it has no backup
        return OriginalImport.OtherFirmware;
    }

    /// <summary>
    /// Keeps <paramref name="data"/>, a background that is another firmware's original (the caller checked it against that
    /// firmware's catalog; <paramref name="source"/> is its path there), as what Restore defaults puts back. The picture is the
    /// console's own kind, only the file is another firmware's: a plain <c>.dds</c> is stored as <c>.zst</c> for a console that
    /// wants one and the other way round. The picture has to be of the kind this firmware's catalog says (<see cref="StockCatalog.FitsTexture"/>);
    /// the live file is a theme's and says nothing. It never becomes this firmware's original: a real one found later replaces it.
    /// Only the data root is written.
    /// </summary>
    public OriginalImport ImportOtherTexture(string logical, string source, ReadOnlySpan<byte> data)
    {
        if (!StockCatalog.IsTexture(logical) || !StockCatalog.IsTexture(source) || !TryStock(logical, out _)
            || !AssetRoots.TryResolve(logical, out string device, out _) || !_files.Exists(device))
            return OriginalImport.NotListed;
        bool packed = logical.EndsWith(".zst", StringComparison.Ordinal), given = source.EndsWith(".zst", StringComparison.Ordinal);
        byte[] plain;
        try { plain = given ? Zstd.Decompress(data) : data.ToArray(); }
        catch (InvalidDataException) { return OriginalImport.NotStock; }
        if (!Stock.FitsTexture(logical, plain)) return OriginalImport.NotStock;
        byte[] texture = !packed ? plain : given ? data.ToArray() : Zstd.Store(plain);
        string path = OtherFirmwarePath(logical), hash = ThemePack.Hash(texture);
        if (_files.Exists(path) && _files.Hash(path) == hash && KeptHash(path) == hash) { AddToIndex(logical); return OriginalImport.AlreadyThere; }
        KeepOther(path, texture, hash);
        AddToIndex(logical);
        return OriginalImport.OtherFirmware;
    }

    // Writes a file of another firmware under the data root: read back before it gets its name, with its SHA-256 next to it.
    private void KeepOther(string path, byte[] data, string hash)
    {
        _files.CreateDirectoryRecursive(ParentOf(path));
        _files.WriteAllBytes(path + ".tmp", data);
        if (_files.Hash(path + ".tmp") != hash) throw new InvalidOperationException($"{path} does not match what was written");
        _files.WriteAllBytes(path + ".sha256", System.Text.Encoding.ASCII.GetBytes(hash));
        _files.Move(path + ".tmp", path);
    }

    // The SHA-256 KeepOther noted for the file, empty when there is none.
    private string KeptHash(string path) =>
        _files.Exists(path + ".sha256") ? System.Text.Encoding.ASCII.GetString(_files.ReadAllBytes(path + ".sha256")).Trim() : "";

    // Restore defaults for a background without an original of this firmware: another firmware's (ImportOtherTexture). Null when
    // there is none that is intact, and on a firmware without a catalog: the console's file may be that firmware's own then. False
    // when the console already shows it.
    private bool? PutBackTexture(string device, string logical)
    {
        string path = OtherFirmwarePath(logical);
        if (!TryStock(logical, out _) || !_files.Exists(path)) return null;
        using FileBytes texture = _files.ReadFile(path);
        string hash = ThemePack.Hash(texture.Span);
        if (KeptHash(path) != hash) return null;
        if (_files.Hash(device) == hash) return false;
        WriteVerified(device, texture.Span, hash);
        _putBackTextures++;
        return true;
    }

    private string PutBackTexturesNote() =>
        _putBackTextures == 0 ? "" : L.F("{0} background(s) came back from another firmware's originals.", _putBackTextures) + " ";

    private string OtherFirmwarePath(string logical) => $"{_dataRoot}/{OtherFirmwareFolder}/{logical}.p5stock";

    /// <summary>
    /// Restore defaults for an icon container without an original of this firmware: puts back by name what a theme
    /// changed, from another firmware's container (<see cref="ImportOtherFirmware"/>). Null when there is none, false when
    /// nothing of a theme is left to put back, true when the container was written. When the result is this firmware's
    /// original, byte for byte, it becomes the backup.
    /// </summary>
    private bool? PutBackFromOtherFirmware(string device, string logical)
    {
        if (StockCatalog.IsTexture(logical)) return PutBackTexture(device, logical);
        string path = OtherFirmwarePath(logical);
        if (!logical.EndsWith(".rco", StringComparison.Ordinal) || !_files.Exists(path)) return null;
        using FileBytes payload = _files.ReadFile(path);
        using FileBytes live = _files.ReadFile(device);
        RcoStock.ByName done;
        try
        {
            done = RcoStock.PutBackByName(payload.Span, live.Span, Stock.UntitledIcons, Stock.IconCount);
        }
        catch (ThemePackException)
        {
            return null;
        }
        int left = done.IconsLeft + done.SoundsLeft;
        if (done.Icons + done.Sounds == 0) return left == 0 ? false : null;
        string hash = ThemePack.Hash(live.Span);
        WriteVerified(device, live.Span, hash);
        _putBack = (left > 0 ? L.F("{0} icon(s) and {1} sound(s) came back from another firmware's originals, {2} of a theme could not.", done.Icons, done.Sounds, left)
            : L.F("{0} icon(s) and {1} sound(s) came back from another firmware's originals.", done.Icons, done.Sounds)) + " ";
        if (TryStock(logical, out string stock) && hash == stock)
        {
            string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
            if (_files.Exists(backup)) Refresh(logical, backup, live.Span, systemUpdate: false);
            else WriteBackup(logical, backup, live.Span);
            AddToIndex(logical);
        }
        return true;
    }

    /// <summary>
    /// Which targets of <paramref name="manifest"/> have no file on this console, found the way an apply finds them (the
    /// tile icons of the shipped apps, plain .dds backgrounds, a title's own background) but only by asking whether the
    /// files exist: nothing is read whole and nothing is written. The payloads are not compared with the console's
    /// files, so an apply may still skip a target this lets through. Every part counts, whatever <see cref="Parts"/> says.
    /// The all-apps background without <see cref="IncludeAllApps"/> always fits: it then reaches the titles through
    /// <c>bg_hub_default</c>.
    /// </summary>
    public PackFit CheckFit(ThemePackManifest manifest)
    {
        var fits = new HashSet<ThemePackTarget>(ReferenceEqualityComparer.Instance);
        List<Plan> plans;
        try { plans = PlanOf(manifest, null, ThemePart.All); }
        catch (ThemePackException) { plans = []; }
        if (plans.Count > 0)
        {
            // Each file is asked once (the icons and sounds of a theme share one container); every question is a
            // round trip to the helper. Length is -1 for a file the console does not have.
            var present = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (Plan plan in plans)
            {
                if (fits.Contains(plan.Target)) continue;
                if (!present.TryGetValue(plan.Device, out bool here))
                    present[plan.Device] = here = _files.Length(plan.Device) is var size && size >= 0 && size <= MaxFileBytes;
                if (here) fits.Add(plan.Target);
            }
        }
        var missing = new List<ThemePackTarget>();
        foreach (ThemePackTarget target in manifest.Targets)
        {
            if (!ThemePackManifest.KnownLayers.Contains(target.Layer) || fits.Contains(target)) continue;
            if (target.Path == AssetRoots.AllAppsBackground && !IncludeAllApps) continue;
            missing.Add(target);
        }
        return new PackFit(missing);
    }

    // ---- planning ---------------------------------------------------------

    /// <summary>
    /// Files the home screen reads only when it starts: the tile icons, also of single games, and the container of the system icons and UI
    /// sounds. A restart of SceShellUI shows them without a restart of the console.
    /// </summary>
    public static bool LoadsWithShell(string device) =>
        device.StartsWith("/mnt/rnps/", StringComparison.Ordinal)
        || device.StartsWith(AssetRoots.ShippedRnpsMount + "/", StringComparison.Ordinal)
        || device.EndsWith(".rco", StringComparison.Ordinal)
        || AssetRoots.TryLogical(device, out string logical) && AssetRoots.IsTitleIcon(logical);

    /// <summary>
    /// The backup of each of <paramref name="written"/> that <see cref="LoadsWithShell"/>, as (backup, device): what goes
    /// back when the restarted home screen keeps crashing. Files without a backup are left out, and so are the icons of single games:
    /// they are plain pictures, and the helper takes 64 files at most.
    /// </summary>
    public IReadOnlyList<(string Backup, string Device)> ShellBackups(IEnumerable<string> written)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (string device in written)
            if (LoadsWithShell(device) && !device.StartsWith("/user/", StringComparison.Ordinal)) wanted.Add(device);
        var pairs = new List<(string Backup, string Device)>();
        if (wanted.Count == 0) return pairs;
        foreach (var (device, backup, _) in BackedUp())
            if (wanted.Contains(device)) pairs.Add((backup, device));
        return pairs;
    }

    /// <summary>
    /// Files the app changed whose backup is gone: named in the backup index or in <see cref="WrittenRecord"/>, without
    /// a backup and not among <paramref name="backedUp"/>.
    /// </summary>
    private List<(string Device, string Logical)> WithoutBackup(List<(string Device, string Backup, string Logical)> backedUp)
    {
        var seen = new HashSet<string>(backedUp.Select(b => b.Logical), StringComparer.Ordinal);
        var found = new List<(string Device, string Logical)>();
        foreach (string logical in ReadIndex())
            if (seen.Add(logical) && AssetRoots.TryResolve(logical, out string device, out _))
                found.Add((OnDevice(_files, logical, device), logical));
        foreach (string device in Written().Keys.OrderBy(k => k, StringComparer.Ordinal))
            if (AssetRoots.TryLogical(device, out string logical) && seen.Add(logical)
                && !_files.Exists($"{_dataRoot}/{BackupFolder}/{logical}"))
                found.Add((device, logical));
        return found;
    }

    /// <summary>
    /// Puts a file whose backup is gone back to its original when the console still has one (<see cref="OriginalSource"/>:
    /// the shipped copy of a tile icon, or the file already is the original); that original becomes its backup again.
    /// Otherwise the file is listed in <see cref="NoOriginal"/> and left as it is.
    /// </summary>
    private bool RestoreWithoutBackup(string device, string logical)
    {
        if (OriginalSource(logical, device, _files.Hash(device), strict: true) is not { } source)
        {
            if (PutBackFromOtherFirmware(device, logical) is { } put) return put;
            if (!NoOriginal.Contains(logical)) NoOriginal.Add(logical);
            return false;
        }
        using FileBytes original = _files.ReadFile(source);
        if (source != device) WriteVerified(device, original.Span, ThemePack.Hash(original.Span));
        WriteBackup(logical, $"{_dataRoot}/{BackupFolder}/{logical}", original.Span);
        AddToIndex(logical);
        return true;
    }

    /// <summary>
    /// Every file with an on-console backup, from the backup index. Backups whose path no longer maps to a
    /// theme root are skipped.
    /// </summary>
    private List<(string Device, string Backup, string Logical)> BackedUp()
    {
        var entries = new List<(string Device, string Backup, string Logical)>();
        foreach (string logical in ReadIndex())
        {
            // An older helper refuses to even look at these; they stay until the new one runs.
            if (!_files.WritesTitleIcons && AssetRoots.IsTitleIcon(logical) && logical.StartsWith(AssetRoots.UserApp + "/", StringComparison.Ordinal)) continue;
            string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
            if (AssetRoots.TryResolve(logical, out string device, out _) && _files.Exists(backup))
                entries.Add((OnDevice(_files, logical, device), backup, logical));
        }
        return entries;
    }

    /// <summary>
    /// Backs up every planned file and checks each payload against the console's own file (the backup: the live
    /// file may hold an earlier theme). Plans that do not fit are removed and listed in <see cref="Skipped"/>.
    /// Writes only under the data root. Returns the stock copy of each container with named icons or sounds, which
    /// they are patched onto; the caller disposes them.
    /// </summary>
    private Dictionary<string, FileBytes> Prepare(List<Plan> plans, bool keepEarlier)
    {
        var containers = new Dictionary<string, FileBytes>(StringComparer.Ordinal);
        try
        {
            PrepareFiles(plans, containers, keepEarlier);
        }
        catch
        {
            Release(containers);
            throw;
        }
        return containers;
    }

    private void PrepareFiles(List<Plan> plans, Dictionary<string, FileBytes> containers, bool keepEarlier)
    {
        var drop = new HashSet<Plan>();
        _slots.Clear();
        List<IGrouping<string, Plan>> files = plans.GroupBy(p => p.Device, StringComparer.Ordinal).ToList();
        for (int i = 0; i < files.Count; i++)
        {
            IGrouping<string, Plan> file = files[i];
            Progress?.Report(StepBackup, i + 1, files.Count);
            Plan first = file.First();
            if (!_files.Exists(first.Device))
            {
                Skipped.Add(L.F("{0}: this console has no such file", first.Logical));
                drop.UnionWith(file);
                continue;
            }
            if (_files.Length(first.Device) is var size && size > MaxFileBytes)
            {
                Skipped.Add(L.F("{0}: {1} MB is too large for the app on this firmware", first.Logical, size / (1024 * 1024)));
                drop.UnionWith(file);
                continue;
            }
            FileBytes? stock = PrepareBackup(first);
            try
            {
                bool patched = false;
                // Several themes of a look may have this file, or this icon or sound of it: the top one that fits is taken, and those
                // under it are neither checked nor written.
                var taken = new HashSet<string>(StringComparer.Ordinal);
                foreach (Plan plan in file.Reverse())
                {
                    string piece = ThemePack.IsPatchLayer(plan.Target.Layer) ? plan.Target.Layer + "#" + plan.Target.Resource : "";
                    if (taken.Contains(piece))
                    {
                        drop.Add(plan);
                        continue;
                    }
                    if (plan.Target.Layer == ThemePack.StockLayer)
                    {
                        patched = true;
                        continue;
                    }
                    byte[] payload;
                    try
                    {
                        payload = PayloadFor(plan);
                    }
                    catch (InvalidDataException ex)
                    {
                        Skipped.Add(L.F("{0}: the theme's file could not be unpacked ({1})", plan.Logical, ex.Message));
                        drop.Add(plan);
                        continue;
                    }
                    if (ThemePack.IsPatchLayer(plan.Target.Layer))
                    {
                        patched = true;
                        try
                        {
                            if (plan.Target.Layer == ThemePack.VagLayer)
                            {
                                (int offset, int length, int rate) = RcoVag.Find(stock.Span, plan.Target.Resource!);
                                RcoVag.Fit(payload, stock.Span.Slice(offset, length), rate);
                                _slots[(plan.Device, plan.Target.Layer, plan.Target.Resource!)] = (offset, length, rate);
                            }
                            else
                            {
                                (int offset, int length) = FindIcon(stock.Span, plan.Target.Resource!);
                                RcoSvg.Fit(payload, length);
                                _slots[(plan.Device, plan.Target.Layer, plan.Target.Resource!)] = (offset, length, 0);
                            }
                        }
                        catch (ThemePackException ex)
                        {
                            Skipped.Add($"{plan.Target.Resource}: {ex.Message}");
                            drop.Add(plan);
                        }
                    }
                    else if (IsTitleBackground(plan.Target.Path) && TitleBackground.Applies(payload, stock.Span))
                    {
                        // A PS4 title's background is DXT1 at 1920x1080: the theme's BC7 picture is converted to it (see PayloadFor).
                        byte[] header = stock.Span[..TitleBackground.HeaderBytes].ToArray();
                        byte[]? converted = Dxt1For(plan, header, out string refusal);
                        string? problem = converted is null ? refusal
                            : converted.Length != stock.Length ? $"the console's file is {stock.Length} bytes, its header says {converted.Length}"
                            : PayloadCompat.Mismatch(converted, stock.Span, sameSize: true);
                        if (problem is null)
                            _dxt1Headers[plan.Device] = header;
                        else
                        {
                            Skipped.Add($"{plan.Logical}: {problem}");
                            drop.Add(plan);
                        }
                    }
                    else if (PayloadCompat.Mismatch(payload, stock.Span, sameSize: !IsTitleBackground(plan.Target.Path) && !AssetRoots.IsAppIcon(plan.Target.Path, out _)) is { } mismatch)
                    {
                        Skipped.Add($"{plan.Logical}: {mismatch}");
                        drop.Add(plan);
                    }
                    if (!drop.Contains(plan)) taken.Add(piece);
                }
                if (!patched)
                    continue;
                // Original icons and sounds start from the stock copy, whatever earlier themes are kept.
                if (keepEarlier && !file.Any(p => p.Target.Layer == ThemePack.StockLayer) && IsLastWritten(first.Device, stock.Span))
                {
                    // The stock copy is let go before the live one is read: one whole copy at a time.
                    stock.Dispose();
                    stock = null;
                    containers[first.Device] = _files.ReadFile(first.Device);
                }
                else
                {
                    containers[first.Device] = stock;
                    stock = null;
                }
                PutBackStock(file, containers[first.Device], drop);
            }
            finally
            {
                stock?.Dispose();
            }
        }
        plans.RemoveAll(drop.Contains);
    }

    /// <summary>
    /// Writes a container's original bytes (<see cref="ThemePack.StockLayer"/>) into the copy that will be written, when
    /// the pack has them for this firmware and the result is that firmware's original, byte for byte; if it is not, a tool
    /// changed more than icons and sounds, and the copy stays as it was. A copy that is the original already (its backup)
    /// is simply written. With another firmware's bytes, what a theme changed comes back by name (<see cref="RcoStock.PutBackByName"/>).
    /// </summary>
    private void PutBackStock(IEnumerable<Plan> file, FileBytes container, HashSet<Plan> drop)
    {
        List<Plan> plans = file.Where(p => p.Target.Layer == ThemePack.StockLayer).ToList();
        if (plans.Count == 0) return;
        string logical = plans[0].Logical;
        bool listed = TryStock(logical, out string catalog);
        if (listed && ThemePack.Hash(container.Span) == catalog)
        {
            drop.UnionWith(plans.Skip(1));
            NoOriginal.Remove(logical);
            return;
        }
        Plan? own = listed ? plans.FirstOrDefault(p => p.Target.Resource == catalog) : null;
        drop.UnionWith(plans.Skip(own is null ? 1 : 0).Where(p => p != own));
        if (own is null)
        {
            PutBackByName(plans[0], container, drop);
            return;
        }
        byte[] before;
        try
        {
            before = RcoStock.Write(own.Payload, container.Span);
        }
        catch (ThemePackException ex)
        {
            Skipped.Add($"{logical}: {ex.Message}");
            drop.Add(own);
            return;
        }
        if (ThemePack.Hash(container.Span) == catalog)
        {
            NoOriginal.Remove(logical);
            return;
        }
        RcoStock.Write(before, container.Span);
        Skipped.Add(L.F("{0}: the original icons and sounds would not make it this firmware's original, so it stays as it is", logical));
        drop.Add(own);
    }

    private void PutBackByName(Plan plan, FileBytes container, HashSet<Plan> drop)
    {
        RcoStock.ByName done;
        try
        {
            done = RcoStock.PutBackByName(plan.Payload, container.Span, Stock.UntitledIcons, Stock.IconCount);
        }
        catch (ThemePackException ex)
        {
            Skipped.Add($"{plan.Logical}: {ex.Message}");
            drop.Add(plan);
            return;
        }
        int left = done.IconsLeft + done.SoundsLeft;
        if (left > 0) Skipped.Add(L.F("{0}: {1} icon(s) or sound(s) of a theme could not be put back", plan.Logical, left));
        if (done.Icons + done.Sounds == 0)
        {
            drop.Add(plan);
            return;
        }
        NoOriginal.Remove(plan.Logical);
        _putBack = L.F("{0} icon(s) and {1} sound(s) came back from another firmware's originals.", done.Icons, done.Sounds) + " ";
    }

    private static bool IsTitleBackground(string targetPath) =>
        targetPath == AssetRoots.AllAppsBackground || AssetRoots.IsAppBackground(targetPath, out _);

    /// <summary>
    /// The icon <paramref name="name"/> in <paramref name="container"/>: by its title, or, when an earlier theme replaced it
    /// and no stock copy is left to find it in (the backup was made from a theme's container), where this firmware's
    /// catalog has it (<see cref="StockCatalog.TryIconSlot"/>, <see cref="RcoSvg.FindAt"/>).
    /// </summary>
    private (int Offset, int Length) FindIcon(ReadOnlySpan<byte> container, string name)
    {
        try
        {
            return RcoSvg.Find(container, name);
        }
        catch (ThemePackException) when (Stock.TryIconSlot(name, out int index, out int length))
        {
            return RcoSvg.FindAt(container, name, index, length, Stock.IconCount);
        }
    }

    /// <summary>
    /// Returns the console's original of a file, which the caller disposes: its backup, made now from the live file when
    /// there is none yet, or replaced by the live file when the system replaced it since the app wrote it. An existing
    /// backup is otherwise never overwritten. Holds one whole copy at a time: the live file is compared by a streamed hash.
    /// </summary>
    private FileBytes PrepareBackup(Plan plan)
    {
        string liveHash = _files.Hash(plan.Device);
        if (!_files.Exists(plan.Backup))
        {
            // The first apply, or the backup was deleted: the live file is the original only when it is not a theme's.
            if (OriginalSource(plan.Logical, plan.Device, liveHash, strict: false) is not { } source)
            {
                if (!NoOriginal.Contains(plan.Logical)) NoOriginal.Add(plan.Logical);
                return _files.ReadFile(plan.Device);
            }
            FileBytes first = _files.ReadFile(source);
            try
            {
                if (source == plan.Device && LooksThemed(plan.Logical, liveHash, () => first.Span, live: true))
                {
                    // Another tool's theme, not the original: the app keeps no backup a restore would take for one.
                    if (!NoOriginal.Contains(plan.Logical)) NoOriginal.Add(plan.Logical);
                    return first;
                }
                WriteBackup(plan.Logical, plan.Backup, first.Span);
                AddToIndex(plan.Logical);
                return first;
            }
            catch
            {
                first.Dispose();
                throw;
            }
        }
        AddToIndex(plan.Logical);   // a backup made before the index existed
        bool wrongBackup;
        FileBytes stock = _files.ReadFile(plan.Backup);
        try
        {
            string stockHash = ThemePack.Hash(stock.Span);
            bool listed = TryStock(plan.Logical, out string catalog);
            if (listed ? stockHash == catalog : !LooksThemed(plan.Logical, stockHash, () => stock.Span, live: false))
                RecordOriginal(plan.Logical, stockHash);   // a backup made before the record
            else if (!listed && !NoOriginal.Contains(plan.Logical))
                NoOriginal.Add(plan.Logical);   // a backup made from a theme's file: a restore will not put it back
            // A backup that is not this firmware's original while the live file is: the live file becomes the backup.
            wrongBackup = listed && stockHash != catalog && liveHash == catalog;
            // A stock backup stays, whatever the record says (see RestoreOne).
            // With an assumed catalog it may be the firmware's from before an update, so there the record does count.
            if (!wrongBackup && (liveHash == stockHash || listed && !Stock.Assumed && stockHash == catalog || !IsReplaced(plan.Device, liveHash)))
                return stock;
        }
        catch
        {
            stock.Dispose();
            throw;
        }
        stock.Dispose();
        FileBytes live = _files.ReadFile(plan.Device);
        try
        {
            Refresh(plan.Logical, plan.Backup, live.Span, systemUpdate: !wrongBackup);
            return live;
        }
        catch
        {
            live.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Where the original of a file is when its backup is gone: the file itself (<paramref name="liveHash"/>) when it is
    /// not a theme's, else the shipped copy of a tile icon. Null when the console has none. A catalog hash
    /// (<see cref="Stock"/>) and a recorded original (<see cref="OriginalsRecord"/>) decide; then the app's own record
    /// (<see cref="WrittenRecord"/>) says what it wrote there. With nothing known the file counts as original unless
    /// <paramref name="strict"/>: an apply may back it up as before, a restore does not claim it is the default.
    /// </summary>
    private string? OriginalSource(string logical, string device, string liveHash, bool strict)
    {
        bool known = Originals().TryGetValue(logical, out string? recorded);
        if (known && recorded == liveHash) return device;
        if (AssetRoots.Shipped(logical, out _, out string shipped) && shipped != device && _files.Exists(shipped))
        {
            // A tile icon with the firmware's own copy next to it. Sony's servers update the live bundles, so the live
            // file is kept when the system replaced what the app wrote; otherwise the shipped copy is the original.
            if (_files.Hash(shipped) == liveHash) return device;
            return Written().TryGetValue(device, out string? wrote) && wrote != liveHash ? device : shipped;
        }
        if (TryStock(logical, out string stock) && (!Stock.Assumed || liveHash == stock)) return liveHash == stock ? device : null;
        if (TitleCopy(logical, out string copy))
        {
            // The app only changes the file the home screen shows, so the other copy still tells what the original is. It is
            // only taken over a file that is a theme's: a game update may have replaced one copy and not the other.
            string copyHash = _files.Hash(copy);
            bool themed = known || Written().TryGetValue(device, out string? own) && own == liveHash;
            // An app from before 01.000.048 wrote a game's icon to the other copy.
            bool copyThemed = Written().TryGetValue(copy, out string? wroteCopy) && wroteCopy == copyHash;
            if (copyHash == liveHash && !(themed && copyThemed)) return device;
            if (AssetRoots.IsTitleBackground(logical))
            {
                themed = themed || SharedTitles(live: true).Contains(liveHash);
                copyThemed = copyThemed || SharedTitles(live: true).Contains(copyHash);
            }
            if (themed && !copyThemed) return copy;
        }
        if (known || Written().TryGetValue(device, out string? last) && last == liveHash) return null;
        return strict ? null : device;
    }

    /// <summary>
    /// Whether new icons go onto the live container when earlier themes are kept: it differs from the stock copy, is
    /// the app's own (see <see cref="IsReplaced"/>) and as long as the stock copy, so every slot is where the stock
    /// copy has it.
    /// </summary>
    private bool IsLastWritten(string device, ReadOnlySpan<byte> stock)
    {
        string liveHash = _files.Hash(device);
        return liveHash != ThemePack.Hash(stock) && !IsReplaced(device, liveHash) && _files.Length(device) == stock.Length;
    }

    // For a catalog that is only assumed: whether the console has shown that a file's original is the one the catalog says.
    private readonly Dictionary<string, bool> _proven = new(StringComparer.Ordinal);

    /// <summary>
    /// This firmware's original of a file, when it is known. From a measured catalog it always is. An assumed one
    /// (<see cref="StockCatalog.Assumed"/>) counts for a file whose backup, live file or recorded original is just that; without such a
    /// proof the file is one no catalog knows, and is never called a theme's for being different.
    /// </summary>
    private bool TryStock(string logical, out string stock)
    {
        if (!Stock.TryStock(logical, out stock) || !Stock.Assumed) return stock is not null;
        if (!_proven.TryGetValue(logical, out bool proven))
        {
            string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
            _proven[logical] = proven = Originals().TryGetValue(logical, out string? recorded) && recorded == stock || HasOriginal(logical, backup)
                || AssetRoots.TryResolve(logical, out string device, out _) && HasOriginal(logical, device)
                    && !(Written().TryGetValue(device, out string? wrote) && wrote == stock);   // a theme can bring that very file
        }
        return proven;
    }

    // Whether there is a backup that is neither the expected original nor looks like a theme's: this firmware's own, then.
    private bool HasOwnBackup(string logical, string expected)
    {
        string backup = $"{_dataRoot}/{BackupFolder}/{logical}";
        if (!_files.Exists(backup)) return false;
        string hash = _files.Hash(backup);
        FileBytes? file = null;
        try { return hash != expected && !LooksThemed(logical, hash, () => (file ??= _files.ReadFile(backup)).Span, live: false); }
        finally { file?.Dispose(); }
    }

    private bool HasOriginal(string logical, string path) =>
        Stock.TryStock(logical, out string stock) && _files.Length(path) is >= 0 and var size
        && (Stock.StockBytes(logical) is var bytes && (bytes <= 0 || size == bytes)) && size <= MaxFileBytes && _files.Hash(path) == stock;

    /// <summary>Whether the console's file is known to be a theme's: the one the app wrote, or one that looks it (<see cref="LooksThemed"/>).</summary>
    public bool ShowsTheme(string logical)
    {
        if (!AssetRoots.TryResolve(logical, out string device, out _)) return false;
        device = OnDevice(_files, logical, device);
        if (_files.Length(device) is var size && (size < 0 || size > MaxFileBytes)) return false;
        string live = _files.Hash(device);
        if (Stock.IsOriginal(logical, live) || Originals().TryGetValue(logical, out string? original) && original == live) return false;
        if (Written().TryGetValue(device, out string? wrote) && wrote == live) return true;
        FileBytes? file = null;
        try { return LooksThemed(logical, live, () => (file ??= _files.ReadFile(device)).Span, live: true); }
        finally { file?.Dispose(); }
    }

    /// <summary>
    /// Whether the live file (already known to differ from its backup) is neither what the app last wrote there.
    /// Files without a record (written by an older build) count as the app's own, as they always were.
    /// </summary>
    private bool IsReplaced(string device, string liveHash) =>
        Written().TryGetValue(device, out string? last) && liveHash != last;

    /// <summary><see cref="Refresh"/> with the console's file at <paramref name="device"/>, read whole only for it.</summary>
    private void RefreshFromLive(string logical, string backup, string device, bool systemUpdate = true)
    {
        using FileBytes live = _files.ReadFile(device);
        Refresh(logical, backup, live.Span, systemUpdate);
    }

    /// <summary>Keeps the old backup under <see cref="ReplacedFolder"/> and makes the live file the new original.</summary>
    private void Refresh(string logical, string backup, ReadOnlySpan<byte> live, bool systemUpdate = true)
    {
        string stamp = FormatUtc(_clock()).Replace(":", "").Replace("-", "");
        string aside = $"{_dataRoot}/{ReplacedFolder}/{stamp}/{logical}";
        _files.CreateDirectoryRecursive(ParentOf(aside));
        _files.Move(backup, aside);
        WriteBackup(logical, backup, live);
        if (systemUpdate) Refreshed.Add(logical);
    }

    /// <summary>
    /// The home screen reads tile icons (app.db points at them with a cached <c>?ts=</c> stamp), the system symbols and
    /// UI sounds in the icon container, and the music when the console starts, so a change to them only shows after the
    /// next restart. Backgrounds change right away. <paramref name="sounds"/> says UI sounds in the container changed. It
    /// leads the message, because the notice shows two lines at most.
    /// </summary>
    private static string RestartNote(IEnumerable<string> devices, bool sounds = false)
    {
        bool icons = false;
        foreach (string d in devices)
        {
            if (LoadsWithShell(d)) icons = true;
            if (d.EndsWith(".at9", StringComparison.OrdinalIgnoreCase)) sounds = true;
        }
        return (icons, sounds) switch
        {
            (true, true) => L.T("Icons and sounds change after the next restart of the console.") + " ",
            (true, false) => L.T("Icons change after the next restart of the console.") + " ",
            (false, true) => L.T("Sounds change after the next restart of the console.") + " ",
            _ => "",
        };
    }

    /// <summary>The restart note of an apply: a container that only got sounds does not claim its icons changed.</summary>
    private static string ApplyRestartNote(List<Plan> plans, List<string> reset)
    {
        bool sounds = plans.Any(p => p.Target.Layer is ThemePack.VagLayer or ThemePack.StockLayer);
        var devices = plans.Where(p => !(p.Device.EndsWith(".rco", StringComparison.Ordinal)
                && plans.All(q => q.Device != p.Device || q.Target.Layer == ThemePack.VagLayer)))
            .Select(p => p.Device).Concat(reset);
        return RestartNote(devices, sounds);
    }

    /// <summary>
    /// What a restore leaves as it is, by kind (<see cref="RestoreLimits.ResultLine"/>), never as paths: it leads the result,
    /// since the notice shows two lines at most. An apply does not repeat it; the app tells it once (<see cref="RestoreLimits.ShouldTell"/>).
    /// </summary>
    private string NoOriginalNote() => RestoreLimits.ResultLine(RestoreLimits.Of(NoOriginal));

    private string RefreshedNote() => Refreshed.Count == 0 ? "" :
        L.F("{0} file(s) had been replaced by a system update; that version is now their default (the old backups are kept in {1}).",
            Refreshed.Count, ReplacedFolder) + " ";

    /// <summary>
    /// Puts one backup back. False when the live file is gone, or was replaced by the system: then the live file
    /// is the new default and becomes the backup instead. Compared by streamed hashes; only the copy that is
    /// written is read whole.
    /// </summary>
    private bool RestoreOne(string device, string backup, string logical)
    {
        if (!_files.Exists(device)) return false;
        bool title = AssetRoots.IsTitleBackground(logical);
        HashSet<string> shared = title ? SharedTitles(live: false) : [];
        string liveHash = HashOnce(device), originalHash = HashOnce(backup);
        FileBytes? original = null;
        try
        {
            if (title && shared.Contains(originalHash))
            {
                // Several titles with one picture: these backups were most likely made from a theme's files, after the app's folder
                // had been deleted with the theme still applied (issue 27).
                HashSet<string> shown = SharedTitles(live: true);   // now, before this restore writes any of them
                bool copied = TitleCopy(logical, out string copy);
                string copyHash = copied ? _files.Hash(copy) : "";
                if (copied && copyHash != originalHash && !shared.Contains(copyHash))
                {
                    using FileBytes own = _files.ReadFile(copy);
                    if (liveHash != copyHash) WriteVerified(device, own.Span, copyHash);
                    Refresh(logical, backup, own.Span, systemUpdate: false);
                    return true;
                }
                // A copy with the same picture: it is the titles' own after all. No other copy: nothing better than the backup.
                if (!copied || copyHash != originalHash)
                {
                    Record(TitlePicturesRecord, TitlePictures(), logical, originalHash);
                    if (liveHash != originalHash && !shown.Contains(liveHash) && !(Written().TryGetValue(device, out string? wrote) && wrote == liveHash))
                    {
                        // The game was installed again since: what it shows is its own picture.
                        RefreshFromLive(logical, backup, device, systemUpdate: false);
                        return true;
                    }
                    if (!NoOriginal.Contains(logical)) NoOriginal.Add(logical);
                    if (liveHash == originalHash) return false;
                }
            }
            if (LooksThemed(logical, originalHash, () => (original ??= _files.ReadFile(backup)).Span, live: false))
            {
                // No catalog knows the file, and the backup looks like a theme's (made from another tool's file): it is never
                // put back, nor recorded as the original.
                if (!NoOriginal.Contains(logical)) NoOriginal.Add(logical);
                return false;
            }
            if (TryStock(logical, out string stock) && originalHash != stock)
            {
                // Not this firmware's original (a backup made from a theme's file): it is never put back. When the live file
                // is the original, it becomes the backup.
                if (liveHash != stock)
                {
                    if (PutBackFromOtherFirmware(device, logical) is { } put) return put;
                    if (!NoOriginal.Contains(logical)) NoOriginal.Add(logical);
                    return false;
                }
                RefreshFromLive(logical, backup, device, systemUpdate: false);
                return true;
            }
            if (Stock.IsTile(logical) && Stock.IsOriginal(logical, liveHash) && !Stock.IsOriginal(logical, originalHash))
            {
                // The console shows the original, the backup is another tool's icon: the live file becomes the backup.
                RefreshFromLive(logical, backup, device, systemUpdate: false);
                return true;
            }
            RecordOriginal(logical, originalHash);
            if (liveHash == originalHash) return true;
            // A backup the catalog knows as this firmware's stock file is put back whatever the record says: the record may
            // be older than the backup (one imported with ImportOriginal over a theme's file the app never wrote).
            // Not with an assumed catalog: an update since may have brought another original.
            bool stockBackup = !Stock.Assumed && Stock.IsOriginal(logical, originalHash);
            if (!stockBackup && IsReplaced(device, liveHash))
            {
                RefreshFromLive(logical, backup, device);
                return false;
            }
            original ??= _files.ReadFile(backup);
            WriteVerified(device, original.Span, originalHash);
            return true;
        }
        finally
        {
            original?.Dispose();
        }
    }

    // Reads a whole file only when asked (LooksThemed reads only an icon container).
    private delegate ReadOnlySpan<byte> Bytes();

    /// <summary>
    /// Whether a file no catalog knows looks like a theme's rather than the console's original (<see cref="StockLook"/>):
    /// an icon container without the titles of the theme icons, a system tile background another tile has too, or a main
    /// background two tiles have. With <paramref name="live"/> the tiles are compared with the live files, else with the
    /// backups. Only an icon container is read (<paramref name="read"/>). A file with a catalog hash is left to the catalog.
    /// </summary>
    private bool LooksThemed(string logical, string sha256, Bytes read, bool live)
    {
        if (TryStock(logical, out string stock) && (!Stock.Assumed || sha256 == stock)) return false;
        if (logical.EndsWith(".rco", StringComparison.Ordinal)) return StockLook.UntitledThemeIcons(read()).Count > 0;
        if (!StockLook.ShowsSharedTilePicture(logical)) return false;
        HashSet<string> shared = live ? _sharedLiveTiles ??= SharedTiles(live: true) : _sharedBackupTiles ??= SharedTiles(live: false);
        return shared.Contains(sha256);
    }

    /// <summary>
    /// The second copy ShadowMount keeps of a title's background or tile icon: it copies a game's <c>sce_sys</c> to <c>/user/app/&lt;TID&gt;</c>, which
    /// the home screen shows and the app changes (<see cref="AllAppBackgrounds"/>), and its pictures to <c>/user/appmeta/&lt;TID&gt;</c>
    /// as well, which the app then leaves alone. False for a title that only has the second one (installed from a package).
    /// </summary>
    private bool TitleCopy(string logical, out string copy)
    {
        copy = "";
        if (!AssetRoots.IsTitleBackground(logical) && !AssetRoots.IsTitleIcon(logical) || !logical.StartsWith(AssetRoots.UserApp + "/", StringComparison.Ordinal)) return false;
        copy = $"/user/appmeta/{logical.Split('/')[1]}/{logical.Split('/')[^1]}";
        return _files.Exists(copy) && _files.Length(copy) > 0 && _files.Length(copy) <= MaxFileBytes;
    }

    /// <summary>
    /// The hashes the backgrounds of two or more titles share, among the live files or among their backups: a theme's all-apps
    /// picture. Of 30 titles on a console no two had the same picture of their own.
    /// </summary>
    private HashSet<string> SharedTitles(bool live)
    {
        if ((live ? _sharedLiveTitles : _sharedBackupTitles) is { } found) return found;
        List<string> paths = (live
                ? AllAppBackgrounds().Select(l => AssetRoots.TryResolve(l, out string device, out _) ? device : "")
                : ReadIndex().Where(AssetRoots.IsTitleBackground).Distinct(StringComparer.Ordinal).Select(l => $"{_dataRoot}/{BackupFolder}/{l}"))
            .Where(p => p.Length > 0 && _files.Exists(p) && _files.Length(p) <= MaxFileBytes).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        found = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < paths.Count; i++)
        {
            Progress?.Report(StepCheck, i + 1, paths.Count);
            string hash = _files.Hash(paths[i]);
            if (_titleHashes is not null) _titleHashes[paths[i]] = hash;
            if (!seen.Add(hash)) found.Add(hash);
        }
        found.UnionWith(TitlePictures().Values);
        return live ? _sharedLiveTitles = found : _sharedBackupTitles = found;
    }

    private string HashOnce(string path) => _titleHashes is not null && _titleHashes.Remove(path, out string? hash) ? hash : _files.Hash(path);

    /// <summary>The hashes two or more system tile backgrounds share, among the live files or among their backups.</summary>
    private HashSet<string> SharedTiles(bool live)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string compressed in AssetRoots.SystemTileBackgrounds)
            foreach (string logical in new[] { compressed, AssetRoots.Uncompressed(compressed)! })
            {
                string path = !live ? $"{_dataRoot}/{BackupFolder}/{logical}"
                    : AssetRoots.TryResolve(logical, out string device, out _) ? device : "";
                if (path.Length > 0 && _files.Exists(path)) hashes[logical] = _files.Hash(path);
            }
        return StockLook.SharedTileHashes(hashes);
    }

    // Logical is the <root>/<relative> path the backup and the index use; it differs from Target.Path for the
    // all-apps background, which expands to one plan per title, for the system tiles that take the main background,
    // and for a compressed texture this firmware keeps as plain DDS (Unpack: the payload is written decoded).
    private sealed record Plan(ThemePackTarget Target, string Device, string Backup, string Logical, bool Unpack = false)
    {
        /// <summary>The pack the target is from; null when only the files' places are asked for (<see cref="CheckFit"/>).</summary>
        public ThemePack? Pack { get; init; }

        /// <summary>The target's file as the pack has it.</summary>
        public byte[] Payload => Pack!.Payload(Target);
    }

    // The last decoded payload and its hash in the manifest: the main background goes to up to 14 files in a row. Only one
    // is kept, because a decoded background is 8 MB and a theme can carry 16 of them.
    private (string Sha256, byte[] Data)? _unpacked;

    // The DXT1 title backgrounds of this apply: the first 128 bytes of the console's file (taken from its backup by Prepare) by
    // device. A device in here gets the theme's BC7 background converted to that file's format, in the check and in the write.
    private readonly Dictionary<string, byte[]> _dxt1Headers = new(StringComparer.Ordinal);

    // The converted backgrounds by the payload's hash and the console header: every PS4 title has the same header, so one conversion
    // serves them all. A handful at most (1 MB each); the oldest goes when headers differ more than that.
    private readonly List<(string Sha256, byte[] Header, byte[] Data)> _dxt1 = new();
    private const int Dxt1CacheSize = 4;

    /// <summary>How many pictures this applier converted to DXT1 (the cache makes it one per payload and header).</summary>
    internal int Conversions { get; private set; }

    private void ForgetDxt1()
    {
        _dxt1Headers.Clear();
        _dxt1.Clear();
    }

    // Whether the file written for this plan is not the pack's payload as it is, and so is hashed instead of taken from the manifest.
    private bool Converted(Plan plan) => plan.Unpack || _dxt1Headers.ContainsKey(plan.Device);

    private byte[] PayloadFor(Plan plan)
    {
        if (_dxt1Headers.TryGetValue(plan.Device, out byte[]? header))
            return Dxt1For(plan, header, out string refusal) ?? throw new InvalidOperationException($"{plan.Logical}: {refusal}");
        if (!plan.Unpack) return plan.Payload;
        if (_unpacked is not { } last || last.Sha256 != plan.Target.Sha256)
            _unpacked = last = (plan.Target.Sha256, Zstd.Decompress(plan.Payload));
        return last.Data;
    }

    // The target's BC7 payload as the DXT1 file with this header (TitleBackground.ToDxt1), converted once per apply.
    private byte[]? Dxt1For(Plan plan, byte[] header, out string refusal)
    {
        refusal = "";
        foreach (var entry in _dxt1)
            if (entry.Sha256 == plan.Target.Sha256 && entry.Header.AsSpan().SequenceEqual(header))
                return entry.Data;
        byte[]? data = TitleBackground.ToDxt1(plan.Payload, header, out refusal);
        if (data is null) return null;
        Conversions++;
        if (_dxt1.Count >= Dxt1CacheSize) _dxt1.RemoveAt(0);
        _dxt1.Add((plan.Target.Sha256, header, data));
        return data;
    }

    /// <summary>
    /// The plan for one logical file. When the console has no <c>X.dds.zst</c> but an <c>X.dds</c> (firmware before
    /// 13.00), it targets that file and the payload is unpacked before it is checked and written.
    /// </summary>
    private Plan Locate(ThemePackTarget target, string logical, string device)
    {
        if (AssetRoots.Uncompressed(logical) is { } plain && !_files.Exists(device)
            && AssetRoots.TryResolve(plain, out string plainDevice, out _) && _files.Exists(plainDevice))
            return new Plan(target, plainDevice, $"{_dataRoot}/{BackupFolder}/{plain}", plain, Unpack: true);
        return new Plan(target, OnDevice(_files, logical, device), $"{_dataRoot}/{BackupFolder}/{logical}", logical);
    }

    /// <summary>
    /// The console file a logical path stands for. A tile icon (<c>rnps/&lt;app&gt;/…</c>) is in the shipped app
    /// (<see cref="AssetRoots.ShippedRnpsMount"/>) when the console has no live copy of that app: 13.60 and 10.01
    /// have none. Every other path is <paramref name="device"/>. The backup keeps the logical path either way.
    /// </summary>
    internal static string OnDevice(IDeviceFiles files, string logical, string device) =>
        AssetRoots.Shipped(logical, out string liveApp, out string shipped) && !files.Exists(liveApp) ? shipped : device;

    // The files of every layer, bottom first; one a later layer writes too is settled by Prepare. False when there is nothing to write.
    private bool TryPlan(IReadOnlyList<Layer> layers, out List<Plan> plans, out string error)
    {
        Skipped.Clear();
        _unpacked = null;
        ForgetDxt1();
        plans = new List<Plan>();
        try
        {
            foreach (Layer layer in layers) plans.AddRange(PlanOf(layer.Pack.Manifest, layer.Pack, layer.Parts));
        }
        catch (ThemePackException ex)
        {
            error = ex.Message;
            return false;
        }
        error = plans.Count > 0 ? "" : Skipped.Count > 0 ? L.F("nothing in this theme fits this console: {0}", string.Join("; ", Skipped)) : layers.All(l => l.Parts == ThemePart.All) ? L.T("pack has no applicable targets") : L.T("the chosen parts of this theme have no applicable targets");
        return plans.Count > 0;
    }

    // Whether the plans of several layers can be written at once: no original icons and sounds to put back (what was patched before
    // them must go), and no container that one theme has whole and another in pieces.
    private static bool Mergeable(List<Plan> plans) =>
        plans.All(p => p.Target.Layer != ThemePack.StockLayer)
        && plans.GroupBy(p => p.Device, StringComparer.Ordinal).All(f => f.Select(p => ThemePack.IsPatchLayer(p.Target.Layer)).Distinct().Count() == 1);

    private List<Plan> PlanOf(ThemePackManifest manifest, ThemePack? pack, ThemePart parts)
    {
        var plans = new List<Plan>();
        var perApp = new List<Plan>();
        int iconsLeft = 0;
        foreach (ThemePackTarget target in manifest.Targets)
        {
            // An unknown layer is skipped, as ThemePack.Validate's warning promises.
            if (!ThemePackManifest.KnownLayers.Contains(target.Layer))
                continue;
            // A part the user left out is treated as if the pack did not have it.
            if ((ThemeParts.Of(target) & parts) == 0)
                continue;

            if (target.Path == AssetRoots.AllAppsBackground)
            {
                if (!IncludeAllApps)
                    continue;
                foreach (string logical in AllAppBackgrounds())
                {
                    AssetRoots.TryResolve(logical, out string each, out _);
                    plans.Add(new Plan(target, each, $"{_dataRoot}/{BackupFolder}/{logical}", logical));
                }
                continue;
            }

            if (AssetRoots.IsAppBackground(target.Path, out string titleId))
            {
                string? own = OwnBackground(titleId);
                if (own is null)
                {
                    Skipped.Add(L.F("{0}: has no background of its own", titleId));
                    continue;
                }
                AssetRoots.TryResolve(own, out string each, out _);
                perApp.Add(new Plan(target, each, $"{_dataRoot}/{BackupFolder}/{own}", own));
                continue;
            }

            if (AssetRoots.IsAppIcon(target.Path, out titleId))
            {
                List<string> icons = _files.WritesTitleIcons ? IconFiles(titleId) : [];
                if (icons.Count == 0) iconsLeft++;
                foreach (string own in icons)
                {
                    AssetRoots.TryResolve(own, out string each, out _);
                    plans.Add(new Plan(target, each, $"{_dataRoot}/{BackupFolder}/{own}", own));
                }
                continue;
            }

            if (!AssetRoots.TryResolve(target.Path, out string device, out string reason))
                throw new ThemePackException($"{target.Path}: {reason}");

            plans.Add(Locate(target, target.Path, device));
        }

        // One line for all of them: a theme can have an icon for dozens of games a console does not have.
        if (iconsLeft > 0)
            Skipped.Add(_files.WritesTitleIcons ? L.F("{0} game icon(s): not installed on this console", iconsLeft) : L.F("{0} game icon(s): restart the console once, then apply the theme again", iconsLeft));

        // The system tiles (Media Gallery, All Apps, Game Library…) each show their own stock background, not
        // bg_hub_default: they get the theme's main background too, unless the pack names the file itself.
        if (plans.FirstOrDefault(p => p.Target.Path == AssetRoots.HubBackground) is { } hub)
        {
            foreach (string logical in AssetRoots.SystemTileBackgrounds)
            {
                if (manifest.Targets.Any(t => t.Path == logical)) continue;
                AssetRoots.TryResolve(logical, out string tile, out _);
                Plan plan = Locate(hub.Target, logical, tile);
                if (_files.Exists(plan.Device))
                    plans.Add(plan);
            }
        }

        // A per-app background wins over the all-apps one for its title: drop the all-apps plan for that file.
        foreach (Plan app in perApp)
        {
            plans.RemoveAll(p => p.Device == app.Device && p.Target.Path == AssetRoots.AllAppsBackground);
            plans.Add(app);
        }

        return plans.ConvertAll(p => p with { Pack = pack });
    }

    /// <summary>
    /// Every title's own entry background that exists on the console: homebrew keeps it in
    /// <c>/user/app/&lt;TID&gt;/sce_sys/pic0.dds</c>, store apps in <c>/user/appmeta/&lt;TID&gt;/pic0.dds</c>.
    /// </summary>
    /// <summary>The logical path of a title's own entry background, or null when it has none.</summary>
    private string? OwnBackground(string titleId)
    {
        if (_files.Exists($"/user/app/{titleId}/sce_sys/pic0.dds")) return $"{AssetRoots.UserApp}/{titleId}/sce_sys/pic0.dds";
        if (_files.Exists($"/user/appmeta/{titleId}/pic0.dds")) return $"{AssetRoots.AppMeta}/{titleId}/pic0.dds";
        return null;
    }

    /// <summary>
    /// The logical paths of the title's tile icon the home screen may show; none when the title is not installed. A mounted title
    /// (ShadowMount) shows the one under <c>/user/app</c>, one from a package the one under <c>/user/appmeta</c>, but either can have
    /// both files. What tells them apart is the background: only a mounted title has it under <c>/user/app</c>. With no background
    /// at all both icons are written. This agrees with app.db for all 67 titles of a 13.00 console (2026-12-26).
    /// </summary>
    private List<string> IconFiles(string titleId)
    {
        string mounted = $"{AssetRoots.UserApp}/{titleId}/sce_sys/icon0.png", package = $"{AssetRoots.AppMeta}/{titleId}/icon0.png";
        bool inApp = _files.Exists($"/user/app/{titleId}/sce_sys/icon0.png"), inMeta = _files.Exists($"/user/appmeta/{titleId}/icon0.png");
        if (!inApp || !inMeta) return inApp ? [mounted] : inMeta ? [package] : [];
        if (_files.Exists($"/user/app/{titleId}/sce_sys/pic0.dds")) return [mounted];
        return _files.Exists($"/user/appmeta/{titleId}/pic0.dds") ? [package] : [mounted, package];
    }

    private IEnumerable<string> AllAppBackgrounds()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string tid in _files.ListDirectories("/user/app/").OrderBy(t => t, StringComparer.Ordinal))
            if (_files.Exists($"/user/app/{tid}/sce_sys/pic0.dds") && seen.Add(tid))
                yield return $"{AssetRoots.UserApp}/{tid}/sce_sys/pic0.dds";
        foreach (string tid in _files.ListDirectories("/user/appmeta/").OrderBy(t => t, StringComparer.Ordinal))
            if (!seen.Contains(tid) && _files.Exists($"/user/appmeta/{tid}/pic0.dds"))
                yield return $"{AssetRoots.AppMeta}/{tid}/pic0.dds";
    }

    // ---- device primitives ------------------------------------------------

    /// <summary>Stores <paramref name="live"/> as a backup and reads it back (as a streamed hash).</summary>
    private void WriteBackup(string logical, string backup, ReadOnlySpan<byte> live)
    {
        _files.CreateDirectoryRecursive(ParentOf(backup));

        // Written to a temporary and renamed, so an interrupted copy never becomes the permanent "original".
        string tmp = backup + ".tmp";
        _files.WriteFile(tmp, live);
        _files.Move(tmp, backup);

        string sha256 = ThemePack.Hash(live);
        if (_files.Hash(backup) != sha256)
            throw new InvalidOperationException($"backup {backup} does not match the live file");
        RecordOriginal(logical, sha256);
    }

    // Whether this plan's payload is this firmware's own file: writing it puts the original back.
    private bool IsFirmwaresOwn(Plan plan) => TryStock(plan.Logical, out string stock) && stock == plan.Target.Sha256;

    // The theme's home music at MusicVolume; the payload itself at full volume, for any other file, for the firmware's
    // own music (the original is what was asked for), or when the codec cannot read it (then Skipped says so and the
    // music plays as the theme made it).
    private byte[] MusicAtVolume(Plan plan, byte[] payload)
    {
        string name = plan.Device[(plan.Device.LastIndexOf('/') + 1)..];
        if (IsFirmwaresOwn(plan) || MusicVolume >= 1.0 || double.IsNaN(MusicVolume) || !name.StartsWith("bgm_", StringComparison.Ordinal)
            || !name.EndsWith(".at9", StringComparison.Ordinal))
            return payload;
        try
        {
            int last = 0;
            return Atrac9Codec.ScaleVolume(payload, Math.Max(0, MusicVolume), fraction =>
            {
                int percent = Math.Clamp((int)(fraction * 100), 1, 100);
                if (percent != last) Progress?.Report(StepMusic, last = percent, 100);
            });
        }
        catch (Exception ex) when (ex is ThemePackException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            Skipped.Add(L.F("{0}: the music is at its own volume ({1})", plan.Logical, ex.Message));
            return payload;
        }
    }

    // The theme's mono VAG at UiSoundVolume; at full volume the payload itself, not copied or re-encoded.
    private byte[] SoundAtVolume(byte[] vag) =>
        UiSoundVolume >= 1.0 || double.IsNaN(UiSoundVolume) ? vag : VagCodec.ScaleVolume(vag, UiSoundVolume);

    /// <summary>
    /// Writes to <c>{device}.tmp</c>, renames over the device path, then reads back (as a streamed hash) and
    /// compares. The hash is recorded in <see cref="WrittenRecord"/>. <paramref name="renamed"/> runs once the
    /// device file is replaced: a write that fails before that has left the device file as it was. Where the
    /// filesystem has no room for the new file next to the old one, a file of the same size is written in place instead
    /// (<see cref="WriteInPlace"/>); then <paramref name="renamed"/> runs before the first byte is overwritten.
    /// </summary>
    private void WriteVerified(string device, ReadOnlySpan<byte> data, string expectedSha256, Action? renamed = null)
    {
        // The app wrote this very file last time and it is still there (a look applied again, a theme over itself): checking is enough.
        if (Written().TryGetValue(device, out string? last) && last == expectedSha256 && _files.Hash(device) == expectedSha256)
        {
            renamed?.Invoke();
            return;
        }
        string tmp = device + ".tmp";
        // A leftover of a write that failed before (issue #13: half an icon container filled /system_ex), then the room
        // for the whole new file next to the old one: the rename frees the old one only once the new one is complete.
        RemoveTemporary(tmp);
        if (!HasRoom(device, data.Length, out long free))
        {
            if (!CanWriteInPlace(device, data.Length))
                throw new IOException(NoRoom(device, data.Length, free));
            WriteInPlace(device, data, renamed);
        }
        else
        {
            try
            {
                _files.WriteFile(tmp, data);
                _files.Move(tmp, device);
            }
            catch
            {
                RemoveTemporary(tmp);
                throw;
            }
            renamed?.Invoke();
        }

        string actual = _files.Hash(device);
        if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
            throw new InvalidOperationException($"verification failed for {device}: read back {actual}, expected {expectedSha256}");
        RecordWritten(device, actual);
    }

    /// <summary>Room a write keeps free on top of the file itself.</summary>
    public const long SpaceMargin = 1024 * 1024;

    /// <summary>
    /// Whether the filesystem of <paramref name="device"/> has room for a new file of <paramref name="bytes"/> next to the
    /// old one; unknown room (-1) counts as room. <paramref name="free"/> is what <see cref="IDeviceFiles.FreeBytes"/> said.
    /// </summary>
    private bool HasRoom(string device, long bytes, out long free)
    {
        free = _files.FreeBytes(device);
        return free < 0 || free >= bytes + SpaceMargin;
    }

    /// <summary>Whether <paramref name="device"/> can be overwritten where it is: it exists with exactly <paramref name="bytes"/> bytes.</summary>
    private bool CanWriteInPlace(string device, long bytes) =>
        _files.CanPatch && bytes > 0 && _files.Length(device) == bytes;

    /// <summary>
    /// Makes <paramref name="device"/> hold <paramref name="data"/> without a new file, for a filesystem with no room for
    /// the ".tmp" (issue #13: 49 MB free on /system_ex, a 106 MB icon container). Themed and stock containers have the same
    /// size and differ only in some ranges, so the live file is compared with the data piece by piece
    /// (<see cref="PatchChunkBytes"/>) and only the pieces that differ are overwritten, neighbours together. The live file is
    /// read whole as <see cref="FileBytes"/> (outside the managed heap, like every large file) and let go before the
    /// caller verifies. Unlike a rename this changes the file the system may have open, so it is the fallback only and is
    /// done in one quick pass.
    /// <para>
    /// A pass that stops half-way leaves old and new ranges mixed. The record of what the app wrote there is dropped first,
    /// so the mix is not taken for a file the system replaced (which would make it the backup); running the same restore or
    /// apply again compares the mix with the data and finishes it.
    /// </para>
    /// </summary>
    private void WriteInPlace(string device, ReadOnlySpan<byte> data, Action? renamed)
    {
        using FileBytes live = _files.ReadFile(device);
        if (live.Length != data.Length)
            throw new IOException($"{device} changed size while it was being written ({live.Length} bytes, expected {data.Length})");
        ForgetWritten(device);
        renamed?.Invoke();

        ReadOnlySpan<byte> have = live.Span;
        int chunk = Math.Max(1, PatchChunkBytes), run = Math.Max(chunk, PatchRunBytes);
        for (int start = 0; start < data.Length;)
        {
            int end = Math.Min(start + chunk, data.Length);
            if (have[start..end].SequenceEqual(data[start..end]))
            {
                start = end;
                continue;
            }
            // Neighbouring pieces that differ go in one patch, up to the most one patch carries.
            while (end < data.Length && end - start < run)
            {
                int next = Math.Min(end + chunk, data.Length);
                if (have[end..next].SequenceEqual(data[end..next])) break;
                end = next;
            }
            _files.PatchFile(device, start, data[start..end]);
            start = end;
        }
    }

    private static string NoRoom(string device, long bytes, long free) =>
        L.F("not enough space for {0}: {1} MiB needed, {2} MiB free", device, Mib(bytes + SpaceMargin), Mib(free));

    private static string Mib(long bytes) => (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Deletes a <c>.tmp</c> a write left; a failure here never hides the error that left it.</summary>
    private void RemoveTemporary(string tmp)
    {
        try
        {
            if (_files.Exists(tmp)) _files.DeleteFile(tmp);
        }
        catch
        {
            // Still there: the next write of this file tries again.
        }
    }

    private Dictionary<string, string> Written() => _written ??= ReadRecord(WrittenRecord);

    private void RecordWritten(string device, string sha256) => Record(WrittenRecord, Written(), device, sha256);

    private Dictionary<string, string> Originals() => _originals ??= ReadRecord(OriginalsRecord);

    private Dictionary<string, string> TitlePictures() => _titlePictures ??= ReadRecord(TitlePicturesRecord);

    private void RecordOriginal(string logical, string sha256) => Record(OriginalsRecord, Originals(), logical, sha256);

    // A "sha256 path" record (WrittenRecord, OriginalsRecord), by path.
    private Dictionary<string, string> ReadRecord(string name)
    {
        var record = new Dictionary<string, string>(StringComparer.Ordinal);
        string path = $"{_dataRoot}/{name}";
        if (!_files.Exists(path)) return record;
        foreach (string line in Encoding.UTF8.GetString(_files.ReadAllBytes(path)).Split('\n'))
        {
            int space = line.IndexOf(' ');
            if (space == 64) record[line[(space + 1)..].TrimEnd('\r')] = line[..space];
        }
        return record;
    }

    private void Record(string name, Dictionary<string, string> record, string key, string sha256)
    {
        if (record.TryGetValue(key, out string? known) && known == sha256) return;
        record[key] = sha256;
        SaveRecord(name, record);
    }

    /// <summary>
    /// Drops what the app last wrote to <paramref name="device"/> from <see cref="WrittenRecord"/>, as a file written
    /// in place is about to stop matching it. Without a record the file counts as the app's own (<see cref="IsReplaced"/>).
    /// </summary>
    private void ForgetWritten(string device)
    {
        if (Written().Remove(device)) SaveRecord(WrittenRecord, Written());
    }

    private void SaveRecord(string name, Dictionary<string, string> record)
    {
        string path = $"{_dataRoot}/{name}";
        _files.CreateDirectoryRecursive(ParentOf(path));
        string text = string.Concat(record.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Value} {e.Key}\n"));
        _files.WriteAllBytes(path + ".tmp", Encoding.UTF8.GetBytes(text));
        _files.Move(path + ".tmp", path);
    }

    /// <summary>Restores each already-touched target from its backup, newest first.</summary>
    private ApplyResult RollBack(string failedAt, string reason, List<Plan> touched)
    {
        var stuck = new List<string>();
        var errors = new List<string>();

        for (int i = touched.Count - 1; i >= 0; i--)
        {
            Plan plan = touched[i];
            try
            {
                using FileBytes original = _files.ReadFile(plan.Backup);
                WriteVerified(plan.Device, original.Span, ThemePack.Hash(original.Span));
            }
            catch (Exception ex)
            {
                stuck.Add(plan.Device);
                errors.Add($"{plan.Device}: {ex.Message}");
            }
        }

        string message = L.F("Apply failed at {0}: {1}.", failedAt, reason) + " ";
        if (touched.Count == 0)
            message += L.T("Nothing had been written yet.");
        else if (errors.Count == 0)
            message += L.F("Rolled back {0} target(s) to their backups.", touched.Count);
        else
            message += L.F("Rollback FAILED for {0}: {1}", string.Join(", ", stuck), string.Join("; ", errors));

        return new ApplyResult(false, message, stuck);
    }

    private List<string> ReadIndex()
    {
        string path = $"{_dataRoot}/{BackupIndex}";
        if (!_files.Exists(path)) return new List<string>();
        return Encoding.UTF8.GetString(_files.ReadAllBytes(path))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    private void AddToIndex(string logicalPath)
    {
        List<string> entries = ReadIndex();
        if (entries.Contains(logicalPath)) return;
        entries.Add(logicalPath);
        entries.Sort(StringComparer.Ordinal);
        string path = $"{_dataRoot}/{BackupIndex}";
        _files.CreateDirectoryRecursive(ParentOf(path));
        _files.WriteAllBytes(path + ".tmp", Encoding.UTF8.GetBytes(string.Join("\n", entries) + "\n"));
        _files.Move(path + ".tmp", path);
    }

    // ---- state ------------------------------------------------------------

    // The pack state.json names: the manifest's, or the one an earlier state named (a restore of some parts keeps it).
    private readonly record struct StatePack(string Id, string Name, string Version);

    private static StatePack PackOf(ThemePackManifest manifest) => new(manifest.Id, manifest.Name, manifest.Version);

    /// <summary>The pack of the theme state.json says is applied (also after a restore of some parts), or null.</summary>
    private StatePack? ReadStatePack()
    {
        try
        {
            string path = _dataRoot + "/state.json";
            if (!_files.Exists(path)) return null;
            string json = Encoding.UTF8.GetString(_files.ReadAllBytes(path));
            if (AppliedTheme.Read(json) is null || !SharpProspero.Storage.JsonValue.TryParse(json, out var root)) return null;
            var pack = root["pack"];
            return new StatePack(pack.GetString("id"), pack.GetString("name"), pack.GetString("version"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The look as the last operation left it; null when there is no look file (one made before 01.000.021).</summary>
    private List<LookLayer>? ReadLook()
    {
        try
        {
            string path = _dataRoot + "/" + Look.FileName;
            return _files.Exists(path) ? Look.Parse(Encoding.UTF8.GetString(_files.ReadAllBytes(path))) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Saves the look. A failure is ignored: the files on the console are what matters, and the look only helps to
    /// apply them again or save them as a theme.
    /// </summary>
    private void WriteLook(IReadOnlyList<LookLayer> look)
    {
        try
        {
            string path = _dataRoot + "/" + Look.FileName;
            _files.CreateDirectoryRecursive(_dataRoot);
            _files.WriteAllBytes(path + ".tmp", Encoding.UTF8.GetBytes(Look.Serialize(look)));
            _files.Move(path + ".tmp", path);
        }
        catch
        {
            // see above
        }
    }

    private void WriteState(string action, StatePack? pack, IEnumerable<(string Device, string Backup)> plans)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();

            if (pack is not { } p)
            {
                writer.WriteNull("pack");
            }
            else
            {
                writer.WriteStartObject("pack");
                writer.WriteString("id", p.Id);
                writer.WriteString("name", p.Name);
                writer.WriteString("version", p.Version);
                writer.WriteEndObject();
            }

            writer.WriteString("action", action);
            writer.WriteString("when_utc", FormatUtc(_clock()));
            if (Firmware is not null)
                writer.WriteString("firmware", Firmware);

            writer.WriteStartArray("targets");
            foreach (var (device, backup) in plans)
            {
                writer.WriteStartObject();
                writer.WriteString("path", device);
                writer.WriteString("backup", backup);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        _files.CreateDirectoryRecursive(_dataRoot);
        string statePath = _dataRoot + "/state.json";
        string tmp = statePath + ".tmp";
        _files.WriteAllBytes(tmp, buffer.WrittenSpan.ToArray());
        _files.Move(tmp, statePath);
    }

    /// <summary>ISO 8601 UTC for Unix seconds, by the days-to-civil conversion rather than DateTime (see _clock).</summary>
    public static string FormatUtc(long unixSeconds)
    {
        long days = Math.DivRem(unixSeconds, 86400, out long second);
        if (second < 0) { second += 86400; days--; }
        days += 719468;
        long era = (days >= 0 ? days : days - 146096) / 146097;
        long dayOfEra = days - era * 146097;
        long yearOfEra = (dayOfEra - dayOfEra / 1460 + dayOfEra / 36524 - dayOfEra / 146096) / 365;
        long dayOfYear = dayOfEra - (365 * yearOfEra + yearOfEra / 4 - yearOfEra / 100);
        long mp = (5 * dayOfYear + 2) / 153;
        long day = dayOfYear - (153 * mp + 2) / 5 + 1;
        long month = mp < 10 ? mp + 3 : mp - 9;
        long year = yearOfEra + era * 400 + (month <= 2 ? 1 : 0);
        return string.Create(CultureInfo.InvariantCulture,
            $"{year:D4}-{month:D2}-{day:D2}T{second / 3600:D2}:{second / 60 % 60:D2}:{second % 60:D2}Z");
    }

    private static string ParentOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    private static ApplyResult Fail(string message) => new(false, message, Array.Empty<string>());
}
