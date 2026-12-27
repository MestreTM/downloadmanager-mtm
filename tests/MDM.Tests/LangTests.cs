using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mdm.Core;

namespace Mdm.Tests;

public sealed partial class LangTests
{
    private static readonly string Root = FindRoot();
    private static string FindRoot([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    public static TheoryData<string> Translated => new(Lang.All.Select(l => l.Code).Where(c => c != Lang.Source));

    /// <summary>Todos os textos marcados com T, F ou N no código e com l:T no XAML.</summary>
    private static readonly Lazy<HashSet<string>> InCode = new(() =>
    {
        var found = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.*", SearchOption.AllDirectories))
        {
            if (file.Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin") || file.EndsWith("Lang.cs")) continue;
            if (file.EndsWith(".cs")) foreach (Match m in CodeText().Matches(File.ReadAllText(file))) found.Add(JsonSerializer.Deserialize<string>('"' + m.Groups[1].Value + '"')!);
            if (file.EndsWith(".xaml")) foreach (Match m in XamlText().Matches(File.ReadAllText(file))) found.Add(Regex.Replace(WebUtility.HtmlDecode(m.Groups[1].Value), @"\\(.)", "$1"));
        }
        return found;
    });

    private static string Marks(string text) => string.Join(' ', Mark().Matches(text).Select(m => m.Value).Order());

    [Theory, MemberData(nameof(Translated))]
    public void TudoTraduzidoESemSobras(string code)
    {
        var texts = Lang.Load(code);
        Assert.True(InCode.Value.Count > 500);
        Assert.Empty(InCode.Value.Except(texts.Keys));
        Assert.Empty(texts.Keys.Except(InCode.Value));
        foreach (var (source, text) in texts)
        {
            Assert.False(string.IsNullOrWhiteSpace(text), source);
            Assert.True(Marks(source) == Marks(text), source + " → " + text); // {0}, quebras, negrito, tecla de atalho e filtros
            _ = string.Format(text.Contains("|*.") ? "" : text, 1, 2, 3);
        }
    }

    [Theory]
    [InlineData("pt-BR", "pt-BR"), InlineData("pt-PT", "pt-BR"), InlineData("en-GB", "en"), InlineData("es-MX", "es"), InlineData("fr-CA", "fr")]
    [InlineData("de-AT", "de"), InlineData("it-CH", "it"), InlineData("ru-RU", "ru"), InlineData("ja-JP", "ja"), InlineData("ko-KR", "ko")]
    [InlineData("zh-CN", "zh-Hans"), InlineData("zh-TW", "zh-Hans"), InlineData("nl-NL", "en"), InlineData("fil-PH", "en"), InlineData("", "en")]
    public void SegueOIdiomaDoWindows(string windows, string expected) => Assert.Equal(expected, Lang.Detect(CultureInfo.GetCultureInfo(windows)));

    [Fact]
    public void EscolhaDoUsuarioValeMaisQueOWindows()
    {
        foreach (var (code, _) in Lang.All) Assert.Equal(code, Lang.Resolve(code));
        var automatic = Lang.Resolve(Lang.Auto);
        Assert.Contains(Lang.All, l => l.Code == automatic);
        Assert.Equal(automatic, Lang.Resolve("xx"));
        Assert.Equal(automatic, Lang.Resolve(null));
    }

    [Fact]
    public void ExtensaoTemOsMesmosTextosEmTodosOsIdiomas()
    {
        var folder = Path.Combine(Root, "extension");
        Dictionary<string, string> Read(string locale) => JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "_locales", locale, "messages.json")))
            .RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("message").GetString()!);
        var source = Read("pt_BR");
        var used = Regex.Matches(string.Concat(new[] { "background.js", "content.js", "popup.js", "popup.html", "manifest.json" }.Select(f => File.ReadAllText(Path.Combine(folder, f)))),
            @"\bt\('(\w+)'|data-text=""(\w+)""|__MSG_(\w+)__").Select(m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).ToHashSet();
        Assert.Empty(used.Except(source.Keys));
        string[] locales = ["en", "es", "fr", "de", "it", "ru", "zh_CN", "zh_TW", "ja", "ko", "pt_PT"];
        foreach (var locale in locales)
        {
            var texts = Read(locale);
            Assert.Equal(source.Keys.Order(), texts.Keys.Order());
            foreach (var (key, text) in texts) Assert.True(text.Length > 0 && source[key].Contains("$1") == text.Contains("$1"), locale + " " + key);
            Assert.True(texts["description"].Length <= 132, locale); // limite do Chrome
        }
        Assert.Equal(locales.Length + 1, Directory.GetDirectories(Path.Combine(folder, "_locales")).Length);
    }

    [Fact]
    public void NovidadesSaemNoIdiomaCerto()
    {
        const string both = "## Novidades\n\n- Um\n\n## What's new\n\n- One";
        Assert.Equal("Novidades\n\n•  Um", Updater.PlainNotes(Updater.LocalNotes(both, false)));
        Assert.Equal("What's new\n\n•  One", Updater.PlainNotes(Updater.LocalNotes(both, true)));
        Assert.Equal("- Um", Updater.LocalNotes("- Um", true));
        Assert.Contains("\n## What's new", File.ReadAllText(Path.Combine(Root, "docs", "novidades.md")).Replace("\r", ""));
    }

    [GeneratedRegex(@"\b[TFN]\(""((?:[^""\\]|\\.)*)""")] private static partial Regex CodeText();
    [GeneratedRegex(@"\{l:T '((?:[^'\\]|\\.)*)'\}")] private static partial Regex XamlText();
    [GeneratedRegex(@"\{\d[^}]*\}|\n|\*\*|_|\*\.[*\w]+")] private static partial Regex Mark();
}
