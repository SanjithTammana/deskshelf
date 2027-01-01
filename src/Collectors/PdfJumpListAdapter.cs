using Microsoft.Win32;

namespace DeskShelf.Collectors;

/// <summary>
/// Lightweight PDF/document path correlator: SumatraPDF-settings.txt, Adobe Acrobat cRecentFiles,
/// and cached Recent .lnk / Jump List metadata keyed by mtime (zero UIA, zero OCR, bounded reads).
/// </summary>
internal sealed class PdfJumpListAdapter
{
    private const long MaxSettingsBytes = 4L * 1024 * 1024;
    private const int MaxEntries = 200;

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _mtimeCache = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _cachedPaths = new();

    public void Reset()
    {
        lock (_gate)
        {
            _mtimeCache.Clear();
            _cachedPaths.Clear();
        }
    }

    public string? TryResolveByTitle(string windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return null;
        var candidates = GetKnownPaths();
        foreach (var path in candidates)
        {
            var name = Path.GetFileName(path);
            if (name.Length >= 4 && windowTitle.Contains(name, StringComparison.OrdinalIgnoreCase))
                return path;
        }
        return null;
    }

    private List<string> GetKnownPaths()
    {
        lock (_gate)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var sumatra = Path.Combine(local, "SumatraPDF", "SumatraPDF-settings.txt");
            var sumatraTime = File.Exists(sumatra) ? File.GetLastWriteTimeUtc(sumatra) : DateTime.MinValue;
            if (_cachedPaths.Count > 0 && _mtimeCache.TryGetValue(sumatra, out var prev) && prev == sumatraTime)
                return _cachedPaths;

            var list = new List<string>();
            if (File.Exists(sumatra))
                list.AddRange(ParseSumatraSettings(sumatra));
            list.AddRange(ReadAcrobatRecentFiles());
            _mtimeCache[sumatra] = sumatraTime;
            _cachedPaths = list.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxEntries).ToList();
            return _cachedPaths;
        }
    }

    internal static IReadOnlyList<string> ParseSumatraSettings(string path)
    {
        var results = new List<string>();
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length == 0 || fi.Length > MaxSettingsBytes) return results;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("FilePath =", StringComparison.Ordinal)) continue;
                var filePath = line["FilePath =".Length..].Trim();
                if (filePath.Length > 0 && filePath.Length <= 512)
                    results.Add(filePath);
                if (results.Count >= MaxEntries) break;
            }
        }
        catch { }
        return results;
    }

    private static IReadOnlyList<string> ReadAcrobatRecentFiles()
    {
        var results = new List<string>();
        foreach (var root in new[]
        {
            @"Software\Adobe\Adobe Acrobat\DC\AVGeneral\cRecentFiles",
            @"Software\Adobe\Acrobat Reader\DC\AVGeneral\cRecentFiles"
        })
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(root);
                if (key is null) continue;
                foreach (var sub in key.GetSubKeyNames().Take(MaxEntries))
                {
                    using var entry = key.OpenSubKey(sub);
                    if (entry?.GetValue("tDIText") is string text && text.Length > 0)
                        results.Add(text);
                }
            }
            catch { }
        }
        return results;
    }
}
