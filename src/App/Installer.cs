using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using static DeskShelf.Native;

namespace DeskShelf;

/// <summary>
/// Per-user install, update and removal; no administrator rights. The program is one file in its own
/// folder and the person's layout is in another, so an update only ever replaces the program.
/// </summary>
internal static class Installer
{
    private const string Listed = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeskSpace";
    private const string LegacyListed = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeskShelf";
    private const string Setup = "DeskSpace.setup"; // held while installing or removing

    public static string Version => typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static bool IsInstalled => File.Exists(Paths.InstalledExe);

    public static bool IsInstalledCopy => Same(Environment.ProcessPath, Paths.InstalledExe);

    /// <summary>The copy that may claim startup, Start and pinned buttons: the installed one, else whichever runs.</summary>
    public static bool IsThisTheCopyToKeep => IsInstalledCopy || !IsInstalled;

    // A published build is one file; a plain "dotnet build" leaves the program spread over a folder.
    private static bool IsOneFile => !File.Exists(Path.Combine(AppContext.BaseDirectory, "DeskSpace.dll"));

    private static bool Same(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Asks whether to install or update. True: there is nothing left for this process to do.</summary>
    public static bool Offer()
    {
        if (IsInstalledCopy || !IsOneFile) return false;
        var question = IsInstalled
            ? "Update the installed DeskSpace to this version? Your layout and themes are kept.\n\nYes: update and start it.\nNo: just run this copy once."
            : "Install DeskSpace for your account? No administrator rights are needed.\n\nYes: install and start it.\nNo: just run it this time.";
        switch (MessageBox.Show(question, "DeskSpace " + Version, MessageBoxButton.YesNoCancel, MessageBoxImage.Question))
        {
            case MessageBoxResult.Yes: Install(); return true;
            case MessageBoxResult.No: return false;
            default: return true;
        }
    }

    public static void Install()
    {
        using var only = OneAtATime();
        if (only is null) return;
        try
        {
            var srcDir = Path.GetDirectoryName(Path.GetFullPath(Environment.ProcessPath!))!;
            if (!IsInstalledCopy)
            {
                if (!IsOneFile) { Warn("This is a development build. Make a single file first:\ndotnet publish -c Release -o dist"); return; }
                if (!StopRunning(out var running)) { Warn("DeskSpace is still running and did not close. Close it and try again."); return; }
                // Held over the swap, so a click on a pinned group cannot start the old program meanwhile.
                using (var alone = new Mutex(true, Program.Single, out var first))
                {
                    if (!first) { Warn("DeskSpace started again while being updated. Try once more."); return; }
                    Replace(Environment.ProcessPath!, Paths.InstalledExe);
                    Migrate(running);
                }
            }
            InstallBridgeFiles(srcDir, Paths.InstallFolder, Paths.Data, hkcuOverride: null);
            Directory.CreateDirectory(Pins.StartFolder);
            WriteLink(Path.Combine(Pins.StartFolder, "DeskSpace.lnk"), Paths.InstalledExe, "", null, Pins.HomeId);
            CleanupLegacyDeskShelf();
            // Starts with Windows from the first day, unless the person has turned that off.
            if (Board.Load(Paths.State)?.Match.Startup ?? true) Pins.WriteStartup(Paths.InstalledExe);
            Register();
            Process.Start(new ProcessStartInfo(Paths.InstalledExe, "--startup") { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or System.Runtime.InteropServices.COMException)
        {
            Log.Write($"install: {e.GetType().Name} {e.HResult:X8}");
            Warn($"DeskSpace could not be installed.\n\n{e.Message}");
        }
    }

    private static void CleanupLegacyDeskShelf()
    {
        try
        {
            if (File.Exists(Pins.LegacyStartupLink)) File.Delete(Pins.LegacyStartupLink);
        }
        catch { }
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(LegacyListed, throwOnMissingSubKey: false);
        }
        catch { }
        try
        {
            if (Directory.Exists(Pins.LegacyStartFolder))
            {
                foreach (var link in Directory.GetFiles(Pins.LegacyStartFolder, "*.lnk"))
                {
                    var id = LinkAppId(link);
                    var (target, args, _) = ReadLink(link);
                    if (id == Pins.LegacyHomeId || id == Pins.HomeId)
                    {
                        File.Delete(link);
                    }
                    else if (id is not null && id.StartsWith(Pins.LegacyGroupIdPrefix, StringComparison.Ordinal))
                    {
                        var dst = Path.Combine(Pins.StartFolder, Path.GetFileName(link));
                        if (!File.Exists(dst))
                        {
                            File.Copy(link, dst, false);
                            EditLink(dst, target: Paths.InstalledExe);
                        }
                        File.Delete(link);
                    }
                    else if (target.EndsWith("DeskShelf.exe", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(args))
                    {
                        File.Delete(link);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(Pins.LegacyStartFolder).Any())
                    Directory.Delete(Pins.LegacyStartFolder);
            }
        }
        catch (Exception e) { Log.Write($"cleanup legacy start menu: {e.GetType().Name}"); }
        try
        {
            var oldDir = Paths.LegacyInstallFolder;
            if (Directory.Exists(oldDir))
            {
                foreach (var name in new[] { "DeskShelf.exe", "DeskShelf.exe.new", "DeskSpaceHost.exe", "DeskSpaceHost.exe.new" })
                {
                    var f = Path.Combine(oldDir, name);
                    if (File.Exists(f)) File.Delete(f);
                }
                if (!Directory.EnumerateFileSystemEntries(oldDir).Any())
                    Directory.Delete(oldDir);
            }
        }
        catch (Exception e) { Log.Write($"cleanup legacy install dir: {e.GetType().Name}"); }
    }

    private static void Warn(string text) => MessageBox.Show(text, "DeskSpace", MessageBoxButton.OK, MessageBoxImage.Warning);

    // Two installers at once would write the same file.
    private static Mutex? OneAtATime()
    {
        var only = new Mutex(true, Setup, out var first);
        if (first) return only;
        only.Dispose();
        Warn("DeskSpace is already being installed or removed.");
        return null;
    }

    // Copied beside the old program and swapped in, so a full disk or a crash cannot leave half of one.
    internal static void Replace(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        var fresh = to + ".new";
        try
        {
            File.Copy(from, fresh, true);
            for (var attempt = 0; ; attempt++)
                try { File.Move(fresh, to, true); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20) { Thread.Sleep(250); } // the old program is still letting go
        }
        finally
        {
            try { if (File.Exists(fresh)) File.Delete(fresh); } catch { }
        }
    }

    // Ask the running DeskSpace (or legacy DeskShelf) to close cleanly; kill only after graceful timeout.
    private static bool StopRunning(out string? program)
    {
        program = null;
        if (!StopOneInstance(Program.Single, Program.Channel, out var p1)) return false;
        if (!StopOneInstance(Program.LegacySingle, Program.LegacyChannel, out var p2)) return false;
        program = p1 ?? p2;
        return true;
    }

    private static bool StopOneInstance(string mutexName, string channelName, out string? program)
    {
        program = null;
        if (!Mutex.TryOpenExisting(mutexName, out var held)) return true;
        held.Dispose();
        if (Program.Send("quit", channelName) is not { } id) return false;
        try
        {
            using var other = Process.GetProcessById(id);
            try { program = other.MainModule?.FileName; }
            catch (Win32Exception e) { Log.Write($"stop: {e.GetType().Name}"); }
            if (other.WaitForExit(15000)) return true;
            other.Kill();
            return other.WaitForExit(4000);
        }
        catch (ArgumentException) { return true; } // it has already gone
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            Log.Write($"stop: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>Brings data across once from legacy %LOCALAPPDATA%\DeskShelf or earlier folder-based copies.</summary>
    public static void Migrate(string? running = null)
    {
        if (Directory.Exists(Paths.LegacyData) && MigrateFrom(Paths.LegacyData, Paths.Data)) return;
        var programs = new[] { running, Pins.StartupTarget() }.Concat(OurShortcuts().Select(link => (string?)ReadLink(link).Target));
        var folders = programs.Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetDirectoryName(p)!)
            .Append(AppContext.BaseDirectory).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var old in folders)
            if (File.Exists(Path.Combine(old, "DeskShelf.dll")) && MigrateFrom(old, Paths.Data)) return;
    }

    internal static bool MigrateFrom(string old, string data)
    {
        var state = Path.Combine(data, "board.json");
        if (Same(old, data) || File.Exists(state) || !File.Exists(Path.Combine(old, "board.json"))) return false;
        Directory.CreateDirectory(data);
        foreach (var file in Directory.EnumerateFiles(old, "old-wallpaper.*")) File.Copy(file, Path.Combine(data, Path.GetFileName(file)), true);
        foreach (var folder in new[] { "taskbar-original", "taskbar-icons", "pins", "glyphs", "widgets", "running-icons", "wallpapers", "deskspace" })
        {
            var source = Path.Combine(old, folder);
            if (!Directory.Exists(source)) continue;
            var target = Directory.CreateDirectory(Path.Combine(data, folder)).FullName;
            CopyDirectoryContents(source, target);
        }
        var backup = Path.Combine(old, "board.json.bak");
        if (File.Exists(backup)) File.Copy(backup, state + ".bak", true);

        // The layout is finished under another name: its own name says the whole move is done.
        var draft = state + ".moving";
        File.Copy(Path.Combine(old, "board.json"), draft, true);
        if (Board.Load(draft) is { } board && board.Match.OldWallpaper.Length > 0)
        {
            var moved = Path.Combine(data, Path.GetFileName(board.Match.OldWallpaper));
            if (File.Exists(moved)) { board.Match.OldWallpaper = moved; board.Save(draft); }
        }
        File.Move(draft, state);
        File.Delete(draft + ".bak");
        Log.Write("moved the layout from an earlier copy");
        return true;
    }

    private static void CopyDirectoryContents(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        foreach (var sub in Directory.EnumerateDirectories(source))
        {
            var dstSub = Directory.CreateDirectory(Path.Combine(target, Path.GetFileName(sub))).FullName;
            CopyDirectoryContents(sub, dstSub);
        }
    }

    /// <summary>Pinned buttons keep working when DeskSpace moves: point the ones that open it at this copy.</summary>
    public static void Retarget()
    {
        if (!IsThisTheCopyToKeep) return;
        foreach (var link in OurShortcuts())
        {
            var (target, arguments, _) = ReadLink(link);
            if (Same(target, Environment.ProcessPath!) || !(IsInstalledCopy || !File.Exists(target))) continue;
            if (arguments.StartsWith("--group ") || arguments.StartsWith("--open ")) EditLink(link, target: Environment.ProcessPath);
        }
    }

    // What each pinned folder or app runs, so a later install can make its Start entry again.
    internal static List<string> PinArguments() =>
        OurShortcuts().Select(link => ReadLink(link).Arguments)
            .Where(a => a.StartsWith("--group ") || a.StartsWith("--open ")).Distinct().ToList();

    /// <summary>Takes away the pins of folders that are no longer on any screen.</summary>
    public static void DropPins(IReadOnlyList<string> gone)
    {
        var dead = gone.Select(id => "--group " + id).ToHashSet(StringComparer.Ordinal);
        foreach (var link in OurShortcuts().Where(l => dead.Contains(ReadLink(l).Arguments)).ToList()) Pins.Remove(link);
    }

    // Windows lets only the person pin to the taskbar, so this brings back the Start entries to pin from.
    internal static void RestorePins(Board board, string icons, string startFolder)
    {
        foreach (var arguments in board.PinsToRestore.ToList())
        {
            var value = arguments[(arguments.IndexOf(' ') + 1)..];
            var pin = arguments.StartsWith("--group ")
                ? board.AllTiles.FirstOrDefault(t => t.Id == value) is { } tile ? PinTarget.Group(tile) : null
                : PinTarget.App(Pins.Unquote(value));
            try { if (pin is not null && pin.Apps.Any(Board.Exists)) Pins.Make(pin, Look.Theme.Recolor, icons, startFolder); }
            catch (Exception e) { Log.Write($"restore pin: {e.GetType().Name} {e.HResult:X8}"); }
            board.PinsToRestore.Remove(arguments);
        }
    }

    // Shortcuts on the taskbar and in our Start folder (including legacy DeskShelf) that carry our identity.
    internal static IEnumerable<string> OurShortcuts() =>
        new[] { Match.TaskbarFolder, Pins.StartFolder, Pins.LegacyStartFolder }
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*.lnk"))
            .Where(link => LinkAppId(link) is { } id &&
                (id == Pins.HomeId || id.StartsWith(Pins.GroupIdPrefix, StringComparison.Ordinal) ||
                 id == Pins.LegacyHomeId || id.StartsWith(Pins.LegacyGroupIdPrefix, StringComparison.Ordinal)));

    // Listed under Settings, Apps, like any installed program.
    private static void Register()
    {
        using var key = Registry.CurrentUser.CreateSubKey(Listed);
        key.SetValue("DisplayName", "DeskSpace");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "DeskSpace");
        key.SetValue("DisplayIcon", Paths.InstalledExe);
        key.SetValue("InstallLocation", Paths.InstallFolder);
        key.SetValue("UninstallString", $"\"{Paths.InstalledExe}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{Paths.InstalledExe}\" --uninstall --quiet");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    public static void Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show($"Remove DeskSpace? Your Windows look is put back. Your layout stays in {Paths.Data} in case you return.",
                "DeskSpace", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        using var only = OneAtATime();
        if (only is null) return;
        if (!StopRunning(out _)) { Warn("DeskSpace is still running and did not close. Close it and try again."); return; }
        // Held while removing, so a click on a pinned group cannot start it again halfway through.
        using var alone = new Mutex(true, Program.Single, out var first);
        if (!first) { Warn("DeskSpace started again while being removed. Try once more."); return; }
        if (Board.Load(Paths.State) is { } board)
        {
            board.Match.Resume = board.Match.Applied;
            board.PinsToRestore = PinArguments();
            Match.Restore(board, Paths.Data);
            board.Save(Paths.State);
        }
        foreach (var link in OurShortcuts().ToList()) Pins.Remove(link);
        Pins.SetStartup(false);
        UninstallBridgeFiles(Paths.InstallFolder, Paths.Data, wipeData: false, hkcuOverride: null);
        if (Directory.Exists(Pins.StartFolder) && !Directory.EnumerateFileSystemEntries(Pins.StartFolder).Any()) Directory.Delete(Pins.StartFolder);
        RemoveLater(Environment.ProcessId, Paths.InstalledExe, @"HKCU:\" + Listed, Setup)?.Dispose();
    }

    /// <summary>
    /// Ensures all 5 HKCU Native Messaging browser keys exist and point to a valid manifest in dataDir
    /// targeting ResolvePreferredHostExe(appDir). Returns true if (re-)registered.
    /// </summary>
    internal static bool EnsureBridgeRegisteredIfMissing(string appDir, string dataDir, RegistryKey? hkcuOverride = null)
    {
        var root = hkcuOverride ?? Registry.CurrentUser;
        var preferredHost = Bridge.NativeMessagingInstaller.ResolvePreferredHostExe(appDir);
        var dsDataDir = Path.Combine(Path.GetFullPath(dataDir), "deskspace");
        var expectedManifest = Path.GetFullPath(Path.Combine(dsDataDir, Bridge.BridgeProtocol.HostName + ".json"));
        try
        {
            var allValid = true;
            foreach (var (_, subKeyPath) in Bridge.NativeMessagingInstaller.BrowserRegistryPaths)
            {
                using var existingKey = root.OpenSubKey(subKeyPath, writable: false);
                var existingManifest = existingKey?.GetValue("") as string;
                if (string.IsNullOrWhiteSpace(existingManifest) ||
                    !File.Exists(existingManifest) ||
                    !Same(existingManifest, expectedManifest))
                {
                    allValid = false;
                    break;
                }
            }
            if (allValid)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(expectedManifest));
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("path", out var pathEl) &&
                    pathEl.GetString() is { Length: > 0 } hostPath &&
                    File.Exists(hostPath) &&
                    Same(hostPath, preferredHost))
                {
                    return false;
                }
            }
        }
        catch { /* Treat corrupt or unreadable manifest as missing and heal cleanly. */ }

        var manifestPath = Bridge.NativeMessagingInstaller.WriteHostManifest(
            dsDataDir, preferredHost, new[] { Bridge.NativeMessagingInstaller.OfficialExtensionId });
        Bridge.NativeMessagingInstaller.RegisterAllBrowsers(manifestPath, hkcuOverride);
        return true;
    }

    /// <summary>
    /// Installs sibling DeskSpaceHost.exe (when present), writes UTF-8 BOM-less com.deskspace.host.json
    /// using the pinned OfficialExtensionId (never placeholder aaaa...), and registers all 5 HKCU browsers.
    /// </summary>
    internal static (string HostExePath, string ManifestPath) InstallBridgeFiles(
        string sourceDir,
        string targetBinDir,
        string dataDir,
        RegistryKey? hkcuOverride)
    {
        Directory.CreateDirectory(targetBinDir);
        var srcHost = Path.Combine(Path.GetFullPath(sourceDir), Bridge.NativeMessagingInstaller.DedicatedHostExeName);
        var dstHost = Path.Combine(Path.GetFullPath(targetBinDir), Bridge.NativeMessagingInstaller.DedicatedHostExeName);
        if (File.Exists(srcHost) && !string.Equals(srcHost, dstHost, StringComparison.OrdinalIgnoreCase))
            Replace(srcHost, dstHost);

        var preferredHost = Bridge.NativeMessagingInstaller.ResolvePreferredHostExe(targetBinDir);
        var dsDataDir = Path.Combine(Path.GetFullPath(dataDir), "deskspace");
        var manifestPath = Bridge.NativeMessagingInstaller.WriteHostManifest(
            dsDataDir, preferredHost, new[] { Bridge.NativeMessagingInstaller.OfficialExtensionId });
        Bridge.NativeMessagingInstaller.RegisterAllBrowsers(manifestPath, hkcuOverride);
        return (preferredHost, manifestPath);
    }

    /// <summary>Removes HKCU Native Messaging keys, host manifest, and DeskSpaceHost.exe cleanly.</summary>
    internal static void UninstallBridgeFiles(
        string targetBinDir,
        string dataDir,
        bool wipeData,
        RegistryKey? hkcuOverride)
    {
        Bridge.NativeMessagingInstaller.UnregisterAllBrowsers(hkcuOverride);
        var dsDataDir = Path.Combine(Path.GetFullPath(dataDir), "deskspace");
        var manifestPath = Path.Combine(dsDataDir, Bridge.BridgeProtocol.HostName + ".json");
        try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }
        var dstHost = Path.Combine(Path.GetFullPath(targetBinDir), Bridge.NativeMessagingInstaller.DedicatedHostExeName);
        try { if (File.Exists(dstHost)) File.Delete(dstHost); } catch { }
        if (wipeData && Directory.Exists(dsDataDir))
        {
            try { Directory.Delete(dsDataDir, recursive: true); } catch { }
        }
    }

    // A program cannot delete its own file while running, so PowerShell finishes once that process has
    // gone. Only the program is removed, and its folder only if nothing else is in it. The paths travel
    // as environment variables, never as part of the command. It takes over the installer's lock, so a
    // reinstall cannot begin until it has finished.
    internal static Process? RemoveLater(int waitFor, string program, string registryKey, string lockName)
    {
        const string script =
            "$lock = New-Object System.Threading.Mutex($false, $env:DS_LOCK); " +
            "try { [System.Threading.EventWaitHandle]::OpenExisting($env:DS_READY).Set() | Out-Null } catch { exit 1 }; " + // nobody waiting: do nothing
            "try { $lock.WaitOne(60000) | Out-Null } catch { }; " +
            "Wait-Process -Id $env:DS_WAIT -ErrorAction SilentlyContinue; " +
            "$d = Split-Path -LiteralPath $env:DS_PROGRAM; " +
            "$h = Join-Path $d 'DeskSpaceHost.exe'; " +
            "foreach ($f in $env:DS_PROGRAM, ($env:DS_PROGRAM + '.new'), $h, ($h + '.new')) { " +
            "for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $f); $i++) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 250 } }; " +
            "if ((Test-Path -LiteralPath $d) -and -not (Get-ChildItem -LiteralPath $d -Force)) { Remove-Item -LiteralPath $d }; " +
            "if ($env:DS_KEY -and -not (Test-Path -LiteralPath $env:DS_PROGRAM)) { Remove-Item -LiteralPath $env:DS_KEY -Recurse -ErrorAction SilentlyContinue }";
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(argument);
        start.Environment["DS_WAIT"] = waitFor.ToString();
        start.Environment["DS_PROGRAM"] = program;
        start.Environment["DS_KEY"] = registryKey;
        start.Environment["DS_LOCK"] = lockName;
        var ready = "DeskShelf.removing." + Guid.NewGuid().ToString("N");
        start.Environment["DS_READY"] = ready;
        start.Environment.Remove("PSModulePath"); // another PowerShell's modules would get in the way
        using var listening = new EventWaitHandle(false, EventResetMode.ManualReset, ready);
        var helper = Process.Start(start);
        // Until the helper holds the lock too, ours must not be let go. One that cannot manage that is
        // stopped: better a program left behind than a later install deleted.
        if (helper is not null && !listening.WaitOne(TimeSpan.FromSeconds(90))) // a first PowerShell start can be very slow
        {
            Log.Write("uninstall: the helper did not start in time");
            helper.Kill();
        }
        return helper;
    }
}
