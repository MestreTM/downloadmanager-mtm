using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mdm.Tests;

public sealed class TestServer : IAsyncLifetime
{
    private WebApplication _app = null!;
    private int _active;
    public int MaxActive;
    public string Base = "";
    public int Port;
    public byte[] Data = null!;
    public readonly ConcurrentQueue<(string Path, string Host, string? Cookie, string? Auth, string? Range)> Requests = new();
    public readonly ConcurrentDictionary<string, int> Hits = new();
    public byte[] HlsPlain = null!;
    public int SplitDelay;

    public async ValueTask InitializeAsync()
    {
        Data = new byte[24 * 1024 * 1024 + 123];
        new Random(7).NextBytes(Data);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => { k.Listen(IPAddress.Any, 0); k.Limits.MinResponseDataRate = null; });
        _app = builder.Build();
        _app.Use(async (ctx, next) =>
        {
            var r = ctx.Request;
            Requests.Enqueue((r.Path, r.Host.Host, r.Headers.Cookie, r.Headers.Authorization, r.Headers.Range));
            Hits.AddOrUpdate(r.Path, 1, (_, v) => v + 1);
            var a = Interlocked.Increment(ref _active);
            int seen; while (a > (seen = MaxActive) && Interlocked.CompareExchange(ref MaxActive, a, seen) != seen) { }
            try { await next(); } catch (OperationCanceledException) { } finally { Interlocked.Decrement(ref _active); }
        });

        _app.MapGet("/file/{name}", (HttpContext c) => Send(c, Data));
        _app.MapGet("/slow/{name}", (HttpContext c) => Send(c, Data, delayMs: 15));
        _app.MapGet("/norange/{name}", async (HttpContext c) => { c.Response.ContentLength = Data.Length; await c.Response.Body.WriteAsync(Data); });
        _app.MapGet("/chunked/{name}", async (HttpContext c) => { for (var i = 0; i < 40; i++) { await c.Response.Body.WriteAsync(Data.AsMemory(i * 65536, 65536)); await c.Response.Body.FlushAsync(); } });
        _app.MapGet("/empty/{name}", (HttpContext c) => { if (c.Request.Headers.Range.Count > 0) c.Response.StatusCode = 416; else c.Response.ContentLength = 0; });
        _app.MapGet("/flaky/{name}", (HttpContext c) => Send(c, Data, abortAfter: 900_000));
        _app.MapGet("/limit2/{name}", async (HttpContext c) =>
        {
            if (Interlocked.Increment(ref _limited) > 2) { Interlocked.Decrement(ref _limited); c.Response.StatusCode = 503; return; }
            try { await Send(c, Data, delayMs: 5); } finally { Interlocked.Decrement(ref _limited); }
        });
        // Aceita Range só na primeira requisição.
        _app.MapGet("/firstonly/{name}", async (HttpContext c) =>
        {
            if (Hits[c.Request.Path] == 1) { await Send(c, Data, delayMs: 5); return; }
            c.Response.ContentLength = Data.Length; await c.Response.Body.WriteAsync(Data);
        });
        _app.MapGet("/basic/{name}", (HttpContext c) =>
        {
            if (c.Request.Headers.Authorization == "Basic " + Convert.ToBase64String("maria:s3nha"u8)) return Send(c, Data);
            c.Response.StatusCode = 401; c.Response.Headers.WWWAuthenticate = "Basic realm=\"x\""; return Task.CompletedTask;
        });
        _app.MapGet("/cookie/{name}", (HttpContext c) =>
        {
            if (c.Request.Cookies["sessao"] == "abc") return Send(c, Data);
            c.Response.ContentType = "text/html"; return c.Response.WriteAsync("<html>Faça login</html>");
        });
        _app.MapGet("/redir/{name}", (HttpContext c) => { c.Response.Headers.SetCookie = "sessao=abc; Path=/"; c.Response.Redirect("/cookie/final.zip"); });
        _app.MapGet("/cross/{name}", (HttpContext c) => c.Response.Redirect($"http://localhost:{Port}/file/cross.bin"));
        _app.MapGet("/expired/{name}", (HttpContext c) => { c.Response.StatusCode = 403; });
        _app.MapGet("/disposition", (HttpContext c) => { c.Response.Headers.ContentDisposition = "attachment; filename=\"x.zip\"; filename*=UTF-8''Relat%C3%B3rio%20final.zip"; return Send(c, Data); });
        _app.MapGet("/versioned/{name}", (HttpContext c) => Send(c, Hits["/version"] > 0 ? Data[..^500] : Data, delayMs: 15));
        MapHls();

        await _app.StartAsync();
        Port = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1")).Port;
        Base = $"http://127.0.0.1:{Port}";
        Hits["/version"] = 0;
    }

    private int _limited;

    private static async Task Send(HttpContext c, byte[] data, int delayMs = 0, long abortAfter = long.MaxValue)
    {
        long from = 0, to = data.Length;
        var range = c.Request.GetTypedHeaders().Range?.Ranges.FirstOrDefault();
        c.Response.Headers.ETag = $"\"{data.Length}\"";
        if (range is not null)
        {
            from = range.From ?? 0; to = (range.To ?? data.Length - 1) + 1;
            if (from >= data.Length) { c.Response.StatusCode = 416; return; }
            to = Math.Min(to, data.Length);
            c.Response.StatusCode = 206;
            c.Response.Headers.ContentRange = $"bytes {from}-{to - 1}/{data.Length}";
        }
        c.Response.ContentType = "application/octet-stream";
        c.Response.ContentLength = to - from;
        long sent = 0;
        while (from < to && !c.RequestAborted.IsCancellationRequested)
        {
            var n = (int)Math.Min(64 * 1024, to - from);
            await c.Response.Body.WriteAsync(data.AsMemory((int)from, n), c.RequestAborted);
            from += n; sent += n;
            if (sent > abortAfter && from < to) { await c.Response.Body.FlushAsync(); c.Abort(); return; }
            if (delayMs > 0) { await c.Response.Body.FlushAsync(); await Task.Delay(delayMs, c.RequestAborted); }
        }
    }

    private void MapHls()
    {
        var key = RandomNumberGenerator.GetBytes(16);
        var plain = Enumerable.Range(0, 6).Select(i => Data[(i * 100_000)..((i + 1) * 100_000)]).ToArray();
        HlsPlain = [.. plain.SelectMany(p => p)];
        _app.MapGet("/hls/master.m3u8", () => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=5200000,RESOLUTION=1920x1080,CODECS=\"avc1,mp4a\"\nhigh.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=700000,AVERAGE-BANDWIDTH=600000,RESOLUTION=360x640\ntall.m3u8\n");
        foreach (var name in new[] { "high", "tall" }) _app.MapGet($"/hls/{name}.m3u8", () => "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n" + string.Concat(Enumerable.Range(0, 6).Select(i => $"#EXTINF:4,\nseg{i}.ts\n")) + "#EXT-X-ENDLIST\n");
        _app.MapGet("/hls/live.m3u8", () => "#EXTM3U\n#EXTINF:4,\nseg0.ts\n");
        _app.MapGet("/hls/drm.m3u8", () => "#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://x\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n");
        // Áudio e imagem separados, em fMP4. O relógio começa em 10 s, como nas transmissões reais.
        _app.MapGet("/hls/split.m3u8", () => "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"ac3\",URI=\"nada.m3u8\"\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aac\",NAME=\"en\",URI=\"nada.m3u8\"\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aac\",NAME=\"pt\",DEFAULT=YES,URI=\"soun.m3u8\"\n"
            + "#EXT-X-STREAM-INF:BANDWIDTH=900000,CODECS=\"avc1,ac-3\",AUDIO=\"ac3\"\nvide.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=800000,CODECS=\"avc1,mp4a.40.2\",AUDIO=\"aac\"\nvide.m3u8\n");
        foreach (var kind in new[] { "vide", "soun" })
        {
            _app.MapGet($"/hls/{kind}.m3u8", () => $"#EXTM3U\n#EXT-X-MAP:URI=\"{kind}-init.mp4\"\n" + string.Concat(Enumerable.Range(0, SplitMedia.Segments).Select(i => $"#EXTINF:2,\n{kind}-{i}.m4s\n")) + "#EXT-X-ENDLIST\n");
            _app.MapGet($"/hls/{kind}-init.mp4", () => Results.Bytes(SplitMedia.Init(kind)));
            _app.MapGet($"/hls/{kind}-{{i:int}}.m4s", async (int i) => { await Task.Delay(SplitDelay); return Results.Bytes(SplitMedia.Segment(kind, i)); });
        }
        _app.MapGet("/hls/key.bin", () => Results.Bytes(key));
        _app.MapGet("/hls/seg{i:int}.ts", (int i) =>
        {
            using var aes = Aes.Create(); aes.Key = key;
            var iv = new byte[16]; iv[15] = (byte)(5 + i);
            return Results.Bytes(aes.EncryptCbc(plain[i], iv), "video/mp2t");
        });
    }

    public async ValueTask DisposeAsync() { await _app.StopAsync(new CancellationToken(true)); await _app.DisposeAsync(); }
}

/// <summary>Servidor FTP mínimo (modo passivo, REST, SIZE) para exercitar o cliente.</summary>
public sealed class MiniFtp : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _data;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public readonly ConcurrentQueue<string> Commands = new();

    public MiniFtp(byte[] data) { _data = data; _listener.Start(); _ = AcceptAsync(); }

    private async Task AcceptAsync()
    {
        try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); } catch (Exception) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            var s = client.GetStream();
            using var reader = new StreamReader(s, Encoding.ASCII);
            async Task Say(string m) => await s.WriteAsync(Encoding.ASCII.GetBytes(m + "\r\n"));
            await Say("220 ok");
            long rest = 0; TcpListener? data = null; var user = "";
            while (await reader.ReadLineAsync() is { } line)
            {
                Commands.Enqueue(line);
                var cmd = line.Split(' ')[0].ToUpperInvariant(); var arg = line.Contains(' ') ? line[(line.IndexOf(' ') + 1)..] : "";
                switch (cmd)
                {
                    case "USER": user = arg; await Say("331 senha"); break;
                    case "PASS": await Say(user == "joao" && arg == "123" ? "230 ok" : "530 negado"); break;
                    case "SIZE": await Say("213 " + _data.Length); break;
                    case "REST": rest = long.Parse(arg); await Say("350 ok"); break;
                    case "EPSV": data = new TcpListener(IPAddress.Loopback, 0); data.Start(); await Say($"229 ok (|||{((IPEndPoint)data.LocalEndpoint).Port}|)"); break;
                    case "PASV": data = new TcpListener(IPAddress.Loopback, 0); data.Start(); var p = ((IPEndPoint)data.LocalEndpoint).Port; await Say($"227 ok (127,0,0,1,{p / 256},{p % 256})"); break;
                    case "RETR":
                        await Say("150 enviando");
                        using (var d = await data!.AcceptTcpClientAsync())
                            for (var o = rest; o < _data.Length; o += 65536) { await d.GetStream().WriteAsync(_data.AsMemory((int)o, (int)Math.Min(65536, _data.Length - o))); await Task.Delay(2); }
                        data.Stop(); rest = 0; await Say("226 fim"); break;
                    case "QUIT": await Say("221 tchau"); return;
                    case "PWD": await Say("257 \"/\""); break;
                    default: await Say("200 ok"); break;
                }
            }
        }
        catch (Exception) { }
    }

    public void Dispose() => _listener.Stop();
}
