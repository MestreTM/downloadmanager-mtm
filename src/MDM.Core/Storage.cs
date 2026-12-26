using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mdm.Core;

/// <summary>Locais de dados do programa. MDM_DATA_DIR permite isolar os testes.</summary>
public static class AppPaths
{
    public static string DataDir { get; } = InitDataDir();
    public static string Downloads => Path.Combine(DataDir, "downloads.json");
    public static string Settings => Path.Combine(DataDir, "settings.json");
    public static string Accounts => Path.Combine(DataDir, "accounts.json");
    public static string Queues => Path.Combine(DataDir, "queues.json");
    public static string ExtensionConfig => Path.Combine(DataDir, "extension-config.json");
    public static string Log => Path.Combine(DataDir, "mdm.log");
    public static string Profiles => Path.Combine(DataDir, "Perfis");

    private static string InitDataDir()
    {
        var custom = Environment.GetEnvironmentVariable("MDM_DATA_DIR");
        var dir = string.IsNullOrWhiteSpace(custom)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MestreDownloadManager")
            : custom;
        Directory.CreateDirectory(dir);
        return dir;
    }
}

public static class JsonStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Load<T>(string path) where T : new()
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (File.Exists(candidate) && JsonSerializer.Deserialize<T>(File.ReadAllText(candidate), Options) is { } value)
                    return value;
            }
            catch (Exception ex)
            {
                Log.Write($"Falha ao ler {candidate}: {ex.Message}");
            }
        }
        return new T();
    }

    /// <summary>Gravação atômica: grava em arquivo temporário e troca, mantendo cópia de segurança.</summary>
    public static void Save<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, value, Options);
            fs.Flush(true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", true);
        else File.Move(tmp, path);
    }
}

/// <summary>Criptografa segredos com a DPAPI: só o usuário atual do Windows consegue ler.</summary>
public static class Secret
{
    private static readonly byte[] Entropy = "MestreDownloadManager.v1"u8.ToArray();

    public static string? Protect(string? plain) => string.IsNullOrEmpty(plain) ? null
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public static string? Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    public static string? ProtectJson<T>(T value) => Protect(JsonSerializer.Serialize(value));

    public static T? UnprotectJson<T>(string? cipher)
    {
        var json = Unprotect(cipher);
        if (json is null) return default;
        try { return JsonSerializer.Deserialize<T>(json); } catch (JsonException) { return default; }
    }
}

public static class Log
{
    private static readonly Lock Sync = new();

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                var fi = new FileInfo(AppPaths.Log);
                if (fi.Exists && fi.Length > 1_000_000) File.Move(AppPaths.Log, AppPaths.Log + ".old", true);
                File.AppendAllText(AppPaths.Log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>URL sem a query string: links assinados carregam tokens que não devem ir para o log.</summary>
    public static string Safe(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Host}{u.AbsolutePath}" : "(url inválida)";
}
