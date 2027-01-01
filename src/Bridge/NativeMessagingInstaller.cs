using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace DeskShelf.Bridge;

/// <summary>
/// Per-user HKCU Native Messaging registration across Brave, Chrome, Edge, Vivaldi, and Opera.
/// Zero HKLM / administrator writes. Computes deterministic 32-char Chromium extension ID from
/// the pinned SPKI DER public "key" in manifest.json.
/// </summary>
internal static class NativeMessagingInstaller
{
    public static readonly (string Browser, string SubKey)[] BrowserRegistryPaths =
    {
        ("Chrome",  $@"Software\Google\Chrome\NativeMessagingHosts\{BridgeProtocol.HostName}"),
        ("Edge",    $@"Software\Microsoft\Edge\NativeMessagingHosts\{BridgeProtocol.HostName}"),
        ("Brave",   $@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\{BridgeProtocol.HostName}"),
        ("Vivaldi", $@"Software\Vivaldi\NativeMessagingHosts\{BridgeProtocol.HostName}"),
        ("Opera",   $@"Software\Opera Software\NativeMessagingHosts\{BridgeProtocol.HostName}")
    };

    /// <summary>Computes Chromium's exact 32-char extension ID (a..p alphabet) from base64 SPKI DER key.</summary>
    public static string ComputeExtensionId(string base64SpkiPublicKey)
    {
        var der = Convert.FromBase64String(base64SpkiPublicKey.Trim());
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(der, hash);
        var sb = new StringBuilder(32);
        for (var i = 0; i < 16; i++)
        {
            sb.Append((char)('a' + (hash[i] >> 4)));
            sb.Append((char)('a' + (hash[i] & 0x0F)));
        }
        return sb.ToString();
    }

    public const string DedicatedHostExeName = "DeskSpaceHost.exe";

    /// <summary>Returns sibling DeskSpaceHost.exe when published beside DeskShelf.exe, else DeskShelf.exe.</summary>
    public static string ResolvePreferredHostExe(string appDirectory)
    {
        var fullDir = Path.GetFullPath(appDirectory);
        var hostPath = Path.Combine(fullDir, DedicatedHostExeName);
        if (File.Exists(hostPath)) return hostPath;
        return Path.Combine(fullDir, "DeskShelf.exe");
    }

    public static string WriteHostManifest(string directory, string exePath, IEnumerable<string> allowedExtensionIds)
    {
        Directory.CreateDirectory(directory);
        var origins = allowedExtensionIds
            .Where(id => id is not null)
            .Select(id => id.Trim())
            .Where(id => id.Length == 32 && id.All(c => c is >= 'a' and <= 'p'))
            .Distinct(StringComparer.Ordinal)
            .Select(id => $"chrome-extension://{id}/")
            .ToArray();

        if (origins.Length == 0)
            throw new ArgumentException("At least one valid 32-char Chromium extension ID is required.", nameof(allowedExtensionIds));

        var manifest = new
        {
            name = BridgeProtocol.HostName,
            description = "DeskSpace local native messaging bridge",
            path = Path.GetFullPath(exePath),
            type = "stdio",
            allowed_origins = origins
        };
        var manifestPath = Path.Combine(directory, BridgeProtocol.HostName + ".json");
        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(manifestPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return manifestPath;
    }

    public static void RegisterAllBrowsers(string manifestPath, RegistryKey? rootOverride = null)
    {
        var root = rootOverride ?? Registry.CurrentUser;
        var fullManifest = Path.GetFullPath(manifestPath);
        foreach (var (_, subKeyPath) in BrowserRegistryPaths)
        {
            using var key = root.CreateSubKey(subKeyPath, writable: true);
            key.SetValue("", fullManifest, RegistryValueKind.String);
        }
    }

    public static void UnregisterAllBrowsers(RegistryKey? rootOverride = null)
    {
        var root = rootOverride ?? Registry.CurrentUser;
        foreach (var (_, subKeyPath) in BrowserRegistryPaths)
        {
            try { root.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false); }
            catch { }
        }
    }
}
