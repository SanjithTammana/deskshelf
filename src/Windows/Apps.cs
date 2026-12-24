
namespace DeskShelf;

internal static class Apps
{
    public static volatile List<(string Name, string Id)>? Latest;

    /// <summary>Everything in Start's app list: desktop programs and Store apps alike.</summary>
    public static List<(string Name, string Id)> Installed()
    {
        var found = new List<(string, string)>();
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
            {
                string name = item.Name, id = item.Path;
                if (!id.StartsWith("DeskShelf.", StringComparison.OrdinalIgnoreCase)) found.Add((name, id));
            }
        }
        catch (Exception e) { Log.Write($"app list: {e.GetType().Name} {e.HResult:X8}"); }
        if (found.Count > 0) Latest = found;
        return found;
    }
}
