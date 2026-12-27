using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using Mdm.Core;

namespace Mdm.Tests;

internal static class Init
{
    [ModuleInitializer]
    internal static void Run()
    {
        Environment.SetEnvironmentVariable("MDM_DATA_DIR", Path.Combine(Path.GetTempPath(), "mdm-tests-" + Guid.NewGuid().ToString("N")));
        // Números e datas iguais em qualquer computador: os testes comparam textos como "0,7 Mbps".
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
    }
}

// Cada DownloadManager carrega a lista gravada na pasta de dados: classes que a compartilham não podem rodar ao mesmo tempo.
[Collection("pasta de dados")]
public sealed class EngineTests : IClassFixture<TestServer>, IAsyncLifetime
{
    private readonly TestServer _s;
    private readonly DownloadManager _m = new();
    private readonly string _dir = Path.Combine(AppPaths.DataDir, "out-" + Guid.NewGuid().ToString("N"));

    public EngineTests(TestServer s) { _s = s; _s.Requests.Clear(); _s.MaxActive = 0; _m.Settings.Retries = 3; _m.Settings.Proxy = ProxyMode.None; }
    public ValueTask InitializeAsync() => default;
    public async ValueTask DisposeAsync()
    {
        foreach (var i in _m.Items) await _m.RemoveAsync(i, false);
        foreach (var a in _m.Accounts.All) _m.Accounts.Remove(a);
        await _m.ShutdownAsync();
    }

    private DownloadItem New(string path, string name = "a.bin", int connections = 8) => new() { Url = path.Contains("://") ? path : _s.Base + path, FileName = name, Folder = _dir, Connections = connections };

    private async Task<DownloadItem> Run(DownloadItem item, int seconds = 60)
    {
        var done = new TaskCompletionSource();
        void OnFinished(DownloadItem i) { if (i == item) done.TrySetResult(); }
        _m.Finished += OnFinished;
        if (_m.Items.Contains(item)) _m.Start(item); else _m.Add(item, true);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
        _m.Finished -= OnFinished;
        return item;
    }

    private void AssertFile(DownloadItem i, byte[] expected)
    {
        Assert.True(i.Status == DownloadStatus.Completed, $"{i.Status}: {i.Error}");
        Assert.Equal(expected.Length, new FileInfo(i.FullPath).Length);
        Assert.True(expected.AsSpan().SequenceEqual(File.ReadAllBytes(i.FullPath)), "conteúdo diferente");
        Assert.False(File.Exists(i.FullPath + ".mdm"));
    }

    private static async Task Until(Func<bool> condition, int ms = 15000)
    {
        for (var t = 0; t < ms; t += 20) { if (condition()) return; await Task.Delay(20); }
        Assert.Fail("tempo esgotado");
    }

    [Fact] public async Task VariasConexoes()
    {
        var i = await Run(New("/slow/a.bin"));
        AssertFile(i, _s.Data);
        Assert.InRange(_s.MaxActive, 6, 9);
        Assert.Contains("ZoneId=3", File.ReadAllText(i.FullPath + ":Zone.Identifier"));
    }

    [Fact] public async Task TrintaEDuasConexoesRapidas() { for (var n = 0; n < 5; n++) AssertFile(await Run(New("/file/a.bin", $"f{n}.bin", 32)), _s.Data); }
    [Fact] public async Task SemSuporteARetomar() { var i = await Run(New("/norange/a.bin")); AssertFile(i, _s.Data); Assert.False(i.Resumable); }
    [Fact] public async Task TamanhoDesconhecido() => AssertFile(await Run(New("/chunked/a.bin")), _s.Data[..(40 * 65536)]);
    [Fact] public async Task ArquivoVazio() => AssertFile(await Run(New("/empty/a.bin")), []);
    [Fact] public async Task ConexaoQueCai() => AssertFile(await Run(New("/flaky/a.bin", connections: 4), 120), _s.Data);
    [Fact] public async Task ServidorLimitaConexoes() => AssertFile(await Run(New("/limit2/a.bin")), _s.Data);
    [Fact] public async Task ServidorIgnoraRangeNasDemais() => AssertFile(await Run(New($"/firstonly/{Guid.NewGuid():N}.bin")), _s.Data);

    [Fact] public async Task PausarFecharEContinuar()
    {
        var i = New("/slow/a.bin");
        _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 5_000_000);
        await _m.StopAsync(i);
        Assert.Equal(DownloadStatus.Paused, i.Status);
        var got = i.DownloadedBytes;
        _m.SaveState();
        // Simula reabrir o programa: o estado vem do disco.
        using var again = new DownloadManager();
        var loaded = again.Items.Single(x => x.Id == i.Id);
        Assert.Equal(got, loaded.DownloadedBytes);
        _s.Requests.Clear();
        again.Start(loaded);
        await Until(() => !loaded.IsActive, 60000);
        AssertFile(loaded, _s.Data);
        Assert.DoesNotContain(_s.Requests, r => r.Range == "bytes=0-");
        await again.ShutdownAsync();
    }

    [Fact] public async Task PausarVariasVezesComMudancaDeConexoes()
    {
        var i = New("/slow/a.bin", connections: 3);
        _m.Add(i, true);
        for (var n = 1; n <= 5; n++)
        {
            var goal = n * 3_000_000L;
            await Until(() => i.DownloadedBytes > goal || !i.IsActive);
            await _m.StopAsync(i);
            i.Connections = 3 + n * 2;
            _m.Start(i);
        }
        await Until(() => !i.IsActive, 60000);
        AssertFile(i, _s.Data);
    }

    [Fact] public async Task ArquivoMudouNoServidor()
    {
        var i = New("/versioned/a.bin");
        _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 3_000_000);
        await _m.StopAsync(i);
        _s.Hits["/version"] = 1;
        await Run(i);
        Assert.Equal(DownloadStatus.Error, i.Status);
        Assert.Contains("mudou", i.Error);
        await _m.RestartAsync(i);
        await Until(() => !i.IsActive, 60000);
        AssertFile(i, _s.Data[..^500]);
        _s.Hits["/version"] = 0;
    }

    [Fact] public async Task SenhaPedidaEContaSalva()
    {
        var i = await Run(New("/basic/a.bin"));
        Assert.True(i.AuthRequired);
        _m.Accounts.Save(new Account { Site = "127.0.0.1", Username = "maria", Password = "s3nha" });
        AssertFile(await Run(i), _s.Data);
        Assert.DoesNotContain("s3nha", File.ReadAllText(AppPaths.Accounts));
    }

    [Fact] public async Task SenhaDoItem() { var i = New("/basic/a.bin"); i.Username = "maria"; i.Password = "s3nha"; AssertFile(await Run(i), _s.Data); }

    [Fact] public async Task CookiesDoNavegador()
    {
        var i = New("/cookie/a.zip", "a.zip");
        i.Cookies = [new CookieRecord { Name = "sessao", Value = "abc", Domain = "127.0.0.1", HostOnly = true }];
        AssertFile(await Run(i), _s.Data);
    }

    [Fact] public async Task SessaoDaConta()
    {
        _m.Accounts.Save(new Account { Type = AccountType.BrowserSession, Site = "127.0.0.1", Cookies = [new CookieRecord { Name = "sessao", Value = "abc", Domain = "127.0.0.1" }] });
        AssertFile(await Run(New("/cookie/a.zip", "a.zip")), _s.Data);
    }

    [Fact] public async Task PaginaNoLugarDoArquivo()
    {
        var i = await Run(New("/cookie/a.zip", "a.zip"));
        Assert.Equal(DownloadStatus.Error, i.Status);
        Assert.Contains("página", i.Error);
    }

    [Fact] public async Task CookieGravadoNoRedirecionamento() => AssertFile(await Run(New("/redir/a.zip", "a.zip")), _s.Data);

    [Fact] public async Task NaoVazaCookieNemSenhaParaOutroSite()
    {
        var i = New("/cross/a.bin");
        i.Username = "maria"; i.Password = "s3nha";
        i.Cookies = [new CookieRecord { Name = "sessao", Value = "segredo", Domain = "127.0.0.1", HostOnly = true }];
        AssertFile(await Run(i), _s.Data);
        Assert.Contains(_s.Requests, r => r.Host == "127.0.0.1" && r.Cookie == "sessao=segredo");
        Assert.All(_s.Requests.Where(r => r.Host == "localhost"), r => { Assert.Null(r.Cookie); Assert.Null(r.Auth); });
    }

    [Fact] public async Task LinkVencidoUsaOriginal() { var i = New("/expired/a.bin"); i.OriginalUrl = _s.Base + "/file/a.bin"; AssertFile(await Run(i), _s.Data); }
    [Fact] public async Task ErroClaroSemLoopInfinito() { var i = await Run(New("/naoexiste/a.bin"), 20); Assert.Contains("404", i.Error); }

    [Fact] public async Task NomeAutomaticoECategoria()
    {
        var i = New("/disposition", "x"); i.AutoName = true; i.Folder = _m.Settings.FolderFor("Geral");
        foreach (var c in _m.Settings.Categories) c.Folder = Path.Combine(_dir, c.Name);
        i.Folder = _m.Settings.FolderFor("Geral");
        await Run(i);
        AssertFile(i, _s.Data);
        Assert.Equal("Relatório final.zip", i.FileName);
        Assert.Equal("Compactados", i.Category);
    }

    [Fact] public async Task NomesRepetidosNaoSobrescrevem()
    {
        AssertFile(await Run(New("/file/a.bin", "igual.bin")), _s.Data);
        var b = await Run(New("/file/a.bin", "igual.bin"));
        AssertFile(b, _s.Data);
        Assert.Equal("igual (1).bin", b.FileName);
    }

    [Fact] public async Task LimiteDeVelocidade()
    {
        var i = New("/file/a.bin"); i.SpeedLimitKB = 4096;
        var t = System.Diagnostics.Stopwatch.StartNew();
        AssertFile(await Run(i), _s.Data);
        Assert.InRange(t.Elapsed.TotalSeconds, 4.8, 8);
    }

    [Fact] public async Task HlsCriptografadoMelhorQualidade()
    {
        var i = New("/hls/master.m3u8", "filme.mp4"); i.Kind = DownloadKind.Hls;
        AssertFile(await Run(i), _s.HlsPlain);
        Assert.EndsWith("high.m3u8", i.VariantUrl);
        Assert.Equal("filme.ts", i.FileName);
        Assert.False(Directory.Exists(Path.Combine(_dir, "filme.ts.mdms")));
    }

    [Fact] public async Task HlsQualidadeEscolhidaNoNavegador()
    {
        var i = New("/hls/master.m3u8?t=1", "filme.mp4"); i.Kind = DownloadKind.Hls; i.WantedVariant = _s.Base + "/hls/tall.m3u8?assinatura=velha";
        var p = await _m.ProbeAsync(i, default);
        Assert.Equal(("360p (0,7 Mbps)", 600_000L * 24 / 8), (p.Preferred!.Label, p.Preferred.Size));
        await Run(i);
        AssertFile(i, _s.HlsPlain);
        Assert.EndsWith("tall.m3u8", i.VariantUrl);
    }

    [Fact] public async Task HlsComAudioSeparado()
    {
        var i = New("/hls/split.m3u8", "filme.mp4"); i.Kind = DownloadKind.Hls;
        await Run(i);
        Assert.True(i.Status == DownloadStatus.Completed, i.Error);
        Assert.Equal("filme.mp4", i.FileName);
        Assert.EndsWith("soun.m3u8", i.AudioUrl);
        new Mp4File(File.ReadAllBytes(i.FullPath)).AssertSplitMedia();
        Assert.False(Directory.Exists(i.FullPath + ".mdms"));
    }

    [Fact] public async Task HlsComAudioSeparadoPausaERetoma()
    {
        var i = New("/hls/split.m3u8", "filme.mp4", 2); i.Kind = DownloadKind.Hls;
        _s.SplitDelay = 100;
        try
        {
            _m.Add(i, true);
            await Until(() => i.PartsDone >= 6);
            await _m.StopAsync(i);
        }
        finally { _s.SplitDelay = 0; }
        Assert.Equal(DownloadStatus.Paused, i.Status);
        Assert.InRange(i.PartsDone, 6, 25);
        _s.Requests.Clear();
        await Run(i);
        Assert.True(i.Status == DownloadStatus.Completed, i.Error);
        new Mp4File(File.ReadAllBytes(i.FullPath)).AssertSplitMedia();
    }

    [Theory, InlineData("live", "ao vivo"), InlineData("drm", "DRM")]
    public async Task HlsRecusado(string name, string message) { var i = New($"/hls/{name}.m3u8"); i.Kind = DownloadKind.Hls; await Run(i); Assert.Contains(message, i.Error); }

    [Fact] public async Task ConsultaPrevia()
    {
        var p = await _m.ProbeAsync(New("/disposition"), default);
        Assert.Equal(("Relatório final.zip", _s.Data.LongLength, true), (p.FileName, p.Total, p.Resumable));
        Assert.True((await _m.ProbeAsync(New("/basic/a.bin"), default)).AuthRequired);
        var h = await _m.ProbeAsync(New("/hls/master.m3u8"), default);
        Assert.Equal(["1080p (5,2 Mbps)", "360p (0,8 Mbps)", "360p (0,7 Mbps)"], h.Variants.Select(v => v.Label));
    }

    [Fact] public async Task Ftp()
    {
        var data = _s.Data[..8_000_000];
        using var ftp = new MiniFtp(data);
        var i = New($"ftp://127.0.0.1:{ftp.Port}/pasta/a.bin"); i.Kind = DownloadKind.Ftp;
        await Run(i);
        Assert.True(i.AuthRequired, i.Error);
        i.Username = "joao"; i.Password = "123";
        _m.Start(i);
        await Until(() => i.DownloadedBytes > 1_000_000);
        await _m.StopAsync(i);
        Assert.Equal(DownloadStatus.Paused, i.Status);
        await Run(i);
        AssertFile(i, data);
        Assert.Contains(ftp.Commands, c => c.StartsWith("REST ") && c != "REST 0");
    }

    [Fact] public async Task FilaRespeitaSimultaneosEOrdem()
    {
        var q = _m.Queue(DownloadQueue.MainId)!;
        q.MaxConcurrent = 2;
        var items = Enumerable.Range(0, 5).Select(n => { var i = New("/slow/a.bin", $"q{n}.bin"); i.QueueId = q.Id; return i; }).ToList();
        foreach (var i in items) _m.Add(i, false);
        Assert.All(items, i => Assert.Equal(DownloadStatus.Queued, i.Status));
        var max = 0; var finished = new TaskCompletionSource();
        _m.Changed += _ => max = Math.Max(max, items.Count(i => i.IsActive));
        _m.QueueFinished += _ => finished.TrySetResult();
        _m.StartQueue(q);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.All(items, i => AssertFile(i, _s.Data));
        Assert.Equal(2, max);
        Assert.False(q.Running);
    }

    [Fact] public async Task ExcluirApagaParcial()
    {
        var i = New("/slow/a.bin"); _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 1_000_000);
        await _m.RemoveAsync(i, false);
        Assert.Empty(Directory.GetFiles(_dir));
    }
}

public sealed class UnitTests
{
    [Theory]
    [InlineData("../../Windows/evil.exe", "evil.exe")] [InlineData(@"..\..\x.txt", "x.txt")] [InlineData("a<b>:c?.zip", "a_b__c_.zip")]
    [InlineData("CON.txt", "_CON.txt")] [InlineData("nome. . ", "nome")] [InlineData("", "download")] [InlineData("foto\u202Egpj.exe", "fotogpj.exe")]
    public void Sanitizar(string input, string expected) => Assert.Equal(expected, FileNames.Sanitize(input));

    [Theory]
    [InlineData("https://x.com/a%20b.zip?token=1", null, null, "a b.zip")]
    [InlineData("https://x.com/down.php?id=3", "application/pdf", null, "down.pdf")]
    [InlineData("https://x.com/get?file=jogo.rar", "application/octet-stream", null, "jogo.rar")]
    [InlineData("https://x.com/video", "video/mp4", null, "video.mp4")]
    [InlineData("https://x.com/", "text/html", null, "x.com")]
    [InlineData("https://x.com/d", null, "attachment; filename=\"a;b.zip\"", "a;b.zip")]
    [InlineData("https://x.com/d", null, "attachment; filename=\"../../s.exe\"", "s.exe")]
    [InlineData("https://x.com/d", null, "attachment; filename=\"Relat\u00C3\u00B3rio.pdf\"", "Relatório.pdf")]
    public void NomeDaResposta(string url, string? mime, string? disposition, string expected)
    {
        using var c = new ByteArrayContent([]);
        if (mime is not null) c.Headers.ContentType = new MediaTypeHeaderValue(mime);
        if (disposition is not null) c.Headers.TryAddWithoutValidation("Content-Disposition", disposition);
        Assert.Equal(expected, FileNames.FromResponse(new Uri(url), c.Headers));
    }

    [Fact] public void RegrasDeCookies()
    {
        var jar = new CookieJar();
        jar.Add(new CookieRecord { Name = "a", Value = "1,\"x\"", Domain = ".site.com" });
        jar.Add(new CookieRecord { Name = "b", Value = "2", Domain = "site.com", HostOnly = true, Secure = true });
        jar.Add(new CookieRecord { Name = "c", Value = "3", Domain = "site.com", Path = "/conta" });
        jar.Add(new CookieRecord { Name = "mau", Value = "x\r\nInjetado: 1", Domain = "site.com" });
        Assert.Equal("a=1,\"x\"", jar.HeaderFor(new Uri("http://cdn.site.com/x")));
        Assert.Equal("a=1,\"x\"; b=2", jar.HeaderFor(new Uri("https://site.com/contar")));
        Assert.StartsWith("c=3", jar.HeaderFor(new Uri("https://site.com/conta/x")));
        Assert.Null(jar.HeaderFor(new Uri("https://evilsite.com/")));
        jar.StoreFrom(new Uri("https://site.com/"), ["z=1; Domain=outro.com", "a=; Max-Age=0; Domain=site.com"]);
        Assert.Null(jar.HeaderFor(new Uri("https://outro.com/")));
        Assert.Null(jar.HeaderFor(new Uri("http://cdn.site.com/x")));
    }

    [Theory]
    [InlineData("https://www.Site.com/login", "site.com")] [InlineData("*.site.com", "site.com")] [InlineData("ftp://ftp.x.org:21/", "ftp.x.org")]
    public void DominioDaConta(string input, string expected) => Assert.Equal(expected, Account.NormalizeSite(input));

    [Fact] public void Agendamento()
    {
        var q = new DownloadQueue { ScheduleEnabled = true, StartAt = new(23, 0, 0), StopEnabled = true, StopAt = new(7, 0, 0) };
        var d = new DateTime(2026, 12, 21);
        Assert.False(DownloadManager.ShouldStart(q, d.AddHours(22)));
        Assert.True(DownloadManager.ShouldStart(q, d.AddHours(23)));
        Assert.True(DownloadManager.ShouldStart(q, d.AddHours(26))); // ligou o PC às 2 h
        Assert.False(DownloadManager.ShouldStart(q, d.AddHours(31)));
        q.LastStart = d.AddHours(23);
        Assert.False(DownloadManager.ShouldStart(q, d.AddHours(26)));
        Assert.False(DownloadManager.ShouldStop(q, d.AddHours(30)));
        Assert.True(DownloadManager.ShouldStop(q, d.AddHours(31)));
        Assert.True(DownloadManager.ShouldStart(q, d.AddHours(47)));
        q.StopEnabled = false; q.LastStart = null;
        Assert.False(DownloadManager.ShouldStart(q, d.AddHours(23.5)));
        q.Days = [DayOfWeek.Sunday];
        Assert.False(DownloadManager.ShouldStart(q, d.AddHours(23)));
    }

    [Fact] public async Task CanalLocal()
    {
        using var cts = new CancellationTokenSource();
        var server = Ipc.ServeAsync(r => new IpcReply { Ok = r.Download?.Url == "http://x/ç", Running = true }, cts.Token);
        var reply = await Ipc.SendAsync(new IpcRequest { Type = "download", Download = new BrowserDownload { Url = "http://x/ç" } }, 3000);
        Assert.True(reply!.Ok);
        cts.Cancel(); await server;
        Assert.Null(await Ipc.SendAsync(new IpcRequest { Type = "ping" }, 200));
    }
}
