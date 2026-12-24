using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace DeskShelf;

internal static class Log
{
    private static readonly string File_ = Path.Combine(AppContext.BaseDirectory, "deskshelf.log");

    private static readonly object Gate = new();

    // Called from several threads, often while handling another error: it must never fail.
    public static void Write(string line)
    {
        lock (Gate)
            try
            {
                if (new FileInfo(File_) is { Exists: true, Length: > 500_000 }) File.Move(File_, File_ + ".old", true);
                File.AppendAllText(File_, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
    }
}

internal static class Program
{
    private const string PipeName = "DeskShelf";
    private static readonly string Data = AppContext.BaseDirectory;
    private static readonly string StateFile = Path.Combine(Data, "board.json");
    private static readonly List<FileSystemWatcher> Watchers = new();

    [STAThread]
    private static void Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Write("unhandled: " + e.Exception); e.Handled = true; };
        // Widgets are built before app.Run; without this their async updates come back on the wrong thread and crash.
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(app.Dispatcher));

        if (args is ["--selftest", var output]) { SelfTest.Run(app, output); return; }
        if (args is ["--pincheck", var checkId, .. var entry]) { PinCheck(app, checkId, entry.FirstOrDefault()); return; }
        if (args is ["--open", var path]) { Start(path); return; }

        // "--group <id>" is what a pinned group runs. A plain second launch opens edit mode.
        var group = args is ["--group", var id] ? id : null;
        if (args is ["--pin-helper", var aumid, var name])
        {
            Look.Apply(Board.Load(StateFile)?.Theme ?? new Theme());
            PinHelper.Run(app, aumid, name);
            return;
        }
        var single = new Mutex(true, "DeskShelf.single", out var first);
        if (!first)
        {
            Forward(group ?? "edit");
            return;
        }

        var existing = Board.Load(StateFile);
        var board = existing ?? Board.Seed(Board.Shortcuts());
        Board.Labels = board.Names;
        Look.Apply(board.Theme);
        board.Columns = int.MaxValue / 2; board.Rows = int.MaxValue / 2;
        var window = new BoardWindow(board, StateFile);
        // If something does bring the app down, do not leave the desktop empty.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write("crash: " + e.ExceptionObject);
            Match.ShowDesktopIcons(window.Board.Match, true);
        };
        window.PinRequested = pin => Pin(window, pin);
        window.MatchRequested = () => Windows_(window, Match.Apply);
        window.RestoreRequested = () => Windows_(window, Match.Restore);
        if (board.Route(Board.Shortcuts())) window.Rebuild();
        board.Save(StateFile);
        window.Show();
        Watch(window);
        Listen(window);
        FollowScreen(window);
        var running = new RunningIcons(Data);
        running.Start(window);
        app.Exit += (_, _) => running.Stop();
        if (board.Match.Applied) Windows_(window, Match.Apply); // keep it that way after a restart or an update
        else if (!board.Match.Offered)
        {
            board.Match.Offered = true;
            board.Save(StateFile);
            window.ShowThemes();
        }
        if (group is not null) Handle(window, group);
            if (!board.Hinted)
            {
                window.Notify("Press and hold an empty spot to edit. Right-click it for the menu.");
                board.Hinted = true;
                board.Save(StateFile);
            }
        app.Exit += (_, _) =>
        {
            // With DeskShelf closed there would be nothing on the desktop, so give the icons back.
            Match.ShowDesktopIcons(window.Board.Match, true);
            window.Board.Save(StateFile);
        };
        Log.Write($"started: {board.Tiles.Count} tiles, grid {board.Columns}x{board.Rows}");
        app.Run();
        GC.KeepAlive(single);
    }

    // Docking, a second monitor, new scaling or a moved taskbar: lay the board out again.
    private static void FollowScreen(BoardWindow window)
    {
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            var work = SystemParameters.WorkArea;
            if (work.Width < 600 || work == new Rect(window.Left, window.Top, window.Width, window.Height)) return;
            window.Arrange(work);
            window.Board.Save(StateFile);
            if (window.Board.Match.Applied) Windows_(window, Match.Apply); // the wallpaper is drawn to size
        };
        void Changed() => window.Dispatcher.BeginInvoke(() => { settle.Stop(); settle.Start(); });
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Changed();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) => { if (e.Category == Microsoft.Win32.UserPreferenceCategory.Desktop) Changed(); };
    }

    private static DispatcherTimer? _pending;
    private static readonly object Matching = new();

    // Wallpaper, registry and taskbar work runs on its own thread, once, after the clicking stops.
    private static void Windows_(BoardWindow window, Action<Board, string> change)
    {
        _pending?.Stop();
        _pending = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pending.Tick += (_, _) =>
        {
            _pending!.Stop();
            if (window.Previewing) return; // Keep or Cancel asks again
            var worker = new Thread(() =>
            {
                lock (Matching) change(window.Board, Data);
                window.Dispatcher.BeginInvoke(() =>
                {
                    window.Board.Save(StateFile);
                    window.Rebuild();
                });
            }) { IsBackground = true };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        };
        _pending.Start();
    }

    private static void Pin(BoardWindow window, PinTarget pin)
    {
        var link = Pins.Make(pin, Look.Theme.Recolor, Path.Combine(Data, "pins"), Pins.StartFolder);
        var start = new ProcessStartInfo(Environment.ProcessPath!);
        start.ArgumentList.Add("--pin-helper");
        start.ArgumentList.Add(Pins.AumId(pin.Key));
        start.ArgumentList.Add(Path.GetFileNameWithoutExtension(link));
        using var helper = Process.Start(start);
        if (helper is not null) AllowSetForegroundWindow(helper.Id); // Windows only prompts for the app in front
    }

    // Asks Windows whether pinning is open to us, without asking to pin anything.
    // With an entry name, a throwaway Start entry is made first, to time how long Windows takes to notice one.
    private static void PinCheck(Application app, string id, string? entry)
    {
        var link = entry is null ? null : Path.Combine(Pins.StartFolder, entry + ".lnk");
        if (link is not null && File.Exists(link)) return;
        if (link is not null) Pins.WriteLink(link, Environment.ProcessPath!, "", null, id);
        PinHelper.SetCurrentProcessExplicitAppUserModelID(id);
        var window = new Window { Width = 240, Height = 80, Title = "DeskShelf check", WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = "Checking pinning…" };
        window.ContentRendered += async (_, _) =>
        {
            try
            {
                window.Activate();
                await Task.Delay(1000);
                var taskbar = global::Windows.UI.Shell.TaskbarManager.GetDefault();
                Log.Write($"pincheck {id}: supported={taskbar.IsSupported}");
                Log.Write($"pincheck {id}: allowed at first={taskbar.IsPinningAllowed}");
                Log.Write($"pincheck {id}: allowed after a further {await PinHelper.WaitUntilAllowed()} ms");
                var asked = taskbar.IsCurrentAppPinnedAsync().AsTask();
                Log.Write(await Task.WhenAny(asked, Task.Delay(5000)) == asked ? $"pincheck {id}: pinned={await asked}" : $"pincheck {id}: Windows never answered");
            }
            catch (Exception e) { Log.Write($"pincheck {id}: {e.GetType().Name} {e.HResult:X8}"); }
            if (link is not null) File.Delete(link);
            app.Shutdown();
        };
        window.Show();
        app.Run();
    }

    private static void Start(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    }

    private static void Handle(BoardWindow window, string request)
    {
        if (request == "edit") { window.SetEditing(true); return; }
        var tile = window.Board.Tiles.FirstOrDefault(t => t.Id == request);
        if (tile is null) return;
        var apps = tile.Apps.Where(Board.Exists).ToList();
        if (apps.Count == 1) Start(apps[0]);
        else if (apps.Count > 1) new Flyout(tile, Look.Theme.Recolor).Show();
    }

    // Shortcuts dropped on the desktop, and anything newly added to Start's app list, are placed.
    private static void Watch(BoardWindow window)
    {
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            window.Board.Route(Board.Shortcuts());
            Icons.Forget();
            window.Rebuild();
            window.Board.Save(StateFile);
        };
        void Poke(string path)
        {
            if (Board.IsShortcut(path)) window.Dispatcher.BeginInvoke(() => { settle.Stop(); settle.Start(); });
        }
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory })
        {
            var watcher = new FileSystemWatcher(Environment.GetFolderPath(folder)) { EnableRaisingEvents = true };
            watcher.Created += (_, e) => Poke(e.FullPath);
            watcher.Deleted += (_, e) => Poke(e.FullPath);
            watcher.Renamed += (_, e) => Poke(e.FullPath);
            watcher.Changed += (_, e) => Poke(e.FullPath);
            Watchers.Add(watcher);
        }

        // Something newly pinned to the taskbar gets the theme's icon too.
        if (Directory.Exists(Match.TaskbarFolder))
        {
            var pinned = new FileSystemWatcher(Match.TaskbarFolder, "*.lnk") { EnableRaisingEvents = true };
            pinned.Created += (_, _) => window.Dispatcher.BeginInvoke(() => { if (window.Board.Match.Applied) Windows_(window, Match.Apply); });
            Watchers.Add(pinned);
        }

        // Reading Start's app list costs half a second of processor, so read it when the menu changes;
        // Store apps add no shortcut there, hence the slow round as well.
        var startChanged = new AutoResetEvent(false);
        void StartMenuChanged(string path) { if (!path.StartsWith(Pins.StartFolder, StringComparison.OrdinalIgnoreCase)) startChanged.Set(); }
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var menu = new FileSystemWatcher(Environment.GetFolderPath(folder)) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            menu.Created += (_, e) => StartMenuChanged(e.FullPath);
            menu.Deleted += (_, e) => StartMenuChanged(e.FullPath);
            menu.Renamed += (_, e) => StartMenuChanged(e.FullPath);
            Watchers.Add(menu);
        }

        var scanner = new Thread(() =>
        {
            while (true)
            {
                var installed = Apps.Installed();
                window.Dispatcher.BeginInvoke(() =>
                {
                    if (!window.Board.Discover(installed)) return;
                    window.Board.Save(StateFile);
                    window.Rebuild();
                });
                if (startChanged.WaitOne(TimeSpan.FromMinutes(3))) Thread.Sleep(5000); // let the installer finish
            }
        }) { IsBackground = true };
        scanner.SetApartmentState(ApartmentState.STA);
        scanner.Start();
    }

    private static void Listen(BoardWindow window) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server);
                var id = await reader.ReadLineAsync();
                if (id is not null) await window.Dispatcher.InvokeAsync(() => Handle(window, id));
            }
            catch (Exception e)
            {
                Log.Write("pipe: " + e.Message);
                await Task.Delay(500);
            }
        }
    });

    // The click came to this new process, so it passes its right to take focus to the running one.
    private static void Forward(string id)
    {
        AllowSetForegroundWindow(-1);
        using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        client.Connect(2000);
        using var writer = new StreamWriter(client);
        writer.WriteLine(id);
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int process);
}
