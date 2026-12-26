using ProsperoThemes.App.Library;
using ProsperoThemes.App.Ui;
using ProsperoThemes.Shared;
using SharpProspero.Graphics;
using SharpProspero.Texture;
using SharpProspero.Ui;

// --decode <picture> <png>: what the preview's own decoder makes of a JPEG or PNG (to check it against another decoder).
if (args.Length == 3 && args[0] == "--decode")
{
    using var decoded = Decode(File.ReadAllBytes(args[1]));
    File.WriteAllBytes(args[2], PngWriter.Encode(decoded.AsSurface()));
    return;
}

// --demo-pack <file>: writes the pack the preview makes in code, to look at it with other tools.
if (args.Length == 2 && args[0] == "--demo-pack")
{
    File.WriteAllBytes(args[1], PreviewDemoPack.Build(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Shared.Tests/fixtures"))) ?? throw new InvalidOperationException("The fixtures the demo pack borrows from are missing."));
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5185");
var app = builder.Build();
string assets = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "../ThemeApp/assets"));
var entries = Directory.EnumerateFiles(assets, "*.p5theme").Select(p => ThemeLibraryEntry.Inspect(p, File.ReadAllBytes(p)) with { Bundled = true }).ToList();
// Real packs to review with: every pack in PREVIEW_LIBRARY (when set), then the repository's test fixtures.
string fixtures = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "../Shared.Tests/fixtures"));
entries.AddRange(PreviewData.LoadPacks(Environment.GetEnvironmentVariable("PREVIEW_LIBRARY"), fixtures));
// A pack made in code with tile icons, pictures, music and sounds, to review the interactive preview with. Last in the
// library, so everything that counts packs from the front (the store cards, the applied one) stays as it was.
byte[]? demoPack = PreviewDemoPack.Build(fixtures);
if (demoPack is not null)
{
    ThemeLibraryEntry demo = ThemeLibraryEntry.Inspect(PreviewDemoPack.Path, demoPack);
    entries.Add(demo);
    Console.WriteLine($"loaded   {demo.Manifest.Name}  (made in code: {demoPack.Length / 1024} KiB, cover {(demo.Preview?.Length ?? 0) / 1024} KiB{string.Concat(demo.Report.Issues.Select(i => ", " + i.Message))})");
}
// --lang de shows the app in German (a code of L.Languages), as the console's language or the setting would.
int lang = Array.IndexOf(args, "--lang");
if (lang >= 0 && lang + 1 < args.Length)
{
    L.Use(args[lang + 1], code => File.ReadAllText(Path.Combine(assets, "../sce_sys/prospero-themes/lang", code + ".json")));
    if (L.Code != args[lang + 1]) throw new ArgumentException("No texts for the language " + args[lang + 1]);
}
var browser = new ThemeBrowser();
browser.SetCount(entries.Count);
// The Library's packs on screen: all of them, or the ones the Library's search leaves (what the app keeps as its shown list; the
// browser's Selected indexes this one).
IReadOnlyList<ThemeLibraryEntry> libraryShown = entries;
using var canvas = new PixelBuffer(1920, 1080);
using var renderer = new ThemeRenderer(name => File.ReadAllBytes(Path.Combine(assets, name)), Decode);
renderer.Status = "PC preview";
renderer.LibraryStatus = "This preview uses the same renderer as the native PS5 app.";
var gate = new object();
// The preview of a theme: what the app does with workers and the console's audio, done at once here and without sound.
using var preview = new PreviewController(renderer, browser, new NullPreviewAudio(), Decode,
    path => path == PreviewDemoPack.Path ? demoPack! : File.ReadAllBytes(path), new InlineWorker());
// One frame of buttons the way the app feeds them to the browser and the preview (music is Square, controls are Triangle).
void Press(UiInput input, bool square = false, bool triangle = false)
{
    preview.BeforeUpdate(libraryShown);
    browser.Update(input, preview: square, triangle: triangle);
    Dispatch(browser.TakeAction());
    preview.Update(libraryShown);
}

// What the app does for LibraryFilter: the shown packs, the counts for the browser, the focus on the first match.
void ShowFiltered()
{
    libraryShown = LibraryFilter.Apply(entries, browser.LibraryQuery);
    browser.SetCount(libraryShown.Count, entries.Count);
    browser.Select(0);
    renderer.LibraryReordered();
}

// The Community tab: a store list from the loaded packs, card 2 already in the library, card 3 with an update.
List<CommunityTheme> store = PreviewData.Store(entries);
renderer.Community = store;
for (int i = 0; i < store.Count; i++)
    if (entries[i].Preview is { } cover) renderer.CommunityPreviews[store[i].Id] = cover;
renderer.CommunityInLibrary = PreviewData.Card(store, 1);
renderer.CommunityUpdates = PreviewData.Card(store, 2);
renderer.CommunityLiked = PreviewData.Card(store, 3);
renderer.CommunityListSort = (int)CommunitySort.Top;
renderer.SelectedCommunityId = store.Count > 0 ? store[0].Id : null;
browser.SetCommunityCount(store.Count);

// What the app does when a list arrives for the browser's sort and category: the store's answer replaces the list, the sort
// and category it was loaded with, and the card count.
void ReloadStore()
{
    string query = browser.CommunityQuery;
    List<CommunityTheme> shown = PreviewData.Listing(store, (CommunitySort)browser.CommunitySort, CommunityCategories.IdAt(browser.CommunityCategory), query);
    renderer.Community = shown;
    renderer.CommunityListSort = browser.CommunitySort;
    renderer.CommunityListCategory = browser.CommunityCategory;
    renderer.CommunityListQuery = query;
    renderer.CommunityStatus = shown.Count == 0 ? (query.Length > 0 ? $"No themes match “{query}”." : "No themes in this category yet.") : "";
    renderer.SelectedCommunityId = shown.Count > 0 ? shown[0].Id : null;
    browser.SetCommunityCount(shown.Count);
}

// The store card under the cursor, and the library pack the preview's built-in store made it from (card i is entries[i]).
CommunityTheme? CardUnderCursor() => browser.CommunitySelected >= 0 && browser.CommunitySelected < renderer.Community.Count ? renderer.Community[browser.CommunitySelected] : null;
ThemeLibraryEntry? EntryOf(CommunityTheme? card) =>
    card is not null && card.Id.StartsWith("store-", StringComparison.Ordinal) && int.TryParse(card.Id["store-".Length..], out int i) && i < entries.Count ? entries[i] : null;
void SyncCard() => renderer.SelectedCommunityId = CardUnderCursor()?.Id;

// The Avatars tab: a store list of buildings, every avatar with the fixture's preview (one without a picture yet and one whose
// picture does not decode, to show the letter disc), a couple liked and a couple already in the app's avatars.
List<StoreAvatar> avatarStore = PreviewData.AvatarStore();
byte[]? housePreview = null;
if (File.Exists(Path.Combine(fixtures, "avatar-house.p5avatar")))
    housePreview = AvatarPack.Open(File.ReadAllBytes(Path.Combine(fixtures, "avatar-house.p5avatar"))).Preview();
IReadOnlySet<string> avatarLiked = new HashSet<string>(["house-1", "house-4"], StringComparer.Ordinal);
IReadOnlySet<string> avatarInLibrary = new HashSet<string>(["house-2", "house-7"], StringComparer.Ordinal);

// What the app does when the Avatars list arrives: the store's answer for the browser's sort replaces the list and its pictures.
void ReloadAvatarStore()
{
    string query = browser.AvatarStoreQuery;
    List<StoreAvatar> shown = PreviewData.AvatarListing(avatarStore, (CommunitySort)browser.AvatarStoreSort, query);
    renderer.ResetAvatarStore();
    renderer.AvatarStore = shown;
    foreach (StoreAvatar a in shown)
    {
        if (a.Id == "house-10") continue;   // its picture has not arrived
        if (a.Id == "house-11") renderer.AvatarStorePreviews[a.Id] = [1, 2, 3, 4];   // one that does not decode
        else if (housePreview is not null) renderer.AvatarStorePreviews[a.Id] = housePreview;
    }
    renderer.AvatarStoreInLibrary = avatarInLibrary;
    renderer.AvatarStoreLiked = avatarLiked;
    renderer.AvatarStoreListSort = browser.AvatarStoreSort;
    renderer.AvatarStoreListQuery = query;
    renderer.AvatarStoreStatus = shown.Count == 0 && query.Length > 0 ? $"No avatars match \u201c{query}\u201d." : "";
    renderer.AvatarStoreError = false;
    browser.SetAvatarStoreCount(shown.Count);
}

// What the app does for the browser's actions that the preview can show: the music, and the store card's preview and downloads. The
// pack of a card is the library pack it was made from; nothing is fetched, written or applied here.
void Dispatch(ThemeAction action)
{
    if (action == ThemeAction.PreviewMusic) preview.ToggleMusic();
    if (action == ThemeAction.AvatarStoreRefresh) ReloadAvatarStore();
    if (action == ThemeAction.LibraryFilter) ShowFiltered();
    if (action is ThemeAction.AvatarLike or ThemeAction.AvatarDownload or ThemeAction.AvatarDownloadSet
        && browser.AvatarStoreSelected >= 0 && browser.AvatarStoreSelected < renderer.AvatarStore.Count)
    {
        StoreAvatar a = renderer.AvatarStore[browser.AvatarStoreSelected];
        if (action == ThemeAction.AvatarLike)
        {
            avatarLiked = avatarLiked.Contains(a.Id)
                ? new HashSet<string>(avatarLiked.Where(id => id != a.Id), StringComparer.Ordinal)
                : new HashSet<string>(avatarLiked, StringComparer.Ordinal) { a.Id };
            renderer.AvatarStoreLiked = avatarLiked;
        }
        else
        {
            avatarInLibrary = new HashSet<string>(avatarInLibrary, StringComparer.Ordinal) { a.Id };
            renderer.AvatarStoreInLibrary = avatarInLibrary;
            renderer.Notify(action == ThemeAction.AvatarDownloadSet
                ? $"\u201c{a.Name}\u201d is now your profile picture (PC preview only)."
                : $"\u201c{a.Name}\u201d is now in your avatars (PC preview only).", NoticeLevel.Success);
        }
    }
    if (action is not (ThemeAction.CommunityPreview or ThemeAction.CommunityDownload or ThemeAction.CommunityDownloadApply)) return;
    if (CardUnderCursor() is not { } card || EntryOf(card) is not { } entry) return;
    if (action == ThemeAction.CommunityPreview)
    {
        // The app fetches the pack and hands it over; here the pack is already at hand.
        preview.ShowStorePack(entry with { Path = "store:" + card.Id }, entry.Path == PreviewDemoPack.Path ? demoPack! : File.ReadAllBytes(entry.Path));
        if (!browser.OpenCommunityPreview()) preview.DropStorePack();
        return;
    }
    renderer.CommunityInLibrary = new HashSet<string>(renderer.CommunityInLibrary, StringComparer.Ordinal) { card.Id };
    renderer.CommunityUpdates = new HashSet<string>(renderer.CommunityUpdates.Where(id => id != card.Id), StringComparer.Ordinal);
    renderer.Notify($"“{card.Name}” is now in your library (PC preview only).", NoticeLevel.Success);
    if (action == ThemeAction.CommunityDownloadApply)
    {
        // The scan after the download selects the pack and the browser asks to apply it, as it does for the Detail's X. A search that
        // hides the pack is taken off first.
        if (!libraryShown.Contains(entry)) { browser.ClearLibraryQuery(); ShowFiltered(); }
        browser.Select(libraryShown.ToList().IndexOf(entry));
        browser.ApplyAfterDownload();
    }
}

if (args.Contains("--bench"))
{
    // Frame cost of the shared renderer per view; the console's budget at 60 Hz is 16.7 ms. Each step is one frame of
    // input; the views are measured in this order, so the dialogs open from the detail and system views before them.
    var press = new UiInput(false, false, false, false, true, false);
    var down = new UiInput(false, true, false, false, false, false);
    var cancel = new UiInput(false, false, false, false, false, true);
    var steps = new (string Name, Action Setup)[]
    {
        ("library", () => { }),
        ("detail", () => browser.Update(press)),
        ("dialog-apply-scope", () => browser.Update(press, asksScope: true)),
        ("dialog-apply", () => { browser.Update(cancel); browser.Update(press); }),
        ("dialog-apply-parts", () => { browser.Update(cancel); browser.Update(press, parts: ThemePart.All, sounds: false); }),
        ("detail again", () => browser.Update(cancel)),
        ("system", () => { browser.Update(cancel); browser.Update(UiInput.None with { PageUp = true }); }),
        ("system-restore", () => { for (int i = 0; i < ThemeBrowser.SystemRowCount - 1; i++) browser.Update(down); }),
        ("dialog-restore", () => browser.Update(press)),
        ("toast", () => { browser.Update(cancel); renderer.Notify("Applied and verified 27 target(s).", NoticeLevel.Success); }),
        ("community", () => { for (int i = 0; i < 3; i++) browser.Update(UiInput.None with { PageUp = true }); renderer.ClearNotice(); }),
        ("community-chips", () => browser.Update(UiInput.None with { Up = true })),   // the first chip focused: its ring instead of the card's
        ("community-chips-end", () => { for (int i = 0; i < ThemeBrowser.CommunityChipCount; i++) browser.Update(UiInput.None with { Right = true }); }),   // the row scrolled to its last chip
    };
    foreach (var (name, setup) in steps)
    {
        setup();
        for (int i = 0; i < 20; i++) renderer.Draw(canvas.AsSurface(), browser, entries, 3 + i / 60.0, 1 / 60.0);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        const int frames = 200;
        for (int i = 0; i < frames; i++) renderer.Draw(canvas.AsSurface(), browser, entries, 4 + i / 60.0, 1 / 60.0);
        Console.WriteLine($"{name}: {watch.Elapsed.TotalMilliseconds / frames:F2} ms/frame");
    }

    // The preview, of a pack without previews (stand-in tiles on the cover) and of the demo pack (tile icons, pictures).
    // Each frame is timed apart, so the dearest one shows next to the average: the mixing of a picture change is the
    // heaviest frame, a fade step. Loading (the worker's job in the app) is done before the timing starts.
    void Preview(string name, int select, Action<int> input, int frames = 240)
    {
        while (browser.View != ThemeView.Library) browser.Update(UiInput.None with { PageUp = true });
        browser.Update(UiInput.None with { Home = true });   // each preview starts from the Library
        for (int i = 0; i < select; i++) browser.Update(UiInput.None with { Right = true });
        Press(UiInput.None, square: true);
        for (int i = 0; i < 180; i++)
        {
            renderer.Draw(canvas.AsSurface(), browser, entries, 3 + i / 60.0, 1 / 60.0);
            preview.Update(entries);
        }
        var times = new double[frames];
        var watch = new System.Diagnostics.Stopwatch();
        for (int i = 0; i < frames; i++)
        {
            input(i);
            preview.Update(entries);
            watch.Restart();
            renderer.Draw(canvas.AsSurface(), browser, entries, 10 + i / 60.0, 1 / 60.0);
            times[i] = watch.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        Console.WriteLine($"{name}: {times.Average():F2} ms/frame, median {times[frames / 2]:F2}, 95th {times[frames * 95 / 100]:F2}, worst {times[^1]:F2}");
        while (browser.View == ThemeView.Preview) Press(UiInput.None with { Cancel = true });
    }
    var right = UiInput.None with { Right = true };
    var left = UiInput.None with { Left = true };
    // Keeps the row sliding: a step every ten frames, back and forth over the Games section.
    void Walk(int i) { if (i % 10 == 0) Press(i / 10 % 8 < 4 ? right : left); }
    Preview("preview (pack without previews, at rest)", 1, _ => { });
    Preview("preview (pack without previews, walking)", 1, Walk);
    int demo = entries.Count - 1;
    if (demoPack is not null)
    {
        Preview("preview (demo pack, at rest)", demo, _ => { });
        // Tiles 0 to 2 and back: the pictures change (cover, own picture), so the cross-fade runs.
        Preview("preview (demo pack, walking and fading)", demo, i => { if (i % 30 == 0) Press(i / 30 % 6 < 3 ? right : left); });
        Preview("preview (demo pack, walking)", demo, Walk);
        // Along the whole Games row and back, a move every 20 frames: five distinct pictures (the cover, three apps' own and the
        // all-apps one), so pictures are made on the worker (not timed) and the cover and the washed layers are copied from the cache.
        Preview("preview (demo pack, walking the whole row and back)", demo, i => { if (i % 20 == 0) Press(i / 20 % 26 < 13 ? right : left); }, frames: 560);
        Preview("preview (demo pack, control centre)", demo, i => { if (i == 0) Press(UiInput.None, triangle: true); if (i % 10 == 0) Press(i / 10 % 8 < 4 ? right : left); });
    }
    var picture = new System.Diagnostics.Stopwatch();
    using (var source = new PixelBuffer(1920, 1080))
    {
        picture.Restart();
        ThemeRenderer.BuildPreviewPicture(source, smooth: false).Dispose();
        Console.WriteLine($"building a preview picture from a 1080p source: {picture.Elapsed.TotalMilliseconds:F1} ms");
        using var small = new PixelBuffer(1280, 720);
        picture.Restart();
        ThemeRenderer.BuildPreviewPicture(small, smooth: true).Dispose();
        Console.WriteLine($"building a preview picture from a 720p source (smooth): {picture.Elapsed.TotalMilliseconds:F1} ms");
    }
    return;
}

if (args.Contains("--screenshots"))
{
    string output = Path.Combine(app.Environment.ContentRootPath, "out");
    Directory.CreateDirectory(output);
    foreach (string old in Directory.GetFiles(output))
        if (Path.GetExtension(old).ToLowerInvariant() is ".bmp" or ".png") File.Delete(old);

    // The theme the console shows: the second pack, so its library card and its detail cover carry the Applied badge.
    renderer.AppliedId = entries[Math.Min(1, entries.Count - 1)].Manifest.Id;
    // The app's default store: its web creator is what the QR code on the USB Import card points to.
    browser.StoreUrl = AppSettings.DefaultStoreUrl;

    // Draws the frame as the app would at 60 Hz: 61 frames over one second, so the focus underline and the view's
    // slide-in have settled, and the store keyboard's caret is on at the saved frame (a whole second, 4.0 s).
    // The shot must show the view (and the dialog) it is named for.
    // The preview loads its pictures between frames (here at once), so a shot of it needs the controller after every frame.
    void Save(string name, ThemeView expected, DialogKind dialog = DialogKind.None, int frames = 60)
    {
        if (browser.View != expected) throw new InvalidOperationException($"{name}: the browser is on {browser.View}, not {expected}");
        if (browser.Dialog != dialog) throw new InvalidOperationException($"{name}: the dialog is {browser.Dialog}, not {dialog}");
        for (int i = 0; i <= frames; i++)
        {
            renderer.Draw(canvas.AsSurface(), browser, libraryShown, 3 + i / 60.0, 1 / 60.0);
            preview.Update(libraryShown);
        }
        File.WriteAllBytes(Path.Combine(output, name + ".png"), PngWriter.Encode(canvas.AsSurface()));
        Console.WriteLine("saved " + name + ".png");
    }
    // Frames of a screen as the app shows them while the pad is left alone (the eased scrolls settle).
    void Settle() { for (int i = 0; i <= 60; i++) renderer.Draw(canvas.AsSurface(), browser, libraryShown, 3 + i / 60.0, 1 / 60.0); }
    Save("library", ThemeView.Library);
    browser.Update(UiInput.None with { Right = true }); Save("library-second", ThemeView.Library);   // Selected moved right by one: the applied pack
    browser.Update(UiInput.None with { Right = true }); Save("library-applied", ThemeView.Library);   // the badge on a card that is not focused
    renderer.LibrarySort = LibrarySort.Newest; Save("library-newest", ThemeView.Library);   // the order named next to the count
    renderer.LibrarySort = LibrarySort.Name;
    // Two themes combined: the row ends with the card that saves the look, and its hero says what goes in.
    renderer.Look = [new LookLayer(entries[0].Path, entries[0].Manifest.Id, entries[0].Manifest.Name, ThemePart.Background),
        new LookLayer(entries[1].Path, entries[1].Manifest.Id, entries[1].Manifest.Name, ThemePart.Sounds | ThemePart.Icons)];
    browser.LookSavable = true;
    browser.Update(UiInput.None with { End = true }); Save("library-look", ThemeView.Library);
    browser.LookSavable = false;
    browser.Select(2);   // back on the third pack, as before the card
    browser.Update(UiInput.None with { Left = true });
    // The rest of the sequence keeps the second pack selected, so detail and preview show a real pack.
    var press = new UiInput(false, false, false, false, true, false);
    var back = new UiInput(false, false, false, false, false, true);
    var down = new UiInput(false, true, false, false, false, false);
    var up = new UiInput(true, false, false, false, false, false);
    // The Library's search: Up from the packs focuses the chip beside "Your collection", X opens the keyboard, Options filters. The app
    // shows the packs that match (LibraryFilter) and tells the browser the counts; the shots show the chip, the keyboard, the narrowed
    // row, a term nothing matches, and the row again after the chip's X took the term off.
    {
        var kRight = UiInput.None with { Right = true };
        var kLeft = UiInput.None with { Left = true };
        void TypeInLibrary(string text)
        {
            foreach (char ch in text)
            {
                var keys = browser.SearchEditor.Keys;
                int row = -1, column = -1;
                for (int r = 0; r < keys.Count && row < 0; r++)
                    for (int c = 0; c < keys[r].Count; c++)
                        if (keys[r][c].Text == ch.ToString()) { row = r; column = c; break; }
                if (row < 0) throw new InvalidOperationException($"No key types {ch}");
                while (browser.SearchEditor.Row != row) browser.Update(browser.SearchEditor.Row < row ? down : up);
                while (browser.SearchEditor.Column != column) browser.Update(browser.SearchEditor.Column < column ? kRight : kLeft);
                browser.Update(press);
            }
        }
        void ApplyLibrarySearch()
        {
            browser.Update(UiInput.None, options: true);
            if (browser.TakeAction() != ThemeAction.LibraryFilter) throw new InvalidOperationException("Options did not ask for the library filter");
            ShowFiltered();
        }
        browser.Update(up);
        if (!browser.LibrarySearchFocused) throw new InvalidOperationException("Up from the packs did not focus the library search chip");
        Save("library-search-chip", ThemeView.Library);
        browser.Update(press);
        string libraryWord = new string(entries[1].Manifest.Name.ToLowerInvariant().Where(char.IsAsciiLetterLower).Take(4).ToArray());
        TypeInLibrary(libraryWord);
        Save("library-search-keyboard", ThemeView.Search);
        ApplyLibrarySearch();
        Save("library-search", ThemeView.Library);
        browser.Update(press);   // the chip's X takes the term off
        if (browser.TakeAction() != ThemeAction.LibraryFilter) throw new InvalidOperationException("X on the library chip did not take the term off");
        ShowFiltered();
        browser.Update(press);
        TypeInLibrary("qqxz");
        ApplyLibrarySearch();
        Save("library-search-none", ThemeView.Library);
        browser.Update(press);
        browser.TakeAction();
        ShowFiltered();
        browser.Update(down);
        browser.Select(1);   // the second pack stays selected for the rest of the shots
        Save("library-after-search", ThemeView.Library);
    }
    browser.Update(press); Save("detail", ThemeView.Detail);
    // What the console has of the pack, once the app checked it: everything, then a console without some of its files.
    {
        ThemeLibraryEntry open = entries[browser.Selected];
        renderer.PackFits[open.Path] = new PackFit(Array.Empty<ThemePackTarget>()); Save("detail-fit", ThemeView.Detail);
        var lacking = open.Manifest.Targets.Where(t => t.Path.StartsWith(AssetRoots.Rnps + "/", StringComparison.Ordinal)).Take(3).ToList();
        if (lacking.Count == 0) lacking = open.Manifest.Targets.TakeLast(1).ToList();
        renderer.PackFits[open.Path] = new PackFit(lacking); Save("detail-fit-missing", ThemeView.Detail);
        renderer.PackFits.Clear();
    }
    // Apply asks first: for a pack with an all-apps background it asks where that goes (focus on the saved answer).
    browser.Update(press, asksScope: true); Save("dialog-apply-scope", ThemeView.Detail, DialogKind.ApplyScope);
    browser.Update(back);
    browser.Update(press); Save("dialog-apply", ThemeView.Detail, DialogKind.Apply);
    browser.Update(back);
    // A pack with every part, sounds turned off: they start unticked; the focus is on Apply theme.
    browser.Update(press, parts: ThemePart.All, sounds: false); Save("dialog-apply-parts", ThemeView.Detail, DialogKind.ApplyParts);
    browser.Update(up); Save("dialog-apply-parts-focus", ThemeView.Detail, DialogKind.ApplyParts);
    browser.Update(back);
    // The first apply on a console another tool had themed: the notice says once what Restore defaults cannot bring back, then the
    // restart question the same apply asked for opens.
    renderer.NoOriginalKinds = NoOriginalKind.Backgrounds | NoOriginalKind.IconsAndSounds | NoOriginalKind.Music;
    renderer.SetNotice(NoOriginalNotice.NoBackup, renderer.NoOriginalKinds);
    browser.TellNoOriginal();
    browser.AskRestartShell();
    Save("dialog-no-original", ThemeView.Detail, DialogKind.NoOriginal);
    browser.Update(press); Save("dialog-no-original-then-restart", ThemeView.Detail, DialogKind.RestartShell);
    browser.Update(back); browser.TakeAction();
    renderer.NoOriginalKinds = NoOriginalKind.IconsAndSounds;
    renderer.SetNotice(NoOriginalNotice.NoBackup, renderer.NoOriginalKinds);
    browser.TellNoOriginal(); Save("dialog-no-original-icons", ThemeView.Detail, DialogKind.NoOriginal);
    browser.Update(press);
    // After Restore defaults: with every kind, the longest texts; then the message this version shows once.
    const NoOriginalKind every = NoOriginalKind.Backgrounds | NoOriginalKind.AppBackgrounds | NoOriginalKind.TileIcons | NoOriginalKind.IconsAndSounds | NoOriginalKind.Music | NoOriginalKind.Other;
    renderer.SetNotice(NoOriginalNotice.NotFound, every);
    browser.TellNoOriginal(); Save("dialog-restore-not-found", ThemeView.Detail, DialogKind.NoOriginal);
    browser.Update(press);
    renderer.SetNotice(NoOriginalNotice.RestartNeeded, every);
    browser.TellNoOriginal(); Save("dialog-restore-restart", ThemeView.Detail, DialogKind.NoOriginal);
    browser.Update(press);
    browser.TellNews(); Save("dialog-news", ThemeView.Detail, DialogKind.News);
    browser.Update(press);
    renderer.NoOriginalKinds = NoOriginalKind.None;
    // A pack without previews: stand-in tiles on its cover, the same as before the tiles got icons.
    Press(UiInput.None, square: true); Save("preview", ThemeView.Preview);
    Press(press); Save("artwork", ThemeView.Preview);
    Press(back); Press(back);   // leaves the preview for the Detail, then the Detail for the Library
    if (browser.View != ThemeView.Library) throw new InvalidOperationException("The preview did not lead back to the Library");
    // The demo pack, last in the library: the pack's tile icons, a picture behind the focused tile, the control centre.
    if (demoPack is not null)
    {
        var l1 = UiInput.None with { PageUp = true };
        var r1 = UiInput.None with { PageDown = true };
        var toRight = UiInput.None with { Right = true };
        var toLeft = UiInput.None with { Left = true };
        browser.Update(UiInput.None with { End = true });
        Press(UiInput.None, square: true); Save("preview-demo", ThemeView.Preview);                 // Store: no picture of its own, so the cover
        Press(toRight); Press(toRight); Save("preview-demo-system-picture", ThemeView.Preview);      // Game Library: its own picture
        for (int i = 0; i < 3; i++) Press(toRight);
        Save("preview-demo-app-picture", ThemeView.Preview);                                         // an app with a (progressive JPEG) picture of its own
        Press(toRight); Save("preview-demo-app-picture-2", ThemeView.Preview);
        Press(toRight); Save("preview-demo-all-apps", ThemeView.Preview);                            // an app without one: the all-apps picture
        for (int i = 0; i < 8; i++) Press(toRight);
        Save("preview-demo-end", ThemeView.Preview);                                                 // the last tile: the row has scrolled
        Press(r1); Save("preview-demo-media", ThemeView.Preview);
        Press(l1);
        for (int i = 0; i < 6; i++) Press(toLeft);
        Settle();
        // Part-way through the change of picture (the all-apps one to the sunset), a bit under half a second in.
        Press(toLeft); Save("preview-demo-fade", ThemeView.Preview, frames: 9);
        Press(UiInput.None, triangle: true); Save("preview-demo-control-centre", ThemeView.Preview);
        for (int i = 0; i < 3; i++) Press(toRight);
        Save("preview-demo-control-centre-focus", ThemeView.Preview);                                // a stand-in (Game Base) focused
        Press(toLeft); Save("preview-demo-control-centre-icon", ThemeView.Preview);                  // the pack's render (Notifications)
        Press(UiInput.None, triangle: true); Press(press); Save("preview-demo-artwork", ThemeView.Preview);   // overlay hidden
        Press(press); Press(back);
        if (browser.View != ThemeView.Library) throw new InvalidOperationException("The demo preview did not lead back to the Library");
        browser.Update(UiInput.None with { Home = true });
        browser.Update(UiInput.None with { Right = true });   // the second pack stays selected for the rest of the shots
    }
    browser.Update(UiInput.None with { PageDown = true }); SyncCard(); Save("community", ThemeView.Community);

    // Square on a card previews that theme without adding it to the library (the app fetches the pack first; here it is at hand).
    // Circle comes back to the store, onto the same card.
    var nextCard = UiInput.None with { Right = true };
    var previousCard = UiInput.None with { Left = true };
    Press(nextCard);
    SyncCard();
    Press(UiInput.None, square: true);
    Save("community-preview", ThemeView.Preview);
    Press(nextCard);
    Save("community-preview-moved", ThemeView.Preview);
    Press(back);
    if (browser.View != ThemeView.Community || browser.CommunitySelected != 1) throw new InvalidOperationException("The store preview did not lead back to its card");
    Save("community-after-preview", ThemeView.Community);

    // X on a card asks first: Download, Download and apply, Cancel. A card with a newer version says Update.
    SyncCard();
    browser.Update(press); Save("dialog-community-download", ThemeView.Community, DialogKind.CommunityDownload);
    browser.Update(back);
    browser.Update(nextCard); SyncCard();
    browser.Update(press, communityUpdate: renderer.CommunityUpdates.Contains(renderer.SelectedCommunityId ?? ""));
    Save("dialog-community-update", ThemeView.Community, DialogKind.CommunityDownload);
    // "Download and apply": the pack is in the library now, selected, and the Detail's apply question follows. Nothing is applied.
    browser.Update(down);
    browser.Update(press);
    Dispatch(browser.TakeAction());
    ThemeLibraryEntry fetched = entries[browser.Selected];
    browser.Update(UiInput.None, parts: ThemeParts.In(fetched.Manifest), asksScope: fetched.Manifest.Targets.Any(t => t.Path == AssetRoots.AllAppsBackground));
    Save("dialog-community-download-apply", ThemeView.Detail, browser.Dialog);
    browser.Update(back);   // the question is cancelled: the pack's Detail
    browser.Update(back);   // and the Library
    browser.Update(UiInput.None with { PageDown = true });
    browser.Update(previousCard); browser.Update(previousCard); browser.Update(previousCard);
    browser.Select(1);
    SyncCard();
    renderer.ClearNotice();

    // The category filter. What the app does for a chip: X asks for the list of that category, and when it arrives the
    // list, the category it was loaded with and the card count are replaced (the store answers with the cards in it).
    var right = UiInput.None with { Right = true };
    var left = UiInput.None with { Left = true };
    void PickCategory()
    {
        browser.Update(press);
        if (browser.TakeAction() != ThemeAction.CommunityRefresh) throw new InvalidOperationException("X on a chip did not ask for a refresh");
        ReloadStore();
    }
    // Up from the first card focuses the chips; pick Games, then move on to Space: the shot shows the chosen chip (white)
    // next to the focused one (ring).
    browser.Update(up);
    if (!browser.CommunityChipFocused) throw new InvalidOperationException("Up from the first card did not focus the chips");
    browser.Update(right); browser.Update(right); PickCategory();
    for (int i = 0; i < 4; i++) browser.Update(right);   // Space
    Save("community-chips", ThemeView.Community);
    // The row scrolled to its last chip.
    for (int i = 0; i < ThemeBrowser.CommunityChipCount; i++) browser.Update(right);
    Save("community-chips-end", ThemeView.Community);
    // Back on the cards, the list is the filtered one and the count line says so.
    for (int i = 0; i < ThemeBrowser.CommunityChipCount; i++) browser.Update(left);
    Settle();
    browser.Update(down); Save("community-category", ThemeView.Community);
    // A category without themes: the chips stay focused so another one can be picked.
    browser.Update(up);
    for (int i = 0; i < 2; i++) browser.Update(right);   // Cartoon
    browser.StoreUrl = "http://192.168.0.5:8080";
    PickCategory(); Save("community-empty-category", ThemeView.Community);
    // Back to all themes (the chip right of the search one), then the search and the empty store of the next shots.
    for (int i = 0; i < ThemeBrowser.CommunityChipCount; i++) browser.Update(left);
    browser.Update(right);
    PickCategory();
    browser.StoreUrl = AppSettings.DefaultStoreUrl;

    // The search: X on the chip at the start of the row opens the keyboard, Options searches for what was typed.
    // Typing moves the focus to each key as a pad would.
    void Type(string text)
    {
        foreach (char ch in text)
        {
            var keys = browser.SearchEditor.Keys;
            int row = -1, column = -1;
            for (int r = 0; r < keys.Count && row < 0; r++)
                for (int c = 0; c < keys[r].Count; c++)
                    if (keys[r][c].Text == ch.ToString()) { row = r; column = c; break; }
            if (row < 0) throw new InvalidOperationException($"No key types '{ch}'");
            while (browser.SearchEditor.Row != row) browser.Update(browser.SearchEditor.Row < row ? down : up);
            while (browser.SearchEditor.Column != column) browser.Update(browser.SearchEditor.Column < column ? right : left);
            browser.Update(press);
        }
    }
    void Search()
    {
        browser.Update(UiInput.None, options: true);
        if (browser.TakeAction() != ThemeAction.CommunityRefresh) throw new InvalidOperationException("Options did not ask for the search");
        ReloadStore();
    }
    browser.Update(left);
    Save("community-search-chip", ThemeView.Community);
    browser.Update(press);
    // A word from the first card's name, so the search finds it.
    string word = new string(store[0].Name.ToLowerInvariant().Where(char.IsAsciiLetterLower).Take(4).ToArray());
    Type(word);
    Save("community-search-keyboard", ThemeView.Search);
    Search();
    Settle();
    Save("community-search", ThemeView.Community);
    // A term nothing matches.
    browser.Update(press);                                   // takes the search off
    if (browser.TakeAction() != ThemeAction.CommunityRefresh) throw new InvalidOperationException("X on the search chip did not take the term off");
    browser.Update(press);
    Type("qqxz");
    Search();
    Save("community-search-none", ThemeView.Community);
    browser.Update(press);
    browser.TakeAction();
    ReloadStore();
    // Cards whose pictures are still on their way: the picture area shimmers until they are in.
    {
        var loaded = renderer.Community;
        renderer.Community = loaded.Select(t => t with { Id = t.Id + "-loading", PreviewUrl = "http://192.168.0.5:8080/p.png" }).ToList();
        renderer.CommunityPicturesLoading = true;
        browser.Update(down);
        Save("community-loading", ThemeView.Community, frames: 40);
        renderer.CommunityPicturesLoading = false;
        renderer.Community = loaded;
    }
    browser.StoreUrl = "";
    browser.StoreUrl = "";
    // An empty store on the same tab, with the app's own message for a store that is not set up.
    renderer.ResetCommunity();
    renderer.Community = Array.Empty<CommunityTheme>();
    renderer.CommunityInLibrary = new HashSet<string>(StringComparer.Ordinal);
    renderer.CommunityUpdates = new HashSet<string>(StringComparer.Ordinal);
    renderer.SelectedCommunityId = null;
    renderer.CommunityStatus = "No store set. On the System tab, choose Store address and enter the address.";
    browser.SetCommunityCount(0);
    Save("community-empty", ThemeView.Community);
    // The Avatars tab (after Themes): the store's avatars as round faces, six to a row.
    browser.StoreUrl = AppSettings.DefaultStoreUrl;
    browser.Update(UiInput.None with { PageDown = true });
    if (browser.TakeAction() != ThemeAction.AvatarStoreRefresh) throw new InvalidOperationException("The Avatars tab did not ask for its list");
    renderer.AvatarStoreStatus = "";
    renderer.Busy = true; Save("avatars-tab-loading", ThemeView.Avatars); renderer.Busy = false;   // nothing yet: the app is fetching
    renderer.AvatarStoreListSort = (int)CommunitySort.Top; Save("avatars-tab-empty", ThemeView.Avatars);   // a list that came back empty
    renderer.AvatarStoreListSort = -1; Save("avatars-tab-not-loaded", ThemeView.Avatars);
    renderer.AvatarStoreError = true; renderer.AvatarStoreStatus = "Can\u2019t reach the store: the connection timed out.";
    Save("avatars-tab-error", ThemeView.Avatars);
    renderer.AvatarStoreError = false; renderer.AvatarStoreStatus = "";
    browser.StoreUrl = ""; Save("avatars-tab-no-store", ThemeView.Avatars);
    browser.StoreUrl = AppSettings.DefaultStoreUrl;
    ReloadAvatarStore();
    Save("avatars-tab", ThemeView.Avatars);
    browser.Update(press); Save("dialog-avatar-download", ThemeView.Avatars, DialogKind.AvatarDownload);
    browser.Update(down); Save("dialog-avatar-download-set", ThemeView.Avatars, DialogKind.AvatarDownload);
    browser.Update(back);
    browser.Update(UiInput.None with { End = true });   // the last card, in the third row: the grid has scrolled
    Save("avatars-tab-scrolled", ThemeView.Avatars);
    browser.Update(UiInput.None, preview: true);   // Square: the next sort (Most downloaded), the list is loaded for it
    if (browser.TakeAction() != ThemeAction.AvatarStoreRefresh) throw new InvalidOperationException("Square on the Avatars tab did not ask for the list");
    ReloadAvatarStore();
    Save("avatars-tab-sort-downloads", ThemeView.Avatars);
    // The search: Up from the first row focuses the chip after the Sort hint, X opens the keyboard, Options asks the store for the term.
    browser.Update(up);
    if (!browser.AvatarSearchFocused) throw new InvalidOperationException("Up from the first row did not focus the avatar search chip");
    Save("avatars-tab-search-chip", ThemeView.Avatars);
    browser.Update(press);
    Type("house");
    Save("avatars-tab-search-keyboard", ThemeView.Search);
    browser.Update(UiInput.None, options: true);
    if (browser.TakeAction() != ThemeAction.AvatarStoreRefresh) throw new InvalidOperationException("Options did not ask for the avatar search");
    ReloadAvatarStore();
    Save("avatars-tab-search", ThemeView.Avatars);
    browser.Update(press);   // the chip's X takes the term off
    browser.TakeAction();
    browser.Update(press);
    Type("qqxz");
    browser.Update(UiInput.None, options: true);
    browser.TakeAction();
    ReloadAvatarStore();
    Save("avatars-tab-search-none", ThemeView.Avatars);
    browser.Update(press);
    browser.TakeAction();
    ReloadAvatarStore();
    browser.Update(down);
    browser.Update(UiInput.None with { PageDown = true });
    browser.StoreUrl = AppSettings.DefaultStoreUrl;
    // USB Import: the card for the web creator (QR code) beside it; with no store set, the card alone; with a long address of
    // a store of one's own, the code is bigger and its modules smaller.
    Save("import", ThemeView.Import);
    browser.StoreUrl = "";
    Save("import-nostore", ThemeView.Import);
    browser.StoreUrl = "https://my-own-theme-store.example.org:8443/prospero/themes/community/store";
    Save("import-long-store", ThemeView.Import);
    browser.StoreUrl = AppSettings.DefaultStoreUrl;
    browser.Update(UiInput.None with { PageDown = true });
    browser.StoreUrl = "http://192.168.0.5:8080"; Save("system", ThemeView.System);
    // Where the firmware's stock catalog comes from: the info panel says it after the firmware; without one the Firmware
    // report row says that a report adds it.
    renderer.Firmware = "13.600.007"; renderer.CatalogSource = CatalogSource.Bundled; Save("system-catalog-bundled", ThemeView.System);
    renderer.Firmware = "14.000.010"; renderer.CatalogSource = CatalogSource.Store; Save("system-catalog-store", ThemeView.System);
    renderer.CatalogSource = CatalogSource.None; Save("system-catalog-none", ThemeView.System);
    renderer.Firmware = "";
    // The store knows of a later release (AppUpdate): the version row says so.
    renderer.AppVersion = "01.000.045";
    renderer.NewerVersion = "01.000.022"; Save("system-update", ThemeView.System);
    renderer.NewerVersion = "";
    renderer.UpdateState = AppUpdate.State.None;
    // Each row focused in turn; the last one asks before restoring, with the focus on Cancel.
    renderer.AllAppsBackgrounds = false;
    for (int row = 0; row < ThemeBrowser.SystemRowCount; row++)
    {
        if (browser.SystemSelected != row) throw new InvalidOperationException($"system row {row} is not focused");
        Save($"system-row-{row}", ThemeView.System);
        if (row < ThemeBrowser.SystemRowCount - 1) browser.Update(down);
    }
    browser.Update(press); Save("dialog-restore", ThemeView.System, DialogKind.Restore);
    browser.Update(back);
    // A console that shows every part: the parts to put back, all ticked, the focus on Cancel; then Background left out.
    browser.Update(press, restorable: ThemePart.All); Save("dialog-restore-parts", ThemeView.System, DialogKind.RestoreParts);
    for (int i = 0; i < 7; i++) browser.Update(up, restorable: ThemePart.All);
    browser.Update(press, restorable: ThemePart.All); Save("dialog-restore-parts-untick", ThemeView.System, DialogKind.RestoreParts);
    browser.Update(back);
    // A console another tool had themed (the app's record of files without an original): the row and the questions say what
    // stays, and the result of Restore defaults leads with it.
    renderer.NoOriginalKinds = NoOriginalKind.Backgrounds | NoOriginalKind.IconsAndSounds | NoOriginalKind.Music;
    Save("system-restore-no-original", ThemeView.System);
    browser.Update(press); Save("dialog-restore-no-original", ThemeView.System, DialogKind.Restore);
    browser.Update(back);
    browser.Update(press, restorable: ThemePart.All); Save("dialog-restore-parts-no-original", ThemeView.System, DialogKind.RestoreParts);
    browser.Update(back);
    renderer.Notify(RestoreLimits.ResultLine(renderer.NoOriginalKinds) + L.T("Icons and sounds change after the next restart of the console.") + " " +
        L.F("Restored and verified {0} original(s).", 4), NoticeLevel.Success);
    Save("toast-restore-no-original", ThemeView.System);
    renderer.ClearNotice();
    renderer.NoOriginalKinds = NoOriginalKind.Backgrounds | NoOriginalKind.AppBackgrounds | NoOriginalKind.TileIcons | NoOriginalKind.Music | NoOriginalKind.Other;
    Save("system-restore-no-original-many", ThemeView.System);
    renderer.NoOriginalKinds = NoOriginalKind.None;
    // App update: the store announced a release with a ZIP, so X asks; then the same row when the files are in, and when it only knows of a release.
    browser.Update(up);
    renderer.NewerVersion = "01.000.027";
    renderer.UpdateState = AppUpdate.State.Ready;
    renderer.AppUpdateText = AppUpdate.DialogText("01.000.046", "01.000.045", 8_576_241);
    Save("system-app-update", ThemeView.System);
    browser.Update(press, appUpdate: AppUpdate.State.Ready); Save("dialog-app-update", ThemeView.System, DialogKind.AppUpdate);
    browser.Update(down, appUpdate: AppUpdate.State.Ready); Save("dialog-app-update-cancel", ThemeView.System, DialogKind.AppUpdate);
    browser.Update(back);
    renderer.UpdateState = AppUpdate.State.Installed; Save("system-app-update-installed", ThemeView.System);
    renderer.UpdateState = AppUpdate.State.Notice; Save("system-app-update-notice", ThemeView.System);
    renderer.UpdateState = AppUpdate.State.None;
    renderer.NewerVersion = "";
    renderer.Notify("Prospero Themes 01.000.027 is installed. Close the app and start it again. This version has a new theme helper: restart the console once as well.", NoticeLevel.Success);
    Save("toast-app-updated", ThemeView.System);
    renderer.ClearNotice();
    // Firmware report: X asks whether to only save it or send it too; a sent one shows the store's code on its row.
    browser.Update(up);
    browser.Update(press); Save("dialog-firmware-report", ThemeView.System, DialogKind.FirmwareReport);
    browser.Update(back);
    // A firmware without a catalog: the first visit to System asks once for a report (the loop leaves and re-enters the tab).
    renderer.ReportFirmware = "12.40";
    browser.OfferReport();
    for (int i = 0; i < 5; i++) browser.Update(UiInput.None with { PageDown = true });
    browser.TakeAction();   // the Community and Avatars tabs asked for their lists on the way
    Save("dialog-report-ask", ThemeView.System, DialogKind.ReportAsk);
    browser.Update(back); browser.TakeAction();
    renderer.ReportCode = "K7Q2MX"; Save("system-report-code", ThemeView.System);
    renderer.ReportCode = "";
    // The home screen restart after a new profile picture says so (the avatar shots below leave the System tab for the Library).
    renderer.ShellRestartForAvatar = true;
    browser.AskRestartShell(); Save("dialog-restart-shell-avatar", ThemeView.System, DialogKind.RestartShell);
    browser.Update(back); browser.TakeAction();
    renderer.ShellRestartForAvatar = false;
    // The Library's avatar row: first only its heading peeks in below the themes, then Down slides it up under them. The console's
    // own picture is in use, then an avatar; the three questions; a long list scrolled to its end; an empty one; one still loading.
    // Every card shows the fixture's preview under another name.
    browser.Update(UiInput.None with { PageDown = true });   // System -> Library
    List<AvatarTile> tiles;
    {
        AvatarPack house = AvatarPack.Open(File.ReadAllBytes(Path.Combine(fixtures, "avatar-house.p5avatar")));
        string[] names = ["House", "Lighthouse", "Old Mill", "Tower Block", "Barn", "Pagoda", "Castle Keep With A Very Long Name"];
        tiles = names.Select((n, i) => new AvatarTile("house-" + i, n, i % 2 == 0 ? house.Author : "Builder", house.Preview())).ToList();
        renderer.Avatars = tiles.Take(5).ToList();
        renderer.AvatarsLoaded = true;
        browser.SetAvatarCount(5);
        Save("library-avatars-peek", ThemeView.Library);
        // Part-way through the slide (the shot's frames are timed after the view started, so the slide is not snapped).
        browser.Update(down);
        if (!browser.AvatarRowFocused) throw new InvalidOperationException("Down from the themes did not focus the avatar row");
        for (int i = 0; i < 3; i++) renderer.Draw(canvas.AsSurface(), browser, entries, 10 + i / 60.0, 1 / 60.0);
        File.WriteAllBytes(Path.Combine(output, "library-avatars-sliding.png"), PngWriter.Encode(canvas.AsSurface()));
        Console.WriteLine("saved library-avatars-sliding.png");
        browser.Update(right);
        Save("library-avatars", ThemeView.Library);
        renderer.AppliedAvatarId = "house-0";
        browser.Update(right);
        Save("library-avatars-in-use", ThemeView.Library);
        browser.Update(press); Save("dialog-avatar-apply", ThemeView.Library, DialogKind.AvatarApply);
        browser.Update(back);
        browser.Update(UiInput.None, triangle: true); Save("dialog-avatar-remove", ThemeView.Library, DialogKind.AvatarRemove);
        browser.Update(back);
        browser.Update(left); browser.Update(left);
        browser.Update(press); Save("dialog-avatar-reset", ThemeView.Library, DialogKind.AvatarReset);
        browser.Update(back);
        renderer.Avatars = Enumerable.Range(0, 14).Select(i => tiles[i % tiles.Count] with { Id = "house-" + i }).ToList();
        browser.SetAvatarCount(14);
        browser.Update(UiInput.None with { End = true });
        Save("library-avatars-scrolled", ThemeView.Library);
        browser.Update(UiInput.None with { Home = true });
        renderer.Avatars = Array.Empty<AvatarTile>();
        browser.SetAvatarCount(0);
        Save("library-avatars-empty", ThemeView.Library);
        renderer.AvatarsLoaded = false; Save("library-avatars-loading", ThemeView.Library);
        renderer.AvatarsLoaded = true;
        renderer.AppliedAvatarId = null;
        browser.Update(back);   // the themes again, then on to the next tab
        browser.Update(UiInput.None with { PageUp = true });   // Library -> System
    }
    while (browser.SystemSelected > (int)SystemRow.StoreAddress) browser.Update(up);
    browser.Update(press); Save("store-address", ThemeView.StoreAddress);
    // The toast, on the library: progress while busy, then a success and a failure that needs two lines.
    browser.Update(back); browser.Update(back);   // keyboard -> system -> library
    // After a system update the first scan asks to apply the look again (text as SystemUpdate.Text writes it).
    renderer.ReapplyText = L.F("The system software changed from {0} to {1}, which puts the console’s own files back.", "12.40", "13.00") + " " +
        L.F("Apply {0} again?", L.F("“{0}”", "Pokemon - Kanto Nights"));
    browser.AskReapply(); Save("dialog-reapply", ThemeView.Library, DialogKind.Reapply);
    browser.Update(back); browser.TakeAction();
    browser.AskRestartShell(); Save("dialog-restart-shell", ThemeView.Library, DialogKind.RestartShell);
    browser.Update(back); browser.TakeAction();
    browser.AskRestartShell(HenKind.OnionHen); Save("dialog-restart-shell-onionhen", ThemeView.Library, DialogKind.RestartShellBlocked);
    browser.Update(back); browser.TakeAction();
    renderer.Busy = true;
    renderer.Notify(L.T("Applying theme…"), NoticeLevel.Info); Save("toast-info", ThemeView.Library);
    renderer.ShowProgress(L.T("Applying theme…") + " " + L.T("Writing") + " " + L.F("{0} of {1}", 5, 12), 4 / 12f); Save("toast-progress", ThemeView.Library);
    renderer.Busy = false;
    renderer.Notify(L.F("Applied and verified {0} target(s).", 27), NoticeLevel.Success); Save("toast-success", ThemeView.Library);
    renderer.Notify(L.F("Could not put {0} back to its default ({1}), so the theme was not applied.", "/system_ex/vsh_asset/bg_hub_default.dds.zst", "Operation not permitted") + " " +
        L.F("{0} other file(s) were already back to default.", 3), NoticeLevel.Error); Save("toast-error", ThemeView.Library);
    renderer.ClearNotice();
    // An empty library names the web creator too (and says nothing of it when there is no store).
    foreach (string address in new[] { AppSettings.DefaultStoreUrl, "" })
    {
        browser.StoreUrl = address;
        browser.SetCount(0);
        var none = Array.Empty<ThemeLibraryEntry>();
        for (int i = 0; i <= 60; i++) renderer.Draw(canvas.AsSurface(), browser, none, 3 + i / 60.0, 1 / 60.0);
        File.WriteAllBytes(Path.Combine(output, address.Length > 0 ? "library-empty.png" : "library-empty-nostore.png"), PngWriter.Encode(canvas.AsSurface()));
    }
    // The avatars are reachable without a theme: the row slides up to where the themes' row would be.
    renderer.Avatars = tiles.Take(5).ToList();
    browser.SetAvatarCount(5);
    browser.Update(down);
    for (int i = 0; i <= 60; i++) renderer.Draw(canvas.AsSurface(), browser, Array.Empty<ThemeLibraryEntry>(), 3 + i / 60.0, 1 / 60.0);
    File.WriteAllBytes(Path.Combine(output, "library-empty-avatars.png"), PngWriter.Encode(canvas.AsSurface()));
    Console.WriteLine("Native-renderer screenshots saved to " + output);
    return;
}

// The interactive preview lists the built-in store, so the Community tab's empty states describe a filter that matches
// nothing, not a missing store address (the address is only a placeholder; the preview never connects to it).
browser.StoreUrl = "http://store.preview.test";
app.MapGet("/", () => Results.Content(PreviewPage.Html, "text/html; charset=utf-8"));
var clock = System.Diagnostics.Stopwatch.StartNew();
double lastFrame = 3;
bool allAppsScope = false;
app.MapGet("/frame.bmp", () =>
{
    lock (gate)
    {
        // The frame loop of the app, one iteration per request: the time is the clock's (so the slide and the fade play out
        // over the frames the page asks for), and a picture the frame asked for is loaded and drawn in the same request.
        double now = 3 + clock.Elapsed.TotalSeconds, delta = Math.Clamp(now - lastFrame, 1.0 / 60, .1);
        lastFrame = now;
        preview.Update(libraryShown);
        renderer.Draw(canvas.AsSurface(), browser, libraryShown, now, delta);
        for (int round = 0; round < 3 && renderer.Preview.Wanted is not null; round++)
        {
            preview.Update(libraryShown);
            renderer.Draw(canvas.AsSurface(), browser, libraryShown, now, delta);
        }
        return Results.Bytes(BmpEncoder.Encode(canvas.AsSurface()), "image/bmp");
    }
});
app.MapPost("/input/{key}", (string key) =>
{
    lock (gate)
    {
        var input = new UiInput(key == "up", key == "down", key == "left", key == "right", key == "confirm", key == "back")
        { PageUp = key == "l1", PageDown = key == "r1", Home = key == "home", End = key == "end" };
        bool asksScope = browser.Selected >= 0 && libraryShown[browser.Selected].Manifest.Targets.Any(t => t.Path == AssetRoots.AllAppsBackground);
        ThemePart parts = browser.Selected >= 0 ? ThemeParts.In(libraryShown[browser.Selected].Manifest) : ThemePart.None;
        SyncCard();
        preview.BeforeUpdate(libraryShown);
        browser.Update(input, preview: key == "preview", options: key == "options", triangle: key == "triangle",
            asksScope: asksScope, allAppsScope: allAppsScope, busy: false, parts: parts, sounds: renderer.Sounds,
            communityUpdate: CardUnderCursor() is { } card && renderer.CommunityUpdates.Contains(card.Id));
        var action = browser.TakeAction();
        Dispatch(action);
        // The app's frame loop opens the apply question that "Download and apply" asked for on its next frame; here that is now.
        if (action == ThemeAction.CommunityDownloadApply && browser.Selected >= 0)
        {
            ThemeLibraryEntry fetched = libraryShown[browser.Selected];
            browser.Update(UiInput.None, asksScope: fetched.Manifest.Targets.Any(t => t.Path == AssetRoots.AllAppsBackground),
                allAppsScope: allAppsScope, parts: ThemeParts.In(fetched.Manifest), sounds: renderer.Sounds);
        }
        preview.Update(libraryShown);
        SyncCard();
        const string pcOnly = "This PC preview doesn’t write to a console; the PS5 app does.";
        // The preview's built-in store answers sort and category like the real one (Options reloads the same list).
        if (action == ThemeAction.CommunityRefresh) ReloadStore();
        if (action == ThemeAction.ImportUsb) renderer.LibraryStatus = "USB import is available in the PS5 app. This PC preview doesn’t read console files.";
        if (action == ThemeAction.Apply)
        {
            if (browser.ApplyAsksScope) { allAppsScope = browser.ApplyAllApps; renderer.AllAppsBackgrounds = allAppsScope; }
            renderer.AppliedId = libraryShown[browser.Selected].Manifest.Id;
            renderer.Notify("Applied (PC preview only). " + pcOnly, NoticeLevel.Success);
        }
        if (action == ThemeAction.RestoreOriginals) { renderer.AppliedId = null; renderer.Notify("Restored (PC preview only). " + pcOnly, NoticeLevel.Success); }
        if (action == ThemeAction.ToggleBackgroundScope)
        {
            allAppsScope = !allAppsScope;
            renderer.AllAppsBackgrounds = allAppsScope;
            renderer.Notify("Takes effect on the next apply (PC preview only).", NoticeLevel.Success);
        }
        if (action == ThemeAction.ToggleSounds)
        {
            renderer.Sounds = !renderer.Sounds;
            renderer.Notify("Takes effect on the next apply (PC preview only).", NoticeLevel.Success);
        }
        if (action == ThemeAction.ChangeSoundVolume) renderer.SoundVolume = AppSettings.StepSoundVolume(renderer.SoundVolume, browser.SoundVolumeStep);
        if (action == ThemeAction.ChangeMusicVolume) renderer.MusicVolume = AppSettings.StepMusicVolume(renderer.MusicVolume, browser.SoundVolumeStep);
        if (action == ThemeAction.FirmwareReport) renderer.Notify("The firmware report is written by the PS5 app. " + pcOnly, NoticeLevel.Info);
        if (action == ThemeAction.SaveStoreUrl)
        {
            string url = AppSettings.NormalizeStoreUrl(browser.StoreEditor.Text);
            if (AppSettings.StoreUrlProblem(url) is { } problem) browser.ResumeStoreAddress(problem);
            else { browser.StoreUrl = url; renderer.Notify("Store address applied for this PC preview only.", NoticeLevel.Success); }
        }
        return Results.Json(new { view = browser.View.ToString(), selected = browser.Selected, overlay = browser.ShowOverlay, dialog = browser.Dialog.ToString() });
    }
});
app.MapGet("/state", () => { lock (gate) return Results.Json(new { view = browser.View.ToString(), selected = browser.Selected, count = libraryShown.Count, overlay = browser.ShowOverlay, dialog = browser.Dialog.ToString(), system = browser.SystemSelected }); });
app.Run();

static unsafe PixelBuffer Decode(byte[] bytes)
{
    // A pack's pictures are JPEGs; the SDK's PC texture library reads PNG only.
    if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8) return JpegDecoder.Decode(bytes);
    var image = PngDecoder.Decode(bytes);
    var buffer = new PixelBuffer(image.Width, image.Height);
    uint* pixels = buffer.AsSurface().Pixels;
    for (int i = 0; i < image.Width * image.Height; i++)
    {
        int p = i * 4;
        pixels[i] = ((uint)image.Rgba[p + 3] << 24) | ((uint)image.Rgba[p] << 16) | ((uint)image.Rgba[p + 1] << 8) | image.Rgba[p + 2];
    }
    return buffer;
}

/// <summary>Runs the preview's reading and decoding at once: the PC preview has no frame loop to keep waiting.</summary>
sealed class InlineWorker : IPreviewWorker
{
    public void Run(Action work, Action done)
    {
        work();
        done();
    }
}

static class PreviewPage
{
    public const string Html = """
<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Prospero Themes · Native Preview</title><style>
*{box-sizing:border-box}body{margin:0;background:#070c15;color:#a7b6ca;font:14px system-ui;min-height:100vh;display:flex;flex-direction:column;justify-content:center}
img{display:block;width:100%;max-height:calc(100vh - 78px);object-fit:contain}footer{padding:18px 24px;display:flex;align-items:center;justify-content:space-between;gap:16px;flex-wrap:wrap}
button{font:inherit;color:#dce8f6;background:#182334;border:1px solid #344158;border-radius:7px;padding:8px 14px;cursor:pointer}button:hover,button:focus-visible{background:#2a405a;outline:1px solid #9bd1ff}nav{display:flex;gap:8px;flex-wrap:wrap}.note{font-size:12px}
</style><img id="frame" src="/frame.bmp" alt="Prospero Themes, rendered with the native PS5 drawing code">
<footer><span class="note">Native PC preview · Arrow keys navigate · Enter = X · Esc = Circle · V = Square · T = Triangle · Q/E = L1/R1 · O = Options</span>
<nav><button data-key="l1">L1</button><button data-key="up">↑</button><button data-key="down">↓</button><button data-key="left">←</button><button data-key="right">→</button><button data-key="confirm">X · OK</button><button data-key="preview">□ · Preview / music</button><button data-key="triangle">△ · Like / control centre</button><button data-key="back">○ · Back</button><button data-key="options">Options</button><button data-key="r1">R1</button></nav></footer>
<script>
let queue=Promise.resolve();async function show(){let r=await fetch('/frame.bmp?t='+Date.now());let old=frame.src;frame.src=URL.createObjectURL(await r.blob());if(old.startsWith('blob:'))URL.revokeObjectURL(old);}
// After a key: the frame it made, and in the preview a few more over half a second, so the slide and the cross-fade play.
function input(key){queue=queue.then(async()=>{let state=await (await fetch('/input/'+key,{method:'POST'})).json();await show();if(state.view==='Preview'){for(let i=0;i<10;i++){await new Promise(r=>setTimeout(r,55));await show();}}});}
document.querySelectorAll('button').forEach(b=>b.onclick=()=>input(b.dataset.key));
document.addEventListener('keydown',e=>{let k={ArrowUp:'up',ArrowDown:'down',ArrowLeft:'left',ArrowRight:'right',Enter:'confirm',Escape:'back',v:'preview',V:'preview',q:'l1',Q:'l1',e:'r1',E:'r1',Home:'home',End:'end',o:'options',t:'triangle',T:'triangle'}[e.key];if(k&&!e.repeat){e.preventDefault();input(k);}});
</script></html>
""";
}
