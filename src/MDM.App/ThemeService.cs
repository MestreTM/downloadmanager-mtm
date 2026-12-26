using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Mdm.Core;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace Mdm.App;

/// <summary>Aplica o tema ao programa inteiro, inclusive às janelas já abertas. Os XAML usam as cores por DynamicResource.</summary>
public static partial class ThemeService
{
    private static string _key = "claro";
    private static uint? _accent;

    public static Theme Current { get; private set; } = Themes.All[0];
    /// <summary>Para quem guarda uma cor em vez de ligá-la ao recurso.</summary>
    public static event Action? Changed;

    [LibraryImport("dwmapi.dll")] private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, in uint value, int size);

    public static bool WindowsDark
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is 0;
        }
    }

    public static void Start(Settings settings)
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((w, _) => PaintTitleBar((Window)w)));
        var dispatcher = Dispatcher.CurrentDispatcher;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General) dispatcher.BeginInvoke(() => { if (_key == Themes.Auto && Themes.Find(_key, WindowsDark) != Current) Apply(_key, _accent); });
        };
        Apply(settings);
    }

    public static void Apply(Settings settings) => Apply(settings.Theme, Themes.ParseColor(settings.AccentColor));

    public static void Apply(string key, uint? accent)
    {
        (_key, _accent) = (key, accent);
        Current = Themes.Find(key, WindowsDark);
        var resources = Application.Current.Resources;
        var brushes = Current.Palette(accent).ToDictionary(c => c.Key, c => Brush(c.Value));
        foreach (var (name, brush) in brushes) resources[name] = brush;
        // Cores do sistema que os modelos padrão do WPF ainda consultam (cantos de rolagem, seleção de texto...).
        resources[SystemColors.ControlBrushKey] = brushes["Soft"];
        resources[SystemColors.WindowBrushKey] = brushes["Panel"];
        resources[SystemColors.ControlTextBrushKey] = resources[SystemColors.WindowTextBrushKey] = brushes["Text"];
        resources[SystemColors.HighlightBrushKey] = resources[SystemColors.InactiveSelectionHighlightBrushKey] = brushes["Selected"];
        resources[SystemColors.HighlightTextBrushKey] = resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = brushes["Text"];
        resources[SystemColors.GrayTextBrushKey] = brushes["Muted"];
        foreach (Window w in Application.Current.Windows) PaintTitleBar(w);
        Changed?.Invoke();
    }

    public static SolidColorBrush Brush(uint rgb)
    {
        var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        b.Freeze();
        return b;
    }

    private static void PaintTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == 0) return;
        static uint Bgr(uint c) => (c & 0xFF) << 16 | c & 0xFF00 | c >> 16;
        DwmSetWindowAttribute(hwnd, 20, Current.Dark ? 1u : 0, 4); // botões claros sobre barra escura
        DwmSetWindowAttribute(hwnd, 35, Bgr(Current.Bg), 4);       // Windows 11; o 10 ignora estas duas
        DwmSetWindowAttribute(hwnd, 36, Bgr(Current.Text), 4);
    }

    /// <summary>Menu do ícone perto do relógio, que é WinForms.</summary>
    public static void PaintTray(WinForms.ContextMenuStrip menu)
    {
        var p = Current.Palette(_accent);
        menu.Renderer = new WinForms.ToolStripProfessionalRenderer(new TrayColors(p)) { RoundedEdges = false };
        menu.BackColor = TrayColors.Of(p["Panel"]);
        foreach (WinForms.ToolStripItem i in menu.Items) i.ForeColor = TrayColors.Of(p["Text"]);
    }

    private sealed class TrayColors(Dictionary<string, uint> p) : WinForms.ProfessionalColorTable
    {
        public static System.Drawing.Color Of(uint c) => System.Drawing.Color.FromArgb(unchecked((int)(c | 0xFF000000)));
        public override System.Drawing.Color ToolStripDropDownBackground => Of(p["Panel"]);
        public override System.Drawing.Color ImageMarginGradientBegin => Of(p["Panel"]);
        public override System.Drawing.Color ImageMarginGradientMiddle => Of(p["Panel"]);
        public override System.Drawing.Color ImageMarginGradientEnd => Of(p["Panel"]);
        public override System.Drawing.Color MenuBorder => Of(p["ControlBorder"]);
        public override System.Drawing.Color MenuItemBorder => Of(p["Hover"]);
        public override System.Drawing.Color MenuItemSelected => Of(p["Hover"]);
        public override System.Drawing.Color MenuItemSelectedGradientBegin => Of(p["Hover"]);
        public override System.Drawing.Color MenuItemSelectedGradientEnd => Of(p["Hover"]);
        // A marca de seleção é uma imagem preta do Windows: precisa de um fundo claro em qualquer tema.
        public override System.Drawing.Color CheckBackground => Of(Themes.Mix(p["Accent"], 0xFFFFFF, .6));
        public override System.Drawing.Color CheckSelectedBackground => CheckBackground;
        public override System.Drawing.Color ButtonSelectedBorder => CheckBackground;
        public override System.Drawing.Color SeparatorDark => Of(p["Line"]);
        public override System.Drawing.Color SeparatorLight => Of(p["Panel"]);
    }
}
