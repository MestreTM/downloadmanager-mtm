using System.Collections.Concurrent;

namespace Mdm.Core;

public sealed record ProbeResult
{
    public DownloadKind Kind { get; init; }
    public string FileName { get; init; } = "download";
    public long Total { get; init; } = -1;
    public bool Resumable { get; init; }
    public bool IsPage { get; init; }
    public bool AuthRequired { get; init; }
    public string? Error { get; init; }
    public List<HlsVariant> Variants { get; init; } = [];
    /// <summary>A qualidade pedida pelo navegador ou a melhor.</summary>
    public HlsVariant? Preferred { get; init; }
}

public sealed partial class DownloadManager : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<DownloadItem> _items;
    private readonly List<DownloadQueue> _queues;
    private readonly ConcurrentDictionary<Guid, (CancellationTokenSource Cts, Task Task)> _running = [];
    private readonly Timer _timer;
    private readonly Lock _saveLock = new();
    private volatile bool _dirty;
    private int _ticks;
    private bool _shuttingDown;

    public Settings Settings { get; }
    public AccountStore Accounts { get; } = new();
    internal SpeedLimiter GlobalLimiter { get; } = new();

    // Os eventos são disparados em threads do motor; a interface deve voltar para a dela.
    public event Action<DownloadItem>? Added;
    public event Action<DownloadItem>? Removed;
    public event Action<DownloadItem>? Changed;
    /// <summary>O download chegou ao fim: concluído ou com erro.</summary>
    public event Action<DownloadItem>? Finished;
    public event Action<DownloadQueue>? QueueFinished;
    public event Action? QueuesChanged;

    public DownloadManager()
    {
        Settings = JsonStore.Load<Settings>(AppPaths.Settings);
        Settings.EnsureDefaults();
        _items = JsonStore.Load<List<DownloadItem>>(AppPaths.Downloads);
        foreach (var i in _items)
        {
            if (i.IsActive) i.Status = DownloadStatus.Paused;
            i.Limiter.BytesPerSecond = i.SpeedLimitKB * 1024L;
            if (i.Kind == DownloadKind.Hls && i.PartPath is { } p && Directory.Exists(p + "s"))
                i.HlsBytes = new DirectoryInfo(p + "s").EnumerateFiles("*.seg").Sum(f => f.Length);
        }
        _queues = JsonStore.Load<List<DownloadQueue>>(AppPaths.Queues);
        if (_queues.All(q => q.Id != DownloadQueue.MainId)) _queues.Insert(0, new DownloadQueue { Id = DownloadQueue.MainId, Name = N("Fila principal") });
        ApplyLimits();
        _timer = new Timer(_ => Tick(), null, 500, 500);
    }

    public List<DownloadItem> Items { get { lock (_lock) return [.. _items]; } }
    public List<DownloadQueue> Queues { get { lock (_lock) return [.. _queues]; } }
    public double TotalSpeed => Items.Sum(i => i.Speed);
    public int ActiveCount => _running.Count;

    // ---------- Configurações ----------

    public void SaveSettings()
    {
        Settings.EnsureDefaults();
        ApplyLimits();
        lock (_saveLock) JsonStore.Save(AppPaths.Settings, Settings);
    }

    private void ApplyLimits() => GlobalLimiter.BytesPerSecond = Settings.SpeedLimitEnabled ? Math.Max(1, Settings.SpeedLimitKB) * 1024L : 0;

    public void SetItemLimit(DownloadItem item, int kb)
    {
        item.SpeedLimitKB = Math.Max(0, kb);
        item.Limiter.BytesPerSecond = item.SpeedLimitKB * 1024L;
        _dirty = true;
    }

    public void MarkDirty() => _dirty = true;

    private void Tick()
    {
        try
        {
            foreach (var id in _running.Keys) Find(id)?.Meter.Sample();
            _ticks++;
            // Durante downloads o progresso é gravado a cada 5 s; mudanças de estado, em até 1 s.
            if (_ticks % 10 == 0 && !_running.IsEmpty) _dirty = true;
            if (_dirty && _ticks % 2 == 0) SaveState();
            if (_ticks % 10 == 0) CheckSchedule(DateTime.Now);
        }
        catch (Exception ex) { Log.Write("Relógio: " + ex.Message); }
    }

    public void SaveState()
    {
        lock (_saveLock)
        {
            _dirty = false;
            try
            {
                JsonStore.Save(AppPaths.Downloads, Items);
                JsonStore.Save(AppPaths.Queues, Queues);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _dirty = true;
                Log.Write("Não foi possível salvar a lista: " + ex.Message);
            }
        }
    }

    // ---------- Downloads ----------

    private DownloadItem? Find(Guid id) { lock (_lock) return _items.Find(i => i.Id == id); }

    internal void NotifyChanged(DownloadItem item)
    {
        _dirty = true;
        Changed?.Invoke(item);
    }

    /// <summary>O arquivo pronto mudou de lugar ou de nome fora do programa.</summary>
    public void Relocate(DownloadItem item, string path)
    {
        item.Folder = Path.GetDirectoryName(path)!;
        item.FileName = Path.GetFileName(path);
        NotifyChanged(item);
    }

    public static bool IsSupportedUrl(string? url) => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps" && u.Host.Length > 0;

    public static DownloadKind KindOf(string url)
    {
        var u = new Uri(url);
        return u.Scheme is "ftp" or "ftps" ? DownloadKind.Ftp : u.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? DownloadKind.Hls : DownloadKind.Http;
    }

    public void Add(DownloadItem item, bool start)
    {
        if (!IsSupportedUrl(item.Url)) throw new ArgumentException(T("Endereço não suportado"));
        item.FileName = FileNames.Sanitize(item.FileName);
        if (item.Folder.Length == 0) item.Folder = Settings.FolderFor(item.Category);
        item.Limiter.BytesPerSecond = item.SpeedLimitKB * 1024L;
        if (item.QueueId is not null && !start) item.Status = DownloadStatus.Queued;
        lock (_lock) _items.Add(item);
        _dirty = true;
        Added?.Invoke(item);
        if (start) Start(item);
        else if (item.QueueId is { } q) Pump(q);
    }

    public void Start(DownloadItem item)
    {
        lock (_lock)
        {
            if (_shuttingDown || item.Status == DownloadStatus.Completed || _running.ContainsKey(item.Id) || !_items.Contains(item)) return;
            var cts = new CancellationTokenSource();
            item.Status = DownloadStatus.Connecting;
            item.Error = null;
            item.AuthRequired = false;
            item.LastTryAt = DateTime.Now;
            item.Meter.Reset();
            var gate = new TaskCompletionSource();
            _running[item.Id] = (cts, Task.Run(async () => { await gate.Task.ConfigureAwait(false); await RunItemAsync(item, cts).ConfigureAwait(false); }));
            gate.SetResult();
        }
        NotifyChanged(item);
    }

    private async Task RunItemAsync(DownloadItem item, CancellationTokenSource cts)
    {
        var status = DownloadStatus.Error;
        string? error = null;
        try
        {
            CheckPartFile(item);
            if (item.Downloaded) { } // só faltava mover
            else if (item.Kind == DownloadKind.Ftp) await new FtpDownloader(item, this).RunAsync(cts.Token).ConfigureAwait(false);
            else
            {
                using var http = new HttpSession(item, Settings, Accounts);
                if (item.Kind == DownloadKind.Http)
                    try { await new HttpDownloader(item, this, http).RunAsync(cts.Token).ConfigureAwait(false); }
                    catch (SwitchToHlsException) { item.Kind = DownloadKind.Hls; }
                if (item.Kind == DownloadKind.Hls) await new HlsDownloader(item, this, http).RunAsync(cts.Token).ConfigureAwait(false);
            }
            item.Downloaded = true;
            item.Status = DownloadStatus.Finishing;
            NotifyChanged(item);
            await FinalizeAsync(item, cts.Token).ConfigureAwait(false);
            status = DownloadStatus.Completed;
            item.CompletedAt = DateTime.Now;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { status = DownloadStatus.Paused; }
        catch (Exception ex)
        {
            error = Describe(ex);
            item.AuthRequired = ex is AuthRequiredException;
            Log.Write($"Erro em {Log.Safe(item.Url)}: {ex.GetType().Name}: {ex.Message}");
        }

        lock (_lock)
        {
            item.Error = error;
            item.Status = status;
            _running.TryRemove(item.Id, out _);
        }
        cts.Dispose();
        NotifyChanged(item);
        SaveState();
        if (status is DownloadStatus.Completed or DownloadStatus.Error) Finished?.Invoke(item);
        if (item.QueueId is { } q) Pump(q);
    }

    private static string Describe(Exception ex) => ex switch
    {
        DownloadException or HttpStatusException or TimeoutException => ex.Message,
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => T("Site não encontrado. Verifique o endereço e a internet"),
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => T("Falha de segurança na conexão (certificado do site inválido)"),
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => T("Falha ao conectar pelo proxy"),
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => T("Não foi possível conectar ao servidor"),
        HttpRequestException or IOException => F("Falha na conexão: {0}", ex.Message),
        UnauthorizedAccessException => T("Sem permissão para gravar nesta pasta"),
        _ => ex.Message,
    };

    public async Task StopAsync(DownloadItem item)
    {
        if (_running.TryGetValue(item.Id, out var run))
        {
            try { run.Cts.Cancel(); } catch (ObjectDisposedException) { }
            await run.Task.ConfigureAwait(false);
        }
        else if (item.Status == DownloadStatus.Queued)
        {
            item.Status = DownloadStatus.Paused;
            NotifyChanged(item);
        }
    }

    public Task StopAllAsync()
    {
        foreach (var q in Queues) q.Running = false;
        QueuesChanged?.Invoke();
        return Task.WhenAll(Items.Where(i => i.IsActive).Select(StopAsync));
    }

    public async Task RemoveAsync(DownloadItem item, bool deleteFile)
    {
        await StopAsync(item).ConfigureAwait(false);
        lock (_lock) _items.Remove(item);
        DeletePartial(item);
        if (deleteFile && item.Status == DownloadStatus.Completed) TryDelete(() => File.Delete(item.FullPath));
        _dirty = true;
        Removed?.Invoke(item);
    }

    /// <summary>Descarta o que foi baixado e começa do zero.</summary>
    public async Task RestartAsync(DownloadItem item)
    {
        await StopAsync(item).ConfigureAwait(false);
        DeletePartial(item);
        lock (item.SegLock) item.LiveSegments = [];
        item.PartPath = null;
        item.Downloaded = false;
        item.TotalBytes = -1;
        item.PartsDone = item.PartsTotal = 0;
        item.HlsBytes = 0;
        item.CompletedAt = null;
        item.Status = DownloadStatus.Paused;
        Start(item);
    }

    private static void DeletePartial(DownloadItem item)
    {
        if (item.PartPath is not { } part) return;
        TryDelete(() => File.Delete(part));
        TryDelete(() => { if (File.Exists(MovingPath(item))) File.Delete(MovingPath(item)); });
        TryDelete(() => { if (Directory.Exists(part + "s")) Directory.Delete(part + "s", true); });
    }

    private static void TryDelete(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Não foi possível excluir: " + ex.Message); }
    }

    // ---------- Arquivos ----------

    internal void ApplyServerName(DownloadItem item, string name)
    {
        if (item.PartPath is not null) return;
        item.FileName = name;
        if (!item.AutoName) return;
        item.AutoName = false;
        var category = Settings.CategoryFor(name);
        // Só muda de pasta se o usuário não tiver escolhido outra.
        if (item.Folder == Settings.FolderFor(item.Category)) item.Folder = category.Folder;
        item.Category = category.Name;
    }

    internal void PreparePartFile(DownloadItem item)
    {
        try { Directory.CreateDirectory(item.Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DownloadException(F("Não foi possível criar a pasta {0}", item.Folder), ex);
        }

        var temp = Settings.TempFolder is { Length: > 0 } t ? t : null;
        if (temp is not null && item.PartPath is null)
            try { Directory.CreateDirectory(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new DownloadException(F("Não foi possível usar a pasta temporária {0}. Escolha outra em Opções > Pastas", temp), ex);
            }

        if (item.TotalBytes > 0)
        {
            // Com a pasta temporária em outro disco, o arquivo ocupa espaço nos dois até terminar de ser movido.
            var part = Path.GetDirectoryName(item.PartPath) ?? temp ?? item.Folder;
            foreach (var root in new[] { part, item.Folder }.Select(f => Path.GetPathRoot(Path.GetFullPath(f))!.ToUpperInvariant()).Distinct().Where(d => d.Length == 3))
            {
                var reusable = item.PartPath is { } old && File.Exists(old) && old.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? new FileInfo(old).Length : 0;
                if (new DriveInfo(root).AvailableFreeSpace + reusable < item.TotalBytes)
                    throw new DownloadException(F("Não há espaço suficiente em {0} (o arquivo tem {1})", root, Format.Size(item.TotalBytes)));
            }
        }

        if (item.PartPath is not null) return;
        lock (_lock)
        {
            var others = _items.Where(i => i != item && i.Status != DownloadStatus.Completed && i.PartPath is not null).Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            item.FileName = FileNames.Unique(item.Folder, item.FileName, p => others.Contains(p) || File.Exists(p + ".mdm"));
            // Na pasta temporária cabem downloads de várias pastas: o código do item evita nomes repetidos.
            item.PartPath = temp is null ? item.FullPath + ".mdm" : Path.Combine(temp, $"{item.FileName}.{Code(item)}.mdm");
        }
    }

    private static string Code(DownloadItem item) => item.Id.ToString("N")[..8];
    private static string MovingPath(DownloadItem item) => $"{item.FullPath}.{Code(item)}.mdm";

    /// <summary>A pasta do arquivo parcial pode ter sumido desde a última vez.</summary>
    private static void CheckPartFile(DownloadItem item)
    {
        item.MovePercent = null;
        if (item.PartPath is not { } part) { item.Downloaded = false; return; }
        if (Path.GetPathRoot(part) is { Length: > 0 } root && !Directory.Exists(root))
            throw new DownloadException(F("O disco {0} com a parte já baixada não está disponível. Reconecte-o ou use \"Baixar novamente\"", root));
        if (item.Downloaded && !File.Exists(part)) item.Downloaded = false;
        else if (Directory.Exists(Path.GetDirectoryName(part))) return;
        // Não sobrou nada: recomeça em um lugar válido.
        if (File.Exists(part) || Directory.Exists(part + "s")) return;
        lock (item.SegLock) item.LiveSegments = [];
        item.PartPath = null;
        item.PartsDone = item.PartsTotal = 0;
        item.HlsBytes = 0;
    }

    private async Task FinalizeAsync(DownloadItem item, CancellationToken ct)
    {
        var source = item.PartPath!;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(item.Folder);
                    item.FileName = FileNames.Unique(item.Folder, item.FileName);
                    if (NativeMethods.TryMove(source, item.FullPath)) break;
                    // Outro disco: copia com nome provisório, para nunca haver um arquivo incompleto com o nome final.
                    var moving = MovingPath(item);
                    await CopyAsync(item, source, moving, ct).ConfigureAwait(false);
                    item.FileName = FileNames.Unique(item.Folder, item.FileName);
                    File.Move(moving, item.FullPath);
                    TryDelete(() => File.Delete(source));
                    break;
                }
                catch (IOException ex) when (attempt < 6 && (ex.HResult & 0xFFFF) is not (0x70 or 0x27 or 0xDF)) { await Task.Delay(400 * attempt, ct).ConfigureAwait(false); } // antivírus examinando
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw HttpDownloader.DiskError(ex); }
            }
        }
        finally { item.MovePercent = null; }
        item.Downloaded = false;
        item.PartPath = null;
        // Mesma marca que os navegadores usam: mantém o SmartScreen e o Modo Protegido do Office funcionando.
        try { await File.WriteAllTextAsync(item.FullPath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n").ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private async Task CopyAsync(DownloadItem item, string from, string to, CancellationToken ct)
    {
        try
        {
            await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            var buffer = new byte[4 << 20];
            output.SetLength(input.Length); // reserva o espaço: falta de disco aparece já no começo
            long done = 0;
            for (int n; (n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
            {
                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                var percent = (int)(done * 100 / input.Length);
                if (percent == item.MovePercent) continue;
                item.MovePercent = percent;
                NotifyChanged(item);
            }
            output.Flush(true); // o original só é apagado depois de a cópia estar mesmo no disco
        }
        catch
        {
            TryDelete(() => File.Delete(to));
            throw;
        }
    }

    // ---------- Pasta temporária ----------

    /// <summary>Espaço usado na pasta temporária e, dele, quanto sobrou de downloads que já não estão na lista.</summary>
    public (long Used, long Leftover) TempUsage()
    {
        var all = TempEntries();
        return (all.Sum(e => e.Bytes), all.Where(e => !e.InUse).Sum(e => e.Bytes));
    }

    public void CleanTemp()
    {
        foreach (var (path, _, inUse) in TempEntries())
            if (!inUse) TryDelete(() => { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); });
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\.[0-9a-f]{8}\.mdms?$")]
    private static partial System.Text.RegularExpressions.Regex TempName();

    /// <summary>Só considera nomes criados pelo MDM: a pasta escolhida pode ter outros arquivos do usuário.</summary>
    private List<(string Path, long Bytes, bool InUse)> TempEntries()
    {
        var result = new List<(string, long, bool)>();
        if (Settings.TempFolder is not { Length: > 0 } folder || !Directory.Exists(folder)) return result;
        try
        {
            foreach (var e in new DirectoryInfo(folder).EnumerateFileSystemInfos("*.mdm*").Where(e => TempName().IsMatch(e.Name)))
            {
                var bytes = e is DirectoryInfo d ? d.EnumerateFiles().Sum(f => f.Length) : ((FileInfo)e).Length;
                // A lista é lida depois do arquivo: um download recém-criado nunca parece sobra.
                var inUse = Items.Any(i => i.PartPath is { } p && (e.FullName.Equals(p, StringComparison.OrdinalIgnoreCase) || e.FullName.Equals(p + "s", StringComparison.OrdinalIgnoreCase)));
                result.Add((e.FullName, bytes, inUse));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Pasta temporária: " + ex.Message); }
        return result;
    }

    // ---------- Consulta prévia ----------

    /// <summary>Tamanho aproximado de cada qualidade. A duração está nas listas de qualidade; basta ler a menor.</summary>
    private static async Task<List<HlsVariant>> WithSizesAsync(HttpSession http, List<HlsVariant> variants, CancellationToken ct)
    {
        if (variants.All(v => v.AverageBandwidth == 0)) return variants;
        try
        {
            var (text, uri) = await http.GetTextAsync(new Uri(variants[^1].Url), ct).ConfigureAwait(false);
            var seconds = Hls.ParseMedia(text, uri).Sum(p => p.Duration);
            return variants.ConvertAll(v => v.AverageBandwidth > 0 ? v with { Size = (long)(v.AverageBandwidth * seconds / 8) } : v);
        }
        catch (Exception ex) when (ex is HttpRequestException or DownloadException or IOException) { return variants; } // é só uma estimativa
    }

    public async Task<ProbeResult> ProbeAsync(DownloadItem item, CancellationToken ct)
    {
        var uri = new Uri(item.Url);
        var fallbackName = FileNames.FromUrl(uri);
        try
        {
            if (KindOf(item.Url) == DownloadKind.Ftp)
            {
                var size = await FtpDownloader.GetSizeAsync(item, Settings, Accounts).WaitAsync(ct).ConfigureAwait(false);
                return new ProbeResult { Kind = DownloadKind.Ftp, FileName = fallbackName, Total = size, Resumable = size > 0 };
            }

            using var http = new HttpSession(item, Settings, Accounts);
            var (response, final) = await HttpDownloader.OpenWithRangeFallbackAsync(http, uri, ct).ConfigureAwait(false);
            HttpSession.EnsureSuccess(response, final);
            using (response)
            {
                var headers = response.Content.Headers;
                if (Hls.IsPlaylist(final, headers.ContentType?.MediaType))
                {
                    var (text, baseUri) = await http.GetTextAsync(final, ct).ConfigureAwait(false);
                    var stem = Path.GetFileNameWithoutExtension(fallbackName);
                    List<HlsVariant> variants = [];
                    if (Hls.IsMaster(text)) variants = await WithSizesAsync(http, Hls.ParseMaster(text, baseUri), ct).ConfigureAwait(false);
                    else Hls.ParseMedia(text, baseUri);
                    return new ProbeResult { Kind = DownloadKind.Hls, FileName = stem + ".mp4", Variants = variants, Preferred = variants.Count > 0 ? Hls.Choose(variants, item.WantedVariant) : null, Resumable = true };
                }
                var info = ResponseInfo.From(response);
                var name = FileNames.FromResponse(final, headers);
                return new ProbeResult
                {
                    Kind = DownloadKind.Http, FileName = name, Total = info.Total, Resumable = info.Resumable,
                    IsPage = headers.ContentType?.MediaType is "text/html" && !headers.Contains("Content-Disposition"),
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new ProbeResult { Kind = KindOf(item.Url), FileName = fallbackName, Error = Describe(ex), AuthRequired = ex is AuthRequiredException };
        }
    }

    // ---------- Filas ----------

    public DownloadQueue? Queue(Guid? id) { lock (_lock) return _queues.Find(q => q.Id == id); }

    public DownloadQueue AddQueue(string name)
    {
        var q = new DownloadQueue { Name = name };
        lock (_lock) _queues.Add(q);
        SaveState();
        QueuesChanged?.Invoke();
        return q;
    }

    public void RemoveQueue(DownloadQueue queue)
    {
        if (queue.Id == DownloadQueue.MainId) return;
        StopQueue(queue, false);
        lock (_lock)
        {
            _queues.Remove(queue);
            foreach (var i in _items.Where(i => i.QueueId == queue.Id))
            {
                i.QueueId = null;
                if (i.Status == DownloadStatus.Queued) i.Status = DownloadStatus.Paused;
            }
        }
        SaveState();
        QueuesChanged?.Invoke();
    }

    public void UpdateQueues()
    {
        SaveState();
        QueuesChanged?.Invoke();
        foreach (var q in Queues) Pump(q.Id);
    }

    public void SetQueue(DownloadItem item, Guid? queueId)
    {
        item.QueueId = queueId;
        if (!item.IsActive && item.Status != DownloadStatus.Completed) item.Status = queueId is null ? DownloadStatus.Paused : DownloadStatus.Queued;
        NotifyChanged(item);
        if (queueId is { } q) Pump(q);
    }

    /// <summary>Altera a ordem de execução dentro da fila.</summary>
    public void MoveInQueue(DownloadItem item, int delta)
    {
        lock (_lock)
        {
            var same = _items.Where(i => i.QueueId == item.QueueId && i.Status != DownloadStatus.Completed).ToList();
            var target = same.IndexOf(item) + delta;
            if (same.IndexOf(item) < 0 || target < 0 || target >= same.Count) return;
            int a = _items.IndexOf(item), b = _items.IndexOf(same[target]);
            (_items[a], _items[b]) = (_items[b], _items[a]);
        }
        _dirty = true;
        QueuesChanged?.Invoke();
    }

    public void StartQueue(DownloadQueue queue)
    {
        lock (_lock)
        {
            queue.LastStart = DateTime.Now;
            foreach (var i in _items.Where(i => i.QueueId == queue.Id && i.Status is DownloadStatus.Paused or DownloadStatus.Error)) i.Status = DownloadStatus.Queued;
            queue.Running = _items.Any(i => i.QueueId == queue.Id && (i.IsActive || i.Status == DownloadStatus.Queued));
        }
        _dirty = true;
        QueuesChanged?.Invoke();
        Pump(queue.Id);
    }

    public void StopQueue(DownloadQueue queue, bool stopActive = true)
    {
        queue.Running = false;
        queue.LastStop = DateTime.Now;
        _dirty = true;
        QueuesChanged?.Invoke();
        if (stopActive) foreach (var i in Items.Where(i => i.QueueId == queue.Id && i.IsActive)) _ = StopAsync(i);
    }

    private void Pump(Guid queueId)
    {
        DownloadQueue? finished = null;
        List<DownloadItem> toStart = [];
        lock (_lock)
        {
            if (_shuttingDown || _queues.Find(q => q.Id == queueId) is not { Running: true } queue) return;
            var active = _items.Count(i => i.QueueId == queueId && i.IsActive);
            toStart.AddRange(_items.Where(i => i.QueueId == queueId && i.Status == DownloadStatus.Queued).Take(Math.Max(0, queue.MaxConcurrent - active)));
            if (active == 0 && toStart.Count == 0) { queue.Running = false; finished = queue; }
            foreach (var i in toStart) Start(i);
        }
        if (finished is null) return;
        QueuesChanged?.Invoke();
        QueueFinished?.Invoke(finished);
    }

    internal void CheckSchedule(DateTime now)
    {
        foreach (var q in Queues)
        {
            if (!q.Running && ShouldStart(q, now)) StartQueue(q);
            else if (q.Running && ShouldStop(q, now)) StopQueue(q);
        }
    }

    /// <summary>Sem horário de parada há 10 minutos de tolerância; com ele, vale o intervalo inteiro (inclusive após a meia-noite).</summary>
    internal static bool ShouldStart(DownloadQueue q, DateTime now)
    {
        if (!q.ScheduleEnabled) return false;
        foreach (var day in new[] { now.Date, now.Date.AddDays(-1) })
        {
            if (!q.Days.Contains(day.DayOfWeek)) continue;
            var start = day + q.StartAt;
            var end = q.StopEnabled ? day + q.StopAt + (q.StopAt <= q.StartAt ? TimeSpan.FromDays(1) : TimeSpan.Zero) : start.AddMinutes(10);
            if (now >= start && now < end && !(q.LastStart >= start) && !(q.LastStop >= start)) return true;
        }
        return false;
    }

    internal static bool ShouldStop(DownloadQueue q, DateTime now)
    {
        if (!q.ScheduleEnabled || !q.StopEnabled || q.LastStart is not { } started) return false;
        var stop = started.Date + q.StopAt;
        if (stop <= started) stop = stop.AddDays(1);
        return now >= stop;
    }

    // ---------- Encerramento ----------

    public async Task ShutdownAsync()
    {
        lock (_lock) _shuttingDown = true;
        await _timer.DisposeAsync().ConfigureAwait(false);
        await StopAllAsync().ConfigureAwait(false);
        SaveState();
    }

    public void Dispose() => _timer.Dispose();
}
