#pragma warning disable SYSLIB0014 // FtpWebRequest é antigo, mas continua sendo o cliente FTP embutido no .NET.
using System.Net;

namespace Mdm.Core;

internal sealed class FtpDownloader(DownloadItem item, DownloadManager manager)
{
    public static FtpWebRequest Create(DownloadItem item, Settings settings, AccountStore accounts, string method)
    {
        var uri = new Uri(item.Url);
        var tls = uri.Scheme == "ftps";
        if (tls) uri = new UriBuilder(uri) { Scheme = "ftp", Port = uri.Port > 0 ? uri.Port : 21 }.Uri;
        var request = (FtpWebRequest)WebRequest.Create(uri);
        request.Method = method;
        request.EnableSsl = tls;
        request.UseBinary = true;
        request.UsePassive = true;
        request.KeepAlive = false;
        request.Proxy = null;
        request.Timeout = request.ReadWriteTimeout = settings.TimeoutSeconds * 1000;
        if (!string.IsNullOrEmpty(item.Username)) request.Credentials = new NetworkCredential(item.Username, item.Password ?? "");
        else if (uri.UserInfo.Length > 0)
        {
            var info = uri.UserInfo.Split(':', 2);
            request.Credentials = new NetworkCredential(Uri.UnescapeDataString(info[0]), info.Length > 1 ? Uri.UnescapeDataString(info[1]) : "");
        }
        else request.Credentials = accounts.CredentialFor(uri.Host) ?? new NetworkCredential("anonymous", "anonymous@");
        return request;
    }

    public static async Task<long> GetSizeAsync(DownloadItem item, Settings settings, AccountStore accounts)
    {
        try
        {
            using var r = (FtpWebResponse)await Create(item, settings, accounts, WebRequestMethods.Ftp.GetFileSize).GetResponseAsync().ConfigureAwait(false);
            return r.ContentLength;
        }
        catch (WebException ex)
        {
            Translate(ex, item);
            return -1; // Servidor sem o comando SIZE.
        }
    }

    private static void Translate(WebException ex, DownloadItem item)
    {
        if (ex.Response is not FtpWebResponse r) throw new IOException(F("Falha na conexão FTP: {0}", ex.Message), ex);
        if (r.StatusCode is FtpStatusCode.NotLoggedIn or FtpStatusCode.NeedLoginAccount) throw new AuthRequiredException(new Uri(item.Url).Host);
        if (r.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable && r.StatusDescription?.Contains("SIZE", StringComparison.OrdinalIgnoreCase) != true)
            throw new DownloadException(T("Arquivo não encontrado no servidor FTP"));
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var retries = manager.Settings.Retries;
        for (var failures = 0; ;)
        {
            var before = item.DownloadedBytes;
            try { await Task.Run(() => TransferAsync(ct), ct).ConfigureAwait(false); return; }
            catch (Exception ex) when (ex is IOException or WebException && !ct.IsCancellationRequested)
            {
                failures = item.DownloadedBytes > before ? 1 : failures + 1;
                if (failures > retries) throw new DownloadException(F("Falha na conexão FTP: {0}", ex.Message), ex);
                lock (item.SegLock) if (item.LiveSegments.Count > 0) item.LiveSegments[0].State = T("Reconectando...");
                await Task.Delay(HttpSession.Backoff(failures, ex), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task TransferAsync(CancellationToken ct)
    {
        var size = await GetSizeAsync(item, manager.Settings, manager.Accounts).ConfigureAwait(false);
        var resume = item.PartPath is not null && File.Exists(item.PartPath) && item.LiveSegments.Count == 1 && size > 0 && size == item.TotalBytes;
        if (!resume)
        {
            if (item.PartPath is null) manager.PreparePartFile(item);
            item.TotalBytes = size;
            item.Resumable = size > 0;
            lock (item.SegLock) item.LiveSegments = [new Segment { End = size }];
        }
        var seg = item.LiveSegments[0];
        if (!seg.Done)
        {
            var request = Create(item, manager.Settings, manager.Accounts, WebRequestMethods.Ftp.DownloadFile);
            request.ContentOffset = seg.Position;
            using var abort = ct.Register(request.Abort);
            try
            {
                seg.State = T("Conectando...");
                using var response = (FtpWebResponse)await request.GetResponseAsync().ConfigureAwait(false);
                await using var stream = response.GetResponseStream();
                FileStream file;
                try
                {
                    file = new FileStream(item.PartPath!, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1 << 17, true);
                    file.SetLength(seg.Position);
                    file.Position = seg.Position;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw HttpDownloader.DiskError(ex); }
                await using var _ = file;
                item.Status = DownloadStatus.Downloading;
                item.Meter.Reset();
                manager.NotifyChanged(item);
                seg.State = T("Recebendo dados...");
                var buffer = new byte[128 * 1024];
                while (true)
                {
                    var chunk = Math.Min(manager.GlobalLimiter.ChunkSize(buffer.Length), item.Limiter.ChunkSize(buffer.Length));
                    var n = await stream.ReadAsync(buffer.AsMemory(0, chunk), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    try { await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false); await file.FlushAsync(ct).ConfigureAwait(false); }
                    catch (IOException ex) { throw HttpDownloader.DiskError(ex); }
                    lock (item.SegLock) seg.Position += n;
                    item.Meter.Add(n);
                    await manager.GlobalLimiter.WaitAsync(n, ct).ConfigureAwait(false);
                    await item.Limiter.WaitAsync(n, ct).ConfigureAwait(false);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (WebException ex) { Translate(ex, item); throw; }
            if (size > 0 && !seg.Done) throw new IOException(T("a conexão foi encerrada antes do fim"));
        }
        lock (item.SegLock) seg.End = seg.Position;
        item.TotalBytes = seg.Position;
    }
}
