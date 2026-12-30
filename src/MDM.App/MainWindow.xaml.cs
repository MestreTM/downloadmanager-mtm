using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Mdm.App.Windows;
using Mdm.Core;

namespace Mdm.App;

public partial class MainWindow : Window
{
    private sealed record Filter(string Title, Func<DownloadItem, bool> Match, Guid? QueueId = null);

    private readonly ObservableCollection<DownloadRow> _rows = [];
    private readonly Dictionary<Guid, DownloadRow> _byId = [];
    private readonly ICollectionView _view;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<(TreeViewItem Node, TextBlock Count, Filter Filter)> _nodes = [];
    private readonly HwndSource _source;
    private Filter _filter = new("", _ => true);
    private string _sort = "Date";
    private bool _descending = true;
    private string? _lastClip;
    private (ListViewItem Row, Point Start, bool KeepsSelection)? _press;

    private static DownloadManager M => App.Manager;

    public Cmd AddUrlCmd { get; }
    public Cmd BatchCmd { get; }
    public Cmd ImportCmd { get; }
    public Cmd ExportCmd { get; }
    public Cmd ExitCmd { get; }
    public Cmd OpenCmd { get; }
    public Cmd OpenWithCmd { get; }
    public Cmd OpenFolderCmd { get; }
    public Cmd RenameCmd { get; }
    public Cmd CopyLinkCmd { get; }
    public Cmd RedownloadCmd { get; }
    public Cmd DeleteCmd { get; }
    public Cmd PropertiesCmd { get; }
    public Cmd ResumeCmd { get; }
    public Cmd StopCmd { get; }
    public Cmd StopAllCmd { get; }
    public Cmd ClearDoneCmd { get; }
    public Cmd StartQueueCmd { get; }
    public Cmd StopQueueCmd { get; }
    public Cmd SchedulerCmd { get; }
    public Cmd AccountsCmd { get; }
    public Cmd OptionsCmd { get; }
    public Cmd ProgressCmd { get; }
    public Cmd ExtensionCmd { get; }
    public Cmd AboutCmd { get; }
    public Cmd UpdateCmd { get; }
    public Cmd ProjectCmd { get; }

    public MainWindow()
    {
        AddUrlCmd = new(AddUrl);
        BatchCmd = new(() => ShowDialogOf(new BatchWindow([])));
        ImportCmd = new(Import);
        ExportCmd = new(Export, () => _rows.Count > 0);
        ExitCmd = new(App.Current.ExitAsync);
        OpenCmd = new(() => Shell.OpenFile(One!), () => One is { Status: DownloadStatus.Completed });
        OpenWithCmd = new(() => Shell.OpenWith(One!), () => One is { Status: DownloadStatus.Completed });
        OpenFolderCmd = new(() => Shell.OpenFolder(One!), () => One is not null);
        RenameCmd = new(Rename, () => One is { Status: DownloadStatus.Completed });
        CopyLinkCmd = new(() => Shell.Copy(string.Join(Environment.NewLine, Selected.Select(i => i.Url))), () => AnySelected);
        RedownloadCmd = new(Redownload, () => One is not null);
        DeleteCmd = new(Delete, () => AnySelected);
        PropertiesCmd = new(() => ShowDialogOf(new PropertiesWindow(One!)), () => One is not null);
        ResumeCmd = new(Resume, () => Selected.Any(i => !i.IsActive && i.Status != DownloadStatus.Completed));
        StopCmd = new(() => { foreach (var i in Selected) _ = M.StopAsync(i); }, () => Selected.Any(i => i.IsActive || i.Status == DownloadStatus.Queued));
        StopAllCmd = new(() => _ = M.StopAllAsync(), () => M.ActiveCount > 0 || M.Queues.Any(q => q.Running));
        ClearDoneCmd = new(ClearDone, () => _rows.Any(r => r.Item.Status == DownloadStatus.Completed));
        StartQueueCmd = new(() => { if (CurrentQueue is { } q) M.StartQueue(q); }, () => CurrentQueue is { Running: false } q && _rows.Any(r => r.Item.QueueId == q.Id && r.Item.Status != DownloadStatus.Completed));
        StopQueueCmd = new(() => { if (CurrentQueue is { } q) M.StopQueue(q); }, () => CurrentQueue?.Running == true);
        SchedulerCmd = new(() => ShowDialogOf(new SchedulerWindow()));
        AccountsCmd = new(() => ShowDialogOf(new AccountsWindow()));
        OptionsCmd = new(() => ShowOptions());
        ProgressCmd = new(() => App.Current.ShowProgress(One!, true), () => One is { } i && i.Status != DownloadStatus.Completed);
        ExtensionCmd = new(() => ShowDialogOf(new ExtensionWindow()));
        AboutCmd = new(() => ShowDialogOf(new AboutWindow()));
        UpdateCmd = new(App.ShowUpdate);
        ProjectCmd = new(() => Shell.Open(Updater.ProjectPage));

        InitializeComponent();
        DataContext = this;

        UpdateService.Changed += () =>
        {
            var found = UpdateService.Phase is UpdatePhase.Available or UpdatePhase.Downloading or UpdatePhase.Ready or UpdatePhase.Installing;
            UpdateButton.Visibility = found ? Visibility.Visible : Visibility.Collapsed;
            if (found) UpdateButton.Content = F("Atualizar para {0}", UpdateService.Info!.Version);
        };
        ThemeService.Changed += () => { foreach (var row in _rows) row.Refresh(); };
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is DownloadRow r && _filter.Match(r.Item) && MatchesSearch(r);
        ((ListCollectionView)_view).CustomSort = Comparer<object>.Create(CompareRows);
        List.ItemsSource = _view;
        List.AddHandler(Mouse.MouseDownEvent, new MouseButtonEventHandler(OnRowPressed), true);
        foreach (var i in M.Items) AddRow(i);

        M.Added += i => Dispatcher.BeginInvoke(() => { AddRow(i); UpdateCounts(); });
        M.Removed += i => Dispatcher.BeginInvoke(() => { if (_byId.Remove(i.Id, out var row)) _rows.Remove(row); UpdateCounts(); });
        M.Changed += i => Dispatcher.BeginInvoke(() => OnItemChanged(i));
        M.QueuesChanged += () => Dispatcher.BeginInvoke(() => { BuildTree(); CommandManager.InvalidateRequerySuggested(); });

        var s = M.Settings;
        Width = Math.Clamp(s.WindowWidth, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(s.WindowHeight, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
        foreach (var c in Columns.Columns) if (s.ColumnWidths.TryGetValue(KeyOf(c), out var w) && w > 20) c.Width = w;

        BuildTree();
        UpdateLimit();
        UpdateSortHeaders();
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        OnTick();

        // A janela existe mesmo escondida na bandeja, para receber os avisos da área de transferência.
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).EnsureHandle())!;
        _source.AddHook(WndProc);
        Shell.AddClipboardFormatListener(_source.Handle);
    }

    private static string KeyOf(GridViewColumn c) => (string)((GridViewColumnHeader)c.Header).Tag;

    // ---------- Lista ----------

    private List<DownloadItem> Selected => [.. List.SelectedItems.Cast<DownloadRow>().Select(r => r.Item)];
    private bool AnySelected => List.SelectedItems.Count > 0;
    private DownloadItem? One => List.SelectedItems.Count == 1 ? ((DownloadRow)List.SelectedItem).Item : null;
    private DownloadQueue? CurrentQueue => M.Queue(_filter.QueueId ?? DownloadQueue.MainId);

    private void AddRow(DownloadItem i)
    {
        if (_byId.ContainsKey(i.Id)) return;
        var row = new DownloadRow(i);
        _byId[i.Id] = row;
        _rows.Add(row);
    }

    private void OnItemChanged(DownloadItem i)
    {
        if (!_byId.TryGetValue(i.Id, out var row)) return;
        row.Refresh();
        if (_view.Contains(row) != (_filter.Match(i) && MatchesSearch(row))) _view.Refresh();
        UpdateCounts();
        CommandManager.InvalidateRequerySuggested();
    }

    public void RefreshItem(DownloadItem i) => OnItemChanged(i);

    private void OnTick()
    {
        double speed = 0;
        var active = 0;
        foreach (var r in _rows)
        {
            if (!r.Item.IsActive && !r.Active) continue;
            if (IsVisible) r.Refresh();
            if (!r.Item.IsActive) continue;
            active++;
            speed += r.Item.Speed;
        }
        StatusLeft.Text = (_rows.Count == 1 ? T("1 download") : F("{0} downloads", _rows.Count)) + "   •   " + F("{0} em andamento", active) + (active > 0 && speed >= 1 ? $"   •   {Format.Speed(speed)}" : "");
        App.Current.SetTrayText(active > 0 ? $"MDM: {F("{0} em andamento", active)} {Format.Speed(speed)}" : "Mestre Download Manager");
    }

    private int CompareRows(object? x, object? y)
    {
        DownloadRow rx = (DownloadRow)x!, ry = (DownloadRow)y!;
        DownloadItem a = rx.Item, b = ry.Item;
        var c = _sort switch
        {
            "Name" => string.Compare(a.FileName, b.FileName, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering),
            "Size" => a.TotalBytes.CompareTo(b.TotalBytes),
            "Status" => a.Status != b.Status ? a.Status.CompareTo(b.Status) : a.Percent.CompareTo(b.Percent),
            "Speed" => a.Speed.CompareTo(b.Speed),
            "Eta" => (a.Eta ?? TimeSpan.MaxValue).CompareTo(b.Eta ?? TimeSpan.MaxValue),
            "Queue" => string.Compare(rx.Queue, ry.Queue, StringComparison.CurrentCultureIgnoreCase),
            "Description" => string.Compare(a.Description, b.Description, StringComparison.CurrentCultureIgnoreCase),
            _ => LastActivity(a).CompareTo(LastActivity(b)),
        };
        if (c == 0) c = a.AddedAt.CompareTo(b.AddedAt);
        return _descending ? -c : c;
    }

    public static DateTime LastActivity(DownloadItem i) => i.CompletedAt ?? i.LastTryAt ?? i.AddedAt;

    private void OnSort(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string key }) return;
        _descending = _sort == key && !_descending;
        _sort = key;
        UpdateSortHeaders();
        _view.Refresh();
    }

    private void UpdateSortHeaders()
    {
        foreach (var c in Columns.Columns)
        {
            var h = (GridViewColumnHeader)c.Header;
            var text = ((string)h.Content).TrimEnd(' ', '▲', '▼');
            h.Content = (string)h.Tag == _sort ? text + (_descending ? " ▼" : " ▲") : text;
        }
    }

    private bool MatchesSearch(DownloadRow r) => Search.Text.Trim() is not { Length: > 0 } q
        || r.Item.FileName.Contains(q, StringComparison.CurrentCultureIgnoreCase) || r.Item.Url.Contains(q, StringComparison.OrdinalIgnoreCase)
        || r.Item.Description?.Contains(q, StringComparison.CurrentCultureIgnoreCase) == true;

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _view.Refresh();
        UpdateEmpty();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => CommandManager.InvalidateRequerySuggested();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || One is not { } i || ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is not ListViewItem) return;
        if (i.Status == DownloadStatus.Completed) Shell.OpenFile(i);
        else App.Current.ShowProgress(i, true);
    }

    private void OnListKey(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        var cmd = (e.Key == Key.System ? e.SystemKey : e.Key) switch
        {
            Key.Delete => DeleteCmd,
            Key.F2 => RenameCmd,
            Key.Enter when Keyboard.Modifiers == ModifierKeys.Alt => PropertiesCmd,
            Key.Enter => One is { Status: DownloadStatus.Completed } ? OpenCmd : ProgressCmd,
            Key.V when ctrl => AddUrlCmd,
            Key.C when ctrl => CopyLinkCmd,
            _ => null,
        };
        if (cmd is null) return;
        e.Handled = true;
        if (cmd.CanExecute(null)) cmd.Execute(null);
    }

    private void OnRowMenu(object sender, RoutedEventArgs e)
    {
        RowMenu.DataContext = this;
        QueueMenu.Items.Clear();
        QueueMenu.IsEnabled = Selected.Any(i => i.Status != DownloadStatus.Completed);
        void Entry(string name, Guid? id)
        {
            var m = new MenuItem { Header = name, IsChecked = One is { } o && o.QueueId == id };
            m.Click += (_, _) => { foreach (var i in Selected.Where(i => i.Status != DownloadStatus.Completed)) M.SetQueue(i, id); };
            QueueMenu.Items.Add(m);
        }
        foreach (var q in M.Queues) Entry(q.Display, q.Id);
        QueueMenu.Items.Add(new Separator());
        Entry(T("Nenhuma"), null);
    }

    // ---------- Categorias ----------

    private void BuildTree()
    {
        var selected = _filter.Title;
        _nodes.Clear();
        Tree.Items.Clear();

        TreeViewItem Node(ItemsControl parent, string glyph, string color, Filter filter)
        {
            var count = new TextBlock { Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 15, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, color);
            header.Children.Add(icon);
            header.Children.Add(new TextBlock { Text = filter.Title, VerticalAlignment = VerticalAlignment.Center });
            header.Children.Add(count);
            var node = new TreeViewItem { Tag = filter, Header = header };
            System.Windows.Automation.AutomationProperties.SetName(node, filter.Title);
            parent.Items.Add(node);
            _nodes.Add((node, count, filter));
            return node;
        }

        var all = Node(Tree, "\uE896", "IconBlue", new(T("Todos os downloads"), _ => true));
        foreach (var c in M.Settings.Categories)
        {
            var (glyph, color) = c.Name switch
            {
                "Compactados" => ("\uF012", "IconGold"), "Documentos" => ("\uE8A5", "IconIndigo"), "Músicas" => ("\uE8D6", "IconMagenta"),
                "Programas" => ("\uECAA", "IconTeal"), "Vídeos" => ("\uE714", "IconRed"), Settings.General => ("\uE7C3", "IconGray"), _ => ("\uE8B7", "IconGold"),
            };
            Node(all, glyph, color, new(c.Display, i => i.Category == c.Name));
        }
        Node(Tree, "\uE916", "IconOrange", new(T("Não concluídos"), i => i.Status != DownloadStatus.Completed));
        Node(Tree, "\uE930", "IconGreen", new(T("Concluídos"), i => i.Status == DownloadStatus.Completed));
        foreach (var q in M.Queues) Node(Tree, q.Running ? "\uE768" : "\uE8FD", q.Running ? "IconGreen" : "IconPurple", new(q.Display, i => i.QueueId == q.Id && i.Status != DownloadStatus.Completed, q.Id));

        var node = _nodes.FirstOrDefault(n => n.Filter.Title == selected).Node ?? _nodes[0].Node;
        node.IsSelected = true;
        UpdateCounts();
    }

    private void OnTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem { Tag: Filter f }) return;
        _filter = f;
        FilterTitle.Text = f.Title;
        _view.Refresh();
        UpdateEmpty();
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateCounts()
    {
        foreach (var (_, count, filter) in _nodes)
        {
            var n = _rows.Count(r => filter.Match(r.Item));
            count.Text = n > 0 ? n.ToString() : "";
        }
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        Empty.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        var searching = Search.Text.Length > 0;
        EmptyTitle.Text = searching ? T("Nada encontrado") : T("Nenhum download aqui");
        EmptyText.Text = searching ? T("Tente outra palavra ou escolha \"Todos os downloads\".") : T("Clique em \"Adicionar URL\", arraste um link para cá ou baixe pelo navegador.");
    }

    private void OnThemeMenu(object sender, RoutedEventArgs e)
    {
        ThemeMenu.Items.Clear();
        foreach (var (key, name) in Themes.All.Select(t => (t.Key, T(t.Name))).Prepend((Themes.Auto, T("Automático (igual ao Windows)"))))
        {
            var item = new MenuItem { Header = name, IsChecked = M.Settings.Theme == key };
            item.Click += (_, _) => { M.Settings.Theme = key; M.SaveSettings(); ThemeService.Apply(M.Settings); };
            ThemeMenu.Items.Add(item);
        }
        ThemeMenu.Items.Add(new Separator());
        var more = new MenuItem { Header = T("Cor de destaque...") };
        more.Click += (_, _) => ShowOptions(OptionsWindow.Appearance);
        ThemeMenu.Items.Add(more);
    }

    private void OnToggleTree(object sender, RoutedEventArgs e) => TreeColumn.Width = new GridLength(ShowTree.IsChecked ? 214 : 0);

    // ---------- Ações ----------

    private void ShowDialogOf(Window w)
    {
        if (IsVisible) { w.Owner = this; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        w.ShowDialog();
    }

    private void ShowOptions(int tab = 0)
    {
        ShowDialogOf(new OptionsWindow(tab));
        BuildTree();
        UpdateLimit();
    }

    public void AddUrl()
    {
        var w = new AddUrlWindow();
        ShowDialogOf(w);
        if (w.Url is { } url) App.Current.AddFromUrl(new BrowserDownload { Url = url });
    }

    private void Resume()
    {
        var items = Selected.Where(i => !i.IsActive && i.Status != DownloadStatus.Completed).ToList();
        if (items.Count == 1) App.Current.StartWithWindow(items[0]);
        else foreach (var i in items) M.Start(i);
    }

    private async void Redownload()
    {
        if (One is not { } i) return;
        if (i.Status != DownloadStatus.Completed && i.DownloadedBytes > 0 && !Dialogs.Confirm(F("Descartar o que já foi baixado de \"{0}\" e começar do zero?", i.FileName))) return;
        await M.RestartAsync(i);
        App.Current.ShowProgress(i);
    }

    private void Delete()
    {
        var items = Selected;
        var w = new DeleteWindow(items);
        ShowDialogOf(w);
        if (!w.Confirmed) return;
        foreach (var i in items) _ = M.RemoveAsync(i, w.DeleteFiles);
    }

    private void ClearDone()
    {
        if (!Dialogs.Confirm(T("Tirar da lista todos os downloads concluídos?\nOs arquivos continuam no disco."))) return;
        foreach (var r in _rows.Where(r => r.Item.Status == DownloadStatus.Completed).ToList()) _ = M.RemoveAsync(r.Item, false);
    }

    private void Rename()
    {
        if (One is not { } i || Dialogs.Prompt(this, T("Renomear"), T("Novo nome do arquivo:"), i.FileName) is not { } name) return;
        name = FileNames.Sanitize(name);
        if (name == i.FileName) return;
        var target = Path.Combine(i.Folder, name);
        try
        {
            if (File.Exists(target) && !string.Equals(target, i.FullPath, StringComparison.OrdinalIgnoreCase)) { Dialogs.Error(T("Já existe um arquivo com esse nome na pasta.")); return; }
            File.Move(i.FullPath, target);
            i.FileName = name;
            M.MarkDirty();
            OnItemChanged(i);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Dialogs.Error(F("Não foi possível renomear: {0}", ex.Message)); }
    }

    private void Import()
    {
        var d = new Microsoft.Win32.OpenFileDialog { Title = T("Importar links"), Filter = T("Arquivos de texto|*.txt;*.csv;*.html;*.htm|Todos os arquivos|*.*") };
        if (d.ShowDialog(this) != true) return;
        try { ShowDialogOf(new BatchWindow([.. BatchWindow.FindUrls(File.ReadAllText(d.FileName)).Select(u => new BrowserDownload { Url = u })])); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Dialogs.Error(F("Não foi possível ler o arquivo: {0}", ex.Message)); }
    }

    private void Export()
    {
        var d = new Microsoft.Win32.SaveFileDialog { Title = T("Exportar links"), FileName = "links.txt", Filter = T("Arquivo de texto|*.txt") };
        if (d.ShowDialog(this) != true) return;
        var items = List.SelectedItems.Count > 1 ? Selected : [.. _view.Cast<DownloadRow>().Select(r => r.Item)];
        try { File.WriteAllLines(d.FileName, items.Select(i => i.Url)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Dialogs.Error(F("Não foi possível salvar: {0}", ex.Message)); }
    }

    private void OnLimitClick(object sender, RoutedEventArgs e) => ToggleLimit();

    public void ToggleLimit()
    {
        M.Settings.SpeedLimitEnabled ^= true;
        M.SaveSettings();
        UpdateLimit();
    }

    private void UpdateLimit()
    {
        var s = M.Settings;
        LimitBox.IsChecked = LimitMenu.IsChecked = s.SpeedLimitEnabled;
        LimitBox.Content = F("Limitar velocidade a {0}/s", Format.Size(s.SpeedLimitKB * 1024L));
    }

    // ---------- Arrastar, área de transferência e janela ----------

    private void OnRowDown(object sender, MouseButtonEventArgs e)
    {
        _press = null;
        if (e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None) return;
        if (ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is not ListViewItem { Content: DownloadRow { Item.Status: DownloadStatus.Completed } } row) return;
        // Clicar em um dos vários selecionados só desfaz a seleção ao soltar o botão, para dar para arrastar todos.
        var keep = row.IsSelected && List.SelectedItems.Count > 1;
        _press = (row, e.GetPosition(List), keep);
        if (!keep) return;
        row.CaptureMouse();
        e.Handled = true;
    }

    /// <summary>Com o mouse preso à linha, a lista não estende a seleção enquanto o arquivo é arrastado.</summary>
    private void OnRowPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) _press?.Row.CaptureMouse();
    }

    private void OnRowMove(object sender, MouseEventArgs e)
    {
        if (_press is not { } press) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndPress(); return; }
        if (!FileDrag.Passed(press.Start, e.GetPosition(List))) return;
        _press = null;
        FileDrag.Run(this, Selected.Where(i => i.Status == DownloadStatus.Completed).ToList());
    }

    private void OnRowUp(object sender, MouseButtonEventArgs e)
    {
        if (_press is not { } press) return;
        EndPress();
        if (!press.KeepsSelection) return;
        press.Row.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent });
        List.ReleaseMouseCapture();
    }

    private void EndPress()
    {
        _press?.Row.ReleaseMouseCapture();
        _press = null;
    }

    private static string? DroppedText(IDataObject data) => data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedText(e.Data) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var urls = BatchWindow.FindUrls(DroppedText(e.Data) ?? "");
        // BeginInvoke: abrir janela dentro do Drop travaria o programa de origem.
        if (urls.Count == 1) Dispatcher.BeginInvoke(() => App.Current.AddFromUrl(new BrowserDownload { Url = urls[0] }));
        else if (urls.Count > 1) Dispatcher.BeginInvoke(() => ShowDialogOf(new BatchWindow([.. urls.Select(u => new BrowserDownload { Url = u })])));
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        const int clipboardUpdate = 0x031D;
        if (msg == clipboardUpdate && M.Settings.MonitorClipboard) Dispatcher.BeginInvoke(OnClipboard, DispatcherPriority.Background);
        return 0;
    }

    private void OnClipboard()
    {
        // Só reage a um link sozinho que termine em um dos tipos monitorados e tenha sido copiado fora do MDM.
        if (Application.Current.Windows.Cast<Window>().Any(w => w.IsActive)) return;
        var text = Shell.ClipboardText()?.Trim();
        if (text is null || text.Length > 4000 || text == _lastClip || Regex.IsMatch(text, @"\s") || !DownloadManager.IsSupportedUrl(text)) return;
        var ext = Path.GetExtension(new Uri(text).AbsolutePath).TrimStart('.');
        if (ext.Length == 0 || !M.Settings.CaptureExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return;
        _lastClip = text;
        App.Current.AddFromUrl(new BrowserDownload { Url = text });
    }

    public void SaveLayout()
    {
        var s = M.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        var bounds = RestoreBounds;
        if (!bounds.IsEmpty && bounds.Width > 100) { s.WindowWidth = bounds.Width; s.WindowHeight = bounds.Height; }
        foreach (var c in Columns.Columns) if ((c.ActualWidth > 0 ? c.ActualWidth : c.Width) is > 0 and var w) s.ColumnWidths[KeyOf(c)] = w;
        M.SaveSettings();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (App.Current.Exiting) return;
        e.Cancel = true;
        if (!M.Settings.CloseToTray) { App.Current.ExitAsync(); return; }
        SaveLayout();
        Hide();
        if (M.Settings.TrayHintShown) return;
        M.Settings.TrayHintShown = true;
        M.SaveSettings();
        App.Current.Balloon(T("O MDM continua aberto"), T("Ele fica perto do relógio para receber os downloads do navegador. Clique com o botão direito no ícone para sair."));
    }
}
