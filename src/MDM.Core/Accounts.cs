using System.Net;
using System.Text.Json.Serialization;

namespace Mdm.Core;

public enum AccountType { Password, BrowserSession }

/// <summary>Login de um site: usuário/senha (HTTP, FTP) ou sessão obtida entrando na página do site.</summary>
public sealed class Account
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AccountType Type { get; set; }
    public string Site { get; set; } = "";
    public string? LoginUrl { get; set; }
    public string? Username { get; set; }
    public string? PasswordProtected { get; set; }
    public string? CookiesProtected { get; set; }
    public string? UserAgent { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    [JsonIgnore] public string? Password { get => Secret.Unprotect(PasswordProtected); set => PasswordProtected = Secret.Protect(value); }
    [JsonIgnore]
    public List<CookieRecord>? Cookies
    {
        get => Secret.UnprotectJson<List<CookieRecord>>(CookiesProtected);
        set => CookiesProtected = value is { Count: > 0 } ? Secret.ProtectJson(value) : null;
    }
    [JsonIgnore] public string ProfileDir => Path.Combine(AppPaths.Profiles, Id.ToString("N"));

    public bool Matches(string host)
    {
        var site = NormalizeSite(Site);
        return Enabled && site.Length > 0 && (host.Equals(site, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Aceita "https://www.site.com/pagina", "*.site.com" ou "site.com" e devolve só o domínio.</summary>
    public static string NormalizeSite(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return "";
        if (Uri.TryCreate(input.Contains("://") ? input : "http://" + input.TrimStart('*', '.'), UriKind.Absolute, out var u)) input = u.IdnHost;
        return input.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? input[4..].ToLowerInvariant() : input.ToLowerInvariant();
    }
}

public sealed class AccountStore
{
    private readonly Lock _lock = new();
    private readonly List<Account> _accounts = JsonStore.Load<List<Account>>(AppPaths.Accounts);

    public List<Account> All { get { lock (_lock) return [.. _accounts]; } }

    public void Save(Account account)
    {
        lock (_lock)
        {
            account.UpdatedAt = DateTime.Now;
            _accounts.RemoveAll(a => a.Id == account.Id);
            _accounts.Add(account);
            JsonStore.Save(AppPaths.Accounts, _accounts);
        }
    }

    public void Remove(Account account)
    {
        lock (_lock)
        {
            _accounts.RemoveAll(a => a.Id == account.Id);
            JsonStore.Save(AppPaths.Accounts, _accounts);
            // A cópia .bak ainda conteria o login apagado.
            File.Copy(AppPaths.Accounts, AppPaths.Accounts + ".bak", true);
        }
    }

    /// <summary>O domínio mais específico vence (arquivos.site.com antes de site.com).</summary>
    public Account? Find(string host, AccountType type)
    {
        lock (_lock) return _accounts.Where(a => a.Type == type && a.Matches(host)).MaxBy(a => a.Site.Length);
    }

    public NetworkCredential? CredentialFor(string host) =>
        Find(host, AccountType.Password) is { Username.Length: > 0 } a ? new NetworkCredential(a.Username, a.Password ?? "") : null;
}
