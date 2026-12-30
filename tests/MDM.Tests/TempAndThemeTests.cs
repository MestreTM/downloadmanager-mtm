using Mdm.Core;

namespace Mdm.Tests;

/// <summary>Pasta temporária. O executável dos testes e a pasta de dados costumam ficar em discos diferentes, o que exercita a cópia.</summary>
[Collection("pasta de dados")]
public sealed class TempFolderTests : IClassFixture<TestServer>, IAsyncLifetime
{
    private readonly TestServer _s;
    private DownloadManager _m = new();
    private readonly string _dir = Path.Combine(AppPaths.DataDir, "dest-" + Guid.NewGuid().ToString("N"));
    private readonly string _other = Path.Combine(AppContext.BaseDirectory, "temp-" + Guid.NewGuid().ToString("N"));

    public TempFolderTests(TestServer s) { _s = s; Setup(); }
    private void Setup() { _m.Settings.Retries = 3; _m.Settings.Proxy = ProxyMode.None; }
    public ValueTask InitializeAsync() => default;
    public async ValueTask DisposeAsync()
    {
        foreach (var i in _m.Items) await _m.RemoveAsync(i, false);
        await _m.ShutdownAsync();
        if (Directory.Exists(_other)) Directory.Delete(_other, true);
    }

    private DownloadItem New(string path, string name) => new() { Url = _s.Base + path, FileName = name, Folder = _dir, Connections = 8, Kind = path.Contains("m3u8") ? DownloadKind.Hls : DownloadKind.Http };

    private async Task Run(DownloadItem item)
    {
        var done = new TaskCompletionSource();
        void OnFinished(DownloadItem i) { if (i == item) done.TrySetResult(); }
        _m.Finished += OnFinished;
        if (_m.Items.Contains(item)) _m.Start(item); else _m.Add(item, true);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        _m.Finished -= OnFinished;
    }

    private static async Task Until(Func<bool> condition) { for (var t = 0; t < 15000; t += 5) { if (condition()) return; await Task.Delay(5); } Assert.Fail("tempo esgotado"); }

    private void AssertDone(DownloadItem i, byte[] expected)
    {
        Assert.True(i.Status == DownloadStatus.Completed, $"{i.Status}: {i.Error}");
        Assert.True(expected.AsSpan().SequenceEqual(File.ReadAllBytes(i.FullPath)), "conteúdo diferente");
        Assert.Contains("ZoneId=3", File.ReadAllText(i.FullPath + ":Zone.Identifier"));
        Assert.Null(i.PartPath);
        Assert.False(i.Downloaded);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(_dir), f => f.Contains(".mdm"));
    }

    [Fact]
    public async Task AcompanhaOArquivoMovidoPorOutroPrograma()
    {
        var i = New("/file/a.bin", "a.bin");
        await Run(i);
        using var file = FileTracker.Open(i.FullPath)!;
        Assert.Equal(i.FullPath, file.CurrentPath(), true);
        using (File.Open(i.FullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } // continua livre para os outros

        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "nova pasta ç")).FullName, "a (2).bin");
        File.Move(i.FullPath, target);
        Assert.Equal(target, file.CurrentPath(), true);

        var notified = false;
        _m.Changed += c => notified |= c == i;
        _m.Relocate(i, file.CurrentPath()!);
        Assert.True(notified);
        Assert.Equal(target, i.FullPath, true);
        _m.SaveState();
        Assert.Contains(JsonStore.Load<List<DownloadItem>>(AppPaths.Downloads), d => d.Id == i.Id && d.FileName == "a (2).bin");

        File.Delete(target);
        Assert.Null(file.CurrentPath());
        Assert.Null(FileTracker.Open(target));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task BaixaNaTemporariaEMoveNoFim(bool otherDisk)
    {
        var temp = _m.Settings.TempFolder = otherDisk ? _other : Path.Combine(AppPaths.DataDir, "tmp-" + Guid.NewGuid().ToString("N"));
        var i = New("/slow/a.bin", "a.bin");
        _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 0);
        Assert.StartsWith(temp, i.PartPath);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
        Assert.True(_m.TempUsage().Used > 0);
        await Until(() => i.Status is DownloadStatus.Completed or DownloadStatus.Error);
        AssertDone(i, _s.Data);
        Assert.Empty(Directory.GetFileSystemEntries(temp));
    }

    [Fact] public async Task VideoEmPartes()
    {
        _m.Settings.TempFolder = _other;
        var i = New("/hls/master.m3u8", "filme.mp4");
        await Run(i);
        AssertDone(i, _s.HlsPlain);
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Fact] public async Task MesmoNomeEmPastasDiferentes()
    {
        _m.Settings.TempFolder = _other;
        var a = New("/slow/a.bin", "x.bin");
        var b = New("/slow/a.bin", "x.bin"); b.Folder = _dir + "-2";
        await Task.WhenAll(Run(a), Run(b));
        AssertDone(a, _s.Data);
        Assert.Equal(("x.bin", "x.bin"), (a.FileName, b.FileName));
        Assert.True(File.Exists(b.FullPath));
    }

    [Fact] public async Task TrocarAPastaNaoAfetaOQueEstaNoMeio()
    {
        _m.Settings.TempFolder = _other;
        var i = New("/slow/a.bin", "a.bin");
        _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 2_000_000);
        await _m.StopAsync(i);
        var part = i.PartPath;
        _m.Settings.TempFolder = null;
        _s.Requests.Clear();
        _m.Start(i);
        await Until(() => i.Status == DownloadStatus.Downloading);
        Assert.Equal(part, i.PartPath);
        await Until(() => i.Status is DownloadStatus.Completed or DownloadStatus.Error);
        AssertDone(i, _s.Data);
    }

    // Falha só na hora de mover (aqui, um arquivo ocupando o lugar da pasta): tentar de novo não baixa outra vez.
    [Theory, InlineData("/slow/a.bin"), InlineData("/hls/master.m3u8"), InlineData("/norange/a.bin")]
    public async Task FalhaAoMoverNaoPerdeODownload(string path)
    {
        _m.Settings.TempFolder = _other;
        var i = New(path, "a.bin");
        i.Folder = Path.Combine(_dir, "sub");
        var requests = 0;
        _m.Changed += x => { if (x == i && i.Status == DownloadStatus.Finishing && requests == 0) { requests++; Directory.Delete(i.Folder); File.WriteAllText(i.Folder, ""); } };
        await Run(i);
        Assert.Equal(DownloadStatus.Error, i.Status);
        Assert.True(i.Downloaded);
        Assert.True(File.Exists(i.PartPath));
        File.Delete(i.Folder);
        _s.Requests.Clear();
        await Run(i);
        Assert.True(i.Status == DownloadStatus.Completed, i.Error);
        Assert.Empty(_s.Requests);
        Assert.Equal(path.Contains("m3u8") ? _s.HlsPlain.Length : _s.Data.Length, new FileInfo(i.FullPath).Length);
    }

    [Fact] public async Task PararDuranteAMudancaDeDisco()
    {
        _m.Settings.TempFolder = _other;
        var i = New("/file/a.bin", "a.bin");
        Task? stop = null;
        _m.Changed += x => { if (x == i && i.MovePercent > 0) stop ??= Task.Run(() => _m.StopAsync(i)); };
        _m.Add(i, true);
        await Until(() => i.Status is DownloadStatus.Completed or DownloadStatus.Paused or DownloadStatus.Error);
        if (stop is not null) await stop;
        Assert.SkipWhen(i.Status == DownloadStatus.Completed, "mesmo disco, ou a cópia terminou antes da parada");
        Assert.Equal(DownloadStatus.Paused, i.Status);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
        _s.Requests.Clear();
        await Run(i);
        AssertDone(i, _s.Data);
        Assert.Empty(_s.Requests);
    }

    [Fact] public async Task PastaApagadaRecomecaDoZero()
    {
        _m.Settings.TempFolder = _other;
        var i = New("/slow/a.bin", "a.bin");
        _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 1_000_000);
        await _m.StopAsync(i);
        Directory.Delete(_other, true);
        await Run(i);
        AssertDone(i, _s.Data);
    }

    [Fact] public async Task PastaInvalidaOuDiscoAusente()
    {
        var free = "QRSTUVWXYZ".Select(c => c + @":\").First(d => !Directory.Exists(d));
        _m.Settings.TempFolder = free + "cache";
        var i = New("/file/a.bin", "a.bin");
        await Run(i);
        Assert.Contains("pasta temporária", i.Error);
        i.PartPath = free + "a.bin.mdm";
        await Run(i);
        Assert.Contains("não está disponível", i.Error);
    }

    [Fact] public async Task LimpezaSoApagaSobrasDoMdm()
    {
        _m.Settings.TempFolder = _other;
        Directory.CreateDirectory(Path.Combine(_other, "velho.mp4.0123abcd.mdms"));
        File.WriteAllBytes(Path.Combine(_other, "velho.mp4.0123abcd.mdms", "000000.seg"), new byte[500]);
        File.WriteAllBytes(Path.Combine(_other, "velho.zip.0123abcd.mdm"), new byte[1000]);
        File.WriteAllText(Path.Combine(_other, "minhas notas.txt"), "x");
        File.WriteAllText(Path.Combine(_other, "outro.mdm"), "x");
        var i = New("/slow/a.bin", "a.bin");
        _m.Add(i, true);
        await Until(() => i.DownloadedBytes > 0);
        await _m.StopAsync(i);
        Assert.Equal(1500, _m.TempUsage().Leftover);
        _m.CleanTemp();
        Assert.Equal(["a.bin." + i.Id.ToString("N")[..8] + ".mdm", "minhas notas.txt", "outro.mdm"], Directory.GetFileSystemEntries(_other).Select(f => Path.GetFileName(f)!).Order());
        await Run(i);
        AssertDone(i, _s.Data);
    }
}

public sealed class ThemeTests
{
    public static TheoryData<string, string> Combinations()
    {
        var data = new TheoryData<string, string>();
        foreach (var t in Themes.All) foreach (var a in Themes.Accents.Select(a => $"#{a.Color:X6}").Prepend("")) data.Add(t.Key, a);
        return data;
    }

    [Theory, MemberData(nameof(Combinations))]
    public void TudoLegivel(string key, string accent)
    {
        var p = Themes.Find(key, false).Palette(Themes.ParseColor(accent));
        void Check(string ink, double min, params string[] surfaces) { foreach (var s in surfaces) Assert.True(Themes.Contrast(p[ink], p[s]) >= min, $"{ink} sobre {s}: {Themes.Contrast(p[ink], p[s]):0.00}"); }
        Check("Text", 4.5, "Panel", "Bg", "Strip", "Soft", "Control", "Hover", "Selected", "RowHover", "BarSoft", "WarnBg");
        Check("Muted", 4.5, "Panel", "Bg", "Strip", "Soft", "Selected", "RowHover");
        Check("Good", 4.5, "Panel", "Selected", "RowHover", "GoodBg");
        Check("Bad", 4.5, "Panel", "Selected", "RowHover");
        Check("Warn", 4.5, "Panel", "WarnBg");
        Check("OnAccent", 4.5, "Accent", "AccentHover");
        Check("Accent", 4.5, "Panel", "Bg");
        Check("ControlBorder", 1.3, "Panel");
        foreach (var icon in p.Keys.Where(k => k.StartsWith("Icon"))) Check(icon, 3, "Panel");
    }

    [Fact] public void EscolhaDoTema()
    {
        Assert.Equal(("claro", "escuro"), (Themes.Find(Themes.Auto, false).Key, Themes.Find(Themes.Auto, true).Key));
        Assert.Equal("claro", Themes.Find("apagado", true).Key);
        Assert.Null(Themes.ParseColor("azul"));
        Assert.Null(Themes.ParseColor("#12345G"));
        Assert.Equal(0x1766C9u, Themes.Find("claro", false).Palette()["Accent"]);
    }
}
