using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>The one choice the weather and agenda widgets need before they can show anything.</summary>
internal sealed partial class BoardWindow
{
    private void SetUp(Tile t)
    {
        if (t.Kind == "weather") ChooseCity(t);
        else if (t.Kind == "agenda") ChooseCalendar(t);
        else if (t.Kind == "bluetooth") ShowDevices();
    }

    private PairingView? _pairing; // open only while its panel is

    public void ShowDevices()
    {
        // One radio, one panel: another monitor's widget opens it on the main screen.
        if (_display is not null && Screens is { } all) { all.Main.ShowDevices(); return; }
        Sheet(() =>
        {
            _pairing ??= new PairingView();
            if (_pairing.View.Parent is ContentControl was) was.Content = null; // the panel was redrawn
            return ("Bluetooth devices", _pairing.View, null);
        });
    }

    private void EndPairing()
    {
        _pairing?.Dispose();
        _pairing = null;
    }

    private static TextBox Field() => new()
    {
        FontFamily = Look.Mono, FontSize = 12, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover,
        BorderThickness = new Thickness(0), Padding = new Thickness(10, 7, 10, 7)
    };

    private static TextBlock Note(string text)
    {
        var note = Look.Text(text, 9.5, Look.Dim);
        (note.TextWrapping, note.Margin) = (TextWrapping.Wrap, new Thickness(0, 10, 0, 0));
        return note;
    }

    private string _cityTyped = ""; // kept while the picker is redrawn for the other unit

    public void ChooseCity(Tile t) => Sheet(() =>
    {
        var body = new StackPanel { Width = 400 };
        var search = Field();
        var typed = _cityTyped;
        _cityTyped = "";
        var results = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var units = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var (label, unit) in new[] { ("°C", "C"), ("°F", "F") })
        {
            var chip = Look.Button(label, () => { _cityTyped = search.Text; t.Options["unit"] = unit; Rebuild(); Changed(); }, Widgets.Fahrenheit(t) == (unit == "F"), 11);
            chip.Margin = new Thickness(0, 0, 6, 0);
            units.Children.Add(chip);
        }

        // Ask once the typing pauses, not on every letter.
        var pause = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        var asked = 0;
        pause.Tick += async (_, _) =>
        {
            pause.Stop();
            if (!search.IsLoaded) return; // the picker was closed while we waited
            var mine = ++asked;
            if (search.Text.Trim().Length < 2) { results.Children.Clear(); return; }
            var (text, failed) = await Feed.Read(Widgets.PlaceAddress(search.Text), TimeSpan.FromHours(1));
            if (mine != asked) return;
            results.Children.Clear();
            var places = text is null ? new() : Widgets.ReadPlaces(text);
            if (places.Count == 0) results.Children.Add(Look.Text(failed ? "Could not reach the weather service." : "No city by that name.", 10, Look.Dim));
            foreach (var place in places)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                line.Children.Add(Look.Text(place.Name, 11));
                var detail = Look.Text("  " + place.Detail, 9.5, Look.Dim);
                line.Children.Add(detail);
                var button = Look.Button(line, () => SetCity(t, place));
                (button.BorderThickness, button.HorizontalContentAlignment) = (new Thickness(0), HorizontalAlignment.Left);
                results.Children.Add(button);
            }
        };
        search.TextChanged += (_, _) => { pause.Stop(); pause.Start(); };
        search.Text = typed;
        search.Loaded += (_, _) => search.Focus();

        body.Children.Add(search);
        body.Children.Add(results);
        body.Children.Add(units);
        body.Children.Add(Note("What you type is sent to Open-Meteo.com to find the city, and the city you pick to get its forecast."));
        return ("Weather for", body, null);
    });

    public void SetCity(Tile t, Widgets.Place place)
    {
        var c = CultureInfo.InvariantCulture;
        t.Options["city"] = place.Name;
        t.Options["lat"] = place.Latitude.ToString("0.###", c);
        t.Options["lon"] = place.Longitude.ToString("0.###", c);
        CloseOverlay();
        Rebuild();
        Changed();
    }

    public void ChooseCalendar(Tile t) => Sheet(() =>
    {
        var body = new StackPanel { Width = 420 };
        var link = Field();
        link.ToolTip = "Paste the calendar's address, then Enter";
        var warning = Look.Text("", 9.5, Look.Red);
        warning.Margin = new Thickness(0, 6, 0, 0);
        void Use()
        {
            if (!SetCalendar(t, link.Text)) warning.Text = "That is not an https or webcal address.";
        }
        link.KeyDown += (_, e) => { if (e.Key == Key.Enter) Use(); };
        link.Loaded += (_, _) => link.Focus();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(Look.Button("Use this link", Use, filled: true));
        var file = Look.Button("Choose a .ics file…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Calendar files|*.ics" };
            if (dialog.ShowDialog(this) == true) SetCalendar(t, dialog.FileName);
        });
        file.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(file);
        if (t.Options.ContainsKey("source"))
        {
            var forget = Look.Button("Remove calendar", () => { t.Options.Remove("source"); Feed.Forget(); CloseOverlay(); Rebuild(); Changed(); });
            forget.Margin = new Thickness(8, 0, 0, 0);
            buttons.Children.Add(forget);
        }

        body.Children.Add(link);
        body.Children.Add(warning);
        body.Children.Add(buttons);
        body.Children.Add(Note("Google Calendar: Settings, your calendar, \"Secret address in iCal format\".\nOutlook: Settings, Calendar, Shared calendars, Publish, then copy the ICS link."));
        body.Children.Add(Note("Anyone with that link can read the calendar. DeskShelf stores it encrypted for your Windows account and sends it nowhere else."));
        return ("Calendar", body, null);
    });

    public bool SetCalendar(Tile t, string source)
    {
        source = source.Trim().Trim('"');
        var file = source.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) && File.Exists(source);
        if (!file && Feed.Https(source) is null) return false;
        t.Options["source"] = Widgets.Seal(source);
        CloseOverlay();
        Rebuild();
        Changed();
        return true;
    }
}
