using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace DeskShelf;

/// <summary>Search from anywhere with a shortcut, or just start typing on the desktop.</summary>
internal sealed partial class BoardWindow
{
    private const int HotkeyId = 0x4453, WmHotkey = 0x0312;
    private const uint Alt = 1, Ctrl = 2, Shift = 4, NoRepeat = 0x4000, Space = 0x20;
    private SearchWindow? _search;

    /// <summary>The shortcut that opens search, or null when other programs have taken them all.</summary>
    public string? SearchKey { get; private set; }

    private void WatchSearchKeys()
    {
        TextInput += (_, e) =>
        {
            if (Editing || _overlay is not null || Keyboard.FocusedElement is TextBox || e.Text.Length == 0 || char.IsControl(e.Text[0]) || e.Text == " ") return;
            Search(e.Text);
        };
        SourceInitialized += (_, _) =>
        {
            if (Simulating || _display is not null) return; // the main screen's board holds the shortcut
            var handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(handle)?.AddHook(Hotkey);
            foreach (var (name, modifiers, key) in new[] { ("Ctrl+Alt+Space", Ctrl | Alt, Space), ("Alt+Shift+Space", Alt | Shift, Space), ("Ctrl+Alt+K", Ctrl | Alt, (uint)'K') })
                if (RegisterHotKey(handle, HotkeyId, modifiers | NoRepeat, key)) { SearchKey = name; break; }
            if (SearchKey is null) Log.Write("search: every shortcut is already taken");
        };
    }

    private IntPtr Hotkey(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        if (message != WmHotkey || w.ToInt32() != HotkeyId) return IntPtr.Zero;
        handled = true;
        if (_search is not null) _search.Dismiss();
        else Search("");
        return IntPtr.Zero;
    }

    public SearchWindow Search(string typed)
    {
        _search?.Dismiss();
        Collapse();
        var box = _search = new SearchWindow(Searchable(), typed);
        box.Closed += (_, _) => { if (_search == box) _search = null; };
        box.Show();
        if (!Simulating) box.Activate();
        return box;
    }

    /// <summary>Everything on the screens, then everything installed, then what DeskShelf itself can do.</summary>
    public List<Found> Searchable()
    {
        var found = new List<Found>();
        var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        int Favour(string app, int here) => here + Math.Min(12, Board.Root.Uses.GetValueOrDefault(app) * 2);
        void App(string app, string name, string detail, int here)
        {
            if (names.Add(name)) found.Add(new Found(name, detail, app, () => Launch(app), Favour(app, here)));
        }
        foreach (var tile in Board.Tiles.Where(t => t.Kind == "apps"))
            foreach (var app in Present(tile))
                App(app, Board.Stem(app), tile.Name.Length > 0 ? tile.Name : Board.Pages > 1 ? $"page {tile.Page + 1}" : "", 3);
        foreach (var tile in Board.AllTiles.Where(t => t.Kind == "apps"))
            foreach (var app in Present(tile)) App(app, Board.Stem(app), tile.Name.Length > 0 ? tile.Name : "another screen", 2);
        foreach (var (name, id) in Apps.Latest ?? Array.Empty<(string, string)>().ToList())
        {
            Board.Labels.TryAdd(Board.StorePrefix + id, name);
            App(Board.StorePrefix + id, name, "installed", 0);
        }

        void Command(string title, Action run) => found.Add(new Found(title, "DeskShelf", null, run));
        Command("Add widget", ShowGallery);
        Command("Add app", ShowApps);
        Command("Themes", ShowThemes);
        Command("DeskSpace Control", () => OpenControlRequested?.Invoke());
        Command("Edit screen", () => SetEditing(true));
        Command("Add page", AddPage);
        for (var i = 0; i < Board.Pages && Board.Pages > 1; i++)
        {
            var page = i;
            Command($"Page {page + 1}", () => GoTo(page));
        }
        Command("Close DeskShelf", () => Application.Current.Shutdown());
        return found;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
}
