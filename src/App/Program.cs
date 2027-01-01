using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using static DeskShelf.Native;

namespace DeskShelf;

internal static class Program
{
    internal const string Single = "DeskShelf.single"; // held while DeskShelf runs
    internal static string Channel = "DeskShelf"; // the pipe a second launch speaks through
    private static readonly List<FileSystemWatcher> Watchers = new();
    private static Context.ContextDb? _contextDb;
    private static Context.EventRingBuffer? _ringBuffer;
    private static Context.IAOverrideStore? _iaStore;

    [STAThread]
    private static void Main(string[] args)
    {
        // Intercept Native Messaging relay BEFORE WPF Application, DI, SQLite, or ONNX (F-S104 / cold-start budget).
        if (args.Length > 0 && args[0] == "--browser-host")
        {
            Environment.ExitCode = Bridge.BrowserHostRelay.Run(args);
            return;
        }
        if (args is ["--deskspace-smoke", var smokeReport])
        {
            Environment.ExitCode = RunDeskSpaceSmoke(smokeReport);
            return;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Write("unhandled: " + e.Exception); e.Handled = true; };
        // Widgets are built before app.Run; without this their async updates come back on the wrong thread and crash.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));

#if SELFTEST
        if (args is ["--selftest", var results]) { Offstage.Enter(); SelfTest.Run(app, results); return; }
        if (args is ["--demo", var pictures]) { Offstage.Enter(); Demo.Run(app, pictures); return; }
        if (args is ["--probe", var found, .. var names]) { Probe.Run(found, names); return; }
#endif
        switch (args)
        {
            // Checks a library folder, as each pull request to it is checked.
            case ["--lint", var library, var report, .. var more]:
                var faults = Library.Lint(library, more is ["--write"]);
                File.WriteAllLines(report, faults.Count == 0 ? new[] { "The library is in order." } : faults.ToArray());
                Environment.ExitCode = faults.Count == 0 ? 0 : 1;
                return;
            case ["--open", var path]:
                Open(path);
                return;
            case ["--pin-helper", var id, var name]:
                Look.Apply(Board.Load(Paths.State)?.Theme ?? new Theme());
                PinHelper.Run(app, id, name);
                return;
            case ["--install"]:
                Installer.Install();
                return;
            case ["--uninstall", .. var rest]:
                Installer.Uninstall(quiet: rest.Contains("--quiet"));
                return;
            case ["--quit"]:
                Send("quit");
                return;
            case ["--control"]:
                Send("control");
                return;
            case ["--check", var report]:
                Check(report);
                return;
            // Anything else it does not understand must not start the desktop by accident.
            case not ([] or ["--startup"] or ["--portable"] or ["--group", _]):
                Environment.ExitCode = 2;
                return;
        }

        // Opened by hand from somewhere else (a download, say): offer to install or update.
        if (args.Length == 0 && Installer.Offer()) return;

        // "--group <id>" is what a pinned group runs. A plain second launch opens edit mode.
        var group = args is ["--group", var tile] ? tile : null;
        using var single = new Mutex(true, Single, out var first);
        if (!first)
        {
            if (!args.Contains("--startup")) Send(group ?? "edit");
            return;
        }
        Start(app, group);
    }

    private static void Start(Application app, string? group)
    {
        Installer.Migrate();
        var board = Board.Load(Paths.State) ?? Board.Seed(Board.Shortcuts());
        Board.Labels = board.Names;
        Look.Apply(board.Theme);
        board.Columns = int.MaxValue / 2; board.Rows = int.MaxValue / 2;
        var window = new BoardWindow(board, Paths.State);
        // If something does bring the app down, do not leave the desktop empty.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write("crash: " + e.ExceptionObject);
            Match.ShowDesktopIcons(window.Board.Match, true);
        };
        window.PinRequested = Pin;
        window.MatchRequested = () => ApplyToWindows(window);
        window.RestoreRequested = () => ApplyToWindows(window, restore: true);
        if (board.Route(Board.Shortcuts())) window.Rebuild();
        Installer.Retarget();
        Installer.RestorePins(board, Path.Combine(Paths.Data, "pins"), Pins.StartFolder);
        board.Save(Paths.State);
        window.Show();
        var screens = new ScreenManager(window, Display.Connected) { Removed = Installer.DropPins };
        screens.Sync();
        Watch(window);
        Listen(app, window);
        FollowScreen(window, screens);
        var running = new RunningIcons();
        running.Start(window);
        // Optional DeskSpace Stage 1 data plane & hardened bridge (isolated from DeskShelf v2.2.0 core).
        Collectors.WinEventCollector? winCollector = null;
        Bridge.PipeServer? bridgeServer = null;
        try
        {
            var dsDir = Path.Combine(Paths.Data, "deskspace");
            _contextDb = new Context.ContextDb(dsDir);
            _contextDb.Open();
            var segmenter = new Context.EpisodeSegmenter();
            _ringBuffer = new Context.EventRingBuffer(_contextDb, segmenter);
            _iaStore = new Context.IAOverrideStore(_contextDb);
            winCollector = new Collectors.WinEventCollector();
            winCollector.OnWindowChanged += info =>
            {
                _ringBuffer?.EnqueueScrubbed(
                    info.TsUnixSec, Context.EntityKind.App,
                    info.ExePath.Length > 0 ? info.ExePath : info.ClassName,
                    info.Title, info.ExeName, "win_event", Context.SnapshotSource.Ide);
            };
            _ringBuffer.OnWiped += () => winCollector.Reset();
            _ringBuffer.Start();
            winCollector.Start();
            var allowedClients = new List<string>();
            if (Environment.ProcessPath is { Length: > 0 } selfPath)
            {
                allowedClients.Add(selfPath);
                var appDir = Path.GetDirectoryName(Path.GetFullPath(selfPath));
                if (!string.IsNullOrEmpty(appDir))
                {
                    var hostExe = Path.Combine(appDir, Bridge.NativeMessagingInstaller.DedicatedHostExeName);
                    if (File.Exists(hostExe)) allowedClients.Add(hostExe);
                }
            }
            bridgeServer = new Bridge.PipeServer(null, allowedClients, async (reqBytes, _) =>
            {
                try
                {
                    var msg = System.Text.Json.JsonSerializer.Deserialize<Bridge.BridgeMessage>(reqBytes, Bridge.BridgeProtocol.JsonOptions);
                    if (msg?.Type == "hello")
                    {
                        if (msg.ProtocolVersion.HasValue && msg.ProtocolVersion.Value != Bridge.BridgeProtocol.ProtocolVersion)
                            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                                new Bridge.BridgeMessage("error", msg.RequestId, Bridge.BridgeProtocol.ProtocolVersion, Ok: false, Error: "protocol_mismatch"),
                                Bridge.BridgeProtocol.JsonOptions);
                        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                            new Bridge.BridgeMessage("ack", msg.RequestId, Bridge.BridgeProtocol.ProtocolVersion, Ok: true, Paused: _ringBuffer?.IsPaused ?? false, DeskspaceVersion: Installer.Version),
                            Bridge.BridgeProtocol.JsonOptions);
                    }
                    if (msg?.Type == "theme_get")
                    {
                        var themeJson = await window.Dispatcher.InvokeAsync(() => window.Board.Theme.ExportThemeJson()).Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        using var doc = System.Text.Json.JsonDocument.Parse(themeJson);
                        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                            new Bridge.BridgeMessage("theme_sync", msg.RequestId, Ok: true, Payload: doc.RootElement.Clone()),
                            Bridge.BridgeProtocol.JsonOptions);
                    }
                    if (msg?.Type == "open_control")
                    {
                        await window.Dispatcher.InvokeAsync(() => Control.ControlWindow.ShowSingle(_contextDb, _ringBuffer, _iaStore)).Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                            new Bridge.BridgeMessage("ack", msg.RequestId, Ok: true, Paused: _ringBuffer?.IsPaused ?? false),
                            Bridge.BridgeProtocol.JsonOptions);
                    }
                    if (msg?.Type == "status_get")
                    {
                        var statusJson = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            entities = _contextDb?.EntityCount() ?? 0,
                            db_bytes = _contextDb?.DbSizeBytes() ?? 0,
                            pending = _ringBuffer?.PendingCount ?? 0
                        });
                        using var sdoc = System.Text.Json.JsonDocument.Parse(statusJson);
                        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                            new Bridge.BridgeMessage("status", msg.RequestId, Ok: true, Paused: _ringBuffer?.IsPaused ?? false, Payload: sdoc.RootElement.Clone()),
                            Bridge.BridgeProtocol.JsonOptions);
                    }
                    if (msg?.Type == "ia_list")
                    {
                        var iaJson = System.Text.Json.JsonSerializer.Serialize(_iaStore?.ActiveRules() ?? Array.Empty<Context.IaOverrideRule>());
                        using var idoc = System.Text.Json.JsonDocument.Parse(iaJson);
                        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                            new Bridge.BridgeMessage("ia_rules", msg.RequestId, Ok: true, Payload: idoc.RootElement.Clone()),
                            Bridge.BridgeProtocol.JsonOptions);
                    }
                    return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        new Bridge.BridgeMessage("ack", msg?.RequestId, Ok: true, Paused: _ringBuffer?.IsPaused ?? false),
                        Bridge.BridgeProtocol.JsonOptions);
                }
                catch
                {
                    return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        new Bridge.BridgeMessage("error", Ok: false, Error: "bad_request"),
                        Bridge.BridgeProtocol.JsonOptions);
                }
            });
            bridgeServer.Start();
        }
        catch (Exception e) { Log.Write($"deskspace init: {e.GetType().Name} {e.Message}"); }
        app.Exit += (_, _) =>
        {
            try { bridgeServer?.Dispose(); } catch { }
            try { winCollector?.Dispose(); } catch { }
            try { _ringBuffer?.Dispose(); } catch { }
            try { _contextDb?.Dispose(); } catch { }
        };
        app.Exit += (_, _) =>
        {
            // Whatever happens here, the next handler must still give the desktop back and save.
            try { running.Stop(); }
            catch (Exception e) { Log.Write($"running icons: stop: {e.GetType().Name} {e.HResult:X8}"); }
        };
        app.Exit += (_, _) =>
        {
            // Let a change to Windows that is under way finish, so it cannot hide the icons after this.
            Closing.Cancel();
            var alone = Monitor.TryEnter(Matching, 5000);
            // With DeskShelf closed there would be nothing on the desktop, so give the icons back.
            Match.ShowDesktopIcons(window.Board.Match, true);
            window.Board.Save(Paths.State);
            if (alone) Monitor.Exit(Matching);
        };

        // keep it that way after a restart or an update, and bring it back after a reinstall
        if (board.Match.Applied || board.Match.Resume) ApplyToWindows(window);
        else if (!board.Match.Offered)
        {
            board.Match.Offered = true;
            board.Save(Paths.State);
            window.ShowThemes();
        }
        if (group is not null) Handle(app, window, group);
        if (!board.Hinted)
        {
            var search = window.SearchKey is { } key ? $" {key} searches from anywhere." : "";
            window.Notify("Press and hold the desktop to edit. Right-click it for the menu." + search);
            board.Hinted = true;
            board.Save(Paths.State);
        }
        Log.Write($"started {Installer.Version}: {board.Tiles.Count} tiles on {board.Pages} page(s), grid {board.Columns}x{board.Rows}, search key {window.SearchKey ?? "none"}");
        app.Run();
    }

    // Docking, a second monitor, new scaling or a moved taskbar: lay the board out again.
    private static void FollowScreen(BoardWindow window, ScreenManager screens)
    {
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            screens.Sync(); // monitors plugged in or out, or rearranged
            var primary = Display.Connected().FirstOrDefault(d => d.Primary);
            if (primary is null || primary.Work.Width / primary.Scale < 600 || !window.Follow(primary)) return;
            window.Board.Save(Paths.State);
            if (window.Board.Match.Applied) ApplyToWindows(window); // the wallpaper is drawn to size
        };
        void Changed() => window.Dispatcher.BeginInvoke(() => { settle.Stop(); settle.Start(); });
        // .NET holds on to the time zone and formats it first saw; a journey or a setting must show at once.
        Microsoft.Win32.SystemEvents.TimeChanged += (_, _) => TimeZoneInfo.ClearCachedData();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == Microsoft.Win32.UserPreferenceCategory.Locale) System.Globalization.CultureInfo.CurrentCulture.ClearCachedData();
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Changed();
        // Windows can move windows over a sleep without saying the screens changed.
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) => { if (e.Mode == Microsoft.Win32.PowerModes.Resume) Changed(); };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) => { if (e.Category == Microsoft.Win32.UserPreferenceCategory.Desktop) Changed(); };
    }

    private static DispatcherTimer? _pending;
    private static readonly object Matching = new();
    private static readonly CancellationTokenSource Closing = new();

    // Wallpaper, registry and taskbar work runs on its own thread, once, after the clicking stops.
    private static void ApplyToWindows(BoardWindow window, bool restore = false)
    {
        _pending?.Stop();
        _pending = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pending.Tick += (_, _) =>
        {
            _pending!.Stop();
            if (window.Previewing) return; // Keep or Cancel asks again
            var worker = new Thread(() => ChangeWindows(window, restore)) { IsBackground = true };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        };
        _pending.Start();
    }

    private static void RedrawPins(BoardWindow window)
    {
        var worker = new Thread(() =>
        {
            try
            {
                lock (Matching)
                    if (!Closing.IsCancellationRequested) Match.ThemeTaskbar(window.Board, Paths.Data);
            }
            // Nothing may escape a thread of our own: that would end the program.
            catch (Exception e) { Log.Write($"match taskbar: {e.GetType().Name} {e.HResult:X8}"); }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    private static void ChangeWindows(BoardWindow window, bool restore)
    {
        try
        {
            lock (Matching)
            {
                if (Closing.IsCancellationRequested) return;
                if (restore) Match.Restore(window.Board, Paths.Data);
                else
                {
                    // What is there now goes to disk before any of it is changed, and only what was noted
                    // is changed, whatever is switched on in the meantime. Quitting cancels the request,
                    // so this cannot wait on a window thread that is waiting on this lock.
                    var choices = window.Dispatcher.Invoke(() =>
                    {
                        var noted = Match.Remember(window.Board, Paths.Data);
                        window.Board.Save(Paths.State);
                        return noted;
                    }, DispatcherPriority.Normal, Closing.Token);
                    Match.Apply(window.Board, Paths.Data, choices);
                }
            }
            window.Dispatcher.BeginInvoke(() =>
            {
                window.Board.Save(Paths.State);
                window.Redraw();
            });
        }
        // Nothing may escape a thread of our own: that would end the program.
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Write($"match: {e.GetType().Name} {e.HResult:X8}"); }
    }

    private static void Pin(PinTarget pin)
    {
        var link = Pins.Make(pin, Look.Theme.Recolor, Path.Combine(Paths.Data, "pins"), Pins.StartFolder);
        var start = new ProcessStartInfo(Environment.ProcessPath!);
        start.ArgumentList.Add("--pin-helper");
        start.ArgumentList.Add(Pins.AumId(pin.Key));
        start.ArgumentList.Add(Path.GetFileNameWithoutExtension(link));
        using var helper = Process.Start(start);
        if (helper is not null) AllowSetForegroundWindow(helper.Id); // Windows only prompts for the app in front
    }

    // Headless single-file extraction smoke test for P-SEC-01 & P-IPC-02.
    private static int RunDeskSpaceSmoke(string reportPath)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ds-smoke-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var db = new Context.ContextDb(tmpDir);
            db.Open();
            if (!Context.ContextDb.IsVersionAtLeast(db.SqliteVersion, Context.ContextDb.MinSqliteVersion))
                throw new InvalidOperationException("SQLite version too low: " + db.SqliteVersion);
            if (db.AutoVacuumMode != 2)
                throw new InvalidOperationException("auto_vacuum != 2: " + db.AutoVacuumMode);
            var scrubbed = Context.SecretScrubber.ScrubText("AK" + "IA1234567890ABCDEF");
            db.UpsertEvent(new Context.RawContextEvent(
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Context.EntityKind.Url,
                "https://smoke.test", "Smoke", "smoke.test", "smoke", Context.SnapshotSource.Agent,
                scrubbed, "DeskSpace single-file smoke test", "smoke", null, "smoke", 0, 0));
            var hits = db.SearchFts("smoke");
            if (hits.Count == 0) throw new InvalidOperationException("FTS5 smoke query returned 0 hits.");
            db.VerifyFtsIntegrity();
            db.WipeAllFiles();
            using var pipe = new Bridge.PipeServer("DeskSpace.Smoke." + Guid.NewGuid().ToString("N"), Array.Empty<string>(), (b, _) => Task.FromResult(b));
            using var inst = pipe.CreateInstance(isFirstInstance: true);
            if (!Bridge.PipeServer.IsRejectRemoteClientsEnabled(inst.SafePipeHandle))
                throw new InvalidOperationException("PIPE_REJECT_REMOTE_CLIENTS not enabled.");
            File.WriteAllText(reportPath, $"ok sqlite={db.SqliteVersion} auto_vacuum={db.AutoVacuumMode} scrubbed={scrubbed}");
            return 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(reportPath, "FAIL: " + ex); } catch { }
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Run on each file before it is released: it starts, reads an icon and draws.
    private static void Check(string report)
    {
        Look.Apply(new Theme());
        Pins.WriteIcon(report + ".ico", new List<string> { Environment.ProcessPath! }, true);
        File.WriteAllText(report, "ok " + Installer.Version);
    }

    private static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(Opening.AsOpened(path)) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    }

    private static void Handle(Application app, BoardWindow window, string request)
    {
        if (request == "quit") { app.Shutdown(); return; }
        if (request == "edit") { window.SetEditing(true); return; }
        if (request == "control") { Control.ControlWindow.ShowSingle(_contextDb, _ringBuffer, _iaStore); return; }
        var tile = window.Board.AllTiles.FirstOrDefault(t => t.Id == request);
        if (tile is null) return;
        var apps = tile.Apps.Where(Board.Exists).ToList();
        if (apps.Count == 1) Open(apps[0]);
        else if (apps.Count > 1) new Flyout(tile, Look.Theme.Recolor).Show();
    }

    // New desktop shortcuts, newly installed apps and newly pinned buttons are picked up as they appear.
    private static void Watch(BoardWindow window)
    {
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            window.Board.Route(Board.Shortcuts());
            Icons.Forget();
            window.Redraw();
            foreach (var other in window.Screens?.Others ?? Enumerable.Empty<BoardWindow>()) other.Redraw();
            window.Board.Save(Paths.State);
        };
        void Poke(string path)
        {
            if (Board.IsShortcut(path)) window.Dispatcher.BeginInvoke(() => { settle.Stop(); settle.Start(); });
        }
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory })
            if (WatcherOn(folder) is { } desktop)
            {
                desktop.Created += (_, e) => Poke(e.FullPath);
                desktop.Deleted += (_, e) => Poke(e.FullPath);
                desktop.Renamed += (_, e) => Poke(e.FullPath);
                desktop.Changed += (_, e) => Poke(e.FullPath);
            }

        // Pins themed by an earlier version, or changed while DeskShelf was not running, are put right.
        if (window.Board.Match is { Applied: true, TaskbarIcons: true }) RedrawPins(window);

        // Something newly pinned to the taskbar gets the theme's icon too.
        if (Directory.Exists(Match.TaskbarFolder))
        {
            var pinned = new FileSystemWatcher(Match.TaskbarFolder, "*.lnk") { EnableRaisingEvents = true };
            pinned.Created += (_, _) => window.Dispatcher.BeginInvoke(() => { if (window.Board.Match.Applied) ApplyToWindows(window); });
            Watchers.Add(pinned);
        }

        // Reading Start's app list costs half a second of processor, so read it when the menu changes;
        // Store apps add no shortcut there, hence the slow round as well.
        var startChanged = new AutoResetEvent(false);
        void StartMenuChanged(string path) { if (!path.StartsWith(Pins.StartFolder, StringComparison.OrdinalIgnoreCase)) startChanged.Set(); }
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
            if (WatcherOn(folder) is { } menu)
            {
                menu.IncludeSubdirectories = true;
                menu.Created += (_, e) => StartMenuChanged(e.FullPath);
                menu.Deleted += (_, e) => StartMenuChanged(e.FullPath);
                menu.Renamed += (_, e) => StartMenuChanged(e.FullPath);
            }

        var scanner = new Thread(() =>
        {
            while (true)
            {
                var installed = Apps.Installed();
                window.Dispatcher.BeginInvoke(() =>
                {
                    if (!window.Board.Discover(installed)) return;
                    window.Board.Save(Paths.State);
                    window.Redraw();
                    foreach (var other in window.Screens?.Others ?? Enumerable.Empty<BoardWindow>()) other.Redraw();
                });
                if (startChanged.WaitOne(TimeSpan.FromMinutes(3))) Thread.Sleep(5000); // let the installer finish
            }
        }) { IsBackground = true };
        scanner.SetApartmentState(ApartmentState.STA);
        scanner.Start();
    }

    // A folder can be missing or redirected somewhere that cannot be watched; that only loses live updates.
    private static FileSystemWatcher? WatcherOn(Environment.SpecialFolder folder)
    {
        try
        {
            var watcher = new FileSystemWatcher(Environment.GetFolderPath(folder)) { EnableRaisingEvents = true };
            Watchers.Add(watcher);
            return watcher;
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            Log.Write($"cannot watch {folder}: {e.GetType().Name}");
            return null;
        }
    }

    private static void Listen(Application app, BoardWindow window) => Listen(request => window.Dispatcher.InvokeAsync(() => Handle(app, window, request)).Task);

    internal static void Listen(Func<string, Task> handle) => Listen(Channel, handle);

    private static void Listen(string channel, Func<string, Task> handle) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(channel, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync();
                var request = await ReadRequest(server);
                if (request is not null) await handle(request);
            }
            catch (Exception e)
            {
                Log.Write("pipe: " + e.Message);
                await Task.Delay(500);
            }
        }
    });

    // A request is one short line. Anything slower or longer is dropped, so it cannot hold the pipe.
    internal static async Task<string?> ReadRequest(Stream from)
    {
        using var patience = new CancellationTokenSource(2000);
        var buffer = new byte[256];
        var length = 0;
        while (length < buffer.Length)
        {
            var got = await from.ReadAsync(buffer.AsMemory(length), patience.Token);
            if (got == 0) break;
            length += got;
            var end = Array.IndexOf(buffer, (byte)'\n', 0, length);
            if (end >= 0) return Encoding.UTF8.GetString(buffer, 0, end).Trim('\uFEFF', '\r', ' ');
        }
        return null;
    }

    /// <summary>Hands a request to the DeskShelf already running, and says which process that is.</summary>
    public static int? Send(string request)
    {
        try
        {
            // The click came to this new process, so it passes its right to take focus to the running one.
            AllowSetForegroundWindow(-1);
            using var client = new NamedPipeClientStream(".", Channel, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(2000);
            int? peer = GetNamedPipeServerProcessId(client.SafePipeHandle, out var id) ? (int)id : null;
            using var writer = new StreamWriter(client);
            writer.WriteLine(request);
            return peer;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            Log.Write($"send: {e.GetType().Name}");
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint process);
}
