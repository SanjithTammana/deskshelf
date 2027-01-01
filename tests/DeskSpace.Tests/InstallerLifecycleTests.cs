using System.IO;
using System.Text.Json;
using DeskShelf;
using DeskShelf.Bridge;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Isolated installer &amp; uninstaller lifecycle proof (P-RT-5):
/// - Uses temp directories + isolated HKCU\Software\DeskSpaceTest\&lt;guid&gt; (never mutates live user registry)
/// - Verifies DeskSpaceHost.exe copied, manifest has ZERO UTF-8 BOM, pinned OfficialExtensionId matches
///   browser/manifest.json (never aaaa...), all 5 HKCU browser keys written, and 0 residue after uninstall.
/// </summary>
public sealed class InstallerLifecycleTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempRoot;
    private readonly string _regRootPath;

    public InstallerLifecycleTests(ITestOutputHelper output)
    {
        _out = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), "ds-inst-" + Guid.NewGuid().ToString("N"));
        _regRootPath = @"Software\DeskSpaceTest\" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(_regRootPath, throwOnMissingSubKey: false); } catch { }
    }

    [Fact]
    public void P_RT5_IsolatedInstallAndUninstall_ZeroResidue_NoBom_PinnedId()
    {
        var repoManifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "browser", "manifest.json"));
        Assert.True(File.Exists(repoManifestPath), $"Missing browser/manifest.json at {repoManifestPath}");
        using var mdoc = JsonDocument.Parse(File.ReadAllText(repoManifestPath));
        var manifestPubKey = mdoc.RootElement.GetProperty("key").GetString()!;
        var expectedExtId = NativeMessagingInstaller.ComputeExtensionId(manifestPubKey);

        // Pinned C# key & derived ID MUST match browser/manifest.json exactly (never aaaa...).
        Assert.Equal(NativeMessagingInstaller.OfficialExtensionPublicKey, manifestPubKey);
        Assert.Equal(expectedExtId, NativeMessagingInstaller.OfficialExtensionId);
        Assert.NotEqual(new string('a', 32), expectedExtId);

        var srcDir = Path.Combine(_tempRoot, "src");
        var binDir = Path.Combine(_tempRoot, "bin");
        var dataDir = Path.Combine(_tempRoot, "data");
        Directory.CreateDirectory(srcDir);
        File.WriteAllBytes(Path.Combine(srcDir, NativeMessagingInstaller.DedicatedHostExeName), new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        using var hkcuTest = Registry.CurrentUser.CreateSubKey(_regRootPath, writable: true);
        var (hostPath, manifestPath) = Installer.InstallBridgeFiles(srcDir, binDir, dataDir, hkcuTest);

        // 1. Both target path & copied binary exist
        Assert.Equal(Path.GetFullPath(Path.Combine(binDir, NativeMessagingInstaller.DedicatedHostExeName)), hostPath);
        Assert.True(File.Exists(hostPath));
        Assert.True(File.Exists(manifestPath));

        // 2. Host manifest has NO UTF-8 BOM (EF BB BF breaks strict JSON parsers)
        var rawBytes = File.ReadAllBytes(manifestPath);
        Assert.True(rawBytes.Length > 20);
        Assert.False(rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF, "Manifest must NOT contain UTF-8 BOM!");

        // 3. Allowed origin matches exact pinned extension ID
        using var hostDoc = JsonDocument.Parse(rawBytes);
        Assert.Equal(hostPath, hostDoc.RootElement.GetProperty("path").GetString());
        var origin = hostDoc.RootElement.GetProperty("allowed_origins")[0].GetString();
        Assert.Equal($"chrome-extension://{expectedExtId}/", origin);

        // 4. All 5 HKCU browser keys exist and point to manifestPath
        Assert.Equal(5, NativeMessagingInstaller.BrowserRegistryPaths.Length);
        foreach (var (browser, subKey) in NativeMessagingInstaller.BrowserRegistryPaths)
        {
            using var k = hkcuTest.OpenSubKey(subKey);
            Assert.NotNull(k);
            Assert.Equal(manifestPath, k!.GetValue("") as string);
        }

        // 5. Uninstall leaves ZERO HKCU keys, ZERO host EXE, and ZERO manifest
        Installer.UninstallBridgeFiles(binDir, dataDir, wipeData: true, hkcuTest);
        Assert.False(File.Exists(hostPath));
        Assert.False(File.Exists(manifestPath));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "deskspace")));
        foreach (var (browser, subKey) in NativeMessagingInstaller.BrowserRegistryPaths)
        {
            using var k = hkcuTest.OpenSubKey(subKey);
            Assert.Null(k);
        }

        _out.WriteLine($"P-RT-5 OK: pinned extId={expectedExtId}, BOM-less manifest, 5 HKCU keys installed & cleanly removed");
    }
}
