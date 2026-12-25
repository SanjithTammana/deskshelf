using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DeskShelf;

internal enum FileState { Unknown, File, Folder, Gone, Silent }

internal sealed record FolderFile(string Path, long When);

/// <summary><see cref="Problem"/> is what to say instead of files.</summary>
internal sealed record FolderRead(string? Problem, IReadOnlyList<FolderFile> Newest, long Stamp);

/// <summary>
/// Files as the shelf, folder and photos widgets see them. Nothing here moves, renames, deletes or writes one.
/// What reaches outside can be replaced by the tests.
/// </summary>
internal static class FileItems
{
    public static Func<string, FileState> State = StateReal;
    /// <summary>The newest files of a folder, or null when it has not changed since the stamp given.</summary>
    public static Func<string, int, long?, FolderRead?> Newest = NewestReal;
    public static Action<string> Launch = path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    public static Func<DependencyObject, DataObject, DragDropEffects, DragDropEffects> Drag = (from, data, effects) => DragDrop.DoDragDrop(from, data, effects);
    public static Func<string?> PickFolder = () =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder" };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };
    public static Func<string> Downloads = () =>
        // Not verified: a redirected folder on a server that is away must not hold up the screen.
        SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0x4000, IntPtr.Zero, out var path) == 0 ? path : "";
    public static Func<string> Pictures = () => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify);

    /// <summary>The one spelling of a drive or share path, or null for anything else. Never looks at the disk.</summary>
    public static string? Full(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32_000 || path.Contains('\0') || Halved(path)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            // GetFullPath looks up a name with a ~ on the disk: on a dead share that is a long wait on the screen's thread.
            var full = Path.TrimEndingDirectorySeparator(path.Contains('~') ? path.Replace('/', '\\') : Path.GetFullPath(path));
            // No device paths, and no second colon: that names a hidden stream inside a file.
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal) || full.IndexOf(':', Math.Min(2, full.Length)) >= 0) return null;
            return full;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    // Half a character cannot be saved and read back as the same name.
    private static bool Halved(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(text[i])) return true;
        return false;
    }

    public static string Name(string path)
    {
        var name = Path.GetFileName(path);
        var clean = BluetoothDevices.Clean(name.Length > 0 ? name : path);
        return clean.Length > 0 ? clean : "no name";
    }

    public static string Kind(string path)
    {
        var kind = BluetoothDevices.Clean(Path.GetExtension(path).TrimStart('.')).ToUpperInvariant();
        return kind.Length <= 4 ? kind : kind[..(char.IsHighSurrogate(kind[3]) ? 3 : 4)];
    }

    /// <summary>Work that may sit on a dead share for a minute, on a thread of its own.</summary>
    public static Task<T> Away<T>(Func<T> work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static (string Path, long At) _opened;

    /// <summary>Null when it was opened, else a word or two on why not.</summary>
    public static Task<string?> Open(string path)
    {
        // A double click, from habit, must not open two copies.
        if (path == _opened.Path && Environment.TickCount64 - _opened.At < 1000) return Task.FromResult<string?>(null);
        _opened = (path, Environment.TickCount64);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => done.SetResult(OpenHere(path))) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); // what Windows' own opening wants
        thread.Start();
        return done.Task;
    }

    private static string? OpenHere(string path)
    {
        try
        {
            if (Full(path) is not { } plain) return "Can't open";
            var full = Path.GetFullPath(plain); // what is checked below is what is opened
            var folder = Directory.Exists(full);
            if (!folder && !File.Exists(full)) return "Missing";
            // With the slash, Windows cannot take a folder for a program of the same name beside it.
            if (folder && !full.EndsWith('\\')) full += "\\";
            if (!folder && !Opening.Allowed(full, null)) return "Can't open";
            Launch(full);
            return null;
        }
        catch (Exception e) { Log.Write($"open: {e.GetType().Name} {e.HResult:X8}"); return "Failed"; }
    }

    public const DragDropEffects Given = DragDropEffects.Copy | DragDropEffects.Link; // never Move

    public static void DragOut(DependencyObject source, string path, string from)
    {
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, new[] { path });
        data.SetData(Widgets.OwnDrag, from);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy)));
        try { Drag(source, data, Given); }
        catch (Exception e) { Log.Write($"drag: {e.GetType().Name} {e.HResult:X8}"); }
    }

    private static FileState StateReal(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0 ? FileState.Folder : FileState.File; }
        catch (UnauthorizedAccessException) { return FileState.File; } // there, but closed to us
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return FileState.Gone; }
    }

    // What is still being downloaded or written is not a file to hand anyone.
    private static bool Unfinished(string name) => name.StartsWith("~$", StringComparison.Ordinal)
        || Path.GetExtension(name).ToLowerInvariant() is ".crdownload" or ".part" or ".partial" or ".tmp" or ".download";

    private static FolderRead? NewestReal(string folder, int most, long? known)
    {
        try
        {
            var there = new DirectoryInfo(folder);
            if (!there.Exists) return new FolderRead("Folder not found", Array.Empty<FolderFile>(), 0);
            var stamp = there.LastWriteTimeUtc.Ticks; // changes when a file comes, goes or is renamed
            if (stamp == known) return null;
            var newest = new PriorityQueue<FolderFile, long>();
            foreach (var file in there.EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
            {
                if (Unfinished(file.Name)) continue;
                // Unpacking and copying keep the old date of writing; the date it got here is the later one.
                var when = Math.Max(file.CreationTimeUtc.Ticks, file.LastWriteTimeUtc.Ticks);
                newest.Enqueue(new FolderFile(file.FullName, when), when);
                if (newest.Count > most) newest.Dequeue();
            }
            return new FolderRead(null, newest.UnorderedItems.Select(i => i.Element).OrderByDescending(f => f.When).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(), stamp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return new FolderRead("Can't read folder", Array.Empty<FolderFile>(), 0);
        }
    }

    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid folder, int flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}

/// <summary>One file or folder on a widget: a click opens it, a drag carries a copy of it elsewhere.</summary>
internal sealed class FileCell
{
    private readonly Border _icon = new() { Width = 34, Height = 34, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _name;
    private readonly string _owner;
    private ImageSource? _picture;
    private bool _asked;
    private Point? _pressed;
    private DispatcherTimer? _revert;

    public string Path { get; }
    public Border View { get; }
    public FileState State { get; private set; }
    public Button? Remove { get; }

    public FileCell(string path, string owner, double width, double height, Action<string>? remove = null)
    {
        (Path, _owner) = (path, owner);
        _name = Look.Text(FileItems.Name(path), 8.5);
        (_name.Width, _name.TextAlignment, _name.Margin) = (width - 4, TextAlignment.Center, new Thickness(0, 2, 0, 0));
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(_icon);
        stack.Children.Add(_name);
        var grid = new Grid();
        grid.Children.Add(stack);
        View = new Border { Width = width, Height = height, Background = Brushes.Transparent, CornerRadius = new CornerRadius(10), Child = grid, Tag = this, Cursor = Cursors.Hand };
        if (remove is not null)
        {
            Remove = Look.Button("×", () => remove(path), filled: true, radius: 7);
            (Remove.Width, Remove.Height, Remove.Padding, Remove.ToolTip) = (14, 14, new Thickness(0, 0, 0, 1), "Take off the shelf (the file stays)");
            (Remove.HorizontalAlignment, Remove.VerticalAlignment, Remove.Visibility) = (HorizontalAlignment.Right, VerticalAlignment.Top, Visibility.Hidden);
            grid.Children.Add(Remove);
        }
        View.MouseEnter += (_, _) => { View.Background = Look.Hover; if (Remove is not null) Remove.Visibility = Visibility.Visible; };
        View.MouseLeave += (_, _) => { View.Background = Brushes.Transparent; if (Remove is not null) Remove.Visibility = Visibility.Hidden; };
        // Handled, so that the board does not take this for a drag of the whole widget.
        View.MouseLeftButtonDown += (_, e) => { _pressed = e.GetPosition(View); View.CaptureMouse(); e.Handled = true; };
        View.MouseMove += (_, e) =>
        {
            if (_pressed is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
            var moved = e.GetPosition(View) - from;
            if (Math.Abs(moved.X) < 6 && Math.Abs(moved.Y) < 6) return;
            _pressed = null;
            View.ReleaseMouseCapture();
            DragOut();
        };
        View.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_pressed is null) return;
            _pressed = null;
            var inside = new Rect(View.RenderSize).Contains(e.GetPosition(View));
            View.ReleaseMouseCapture();
            if (inside) _ = Open();
        };
        View.LostMouseCapture += (_, _) => _pressed = null;
        Draw();
    }

    public void Show(FileState state)
    {
        if (state == State) return;
        State = state;
        Draw();
    }

    public void DragOut()
    {
        if (State is FileState.Gone or FileState.Silent) return;
        FileItems.DragOut(View, Path, _owner);
    }

    public async Task Open()
    {
        string? why;
        try { why = await FileItems.Open(Path).WaitAsync(Widgets.Patience); }
        catch (TimeoutException) { why = "No answer"; }
        if (why is null) return;
        _name.Text = why;
        _revert?.Stop();
        var revert = _revert = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        revert.Tick += (_, _) => { revert.Stop(); _name.Text = FileItems.Name(Path); };
        revert.Start();
    }

    public async Task LoadPicture(Func<bool> wanted)
    {
        if (_asked || !PictureFiles.Is(Path)) return;
        _asked = true;
        var picture = await PictureFiles.Thumb(Path, wanted);
        if (picture is null) { _asked = wanted(); return; }
        _picture = picture;
        Draw();
    }

    private void Draw()
    {
        var gone = State is FileState.Gone or FileState.Silent;
        _icon.Opacity = gone ? 0.45 : 1;
        _name.Foreground = gone ? Look.Dim : Look.Ink;
        var folder = BluetoothDevices.Clean(System.IO.Path.GetDirectoryName(Path) ?? "");
        View.ToolTip = (State == FileState.Gone ? "Missing: " : State == FileState.Silent ? "Not answering: " : "") + FileItems.Name(Path) + (folder.Length > 0 ? "\n" + folder : "");
        if (gone) _icon.Child = Page(State == FileState.Gone ? "?" : "…", Brushes.Transparent);
        else if (State == FileState.Folder)
        {
            var shape = new Grid { Width = 32, Height = 26, VerticalAlignment = VerticalAlignment.Center };
            shape.Children.Add(new Border { Width = 14, Height = 6, Background = Look.Dim, CornerRadius = new CornerRadius(3, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
            shape.Children.Add(new Border { Height = 22, Background = Look.Dim, CornerRadius = new CornerRadius(1, 4, 4, 4), VerticalAlignment = VerticalAlignment.Bottom });
            _icon.Child = shape;
        }
        else if (_picture is not null)
            _icon.Child = new Border { CornerRadius = new CornerRadius(6), Background = new ImageBrush(_picture) { Stretch = Stretch.UniformToFill } };
        else _icon.Child = Page(FileItems.Kind(Path), Look.Faint);
    }

    private static Border Page(string words, Brush fill)
    {
        var text = Look.Text(words, 8, Look.Ink);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Width = 28, Height = 34, CornerRadius = new CornerRadius(5), Background = fill, BorderBrush = Look.Edge, BorderThickness = new Thickness(1), Child = text };
    }
}
