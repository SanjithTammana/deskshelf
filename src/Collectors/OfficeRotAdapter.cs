using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace DeskShelf.Collectors;

/// <summary>
/// Reads open Office document paths via COM Running Object Table (GetRunningObjectTable +
/// IEnumMoniker::GetDisplayName) on a bounded STA worker. Never calls CreateObject and explicitly
/// calls Marshal.ReleaseComObject (F-S109).
/// </summary>
internal static class OfficeRotAdapter
{
    private static readonly string[] DocExtensions = { ".docx", ".xlsx", ".pptx", ".doc", ".xls", ".ppt", ".csv" };

    public static string? TryMatchActiveDocument(string windowTitle, int timeoutMs = 400)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return null;
        string? result = null;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                var all = EnumerateOpenDocuments();
                result = all.FirstOrDefault(p =>
                    windowTitle.Contains(Path.GetFileName(p), StringComparison.OrdinalIgnoreCase) ||
                    windowTitle.Contains(Path.GetFileNameWithoutExtension(p), StringComparison.OrdinalIgnoreCase));
            }
            catch { }
            finally { done.Set(); }
        })
        { IsBackground = true, Name = "DeskSpace.OfficeRot" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        done.Wait(timeoutMs);
        return result;
    }

    private static List<string> EnumerateOpenDocuments()
    {
        var docs = new List<string>();
        IRunningObjectTable? rot = null;
        IEnumMoniker? enumMoniker = null;
        IBindCtx? bindCtx = null;
        try
        {
            if (GetRunningObjectTable(0, out rot) != 0 || rot is null) return docs;
            if (CreateBindCtx(0, out bindCtx) != 0 || bindCtx is null) return docs;
            rot.EnumRunning(out enumMoniker);
            if (enumMoniker is null) return docs;

            var monikers = new IMoniker[1];
            var fetched = IntPtr.Zero;
            while (enumMoniker.Next(1, monikers, fetched) == 0 && monikers[0] is not null)
            {
                var m = monikers[0];
                monikers[0] = null!;
                try
                {
                    m.GetDisplayName(bindCtx, null, out var name);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (DocExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                        docs.Add(MapOneDriveOrFileUri(name));
                }
                catch { }
                finally { Marshal.ReleaseComObject(m); }
            }
        }
        finally
        {
            if (enumMoniker is not null) Marshal.ReleaseComObject(enumMoniker);
            if (bindCtx is not null) Marshal.ReleaseComObject(bindCtx);
            if (rot is not null) Marshal.ReleaseComObject(rot);
        }
        return docs;
    }

    internal static string MapOneDriveOrFileUri(string displayName)
    {
        if (displayName.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try { return new Uri(displayName).LocalPath; }
            catch { return displayName; }
        }
        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrEmpty(oneDrive) && displayName.Contains("sharepoint.com/", StringComparison.OrdinalIgnoreCase))
        {
            var marker = displayName.IndexOf("/Documents/", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                var rel = Uri.UnescapeDataString(displayName[(marker + "/Documents/".Length)..]).Replace('/', '\\');
                var candidate = Path.Combine(oneDrive, rel);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return displayName;
    }

    [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable pprot);
    [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);
}
