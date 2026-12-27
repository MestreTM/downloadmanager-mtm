namespace Mdm.Core;

/// <summary>
/// Um tema é definido por poucas cores; as demais (bordas, seleção, avisos, ícones) são derivadas delas.
/// As cores de texto são ajustadas até ficarem legíveis sobre todos os fundos em que aparecem.
/// </summary>
public sealed record Theme(string Key, string Name, bool Dark, uint Bg, uint Panel, uint Line, uint Text, uint Muted, uint Accent)
{
    public Dictionary<string, uint> Palette(uint? accent = null)
    {
        uint black = 0x000000, white = 0xFFFFFF;
        var main = Themes.Readable(accent ?? Accent, Dark, 4.5, Panel, Bg);
        var selected = Themes.Mix(Panel, main, Dark ? .30 : .20);
        var footer = Themes.Mix(Bg, Text, .04);
        // Num fundo colorido escuro o texto é branco; num claro, preto.
        var onAccent = Themes.Contrast(white, main) >= 4.5 ? white : Themes.Mix(black, main, .08);
        uint[] surfaces = [Panel, Bg, footer, selected];
        uint Ink(uint light, uint dark, double min = 4.5) => Themes.Readable(Dark ? dark : light, Dark, min, surfaces);
        uint Icon(uint light, uint dark) => Themes.Readable(Dark ? dark : light, Dark, 3, Panel, selected);
        uint warnBg = Themes.Mix(Panel, 0xF0A020, Dark ? .16 : .13);

        return new()
        {
            ["Bg"] = Bg, ["Panel"] = Panel, ["Line"] = Line, ["Text"] = Text, ["Muted"] = Ink(Muted, Muted),
            ["Accent"] = main, ["OnAccent"] = onAccent, ["AccentHover"] = Themes.Mix(main, onAccent == white ? black : white, .16),
            ["Hover"] = Themes.Mix(Panel, main, Dark ? .16 : .10), ["Selected"] = selected, ["RowHover"] = Themes.Mix(Panel, main, Dark ? .10 : .06),
            ["HoverBorder"] = Themes.Mix(Panel, main, Dark ? .45 : .32),
            ["Control"] = Dark ? Themes.Mix(Panel, Text, .05) : Panel, ["ControlBorder"] = Themes.Mix(Line, Muted, Dark ? .35 : .20),
            ["Soft"] = Themes.Mix(Panel, Bg, .6), ["Strip"] = footer, ["RowLine"] = Themes.Mix(Panel, Line, .4), ["Track"] = Themes.Mix(Panel, Line, .65),
            ["Bar"] = Themes.Mix(main, white, Dark ? 0 : .16), ["BarHead"] = Themes.Mix(main, Dark ? white : black, .35), ["BarSoft"] = Themes.Mix(Panel, main, Dark ? .52 : .45),
            ["Thumb"] = Themes.Mix(Panel, Text, .28), ["ThumbHover"] = Themes.Mix(Panel, Text, .45),
            ["Good"] = Ink(0x1B7F3B, 0x63C985), ["Bad"] = Ink(0xB3261E, 0xFF8A80), ["Warn"] = Themes.Readable(Dark ? 0xF0B45Au : 0x8A5300u, Dark, 4.5, Panel, Bg, warnBg),
            ["GoodBg"] = Themes.Mix(Panel, 0x2FA85A, Dark ? .18 : .14), ["WarnBg"] = warnBg, ["WarnLine"] = Themes.Mix(Panel, 0xF0A020, .38),
            ["IconGreen"] = Icon(0x1B7F3B, 0x5CC480), ["IconBlue"] = accent is null && Key == "claro" ? 0x1766C9 : main, ["IconOrange"] = Icon(0xC26A00, 0xF0A04B), ["IconRed"] = Icon(0xB3261E, 0xF07A70),
            ["IconGray"] = Icon(0x5C6675, 0xA5AEBB), ["IconPurple"] = Icon(0x6B4FBB, 0xA993F0), ["IconTeal"] = Icon(0x0B7A75, 0x4FC1BA), ["IconGold"] = Icon(0xA06A00, 0xDDB04E),
            ["IconIndigo"] = Icon(0x2B579A, 0x7FAAF0), ["IconMagenta"] = Icon(0x8E3BB0, 0xCF8BEA),
        };
    }
}

public static class Themes
{
    /// <summary>Segue o modo claro ou escuro do Windows.</summary>
    public const string Auto = "auto";

    public static readonly Theme[] All =
    [
        new("claro", N("Claro"), false, 0xF4F6F9, 0xFFFFFF, 0xD5DAE1, 0x1F2733, 0x5C6675, 0x1766C9),
        new("escuro", N("Escuro"), true, 0x1B1D21, 0x23262B, 0x3A3E46, 0xE6E8EB, 0xA0A7B2, 0x5AA2F5),
        new("preto", N("Preto"), true, 0x000000, 0x0D0D0F, 0x2E2E33, 0xEDEDED, 0x9E9EA4, 0x4DA3FF),
        new("meia-noite", N("Meia-noite"), true, 0x0E1524, 0x151E31, 0x2C3955, 0xE3EAF6, 0x98A6C0, 0x6C9CFF),
        new("ametista", N("Ametista"), true, 0x1C1726, 0x251E33, 0x403555, 0xECE6F7, 0xAC9FC4, 0xB48CFF),
        new("areia", N("Areia"), false, 0xF3ECDF, 0xFBF7EE, 0xDDD2BE, 0x3B3226, 0x6E624F, 0x9A5B13),
        new("menta", N("Menta"), false, 0xEAF3EE, 0xFAFDFB, 0xC9DBD1, 0x1D2E26, 0x4F655A, 0x14745A),
    ];

    public static readonly (string Name, uint Color)[] Accents =
    [
        (N("Azul"), 0x1766C9), (N("Verde-água"), 0x0B7A75), (N("Verde"), 0x1B7F3B), (N("Laranja"), 0xC26A00), (N("Vermelho"), 0xC0352B), (N("Rosa"), 0xC2387F), (N("Roxo"), 0x6B4FBB), (N("Grafite"), 0x55606F),
    ];

    public static Theme Find(string? key, bool windowsDark) => All.FirstOrDefault(t => t.Key == key) ?? All[key == Auto && windowsDark ? 1 : 0];

    public static uint? ParseColor(string? text) => text is { Length: 7 } && text[0] == '#' && uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var c) ? c : null;

    /// <summary>Mistura b em a; amount vai de 0 (só a) a 1 (só b).</summary>
    public static uint Mix(uint a, uint b, double amount)
    {
        uint Channel(int shift) => (uint)Math.Round((a >> shift & 255) + ((b >> shift & 255) - (double)(a >> shift & 255)) * amount) << shift;
        return Channel(16) | Channel(8) | Channel(0);
    }

    /// <summary>Contraste da WCAG, de 1 a 21. Texto comum precisa de 4,5.</summary>
    public static double Contrast(uint a, uint b)
    {
        static double Light(uint c)
        {
            static double Linear(uint v) { var x = v / 255.0; return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4); }
            return .2126 * Linear(c >> 16 & 255) + .7152 * Linear(c >> 8 & 255) + .0722 * Linear(c & 255);
        }
        double x = Light(a), y = Light(b);
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }

    /// <summary>Clareia (tema escuro) ou escurece (tema claro) a cor só o necessário para ser lida sobre os fundos.</summary>
    public static uint Readable(uint color, bool dark, double min, params uint[] on)
    {
        for (var i = 0; i <= 20; i++)
        {
            var c = Mix(color, dark ? 0xFFFFFFu : 0, i * .05);
            if (on.All(b => Contrast(c, b) >= min)) return c;
        }
        return dark ? 0xFFFFFFu : 0;
    }
}
