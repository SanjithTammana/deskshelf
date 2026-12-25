using System.Runtime.InteropServices;

namespace DeskShelf;

/// <summary>
/// The built-in screen's brightness, through the same Windows classes its own slider uses. Monitors that
/// Windows cannot dim give null. The members can be replaced, so tests never dim the computer's screen.
/// </summary>
internal static class Brightness
{
    private static readonly Lane Calls = new();

    /// <summary>0 to 100, or null where there is no screen Windows can dim.</summary>
    public static Func<Task<int?>> Read = () => Calls.Run(ReadReal);
    public static Func<int, Task> Set = level => Calls.Change(() =>
    {
        foreach (var (screen, input) in Prepare(level)) screen.ExecMethod_("WmiSetBrightness", input);
    });
    public static Action OpenSettings = () =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:display") { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    };

    private static int? ReadReal()
    {
        try
        {
            foreach (var screen in Screens("WmiMonitorBrightness"))
                return Convert.ToInt32(screen.Properties_.Item("CurrentBrightness").Value);
        }
        catch (COMException e) when (e.HResult == unchecked((int)0x8004100C)) { } // "not supported": nothing here can be dimmed
        return null;
    }

    /// <summary>Everything a change needs, short of making it.</summary>
    internal static List<(dynamic Screen, object Input)> Prepare(int level)
    {
        var ready = new List<(dynamic, object)>();
        foreach (var screen in Screens("WmiMonitorBrightnessMethods"))
        {
            dynamic input = screen.Methods_.Item("WmiSetBrightness").InParameters.SpawnInstance_();
            input.Properties_.Item("Timeout").Value = 0;
            input.Properties_.Item("Brightness").Value = (byte)Math.Clamp(level, 0, 100);
            ready.Add((screen, (object)input));
        }
        return ready;
    }

    private static IEnumerable<dynamic> Screens(string kind)
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic found = locator.ConnectServer(".", @"root\wmi").ExecQuery($"SELECT * FROM {kind} WHERE Active=TRUE");
        int count = found.Count;
        for (var i = 0; i < count; i++) yield return found.ItemIndex(i);
    }
}
