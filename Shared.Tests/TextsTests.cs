using System.Text.RegularExpressions;
using ProsperoThemes.App.Library;
using ProsperoThemes.App.Ui;
using SharpProspero.Platform;
using Xunit;

namespace ProsperoThemes.Shared.Tests;

/// <summary>
/// The language files (ThemeApp/sce_sys/prospero-themes/lang) against the source: every text the app marks with
/// <c>L.T</c>, <c>L.F</c>, <c>L.P</c> or <c>L.N</c> has a translation in every language, and nothing else is in the files.
/// None of these switch the language, which the whole test run shares; <see cref="TextsOnScreenTests"/> does that alone.
/// </summary>
public partial class TextsTests
{
    public static TheoryData<string> Codes => new(L.Languages.Select(l => l.Code).Where(c => c != L.English));

    internal static string? File(string code) =>
        System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "lang", code + ".json"));

    internal static Dictionary<string, string> Texts(string code)
    {
        Dictionary<string, string> texts = L.Parse(File(code));
        Assert.NotEmpty(texts);
        return texts;
    }

    private static readonly string[] Atlases = ["inter-22", "inter-28", "inter-28-semibold", "inter-36", "inter-48", "inter-76"];

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_language_has_exactly_the_texts_of_the_source(string code)
    {
        HashSet<string> used = SourceTexts.Keys();
        Dictionary<string, string> texts = Texts(code);
        Assert.True(used.Count > 500);
        Assert.Empty(used.Where(key => !texts.ContainsKey(key)));      // without a translation
        Assert.Empty(texts.Keys.Where(key => !used.Contains(key)));    // no longer in the source
    }

    /// <summary>Texts reach L.T through a table or a variable in a few places; a new one must be marked with L.N where it is written.</summary>
    [Fact]
    public void Only_known_places_translate_a_text_that_is_not_written_there()
    {
        string[] known =
        [
            "Program.cs: step", "Program.cs: busyText", "Program.cs: ThemeHelperClient.Shown(ex.Message)", "ThemeHelperClient.cs: text",
            "ThemeApplier.cs: ThemeParts.Label(p)", "CommunityList.cs: List[index].Key",
            "ThemeRenderer.Chrome.cs: options[i]", "ThemeRenderer.Chrome.cs: TabNames[i]", "ThemeRenderer.Chrome.cs: hint.Label",
            "ThemeRenderer.Preview.cs: tiles[focus].Name", "ThemeRenderer.Preview.cs: model.Controls[focus].Name",
            "ThemeRenderer.System.cs: ImportSteps[i]", "ThemeRenderer.System.cs: SystemLabels[i]", "ThemeRenderer.System.cs: SystemDescriptions[i]",
            "ThemeRenderer.System.cs: SystemDescriptions[(int)SystemRow.FirmwareReport]", "ThemeRenderer.System.cs: key.Label",
        ];
        Assert.Empty(SourceTexts.Variables().Except(known));
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void A_translation_has_the_places_of_the_English_text(string code)
    {
        foreach (var (key, text) in Texts(code))
        {
            string english = SourceTexts.English(key);
            Assert.Equal(Places(english), Places(text));
            _ = string.Format(text, 1, 2, 3);   // no lone brace
            // Spaces at the ends are added by the code; a text only has them where the English one has.
            Assert.Equal(english.Length - english.TrimEnd().Length, text.Length - text.TrimEnd().Length);
            Assert.Equal(text.TrimStart(), text);
        }
    }

    private static string[] Places(string text) => PlacePattern().Matches(text).Select(m => m.Value).Distinct().Order().ToArray();

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_character_is_in_every_font(string code)
    {
        foreach (string atlas in Atlases)
        {
            var font = new AtlasFont(System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "renderer", atlas + ".p5font")));
            Assert.Empty(Texts(code).Values.SelectMany(t => t).Distinct().Where(c => !font.HasGlyph(c)));
            Assert.Empty(L.Languages.SelectMany(l => l.Name).Where(c => !font.HasGlyph(c)));
        }
    }

    [Fact]
    public void French_signs_stay_with_their_word()
    {
        // A no-break space before ? ! : ; » and after «, so a line never begins with the sign.
        foreach (string text in Texts("fr").Values)
        {
            Assert.DoesNotContain("« ", text);
            Assert.DoesNotMatch(" [?!:;»]", text);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[\"a\"]")]
    [InlineData("\"a\"")]
    public void A_missing_or_broken_file_has_no_texts(string? json) => Assert.Empty(L.Parse(json));

    [Fact]
    public void An_entry_that_is_no_text_is_left_out() =>
        Assert.Equal(["a"], L.Parse("{\"a\":\"b\",\"c\":1,\"d\":\"\",\"e\":{\"f\":\"g\"}}").Keys);

    [Theory]
    [InlineData(SystemLanguage.German, "de")]
    [InlineData(SystemLanguage.Spanish, "es")]
    [InlineData(SystemLanguage.SpanishLatinAmerica, "es")]
    [InlineData(SystemLanguage.French, "fr")]
    [InlineData(SystemLanguage.FrenchCanada, "fr")]
    [InlineData(SystemLanguage.PortugueseBrazil, "pt-BR")]
    [InlineData(SystemLanguage.PortuguesePortugal, "pt-BR")]
    [InlineData(SystemLanguage.EnglishUS, "en")]
    [InlineData(SystemLanguage.Japanese, "en")]
    [InlineData((SystemLanguage)999, "en")]
    public void The_console_language_picks_the_file(SystemLanguage language, string code) => Assert.Equal(code, L.CodeOf(language));

    // ---- the setting ----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_setting_goes_round_through_automatic_and_every_language()
    {
        string language = "";
        var seen = new List<string>();
        for (int i = 0; i <= L.Languages.Length; i++) seen.Add(language = AppSettings.StepLanguage(language, 1));
        Assert.Equal(["en", "de", "es", "fr", "pt-BR", ""], seen);
        Assert.Equal("pt-BR", AppSettings.StepLanguage("", -1));
        Assert.Equal("", AppSettings.StepLanguage("en", -1));
    }

    [Fact]
    public void The_setting_is_kept_and_automatic_is_not_written()
    {
        AppSettings settings = AppSettings.Parse(null, () => "id");
        Assert.Equal("", settings.Language);
        Assert.DoesNotContain("language", settings.Serialize());
        string json = (settings with { Language = "pt-BR" }).Serialize();
        Assert.Contains("\"language\"", json);
        Assert.Equal("pt-BR", AppSettings.Parse(json, () => "id").Language);
        Assert.Equal("", AppSettings.Parse(json.Replace("pt-BR", "xx"), () => "id").Language);   // of a later version, or a typo
    }

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex PlacePattern();
}

/// <summary>
/// Reads the texts the app marks for translation out of its source: the strings in the first argument of L.T, L.F and L.N and in the
/// two texts of L.P, put together from literals and constants. A simple scan, enough for how the source writes them.
/// </summary>
internal static partial class SourceTexts
{
    private sealed record Source(string Name, string Text);

    private static readonly Lazy<(HashSet<string> Keys, HashSet<string> Variables)> Scanned = new(Scan);

    public static HashSet<string> Keys() => Scanned.Value.Keys;

    /// <summary>"file: argument" of every L.T, L.F and L.N whose argument has no text in it.</summary>
    public static HashSet<string> Variables() => Scanned.Value.Variables;

    /// <summary>The English text of a key: the key itself, but for the categories.</summary>
    public static string English(string key) =>
        key.StartsWith("category:", StringComparison.Ordinal) ? CommunityCategories.List.Single(c => c.Key == key).Label : key;

    private static (HashSet<string>, HashSet<string>) Scan()
    {
        string folder = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(folder, "ThemeApp", "Ui")))
            folder = Path.GetDirectoryName(folder) ?? throw new DirectoryNotFoundException("The app's source is not above the tests.");
        folder = Path.Combine(folder, "ThemeApp");
        List<Source> sources = new[] { Path.Combine(folder, "Program.cs") }
            .Concat(Directory.GetFiles(Path.Combine(folder, "Ui"), "*.cs")).Concat(Directory.GetFiles(Path.Combine(folder, "Library"), "*.cs"))
            .Select(path => new Source(Path.GetFileName(path), LineComment().Replace(File.ReadAllText(path), ""))).ToList();

        var constants = new Dictionary<string, string>(StringComparer.Ordinal);
        // Twice, since a constant may be put together from one that is written further down.
        for (int pass = 0; pass < 2; pass++)
            foreach (Source source in sources)
                foreach (Match declaration in Constants().Matches(source.Text))
                    foreach (string one in Split(declaration.Groups[1].Value + ";", 0, out _))
                        if (one.IndexOf('=') is > 0 and var at && Strings(one[(at + 1)..], constants) is [var value]) constants[one[..at].Trim()] = value;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var variables = new HashSet<string>(StringComparer.Ordinal);
        foreach (Source source in sources)
            foreach (Match call in Calls().Matches(source.Text))
            {
                List<string> arguments = Split(source.Text, call.Index + call.Length, out _);
                foreach (string argument in call.Groups[1].Value == "P" ? arguments.Skip(1).Take(2) : arguments.Take(1))
                {
                    List<string> texts = Strings(argument, constants);
                    if (texts.Count == 0) variables.Add(source.Name + ": " + argument.Trim());
                    keys.UnionWith(texts);
                }
            }
        // Named by a constant: the steps of a job (WorkProgress compares and then translates them); and the store's categories.
        keys.UnionWith(constants.Where(c => StepName().IsMatch(c.Key)).Select(c => c.Value));
        keys.UnionWith(CommunityCategories.List.Select(c => c.Key));
        return (keys, variables);
    }

    // The comma-separated parts of text from start to the bracket (or semicolon) that closes them.
    private static List<string> Split(string text, int start, out int end)
    {
        var parts = new List<string>();
        int depth = 0, from = start;
        bool inside = false;
        for (end = start; end < text.Length; end++)
        {
            char c = text[end];
            if (inside) { if (c == '\\') end++; else if (c == '"') inside = false; }
            else if (c == '"') inside = true;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}' or ';' && depth-- == 0) break;
            else if (c == ',' && depth == 0) { parts.Add(text[from..end]); from = end + 1; }
        }
        parts.Add(text[from..end]);
        return parts;
    }

    // Every text in an expression: literals and constants, joined where a + stands between them.
    private static List<string> Strings(string expression, Dictionary<string, string> constants)
    {
        var texts = new List<string>();
        string? current = null;
        bool plus = false;
        foreach (Match token in Tokens().Matches(expression))
        {
            string? value = token.Value[0] == '"' ? Regex.Unescape(token.Value[1..^1]) : constants.GetValueOrDefault(token.Value);
            if (value is not null) { if (plus) current += value; else { if (current is not null) texts.Add(current); current = value; } plus = false; }
            else if (token.Value == "+" && current is not null) plus = true;
            else { if (current is not null) texts.Add(current); current = null; plus = false; }
        }
        if (current is not null) texts.Add(current);
        return texts;
    }

    [GeneratedRegex(@"(?m)^\s*//.*$")]
    private static partial Regex LineComment();
    [GeneratedRegex(@"\bconst string ([^;]*(?:""(?:[^""\\]|\\.)*""[^;""]*)*);")]
    private static partial Regex Constants();
    [GeneratedRegex(@"(?<![\w.])L\.([TFNP])\(")]
    private static partial Regex Calls();
    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""|[A-Za-z_]\w*(?:\.\w+)*|\S")]
    private static partial Regex Tokens();
    [GeneratedRegex("^Step[A-Z][a-z]+$")]
    private static partial Regex StepName();
}
