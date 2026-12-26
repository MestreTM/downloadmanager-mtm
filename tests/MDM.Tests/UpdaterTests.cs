using System.Security.Cryptography;
using System.Text.Json;
using Mdm.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Mdm.Tests;

/// <summary>Atualizador contra um GitHub de mentira.</summary>
public sealed class UpdaterTests : IAsyncLifetime
{
    private static readonly Version Current = new(1, 3, 0);
    private readonly byte[] _setup = RandomNumberGenerator.GetBytes(3_000_000);
    private readonly Settings _settings = new() { Proxy = ProxyMode.None };
    private readonly string _folder = Path.Combine(AppPaths.DataDir, "up-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private string _base = "";
    private Updater _up = null!;
    private Func<HttpContext, Task> _latest = null!, _file = null!;
    private int _downloads;
    private string? _agent;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapGet($"/repos/{Updater.Repository}/releases/latest", c => { _agent = c.Request.Headers.UserAgent; return _latest(c); });
        // Como no GitHub, o endereço do arquivo redireciona para outro.
        _app.MapGet("/dl/{name}", c => { c.Response.Redirect("/blob"); return Task.CompletedTask; });
        _app.MapGet("/blob", c => { _downloads++; return _file(c); });
        await _app.StartAsync();
        _base = _app.Urls.First();
        _up = new Updater(_base, _folder);
        _latest = c => c.Response.WriteAsync(Release());
        _file = async c => { c.Response.ContentLength = _setup.Length; await c.Response.Body.WriteAsync(_setup); };
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private string Release(string tag = "v1.4.0", string? name = null, string? digest = "", string? url = null, long? size = null) => JsonSerializer.Serialize(new
    {
        tag_name = tag,
        body = "## Novidades\r\n\r\n- **Temas** novos\r\n- Veja [aqui](https://x.y)",
        assets = new object[]
        {
            new { name = "notas.txt", size = 3L, digest = (string?)null, browser_download_url = _base + "/dl/notas.txt" },
            new { name = name ?? $"MDM-Setup-{tag.TrimStart('v')}.exe", size = size ?? _setup.Length, digest = digest == "" ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(_setup)) : digest, browser_download_url = url ?? _base + "/dl/x.exe" },
        },
    });

    private Task<UpdateInfo?> Check() => _up.CheckAsync(_settings, Current);

    [Fact]
    public async Task AchaBaixaEConfere()
    {
        var info = (await Check())!;
        Assert.Equal(new Version(1, 4, 0), info.Version);
        Assert.Equal("Novidades\n\n•  Temas novos\n•  Veja aqui", info.Notes);
        Assert.Equal("MDM", _agent);
        var path = await _up.DownloadAsync(info, _settings);
        Assert.Equal(_setup, File.ReadAllBytes(path));
        Assert.Equal(path, await _up.DownloadAsync(info, _settings));
        Assert.Equal(1, _downloads); // o arquivo pronto é reaproveitado
        await using var held = await Updater.OpenVerifiedAsync(path, info);
        Assert.NotNull(held);
        Assert.ThrowsAny<IOException>(() => File.WriteAllText(path, "x"));
    }

    [Theory, InlineData("v1.3.0"), InlineData("v1.2.9"), InlineData("teste"), InlineData("v0.9")]
    public async Task IgnoraVersaoQueNaoEMaisNova(string tag)
    {
        _latest = c => c.Response.WriteAsync(Release(tag));
        Assert.Null(await Check());
    }

    [Fact]
    public async Task ComparaPorNumeroENaoPorTexto()
    {
        _latest = c => c.Response.WriteAsync(Release("v1.10.0"));
        Assert.Equal(new Version(1, 10, 0), (await Check())!.Version);
    }

    [Theory, InlineData("..\\MDM-Setup-1.4.0.exe"), InlineData("MDM-Setup-1.5.0.exe"), InlineData("outro.exe"), InlineData("MDM-Setup-1.4.0.exe.bat")]
    public async Task IgnoraArquivoComOutroNome(string name)
    {
        _latest = c => c.Response.WriteAsync(Release(name: name));
        Assert.Null(await Check());
    }

    [Theory, InlineData(null), InlineData("md5:abc"), InlineData("sha256:abc")]
    public async Task RecusaSemCodigoDeVerificacao(string? digest)
    {
        _latest = c => c.Response.WriteAsync(Release(digest: digest));
        await Assert.ThrowsAsync<UpdateException>(Check);
    }

    [Theory, InlineData("https://exemplo.com/MDM-Setup-1.4.0.exe"), InlineData("http://github.com/a.exe"), InlineData("https://github.com.exemplo.com/a.exe"), InlineData("file:///c:/a.exe")]
    public void SoAceitaEnderecoDoGitHub(string url) => Assert.Throws<UpdateException>(() => new Updater().Parse(Release(url: url)));

    [Fact]
    public void AceitaOEnderecoReal() =>
        Assert.NotNull(new Updater().Parse(Release(url: Updater.ProjectPage + "/releases/download/v1.4.0/MDM-Setup-1.4.0.exe")));

    [Fact]
    public async Task DescartaArquivoAlterado()
    {
        var info = (await Check())!;
        var bad = (byte[])_setup.Clone();
        bad[^1] ^= 1;
        _file = c => c.Response.Body.WriteAsync(bad).AsTask();
        await Assert.ThrowsAsync<UpdateException>(() => _up.DownloadAsync(info, _settings));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory, InlineData(-1000), InlineData(1000)]
    public async Task DescartaTamanhoDiferente(int extra)
    {
        var info = (await Check())!;
        var data = new byte[_setup.Length + extra];
        _setup.AsSpan(0, Math.Min(_setup.Length, data.Length)).CopyTo(data);
        _file = c => c.Response.Body.WriteAsync(data).AsTask();
        await Assert.ThrowsAsync<UpdateException>(() => _up.DownloadAsync(info, _settings));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task TrocaArquivoCorrompidoNoDisco()
    {
        var info = (await Check())!;
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(Path.Combine(_folder, info.FileName), new byte[_setup.Length]);
        Assert.Null(await Updater.OpenVerifiedAsync(Path.Combine(_folder, info.FileName), info));
        Assert.Equal(_setup, File.ReadAllBytes(await _up.DownloadAsync(info, _settings)));
    }

    [Fact]
    public async Task ConexaoCortadaNoMeio()
    {
        var info = (await Check())!;
        _file = async c => { c.Response.ContentLength = _setup.Length; await c.Response.Body.WriteAsync(_setup.AsMemory(0, 500_000)); await c.Response.Body.FlushAsync(); c.Abort(); };
        await Assert.ThrowsAsync<UpdateException>(() => _up.DownloadAsync(info, _settings));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task ServidorParadoNaoPrendePraSempre()
    {
        var info = (await Check())!;
        _up.Stall = TimeSpan.FromMilliseconds(400);
        _file = async c => { c.Response.ContentLength = _setup.Length; await c.Response.Body.WriteAsync(_setup.AsMemory(0, 1000)); await c.Response.Body.FlushAsync(); await Task.Delay(8000, c.RequestAborted); };
        var ex = await Assert.ThrowsAsync<UpdateException>(() => _up.DownloadAsync(info, _settings)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("demorou", ex.Message);
    }

    [Theory, InlineData(403, "limitou"), InlineData(429, "limitou"), InlineData(500, "500")]
    public async Task ExplicaErroDoGitHub(int status, string text)
    {
        _latest = c => { c.Response.StatusCode = status; return Task.CompletedTask; };
        Assert.Contains(text, (await Assert.ThrowsAsync<UpdateException>(Check)).Message);
    }

    [Fact]
    public async Task SemReleaseNaoEErro()
    {
        _latest = c => { c.Response.StatusCode = 404; return Task.CompletedTask; };
        Assert.Null(await Check());
    }

    [Theory, InlineData("<html>"), InlineData("{}"), InlineData("[]"), InlineData("{\"tag_name\":5}")]
    public async Task RespostaEstranha(string body)
    {
        _latest = c => c.Response.WriteAsync(body);
        await Assert.ThrowsAsync<UpdateException>(Check);
    }

    [Fact]
    public async Task SemInternet() =>
        Assert.Contains("conexão", (await Assert.ThrowsAsync<UpdateException>(() => new Updater("http://127.0.0.1:1", _folder).CheckAsync(_settings, Current))).Message);

    [Fact]
    public void LimpaInstaladoresVelhos()
    {
        Directory.CreateDirectory(_folder);
        foreach (var n in new[] { "MDM-Setup-1.2.0.exe", "MDM-Setup-1.3.0.exe", "MDM-Setup-1.4.0.exe", "MDM-Setup-1.4.0.exe.tmp", "outro.txt" }) File.WriteAllText(Path.Combine(_folder, n), "");
        _up.Clean(Current);
        Assert.Equal(["MDM-Setup-1.4.0.exe", "outro.txt"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order());
    }
}
