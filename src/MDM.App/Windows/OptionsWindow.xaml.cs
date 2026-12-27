using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class OptionsWindow : Window
{
    public static readonly int[] ConnectionChoices = [1, 2, 4, 8, 12, 16, 24, 32];

    // Cópia das categorias: Cancelar descarta tudo.
    private readonly List<Category> _categories;
    private Category? _category;

    private static Settings S => App.Manager.Settings;

    public const int Appearance = 1;
    private readonly bool _ready;
    private bool _saved;

    public sealed record ThemeCard(string Key, string Name, Brush Bg, Brush Panel, Brush Line, Brush Text, Brush Muted, Brush Accent, Brush Selected);
    public sealed record AccentChoice(string Name, uint? Color, Brush Brush);

    public OptionsWindow() : this(0) { }

    public OptionsWindow(int tab)
    {
        InitializeComponent();
        Tabs.SelectedIndex = tab;
        ThemeCard Card(string key, string name)
        {
            var p = Themes.Find(key, ThemeService.WindowsDark).Palette();
            Brush B(string k) => ThemeService.Brush(p[k]);
            return new(key, name, B("Bg"), B("Panel"), B("Line"), B("Text"), B("Muted"), B("Accent"), B("Selected"));
        }
        ThemeList.ItemsSource = Themes.All.Select(t => Card(t.Key, T(t.Name))).Prepend(Card(Themes.Auto, T("Automático"))).ToList();
        ThemeList.SelectedItem = ThemeList.Items.Cast<ThemeCard>().FirstOrDefault(c => c.Key == S.Theme) ?? ThemeList.Items[1];
        ShowAccents(Themes.ParseColor(S.AccentColor));
        // A prévia vale para o programa todo; fechar sem salvar desfaz.
        Closed += (_, _) => { if (!_saved) ThemeService.Apply(S); };
        _ready = true;

        TempOn.IsChecked = S.TempFolder is { Length: > 0 };
        TempBox.Text = S.TempFolder is { Length: > 0 } t ? t : Path.Combine(AppPaths.DataDir, "Temporarios");
        ShowTempUsage();

        StartBox.IsChecked = S.StartWithWindows;
        TrayBox.IsChecked = S.CloseToTray;
        ClipBox.IsChecked = S.MonitorClipboard;
        InfoBox.IsChecked = S.ShowInfoDialog;
        ProgressBox.IsChecked = S.ShowProgressDialog;
        CompleteBox.IsChecked = S.ShowCompleteDialog;
        SoundBox.IsChecked = S.PlaySounds;
        UpdateBox.SelectedIndex = (int)S.Updates;
        LanguageBox.ItemsSource = Lang.All.Select(l => l.Name).Prepend(T("Automático (idioma do Windows)")).ToList();
        LanguageBox.SelectedIndex = Array.FindIndex(Lang.All, l => l.Code == S.Language) + 1;

        CaptureBox.IsChecked = S.BrowserCapture;
        VideoBox.IsChecked = S.BrowserVideoPanel;
        MinBox.Text = S.BrowserMinSizeKB.ToString();
        TypesBox.Text = string.Join(' ', S.CaptureExtensions);
        SitesBox.Text = string.Join(Environment.NewLine, S.ExcludedSites);

        _categories = [.. S.Categories.Select(c => new Category { Name = c.Name, Folder = c.Folder, Extensions = [.. c.Extensions] })];
        CategoryList.ItemsSource = _categories;
        CategoryList.SelectedIndex = 0;

        ConnBox.ItemsSource = ConnectionChoices;
        ConnBox.SelectedItem = ConnectionChoices.MinBy(c => Math.Abs(c - S.Connections));
        RetryBox.Text = S.Retries.ToString();
        TimeoutBox.Text = S.TimeoutSeconds.ToString();
        LimitOn.IsChecked = S.SpeedLimitEnabled;
        LimitBox.Text = S.SpeedLimitKB.ToString();
        AgentBox.Text = S.UserAgent;

        (S.Proxy switch { ProxyMode.None => ProxyNone, ProxyMode.Manual => ProxyManual, _ => ProxySystem }).IsChecked = true;
        ProxyHost.Text = S.ProxyAddress ?? "";
        ProxyPort.Text = S.ProxyPort.ToString();
        ProxyUser.Text = S.ProxyUser ?? "";
        ProxyPass.Password = S.ProxyPassword ?? "";
    }

    // ---------- Aparência ----------

    private void ShowAccents(uint? selected)
    {
        var theme = Themes.Find(((ThemeCard)ThemeList.SelectedItem).Key, ThemeService.WindowsDark);
        // As cores aparecem como vão ficar: num tema escuro elas são clareadas.
        var choices = Themes.Accents.Select(a => new AccentChoice(T(a.Name), a.Color, ThemeService.Brush(theme.Palette(a.Color)["Accent"])))
            .Prepend(new AccentChoice(T("Padrão do tema"), null, ThemeService.Brush(theme.Palette()["Accent"]))).ToList();
        AccentList.ItemsSource = choices;
        AccentList.SelectedItem = choices.Find(c => c.Color == selected) ?? choices[0];
        AccentName.Text = ((AccentChoice)AccentList.SelectedItem).Name;
    }

    private void OnTheme(object sender, SelectionChangedEventArgs e)
    {
        // Trocar a lista de cores desfaz a seleção por um instante; só interessa a escolha do usuário.
        if (!_ready || ThemeList.SelectedItem is not ThemeCard card || AccentList.SelectedItem is not AccentChoice accent) return;
        if (sender == ThemeList) { ShowAccents(accent.Color); }
        else AccentName.Text = accent.Name;
        ThemeService.Apply(card.Key, accent.Color);
    }

    // ---------- Pasta temporária ----------

    private void OnTempFolder(object sender, RoutedEventArgs e)
    {
        if (Shell.PickFolder(TempBox.Text, this) is { } f) TempBox.Text = f;
    }

    private async void ShowTempUsage()
    {
        TempInfo.Text = "";
        TempClean.IsEnabled = false;
        if (string.IsNullOrEmpty(S.TempFolder)) return;
        var (used, leftover) = await Task.Run(App.Manager.TempUsage);
        TempInfo.Text = used == 0 ? T("Nada na pasta temporária agora.") : leftover > 0 ? F("Em uso: {0}, sendo {1} de sobras de downloads que saíram da lista.", Format.Size(used), Format.Size(leftover)) : F("Em uso: {0}.", Format.Size(used));
        TempClean.IsEnabled = leftover > 0;
    }

    private async void OnTempClean(object sender, RoutedEventArgs e)
    {
        TempClean.IsEnabled = false;
        await Task.Run(App.Manager.CleanTemp);
        ShowTempUsage();
    }

    /// <summary>Testa gravando: uma pasta pode existir e não aceitar arquivos.</summary>
    private static string? CheckFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder)) return T("Informe o caminho completo, como D:\\Temporarios.");
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return null;
        }
        catch (DirectoryNotFoundException) { return T("A pasta não existe e não pôde ser criada. Verifique se o disco está conectado."); }
        catch (UnauthorizedAccessException) { return T("O Windows não permite gravar nesta pasta."); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return T("O caminho não é válido ou o disco não aceita gravação."); }
    }

    private static List<string> ParseExtensions(string text) =>
        [.. Regex.Split(text, @"[\s,;]+").Select(e => e.TrimStart('*', '.').ToLowerInvariant()).Where(e => Regex.IsMatch(e, "^[a-z0-9_+-]{1,15}$")).Distinct()];

    private void StoreCategory()
    {
        if (_category is null) return;
        _category.Folder = FolderBox.Text.Trim();
        _category.Extensions = ParseExtensions(ExtBox.Text);
    }

    private void OnCategory(object sender, SelectionChangedEventArgs e)
    {
        StoreCategory();
        _category = CategoryList.SelectedItem as Category;
        if (_category is null) return;
        var general = _category.Name == Settings.General;
        FolderBox.Text = _category.Folder;
        ExtBox.Text = string.Join(' ', _category.Extensions);
        ExtBox.IsEnabled = RemoveCategory.IsEnabled = !general;
        GeneralHint.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFolder(object sender, RoutedEventArgs e)
    {
        if (Shell.PickFolder(FolderBox.Text, this) is { } f) FolderBox.Text = f;
    }

    private void OnAddCategory(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Prompt(this, T("Nova categoria"), T("Nome da categoria:"), "") is not { } name) return;
        name = FileNames.Sanitize(name);
        if (_categories.Any(c => c.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase) || c.Display.Equals(name, StringComparison.CurrentCultureIgnoreCase))) { Dialogs.Error(T("Já existe uma categoria com esse nome.")); return; }
        _categories.Add(new Category { Name = name, Folder = Path.Combine(_categories.First(c => c.Name == Settings.General).Folder, name) });
        CategoryList.Items.Refresh();
        CategoryList.SelectedIndex = _categories.Count - 1;
    }

    private void OnRemoveCategory(object sender, RoutedEventArgs e)
    {
        if (_category is not { } c || !Dialogs.Confirm(F("Excluir a categoria \"{0}\"?\nA pasta e os arquivos dela não são apagados.", c.Display))) return;
        _category = null;
        _categories.Remove(c);
        CategoryList.Items.Refresh();
        CategoryList.SelectedIndex = 0;
    }

    private void OnUpdate(object sender, RoutedEventArgs e) => new UpdateWindow { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();

    private void OnExtension(object sender, RoutedEventArgs e) => new ExtensionWindow { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();

    private static bool Number(TextBox box, string label, int min, int max, out int value)
    {
        if (int.TryParse(box.Text.Trim(), out value) && value >= min && value <= max) return true;
        Dialogs.Error(F("{0}: informe um número de {1} a {2}.", label, min, max));
        return false;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        StoreCategory();
        if (!Number(MinBox, T("Tamanho mínimo"), 0, 10_000_000, out var min) || !Number(RetryBox, T("Tentativas"), 0, 100, out var retries)
            || !Number(TimeoutBox, T("Tempo limite"), 5, 300, out var timeout) || !Number(LimitBox, T("Limite de velocidade"), 1, 10_000_000, out var limit)
            || !Number(ProxyPort, T("Porta do proxy"), 1, 65535, out var port)) return;
        if (_categories.Find(c => c.Folder.Length == 0 || !Path.IsPathFullyQualified(c.Folder)) is { } bad) { Dialogs.Error(F("A pasta da categoria \"{0}\" não é válida.", bad.Display)); return; }
        if (ProxyManual.IsChecked == true && Uri.CheckHostName(ProxyHost.Text.Trim()) == UriHostNameType.Unknown) { Dialogs.Error(T("Informe o endereço do proxy.")); return; }

        var temp = TempOn.IsChecked == true ? TempBox.Text.Trim() : null;
        if (temp is not null && CheckFolder(temp) is { } problem) { Dialogs.Error(F("Não é possível usar esta pasta temporária.\n\n{0}", problem)); return; }

        S.TempFolder = temp;
        S.Theme = ((ThemeCard)ThemeList.SelectedItem).Key;
        S.AccentColor = ((AccentChoice)AccentList.SelectedItem).Color is { } color ? $"#{color:X6}" : null;
        S.StartWithWindows = StartBox.IsChecked == true;
        S.CloseToTray = TrayBox.IsChecked == true;
        S.MonitorClipboard = ClipBox.IsChecked == true;
        S.ShowInfoDialog = InfoBox.IsChecked == true;
        S.ShowProgressDialog = ProgressBox.IsChecked == true;
        S.ShowCompleteDialog = CompleteBox.IsChecked == true;
        S.PlaySounds = SoundBox.IsChecked == true;
        S.Updates = (UpdateMode)UpdateBox.SelectedIndex;
        S.BrowserCapture = CaptureBox.IsChecked == true;
        S.BrowserVideoPanel = VideoBox.IsChecked == true;
        S.BrowserMinSizeKB = min;
        S.CaptureExtensions = ParseExtensions(TypesBox.Text);
        S.ExcludedSites = [.. SitesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Account.NormalizeSite).Where(s => s.Length > 0).Distinct()];
        S.Categories = _categories;
        S.Connections = (int)ConnBox.SelectedItem;
        S.Retries = retries;
        S.TimeoutSeconds = timeout;
        S.SpeedLimitEnabled = LimitOn.IsChecked == true;
        S.SpeedLimitKB = limit;
        S.UserAgent = AgentBox.Text.Trim() is { Length: > 0 } a ? a : Settings.DefaultUserAgent;
        S.Proxy = ProxyNone.IsChecked == true ? ProxyMode.None : ProxyManual.IsChecked == true ? ProxyMode.Manual : ProxyMode.System;
        S.ProxyAddress = ProxyHost.Text.Trim();
        S.ProxyPort = port;
        S.ProxyUser = ProxyUser.Text.Trim();
        S.ProxyPassword = ProxyPass.Password;
        S.Language = LanguageBox.SelectedIndex > 0 ? Lang.All[LanguageBox.SelectedIndex - 1].Code : Lang.Auto;
        App.Manager.SaveSettings();
        App.ApplySettings();
        _saved = true;
        ThemeService.Apply(S);
        Close();
        if (Lang.Resolve(S.Language) != Lang.Current && Dialogs.Confirm(T("O idioma muda quando o MDM é reaberto. Reabrir agora?"))) App.Current.Restart();
    }
}
