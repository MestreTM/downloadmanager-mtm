using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Mdm.Core;

public sealed record HlsVariant(string Label, string Url, long Bandwidth, string? AudioUrl = null)
{
    /// <summary>Taxa média informada pelo site (0 se não houver) e o tamanho aproximado que ela dá.</summary>
    public long AverageBandwidth { get; init; }
    public long Size { get; init; } = -1;
}

internal sealed record HlsPart(Uri Uri, long? From, long? To, Uri? Key, byte[]? Iv, bool IsInit, int Group, double Duration);

/// <summary>Leitura de playlists HLS (.m3u8). Conteúdo com DRM é recusado.</summary>
internal static partial class Hls
{
    [GeneratedRegex(@"([A-Z0-9-]+)=(""[^""]*""|[^,]*)")]
    private static partial Regex Attributes();

    public static bool IsPlaylist(Uri uri, string? mime) =>
        mime?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true || uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> Attr(string line)
    {
        var map = new Dictionary<string, string>();
        foreach (Match m in Attributes().Matches(line[(line.IndexOf(':') + 1)..])) map[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return map;
    }

    private static string[] Lines(string text)
    {
        if (!text.TrimStart('\uFEFF', ' ', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal)) throw new DownloadException(T("A lista de vídeo recebida não é válida"));
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static bool IsMaster(string text) => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static List<HlsVariant> ParseMaster(string text, Uri baseUri)
    {
        var lines = Lines(text);
        // Áudio em lista própria: fica com a faixa padrão de cada grupo. Sem URI, o áudio já vem junto com a imagem.
        var audio = lines.Where(l => l.StartsWith("#EXT-X-MEDIA:")).Select(Attr).Where(a => a.GetValueOrDefault("TYPE") == "AUDIO")
            .GroupBy(a => a.GetValueOrDefault("GROUP-ID", ""))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.GetValueOrDefault("DEFAULT") == "YES").ThenByDescending(a => a.GetValueOrDefault("AUTOSELECT") == "YES").First().GetValueOrDefault("URI"));
        var variants = new List<(HlsVariant Variant, bool Aac)>();
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:")) continue;
            var a = Attr(lines[i]);
            var next = Array.FindIndex(lines, i + 1, l => !l.StartsWith('#'));
            if (next < 0) break;
            var url = new Uri(baseUri, lines[next]).AbsoluteUri;
            var sound = audio.GetValueOrDefault(a.GetValueOrDefault("AUDIO", "")) is { Length: > 0 } u ? new Uri(baseUri, u).AbsoluteUri : null;
            var bandwidth = long.TryParse(a.GetValueOrDefault("BANDWIDTH"), out var b) ? b : 0;
            // O lado menor dá nome à qualidade: um vídeo em pé de 1080x1920 é 1080p.
            int? height = a.GetValueOrDefault("RESOLUTION")?.Split('x') is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var tall) ? Math.Min(width, tall) : null;
            _ = long.TryParse(a.GetValueOrDefault("AVERAGE-BANDWIDTH"), out var average);
            var rate = (bandwidth / 1_000_000.0).ToString("0.0", CultureInfo.CurrentCulture) + " Mbps";
            variants.Add((new(height is null ? rate : $"{height}p ({rate})", url, bandwidth, sound == url ? null : sound) { AverageBandwidth = average }, a.GetValueOrDefault("CODECS")?.Contains("mp4a") != false));
        }
        if (variants.Count == 0) throw new DownloadException(T("Nenhuma qualidade de vídeo encontrada"));
        // A mesma imagem pode aparecer com vários áudios: AAC toca em qualquer lugar, AC-3 não.
        return [.. variants.OrderByDescending(v => v.Aac).Select(v => v.Variant).DistinctBy(v => v.Url).OrderByDescending(v => v.Bandwidth)];
    }

    /// <summary>A qualidade pedida pela extensão ou, sem ela, a melhor. Endereços assinados podem mudar só depois do "?".</summary>
    public static HlsVariant Choose(List<HlsVariant> variants, string? wanted) => wanted is null ? variants[0]
        : variants.Find(v => v.Url == wanted) ?? variants.Find(v => v.Url.Split('?')[0] == wanted.Split('?')[0]) ?? variants[0];

    public static List<HlsPart> ParseMedia(string text, Uri baseUri)
    {
        var lines = Lines(text);
        if (!lines.Contains("#EXT-X-ENDLIST")) throw new DownloadException(T("Este vídeo é uma transmissão ao vivo e não pode ser baixado"));
        var parts = new List<HlsPart>();
        long sequence = 0, nextOffset = 0;
        var group = 0;
        double duration = 0;
        Uri? key = null;
        byte[]? explicitIv = null;
        (long From, long To)? range = null;

        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:")) sequence = long.Parse(line[22..], CultureInfo.InvariantCulture);
            else if (line == "#EXT-X-DISCONTINUITY") group++;
            else if (line.StartsWith("#EXTINF:")) duration = double.TryParse(line[8..].Split(',')[0], CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;
            else if (line.StartsWith("#EXT-X-KEY:"))
            {
                var a = Attr(line);
                var method = a.GetValueOrDefault("METHOD");
                if (method == "NONE") { key = null; explicitIv = null; continue; }
                if (method != "AES-128" || a.GetValueOrDefault("KEYFORMAT", "identity") != "identity" || !a.TryGetValue("URI", out var keyUri))
                    throw new DownloadException(T("Este vídeo é protegido por DRM e não pode ser baixado"));
                key = new Uri(baseUri, keyUri);
                explicitIv = a.TryGetValue("IV", out var iv) ? Convert.FromHexString(iv[2..].PadLeft(32, '0')) : null;
            }
            else if (line.StartsWith("#EXT-X-MAP:"))
            {
                var a = Attr(line);
                (long, long)? r = null;
                if (a.TryGetValue("BYTERANGE", out var br)) { var (len, off) = ByteRange(br, 0); r = (off, off + len); }
                parts.Add(new(new Uri(baseUri, a["URI"]), r?.Item1, r?.Item2, key, explicitIv, true, group, 0));
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:"))
            {
                var (len, off) = ByteRange(line[17..], nextOffset);
                range = (off, off + len);
                nextOffset = off + len;
            }
            else if (!line.StartsWith('#'))
            {
                var iv = explicitIv;
                if (key is not null && iv is null)
                {
                    iv = new byte[16];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
                }
                parts.Add(new(new Uri(baseUri, line), range?.From, range?.To, key, iv, false, group, duration));
                range = null;
                sequence++;
            }
        }
        if (parts.All(p => p.IsInit)) throw new DownloadException(T("A lista de vídeo está vazia"));
        return parts;
    }

    private static (long Length, long Offset) ByteRange(string value, long implicitOffset)
    {
        var at = value.IndexOf('@');
        return at < 0 ? (long.Parse(value, CultureInfo.InvariantCulture), implicitOffset)
            : (long.Parse(value[..at], CultureInfo.InvariantCulture), long.Parse(value[(at + 1)..], CultureInfo.InvariantCulture));
    }
}

internal sealed class HlsDownloader(DownloadItem item, DownloadManager manager, HttpSession http)
{
    public async Task RunAsync(CancellationToken ct)
    {
        var retries = manager.Settings.Retries;
        var source = new Uri(item.VariantUrl ?? item.Url);
        var (text, uri) = await http.RetryAsync(() => http.GetTextAsync(source, ct), retries, ct).ConfigureAwait(false);
        if (Hls.IsMaster(text))
        {
            var best = Hls.Choose(Hls.ParseMaster(text, uri), item.WantedVariant);
            (item.VariantUrl, item.AudioUrl) = (best.Url, best.AudioUrl);
            (text, uri) = await http.RetryAsync(() => http.GetTextAsync(new Uri(item.VariantUrl), ct), retries, ct).ConfigureAwait(false);
        }
        var parts = Hls.ParseMedia(text, uri);
        var videoCount = parts.Count;
        if (item.AudioUrl is { } audioUrl)
        {
            var (audioText, audioUri) = await http.RetryAsync(() => http.GetTextAsync(new Uri(audioUrl), ct), retries, ct).ConfigureAwait(false);
            parts.AddRange(Hls.ParseMedia(audioText, audioUri));
        }
        var separate = parts.Count > videoCount;

        var ext = Path.GetExtension(item.FileName).ToLowerInvariant();
        if (item.PartPath is null)
        {
            var real = separate || parts.Any(p => p.IsInit) ? ".mp4" : ".ts";
            var stem = ext is ".m3u8" or ".mp4" or ".ts" or ".m4s" or ".html" ? Path.GetFileNameWithoutExtension(item.FileName) : item.FileName;
            manager.ApplyServerName(item, FileNames.Sanitize(stem + real));
            manager.PreparePartFile(item);
        }
        else if (item.PartsTotal > 0 && item.PartsTotal != parts.Count) throw new DownloadException(T("O vídeo mudou no servidor. Use \"Baixar novamente\" para recomeçar"));

        var dir = item.PartPath + "s";
        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw HttpDownloader.DiskError(ex); }

        string PartFile(int i) => Path.Combine(dir, $"{i:000000}.seg");
        var pending = new Queue<int>();
        long bytes = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var fi = new FileInfo(PartFile(i));
            if (fi.Exists) bytes += fi.Length; else pending.Enqueue(i);
        }
        Interlocked.Exchange(ref item.HlsBytes, bytes);
        item.PartsTotal = parts.Count;
        item.PartsDone = parts.Count - pending.Count;
        item.Resumable = true;
        item.Status = DownloadStatus.Downloading;
        item.Meter.Reset();
        manager.NotifyChanged(item);

        var keys = new System.Collections.Concurrent.ConcurrentDictionary<Uri, Lazy<Task<byte[]>>>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = Math.Clamp(item.Connections > 0 ? item.Connections : manager.Settings.Connections, 1, 16);
        Exception? fatal = null;

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    int index;
                    lock (pending) if (!pending.TryDequeue(out index)) return;
                    var part = parts[index];
                    var data = await http.RetryAsync(async () => (await http.GetBytesAsync(part.Uri, part.From, part.To, async (n, t) =>
                    {
                        item.Meter.Add(n);
                        await manager.GlobalLimiter.WaitAsync(n, t).ConfigureAwait(false);
                        await item.Limiter.WaitAsync(n, t).ConfigureAwait(false);
                    }, cts.Token).ConfigureAwait(false)).Data, retries, cts.Token).ConfigureAwait(false);

                    if (part.Key is not null)
                    {
                        var key = await keys.GetOrAdd(part.Key, k => new(async () =>
                            (await http.RetryAsync(() => http.GetBytesAsync(k, null, null, null, cts.Token, 4096), retries, cts.Token).ConfigureAwait(false)).Data)).Value.ConfigureAwait(false);
                        try
                        {
                            using var aes = Aes.Create();
                            aes.Key = key;
                            data = aes.DecryptCbc(data, part.Iv ?? new byte[16]);
                        }
                        catch (CryptographicException ex) { throw new DownloadException(T("Não foi possível decodificar o vídeo (chave inválida)"), ex); }
                    }

                    try
                    {
                        // Grava com outro nome e renomeia: um .seg existente está sempre completo.
                        await File.WriteAllBytesAsync(PartFile(index) + ".tmp", data, cts.Token).ConfigureAwait(false);
                        File.Move(PartFile(index) + ".tmp", PartFile(index), true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw HttpDownloader.DiskError(ex); }
                    Interlocked.Add(ref item.HlsBytes, data.Length);
                    lock (pending) item.PartsDone++;
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { Interlocked.CompareExchange(ref fatal, ex, null); cts.Cancel(); }
        }, CancellationToken.None))).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (fatal is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fatal);

        item.Status = DownloadStatus.Finishing;
        manager.NotifyChanged(item);
        try
        {
            if (separate)
            {
                List<MuxPart> Pick(int from, int to) => [.. Enumerable.Range(from, to - from).Select(i => new MuxPart(PartFile(i), parts[i].Group, parts[i].Duration))];
                item.TotalBytes = await Task.Run(() => Mp4Muxer.Mux(item.PartPath!, Pick(0, videoCount), Pick(videoCount, parts.Count), dir, ct), CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await using var output = new FileStream(item.PartPath!, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, true);
                for (var i = 0; i < parts.Count; i++)
                {
                    await using var input = File.OpenRead(PartFile(i));
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
                item.TotalBytes = output.Length;
            }
            Directory.Delete(dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw HttpDownloader.DiskError(ex); }
    }
}
