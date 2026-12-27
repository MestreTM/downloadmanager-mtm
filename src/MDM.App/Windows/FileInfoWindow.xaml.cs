using System.Windows;
using System.Windows.Controls;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class FileInfoWindow : Window
{
    private readonly DownloadItem _item;
    private readonly CancellationTokenSource _cts = new();
    private bool _updating, _userEditedPath, _probed;

    public FileInfoWindow(DownloadItem item, long knownSize)
    {
        _item = item;
        InitializeComponent();
        UrlBox.Text = item.Url;
        CategoryBox.ItemsSource = App.Manager.Settings.Categories;
        QueueBox.ItemsSource = App.Manager.Queues;
        QueueBox.SelectedIndex = 0;
        SetName(item.FileName);
        SizeText.Text = knownSize > 0 ? Format.Size(knownSize) : "";
        ResumeText.Text = T("Consultando...");
        Loaded += (_, _) => { ShowPathEnd(); _ = ProbeAsync(); };
        Closed += (_, _) => _cts.Cancel();
    }

    private void SetName(string name)
    {
        _updating = true;
        var category = App.Manager.Settings.CategoryFor(name);
        CategoryBox.SelectedItem = category;
        PathBox.Text = Path.Combine(category.Folder, name);
        ShowPathEnd();
        Icon32.Source = FileIcons.Get(name, true);
        _updating = false;
    }

    /// <summary>O nome do arquivo fica no fim do caminho e é o que interessa ver.</summary>
    private void ShowPathEnd()
    {
        PathBox.CaretIndex = PathBox.Text.Length;
        PathBox.ScrollToHorizontalOffset(double.MaxValue);
    }

    private async Task ProbeAsync()
    {
        ProbeResult p;
        try { p = await App.Manager.ProbeAsync(_item, _cts.Token); }
        catch (OperationCanceledException) { return; }
        if (!IsLoaded) return;
        _probed = p.Error is null;

        LoginPanel.Visibility = p.AuthRequired ? Visibility.Visible : Visibility.Collapsed;
        if (p.Error is not null)
        {
            ResumeText.Text = "";
            Warn(p.AuthRequired ? p.Error + "." : F("{0}. Você pode iniciar mesmo assim ou deixar para depois.", p.Error));
            return;
        }
        Warn(p.IsPage && Path.GetExtension(_item.FileName).ToLowerInvariant() is not (".html" or ".htm")
            ? T("Este endereço abre uma página da internet, não um arquivo. Se o site exige login, use a extensão do navegador ou cadastre em Contas.") : null);

        _item.Kind = p.Kind;
        _item.TotalBytes = p.Total;
        // O nome vindo do navegador tem prioridade; o consultado só completa quando ele não existe.
        if (_item.AutoName && !_userEditedPath) SetName(p.FileName);
        if (p.Total >= 0) SizeText.Text = Format.Size(p.Total);
        else if (SizeText.Text.Length == 0) SizeText.Text = p.Kind == DownloadKind.Hls ? T("Vídeo em partes") : T("Tamanho não informado");
        ResumeText.Text = p.Resumable ? T("Pode ser pausado e retomado") : T("O servidor não permite retomar");
        if (p.Variants.Count > 0)
        {
            QualityLabel.Visibility = QualityBox.Visibility = Visibility.Visible;
            QualityBox.ItemsSource = p.Variants;
            QualityBox.SelectedItem = p.Preferred;
        }
    }

    private void OnQuality(object sender, SelectionChangedEventArgs e)
    {
        if (QualityBox.SelectedItem is HlsVariant v) SizeText.Text = v.Size > 0 ? "≈ " + Format.Size(v.Size) : T("Vídeo em partes");
    }

    private void Warn(string? message)
    {
        WarnText.Text = message ?? "";
        WarnBox.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCategory(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CategoryBox.SelectedItem is not Category c) return;
        _updating = true;
        PathBox.Text = Path.Combine(c.Folder, Path.GetFileName(PathBox.Text));
        _updating = false;
    }

    private void OnPathChanged(object sender, TextChangedEventArgs e) => _userEditedPath |= !_updating;

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.SaveFileDialog { Title = T("Salvar como"), FileName = Path.GetFileName(PathBox.Text), Filter = T("Todos os arquivos|*.*"), OverwritePrompt = false };
        var folder = Path.GetDirectoryName(PathBox.Text);
        while (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        if (!string.IsNullOrEmpty(folder)) d.InitialDirectory = folder;
        if (d.ShowDialog(this) == true) PathBox.Text = d.FileName;
    }

    private void OnLogin(object sender, RoutedEventArgs e)
    {
        if (UserBox.Text.Trim().Length == 0) return;
        _item.Username = UserBox.Text.Trim();
        _item.Password = PassBox.Password;
        if (SaveLogin.IsChecked == true)
            App.Manager.Accounts.Save(new Account { Site = Account.NormalizeSite(_item.Url), Username = _item.Username, Password = PassBox.Password });
        ResumeText.Text = T("Consultando...");
        _ = ProbeAsync();
    }

    private bool Apply()
    {
        string? folder = null;
        var name = "";
        try
        {
            var full = Path.GetFullPath(PathBox.Text.Trim());
            folder = Path.GetDirectoryName(full);
            name = Path.GetFileName(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        if (string.IsNullOrEmpty(folder) || !Path.IsPathRooted(PathBox.Text.Trim()) || string.IsNullOrWhiteSpace(name))
        {
            Dialogs.Error(T("Informe uma pasta e um nome de arquivo válidos."));
            return false;
        }

        _item.Folder = folder;
        // Iniciado antes da resposta do servidor: o motor ainda pode corrigir o nome provisório.
        _item.AutoName = _item.AutoName && !_userEditedPath && !_probed;
        _item.FileName = FileNames.Sanitize(name);
        _item.Category = ((Category)CategoryBox.SelectedItem).Name;
        _item.Description = DescriptionBox.Text.Trim() is { Length: > 0 } d ? d : null;
        if (QualityBox.SelectedItem is HlsVariant v) (_item.VariantUrl, _item.AudioUrl) = (v.Url, v.AudioUrl);
        if (Remember.IsChecked == true && CategoryBox.SelectedItem is Category c && c.Folder != folder)
        {
            c.Folder = folder;
            App.Manager.SaveSettings();
        }
        return true;
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (!Apply()) return;
        App.Manager.Add(_item, true);
        Close();
        App.Current.ShowProgress(_item);
    }

    private void OnLater(object sender, RoutedEventArgs e)
    {
        if (!Apply()) return;
        _item.QueueId = ((DownloadQueue)QueueBox.SelectedItem).Id;
        App.Manager.Add(_item, false);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
