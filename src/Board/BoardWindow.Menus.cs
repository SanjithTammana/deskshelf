using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DeskShelf;

internal sealed partial class BoardWindow
{
    private ContextMenu NewMenu()
    {
        var menu = new ContextMenu();
        var style = Look.MenuStyle();
        menu.Resources = style;
        menu.Style = (Style)style[typeof(ContextMenu)];
        return menu;
    }

    private ContextMenu DesktopMenu()
    {
        var menu = NewMenu();
        foreach (var (text, run) in new (string, Action)[]
        {
            (SearchKey is null ? "Search…" : $"Search…   {SearchKey}", () => Search("")), ("Add page", AddPage),
            ("Add widget…", ShowGallery), ("Add app…", ShowApps), ("Themes…", ShowThemes), (Editing ? "Done editing" : "Edit layout", () => SetEditing(!Editing)),
            ("Close DeskShelf (old desktop)", () => Application.Current.Shutdown())
        })
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        if (ScreensMenu() is { } screens) menu.Items.Insert(menu.Items.Count - 1, screens);
        return menu;
    }

    // Which monitors DeskShelf is on; only there when a second one is, or one has tiles waiting.
    public MenuItem? ScreensMenu()
    {
        if (Screens is not { } all || (all.Extra.Count == 0 && all.Away == 0)) return null;
        var menu = new MenuItem { Header = "Screens" };
        foreach (var (number, display, on) in all.Extra)
        {
            var item = new MenuItem { Header = $"Show on screen {number}  ({display.Bounds.Width:F0} × {display.Bounds.Height:F0})", IsChecked = on };
            // After the menu has closed: turning a screen off closes the window the menu belongs to.
            item.Click += (_, _) => Application.Current.Dispatcher.BeginInvoke(() => all.Turn(display.Id, !on));
            menu.Items.Add(item);
        }
        if (all.Away > 0)
        {
            var bring = new MenuItem { Header = "Bring apps from unplugged screens here" };
            bring.Click += (_, _) => all.BringHere();
            menu.Items.Add(bring);
        }
        return menu;
    }

    // ---- right-click menu ----

    public ContextMenu BuildMenu(Tile t, string? app)
    {
        var menu = NewMenu();

        ItemsControl into = menu;
        MenuItem Item(string text, Action? run = null, bool check = false)
        {
            var item = new MenuItem { Header = text, IsChecked = check };
            if (run is not null) item.Click += (_, _) => run();
            into.Items.Add(item);
            return item;
        }
        void Line() { if (into.Items.Count > 0) into.Items.Add(new Separator()); }

        if (t.Kind == "apps")
        {
            var one = app ?? (t.Apps.Count == 1 ? t.Apps[0] : null);
            if (one is not null)
            {
                var name = Board.Stem(one);
                Item($"Open {name}", () => Launch(one));
                if (!Board.IsStore(one))
                {
                    Item("Run as administrator", () => Launch(one, true));
                    Item("Open file location", () => Reveal(one));
                }
                Item($"Pin {name} to taskbar", () => PinRequested?.Invoke(PinTarget.App(one)));
                Item($"Add {name} widget", () => AddAppWidget(one, null));
                if (t.Apps.Count > 1) Item("Move out of group", () => { Board.Take(t, one); Board.Put(new Tile { Apps = { one }, Page = t.Page }, t.X, t.Y + t.H); Rebuild(); Changed(); });
                Item("Remove from screen", () => { Board.Take(t, one); Rebuild(); Changed(); });
            }
            if (t.Apps.Count > 1)
            {
                Line();
                Item("Pin group to taskbar", () => PinRequested?.Invoke(PinTarget.Group(t)));
                Item("Open all", () => { foreach (var a in Present(t)) Launch(a); });
                Item("Rename group", () =>
                {
                    Expand(t);
                    Activate();
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { _naming?.Focus(); _naming?.SelectAll(); });
                });
                Item("Ungroup", () =>
                {
                    Board.Tiles.Remove(t);
                    foreach (var a in t.Apps) Board.Put(new Tile { Apps = { a }, Page = t.Page }, t.X, t.Y);
                    Rebuild();
                    Changed();
                });
            }
        }
        else if (Widgets.Find(t.Kind) is { } kind)
        {
            var sizes = Item("Size");
            into = sizes;
            foreach (var (w, h) in kind.Sizes)
                Item($"{w} × {h}", () => { if (!Resize(t, w, h)) Notify("Not enough room there. Move the widget first."); else Changed(); }, t.W == w && t.H == h);
            into = menu;
            if (t.Kind == "clock")
            {
                void Choice(string title, string key, string fallback, params string[] values)
                {
                    into = menu;
                    var parent = Item(title);
                    into = parent;
                    foreach (var v in values)
                        Item(v, () => { t.Options[key] = v; Fill(t); Changed(); }, Widgets.Option(t, key, fallback) == v);
                    into = menu;
                }
                Choice("Face", "face", t.W == 1 && t.H == 1 ? "Analog" : "Dots", "Dots", "Digital", "Analog");
                Choice("Hours", "hours", "24", "12", "24");
            }
            if (t.Kind == "custom") Item("Edit widget…", () => BuildWidget(t));
            if (t.Kind == "custom") Item("Copy to share", () => ShareWidget(t));
            if (t.Kind == "weather") Item("Choose city…", () => ChooseCity(t));
            if (t.Kind == "agenda") Item("Calendar…", () => ChooseCalendar(t));
            if (t.Kind == "bluetooth") Item("Add or remove devices…", ShowDevices);
            foreach (var (text, run) in Widgets.Menu(t, () => { Rebuild(); Changed(); })) Item(text, run);
            Item("Remove widget", () => { Board.Tiles.Remove(t); Rebuild(); Changed(); });
        }

        Line();
        var move = Item("Move to page");
        into = move;
        for (var page = 0; page < Math.Min(Board.Pages + 1, Board.MostPages); page++)
        {
            var to = page;
            Item(page < Board.Pages ? $"Page {page + 1}" : "New page", () => MoveToPage(t, to), page == t.Page);
        }
        into = menu;
        if (Screens?.Elsewhere(this).ToList() is { Count: > 0 } others)
        {
            into = Item("Move to screen");
            foreach (var (name, window) in others) Item(name, () => Screens!.Send(t, this, window));
            into = menu;
        }
        Line();
        Item("Add widget…", ShowGallery);
        Item("Add app…", ShowApps);
        Item("Themes…", ShowThemes);
        Item("Edit screen", () => SetEditing(!Editing), Editing);
        if (ScreensMenu() is { } screens) menu.Items.Add(screens);
        Item("Close DeskShelf", () => Application.Current.Shutdown());
        return menu;
    }

    private void Menu(Tile t, string? app)
    {
        var menu = BuildMenu(t, app);
        if (_panel is not null) _panel.ContextMenu = menu;
        menu.Closed += (_, _) => { if (_panel is { IsMouseOver: false }) { _leave.Stop(); _leave.Start(); } };
        menu.IsOpen = true;
    }

    private static void Reveal(string app)
    {
        try
        {
            var target = app;
            if (app.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                string resolved = shell.CreateShortcut(app).TargetPath;
                if (File.Exists(resolved) || Directory.Exists(resolved)) target = resolved;
            }
            Process.Start("explorer.exe", $"/select,\"{target}\"");
        }
        catch (Exception e) { Log.Write($"reveal failed: {e.GetType().Name}"); }
    }
}
