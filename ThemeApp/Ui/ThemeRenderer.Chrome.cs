using System;
using System.Collections.Generic;
using System.Linq;
using ProsperoThemes.App.Library;
using SharpProspero.Graphics;

namespace ProsperoThemes.App.Ui;

/// <summary>How a notice reads: neutral progress or information, something that worked, something that failed.</summary>
public enum NoticeLevel { Info, Success, Error }

/// <summary>One footer hint: a controller button and what it does. The views build their hint lists from these.</summary>
internal readonly record struct HintItem(PadButton Button, string Label);

public sealed partial class ThemeRenderer
{
    // ---- Notices ----------------------------------------------------------------------------------------------------

    private const double NoticeSeconds = 6.0, NoticeFade = 0.6;
    // A toast starts at the left safe edge. In the footer band (bottom edge on the bottom safe line) when it fits left of
    // the hint bar, which is right-aligned; a long one sits right above the band instead.
    private const int NoticeMaxText = 1300, NoticeBottom = Theme.ScreenHeight - Theme.SafeBottom, NoticeBottomAbove = Theme.FooterY - Theme.Unit * 2;
    private int _hintBarLeft = Theme.ContentRight;
    private IReadOnlyList<string> _noticeLines = Array.Empty<string>();
    private int _noticeTextWidth;
    private NoticeLevel _noticeLevel;
    // The time the notice was posted: set by the first Draw after Notify, since only Draw knows the time.
    private double _noticeAt;
    private bool _noticeFresh;
    // How far the running job is (0 to 1), drawn as a bar in the toast while Busy; below 0 for no bar.
    private float _noticeProgress = -1f;
    // A held toast does not fade until ReleaseNotice: for a result that comes in while the app is not on screen.
    private bool _noticeHeld;

    /// <summary>
    /// Shows one toast in the footer band, replacing the one on screen. It stays while a job runs (not for <see cref="OnlyLoads"/>) and
    /// otherwise fades out about six seconds after it was posted, or with <paramref name="hold"/> six seconds after
    /// <see cref="ReleaseNotice"/>. Text that does not fit in two lines is cut with "…".
    /// </summary>
    public void Notify(string text, NoticeLevel level, bool hold = false)
    {
        _noticeHeld = hold;
        _noticeLines = _body.Wrap(text, NoticeMaxText, 2);
        int widest = 0;
        foreach (string line in _noticeLines) widest = Math.Max(widest, _body.MeasureText(line));
        _noticeTextWidth = widest;
        _noticeLevel = level;
        _noticeFresh = true;
        _noticeProgress = -1f;
    }

    /// <summary>
    /// The toast of a running job with how far it is: <paramref name="fraction"/> from 0 to 1, shown as a bar under the
    /// text while <see cref="Busy"/> is true. The next <see cref="Notify"/> removes the bar.
    /// </summary>
    public void ShowProgress(string text, float fraction)
    {
        Notify(text, NoticeLevel.Info);
        _noticeProgress = Math.Clamp(fraction, 0f, 1f);
    }

    /// <summary>Lets a held toast fade out like any other, counting from now.</summary>
    public void ReleaseNotice()
    {
        if (!_noticeHeld) return;
        _noticeHeld = false;
        _noticeFresh = true;
    }

    /// <summary>Removes the toast at once.</summary>
    public void ClearNotice()
    {
        _noticeHeld = false;
        _noticeLines = Array.Empty<string>();
        _noticeFresh = false;
    }

    private void DrawNotice(Surface s, double seconds)
    {
        if (_noticeLines.Count == 0) return;
        double age = seconds - _noticeAt;
        if (age < 0) { _noticeAt = seconds; age = 0; }   // the clock started over (the PC preview, tests)
        float k = Working || _noticeHeld ? 1f : (float)Math.Clamp((NoticeSeconds - age) / NoticeFade, 0, 1);
        if (k <= 0f)
        {
            // Over for good: it must not come back when the next job starts.
            _noticeLines = Array.Empty<string>();
            return;
        }

        const int padX = 32, padY = 12, dot = 16, gap = 16, bar = 6, barGap = 10, barMinWidth = 560;
        bool progress = Working && _noticeProgress >= 0f;
        int lineHeight = _body.LineHeight;
        int width = padX + dot + gap + _noticeTextWidth + padX;
        // With a bar the toast keeps one width while the counts in its text change.
        if (progress) width = Math.Max(width, padX + dot + gap + barMinWidth + padX);
        int textHeight = _noticeLines.Count * lineHeight + (progress ? barGap + bar : 0);
        int height = Math.Max(56, textHeight + 2 * padY);
        // One line is a pill; two lines or a bar are a panel (a pill that tall would look swollen).
        int radius = _noticeLines.Count > 1 || progress ? Theme.RadiusPanel : Theme.RadiusPill(height);
        int x = Theme.SafeX;
        int y = (x + width + 2 * Theme.Unit <= _hintBarLeft ? NoticeBottom : NoticeBottomAbove) - height;
        Paint.FillRoundedRect(s, x, y, width, height, radius, Faded(Ink.WithAlpha(250), k));
        Paint.StrokeRoundedRect(s, x, y, width, height, radius, 1, Faded(Theme.PanelStroke, k));
        Color level = _noticeLevel switch { NoticeLevel.Success => Theme.Success, NoticeLevel.Error => Theme.Danger, _ => Accent };
        int textTop = y + (height - textHeight) / 2;
        // Next to the text: with a bar under it, the middle of the toast is lower than the line.
        float dotY = progress ? textTop + lineHeight / 2f : y + height / 2f;
        Paint.FillCircle(s, x + padX + dot / 2f, dotY, dot / 2f, Faded(level, k));
        for (int i = 0; i < _noticeLines.Count; i++)
            DrawLeft(_body, s, _noticeLines[i], x + padX + dot + gap, textTop + i * lineHeight, Faded(White, k));
        if (!progress) return;
        int barX = x + padX + dot + gap, barY = textTop + _noticeLines.Count * lineHeight + barGap;
        int barWidth = width - (barX - x) - padX;
        Paint.FillRoundedRect(s, barX, barY, barWidth, bar, bar / 2, White.WithAlpha(50));
        int filled = (int)(barWidth * _noticeProgress);
        if (filled >= bar) Paint.FillRoundedRect(s, barX, barY, filled, bar, bar / 2, Accent);
    }

    private static Color Faded(Color color, float k) => k >= 1f ? color : color.WithAlpha((byte)(color.A * k));

    // ---- Dialogs ----------------------------------------------------------------------------------------------------

    // The wrapped body text of each dialog; it does not depend on the pack, so it is wrapped once.
    private readonly IReadOnlyList<string>?[] _dialogBody = new IReadOnlyList<string>?[Enum.GetValues<DialogKind>().Length - 1];
    private string _reapplyText = "";
    // The line under the name in the download question, for the card it was made for.
    private CommunityTheme? _dialogCard;
    private string _dialogCardLine = "";
    // The same for the avatar questions.
    private AvatarTile? _dialogAvatar;
    private string _dialogAvatarLine = "";

    /// <summary>The text of the Reapply question (it names the system software and the themes; see SystemUpdate.Text).</summary>
    public string ReapplyText
    {
        get => _reapplyText;
        set { _reapplyText = value; _dialogBody[(int)DialogKind.Reapply - 1] = null; }
    }
    private string _reportFirmware = "";

    /// <summary>The firmware (as "12.40") the ReportAsk question is about.</summary>
    public string ReportFirmware
    {
        get => _reportFirmware;
        set { _reportFirmware = value; _dialogBody[(int)DialogKind.ReportAsk - 1] = null; }
    }
    private NoOriginalKind _noOriginalKinds;
    private string _restoreRowText = RestoreLimits.RowText(NoOriginalKind.None);

    /// <summary>
    /// The kinds of file on this console without an original (<see cref="RestoreLimits"/>, from the app's record). They change the
    /// Restore defaults row and question; none gives the usual texts.
    /// </summary>
    public NoOriginalKind NoOriginalKinds
    {
        get => _noOriginalKinds;
        set
        {
            _noOriginalKinds = value;
            _restoreRowText = RestoreLimits.RowText(value);
            _dialogBody[(int)DialogKind.Restore - 1] = _dialogBody[(int)DialogKind.RestoreParts - 1] = null;
        }
    }
    private NoOriginalNotice _notice;
    private NoOriginalKind _noticeKinds;

    /// <summary>What the next NoOriginal notice says, and about which kinds (<see cref="RestoreLimits.NoticeText"/>).</summary>
    public void SetNotice(NoOriginalNotice notice, NoOriginalKind kinds)
    {
        (_notice, _noticeKinds) = (notice, kinds);
        _dialogBody[(int)DialogKind.NoOriginal - 1] = null;
    }

    /// <summary>The message this version shows once at its first start (<see cref="AppSettings.News"/>).</summary>
    internal const string NewsTitle = "Sorry it took so long",
        NewsText = "We’re sorry that Restore defaults couldn’t help without a backup for so long. We finally found a way: the app now looks for the "
            + "originals in your console’s own spare system copy. Restart the console once after this update, then use Restore defaults.";

    internal const int DialogWidth = 900, DialogPad = 48;
    private const int DialogRow = 72, DialogGap = 16;
    // The ticked parts of the ApplyParts dialog are lower rows, so six of them and the two buttons fit on the screen.
    private const int DialogPartRow = 56, DialogPartGap = 8, DialogCheck = 30;

    internal string DialogTitle(DialogKind kind) => kind switch
    {
        DialogKind.Restore or DialogKind.RestoreParts => L.T("Restore defaults?"),
        DialogKind.Reapply => L.T("Apply your theme again?"),
        DialogKind.FirmwareReport => L.T("Firmware report"),
        DialogKind.ReportAsk => L.F("Help support {0}", _reportFirmware),
        DialogKind.RestartShell => _shellRestartForAvatar ? L.T("Show the new picture now?") : L.T("Show the new look now?"),
        DialogKind.RestartShellBlocked => _shellRestartForAvatar ? L.T("The new picture shows later") : L.T("The new look shows later"),
        DialogKind.SoundVolume => L.T("Apply your look again?"),
        DialogKind.Remove => L.T("Remove this theme?"),
        DialogKind.CommunityDownload => L.T("Download this theme?"),
        DialogKind.AppUpdate => L.T("Update Prospero Themes?"),
        DialogKind.AvatarApply => L.T("Set as profile picture?"),
        DialogKind.AvatarReset => L.T("Use the console picture?"),
        DialogKind.AvatarRemove => L.T("Remove this avatar?"),
        DialogKind.AvatarDownload => L.T("Get this avatar?"),
        DialogKind.NoOriginal => RestoreLimits.NoticeTitle(_notice),
        DialogKind.News => L.T(NewsTitle),
        _ => L.T("Apply this theme?"),
    };

    internal string DialogText(DialogKind kind) => kind switch
    {
        DialogKind.Reapply => _reapplyText,
        DialogKind.AppUpdate => _appUpdateText,
        DialogKind.ReportAsk => L.F("This app has no measurements for firmware {0} yet. Send a firmware report? It only reads files and lists their names, sizes and checksums; nothing personal.", _reportFirmware),
        DialogKind.SoundVolume => L.T("Your theme’s music and sounds are written again at the new volume, with the rest of your look. That takes a minute or two."),
        DialogKind.RestartShell when _shellRestartForAvatar => L.T("The profile picture changes once the home screen restarts. That takes a few seconds; this app stays open. Later, it changes after the next restart of the console."),
        DialogKind.RestartShellBlocked when _shellRestartForAvatar => L.T("OnionHEN is running, and restarting the home screen can make it crash. The profile picture changes after the next restart of the console."),
        DialogKind.RestartShell => L.T("New icons and sounds show once the home screen restarts. That takes a few seconds; this app stays open. Later, they show after the next restart of the console."),
        DialogKind.RestartShellBlocked => L.T("OnionHEN is running, and restarting the home screen can make it crash. The new icons and sounds show after the next restart of the console."),
        DialogKind.AvatarApply => L.T("Writes this picture for the user who started the app. The picture it replaces is kept: Console picture puts it back."),
        DialogKind.AvatarReset => L.T("Puts back the picture this user had before an avatar was set here."),
        DialogKind.AvatarRemove => L.T("Takes it out of your avatars; the file is kept in /data/prospero-themes/attic. If it is your profile picture, it stays until you choose another one."),
        DialogKind.AvatarDownload => L.T("Saves it to Your avatars in the Library. Download and set also makes it your profile picture; it shows after the home screen restarts."),
        DialogKind.FirmwareReport => L.T("Lists the console’s theme files (names, sizes, checksums), the system software and the app version; nothing personal. Save and send also gives it to the store, which answers with a code to post in your GitHub issue."),
        DialogKind.Restore => RestoreLimits.DialogText(_noOriginalKinds),
        DialogKind.NoOriginal => RestoreLimits.NoticeText(_noticeKinds, _notice),
        DialogKind.News => L.T(NewsText),
        DialogKind.ApplyScope => L.T("This theme has a background for apps. Choose where it goes: only apps without their own image, or all apps."),
        DialogKind.Remove => L.T("Takes it out of your library; the file is kept in /data/prospero-themes/attic. If it is applied, it stays on the console until another theme replaces it or you restore the defaults."),
        DialogKind.CommunityDownload => L.T("Saves it in your library (an update replaces the older version, which goes to the attic folder). Download and apply then asks what to apply, like Details does. Nothing on the console changes until you confirm that."),
        DialogKind.ApplyParts => L.T("Tick the parts to apply. Icons and sounds change after the next restart."),
        DialogKind.RestoreParts => RestoreLimits.PartsDialogText(_noOriginalKinds),
        _ => L.T("This changes the backgrounds, icons and sounds on this console. Restore defaults on the System tab puts the originals back."),
    };

    // What is on screen under a dialog, as it looks once dimmed. The screen behind a dialog is still, so it is dimmed
    // once (a full-screen pass is several milliseconds) and copied on every later frame, until something it shows changes.
    private readonly record struct DialogBase(ThemeView View, string? Path, bool Applied, bool Busy, bool Working, bool AllApps, bool Replace, bool Sounds,
        int Row, string StoreUrl, string Firmware, int Count, string NewerVersion, string ReportCode, string? Card, AppUpdate.State UpdateState,
        bool AvatarRow, int AvatarCard, int AvatarCount, bool AvatarsLoaded, string? AvatarApplied, int StoreAvatar, int StoreAvatarCount, int StorePreviews,
        NoOriginalKind NoOriginal);
    private PixelBuffer? _dialogBase;
    private DialogBase _dialogKey;

    private DialogBase DialogBaseKey(ThemeBrowser browser, ThemeLibraryEntry? selected, int count) =>
        new(browser.View, selected?.Path, selected is not null && IsApplied(selected), Busy, Working, AllAppsBackgrounds, ReplaceEarlierThemes,
            Sounds, browser.SystemSelected, browser.StoreUrl, Firmware, count, NewerVersion, ReportCode, SelectedCommunityId, UpdateState,
            browser.AvatarRowFocused, browser.AvatarSelected, _avatars.Count, AvatarsLoaded, AppliedAvatarId,
            browser.AvatarStoreSelected, AvatarStore.Count, AvatarStorePreviews.Count, _noOriginalKinds);

    private void ReleaseDialogBase()
    {
        _dialogBase?.Dispose();
        _dialogBase = null;
    }

    /// <summary>Dims the screen drawn so far behind a dialog, and keeps that picture once the view has settled.</summary>
    private void DrawDialogScrim(Surface s, ThemeBrowser browser, ThemeLibraryEntry? selected, int count, double seconds)
    {
        Paint.Veil(s, 0, 0, Theme.ScreenWidth, Theme.ScreenHeight, Ink);
        // A view still sliding in would freeze mid-slide, so it is only kept once it has come to rest. The same goes for the
        // Library's rows (the slide to the avatars, the scrolls, a card still waiting for its picture).
        if (seconds - _viewStart < 0.6 || browser.View == ThemeView.Library && _libraryMoving || browser.View == ThemeView.Avatars && _avatarStoreMoving) { ReleaseDialogBase(); return; }
        _dialogBase ??= new PixelBuffer(Theme.ScreenWidth, Theme.ScreenHeight);
        _dialogBase.AsSurface().Blit(s, 0, 0);
        _dialogKey = DialogBaseKey(browser, selected, count);
    }

    /// <summary>The question over Detail or System (on the dimmed screen): the title, what it is about, the options with one focused.</summary>
    private void DrawDialog(Surface s, ThemeBrowser browser, ThemeLibraryEntry? entry)
    {
        DialogKind kind = browser.Dialog;
        IReadOnlyList<string> options = browser.DialogOptions;
        IReadOnlyList<ThemePart> parts = browser.DialogParts;
        int bodyWidth = DialogWidth - 2 * DialogPad;
        IReadOnlyList<string> body = _dialogBody[(int)kind - 1] ??= _body.Wrap(DialogText(kind), bodyWidth, 5);
        // What the question is about: the library pack for the apply and remove questions, the store card for the download one.
        string? name = null, summary = null;
        if (kind == DialogKind.CommunityDownload)
        {
            // The card the question was opened on (the cursor cannot move while it is open). Its line is made once per card:
            // this runs every frame.
            if (browser.CommunitySelected >= 0 && browser.CommunitySelected < Community.Count)
            {
                CommunityTheme card = Community[browser.CommunitySelected];
                if (!ReferenceEquals(_dialogCard, card))
                {
                    _dialogCard = card;
                    _dialogCardLine = L.F("by {0}", card.Author) + " · " + ContentsOf(card);
                }
                (name, summary) = (card.Name, _dialogCardLine);
            }
        }
        else if (kind is DialogKind.AvatarApply or DialogKind.AvatarRemove)
        {
            // The avatar of the focused tile (the cursor cannot move while the question is open).
            if (browser.AvatarIndex >= 0 && browser.AvatarIndex < _avatars.Count)
            {
                AvatarTile avatar = _avatars[browser.AvatarIndex];
                if (!ReferenceEquals(_dialogAvatar, avatar)) { _dialogAvatar = avatar; _dialogAvatarLine = L.F("by {0}", avatar.Author); }
                (name, summary) = (avatar.Name, _dialogAvatarLine);
            }
        }
        else if (kind == DialogKind.AvatarDownload)
        {
            // The store avatar the question was opened on (the cursor cannot move while it is open).
            if (FocusedStoreAvatar(browser) is { } storeAvatar)
            {
                if (!ReferenceEquals(_dialogStoreAvatar, storeAvatar)) { _dialogStoreAvatar = storeAvatar; _dialogStoreAvatarLine = L.F("by {0}", storeAvatar.Author.Length > 0 ? storeAvatar.Author : L.T("unknown author")); }
                (name, summary) = (storeAvatar.Name, _dialogStoreAvatarLine);
            }
        }
        else if (kind is not (DialogKind.Restore or DialogKind.RestoreParts or DialogKind.Reapply or DialogKind.FirmwareReport or DialogKind.RestartShell or DialogKind.RestartShellBlocked or DialogKind.SoundVolume or DialogKind.ReportAsk or DialogKind.AppUpdate or DialogKind.AvatarReset or DialogKind.NoOriginal or DialogKind.News) && entry is not null)
            (name, summary) = (entry.Manifest.Name, SummaryOf(entry).Text);
        bool named = name is not null;

        int height = DialogPad + _screenHeading.LineHeight + 16;
        if (named) height += _label.LineHeight + 8 + _small.LineHeight + 16;
        height += body.Count * _body.LineHeight + 32;
        height += parts.Count * (DialogPartRow + DialogPartGap) + (parts.Count > 0 ? DialogGap : 0);
        height += (options.Count - parts.Count) * DialogRow + (options.Count - parts.Count - 1) * DialogGap + DialogPad;
        int x = (Theme.ScreenWidth - DialogWidth) / 2, y = (Theme.ScreenHeight - height) / 2 - 24;
        Paint.FillRoundedRect(s, x, y, DialogWidth, height, Theme.RadiusPanel, Ink.WithAlpha(244));
        Paint.StrokeRoundedRect(s, x, y, DialogWidth, height, Theme.RadiusPanel, 1, Theme.PanelStroke);

        int tx = x + DialogPad, ty = y + DialogPad;
        ClipLeft(_screenHeading, s, kind == DialogKind.CommunityDownload && browser.CommunityDialogUpdate ? L.T("Update this theme?") : DialogTitle(kind), tx, ty, White, bodyWidth);
        ty += _screenHeading.LineHeight + 16;
        if (named)
        {
            ClipLeft(_label, s, name!, tx, ty, White, bodyWidth);
            ty += _label.LineHeight + 8;
            ClipLeft(_small, s, summary!, tx, ty, Accent, bodyWidth);
            ty += _small.LineHeight + 16;
        }
        // Indexed, not foreach: the lines are an IReadOnlyList, whose enumerator would be allocated every frame.
        for (int i = 0; i < body.Count; i++)
        {
            DrawLeft(_body, s, body[i], tx, ty, Muted);
            ty += _body.LineHeight;
        }
        ty += 32;
        for (int i = 0; i < parts.Count; i++)
        {
            // A part: a check box and its name, on a lower row; X ticks it.
            bool focus = i == browser.DialogFocus, on = (browser.DialogTicked & parts[i]) != 0;
            Paint.FillRoundedRect(s, tx, ty, bodyWidth, DialogPartRow, Theme.RadiusKey, focus ? SysRowFocusFill : KeyFill);
            if (focus) Paint.FocusRing(s, tx, ty, bodyWidth, DialogPartRow, Theme.RadiusKey, Accent);
            int bx = tx + 20, by = ty + (DialogPartRow - DialogCheck) / 2;
            if (on)
            {
                Paint.FillRoundedRect(s, bx, by, DialogCheck, DialogCheck, 8, Accent);
                Paint.Line(s, bx + 7f, by + 15.5f, bx + 13f, by + 21.5f, 3.5f, PillInk);
                Paint.Line(s, bx + 13f, by + 21.5f, bx + 23.5f, by + 9f, 3.5f, PillInk);
            }
            else Paint.StrokeRoundedRect(s, bx, by, DialogCheck, DialogCheck, 8, 2, Muted);
            DrawLeft(_label, s, L.T(options[i]), bx + DialogCheck + 20, ty + (DialogPartRow - _label.LineHeight) / 2, on ? White : Muted);
            ty += DialogPartRow + DialogPartGap;
        }
        if (parts.Count > 0) ty += DialogGap;
        for (int i = parts.Count; i < options.Count; i++)
        {
            bool focus = i == browser.DialogFocus;
            bool cancel = i == options.Count - 1;
            bool destructive = kind is DialogKind.Restore or DialogKind.Remove or DialogKind.RestoreParts or DialogKind.AvatarRemove && i == parts.Count;
            // Apply theme or Restore defaults with nothing ticked does nothing, so it looks switched off.
            bool off = kind is DialogKind.ApplyParts or DialogKind.RestoreParts && !cancel && browser.DialogTicked == ThemePart.None;
            Paint.FillRoundedRect(s, tx, ty, bodyWidth, DialogRow, Theme.RadiusKey, focus && !off ? White : KeyFill);
            if (focus) Paint.FocusRing(s, tx, ty, bodyWidth, DialogRow, Theme.RadiusKey, Accent);
            Color ink = off ? Muted : focus ? PillInk : cancel ? Muted : destructive ? Theme.Danger : White;
            DrawMid(_label, s, L.T(options[i]), tx + bodyWidth / 2, ty + (DialogRow - _label.LineHeight) / 2, ink);
            ty += DialogRow + DialogGap;
        }
    }

    // ---- Badges -----------------------------------------------------------------------------------------------------

    /// <summary>A small status pill: a dark dot and a caption on a coloured capsule, 40 px high. Returns its width.</summary>
    private int Badge(Surface s, string text, int x, int y, Color fill)
    {
        int width = _small.MeasureText(text) + 52;
        Paint.Capsule(s, x, y, width, 40, fill);
        Paint.FillCircle(s, x + 20f, y + 20f, 6f, PillInk);
        DrawLeft(_small, s, text, x + 36, y + 4, PillInk);
        return width;
    }

    /// <summary>Whether the theme the console shows (<see cref="AppliedId"/>) is this pack.</summary>
    private bool IsApplied(ThemeLibraryEntry entry) => AppliedId is { Length: > 0 } id && id == entry.Manifest.Id;

    // ---- Header and footer ------------------------------------------------------------------------------------------

    /// <summary>Vertical centre of the header row: halfway between the top safe line and the rule.</summary>
    private const int HeaderCenterY = (Theme.SafeTop + Theme.HeaderRuleY) / 2;
    private const int TabHeight = 56, TabPadX = 20, TabGap = 8, TabGlyphGap = 16;
    private static readonly string[] TabNames = [L.N("Library"), L.N("Themes"), L.N("Avatars"), L.N("USB Import"), L.N("System")];
    // Where the tabs sit: even gaps, the group centred on the screen. Measured once, with the font that is wider (the
    // active tab's), so the tabs do not shift when the active one changes.
    private int[]? _tabX, _tabWidth;
    private int _tabsLeft, _tabsRight;

    private void LayoutTabs()
    {
        _tabX = new int[TabNames.Length];
        _tabWidth = new int[TabNames.Length];
        int total = TabGap * (TabNames.Length - 1);
        for (int i = 0; i < TabNames.Length; i++) total += _tabWidth[i] = _label.MeasureText(L.T(TabNames[i])) + 2 * TabPadX;
        int x = _tabsLeft = (Theme.ScreenWidth - total) / 2;
        for (int i = 0; i < TabNames.Length; i++) { _tabX[i] = x; x += _tabWidth[i] + TabGap; }
        _tabsRight = x - TabGap;
    }

    /// <summary>Where L1 begins and R1 ends beside the tabs, once drawn; for the tests.</summary>
    internal (int Left, int Right) TabBar => (_tabsLeft - TabGlyphGap - ButtonGlyph.Width(PadButton.L1, GlyphSize), _tabsRight + TabGlyphGap + ButtonGlyph.Width(PadButton.R1, GlyphSize));

    private void DrawHeader(Surface s, ThemeView view, ThemeView searchOrigin = ThemeView.Community)
    {
        // Original mark: an orbit with its own small moon, no platform branding asset. Its left edge is the safe margin.
        Paint.StrokeCircle(s, Theme.SafeX + 20.5f, HeaderCenterY, 20.5f, 2.5f, White);
        Paint.FillCircle(s, Theme.SafeX + 34.5f, HeaderCenterY - 15f, 6.5f, Accent);
        // The wordmark and the tab labels share one baseline.
        int baseline = HeaderCenterY - _label.LineHeight / 2 + Ascent(_label);
        const int wordX = Theme.SafeX + 57;
        DrawLeft(_heading, s, "prospero", wordX, baseline - Ascent(_heading), White);
        DrawLeft(_small, s, "T H E M E S", wordX + _heading.MeasureText("prospero") + 12, baseline - Ascent(_small), Muted);

        if (_tabX is null || _tabWidth is null) LayoutTabs();
        bool searching = view == ThemeView.Search;
        if (searching) view = searchOrigin;
        int active = view switch { ThemeView.Community => 1, ThemeView.Avatars => 2, ThemeView.Import => 3, ThemeView.System or ThemeView.StoreAddress => 4, _ => 0 };
        for (int i = 0; i < TabNames.Length; i++)
        {
            bool on = i == active;
            if (on) Paint.Capsule(s, _tabX![i], HeaderCenterY - TabHeight / 2, _tabWidth![i], TabHeight, White.WithAlpha(34));
            AtlasFont font = on ? _label : _body;
            DrawMid(font, s, L.T(TabNames[i]), _tabX![i] + _tabWidth![i] / 2, HeaderCenterY - font.LineHeight / 2, on ? White : Muted);
        }
        // L1 and R1 flank the tabs; on the keyboard the tabs do not switch, so the glyphs stay away.
        if (view is not ThemeView.StoreAddress && !searching)
        {
            int glyphTop = HeaderCenterY - GlyphSize / 2;
            ButtonGlyph.Draw(s, PadButton.L1, _tabsLeft - TabGlyphGap - ButtonGlyph.Width(PadButton.L1, GlyphSize), glyphTop, GlyphSize, Ink, Muted, _small);
            ButtonGlyph.Draw(s, PadButton.R1, _tabsRight + TabGlyphGap, glyphTop, GlyphSize, Ink, Muted, _small);
        }
        Paint.FillRect(s, Theme.SafeX, Theme.HeaderRuleY, Theme.ContentWidth, 1, White.WithAlpha(36));
    }

    /// <summary>
    /// The busy indicator at the right safe edge: eight dots on a ring, brightest at a head that goes round once a
    /// second. The phase is the fraction of <paramref name="seconds"/>, so the same time always draws the same frame.
    /// </summary>
    private void DrawBusySpinner(Surface s, double seconds, bool dimmed)
    {
        const int dots = 8;
        const float ring = 13f, radius = 3f;
        float cx = Theme.ContentRight - 16f, cy = HeaderCenterY;
        double phase = seconds - Math.Floor(seconds);
        for (int i = 0; i < dots; i++)
        {
            double behind = ((phase - (double)i / dots) % 1.0 + 1.0) % 1.0;   // 0 at the head, up to 1 just before it
            double strength = 0.2 + 0.8 * Math.Pow(1.0 - behind, 2.0);
            double angle = i * (2 * Math.PI / dots) - Math.PI / 2;
            byte alpha = (byte)(255 * strength * (dimmed ? 0.4 : 1.0));
            Paint.FillCircle(s, cx + (float)Math.Cos(angle) * ring, cy + (float)Math.Sin(angle) * ring, radius, Accent.WithAlpha(alpha));
        }
    }

    private static readonly HintItem[] DialogHintItems =
        [new(PadButton.DPad, L.N("Select")), new(PadButton.Cross, L.N("OK")), new(PadButton.Circle, L.N("Cancel"))];

    /// <summary>The hints while a dialog is open.</summary>
    private HintItem[] DialogHints(ThemeBrowser browser) => DialogHintItems;

    /// <summary>Width of one hint (glyph, gap, label) as <see cref="Hint"/> draws it, without the gap after it.</summary>
    private int HintWidth(HintItem hint) => ButtonGlyph.Width(hint.Button, GlyphSize) + GlyphGap + _small.MeasureText(L.T(hint.Label));

    /// <summary>The width of the footer bar for <paramref name="hints"/> (what <see cref="HintBar"/> takes); for the tests.</summary>
    internal int HintBarWidth(ReadOnlySpan<HintItem> hints)
    {
        int total = -HintGap;
        foreach (HintItem hint in hints) total += HintWidth(hint) + HintGap;
        return total;
    }

    /// <summary>
    /// Draws a row of hints that ends at <paramref name="right"/> (the console's own style: the bar sits at the safe
    /// edge). <paramref name="y"/> is the label text line, as for <see cref="Hint"/>.
    /// </summary>
    private void HintBar(Surface s, ReadOnlySpan<HintItem> hints, int right, int y)
    {
        int total = -HintGap;
        foreach (HintItem hint in hints) total += HintWidth(hint) + HintGap;
        int x = right - total;
        _hintBarLeft = x;
        foreach (HintItem hint in hints) x = Hint(s, hint.Button, L.T(hint.Label), x, y);
    }

    /// <summary>
    /// The footer: the hints of the open dialog or of the current view (each view's own <c>...Hints</c> method) as a
    /// bar at the right safe edge. The tabs are not listed: the header shows L1 and R1.
    /// </summary>
    private void DrawFooter(Surface s, ThemeBrowser browser)
    {
        HintItem[] hints = browser.Dialog != DialogKind.None ? DialogHints(browser) : browser.View switch
        {
            ThemeView.Library => LibraryHints(browser),
            ThemeView.Detail => DetailHints(browser),
            ThemeView.Community => CommunityHints(browser),
            ThemeView.Avatars => AvatarStoreHints(browser),
            ThemeView.Import => ImportHints(browser),
            ThemeView.StoreAddress or ThemeView.Search => StoreAddressHints(browser),
            _ => SystemHints(browser),
        };
        HintBar(s, hints, Theme.ContentRight, Theme.FooterY + (Theme.FooterHeight - _small.LineHeight) / 2);
    }
}
