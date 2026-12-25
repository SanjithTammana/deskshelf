using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using static DeskShelf.Native;

namespace DeskShelf;

internal static partial class Widgets
{
    public sealed record Kind(string Id, string Title, (int W, int H)[] Sizes, int Default);

    private static readonly (int W, int H)[] AppSizes = { (1, 1), (2, 1), (2, 2), (3, 2), (3, 3), (4, 4) };

    public static readonly Kind[] All =
    {
        new("clock", "Clock", new[] { (1, 1), (2, 1), (2, 2), (4, 2) }, 1),
        new("system", "System", new[] { (2, 1), (2, 2), (4, 2) }, 1),
        new("tasks", "Task manager", new[] { (2, 2), (3, 2), (3, 3), (4, 4) }, 1),
        new("battery", "Battery", new[] { (1, 1), (2, 1), (2, 2) }, 0),
        new("calendar", "Calendar", new[] { (2, 2), (3, 3) }, 0),
        new("notes", "Notes", new[] { (2, 1), (2, 2), (3, 3), (4, 3) }, 1),
        new("media", "Now playing", new[] { (2, 1), (3, 1), (4, 1), (2, 2) }, 1),
        new("weather", "Weather", new[] { (1, 1), (2, 1), (2, 2), (4, 2) }, 2),
        new("agenda", "Agenda", new[] { (2, 1), (2, 2), (3, 3), (4, 2) }, 1),
        new("bluetooth", "Bluetooth", new[] { (1, 1), (2, 1), (2, 2), (3, 2), (3, 3) }, 2),
        new("controls", "Controls", new[] { (2, 1), (2, 2), (3, 2), (3, 3) }, 1),
        new("shelf", "Shelf", new[] { (2, 1), (2, 2), (3, 2), (3, 3), (4, 2), (4, 4) }, 1),
        new("folder", "Folder", new[] { (2, 2), (3, 2), (3, 3), (4, 4) }, 0),
        new("photos", "Photos", new[] { (1, 1), (2, 2), (3, 2), (3, 3), (4, 4) }, 1),
        new("timer", "Focus timer", new[] { (1, 1), (2, 1), (2, 2) }, 2),
        new("countdown", "Countdown", new[] { (1, 1), (2, 1), (2, 2) }, 0),
        new("reminders", "Reminders", new[] { (2, 2), (3, 3), (4, 3) }, 0),
        // One for any program on the computer, and one for any program that writes a widget file.
        new("app", "App", AppSizes, 2),
        new("feed", "Widget file", AppSizes, 2),
        new("custom", "My widget", new[] { (1, 1), (2, 1), (2, 2), (3, 2), (3, 3), (4, 2), (4, 4) }, 2)
    };

    /// <summary>Marks data dragged out of a widget.</summary>
    public const string OwnDrag = "DeskShelf.Item";

    public static Kind? Find(string id) => All.FirstOrDefault(k => k.Id == id);

    public static string Option(Tile t, string key, string fallback) => t.Options.TryGetValue(key, out var v) && v is not null ? v : fallback;

    public static FrameworkElement Build(Tile t, Action changed, Action? setUp = null) => t.Kind switch
    {
        "clock" => Clock(t),
        "system" => SystemStats(t),
        "tasks" => Tasks(t, changed),
        "battery" => Battery(),
        "calendar" => Calendar(),
        "notes" => Notes(t, changed),
        "media" => Media(),
        "weather" => Weather(t, setUp),
        "agenda" => Agenda(t, setUp),
        "bluetooth" => Bluetooth(t, setUp),
        "controls" => Controls(t),
        "shelf" => Shelf(t, changed),
        "folder" => Folder(t, changed),
        "photos" => Photos(t, changed),
        "timer" => FocusTimer(t, changed),
        "countdown" => Countdown(t, changed),
        "reminders" => Reminders(t, changed),
        "app" => AppWidget(t),
        "custom" => CustomWidget(t),
        "feed" => FeedWidget(t),
        _ => new Grid()
    };

    /// <summary>What a widget adds to its own right-click menu. The action given to it redraws and saves.</summary>
    public static IEnumerable<(string Text, Action Run)> Menu(Tile t, Action changed) => t.Kind switch
    {
        "controls" => ControlsMenu(t, changed),
        "shelf" => ShelfMenu(t, changed),
        "folder" => FolderMenu(t, changed),
        "photos" => PhotosMenu(t, changed),
        "timer" => FocusTimerMenu(t, changed),
        "countdown" => CountdownMenu(t, changed),
        "reminders" => RemindersMenu(t, changed),
        _ => Array.Empty<(string, Action)>()
    };

    // Runs only while the widget is on screen.
    private static void Live(FrameworkElement element, double seconds, Action update)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { if (!Covered(element)) update(); };
        element.Loaded += (_, _) => { update(); timer.Start(); };
        element.Unloaded += (_, _) => { if (!element.IsLoaded) timer.Stop(); }; // can arrive after it is back
        update();
    }

    // Nothing to redraw while a maximized window on the widget's own screen hides it.
    private static bool Covered(FrameworkElement element)
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero || !IsZoomed(front) || Window.GetWindow(element) is not { } window) return false;
        return MonitorFromWindow(front, 1) == MonitorFromWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle, 1);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);

    private static TextBlock Heading(string text)
    {
        var heading = Look.Text(text.ToUpperInvariant(), 9, Look.Dim);
        heading.Margin = new Thickness(0, 0, 0, 6);
        return heading;
    }
}
