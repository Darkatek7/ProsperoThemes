using System;
using System.Collections.Generic;
using ProsperoThemes.App.Library;
using SharpProspero.Graphics;

namespace ProsperoThemes.App.Ui;

public sealed partial class ThemeRenderer
{
    /// <summary>
    /// The app's own version (<c>contentVersion</c> of <c>sce_sys/param.json</c>), shown on the System screen. Empty
    /// when it could not be read; the version line is then left out.
    /// </summary>
    public string AppVersion
    {
        get => _appVersion;
        set { _appVersion = value; _updateRowText = AppUpdate.RowText(_updateState, _newerVersion, value); }
    }
    private string _appVersion = "";

    private string _newerVersion = "", _newerText = "", _appUpdateText = "", _updateRowText = AppUpdate.RowText(AppUpdate.State.None, "", "");
    private AppUpdate.State _updateState;
    private string _reportCode = "", _reportValue = L.T("Save");

    /// <summary>
    /// The code the store answered for the firmware report sent in this session; the Firmware report row shows it in
    /// place of "Save", since the notice that names it goes away. Empty until one is sent.
    /// </summary>
    public string ReportCode
    {
        get => _reportCode;
        set { _reportCode = value; _reportValue = value.Length > 0 ? L.F("Code {0}", value) : L.T("Save"); }
    }

    /// <summary>
    /// Where the stock catalog of this firmware comes from (<see cref="Library.CatalogSource"/>). The info panel names it after the
    /// firmware, and without one the Firmware report row says that a report adds it.
    /// </summary>
    public CatalogSource CatalogSource { get; set; }

    /// <summary>
    /// A later release the store knows of (<see cref="AppUpdate"/>), shown after the app's version on the System screen.
    /// Empty when there is none or the store was not asked.
    /// </summary>
    public string NewerVersion
    {
        get => _newerVersion;
        set
        {
            _newerVersion = value;
            _newerText = value.Length > 0 ? " · " + L.F("{0} available", value) : "";
            _updateRowText = AppUpdate.RowText(_updateState, value, AppVersion);
        }
    }

    /// <summary>
    /// What the System tab's App update row offers (<see cref="AppUpdate.State"/>); its description follows
    /// <see cref="NewerVersion"/> and <see cref="AppVersion"/>.
    /// </summary>
    public AppUpdate.State UpdateState
    {
        get => _updateState;
        set { _updateState = value; _updateRowText = AppUpdate.RowText(value, _newerVersion, AppVersion); }
    }

    /// <summary>The text of the app update question (<see cref="AppUpdate.DialogText"/>), which the app makes when it knows the release.</summary>
    public string AppUpdateText
    {
        get => _appUpdateText;
        set { _appUpdateText = value; _dialogBody[(int)DialogKind.AppUpdate - 1] = null; }
    }

    // ---- Shared by System, USB Import and the store-address keyboard ------------------------------------------------

    // Every one of these screens opens with the same block at the left safe edge: an eyebrow in the accent colour over
    // the screen heading, as the Library's hero does. The body starts on the 8 px grid below it.
    private const int SysEyebrowY = Theme.ContentTop + 4, SysHeadingY = Theme.ContentTop + 40;
    internal const int SysBodyTop = 312;
    // The 48 px heading's first letter has a little more side bearing than the small text; this pulls it to the margin.
    private const int SysHeadingOptical = 2;

    private void DrawSysHeading(Surface s, string eyebrow, string heading, int enter)
    {
        DrawLeft(_small, s, eyebrow, Theme.SafeX, SysEyebrowY + enter, Accent);
        DrawLeft(_screenHeading, s, heading, Theme.SafeX - SysHeadingOptical, SysHeadingY + enter, White);
    }

    /// <summary>
    /// A glass panel like <see cref="Paint.Panel"/> (ink at about 75 percent, a faint edge), made cheaper: the body between
    /// the corner rows is dimmed with <see cref="Paint.Veil"/>, a pass of shifts, and only the corner rows are blended.
    /// The System screen is mostly such panels, and a full blend of that much area is the bulk of its frame time on the console.
    /// </summary>
    private static void SysGlass(Surface s, int x, int y, int width, int height, int radius = Theme.RadiusPanel)
    {
        int r = Math.Clamp(radius, 0, Math.Min(width, height) / 2);
        Color glass = Theme.Ink.WithAlpha(191);
        Paint.Veil(s, x, y + r, width, height - 2 * r, Theme.Ink);
        // Each corner band is a rounded rectangle twice its height, seen through a window one band high.
        Paint.FillRoundedRect(s.Region(x, y, width, r), 0, 0, width, 2 * r, r, glass);
        Paint.FillRoundedRect(s.Region(x, y + height - r, width, r), 0, -r, width, 2 * r, r, glass);
        Paint.StrokeRoundedRect(s, x, y, width, height, radius, 1, Theme.PanelStroke);
    }

    // ---- Footer hints -----------------------------------------------------------------------------------------------

    private static readonly HintItem[] SystemChangeHints = [new(PadButton.Cross, L.N("Change")), new(PadButton.Circle, L.N("Back"))];
    private static readonly HintItem[] SystemChooseHints = [new(PadButton.Cross, L.N("Choose")), new(PadButton.Circle, L.N("Back"))];
    private static readonly HintItem[] SystemVolumeHints =
        [new(PadButton.DPad, L.N("Change")), new(PadButton.Cross, L.N("Apply now")), new(PadButton.Circle, L.N("Back"))];
    private static readonly HintItem[] SystemLanguageHints = [new(PadButton.DPad, L.N("Change")), new(PadButton.Circle, L.N("Back"))];
    // The button on the screen already says "Import from USB", so the footer only adds the way out.
    private static readonly HintItem[] ImportHintItems = [new(PadButton.Circle, L.N("Library"))];
    private static readonly HintItem[] StoreAddressHintItems =
        [new(PadButton.Cross, L.N("Type")), new(PadButton.Square, L.N("Delete")), new(PadButton.Circle, L.N("Cancel")), new(PadButton.Options, L.N("Save"))];
    private static readonly HintItem[] SearchHintItems =
        [new(PadButton.Cross, L.N("Type")), new(PadButton.Square, L.N("Delete")), new(PadButton.Circle, L.N("Cancel")), new(PadButton.Options, L.N("Search"))];

    /// <summary>The footer hints of the System list: a row that holds a value says "Change", the others "Choose".</summary>
    private HintItem[] SystemHints(ThemeBrowser browser) => (SystemRow)browser.SystemSelected switch
    {
        SystemRow.SoundVolume or SystemRow.MusicVolume => SystemVolumeHints,
        SystemRow.Language => SystemLanguageHints,
        SystemRow.Backgrounds or SystemRow.EarlierThemes or SystemRow.Sounds or SystemRow.AiThemes or SystemRow.StoreAddress => SystemChangeHints,
        _ => SystemChooseHints,
    };

    private HintItem[] ImportHints(ThemeBrowser browser) => ImportHintItems;

    private HintItem[] StoreAddressHints(ThemeBrowser browser) => browser.View == ThemeView.Search ? SearchHintItems : StoreAddressHintItems;

    // ---- USB Import -------------------------------------------------------------------------------------------------

    // One centred glass card: the heading, one line of explanation, three numbered steps, the button and the last result.
    // Beside the web creator's card (ThemeRenderer.Creator.cs) it is ImportPairedWidth wide.
    internal const int ImportCardWidth = 1000, ImportCardPad = 56, ImportPairedWidth = 960;
    private const int ImportBadge = 40, ImportStepGap = 24, ImportStatusLines = 2;
    private static readonly string[] ImportSteps =
    [
        L.N("Put .p5theme, .zip, .tar or .p5avatar files on your USB drive."),
        L.N("Use the main folder or a folder named prospero-themes."),
        L.N("Plug in the drive and start the import."),
    ];
    private static readonly string[] ImportDigits = ["1", "2", "3"];
    // The last result, wrapped once per message (it changes only when an import or a scan finishes).
    private string? _importStatusFor;
    private IReadOnlyList<string> _importStatusLines = Array.Empty<string>();

    /// <summary>
    /// Where the import card sits: centred on the screen, between the header rule and the footer (its top on the 8 px
    /// grid). Its height comes from the fonts it holds: padding, heading, explanation, steps, rule, button, result, padding.
    /// With the store's web creator on offer (a store address is set, see <see cref="CreatorCard"/>) it is the left of two
    /// cards that together fill the width between the safe margins; its X and width are as of the last <see cref="Draw"/>.
    /// </summary>
    internal (int X, int Y, int Width, int Height) ImportCard()
    {
        int height = 48 + _screenHeading.LineHeight + 8 + _body.LineHeight + 32 + 3 * ImportBadge + 2 * ImportStepGap + 32 + 1 + 32 + 64 + 24
            + ImportStatusLines * _small.LineHeight + 40;
        int y = Theme.ContentTop + (Theme.ContentBottom - Theme.ContentTop - height) / 16 * 8;
        if (_creatorPlate is not null) return (Theme.SafeX, y, ImportPairedWidth, height);
        return ((Theme.ScreenWidth - ImportCardWidth) / 2, y, ImportCardWidth, height);
    }

    private void DrawImport(Surface s, int enter)
    {
        var (x, cardY, cardWidth, cardHeight) = ImportCard();
        int y = cardY + enter;
        SysGlass(s, x, y, cardWidth, cardHeight);

        int left = x + ImportCardPad, inner = cardWidth - 2 * ImportCardPad;
        int top = y + 48;
        ClipLeft(_screenHeading, s, L.T("Import from USB"), left - SysHeadingOptical, top, White, inner);
        top += _screenHeading.LineHeight + 8;
        ClipLeft(_body, s, L.T("Copy themes, avatars and originals from a USB drive."), left, top, Muted, inner);
        top += _body.LineHeight + 32;

        // The digit and the step text share a baseline that runs through the middle of the badge.
        int textTop = ImportBadge / 2 + 10 - Ascent(_body);
        for (int i = 0; i < ImportSteps.Length; i++)
        {
            Paint.FillCircle(s, left + ImportBadge / 2f, top + ImportBadge / 2f, ImportBadge / 2f, Accent);
            DrawMid(_label, s, ImportDigits[i], left + ImportBadge / 2, top + ImportBadge / 2 + 10 - Ascent(_label), PillInk);
            ClipLeft(_body, s, L.T(ImportSteps[i]), left + ImportBadge + 24, top + textTop, White, inner - ImportBadge - 24);
            top += ImportBadge + ImportStepGap;
        }

        top += 32 - ImportStepGap;
        Paint.FillRect(s, left, top, inner, 1, Theme.PanelStroke);
        top += 1 + 32;
        PillButton(s, left, top, Working ? L.T("Importing…") : L.T("Import from USB"), !Working);
        top += 64 + 24;

        if (!ReferenceEquals(_importStatusFor, LibraryStatus))
        {
            _importStatusFor = LibraryStatus;
            _importStatusLines = _small.Wrap(LibraryStatus, inner, ImportStatusLines);
        }
        for (int i = 0; i < _importStatusLines.Count; i++)
            DrawLeft(_small, s, _importStatusLines[i], left, top + i * _small.LineHeight, Muted);

        if (_creatorPlate is not null) DrawCreatorCard(s, enter);
    }

    // ---- System -----------------------------------------------------------------------------------------------------

    internal static readonly string[] SystemLabels = [L.N("App backgrounds"), L.N("Earlier themes"), L.N("Music and sounds"), L.N("Sound volume"), L.N("Music volume"), L.N("AI themes"), L.N("Store address"), L.N("Language"), L.N("Firmware report"), L.N("App update"), L.N("Restore defaults")];
    private static readonly string[] SystemDescriptions =
    [
        L.N("Which apps show a theme’s background image"),
        L.N("Whether a new theme keeps what earlier themes changed"),
        L.N("Whether themes may change the music and sounds"),
        L.N("How loud a theme’s system sounds play"),
        L.N("How loud a theme’s home music plays"),
        L.N("Whether the Themes tab lists themes with AI pictures"),
        L.N("Where the Themes and Avatars tabs load from"),
        L.N("The language of this app"),
        L.N("Save or send a list of the console’s theme files"),
        "",   // App update: _updateRowText, which follows what the store announced
        "",   // Restore defaults: _restoreRowText, which says what cannot come back on this console (RestoreLimits)
    ];

    // Eleven rows of 40 with 4 between them take 480 px, so the two-line info panel still fits above the footer.
    internal const int SysRowsTop = SysBodyTop, SysRowH = 40, SysRowGap = 4;
    private const int SysRowPad = 32;
    internal const int SysLabelWidth = 304;
    // Equal rows, then the info panel below them.
    private const int SysInfoTop = SysRowsTop + ThemeBrowser.SystemRowCount * SysRowH + (ThemeBrowser.SystemRowCount - 1) * SysRowGap + 20, SysInfoPad = 28, SysInfoPitch = 40, SysInfoLabelWidth = 176;
    private const int SysSegmentHeight = 34, SysSegmentInset = 4, SysSegmentPad = 20, SysUrlMaxWidth = 640;
    // A focused row is lighter than the glass of the others; its text steps up a little with it.
    internal static readonly Color SysRowFocusFill = Color.FromRgb(46, 62, 84);
    private static readonly Color SysFocusText = Color.FromRgb(196, 208, 226);
    private static readonly Color SysSegmentTrack = Theme.White.WithAlpha(26);

    // The two states of the App backgrounds and Earlier themes rows, as segmented controls. Measured once, with the
    // font they are drawn in.
    private const string SysSegmentOwn = "Without own image", SysSegmentAll = "All apps";
    private const string SysSegmentKeep = "Combine", SysSegmentReplace = "Replace", SysSegmentOn = "On", SysSegmentOff = "Off",
        SysSegmentShow = "Show", SysSegmentHide = "Hide";
    private int _sysSegmentOwnWidth, _sysSegmentAllWidth, _sysSegmentKeepWidth, _sysSegmentReplaceWidth, _sysSegmentOnWidth, _sysSegmentOffWidth, _sysSegmentShowWidth;
    // The Sound volume row: one segment per volume, all as wide as the widest.
    private static readonly string[] SysVolumeLabels = Array.ConvertAll(AppSettings.SoundVolumes, v => v + "%");
    private int _sysVolumeWidth;

    /// <summary>The UI sound volume in percent (<see cref="AppSettings.SoundVolume"/>), shown on its System row.</summary>
    public int SoundVolume { get; set; } = AppSettings.DefaultSoundVolume;

    /// <summary>The home music volume in percent (<see cref="AppSettings.MusicVolume"/>), shown on its System row.</summary>
    public int MusicVolume { get; set; } = AppSettings.DefaultMusicVolume;
    // Texts of the info panel, rebuilt only when what they show changes.
    private string _sysCountText = "", _sysFirmwareText = "", _sysReportText = "";
    private int _sysCountFor = -1;
    private string? _sysFirmwareFor;
    private CatalogSource _sysCatalogFor;
    // The store address as the row shows it: its width, measured once per address.
    private string? _sysUrlFor;
    private int _sysUrlWidth;

    private void DrawSystem(Surface s, ThemeBrowser browser, int count, int enter)
    {
        DrawSysHeading(s, "PROSPERO THEMES", L.T("System"), enter);

        if (_sysSegmentOwnWidth == 0)
        {
            _sysSegmentOwnWidth = _small.MeasureText(L.T(SysSegmentOwn)) + 2 * SysSegmentPad;
            _sysSegmentAllWidth = _small.MeasureText(L.T(SysSegmentAll)) + 2 * SysSegmentPad;
            _sysSegmentKeepWidth = _small.MeasureText(L.T(SysSegmentKeep)) + 2 * SysSegmentPad;
            _sysSegmentReplaceWidth = _small.MeasureText(L.T(SysSegmentReplace)) + 2 * SysSegmentPad;
            // On and Off are as wide as each other, so the thumb does not change size.
            _sysSegmentOnWidth = _sysSegmentOffWidth = Math.Max(_small.MeasureText(L.T(SysSegmentOn)), _small.MeasureText(L.T(SysSegmentOff))) + 2 * SysSegmentPad + 16;
            _sysSegmentShowWidth = Math.Max(_small.MeasureText(L.T(SysSegmentShow)), _small.MeasureText(L.T(SysSegmentHide))) + 2 * SysSegmentPad;
            foreach (string label in SysVolumeLabels) _sysVolumeWidth = Math.Max(_sysVolumeWidth, _small.MeasureText(label) + 2 * SysSegmentPad);
        }

        SysFirmwareTexts();
        // Every row first, then the one focus ring: its glow reaches past the gap into the neighbours.
        int right = Theme.ContentRight - SysRowPad;
        for (int i = 0; i < SystemLabels.Length; i++)
        {
            int y = SysRowsTop + i * (SysRowH + SysRowGap) + enter;
            bool focus = i == browser.SystemSelected;
            if (focus) Paint.FillRoundedRect(s, Theme.SafeX, y, Theme.ContentWidth, SysRowH, Theme.RadiusKey, SysRowFocusFill);
            else SysGlass(s, Theme.SafeX, y, Theme.ContentWidth, SysRowH, Theme.RadiusKey);

            bool restore = i == (int)SystemRow.Restore;
            Color text = focus ? SysFocusText : Muted;
            int textY = y + (SysRowH - _label.LineHeight) / 2;
            DrawLeft(_label, s, L.T(SystemLabels[i]), Theme.SafeX + SysRowPad, textY, restore ? Theme.Danger : White);

            // The affordance at the right edge; it also says how much room the description has.
            int descriptionRight = right;
            switch ((SystemRow)i)
            {
                case SystemRow.Backgrounds:
                    descriptionRight = DrawSysSegments(s, right, y, L.T(SysSegmentOwn), _sysSegmentOwnWidth,
                        L.T(SysSegmentAll), _sysSegmentAllWidth, AllAppsBackgrounds) - 24;
                    break;
                case SystemRow.EarlierThemes:
                    descriptionRight = DrawSysSegments(s, right, y, L.T(SysSegmentKeep), _sysSegmentKeepWidth,
                        L.T(SysSegmentReplace), _sysSegmentReplaceWidth, ReplaceEarlierThemes) - 24;
                    break;
                case SystemRow.Sounds:
                    descriptionRight = DrawSysSegments(s, right, y, L.T(SysSegmentOn), _sysSegmentOnWidth,
                        L.T(SysSegmentOff), _sysSegmentOffWidth, !Sounds) - 24;
                    break;
                case SystemRow.SoundVolume:
                    descriptionRight = DrawSysSteps(s, right, y, SysVolumeLabels, _sysVolumeWidth,
                        Array.IndexOf(AppSettings.SoundVolumes, SoundVolume)) - 24;
                    break;
                case SystemRow.MusicVolume:
                    descriptionRight = DrawSysSteps(s, right, y, SysVolumeLabels, _sysVolumeWidth,
                        Array.IndexOf(AppSettings.SoundVolumes, MusicVolume)) - 24;
                    break;
                case SystemRow.AiThemes:
                    descriptionRight = DrawSysSegments(s, right, y, L.T(SysSegmentShow), _sysSegmentShowWidth,
                        L.T(SysSegmentHide), _sysSegmentShowWidth, browser.CommunityHideAi) - 24;
                    break;
                case SystemRow.StoreAddress:
                    descriptionRight = DrawSysUrl(s, browser.StoreUrl, right, y, textY, focus) - 24;
                    break;
                case SystemRow.Language:
                    descriptionRight = DrawSysChoice(s, right, y, textY, focus) - 24;
                    break;
                case SystemRow.FirmwareReport:
                    int chevron = DrawSysChevron(s, right, y + SysRowH / 2, focus ? White : Muted);
                    DrawRight(_label, s, _reportValue, chevron - 12, textY, Accent);
                    descriptionRight = chevron - 12 - _label.MeasureText(_reportValue) - 24;
                    break;
                case SystemRow.AppUpdate:
                    // The version on offer in the accent colour, or "Restart" once it is installed; a chevron when X only looks.
                    int updateChevron = DrawSysChevron(s, right, y + SysRowH / 2, focus ? White : Muted);
                    string updateValue = _updateState switch { AppUpdate.State.Ready => _newerVersion, AppUpdate.State.Installed => L.T("Restart"), _ => "" };
                    DrawRight(_label, s, updateValue, updateChevron - 12, textY, _updateState == AppUpdate.State.Installed ? Theme.Success : Accent);
                    descriptionRight = updateValue.Length == 0 ? updateChevron - 12 : updateChevron - 12 - _label.MeasureText(updateValue) - 24;
                    break;
                default:
                    DrawSysChevron(s, right, y + SysRowH / 2, restore ? Theme.Danger : focus ? White : Muted);
                    break;
            }
            int descriptionX = Theme.SafeX + SysRowPad + SysLabelWidth;
            string description = (SystemRow)i switch { SystemRow.AppUpdate => _updateRowText, SystemRow.FirmwareReport => _sysReportText, SystemRow.Restore => _restoreRowText, _ => L.T(SystemDescriptions[i]) };
            ClipLeft(_body, s, description, descriptionX, textY, text, descriptionRight - descriptionX);
        }
        if (browser.SystemSelected is >= 0 and < ThemeBrowser.SystemRowCount)
        {
            int y = SysRowsTop + browser.SystemSelected * (SysRowH + SysRowGap) + enter;
            Paint.FocusRing(s, Theme.SafeX, y, Theme.ContentWidth, SysRowH, Theme.RadiusKey);
        }

        DrawSysInfo(s, count, enter);
    }

    // A two-state control of a System row: a track with both choices and a white thumb under the active one.
    // Returns its left edge.
    private int DrawSysSegments(Surface s, int right, int rowY, string first, int firstW, string second, int secondW, bool onSecond)
    {
        int trackW = firstW + secondW + 2 * SysSegmentInset;
        int x = right - trackW, y = rowY + (SysRowH - SysSegmentHeight) / 2;
        int thumbH = SysSegmentHeight - 2 * SysSegmentInset;
        Paint.Capsule(s, x, y, trackW, SysSegmentHeight, SysSegmentTrack);
        Paint.Capsule(s, onSecond ? x + SysSegmentInset + firstW : x + SysSegmentInset, y + SysSegmentInset,
            onSecond ? secondW : firstW, thumbH, White);
        int textY = y + SysSegmentInset + (thumbH - _small.LineHeight) / 2;
        DrawMid(_small, s, first, x + SysSegmentInset + firstW / 2, textY, onSecond ? Muted : PillInk);
        DrawMid(_small, s, second, x + SysSegmentInset + firstW + secondW / 2, textY, onSecond ? PillInk : Muted);
        return x;
    }

    // A control of several equal choices (the Sound volume row), drawn like DrawSysSegments. Returns its left edge.
    private int DrawSysSteps(Surface s, int right, int rowY, string[] labels, int width, int active)
    {
        int trackW = labels.Length * width + 2 * SysSegmentInset;
        int x = right - trackW, y = rowY + (SysRowH - SysSegmentHeight) / 2;
        int thumbH = SysSegmentHeight - 2 * SysSegmentInset;
        Paint.Capsule(s, x, y, trackW, SysSegmentHeight, SysSegmentTrack);
        if (active >= 0) Paint.Capsule(s, x + SysSegmentInset + active * width, y + SysSegmentInset, width, thumbH, White);
        int textY = y + SysSegmentInset + (thumbH - _small.LineHeight) / 2;
        for (int i = 0; i < labels.Length; i++)
            DrawMid(_small, s, labels[i], x + SysSegmentInset + i * width + width / 2, textY, i == active ? PillInk : Muted);
        return x;
    }

    // The store address (or that none is set), right-aligned in front of the chevron. Returns the left edge of what it drew.
    private int DrawSysUrl(Surface s, string url, int right, int rowY, int textY, bool focus)
    {
        int chevron = DrawSysChevron(s, right, rowY + SysRowH / 2, focus ? White : Muted);
        bool set = url.Length > 0;
        string shown = set ? url : L.T("Not set");
        if (!ReferenceEquals(_sysUrlFor, shown))
        {
            _sysUrlFor = shown;
            _sysUrlWidth = Math.Min(_body.MeasureText(shown), SysUrlMaxWidth);
        }
        int x = chevron - 16 - _sysUrlWidth;
        ClipLeft(_body, s, shown, x, textY, set ? White : focus ? SysFocusText : Muted, SysUrlMaxWidth);
        return x;
    }

    // A small right-pointing chevron whose tip is at <right> (or its back, when it points left); returns its left edge.
    private static int DrawSysChevron(Surface s, int right, int centerY, Color color, bool left = false)
    {
        const float half = 8f, depth = 7f, thickness = 2.5f;
        float tip = right - thickness / 2f, back = tip - depth;
        if (left) (tip, back) = (back, tip);
        Paint.Line(s, back, centerY - half, tip, centerY, thickness, color);
        Paint.Line(s, tip, centerY, back, centerY + half, thickness, color);
        return right - (int)depth - 3;
    }

    // The language: its name between two chevrons (Left and Right step through them). "Automatic" also says which one that is.
    // The text is centred in the width of the widest one, so the chevrons stay in place. Returns the left edge.
    private int DrawSysChoice(Surface s, int right, int rowY, int textY, bool focus)
    {
        if (_sysLanguageWidth == 0)
        {
            _sysAutomatic = L.T("Automatic") + " · " + L.Languages[L.IndexOf(L.Code)].Name;
            _sysLanguageWidth = _label.MeasureText(_sysAutomatic);
            foreach (var (_, name) in L.Languages) _sysLanguageWidth = Math.Max(_sysLanguageWidth, _label.MeasureText(name));
        }
        string shown = LanguageChoice < 0 ? _sysAutomatic : L.Languages[LanguageChoice].Name;
        Color ink = focus ? White : Muted;
        int chevron = DrawSysChevron(s, right, rowY + SysRowH / 2, ink);
        DrawMid(_label, s, shown, chevron - 16 - _sysLanguageWidth / 2, textY, Accent);
        return DrawSysChevron(s, chevron - 32 - _sysLanguageWidth, rowY + SysRowH / 2, ink, left: true);
    }
    private int _sysLanguageWidth;
    private string _sysAutomatic = "";

    /// <summary>The language setting: an index into <see cref="L.Languages"/>, or -1 for the console's own.</summary>
    public int LanguageChoice { get; set; } = -1;

    // Library count, the app's version, firmware and storage, as caption rows in two columns of one glass panel.
    private void DrawSysInfo(Surface s, int count, int enter)
    {
        if (_sysCountFor != count) { _sysCountFor = count; _sysCountText = Plural(count, "theme"); }

        int y = SysInfoTop + enter;
        SysGlass(s, Theme.SafeX, y, Theme.ContentWidth, 2 * SysInfoPad + 2 * SysInfoPitch - 8);
        int leftX = Theme.SafeX + SysRowPad, rightX = Theme.ScreenWidth / 2;
        int rowY = y + SysInfoPad;
        SysInfoRow(s, L.T("Library"), _sysCountText, leftX, rowY, rightX - leftX - SysInfoLabelWidth - 32);
        // The version row is only there when the app could read its version.
        if (AppVersion.Length > 0)
        {
            int width = rightX - leftX - SysInfoLabelWidth - 32;
            SysInfoRow(s, L.T("App version"), AppVersion, leftX, rowY + SysInfoPitch, width);
            // "01.000.021 · 01.000.022 available", the newer one in the accent colour.
            if (_newerText.Length > 0)
            {
                int used = _small.MeasureText(AppVersion);
                ClipLeft(_small, s, _newerText, leftX + SysInfoLabelWidth + used, rowY + SysInfoPitch, Accent, width - used);
            }
        }
        int valueWidth = Theme.ContentRight - SysRowPad - rightX - SysInfoLabelWidth;
        SysInfoRow(s, L.T("Firmware"), _sysFirmwareText, rightX, rowY, valueWidth);
        SysInfoRow(s, L.T("Storage"), "/data/prospero-themes/library", rightX, rowY + SysInfoPitch, valueWidth);
    }

    // The firmware and its catalog ("13.60 · catalog from the store") and the Firmware report row's text, made again only when either changes.
    private void SysFirmwareTexts()
    {
        if (ReferenceEquals(_sysFirmwareFor, Firmware) && _sysCatalogFor == CatalogSource) return;
        _sysFirmwareFor = Firmware;
        _sysCatalogFor = CatalogSource;
        // Only a version of the "13.000.012" form names a catalog ("13.00"); the label is the raw text otherwise.
        string name = FirmwareLabel(Firmware);
        bool named = Firmware.Length > 0 && name != Firmware;
        _sysFirmwareText = named ? name + "  ·  " + CatalogSourceText.Info(CatalogSource) : name;
        _sysReportText = CatalogSourceText.ReportRow(CatalogSource, named ? name : "", L.T(SystemDescriptions[(int)SystemRow.FirmwareReport]));
    }

    private void SysInfoRow(Surface s, string label, string value, int x, int y, int valueWidth)
    {
        DrawLeft(_small, s, label, x, y, Muted);
        ClipLeft(_small, s, value, x + SysInfoLabelWidth, y, White, valueWidth);
    }

    // ---- Store address ----------------------------------------------------------------------------------------------

    // The key grid fills the width between the safe margins exactly: ten columns and nine gaps.
    internal const int KeyboardGap = 12, KeyboardKeyH = 88, KeyboardKeysTop = 440;
    internal const int KeyboardUnit = (Theme.ContentWidth - 9 * KeyboardGap) / StoreAddressEditor.Columns;
    private const int KeyboardBoxY = 304, KeyboardBoxH = 72, KeyboardBoxPad = 24, KeyboardNoticeY = 388;
    private static readonly Color KeyboardPlaceholder = Color.FromRgb(104, 118, 140);
    // The counter text, and which part of a long address the box shows; both only change when the text does.
    private int _keyboardCountFor = -1;
    private string _keyboardCount = "";
    private string? _keyboardTextFor;
    private int _keyboardStart, _keyboardShownWidth;

    /// <summary>
    /// The on-screen keyboard for the store address, or for the Community search (<see cref="StoreAddressEditor.IsSearch"/>):
    /// input box with caret, key grid, and one line of help.
    /// </summary>
    private void DrawStoreAddress(Surface s, StoreAddressEditor editor, int enter, double seconds, ThemeView searchOrigin = ThemeView.Community)
    {
        // The cover behind the screen is already calmed (see Backdrop), so the keys read the same on any theme.
        bool search = editor.IsSearch;
        // The search keyboard says what it searches: the store's themes, the store's avatars, or the library.
        (string eyebrow, string title, string hint) = !search ? (L.T("COMMUNITY STORE"), L.T("Store address"), "")
            : searchOrigin == ThemeView.Avatars ? (L.T("COMMUNITY AVATARS"), L.T("Search avatars"), L.T("Options searches. Search for nothing to see every avatar again."))
            : searchOrigin == ThemeView.Library ? (L.T("YOUR LIBRARY"), L.T("Search your library"), L.T("Options searches. Search for nothing to see every theme again. Nothing is sent to the store."))
            : (L.T("COMMUNITY STORE"), L.T("Search themes"), L.T("Options searches. Search for nothing to see every theme again."));
        DrawSysHeading(s, eyebrow, title, enter);
        string text = editor.Text;
        if (_keyboardCountFor != text.Length + 1000 * editor.Limit)
        {
            _keyboardCountFor = text.Length + 1000 * editor.Limit;
            _keyboardCount = $"{text.Length} / {editor.Limit}";
        }
        // The counter sits on the heading's baseline at the right safe edge.
        DrawRight(_small, s, _keyboardCount, Theme.ContentRight, SysHeadingY + enter + Ascent(_screenHeading) - Ascent(_small), Muted);

        int boxY = KeyboardBoxY + enter;
        SysGlass(s, Theme.SafeX, boxY, Theme.ContentWidth, KeyboardBoxH, Theme.RadiusKey);
        Paint.StrokeRoundedRect(s, Theme.SafeX, boxY, Theme.ContentWidth, KeyboardBoxH, Theme.RadiusKey, 2, Accent);
        int textY = boxY + (KeyboardBoxH - _body.LineHeight) / 2, textX = Theme.SafeX + KeyboardBoxPad;
        int caretX;
        if (text.Length == 0)
        {
            // The caret waits in front of the placeholder, where the first letter will go, instead of on top of its "h".
            DrawLeft(_body, s, search ? L.T("Name, author or a word of the description") : "http://192.168.0.5:8080", textX, textY, KeyboardPlaceholder);
            caretX = textX - 5;
        }
        else
        {
            // Long addresses show their end, behind an ellipsis, so the caret never leaves the box.
            if (!ReferenceEquals(_keyboardTextFor, text)) MeasureKeyboardText(text);
            if (_keyboardStart > 0)
            {
                DrawLeft(_body, s, "…", textX, textY, Muted);
                textX += _body.MeasureText("…");
            }
            _body.DrawText(s, text.AsSpan(_keyboardStart), textX - GlyphPad, textY, White);
            textX += _keyboardShownWidth;
            caretX = textX + 2;
        }
        if (seconds % 1.0 < .6) s.FillRect(caretX, textY + 3, 3, _body.LineHeight - 6, Accent);

        if (editor.Notice.Length > 0) ClipLeft(_small, s, editor.Notice, Theme.SafeX, KeyboardNoticeY + enter, Warn, Theme.ContentWidth);
        else ClipLeft(_small, s, search ? hint : L.T("Leave empty and save to remove the store."),
            Theme.SafeX, KeyboardNoticeY + enter, Muted, Theme.ContentWidth);

        // Every key first, then the one focus ring: it reaches past the gap into the neighbouring keys.
        int focusX = 0, focusY = 0, focusW = 0;
        for (int row = 0; row < editor.Keys.Count; row++)
        {
            int column = 0;
            for (int i = 0; i < editor.Keys[row].Count; i++)
            {
                EditorKey key = editor.Keys[row][i];
                int x = Theme.SafeX + column * (KeyboardUnit + KeyboardGap), y = KeyboardKeysTop + row * (KeyboardKeyH + KeyboardGap) + enter;
                int w = key.Width * KeyboardUnit + (key.Width - 1) * KeyboardGap;
                bool focus = row == editor.Row && i == editor.Column;
                Paint.FillRoundedRect(s, x, y, w, KeyboardKeyH, Theme.RadiusKey, focus ? White : KeyFill);
                AtlasFont font = key.Width > 1 ? _body : _heading;
                DrawMid(font, s, L.T(key.Label), x + w / 2, y + (KeyboardKeyH - font.LineHeight) / 2, focus ? PillInk : key.Width > 1 ? Accent : White);
                if (focus) { focusX = x; focusY = y; focusW = w; }
                column += key.Width;
            }
        }
        if (focusW > 0) Paint.FocusRing(s, focusX, focusY, focusW, KeyboardKeyH, Theme.RadiusKey, Accent);
    }

    // Finds how much of the end of a long address fits the box (behind an ellipsis, when it is cut) and how wide that is.
    private void MeasureKeyboardText(string text)
    {
        _keyboardTextFor = text;
        int room = Theme.ContentWidth - 2 * KeyboardBoxPad - 6, dots = _body.MeasureText("…");
        int total = _body.MeasureText(text);
        if (total <= room) { _keyboardStart = 0; _keyboardShownWidth = total; return; }
        int width = dots, start = text.Length;
        while (start > 0 && width + _body.MeasureText(text.AsSpan(start - 1, 1)) <= room)
            width += _body.MeasureText(text.AsSpan(--start, 1));
        _keyboardStart = start;
        _keyboardShownWidth = width - dots;
    }
}
