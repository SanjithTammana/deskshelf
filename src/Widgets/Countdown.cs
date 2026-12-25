using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DeskShelf;

internal static partial class Widgets
{
    internal static Func<DateOnly> CountdownToday = () => DateOnly.FromDateTime(DateTime.Today);

    private const string CountdownFormat = "yyyy-MM-dd";
    private const string CountEditing = "_countEditing", CountName = "_countName", CountDate = "_countDate";

    private static bool ParseCountdown(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, CountdownFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static FrameworkElement Countdown(Tile t, Action changed)
    {
        var root = new Grid { Margin = new Thickness(t.W == 1 ? 6 : 12, 5, t.W == 1 ? 6 : 12, 5) };
        var face = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        root.Children.Add(face);
        var name = Look.Text(FocusClean(Option(t, "countName", ""), 100), t.W == 1 ? 10 : 12);
        var days = Look.Text("", t.W == 1 ? 12 : 23);
        var date = Look.Text("", 9, Look.Dim);
        face.Children.Add(name);
        face.Children.Add(days);
        face.Children.Add(date);

        var inactive = false;
        var editor = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        root.Children.Add(editor);
        var titleInput = FocusInput(t, CountName, Option(t, "countName", ""), "Name", 100);
        var dateInput = FocusInput(t, CountDate, Option(t, "countDate", ""), "Date (YYYY-MM-DD)", 10);
        var hint = Look.Text("YYYY-MM-DD", 9, Look.Dim);
        editor.Children.Add(titleInput);
        editor.Children.Add(dateInput);
        editor.Children.Add(hint);
        var buttons = new UniformGrid { Columns = 2, Height = 21 };
        editor.Children.Add(buttons);

        void Draw()
        {
            var editing = Option(t, CountEditing, "") == "yes";
            editor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            face.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            var label = FocusClean(Option(t, "countName", ""), 100);
            name.Text = label.Length > 0 ? label : "Countdown";
            name.ToolTip = name.Text;
            if (!ParseCountdown(Option(t, "countDate", ""), out var target))
            {
                days.Text = "Set a date";
                date.Text = "";
                return;
            }

            var left = target.DayNumber - CountdownToday().DayNumber;
            days.Text = left switch
            {
                0 => "Today",
                1 => "1 day",
                -1 => "1 day ago",
                > 0 => FormattableString.Invariant($"{left} days"),
                _ => FormattableString.Invariant($"{-left} days ago")
            };
            if (t.W == 1 && days.Text.Length > 12) days.FontSize = 9;
            else days.FontSize = t.W == 1 ? 12 : 23;
            date.Text = target.ToString(CountdownFormat, CultureInfo.InvariantCulture);
        }

        void CloseEditor()
        {
            t.Options.Remove(CountEditing);
            t.Options.Remove(CountName);
            t.Options.Remove(CountDate);
            Draw();
            changed(); // or the editor is open again at the next start
        }

        void Save()
        {
            if (inactive || editor.Visibility != Visibility.Visible) return;
            if (!ParseCountdown(dateInput.Text.Trim(), out var target))
            {
                hint.Text = "Invalid date";
                dateInput.Focus();
                return;
            }
            t.Options["countName"] = FocusClean(titleInput.Text, 100);
            t.Options["countDate"] = target.ToString(CountdownFormat, CultureInfo.InvariantCulture);
            CloseEditor();
            changed();
        }

        var edit = FocusButton("Edit", () =>
        {
            if (inactive) return;
            titleInput.Text = Option(t, "countName", "") ?? "";
            dateInput.Text = Option(t, "countDate", "") ?? "";
            hint.Text = "YYYY-MM-DD";
            t.Options[CountEditing] = "yes";
            Draw();
            titleInput.Focus();
        });
        edit.Height = 21;
        face.Children.Add(edit);
        buttons.Children.Add(FocusButton("Save", Save));
        buttons.Children.Add(FocusButton("Cancel", () => { if (!inactive) CloseEditor(); }));
        editor.PreviewKeyDown += (_, e) =>
        {
            if (inactive) return;
            if (e.Key == Key.Enter) Save();
            else if (e.Key == Key.Escape) CloseEditor();
            else return;
            e.Handled = true;
        };
        root.Loaded += (_, _) => inactive = false;
        root.Unloaded += (_, _) => { if (!root.IsLoaded) inactive = true; }; // can arrive after it is back
        Live(root, 1, Draw);
        return root;
    }

    private static IEnumerable<(string Text, Action Run)> CountdownMenu(Tile t, Action changed)
    {
        yield return ("Edit countdown", () =>
        {
            t.Options[CountEditing] = "yes";
            t.Options["countEditor"] = Option(t, "countEditor", "") == "open" ? "edit" : "open";
            changed();
        });
    }

    private static TextBox FocusInput(Tile t, string draft, string fallback, string label, int length)
    {
        var text = Option(t, draft, fallback) ?? "";
        if (text.Length > length)
            text = text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
        var box = new TextBox
        {
            Text = text, FontFamily = Look.Mono, FontSize = 10, Foreground = Look.Ink, CaretBrush = Look.Ink,
            Background = Look.Hover, BorderThickness = new Thickness(0), Padding = new Thickness(3, 1, 3, 1),
            Height = 19, Margin = new Thickness(0, 0, 0, 2), MaxLength = length, ToolTip = label, Tag = (t, draft)
        };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        var unloaded = false;
        box.Loaded += (_, _) => unloaded = false;
        box.Unloaded += (_, _) => { if (!box.IsLoaded) unloaded = true; };
        box.TextChanged += (_, _) => { if (!unloaded) t.Options[draft] = box.Text; };
        if (Keyboard.FocusedElement is TextBox old && Equals(old.Tag, box.Tag))
        {
            var (start, count) = (old.SelectionStart, old.SelectionLength);
            box.Loaded += (_, _) =>
            {
                if (!box.IsHitTestVisible || Keyboard.FocusedElement is { } current && current != old && current != box) return;
                if (box.Focus()) box.Select(Math.Min(start, box.Text.Length), count);
            };
        }
        return box;
    }

    private static string FocusClean(string? value, int length)
    {
        var plain = new StringBuilder();
        foreach (var rune in (value ?? "").EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune) || category == UnicodeCategory.Format)
            {
                if (plain.Length > 0 && plain[^1] != ' ' && plain.Length < length) plain.Append(' ');
                continue;
            }
            if (plain.Length + rune.Utf16SequenceLength > length)
            {
                if (plain.Length == length) plain.Length -= char.IsLowSurrogate(plain[^1]) ? 2 : 1;
                return plain.ToString().TrimEnd() + "…";
            }
            plain.Append(rune.ToString());
        }
        return plain.ToString().TrimEnd();
    }
}
