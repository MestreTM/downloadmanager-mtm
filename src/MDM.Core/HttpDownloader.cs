using System.Net;
using Microsoft.Win32.SafeHandles;

namespace Mdm.Core;

internal sealed class SwitchToHlsException : Exception;

/// <summary>
/// Download em várias conexões com divisão dinâmica: quando uma conexão termina o seu trecho,
/// ela assume metade do maior trecho que ainda falta, como o IDM faz.
/// </summary>
internal sealed class HttpDownloader(DownloadItem item, DownloadManager manager, HttpSession http)
{
    private const int MinSplit = 512 * 1024;
    private const int BufferSize = 128 * 1024;

    private readonly int _retries = manager.Settings.Retries;
    private Uri _source = new(item.Url);
    private Uri? _resolved;
    private SafeFileHandle _file = null!;
    private int _workers;
    private Exception? _fatal;

    public async Task RunAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await RunOnceAsync(ct).ConfigureAwait(false); return; }
            catch (RestartException) when (attempt == 0) { Reset(); }
            catch (RestartException) { throw new DownloadException(T("O servidor mudou o arquivo durante o download")); }
        }
    }

    private void Reset()
    {
        lock (item.SegLock) item.LiveSegments = [];
        item.TotalBytes = -1;
        item.Resumable = false;
        item.ETag = null;
        item.LastModified = null;
        _resolved = null;
        _fatal = null;
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var resume = item is { Resumable: true, TotalBytes: > 0, PartPath: { } p } && File.Exists(p) && new FileInfo(p).Length == item.TotalBytes && item.LiveSegments.Count > 0;
        HttpResponseMessage? first = null;
        if (!resume)
        {
            Reset();
            first = await http.RetryAsync(() => OpenFreshAsync(ct), _retries, ct).ConfigureAwait(false);
        }

        try
        {
            if (!resume) manager.PreparePartFile(item);
            using (_file = OpenPart(resume))
            {
                Segment? seg0 = null;
                var workers = item.Resumable ? Math.Clamp(item.Connections > 0 ? item.Connections : manager.Settings.Connections, 1, 32) : 1;
                lock (item.SegLock)
                {
                    if (!resume) item.LiveSegments = Plan(item.TotalBytes, workers);
                    foreach (var s in item.LiveSegments) { s.Busy = false; s.State = ""; }
                    if (first is not null) { seg0 = item.LiveSegments[0]; seg0.Busy = true; }
                }

                item.Status = DownloadStatus.Downloading;
                item.Meter.Reset();
                manager.NotifyChanged(item);

                _workers = workers;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var firstResponse = first;
                first = null;
                await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Task.Run(() => WorkerAsync(i == 0 ? seg0 : null, i == 0 ? firstResponse : null, cts), CancellationToken.None))).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                if (_fatal is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_fatal);

                lock (item.SegLock)
                {
                    if (item.LiveSegments.Any(s => !s.Done)) throw new DownloadException(T("O download terminou incompleto"));
                    if (item.TotalBytes < 0) item.TotalBytes = item.LiveSegments[0].Position;
                }
                RandomAccess.SetLength(_file, item.TotalBytes);
                NativeMethods.SetSparse(_file, false);
            }
        }
        finally { first?.Dispose(); }
    }

    private static List<Segment> Plan(long total, int workers)
    {
        if (total < 0) return [new Segment()];
        if (total == 0) return [new Segment { End = 0 }];
        var count = (int)Math.Clamp(total / MinSplit, 1, workers);
        return [.. Enumerable.Range(0, count).Select(i => new Segment { Start = total * i / count, Position = total * i / count, End = total * (i + 1) / count })];
    }

    private SafeFileHandle OpenPart(bool resume)
    {
        try
        {
            var handle = File.OpenHandle(item.PartPath!, resume ? FileMode.Open : FileMode.Create, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
            if (!resume && item.TotalBytes > 0)
            {
                NativeMethods.SetSparse(handle, true);
                RandomAccess.SetLength(handle, item.TotalBytes);
            }
            return handle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw DiskError(ex); }
    }

    /// <summary>Primeira conexão: descobre nome, tamanho e se o servidor permite retomar. O corpo é aproveitado.</summary>
    private async Task<HttpResponseMessage> OpenFreshAsync(CancellationToken ct)
    {
        while (true)
        {
            var (response, uri) = await OpenWithRangeFallbackAsync(http, _source, ct).ConfigureAwait(false);
            try { HttpSession.EnsureSuccess(response, uri); }
            catch (HttpStatusException ex) when (ex.LinkProblem && TryAlternateSource()) { continue; }

            var info = ResponseInfo.From(response);
            if (!item.AutoName && FileNames.IsUnexpectedPage(item.FileName, response.Content.Headers) || FileNames.IsUnexpectedPage(FileNames.FromUrl(_source), response.Content.Headers))
            {
                response.Dispose();
                if (TryAlternateSource()) continue;
                throw UnexpectedPage();
            }
            if (Hls.IsPlaylist(uri, response.Content.Headers.ContentType?.MediaType)) { response.Dispose(); throw new SwitchToHlsException(); }

            if (item.AutoName) manager.ApplyServerName(item, FileNames.FromResponse(uri, response.Content.Headers));
            _resolved = uri;
            item.TotalBytes = info.Total;
            item.Resumable = info.Resumable;
            item.ETag = info.ETag;
            item.LastModified = info.LastModified;
            return response;
        }
    }

    internal static async Task<(HttpResponseMessage, Uri)> OpenWithRangeFallbackAsync(HttpSession http, Uri uri, CancellationToken ct)
    {
        var (response, final) = await http.GetAsync(uri, 0, null, ct).ConfigureAwait(false);
        // Arquivo vazio (416) ou servidores que rejeitam o cabeçalho Range.
        if ((int)response.StatusCode is 416 or 400 or 405 or 406 or 501)
        {
            response.Dispose();
            (response, final) = await http.GetAsync(uri, null, null, ct).ConfigureAwait(false);
        }
        return (response, final);
    }

    private static DownloadException UnexpectedPage() =>
        new(T("O servidor enviou uma página em vez do arquivo. O link expirou ou é preciso fazer login no site"));

    private bool TryAlternateSource()
    {
        if (item.OriginalUrl is not { } alt || !Uri.TryCreate(alt, UriKind.Absolute, out var uri) || uri == _source) return false;
        lock (item.SegLock)
        {
            _source = uri;
            _resolved = null;
            item.Url = alt;
            item.OriginalUrl = null;
        }
        return true;
    }

    private async Task<HttpResponseMessage> OpenSegmentAsync(Segment seg, CancellationToken ct)
    {
        seg.State = T("Conectando...");
        var target = _resolved ?? _source;
        var (response, uri) = item.Resumable
            ? await http.GetAsync(target, seg.Position, seg.End, ct).ConfigureAwait(false)
            : await http.GetAsync(target, null, null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { response.Dispose(); throw Changed(); }
        HttpSession.EnsureSuccess(response, uri);
        try
        {
            if (FileNames.IsUnexpectedPage(item.FileName, response.Content.Headers)) throw UnexpectedPage();
            var info = ResponseInfo.From(response);
            if (item.Resumable)
            {
                if (response.StatusCode != HttpStatusCode.PartialContent)
                {
                    if (info.Total >= 0 && info.Total != item.TotalBytes) throw Changed();
                    throw new RangeIgnoredException();
                }
                if (response.Content.Headers.ContentRange?.From != seg.Position) throw new RangeIgnoredException();
            }
            if (info.Total >= 0 && item.TotalBytes >= 0 && info.Total != item.TotalBytes) throw Changed();
            // CDNs podem variar só o ETag entre servidores; só considera mudança quando a data também difere.
            if (item.Resumable && item.ETag is not null && info.ETag is not null && item.ETag != info.ETag && item.LastModified != info.LastModified) throw Changed();
            _resolved = uri;
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private static DownloadException Changed() => new(T("O arquivo mudou no servidor. Use \"Baixar novamente\" para recomeçar"));

    private async Task WorkerAsync(Segment? seg, HttpResponseMessage? response, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            while (true)
            {
                seg ??= Acquire();
                if (seg is null) return;
                var failures = 0;
                while (!seg.Done)
                {
                    var before = seg.Position;
                    try
                    {
                        response ??= await OpenSegmentAsync(seg, ct).ConfigureAwait(false);
                        await PumpAsync(seg, response, ct).ConfigureAwait(false);
                    }
                    catch (RangeIgnoredException)
                    {
                        if (TryRetire(seg)) return;
                        throw new RestartException();
                    }
                    catch (HttpStatusException ex) when (ex.MayBeConnectionLimit && TryRetire(seg)) { return; }
                    catch (HttpStatusException ex) when (ex.LinkProblem && !ct.IsCancellationRequested)
                    {
                        // O endereço resolvido (CDN) pode ter vencido: tenta de novo a partir do link de origem.
                        if (++failures > _retries) throw;
                        if (_resolved is not null && _resolved != _source) _resolved = null;
                        else if (!TryAlternateSource()) throw;
                        await Task.Delay(300, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (HttpSession.IsTransient(ex) && !ct.IsCancellationRequested)
                    {
                        if (!item.Resumable) lock (item.SegLock) seg.Position = seg.Start;
                        else if (seg.Position > before) failures = 0;
                        if (++failures > _retries) throw;
                        var wait = HttpSession.Backoff(failures, ex);
                        seg.State = F("Sem resposta. Nova tentativa em {0:0} s ({1}/{2})", wait.TotalSeconds, failures, _retries);
                        if (failures >= 3) _resolved = null;
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        response?.Dispose();
                        response = null;
                    }
                }
                seg.State = T("Concluído");
                lock (item.SegLock) seg.Busy = false;
                seg = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _fatal, ex, null);
            cts.Cancel();
        }
        finally { response?.Dispose(); }
    }

    /// <summary>Pega um trecho livre ou divide o maior trecho em andamento. Nulo = não há mais trabalho.</summary>
    private Segment? Acquire()
    {
        lock (item.SegLock)
        {
            var list = item.LiveSegments;
            var free = list.Find(s => !s.Busy && !s.Done);
            if (free is null && item.Resumable && list.Where(s => s.Busy).MaxBy(s => s.Remaining) is { } victim && victim.Remaining >= 2 * MinSplit)
            {
                var middle = victim.Position + victim.Remaining / 2;
                free = new Segment { Start = middle, Position = middle, End = victim.End };
                victim.End = middle;
                list.Insert(list.IndexOf(victim) + 1, free);
            }
            if (free is null) _workers--;
            else free.Busy = true;
            return free;
        }
    }

    /// <summary>O servidor recusou esta conexão extra: devolve o trecho e segue com as que restam.</summary>
    private bool TryRetire(Segment seg)
    {
        lock (item.SegLock)
        {
            if (_workers <= 1) return false;
            _workers--;
            seg.Busy = false;
            seg.State = "";
            return true;
        }
    }

    private async Task PumpAsync(Segment seg, HttpResponseMessage response, CancellationToken ct)
    {
        seg.State = T("Recebendo dados...");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[BufferSize];
        while (true)
        {
            var chunk = Math.Min(manager.GlobalLimiter.ChunkSize(BufferSize), item.Limiter.ChunkSize(BufferSize));
            var n = await http.ReadAsync(stream, buffer.AsMemory(0, chunk), readCts, ct).ConfigureAwait(false);
            if (n == 0)
            {
                lock (item.SegLock)
                {
                    if (seg.End < 0) seg.End = seg.Position;
                    if (seg.Done) return;
                }
                throw new IOException(T("A conexão foi encerrada antes do fim"));
            }

            long position;
            lock (item.SegLock)
            {
                position = seg.Position;
                if (seg.End >= 0) n = (int)Math.Min(n, seg.End - position);
            }
            if (n > 0)
            {
                try { await RandomAccess.WriteAsync(_file, buffer.AsMemory(0, n), position, ct).ConfigureAwait(false); }
                catch (IOException ex) { throw DiskError(ex); }
                lock (item.SegLock) seg.Position = position + n;
                item.Meter.Add(n);
            }
            if (seg.Done) return;
            await manager.GlobalLimiter.WaitAsync(n, ct).ConfigureAwait(false);
            await item.Limiter.WaitAsync(n, ct).ConfigureAwait(false);
        }
    }

    internal static DownloadException DiskError(Exception ex) => new((ex.HResult & 0xFFFF) switch
    {
        0x70 or 0x27 => T("Não há espaço suficiente no disco"),
        0xDF => T("O arquivo é grande demais para este disco (formato FAT32 aceita até 4 GB)"),
        0x05 => T("Sem permissão para gravar nesta pasta"),
        0x20 => T("O arquivo está sendo usado por outro programa"),
        _ => F("Erro ao gravar no disco: {0}", ex.Message),
    }, ex);

    private sealed class RestartException : Exception;
    private sealed class RangeIgnoredException : Exception;
}

internal readonly record struct ResponseInfo(long Total, bool Resumable, string? ETag, DateTimeOffset? LastModified)
{
    public static ResponseInfo From(HttpResponseMessage r)
    {
        var range = r.Content.Headers.ContentRange;
        var partial = r.StatusCode == HttpStatusCode.PartialContent;
        var total = partial ? range?.Length ?? -1 : r.Content.Headers.ContentLength ?? -1;
        return new(total, partial && range?.From is not null && total > 0, r.Headers.ETag?.Tag, r.Content.Headers.LastModified);
    }
}
