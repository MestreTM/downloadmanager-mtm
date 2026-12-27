using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Mdm.Core;

/// <summary>Erro com mensagem pronta para o usuário.</summary>
public class DownloadException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class AuthRequiredException(string host) : DownloadException(F("O site {0} exige usuário e senha", host))
{
    public string Host { get; } = host;
}

internal sealed class HttpStatusException(HttpStatusCode code, TimeSpan? retryAfter) : Exception(Describe(code))
{
    public int Code { get; } = (int)code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool MayBeConnectionLimit => Code is 403 or 429 or 503 or 509;
    public bool LinkProblem => Code is 400 or 403 or 404 or 410;
    public bool Transient => Code is 408 or 425 or 429 or 500 or 502 or 503 or 504 or 509;

    private static string Describe(HttpStatusCode code) => (int)code switch
    {
        403 => T("Acesso negado pelo servidor (403). O link pode ter expirado ou exigir login"),
        404 => T("Arquivo não encontrado no servidor (404)"),
        407 => T("O proxy exige usuário e senha (407)"),
        410 => T("O arquivo foi removido do servidor (410)"),
        429 => T("Muitas conexões: o servidor pediu para esperar (429)"),
        503 => T("Servidor ocupado (503)"),
        >= 500 => F("Erro no servidor ({0})", (int)code),
        _ => F("O servidor respondeu com o código {0}", (int)code),
    };
}

/// <summary>
/// Requisições HTTP de um download. Os redirecionamentos são seguidos manualmente para que cookies e senha
/// só sejam enviados aos domínios a que pertencem.
/// </summary>
internal sealed class HttpSession : IDisposable
{
    private readonly HttpClient _client;
    private readonly CookieJar _jar = new();
    private readonly string _userAgent;
    private readonly string? _referrer;
    private readonly TimeSpan _timeout;

    public HttpSession(DownloadItem item, Settings settings, AccountStore accounts)
    {
        _timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        var hosts = new[] { item.Url, item.OriginalUrl }.Select(u => Uri.TryCreate(u, UriKind.Absolute, out var x) ? x.IdnHost : null).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var account in accounts.All.Where(a => a is { Enabled: true, Type: AccountType.BrowserSession })) _jar.AddRange(account.Cookies);
        _jar.AddRange(item.Cookies);

        var session = hosts.Select(h => accounts.Find(h, AccountType.BrowserSession)).FirstOrDefault(a => a is not null);
        _userAgent = OneLine(item.UserAgent) ?? OneLine(session?.UserAgent) ?? OneLine(settings.UserAgent) ?? Settings.DefaultUserAgent;
        _referrer = OneLine(item.Referrer);

        var own = string.IsNullOrEmpty(item.Username) ? null : new NetworkCredential(item.Username, item.Password ?? "");
        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = _timeout,
            MaxConnectionsPerServer = 64,
            MaxResponseDrainSize = 0,
            PreAuthenticate = true,
            Credentials = new HostCredentials(hosts, own, accounts),
            UseProxy = settings.Proxy != ProxyMode.None,
            Proxy = BuildProxy(settings),
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static IWebProxy? BuildProxy(Settings s) => s.Proxy == ProxyMode.Manual && !string.IsNullOrWhiteSpace(s.ProxyAddress)
        ? new WebProxy(s.ProxyAddress.Trim(), s.ProxyPort)
        {
            BypassProxyOnLocal = true,
            Credentials = string.IsNullOrEmpty(s.ProxyUser) ? null : new NetworkCredential(s.ProxyUser, s.ProxyPassword ?? ""),
        }
        : null;

    public async Task<(HttpResponseMessage Response, Uri Uri)> GetAsync(Uri uri, long? from, long? toExclusive, CancellationToken ct)
    {
        for (var hop = 0; hop < 20; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var h = request.Headers;
            h.TryAddWithoutValidation("User-Agent", _userAgent);
            h.TryAddWithoutValidation("Accept", "*/*");
            h.TryAddWithoutValidation("Accept-Encoding", "identity");
            h.TryAddWithoutValidation("Accept-Language", Lang.AcceptLanguage);
            if (_referrer is not null && !(uri.Scheme == "http" && _referrer.StartsWith("https:", StringComparison.OrdinalIgnoreCase)))
                h.TryAddWithoutValidation("Referer", _referrer);
            if (_jar.HeaderFor(uri) is { } cookie) h.TryAddWithoutValidation("Cookie", cookie);
            if (from is not null) h.Range = new RangeHeaderValue(from, toExclusive - 1);

            HttpResponseMessage response;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(_timeout);
                try { response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(T("O servidor demorou demais para responder")); }
            }

            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies)) _jar.StoreFrom(uri, setCookies);

            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                response.Dispose();
                var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (next.Scheme is not ("http" or "https")) throw new DownloadException(F("Redirecionamento não permitido para {0}:", next.Scheme));
                uri = next;
                continue;
            }
            return (response, uri);
        }
        throw new DownloadException(T("O servidor redirecionou vezes demais"));
    }

    /// <summary>Converte qualquer resposta que não seja de sucesso em exceção (e a descarta).</summary>
    public static void EnsureSuccess(HttpResponseMessage response, Uri uri)
    {
        if (response.IsSuccessStatusCode) return;
        var code = response.StatusCode;
        var ra = response.Headers.RetryAfter;
        var wait = ra?.Delta ?? (ra?.Date is { } d ? d - DateTimeOffset.UtcNow : null);
        response.Dispose();
        if (code == HttpStatusCode.Unauthorized) throw new AuthRequiredException(uri.Host);
        throw new HttpStatusException(code, wait);
    }

    public async Task<(byte[] Data, Uri Uri)> GetBytesAsync(Uri uri, long? from, long? toExclusive, Func<int, CancellationToken, ValueTask>? onRead, CancellationToken ct, long maxBytes = long.MaxValue)
    {
        var (response, final) = await GetAsync(uri, from, toExclusive, ct).ConfigureAwait(false);
        EnsureSuccess(response, final);
        using (response)
        {
            if (from is not null && response.StatusCode != HttpStatusCode.PartialContent) throw new DownloadException(T("O servidor não aceita baixar partes deste vídeo"));
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[64 * 1024];
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                var n = await ReadAsync(stream, buffer, cts, ct).ConfigureAwait(false);
                if (n == 0) break;
                if (onRead is not null) await onRead(n, ct).ConfigureAwait(false);
                ms.Write(buffer, 0, n);
                if (ms.Length > maxBytes) throw new DownloadException(T("Resposta maior que o esperado"));
            }
            return (ms.ToArray(), final);
        }
    }

    public async Task<(string Text, Uri Uri)> GetTextAsync(Uri uri, CancellationToken ct)
    {
        var (data, final) = await GetBytesAsync(uri, null, null, null, ct, 20_000_000).ConfigureAwait(false);
        return (Encoding.UTF8.GetString(data), final);
    }

    /// <summary>Leitura com tempo limite por bloco: detecta conexões que ficaram mudas.</summary>
    public async ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationTokenSource readCts, CancellationToken ct)
    {
        readCts.CancelAfter(_timeout);
        try { return await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(T("A conexão parou de enviar dados")); }
        finally { readCts.CancelAfter(Timeout.InfiniteTimeSpan); }
    }

    public static bool IsTransient(Exception ex) => ex switch
    {
        DownloadException => false,
        HttpStatusException s => s.Transient,
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => false,
        HttpRequestException or IOException or TimeoutException => true,
        _ => false,
    };

    public static TimeSpan Backoff(int failures, Exception ex)
    {
        var wait = TimeSpan.FromSeconds(Math.Min(15, Math.Pow(2, failures - 1)));
        return ex is HttpStatusException { RetryAfter: { } ra } && ra > wait ? TimeSpan.FromSeconds(Math.Min(ra.TotalSeconds, 120)) : wait;
    }

    public async Task<T> RetryAsync<T>(Func<Task<T>> action, int retries, CancellationToken ct)
    {
        for (var failures = 1; ; failures++)
        {
            try { return await action().ConfigureAwait(false); }
            catch (Exception ex) when (IsTransient(ex) && failures <= retries && !ct.IsCancellationRequested)
            {
                await Task.Delay(Backoff(failures, ex), ct).ConfigureAwait(false);
            }
        }
    }

    private static string? OneLine(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Replace("\r", "").Replace("\n", "").Trim();

    public void Dispose() => _client.Dispose();

    private sealed class HostCredentials(HashSet<string> hosts, NetworkCredential? own, AccountStore accounts) : ICredentials
    {
        public NetworkCredential? GetCredential(Uri uri, string authType) =>
            own is not null && hosts.Contains(uri.IdnHost) ? own : accounts.CredentialFor(uri.IdnHost);
    }
}
