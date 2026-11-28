using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Compress.Core;

/// <summary>
/// App languages. English text is the key: <c>L.T("Cut video")</c> returns the translation from
/// <c>Lang/&lt;code&gt;.json</c> (embedded), or the English text when there is none.
/// XAML stays in English; <see cref="Apply"/> translates the static texts of a loaded element tree once.
/// The language is chosen at start (setting, else the Windows language), so switching needs a restart.
/// </summary>
public static class L
{
    public sealed record Language(string Code, string Name);

    /// <summary>Languages offered in the settings, by their own name.</summary>
    public static IReadOnlyList<Language> Languages { get; } =
    [
        new("en", "English"),
        new("de", "Deutsch"),
        new("ru", "Русский"),
        new("uk", "Українська"),
        new("es", "Español"),
        new("fr", "Français"),
        new("pt", "Português (Brasil)"),
        new("tr", "Türkçe"),
    ];

    static Dictionary<string, string> _strings = new();

    public static string Code { get; private set; } = "en";

    /// <summary>The setting's language, or the Windows display language when it is one of ours, else English.</summary>
    public static string Resolve(string? setting)
    {
        if (setting is { Length: > 0 } && Languages.Any(l => l.Code == setting)) return setting;
        string windows = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return Languages.Any(l => l.Code == windows) ? windows : "en";
    }

    public static void Load(string? setting)
    {
        Code = Resolve(setting);
        _strings = Code == "en" ? new() : ReadTable(Code) ?? new();
    }

    static Dictionary<string, string>? ReadTable(string code)
    {
        try
        {
            using var stream = typeof(L).Assembly.GetManifestResourceStream($"lang/{code}.json");
            return stream is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        }
        catch
        {
            return null; // a broken table must never stop the app; English is always there
        }
    }

    /// <summary>Translation into another language than the current one (for the language picker).</summary>
    public static string TranslateTo(string code, string english) =>
        (code == "en" ? null : ReadTable(code))?.TryGetValue(english, out var t) == true && t.Length > 0 ? t : english;

    /// <summary>Translation of an English UI text.</summary>
    public static string T(string english) =>
        _strings.TryGetValue(english, out var t) && t.Length > 0 ? t : english;

    /// <summary>Translation of an English format string ("{0} files"), then formatted.</summary>
    public static string F(string english, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(english), args);

    /// <summary>
    /// Count with the right word form. English has one and many; Russian and Ukrainian also have a "few" form
    /// (2–4, 22–24…), written in the translation of the plural text as "few form|many form".
    /// </summary>
    public static string Plural(long n, string one, string many)
    {
        long mod10 = n % 10, mod100 = n % 100;
        bool few = mod10 is >= 2 and <= 4 && mod100 is < 12 or > 14;
        bool slavic = Code is "ru" or "uk";
        if (!slavic) return F(n == 1 ? one : many, n);
        bool singular = mod10 == 1 && mod100 != 11;
        if (singular) return F(one, n);
        var forms = T(many).Split('|');
        string form = few || forms.Length < 2 ? forms[0] : forms[1];
        return string.Format(CultureInfo.CurrentCulture, form, n);
    }

    // ---------------------------------------------------------------- XAML trees

    /// <summary>Translates the fixed texts of an element tree (text blocks, button captions, tool tips) right after it was loaded.</summary>
    public static void Apply(DependencyObject root)
    {
        if (Code == "en") return;
        Walk(root, new HashSet<DependencyObject>());
    }

    static void Walk(DependencyObject node, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(node)) return;
        switch (node)
        {
            case TextBox: return; // user input
            case TextBlock tb when tb.Text.Length > 0 && !IsIcon(tb.Text):
                tb.Text = T(tb.Text);
                break;
            case HeaderedContentControl { Header: string header }:
                ((HeaderedContentControl)node).Header = T(header);
                break;
        }
        if (node is ContentControl { Content: string content } cc && !IsIcon(content)) cc.Content = T(content);
        if (node is FrameworkElement { ToolTip: string tip } fe) fe.ToolTip = T(tip);
        if (node is Window { Title: { Length: > 0 } title } w) w.Title = T(title);

        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            Walk(child, seen);
        if (node is System.Windows.Controls.Primitives.Popup { Child: { } popupChild }) Walk(popupChild, seen);
        if (node is FrameworkElement { ToolTip: DependencyObject tipTree }) Walk(tipTree, seen);
    }

    /// <summary>Icon-font glyphs (private use area) and plain symbols are not words.</summary>
    static bool IsIcon(string text) => text.All(c => (c >= 0xE000 && c <= 0xF8FF) || char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c) || char.IsDigit(c));
}
