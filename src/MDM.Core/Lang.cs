using System.Globalization;
using System.Text.Json;

namespace Mdm.Core;

/// <summary>
/// Idiomas do programa. O texto em português escrito no código é a própria chave; Idiomas/xx.json traz as traduções.
/// Um idioma novo precisa só do arquivo e de uma linha em All.
/// </summary>
public static class Lang
{
    public const string Auto = "auto", Source = "pt-BR", Fallback = "en";

    public static readonly (string Code, string Name)[] All =
    [
        (Source, "Português (Brasil)"), ("en", "English"), ("es", "Español"), ("fr", "Français"), ("de", "Deutsch"),
        ("it", "Italiano"), ("ru", "Русский"), ("zh-Hans", "简体中文"), ("ja", "日本語"), ("ko", "한국어"),
    ];

    public static string Current { get; private set; } = Source;
    internal static Dictionary<string, string> Texts { get; private set; } = [];

    // Guardado antes de Use() trocar o idioma do processo.
    private static readonly CultureInfo Windows = CultureInfo.CurrentUICulture;

    /// <summary>O idioma do programa mais próximo do idioma do Windows. "pt-PT" usa o português; o que não existe aqui usa inglês.</summary>
    public static string Detect(CultureInfo system)
    {
        for (var c = system; c.Name.Length > 0; c = c.Parent)
            foreach (var (code, _) in All)
                if (code.Equals(c.Name, StringComparison.OrdinalIgnoreCase) || code.Split('-')[0].Equals(c.Name, StringComparison.OrdinalIgnoreCase)) return code;
        return Fallback;
    }

    public static string Resolve(string? setting) => All.Any(l => l.Code == setting) ? setting! : Detect(Windows);

    /// <summary>Idioma pedido aos sites, como um navegador faria.</summary>
    internal static string AcceptLanguage => Current switch { "en" => "en-US,en;q=0.9", Source => "pt-BR,pt;q=0.9,en;q=0.8", "zh-Hans" => "zh-CN,zh;q=0.9,en;q=0.8", var c => $"{c},en;q=0.8" };

    /// <summary>Aplica a escolha do usuário. Vale para as janelas abertas daqui em diante.</summary>
    public static void Use(string? setting)
    {
        Current = Resolve(setting);
        Texts = Load(Current);
        // Os textos do próprio .NET (menu Copiar/Colar, erros do sistema) acompanham. Datas e números seguem a região do Windows.
        CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo(Current);
    }

    internal static Dictionary<string, string> Load(string code)
    {
        if (code == Source) return [];
        using var stream = typeof(Lang).Assembly.GetManifestResourceStream($"Idiomas.{code}.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }
}

/// <summary>Atalhos de tradução, disponíveis em todo o código.</summary>
public static class Tr
{
    public static string T(string text) => Lang.Texts.GetValueOrDefault(text, text);
    public static string F(string text, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(text), args);
    /// <summary>Marca um texto que é guardado em português e traduzido só ao mostrar.</summary>
    public static string N(string text) => text;
}
