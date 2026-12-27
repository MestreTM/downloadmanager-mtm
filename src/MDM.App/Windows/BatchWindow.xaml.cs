using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Mdm.Core;

namespace Mdm.App.Windows;

public partial class BatchWindow : Window
{
    private static readonly string AllTypes = T("Todos os tipos"), KnownTypes = T("Só arquivos conhecidos");

    private sealed class LinkRow : Observable
    {
        private bool _checked;
        public required BrowserDownload Source { get; init; }
        public required string Name { get; init; }
        public required string Category { get; init; }
        public string CategoryDisplay => Mdm.Core.Category.DisplayOf(Category);
        public bool Checked { get => _checked; set { Set(ref _checked, value); CheckedChanged?.Invoke(); } }
        public Action? CheckedChanged;
    }

    private readonly ObservableCollection<LinkRow> _rows = [];
    private readonly ICollectionView _view;

    public BatchWindow(List<BrowserDownload> items)
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => Matches((LinkRow)o);
        Links.ItemsSource = _view;
        QueueBox.ItemsSource = App.Manager.Queues;
        QueueBox.SelectedIndex = 0;
        TypeBox.ItemsSource = new[] { AllTypes, KnownTypes }.Concat(App.Manager.Settings.Categories.Select(c => c.Display)).ToList();
        AddLinks(items);
        // Vindo de uma página inteira, começa mostrando os arquivos em vez de links de navegação.
        TypeBox.SelectedItem = _rows.Any(r => r.Category != Settings.General) && _rows.Any(r => r.Category == Settings.General) ? KnownTypes : AllTypes;
        if (items.Count > 0) Tabs.Visibility = Visibility.Collapsed;
        UpdateCount();
    }

    public static List<string> FindUrls(string text) =>
        [.. Regex.Matches(text, @"\b(?:https?|ftps?)://[^\s""'<>]+", RegexOptions.IgnoreCase).Select(m => m.Value.TrimEnd('.', ',', ';', ')', ']')).Where(DownloadManager.IsSupportedUrl).Distinct()];

    private void AddLinks(IEnumerable<BrowserDownload> links)
    {
        var known = _rows.Select(r => r.Source.Url).ToHashSet();
        foreach (var l in links)
        {
            if (!known.Add(l.Url)) continue;
            var name = string.IsNullOrWhiteSpace(l.FileName) ? FileNames.FromUrl(new Uri(l.Url)) : FileNames.Sanitize(l.FileName);
            var category = App.Manager.Settings.CategoryFor(name).Name;
            _rows.Add(new LinkRow { Source = l, Name = name, Category = category, Checked = category != Settings.General, CheckedChanged = UpdateCount });
        }
        if (_rows.Count > 0 && _rows.All(r => !r.Checked)) foreach (var r in _rows) r.Checked = true;
        UpdateCount();
    }

    private bool Matches(LinkRow r) =>
        (TypeBox.SelectedIndex switch { <= 0 => true, 1 => r.Category != Settings.General, _ => r.CategoryDisplay == (string)TypeBox.SelectedItem })
        && (FilterBox.Text.Trim() is not { Length: > 0 } f || r.Name.Contains(f, StringComparison.CurrentCultureIgnoreCase) || r.Source.Url.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>Só vale o que está marcado e visível: nada é baixado escondido por um filtro.</summary>
    private List<LinkRow> Chosen => [.. _view.Cast<LinkRow>().Where(r => r.Checked)];

    private void UpdateCount()
    {
        var n = Chosen.Count;
        CountText.Text = _rows.Count == 0 ? T("Nenhum link na lista") : F("{0} de {1} marcados", n, _rows.Count);
        StartButton.IsEnabled = LaterButton.IsEnabled = n > 0;
    }

    private void OnParse(object sender, RoutedEventArgs e)
    {
        var urls = FindUrls(LinksBox.Text);
        if (urls.Count == 0) { Dialogs.Error(T("Nenhum link encontrado no texto. Os links devem começar com http://, https:// ou ftp://.")); return; }
        AddLinks(urls.Select(u => new BrowserDownload { Url = u }));
        LinksBox.Clear();
    }

    private void OnPattern(object sender, RoutedEventArgs e)
    {
        var pattern = PatternBox.Text.Trim();
        if (pattern.Count(c => c == '*') != 1 || !DownloadManager.IsSupportedUrl(pattern.Replace('*', '1'))) { Dialogs.Error(T("Use um endereço completo com um único asterisco (*).")); return; }
        if (!int.TryParse(FromBox.Text, out var from) || !int.TryParse(ToBox.Text, out var to) || !int.TryParse(DigitsBox.Text, out var digits) || from < 0 || to < from || to - from >= 5000 || digits is < 1 or > 10)
        {
            Dialogs.Error(T("Confira os números: o final deve ser maior que o início, com no máximo 5000 arquivos."));
            return;
        }
        AddLinks(Enumerable.Range(from, to - from + 1).Select(n => new BrowserDownload { Url = pattern.Replace("*", n.ToString("D" + digits)) }));
    }

    private void Commit(bool start)
    {
        var queue = (DownloadQueue)QueueBox.SelectedItem;
        foreach (var r in Chosen)
        {
            var item = App.NewItem(r.Source);
            item.QueueId = queue.Id;
            App.Manager.Add(item, false);
        }
        if (start) App.Manager.StartQueue(queue);
        Close();
    }

    private void OnStart(object sender, RoutedEventArgs e) => Commit(true);
    private void OnLater(object sender, RoutedEventArgs e) => Commit(false);
    private void OnCancel(object sender, RoutedEventArgs e) => Close();
    private void OnAll(object sender, RoutedEventArgs e) { foreach (var r in _view.Cast<LinkRow>().ToList()) r.Checked = true; }
    private void OnNone(object sender, RoutedEventArgs e) { foreach (var r in _view.Cast<LinkRow>().ToList()) r.Checked = false; }
    private void OnType(object sender, SelectionChangedEventArgs e) => OnFilter(sender, e);

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (_view is null) return;
        _view.Refresh();
        UpdateCount();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        var rows = Links.SelectedItems.Cast<LinkRow>().ToList();
        var value = rows.Any(r => !r.Checked);
        foreach (var r in rows) r.Checked = value;
        e.Handled = true;
    }
}
