namespace Mdm.Core;

public sealed record CookieRecord
{
    public string Name { get; init; } = "";
    public string Value { get; init; } = "";
    public string Domain { get; init; } = "";
    public string Path { get; init; } = "/";
    public bool Secure { get; init; }
    public bool HostOnly { get; init; }
    /// <summary>Segundos Unix; nulo para cookie de sessão.</summary>
    public double? Expires { get; init; }
}

/// <summary>
/// Pote de cookies por download. O CookieContainer do .NET rejeita valores comuns na web (vírgulas, aspas, JSON),
/// por isso as regras de domínio/caminho/seguro são aplicadas aqui, preservando o valor original.
/// </summary>
public sealed class CookieJar
{
    private readonly Dictionary<(string Domain, string Path, string Name), CookieRecord> _cookies = [];
    private readonly Lock _lock = new();

    public void Add(CookieRecord c)
    {
        var domain = c.Domain.TrimStart('.').ToLowerInvariant();
        if (domain.Length == 0 || c.Name.Length == 0 || HasBadChars(c.Name) || HasBadChars(c.Value)) return;
        lock (_lock) _cookies[(domain, c.Path, c.Name)] = c with { Domain = domain };
    }

    public void AddRange(IEnumerable<CookieRecord>? cookies)
    {
        foreach (var c in cookies ?? []) Add(c);
    }

    public string? HeaderFor(Uri uri)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            var parts = _cookies.Values
                .Where(c => DomainMatches(uri.IdnHost, c) && PathMatches(uri.AbsolutePath, c.Path)
                            && (!c.Secure || uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback) && (c.Expires is not { } e || e <= 0 || e > now))
                .OrderByDescending(c => c.Path.Length)
                .Select(c => $"{c.Name}={c.Value}");
            var header = string.Join("; ", parts);
            return header.Length == 0 ? null : header;
        }
    }

    public void StoreFrom(Uri uri, IEnumerable<string> setCookieHeaders)
    {
        foreach (var header in setCookieHeaders)
        {
            var parts = header.Split(';');
            var eq = parts[0].IndexOf('=');
            if (eq <= 0) continue;
            var record = new CookieRecord { Name = parts[0][..eq].Trim(), Value = parts[0][(eq + 1)..].Trim(), Domain = uri.IdnHost, HostOnly = true, Path = "/" };
            var expired = false;
            var maxAgeSeen = false;
            foreach (var attr in parts.Skip(1))
            {
                var i = attr.IndexOf('=');
                var key = (i < 0 ? attr : attr[..i]).Trim().ToLowerInvariant();
                var value = i < 0 ? "" : attr[(i + 1)..].Trim();
                switch (key)
                {
                    case "domain" when value.Length > 0:
                        var d = value.TrimStart('.').ToLowerInvariant();
                        // Um site não pode gravar cookies para outro domínio nem para um TLD inteiro.
                        if (d.Contains('.') && (uri.IdnHost == d || uri.IdnHost.EndsWith("." + d, StringComparison.OrdinalIgnoreCase)))
                            record = record with { Domain = d, HostOnly = false };
                        break;
                    case "path" when value.StartsWith('/'): record = record with { Path = value }; break;
                    case "secure": record = record with { Secure = true }; break;
                    case "max-age" when long.TryParse(value, out var age):
                        maxAgeSeen = true;
                        expired = age <= 0;
                        record = record with { Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + age };
                        break;
                    case "expires" when !maxAgeSeen && DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var when):
                        expired = when < DateTimeOffset.UtcNow;
                        record = record with { Expires = when.ToUnixTimeSeconds() };
                        break;
                }
            }
            if (expired) lock (_lock) _cookies.Remove((record.Domain, record.Path, record.Name));
            else Add(record);
        }
    }

    internal static bool DomainMatches(string host, CookieRecord c)
    {
        var domain = c.Domain.TrimStart('.');
        return host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || (!c.HostOnly && host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    private static bool PathMatches(string path, string cookiePath) =>
        cookiePath is "" or "/" || path == cookiePath
        || (path.StartsWith(cookiePath, StringComparison.Ordinal) && (cookiePath.EndsWith('/') || path[cookiePath.Length] == '/'));

    private static bool HasBadChars(string s) => s.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || s.Contains(';');
}
