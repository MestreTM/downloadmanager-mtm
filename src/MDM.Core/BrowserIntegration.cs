using System.Text.Json;
using Microsoft.Win32;

namespace Mdm.Core;

/// <summary>Registra a ponte (Native Messaging) usada pela extensão. Tudo em HKCU: não exige administrador.</summary>
public static class BrowserIntegration
{
    public const string HostName = "com.mestre.mdm";
    /// <summary>Derivado da chave pública fixa em extension/manifest.json.</summary>
    public const string ExtensionId = "ngpcdamlpaaafnbipdppcopdbklgaopp";

    private static readonly string[] Roots =
    [
        @"Software\Microsoft\Edge", @"Software\Google\Chrome", @"Software\Chromium",
        @"Software\BraveSoftware\Brave-Browser", @"Software\Vivaldi", @"Software\Opera Software",
    ];

    public static void Register(string appDir)
    {
        var manifest = Path.Combine(AppPaths.DataDir, HostName + ".json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = HostName,
            ["description"] = "Mestre Download Manager",
            ["path"] = Path.Combine(appDir, "MDM.Host.exe"),
            ["type"] = "stdio",
            ["allowed_origins"] = new[] { $"chrome-extension://{ExtensionId}/" },
        }, JsonStore.Options));
        foreach (var root in Roots)
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"{root}\NativeMessagingHosts\{HostName}");
            key.SetValue(null, manifest);
        }
    }

    public static void Unregister()
    {
        foreach (var root in Roots) Registry.CurrentUser.DeleteSubKeyTree($@"{root}\NativeMessagingHosts\{HostName}", false);
    }
}
