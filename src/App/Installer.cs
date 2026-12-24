using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using static DeskShelf.Native;

namespace DeskShelf;

/// <summary>
/// Per-user install, update and removal; no administrator rights. The program goes in one folder and
/// the person's layout in another, so an update only ever replaces the program.
/// </summary>
internal static class Installer
{
    private const string Listed = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeskShelf";

    public static string Version => typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static bool IsInstalled => File.Exists(Paths.InstalledExe);

    public static bool IsInstalledCopy => Same(Environment.ProcessPath, Paths.InstalledExe);

    /// <summary>The copy that may claim startup, Start and pinned buttons: the installed one, else whichever runs.</summary>
    public static bool IsThisTheCopyToKeep => IsInstalledCopy || !IsInstalled;

    private static bool Same(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Asks whether to install or update. True: there is nothing left for this process to do.</summary>
    public static bool Offer()
    {
        if (IsInstalledCopy) return false;
        var question = IsInstalled
            ? "Update the installed DeskShelf to this version? Your layout and themes are kept.\n\nYes: update and start it.\nNo: just run this copy once."
            : "Install DeskShelf for your account? No administrator rights are needed.\n\nYes: install and start it.\nNo: just run it this time.";
        switch (MessageBox.Show(question, "DeskShelf " + Version, MessageBoxButton.YesNoCancel, MessageBoxImage.Question))
        {
            case MessageBoxResult.Yes: Install(); return true;
            case MessageBoxResult.No: return false;
            default: return true;
        }
    }

    public static void Install()
    {
        try
        {
            if (!IsInstalledCopy)
            {
                var earlier = Pins.StartupTarget();
                StopRunning();
                CopyProgram(AppContext.BaseDirectory);
                Migrate(earlier);
            }
            Directory.CreateDirectory(Pins.StartFolder);
            WriteLink(Path.Combine(Pins.StartFolder, "DeskShelf.lnk"), Paths.InstalledExe, "", null, "DeskShelf.Home");
            Register();
            Process.Start(new ProcessStartInfo(Paths.InstalledExe, "--startup") { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Write($"install: {e.GetType().Name} {e.HResult:X8}");
            MessageBox.Show($"DeskShelf could not be installed.\n\n{e.Message}", "DeskShelf", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // A released build is one file. A development build is a folder of them.
    private static void CopyProgram(string from)
    {
        Directory.CreateDirectory(Paths.InstallFolder);
        if (!File.Exists(Path.Combine(from, "DeskShelf.dll")))
        {
            CopyOver(Environment.ProcessPath!, Paths.InstalledExe);
            return;
        }
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("board.json") || name.StartsWith("old-wallpaper") || name.EndsWith(".log")) continue;
            CopyOver(file, Path.Combine(Paths.InstallFolder, name));
        }
    }

    // The old program may take a moment to let go of its file.
    private static void CopyOver(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
            try { File.Copy(from, to, true); return; }
            catch (IOException) when (attempt < 20) { Thread.Sleep(250); }
    }

    // Ask a running DeskShelf to close, so it can tidy up; end it only if it cannot hear the request.
    private static void StopRunning()
    {
        var others = Process.GetProcessesByName("DeskShelf").Where(p => p.Id != Environment.ProcessId).ToList();
        if (others.Count == 0) return;
        Program.Send("quit");
        foreach (var other in others)
            using (other)
            {
                if (other.WaitForExit(6000)) continue;
                try { other.Kill(); other.WaitForExit(3000); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Log.Write($"stop: {e.GetType().Name}"); }
            }
    }

    /// <summary>Earlier copies kept their data beside the program; bring it across once.</summary>
    public static void Migrate(string? earlierExe)
    {
        foreach (var old in new[] { earlierExe is null ? null : Path.GetDirectoryName(earlierExe), AppContext.BaseDirectory })
            if (old is not null && File.Exists(Path.Combine(old, "DeskShelf.dll")) && MigrateFrom(old, Paths.Data)) return;
    }

    internal static bool MigrateFrom(string old, string data)
    {
        var state = Path.Combine(data, "board.json");
        if (Same(old, data) || File.Exists(state) || !File.Exists(Path.Combine(old, "board.json"))) return false;
        Directory.CreateDirectory(data);
        foreach (var file in Directory.EnumerateFiles(old, "old-wallpaper.*")) File.Copy(file, Path.Combine(data, Path.GetFileName(file)), true);
        foreach (var folder in new[] { "taskbar-original", "taskbar-icons", "pins", "glyphs" })
        {
            var source = Path.Combine(old, folder);
            if (!Directory.Exists(source)) continue;
            var target = Directory.CreateDirectory(Path.Combine(data, folder)).FullName;
            foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }
        var backup = Path.Combine(old, "board.json.bak");
        if (File.Exists(backup)) File.Copy(backup, state + ".bak", true);
        File.Copy(Path.Combine(old, "board.json"), state); // last: its presence means the move is complete

        if (Board.Load(state) is { } board && board.Match.OldWallpaper.Length > 0)
        {
            var moved = Path.Combine(data, Path.GetFileName(board.Match.OldWallpaper));
            if (File.Exists(moved)) { board.Match.OldWallpaper = moved; board.Save(state); }
        }
        Log.Write("moved the layout from an earlier copy");
        return true;
    }

    /// <summary>Pinned buttons keep working when DeskShelf moves: point the ones that open it at this copy.</summary>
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

    // Shortcuts on the taskbar and in our Start folder that run a DeskShelf, wherever it is.
    private static IEnumerable<string> OurShortcuts() =>
        new[] { Match.TaskbarFolder, Pins.StartFolder }
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*.lnk"))
            .Where(link => Path.GetFileName(ReadLink(link).Target).Equals("DeskShelf.exe", StringComparison.OrdinalIgnoreCase));

    // Listed under Settings, Apps, like any installed program.
    private static void Register()
    {
        using var key = Registry.CurrentUser.CreateSubKey(Listed);
        key.SetValue("DisplayName", "DeskShelf");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "DeskShelf");
        key.SetValue("DisplayIcon", Paths.InstalledExe);
        key.SetValue("InstallLocation", Paths.InstallFolder);
        key.SetValue("UninstallString", $"\"{Paths.InstalledExe}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{Paths.InstalledExe}\" --uninstall --quiet");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    public static void Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show($"Remove DeskShelf? Your Windows look is put back. Your layout stays in {Paths.Data} in case you return.",
                "DeskShelf", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        StopRunning();
        if (Board.Load(Paths.State) is { } board)
        {
            Match.Restore(board, Paths.Data);
            board.Save(Paths.State);
        }
        foreach (var link in OurShortcuts().ToList()) File.Delete(link);
        Pins.SetStartup(false);
        if (Directory.Exists(Pins.StartFolder) && !Directory.EnumerateFileSystemEntries(Pins.StartFolder).Any()) Directory.Delete(Pins.StartFolder);
        Registry.CurrentUser.DeleteSubKeyTree(Listed, false);
        // A program cannot delete itself while running, so a short-lived command finishes the job.
        if (IsInstalledCopy)
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & del /f /q \"{Paths.InstallFolder}\\*\" & rmdir \"{Paths.InstallFolder}\"")
                { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
    }
}
