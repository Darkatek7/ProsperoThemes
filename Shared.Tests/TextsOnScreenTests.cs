using ProsperoThemes.App.Library;
using ProsperoThemes.App.Ui;
using SharpProspero.Graphics;
using SharpProspero.Ui;
using Xunit;

namespace ProsperoThemes.Shared.Tests;

/// <summary>
/// The screens in every language: what the app draws itself is never cut with "…", dialogs keep to five lines, and a switch shows at
/// once. The active language (<see cref="L"/>) belongs to the whole process, so these run alone, like the allocation measurements;
/// each test puts English back.
/// </summary>
[Collection(AllocationMeasuringCollection.Name)]
public sealed class TextsOnScreenTests : IDisposable
{
    private static readonly UiInput Down = UiInput.None with { Down = true }, Up = UiInput.None with { Up = true }, X = UiInput.None with { Confirm = true };
    private const NoOriginalKind EveryKind = NoOriginalKind.Backgrounds | NoOriginalKind.AppBackgrounds | NoOriginalKind.TileIcons
        | NoOriginalKind.IconsAndSounds | NoOriginalKind.Music | NoOriginalKind.Other;

    public static TheoryData<string> Codes => TextsTests.Codes;

    private readonly ThemeRenderer _renderer = new(name => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "renderer", name)), _ => new PixelBuffer(4, 4));
    private readonly ThemeBrowser _browser = new();
    private readonly PixelBuffer _canvas = new(Theme.ScreenWidth, Theme.ScreenHeight);
    private readonly List<string> _cut = [];
    private readonly ThemeLibraryEntry[] _library = [ThemeLibraryEntry.Inspect("pack-a", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "two-screen.p5theme")))];

    public TextsOnScreenTests() => AtlasFont.Cut = _cut.Add;

    public void Dispose()
    {
        AtlasFont.Cut = null;
        Use(L.English);
        _renderer.Dispose();
        _canvas.Dispose();
    }

    private static void Use(string code)
    {
        L.Use(code, TextsTests.File);
        Assert.Equal(code, L.Code);
    }

    private static AtlasFont Font(string name) => new(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "renderer", name + ".p5font")));

    private void Draw(double at = 5)
    {
        _renderer.Draw(_canvas.AsSurface(), _browser, _library, at);
        _renderer.Draw(_canvas.AsSurface(), _browser, _library, at + 1);
    }

    private unsafe long Picture()
    {
        Draw();
        Surface s = _canvas.AsSurface();
        long hash = 17;
        for (int y = 0; y < s.Height; y++)
            for (int x = 0; x < s.Width; x++) hash = unchecked(hash * 31 + s.Pixels[y * s.Stride + x]);
        return hash;
    }

    private void To(ThemeView view)
    {
        for (int i = 0; i < 8 && _browser.View != view; i++) _browser.Update(UiInput.None with { PageDown = true });
        Assert.Equal(view, _browser.View);
    }

    // ---- lengths --------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_dialog_fits(string code)
    {
        Use(code);
        AtlasFont body = Font("inter-28"), heading = Font("inter-48");
        int width = ThemeRenderer.DialogWidth - 2 * ThemeRenderer.DialogPad;
        void Fits(DialogKind kind)
        {
            Assert.InRange(body.Wrap(_renderer.DialogText(kind), width, 9).Count, 1, 5);
            Assert.InRange(heading.MeasureText(_renderer.DialogTitle(kind)), 1, width);
        }

        _renderer.ReportFirmware = "13.60";
        _renderer.AppUpdateText = AppUpdate.DialogText("01.000.048", "01.000.047", 23_456_789);
        var layers = Enumerable.Range(0, 12).Select(i => new LookLayer("p" + i, "id" + i, "Name", ThemePart.All)).ToList();
        _renderer.ReapplyText = SystemUpdate.Text(new SystemUpdate.Plan(layers, ["a", "b"], "13.000.012"), "13.200.000");
        foreach (bool avatar in new[] { false, true })
        {
            _renderer.ShellRestartForAvatar = avatar;
            foreach (DialogKind kind in Enum.GetValues<DialogKind>())
                if (kind is not (DialogKind.None or DialogKind.NoOriginal)) Fits(kind);
        }
        for (var kinds = NoOriginalKind.None; kinds <= EveryKind; kinds++)
        {
            _renderer.NoOriginalKinds = kinds;
            Fits(DialogKind.Restore);
            Fits(DialogKind.RestoreParts);
            if (kinds == NoOriginalKind.None) continue;
            foreach (NoOriginalNotice notice in Enum.GetValues<NoOriginalNotice>())
            {
                _renderer.SetNotice(notice, kinds);
                Fits(DialogKind.NoOriginal);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void The_question_with_every_part_stays_on_the_screen(string code)
    {
        Use(code);
        _browser.SetCount(1);
        _browser.Update(X);
        Assert.Equal(ThemeView.Detail, _browser.View);
        _browser.Update(X, parts: ThemePart.All);
        Assert.Equal(DialogKind.ApplyParts, _browser.Dialog);
        Draw();
        // The panel is lighter than nothing: its border is the first and last line of the column through its left padding that is not dimmed.
        var body = Font("inter-28").Wrap(_renderer.DialogText(DialogKind.ApplyParts), ThemeRenderer.DialogWidth - 2 * ThemeRenderer.DialogPad, 9);
        Assert.InRange(body.Count, 1, 2);   // as in English: with six parts there is no room for a third line
        Assert.Empty(_cut);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void The_system_screen_cuts_nothing(string code)
    {
        Use(code);
        AtlasFont label = Font("inter-28-semibold");
        foreach (string text in ThemeRenderer.SystemLabels) Assert.InRange(label.MeasureText(L.T(text)), 1, ThemeRenderer.SysLabelWidth - 10);
        _browser.StoreUrl = "https://themes.darkatek7.com";
        To(ThemeView.System);
        _renderer.AppVersion = "01.000.047";
        _renderer.Firmware = "13.600.004";
        foreach (int choice in Enumerable.Range(-1, L.Languages.Length + 1))
        {
            _renderer.LanguageChoice = choice;
            Draw();
        }
        foreach (CatalogSource source in Enum.GetValues<CatalogSource>()) { _renderer.CatalogSource = source; Draw(); }
        _renderer.ReportCode = "ABC-1234";
        _renderer.NewerVersion = "01.000.048";
        foreach (AppUpdate.State state in Enum.GetValues<AppUpdate.State>()) { _renderer.UpdateState = state; Draw(); }
        foreach (var kinds in new[] { NoOriginalKind.AppBackgrounds, NoOriginalKind.Backgrounds | NoOriginalKind.IconsAndSounds, EveryKind & ~NoOriginalKind.Backgrounds, EveryKind })
        {
            _renderer.NoOriginalKinds = kinds;
            Draw();
        }
        Assert.Empty(_cut);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void The_other_screens_cut_nothing(string code)
    {
        Use(code);
        // An empty library, one with a pack and a search without a match, and the pack's details with every outcome of the check.
        Draw();
        _browser.SetCount(1);
        Draw();
        _browser.StoreUrl = "https://themes.darkatek7.com";
        Draw();
        _browser.Update(X);
        Draw();
        _renderer.PackFits["pack-a"] = new PackFit([]);
        Draw();
        _renderer.PackFits["pack-a"] = new PackFit(_library[0].Manifest.Targets);
        Draw();
        _browser.Update(UiInput.None with { Cancel = true });
        // The store's tabs without an address, without a list, loading, empty, and with an error.
        foreach (ThemeView view in new[] { ThemeView.Community, ThemeView.Avatars, ThemeView.Import })
        {
            foreach (string url in new[] { "", "https://themes.darkatek7.com" })
            {
                _browser.StoreUrl = url;
                To(view);
                Draw();
                foreach (bool error in new[] { false, true })
                {
                    _renderer.CommunityError = _renderer.AvatarStoreError = error;
                    _renderer.Busy = !error;
                    Draw();
                    _renderer.Busy = false;
                    _renderer.CommunityListSort = _renderer.AvatarStoreListSort = 0;
                    Draw();
                    _renderer.CommunityListSort = _renderer.AvatarStoreListSort = -1;
                }
                _renderer.CommunityError = _renderer.AvatarStoreError = false;
            }
        }
        Assert.Empty(_cut);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void A_text_takes_no_more_lines_in_a_toast_than_two_or_the_English_one(string code)
    {
        Use(code);
        AtlasFont font = Font("inter-28");
        // The dialogs' texts have a test of their own.
        var dialogs = new HashSet<string>();
        foreach (bool avatar in new[] { false, true })
        {
            _renderer.ShellRestartForAvatar = avatar;
            foreach (DialogKind kind in Enum.GetValues<DialogKind>()) dialogs.Add(_renderer.DialogText(kind));
        }
        static string Filled(string text) => text.Replace("{0}", "01.000.048").Replace("{1}", "01.000.047").Replace("{2}", "3");
        foreach (var (key, text) in TextsTests.Texts(code))
        {
            if (dialogs.Contains(text)) continue;
            int english = font.Wrap(Filled(SourceTexts.English(key)), 1300, 9).Count, lines = font.Wrap(Filled(text), 1300, 9).Count;
            Assert.True(lines <= Math.Max(2, english), key);
        }
    }

    /// <summary>The result of Restore defaults joins three sentences: together they are cut after two lines too.</summary>
    [Theory]
    [MemberData(nameof(Codes))]
    public void The_joined_restore_notice_fits_a_toast(string code)
    {
        Use(code);
        AtlasFont font = Font("inter-28");
        for (int kinds = 0; kinds < 64; kinds++)
        {
            string notice = RestoreLimits.ResultLine((NoOriginalKind)kinds) + L.T("Icons and sounds change after the next restart of the console.") + " " +
                L.F("Restored and verified {0} original(s).", 214);
            Assert.True(font.Wrap(notice, 1300, 9).Count <= 2, notice);
        }
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void The_tabs_and_the_button_hints_have_room(string code)
    {
        Use(code);
        _browser.SetCount(1);
        Draw();
        int wordmark = Theme.SafeX + 57 + Font("inter-36").MeasureText("prospero") + 12 + Font("inter-22").MeasureText("T H E M E S");
        Assert.InRange(_renderer.TabBar.Left, wordmark + 10, Theme.ScreenWidth);
        Assert.InRange(_renderer.TabBar.Right, 0, Theme.ContentRight - 32 - 10);   // the busy spinner

        const int room = Theme.ContentWidth * 6 / 10;   // the toast needs the rest of the footer
        Assert.InRange(_renderer.HintBarWidth(_renderer.LibraryHints(_browser)), 1, room);
        foreach (HintItem[] hints in ThemeRenderer.AllPreviewHints) Assert.InRange(_renderer.HintBarWidth(hints), 1, room);
        _browser.StoreUrl = "http://x";
        _browser.SetCommunityCount(20);
        To(ThemeView.Community);
        Assert.InRange(_renderer.HintBarWidth(_renderer.CommunityHints(_browser)), 1, room);
        _browser.Update(Up);
        Assert.InRange(_renderer.HintBarWidth(_renderer.CommunityHints(_browser)), 1, room);
        _browser.SetAvatarStoreCount(20);
        To(ThemeView.Avatars);
        Assert.InRange(_renderer.HintBarWidth(_renderer.AvatarStoreHints(_browser)), 1, room);
    }

    // ---- switching ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ThemeView.Library)]
    [InlineData(ThemeView.Community)]
    [InlineData(ThemeView.Avatars)]
    [InlineData(ThemeView.Import)]
    [InlineData(ThemeView.System)]
    public void A_switch_shows_at_once_and_leaves_nothing_of_the_last_language(ThemeView view)
    {
        _browser.SetCount(1);
        To(view);
        long english = Picture();
        Use("de");
        long german = Picture();
        Assert.NotEqual(english, german);
        // A renderer that never knew another language draws the same.
        using (var fresh = new ThemeRenderer(name => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "renderer", name)), _ => new PixelBuffer(4, 4)))
        using (var canvas = new PixelBuffer(Theme.ScreenWidth, Theme.ScreenHeight))
        {
            fresh.Draw(canvas.AsSurface(), _browser, _library, 5);
            fresh.Draw(canvas.AsSurface(), _browser, _library, 6);
            Assert.True(canvas.AsSurface().Pixels32().SequenceEqual(_canvas.AsSurface().Pixels32()));
        }
        Use(L.English);
        Assert.Equal(english, Picture());
    }

    [Theory]
    [InlineData(ThemeView.Library)]
    [InlineData(ThemeView.Community)]
    [InlineData(ThemeView.System)]
    public void A_steady_frame_allocates_no_more_in_another_language(ThemeView view)
    {
        _browser.SetCount(1);
        To(view);
        long Steady()
        {
            for (int i = 0; i < 90; i++) _renderer.Draw(_canvas.AsSurface(), _browser, _library, 5 + i / 60.0);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++) _renderer.Draw(_canvas.AsSurface(), _browser, _library, 7 + i / 60.0);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        // In a test run the focus ring costs a few bytes per frame (see SystemScreenTests), in English as well.
        Steady();
        long english = Steady();
        Use("fr");
        Assert.InRange(Steady(), 0, english);
    }

    // ---- L --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_language_without_a_usable_file_is_English()
    {
        L.Use("de", _ => throw new FileNotFoundException());
        Assert.Equal(L.English, L.Code);
        Assert.Equal("Library", L.T("Library"));
        L.Use("de", _ => "{ broken");
        Assert.Equal(L.English, L.Code);
        L.Use("de", _ => null);
        Assert.Equal(L.English, L.Code);
    }

    [Fact]
    public void Texts_are_translated_filled_and_counted()
    {
        const string file = """{"{0} of {1}":"{1}: {0}","{0} icon":"{0} icône","{0} icons":"{0} icônes","broken {0}":"kaputt {5}","{0} and {1}":"{0} et {1}"}""";
        L.Use("fr", _ => file);
        Assert.Equal("7: 3", L.F("{0} of {1}", 3, 7));
        Assert.Equal("broken 1", L.F("broken {0}", 1));      // a translation that cannot be filled: English
        Assert.Equal("not there", L.T("not there"));
        Assert.Equal("Space", L.T("category:space", "Space"));
        Assert.Equal(["0 icône", "1 icône", "2 icônes"], new[] { 0, 1, 2 }.Select(n => L.P(n, "{0} icon", "{0} icons")));
        Assert.Equal("a, b et c", L.List(["a", "b", "c"]));
        L.Use(L.English, _ => throw new InvalidOperationException("English has no file"));
        Assert.Equal("0 icons", L.P(0, "{0} icon", "{0} icons"));
        Assert.Equal("a and b", L.List(["a", "b"]));
        string text = "Library";
        Assert.Same(text, L.T(text));
    }

    [Fact]
    public void Spanish_and_is_e_before_an_i()
    {
        Use("es");
        Assert.Equal("fondos e iconos", L.List([L.T("backgrounds"), L.T("icons")]));
        Assert.Equal("iconos y sonidos", L.List([L.T("icons"), L.T("sounds")]));
    }
}

internal static class SurfacePixels
{
    public static unsafe ReadOnlySpan<uint> Pixels32(this Surface surface) => new(surface.Pixels, surface.Stride * surface.Height);
}
