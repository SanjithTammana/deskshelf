using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.UI.Shell;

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

/// <summary>
/// Windows lets an app ask to pin itself, with its own Yes/No prompt. Each pin has its own identity,
/// so this runs in a short-lived second process that takes that identity and asks.
/// </summary>
internal static class PinHelper
{
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    public static void Run(Application app, string id, string name)
    {
        SetCurrentProcessExplicitAppUserModelID(id);
        var status = Look.Text("Asking Windows…", 11);
        (status.TextWrapping, status.TextTrimming, status.Margin) = (TextWrapping.Wrap, TextTrimming.None, new Thickness(0, 8, 0, 12));
        var stack = new StackPanel { Width = 320 };
        stack.Children.Add(Look.Text($"PIN {name.ToUpperInvariant()}", 12));
        stack.Children.Add(status);
        var window = new Window
        {
            Title = name, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = null, Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        var close = Look.Button("Close", () => window.Close());
        close.HorizontalAlignment = HorizontalAlignment.Right;
        stack.Children.Add(close);
        var panel = Look.Panel(20);
        panel.Padding = new Thickness(18);
        panel.Child = stack;
        window.Content = panel;

        var byHand = $"To pin it yourself: press Start, type \"{name}\", right-click it and choose Pin to taskbar.";
        window.ContentRendered += async (_, _) =>
        {
            window.Activate();
            var pinned = false;
            try
            {
                var waited = await WaitUntilAllowed();
                Log.Write($"pin {id}: allowed after {waited} ms");
                var taskbar = TaskbarManager.GetDefault();
                window.Activate(); // the request only counts from the window in front
                if (waited < 0) status.Text = "Windows will not pin from here. " + byHand;
                else if (await taskbar.IsCurrentAppPinnedAsync()) { status.Text = "Already on the taskbar."; pinned = true; }
                else if (await taskbar.RequestPinCurrentAppAsync()) { status.Text = "Pinned."; pinned = true; }
                else status.Text = "Not pinned. " + byHand;
            }
            catch (Exception e)
            {
                Log.Write($"pin request: {e.GetType().Name} {e.HResult:X8}");
                status.Text = "Windows refused the request. " + byHand;
            }
            Log.Write($"pin {id}: {(pinned ? "pinned" : status.Text)}");
            if (!pinned) return;
            var done = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            done.Tick += (_, _) => window.Close();
            done.Start();
        };
        window.Closed += (_, _) => app.Shutdown();
        window.Show();
        app.Run();
    }

    // Windows says no until Start has noticed a new entry, which takes a few seconds. -1: it never said yes.
    internal static async Task<int> WaitUntilAllowed(int limit = 20000)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var taskbar = TaskbarManager.GetDefault();
            if (taskbar.IsSupported && taskbar.IsPinningAllowed) return (int)clock.ElapsedMilliseconds;
            if (clock.ElapsedMilliseconds >= limit) return -1;
            await Task.Delay(500);
        }
    }
}
