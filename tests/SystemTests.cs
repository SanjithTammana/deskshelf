using System.Diagnostics;
using System.IO.Pipes;

namespace DeskShelf;

/// <summary>Install, removal, shortcuts and the channel between two copies, all inside the test's own folders.</summary>
internal static class SystemTests
{
    public static async Task Run(Action<bool, string> check, string output, List<string> shortcuts)
    {
        var root = Path.Combine(output, "system");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        Files(check, root);
        await Removal(check, root);
        Turns(check, root);
        Shortcuts(check, root, shortcuts);
        await Channel(check);
        await Launch(check, root);

        var board = new Board();
        Match.Remember(board, Path.Combine(root, "remember"));
        check(board.Match.OldColors.Count == 3 && board.Match.OldAccent.Count == 7 && !board.Match.Applied,
            "how Windows looks is noted before anything is changed");
        Uninstalled(check, root, shortcuts);
        var noted = Match.Remember(board, Path.Combine(root, "remember"));
        board.Match.TaskbarColor = false;
        check(noted.TaskbarColor, "what gets changed is what was noted, not what is switched afterwards");
    }

    private static void Files(Action<bool, string> check, string root)
    {
        var from = Path.Combine(root, "new.exe");
        var to = Path.Combine(root, "installed", "DeskShelf.exe");
        File.WriteAllText(from, "two");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.WriteAllText(to, "one");
        Installer.Replace(from, to);
        check(File.ReadAllText(to) == "two" && !File.Exists(to + ".new"), "an update swaps the new program in");
        var failed = false;
        try { Installer.Replace(Path.Combine(root, "missing.exe"), to); }
        catch (IOException) { failed = true; }
        check(failed && File.ReadAllText(to) == "two" && !File.Exists(to + ".new"), "a failed update leaves the old program whole");
    }

    // Removal must take the program and nothing else, whatever the folder is called.
    private static async Task Removal(Action<bool, string> check, string root)
    {
        foreach (var (name, extra) in new[] { ("it's 100% a b&c [1] %TEMP%", true), ("only the program", false) })
        {
            var folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            var program = Path.Combine(folder, "DeskShelf.exe");
            File.WriteAllText(program, "program");
            var kept = Path.Combine(folder, "my notes.txt");
            if (extra) File.WriteAllText(kept, "mine");
            using var gone = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit") { CreateNoWindow = true, UseShellExecute = false })!;
            using var remover = Installer.RemoveLater(gone.Id, program, "", "DeskShelf.test." + Guid.NewGuid().ToString("N"))!;
            await remover.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            check(extra ? !File.Exists(program) && File.Exists(kept) : !Directory.Exists(folder),
                (extra ? "uninstall leaves files that are not DeskShelf's" : "uninstall removes the folder once it is empty") + $" (helper exit {remover.ExitCode})");
        }
    }

    // While an install or removal holds the lock, the helper must wait its turn.
    private static void Turns(Action<bool, string> check, string root)
    {
        var program = Path.Combine(root, "locked", "DeskShelf.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(program)!);
        File.WriteAllText(program, "program");
        var name = "DeskShelf.test." + Guid.NewGuid().ToString("N");
        using var held = new Mutex(true, name);
        using var gone = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit") { CreateNoWindow = true, UseShellExecute = false })!;
        using var remover = Installer.RemoveLater(gone.Id, program, "", name)!;
        Thread.Sleep(2000);
        var waited = File.Exists(program);
        held.ReleaseMutex();
        var finished = remover.WaitForExit(60_000);
        check(waited && finished && !File.Exists(program), "removal waits for any install in progress");
    }

    // What an uninstall notes, and what the next install makes of it.
    private static void Uninstalled(Action<bool, string> check, string root, List<string> shortcuts)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "again")).FullName;
        var saved = Path.Combine(folder, "old-wallpaper.jpg");
        File.WriteAllText(saved, "picture");
        var match = new MatchState();
        Match.KeepWallpaper(match, folder, saved); // the picture on show is the copy an uninstall put back
        check(match.OldWallpaper.Equals(saved, StringComparison.OrdinalIgnoreCase) && File.ReadAllText(saved) == "picture",
            "the saved wallpaper can be remembered again after a reinstall");

        var link = Path.Combine(folder, "pin.lnk");
        Native.WriteLink(link, Environment.ProcessPath!, "--group back", null, Pins.AumId("back"));
        Pins.Remove(link);
        check(!File.Exists(link), "removing a pin unpins and deletes it");

        var start = Path.Combine(folder, "start");
        var board = new Board
        {
            Tiles = { new Tile { Id = "back", Name = "Tools", Apps = { shortcuts[0], shortcuts[1] } } },
            PinsToRestore = { "--group back", "--group gone", "--open " + Pins.Quote(shortcuts[2]) },
        };
        Installer.RestorePins(board, Path.Combine(folder, "icons"), start);
        var made = Directory.GetFiles(start, "*.lnk").Select(f => Native.ReadLink(f).Arguments).ToList();
        check(made.Count == 2 && made.Contains("--group back") && board.PinsToRestore.Count == 0,
            "a reinstall brings back the Start entries of pinned folders and apps");
    }

    private static void Shortcuts(Action<bool, string> check, string root, List<string> shortcuts)
    {
        var real = Match.TaskbarFolder;
        var pins = Path.Combine(root, "pins");
        Directory.CreateDirectory(pins);
        try
        {
            Match.TaskbarFolder = pins;
            var other = Path.Combine(pins, "Someone else.lnk");
            Native.WriteLink(other, Path.Combine(root, "DeskShelf.exe"), "--group x", null, "Vendor.App");
            var ours = Path.Combine(pins, "Renamed download.lnk");
            Native.WriteLink(ours, Path.Combine(root, "DeskShelf-1.0.0-win-x64.exe"), "--group y", null, Pins.AumId("y"));
            var found = Installer.OurShortcuts().Where(l => l.StartsWith(pins)).ToList();
            check(found.SequenceEqual(new[] { ours }), "shortcuts are ours by their identity, not by a program's name");

            // Only the icon goes back: what an app's update changed in the meantime stays.
            var store = Path.Combine(root, "store");
            var link = Path.Combine(pins, "App.lnk");
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            Native.WriteLink(link, Path.Combine(system, "notepad.exe"), "", null, "Vendor.Updating");
            var icon = Native.IconOf(link);
            File.Delete(other);
            File.Delete(ours);
            Match.ThemeTaskbar(new Board(), store);
            var first = Native.IconOf(link).File;
            var themed = first.StartsWith(store, StringComparison.OrdinalIgnoreCase);
            Match.ThemeTaskbar(new Board(), store);
            check(Native.IconOf(link).File == first, "a pin already in the theme is left alone");
            Match.RestoreTaskbar(store);
            Match.ThemeTaskbar(new Board(), store);
            check(Native.IconOf(link).File is var again && again != first && File.Exists(again),
                "a pin themed again gets a file name Explorer has not seen");
            Native.EditLink(link, target: Path.Combine(system, "charmap.exe"), icon: Native.IconOf(link).File);
            Match.RestoreTaskbar(store);
            check(themed && Native.ReadLink(link).Target.EndsWith("charmap.exe", StringComparison.OrdinalIgnoreCase) && Native.IconOf(link) == icon,
                "restoring the taskbar keeps an app's newer shortcut and gives back its icon");
        }
        finally { Match.TaskbarFolder = real; }

        foreach (var path in new[] { @"D:\", @"C:\Program Files\App\app.exe", @"\\server\share\" })
            check(Pins.Unquote(Pins.Quote(path)) == path && !Pins.Quote(path).EndsWith("\\\"", StringComparison.Ordinal) | Pins.Quote(path).EndsWith("\\\\\"", StringComparison.Ordinal),
                $"a pinned path survives the command line ({path})");

        var before = new Dictionary<IntPtr, RunningIcons.Before> { [(IntPtr)42] = new(7, "Vendor.App", "\"app.exe\" --profile 2", "App (work)", "app.exe,3") };
        var notes = Path.Combine(root, "running");
        RunningIcons.Keep(notes, before);
        check(RunningIcons.Recall(notes) is var kept && kept.Count == 1 && kept[(IntPtr)42] == before[(IntPtr)42],
            "what a window said about itself is kept on disk for after a crash");
    }

    private static async Task Channel(Action<bool, string> check)
    {
        var was = Program.Channel;
        Program.Channel = "DeskShelf.test." + Guid.NewGuid().ToString("N"); // never the channel of a copy in use
        try
        {
            var heard = new TaskCompletionSource<string>();
            Program.Listen(request => { heard.TrySetResult(request); return Task.CompletedTask; });
            await Task.Delay(300);
            var peer = await Task.Run(() => Program.Send("quit"));
            var got = await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(got == "quit" && peer == Environment.ProcessId, "a second copy is heard, and learns which process answered");

            // the earlier version listened one way only; it must still be found
            var old = "DeskShelf.old." + Guid.NewGuid().ToString("N");
            Program.Channel = old;
            using var server = new NamedPipeServerStream(old, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            var waiting = server.WaitForConnectionAsync();
            var sending = Task.Run(() => Program.Send("quit"));
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            var line = await Program.ReadRequest(server);
            check(line == "quit" && await sending == Environment.ProcessId, "an earlier version's channel can be spoken to");

            var endless = await Program.ReadRequest(new MemoryStream(new byte[100_000]));
            var silent = "DeskShelf.silent." + Guid.NewGuid().ToString("N");
            using var stalled = new NamedPipeServerStream(silent, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var accept = stalled.WaitForConnectionAsync();
            using var client = new NamedPipeClientStream(".", silent, PipeDirection.Out);
            await client.ConnectAsync(2000);
            await accept;
            var dropped = false;
            try { await Program.ReadRequest(stalled).WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (OperationCanceledException) { dropped = true; }
            check(endless is null && dropped, "a request that is too long or never finishes is dropped");
        }
        finally { Program.Channel = was; }
    }

    // The published file itself: the check a release runs, and arguments it does not know.
    private static async Task Launch(Action<bool, string> check, string root)
    {
        static async Task<int> Run(params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return process.ExitCode;
        }

        var report = Path.Combine(root, "check result.txt");
        var code = await Run("--check", report);
        check(code == 0 && File.Exists(report) && File.ReadAllText(report).StartsWith("ok "), "the release check starts the program and draws an icon");
        check(await Run("--selftest") == 2 && await Run("--no-such-option") == 2, "unknown arguments do not start the desktop");
    }
}
