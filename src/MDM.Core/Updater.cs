using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mdm.Core;

public sealed record UpdateInfo(Version Version, string Notes, string Page, Uri Download, string FileName, long Size, string Sha256);

/// <summary>Falha com mensagem pronta para mostrar ao usuário.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Procura e baixa versões novas nas Releases do GitHub. Nenhum outro servidor participa.</summary>
public sealed partial class Updater(string? api = null, string? folder = null)
{
    public const string Repository = "MestreTM/downloadmanager-mtm";
    public const string ProjectPage = "https://github.com/" + Repository;
    private const long MaxSize = 500L * 1024 * 1024;

    private readonly Uri _latest = new((api ?? "https://api.github.com") + $"/repos/{Repository}/releases/latest");
    public bool IsTest { get; } = api is not null;
    public string Folder { get; } = folder ?? Path.Combine(AppPaths.DataDir, "Atualizacao");
    internal TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A versão publicada, se for mais nova que a atual.</summary>
    public async Task<UpdateInfo?> CheckAsync(Settings settings, Version current, CancellationToken ct = default)
    {
        using var client = Client(settings);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Stall);
        try
        {
            using var response = await client.GetAsync(_latest, limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null; // nada publicado ainda
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) throw new UpdateException(T("O GitHub limitou as consultas desta rede. Tente de novo mais tarde."));
            if (!response.IsSuccessStatusCode) throw new UpdateException(F("O GitHub respondeu com erro ({0}).", (int)response.StatusCode));
            var info = Parse(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
            return info is not null && info.Version > current ? info : null;
        }
        catch (Exception ex) when (Translate(ex, ct) is { } known) { throw known; }
    }

    /// <summary>Baixa o instalador e só o entrega se o tamanho e o SHA-256 forem os que o GitHub publicou.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, Settings settings, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var target = Path.Combine(Folder, info.FileName);
        var partial = target + ".tmp";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Directory.CreateDirectory(Folder);
            if (await IsValidAsync(target, info, ct).ConfigureAwait(false)) return target;
            using var client = Client(settings);
            limit.CancelAfter(Stall);
            using var response = await client.GetAsync(info.Download, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new UpdateException(F("O GitHub não entregou o instalador ({0}).", (int)response.StatusCode));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var input = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                while (true)
                {
                    limit.CancelAfter(Stall); // vale para cada leitura: conexão lenta pode, parada não
                    var read = await input.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if ((total += read) > info.Size) break;
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    progress?.Report(100d * total / info.Size);
                }
            }
            if (total != info.Size || !Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(info.Sha256, StringComparison.Ordinal))
                throw new UpdateException(T("O instalador chegou incompleto ou alterado e foi descartado. Tente de novo."));
            File.Move(partial, target, true);
            return target;
        }
        catch (Exception ex)
        {
            try { File.Delete(partial); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (Translate(ex, ct) is { } known) throw known;
            throw;
        }
    }

    /// <summary>Abre o arquivo já conferido. Enquanto o resultado estiver aberto, ninguém consegue trocar o conteúdo.</summary>
    public static async Task<FileStream?> OpenVerifiedAsync(string path, UpdateInfo info, CancellationToken ct = default)
    {
        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length == info.Size && Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)) == info.Sha256) return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (file is not null) await file.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    private static async Task<bool> IsValidAsync(string path, UpdateInfo info, CancellationToken ct)
    {
        await using var file = await OpenVerifiedAsync(path, info, ct).ConfigureAwait(false);
        return file is not null;
    }

    /// <summary>Apaga instaladores que já não servem e sobras de downloads interrompidos.</summary>
    public void Clean(Version current)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.GetFiles(Folder, "MDM-Setup-*"))
        {
            if (InstallerName().Match(Path.GetFileName(file)) is { Success: true } m && ParseVersion(m.Groups[1].Value) > current) continue;
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal UpdateInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (ParseVersion(root.GetProperty("tag_name").GetString()) is not { } version) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            // O nome vira caminho no disco: só o formato exato é aceito.
            if (InstallerName().Match(name) is not { Success: true } m || ParseVersion(m.Groups[1].Value) != version) continue;
            var size = asset.GetProperty("size").GetInt64();
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (!Digest().IsMatch(digest)) throw new UpdateException(T("A versão publicada não traz o código de verificação do instalador, por isso não será usada."));
            if (size is <= 0 or > MaxSize || !Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url) || !Trusted(url))
                throw new UpdateException(T("A versão publicada tem dados inválidos, por isso não será usada."));
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new UpdateInfo(version, PlainNotes(LocalNotes(notes, Lang.Current != Lang.Source)), $"{ProjectPage}/releases/tag/v{version}", url, name, size, digest["sha256:".Length..].ToLowerInvariant());
        }
        return null;
    }

    private bool Trusted(Uri url) => IsTest ? url.Host == _latest.Host : url is { Scheme: "https", Host: "github.com" };

    public static Version? ParseVersion(string? text) =>
        Version.TryParse(text?.Trim().TrimStart('v', 'V'), out var v) && v.Revision < 0 ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : null;

    /// <summary>As notas trazem a parte em português e, a partir de "What's new", a parte em inglês. Sem a segunda, vale tudo.</summary>
    internal static string LocalNotes(string markdown, bool english)
    {
        var start = markdown.IndexOf("## What's new", StringComparison.Ordinal);
        return start < 0 ? markdown : english ? markdown[start..] : markdown[..start];
    }

    /// <summary>As notas são escritas em Markdown; a janela mostra texto simples.</summary>
    internal static string PlainNotes(string markdown)
    {
        var text = markdown.Replace("\r", "");
        text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]*\)", "$1");
        text = Regex.Replace(text, @"^#{1,6}\s*", "", RegexOptions.Multiline);
        text = Regex.Replace(text, @"^(\s*)[-*]\s+", "$1•  ", RegexOptions.Multiline);
        text = Regex.Replace(text.Replace("**", "").Replace("`", ""), @"\n{3,}", "\n\n").Trim();
        return text.Length > 6000 ? text[..6000] + "..." : text;
    }

    // Só o nome do programa: o GitHub exige um User-Agent e não precisa saber mais nada.
    private static HttpClient Client(Settings settings)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = settings.Proxy != ProxyMode.None,
            Proxy = HttpSession.BuildProxy(settings),
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MDM", null));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json, application/octet-stream;q=0.9");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static UpdateException? Translate(Exception ex, CancellationToken caller) => ex switch
    {
        UpdateException => null,
        OperationCanceledException when !caller.IsCancellationRequested => new(T("O GitHub demorou demais para responder."), ex),
        HttpRequestException or HttpIOException => new(T("Não foi possível falar com o GitHub. Verifique a conexão com a internet."), ex),
        JsonException or KeyNotFoundException or InvalidOperationException or FormatException => new(T("O GitHub respondeu em um formato inesperado."), ex),
        IOException or UnauthorizedAccessException => new(T("Não foi possível gravar o instalador. Verifique o espaço em disco."), ex),
        _ => null,
    };

    [GeneratedRegex(@"^MDM-Setup-(\d+\.\d+\.\d+)\.exe$")] private static partial Regex InstallerName();
    [GeneratedRegex("^sha256:[0-9a-fA-F]{64}$")] private static partial Regex Digest();
}
