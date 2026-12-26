using System;
using System.Collections.Generic;
using System.Globalization;
using SharpProspero.Platform;
using SharpProspero.Storage;

namespace ProsperoThemes.App.Library;

/// <summary>
/// The texts of the app in the language it shows. The English text in the source is the key: <see cref="T(string)"/> looks it up in
/// the active language's file (<c>sce_sys/prospero-themes/lang/&lt;code&gt;.json</c>, one object of English to translated texts) and
/// gives the English text back when there is none. With English active nothing is looked up and nothing is allocated.
/// </summary>
/// <remarks>
/// Texts that are kept (static tables, a job's name) stay English and go through T where they are drawn; <see cref="N"/> marks
/// them for the test that compares the files with the source. Texts that are stored, compared or sent stay English too.
/// </remarks>
public static class L
{
    /// <summary>The languages of the setting after "Automatic": the code of the file and the name in the language itself.</summary>
    public static readonly (string Code, string Name)[] Languages =
        [("en", "English"), ("de", "Deutsch"), ("es", "Español"), ("fr", "Français"), ("pt-BR", "Português")];

    public const string English = "en";

    // Replaced as a whole, since workers translate while the frame thread may switch. Null is English.
    private sealed record Table(string Code, Dictionary<string, string> Texts);
    private static volatile Table? _table;

    /// <summary>Counts the switches, so whoever keeps translated text knows when to make it again.</summary>
    public static int Version { get; private set; }

    /// <summary>The code of the active language ("en" when a language's file could not be read).</summary>
    public static string Code => _table?.Code ?? English;

    /// <summary>
    /// Makes <paramref name="code"/> the active language. <paramref name="read"/> gives the text of its file; a missing or broken
    /// file means English.
    /// </summary>
    public static void Use(string code, Func<string, string?> read)
    {
        Table? table = null;
        if (code != English)
        {
            try { if (Parse(read(code)) is { Count: > 0 } texts) table = new Table(code, texts); }
            catch { /* English then */ }
        }
        _table = table;
        Version++;
    }

    /// <summary>The texts of a language file; empty when it is missing or no JSON object. Entries that are no text are left out.</summary>
    public static Dictionary<string, string> Parse(string? json)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json) || !JsonValue.TryParse(json, out JsonValue root) || root.Type != JsonType.Object) return texts;
        foreach (string key in root.Keys)
            if (root.GetString(key) is { Length: > 0 } text) texts[key] = text;
        return texts;
    }

    /// <summary>The language for the console's own; English for one the app does not speak.</summary>
    public static string CodeOf(SystemLanguage language) => language switch
    {
        SystemLanguage.German => "de",
        SystemLanguage.Spanish or SystemLanguage.SpanishLatinAmerica => "es",
        SystemLanguage.French or SystemLanguage.FrenchCanada => "fr",
        SystemLanguage.PortugueseBrazil or SystemLanguage.PortuguesePortugal => "pt-BR",
        _ => English,
    };

    /// <summary>The index of a code in <see cref="Languages"/>, or -1 (which the setting reads as "Automatic").</summary>
    public static int IndexOf(string code)
    {
        for (int i = 0; i < Languages.Length; i++)
            if (Languages[i].Code == code) return i;
        return -1;
    }

    /// <summary>The English text in the active language.</summary>
    public static string T(string english) => _table is { } table && table.Texts.TryGetValue(english, out string? text) ? text : english;

    /// <summary>The text of a key that is not the English text itself, for a word that needs two translations.</summary>
    public static string T(string key, string english) => _table is { } table && table.Texts.TryGetValue(key, out string? text) ? text : english;

    /// <summary>Marks an English text that is translated later, where it is shown. Gives it back unchanged.</summary>
    public static string N(string english) => english;

    /// <summary>A text with values: the format is translated, and its numbered places may stand in another order there.</summary>
    public static string F(string english, params object?[] values)
    {
        string format = T(english);
        if (!ReferenceEquals(format, english))
        {
            try { return string.Format(CultureInfo.InvariantCulture, format, values); }
            catch (FormatException) { /* a broken translation: English */ }
        }
        return string.Format(CultureInfo.InvariantCulture, english, values);
    }

    /// <summary>A text with a count ({0}): <paramref name="one"/> for a single thing, else <paramref name="many"/>. French counts none as one.</summary>
    public static string P(int count, string one, string many) => F(count == 1 || count == 0 && Code == "fr" ? one : many, count);

    /// <summary>"a, b and c".</summary>
    public static string List(IReadOnlyList<string> items)
    {
        if (items.Count <= 1) return items.Count == 0 ? "" : items[0];
        string text = items[0];
        for (int i = 1; i < items.Count - 1; i++) text += ", " + items[i];
        // Spanish "y" is "e" before an i.
        return Code == "es" && items[^1].StartsWith('i') ? text + " e " + items[^1] : L.F("{0} and {1}", text, items[^1]);
    }
}
