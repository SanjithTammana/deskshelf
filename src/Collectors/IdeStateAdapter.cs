using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace DeskShelf.Collectors;

internal sealed record IdeWorkspaceInfo(string Editor, string FolderPath, string? DisplayName, bool IsOpen);

/// <summary>
/// Zero-UIA local state adapters for VS Code/Cursor/Windsurf (User\globalStorage\storage.json +
/// safe temp-snapshot state.vscdb) and JetBrains/Android Studio (options\recentProjects.xml).
/// </summary>
internal static class IdeStateAdapter
{
    private const long MaxSnapshotDbBytes = 64L * 1024 * 1024;
    private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static readonly (string Name, string Dir)[] VsCodeForks =
    {
        ("VS Code", Path.Combine(AppData, "Code")),
        ("Cursor", Path.Combine(AppData, "Cursor")),
        ("Windsurf", Path.Combine(AppData, "Windsurf"))
    };

    public static IReadOnlyList<IdeWorkspaceInfo> ReadVsCodeWorkspaces(string? overrideRoot = null, string editorName = "VS Code")
    {
        if (overrideRoot is not null)
            return ReadVsCodeStorageJson(editorName, Path.Combine(overrideRoot, "User", "globalStorage", "storage.json"));

        var list = new List<IdeWorkspaceInfo>();
        foreach (var (name, dir) in VsCodeForks)
            list.AddRange(ReadVsCodeStorageJson(name, Path.Combine(dir, "User", "globalStorage", "storage.json")));
        return list;
    }

    internal static IReadOnlyList<IdeWorkspaceInfo> ReadVsCodeStorageJson(string editorName, string storageJsonPath)
    {
        var results = new List<IdeWorkspaceInfo>();
        if (!File.Exists(storageJsonPath)) return results;
        try
        {
            using var stream = new FileStream(storageJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("windowsState", out var ws)) return results;

            void AddWin(JsonElement el)
            {
                string? raw = null;
                if (el.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String) raw = f.GetString();
                else if (el.TryGetProperty("workspace", out var w))
                {
                    if (w.ValueKind == JsonValueKind.String) raw = w.GetString();
                    else if (w.ValueKind == JsonValueKind.Object && w.TryGetProperty("configPath", out var cp)) raw = cp.GetString();
                }
                var path = FileUriToLocalPath(raw);
                if (!string.IsNullOrEmpty(path))
                    results.Add(new IdeWorkspaceInfo(editorName, path, Path.GetFileName(path.TrimEnd('\\', '/')), IsOpen: true));
            }

            if (ws.TryGetProperty("lastActiveWindow", out var last) && last.ValueKind == JsonValueKind.Object)
                AddWin(last);
            if (ws.TryGetProperty("openedWindows", out var opened) && opened.ValueKind == JsonValueKind.Array)
                foreach (var win in opened.EnumerateArray()) AddWin(win);
        }
        catch { /* Editor may be mid-write. */ }
        return results.DistinctBy(x => x.FolderPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Secondary enrichment reading history.recentlyOpenedPathsList from a snapshot copy of
    /// {.vscdb, .vscdb-wal, .vscdb-shm} so immutable=1 is NEVER used on a live editor DB (F-S107).
    /// </summary>
    public static IReadOnlyList<string> ReadVsCodeRecentFromSnapshot(string stateVscdbPath)
    {
        var list = new List<string>();
        if (!File.Exists(stateVscdbPath)) return list;
        var fi = new FileInfo(stateVscdbPath);
        if (fi.Length == 0 || fi.Length > MaxSnapshotDbBytes) return list;

        var tempDir = Path.Combine(Path.GetTempPath(), "ds-vscdb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var destDb = Path.Combine(tempDir, "state.vscdb");
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var src = stateVscdbPath + suffix;
                if (!File.Exists(src)) continue;
                using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (inFs.Length > MaxSnapshotDbBytes) return list;
                using var outFs = File.Create(destDb + suffix);
                inFs.CopyTo(outFs);
            }

            var uri = $"file:{destDb.Replace('\\', '/')}?mode=ro&immutable=1";
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = uri, Pooling = false }.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM ItemTable WHERE key = 'history.recentlyOpenedPathsList' LIMIT 1;";
            var raw = cmd.ExecuteScalar();
            if (raw is string json || (raw is byte[] bytes && (json = System.Text.Encoding.UTF8.GetString(bytes)).Length > 0))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in entries.EnumerateArray())
                    {
                        string? rawUri = null;
                        if (entry.TryGetProperty("folderUri", out var fu)) rawUri = fu.GetString();
                        else if (entry.TryGetProperty("fileUri", out var fiU)) rawUri = fiU.GetString();
                        var p = FileUriToLocalPath(rawUri);
                        if (!string.IsNullOrEmpty(p)) list.Add(p);
                    }
                }
            }
        }
        catch { /* Non-fatal enrichment. */ }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        return list;
    }

    public static IReadOnlyList<IdeWorkspaceInfo> ReadJetBrainsProjects(string? overrideXmlPath = null, string ideName = "JetBrains")
    {
        if (overrideXmlPath is not null)
            return ParseJetBrainsRecentProjectsXml(ideName, overrideXmlPath);

        var list = new List<IdeWorkspaceInfo>();
        foreach (var root in new[] { Path.Combine(AppData, "JetBrains"), Path.Combine(AppData, "Google") })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var prodDir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(prodDir);
                if (root.EndsWith("Google", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("AndroidStudio", StringComparison.OrdinalIgnoreCase)) continue;
                var xml = Path.Combine(prodDir, "options", "recentProjects.xml");
                if (File.Exists(xml))
                    list.AddRange(ParseJetBrainsRecentProjectsXml(name, xml));
            }
        }
        return list;
    }

    internal static IReadOnlyList<IdeWorkspaceInfo> ParseJetBrainsRecentProjectsXml(string ideName, string xmlPath)
    {
        var results = new List<(IdeWorkspaceInfo Info, long Ts)>();
        if (!File.Exists(xmlPath)) return Array.Empty<IdeWorkspaceInfo>();
        try
        {
            var doc = XDocument.Load(xmlPath);
            var comp = doc.Root?.Elements("component")
                .FirstOrDefault(e => string.Equals((string?)e.Attribute("name"), "RecentProjectsManager", StringComparison.Ordinal));
            if (comp is null) return Array.Empty<IdeWorkspaceInfo>();

            var addInfo = comp.Elements("option")
                .FirstOrDefault(e => (string?)e.Attribute("name") == "additionalInfo")
                ?.Element("map");
            if (addInfo is not null)
            {
                foreach (var entry in addInfo.Elements("entry"))
                {
                    var key = (string?)entry.Attribute("key");
                    if (string.IsNullOrEmpty(key)) continue;
                    var path = ExpandUserHome(key);
                    var meta = entry.Element("value")?.Element("RecentProjectMetaInfo");
                    var isOpen = string.Equals((string?)meta?.Attribute("opened"), "true", StringComparison.OrdinalIgnoreCase);
                    long ts = 0;
                    var tsAttr = meta?.Elements("option")
                        .FirstOrDefault(o => (string?)o.Attribute("name") == "activationTimestamp")
                        ?.Attribute("value")?.Value;
                    _ = long.TryParse(tsAttr, out ts);
                    results.Add((new IdeWorkspaceInfo(ideName, path, Path.GetFileName(path.TrimEnd('\\', '/')), isOpen), ts));
                }
            }
        }
        catch { /* Malformed or locked XML. */ }
        return results.OrderByDescending(x => x.Info.IsOpen).ThenByDescending(x => x.Ts).Select(x => x.Info).ToList();
    }

    internal static string ExpandUserHome(string raw) =>
        raw.Replace("$USER_HOME$", UserProfile, StringComparison.Ordinal).Replace('/', '\\');

    internal static string? FileUriToLocalPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        try { return Uri.UnescapeDataString(new Uri(raw).LocalPath); }
        catch { return null; }
    }
}
