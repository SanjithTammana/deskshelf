using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DeskShelf;

internal static partial class Widgets
{
    private const string ReminderList = "_reminders", ReminderUndo = "_reminderUndo", ReminderScroll = "_reminderScroll";
    private const int ReminderLimit = 1000, ReminderLength = 500, ReminderDelay = 1100, ReminderHeight = 34;

    private sealed class Reminder
    {
        public string Text { get; set; } = "";
        public string? Due { get; set; }
    }

    private sealed record RemovedReminder(string Text, int Index);

    private static T? ReadReminders<T>(Tile t, string key)
    {
        var value = Option(t, key, "");
        if (value is null || value.Length is 0 or > 4_000_000) return default;
        try { return JsonSerializer.Deserialize<T>(value); }
        catch (Exception e) when (e is JsonException or ArgumentException) { return default; } // half a surrogate pair is the latter
    }

    private static FrameworkElement Reminders(Tile t, Action changed)
    {
        var items = (ReadReminders<List<Reminder?>>(t, ReminderList) ?? [])
            .OfType<Reminder>().Take(ReminderLimit).ToList();
        foreach (var item in items)
        {
            item.Text = FocusClean(item.Text, ReminderLength);
            if (FocusDate(item.Due) is null) item.Due = null;
        }
        items.RemoveAll(item => item.Text.Length == 0);

        var undo = ReadReminders<RemovedReminder>(t, ReminderUndo);
        if (undo is not null) undo = undo with { Text = FocusClean(undo.Text, ReminderLength) };
        var root = new DockPanel { Margin = new Thickness(10, 8, 10, 8) };
        var head = new DockPanel { Height = 22 };
        var entry = new DockPanel { Height = 24, Margin = new Thickness(0, 4, 0, 0) };
        var input = FocusInput(t, "_reminderDraft", "", "New reminder", ReminderLength);
        input.Margin = new Thickness(0, 1, 3, 1);
        var status = Look.Text("", 10, Look.Dim);
        var rows = new StackPanel();
        var checks = new List<CheckBox>();
        var list = new DockPanel();
        DockPanel.SetDock(status, Dock.Top);
        list.Children.Add(status);
        list.Children.Add(rows);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list };
        scroll.Resources.Add(typeof(ScrollBar), Look.ScrollStyle());

        var inactive = false;
        var restoring = true;
        Button undoButton = null!;
        void Draw()
        {
            undoButton.IsEnabled = undo is { Text.Length: > 0 } && items.Count < ReminderLimit;
            undoButton.Visibility = undoButton.IsEnabled ? Visibility.Visible : Visibility.Hidden; // hidden, so the header stays put
            status.Text = items.Count >= ReminderLimit ? "List is full" : items.Count == 0 ? "No reminders" : "";
            status.Visibility = status.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void Save()
        {
            t.Options[ReminderList] = JsonSerializer.Serialize(items);
            if (undo is null) t.Options.Remove(ReminderUndo);
            else t.Options[ReminderUndo] = JsonSerializer.Serialize(undo);
            Draw();
            changed();
        }

        void Insert(int index, Reminder item, bool fromDisk = false)
        {
            if (!fromDisk) items.Insert(index, item);
            var label = Look.Text(item.Text, 11);
            label.TextWrapping = TextWrapping.Wrap;
            label.MaxHeight = 29;
            var full = Look.Text(item.Text, 11);
            full.MaxWidth = 280;
            full.TextWrapping = TextWrapping.Wrap;
            var row = new CheckBox
            {
                Content = label, ToolTip = full, IsChecked = item.Due is not null,
                Foreground = Look.Ink, Background = Look.Surface, BorderBrush = Look.Dim,
                VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = ReminderHeight
            };
            System.Windows.Automation.AutomationProperties.SetName(row, item.Text);
            void Mark() => label.Foreground = row.IsChecked == true ? Look.Dim : Look.Ink;
            Mark();
            row.Click += (_, _) =>
            {
                if (inactive || row.Visibility != Visibility.Visible) return;
                item.Due = row.IsChecked == true ? FocusStamp(FocusAdd(FocusNow(), ReminderDelay)) : null;
                Mark();
                Save();
            };
            rows.Children.Insert(index < checks.Count ? rows.Children.IndexOf(checks[index]) : rows.Children.Count, row);
            checks.Insert(index, row);
        }

        void Add()
        {
            if (inactive || items.Count >= ReminderLimit) return;
            var words = FocusClean(input.Text, ReminderLength);
            if (words.Length == 0) return;
            Insert(items.Count, new Reminder { Text = words });
            input.Clear();
            Save();
            scroll.ScrollToEnd();
        }

        var add = FocusButton("Add", Add);
        add.Width = 36;
        DockPanel.SetDock(add, Dock.Right);
        entry.Children.Add(add);
        entry.Children.Add(input);
        input.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { Add(); e.Handled = true; } };
        undoButton = FocusButton("Undo", () =>
        {
            if (inactive || !undoButton.IsEnabled || undo is not { } removed) return;
            undo = null;
            var index = Math.Clamp(removed.Index, 0, items.Count);
            Insert(index, new Reminder { Text = removed.Text });
            Save();
            checks[index].BringIntoView();
        });
        undoButton.Width = 44;
        DockPanel.SetDock(undoButton, Dock.Right);
        head.Children.Add(undoButton);
        head.Children.Add(Heading("Reminders"));
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(entry, Dock.Bottom);
        root.Children.Add(head);
        root.Children.Add(entry);
        root.Children.Add(scroll);
        for (var i = 0; i < items.Count; i++) Insert(i, items[i], fromDisk: true);
        Draw();

        root.Loaded += (_, _) =>
        {
            inactive = false;
            if (!restoring) return;
            if (double.TryParse(Option(t, ReminderScroll, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var offset)
                && double.IsFinite(offset) && offset >= 0)
                scroll.ScrollToVerticalOffset(offset);
            restoring = false;
        };
        root.Unloaded += (_, _) => { if (!root.IsLoaded) inactive = true; }; // can arrive after it is back
        scroll.ScrollChanged += (_, e) =>
        {
            if (!inactive && !restoring && e.VerticalChange != 0)
                t.Options[ReminderScroll] = e.VerticalOffset.ToString(CultureInfo.InvariantCulture);
        };

        Live(root, 0.2, () =>
        {
            if (inactive || !root.IsLoaded) return;
            var now = FocusNow();
            var due = items.Select((item, index) => (Item: item, Index: index, At: item.Due is null ? null : FocusDate(item.Due)))
                .Where(x => x.At is not null && x.At <= now).OrderBy(x => x.At).ThenBy(x => x.Index).ToList();
            if (due.Count > 0)
            {
                var last = due[^1];
                undo = new RemovedReminder(last.Item.Text, last.Index - due.Count(x => x.Index < last.Index));
                foreach (var item in due.OrderByDescending(x => x.Index))
                {
                    var row = checks[item.Index];
                    if (row.IsKeyboardFocusWithin) input.Focus();
                    row.Visibility = Visibility.Hidden;
                    checks.RemoveAt(item.Index);
                    items.RemoveAt(item.Index);
                }
                Save();
            }
            // Leave the other rows still until the pointer leaves the list.
            if (scroll.IsMouseOver || rows.IsMouseCaptureWithin) return;
            var offset = scroll.VerticalOffset;
            var shift = 0d;
            for (var i = rows.Children.Count - 1; i >= 0; i--)
            {
                if (rows.Children[i].Visibility != Visibility.Hidden) continue;
                if ((i + 1) * ReminderHeight <= offset) shift += ReminderHeight;
                rows.Children.RemoveAt(i);
            }
            if (shift > 0) scroll.ScrollToVerticalOffset(offset - shift);
        });
        return root;
    }

    private static IEnumerable<(string Text, Action Run)> RemindersMenu(Tile t, Action changed) => [];
}
