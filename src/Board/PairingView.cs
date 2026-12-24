using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>
/// The panel for adding and removing Bluetooth devices. It looks for new ones while it is open, and
/// closing it turns down anything still waiting for an answer.
/// </summary>
internal sealed class PairingView : IDisposable
{
    public readonly StackPanel View = new() { Width = 380 };

    private readonly Dispatcher _dispatcher;
    private readonly IDisposable? _search;
    private IReadOnlyList<BtDevice> _found = Array.Empty<BtDevice>(), _paired = Array.Empty<BtDevice>();
    private TaskCompletionSource<string?>? _answer;
    private BtAsk? _ask;
    private string _status = "", _removing = "";
    private bool _working, _closed, _listed;
    private BtAsk? _drawn;
    private bool? _on;
    private long _armedAt;
    private IReadOnlyList<BtDevice> _latest = Array.Empty<BtDevice>();
    private readonly CancellationTokenSource _closing = new();

    public PairingView()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        try { _search = BluetoothDevices.Search(found => _dispatcher.BeginInvoke(() => Seen(found))); }
        catch (Exception e) { Failed(e, "Windows could not look for devices."); }
        View.Background = System.Windows.Media.Brushes.Transparent;
        View.MouseLeave += (_, _) => { _removing = ""; _found = _latest; Draw(); };
        Draw();
        _ = Load();
    }

    // Nothing moves from under the pointer: what appears goes at the end, and what has gone stays until it leaves.
    internal void Seen(IReadOnlyList<BtDevice> found, bool? pointed = null)
    {
        _latest = found;
        var kept = (pointed ?? View.IsMouseOver) ? _found : _found.Where(d => found.Any(f => f.Id == d.Id)).ToList();
        var next = kept.Concat(found.Where(f => kept.All(d => d.Id != f.Id))).ToList();
        if (next.SequenceEqual(_found)) return;
        _found = next;
        Draw();
    }

    private async Task Load()
    {
        try { var now = await BluetoothDevices.Read(); (_paired, _on) = (now.Paired, now.On); }
        catch (Exception e) { Failed(e, "Windows could not list your devices."); }
        _listed = true;
        Draw();
    }

    private void Failed(Exception e, string words)
    {
        Log.Write($"bluetooth: {e.GetType().Name} {e.HResult:X8}");
        _status = words;
    }

    private async void Pair(BtDevice device)
    {
        if (_working) return;
        (_working, _status) = (true, $"Pairing with {device.Name}…");
        Draw();
        try
        {
            var done = await BluetoothDevices.Pair(device.Id, ask => _dispatcher.Invoke(() => Ask(ask)), _closing.Token);
            _status = done ? $"Paired with {device.Name}." : $"{device.Name} did not pair. Put it in pairing mode and try again.";
            if (done) _found = _found.Where(d => d.Id != device.Id).ToList();
        }
        catch (Exception e) { Failed(e, $"{device.Name} did not pair."); }
        (_working, _ask) = (false, null);
        await Load();
    }

    private Task<string?> Ask(BtAsk ask)
    {
        if (_closed) return Task.FromResult<string?>(null);
        _answer = new TaskCompletionSource<string?>();
        _ask = ask;
        Draw();
        return _answer.Task;
    }

    private void Reply(string? answer)
    {
        var waiting = _answer;
        (_answer, _ask) = (null, null);
        waiting?.TrySetResult(answer);
        Draw();
    }

    private async void Remove(BtDevice device)
    {
        if (_working) return;
        if (_removing != device.Id) { (_removing, _armedAt) = (device.Id, Environment.TickCount64); Draw(); return; }
        if (Environment.TickCount64 - _armedAt < Widgets.SureAfter) return;
        (_working, _removing, _status) = (true, "", $"Removing {device.Name}…");
        Draw();
        try { _status = await BluetoothDevices.Remove(device) ? $"Removed {device.Name}." : $"Windows did not remove {device.Name}."; }
        catch (Exception e) { Failed(e, $"Windows did not remove {device.Name}."); }
        _working = false;
        await Load();
    }

    private void Draw()
    {
        if (_closed || (_ask is not null && ReferenceEquals(_ask, _drawn))) return; // drawn once: the PIN being typed stays
        _drawn = _ask;
        View.Children.Clear();
        if (_status.Length > 0) Add(Wrapped(_status, 11, Look.Ink));
        if (_ask is { } ask) { Question(ask); return; } // one thing at a time until it is answered

        // New devices are listed last, so finding one pushes nothing else down.
        if (_paired.Count > 0) Add(Wrapped("PAIRED", 9, Look.Dim));
        foreach (var device in _paired)
            Add(Line(device.Name, _removing == device.Id ? "Confirm remove" : "Remove", () => Remove(device)));
        Add(Wrapped("READY TO PAIR", 9, Look.Dim));
        if (_on == false) Add(Wrapped("Bluetooth is off.", 10, Look.Dim));
        else if (!_listed) Add(Wrapped("Looking…", 10, Look.Dim)); // not before the list above is in, which would push them down
        else if (_found.Count == 0) Add(Wrapped("Looking… put your device in pairing mode and keep it close.", 10, Look.Dim));
        foreach (var device in _listed ? _found : Array.Empty<BtDevice>()) Add(Line(device.Name, "Pair", () => Pair(device)));
    }

    private void Question(BtAsk ask)
    {
        var words = ask.Step switch
        {
            BtStep.ShowPin => "Type this on the device, then press Enter on it:",
            BtStep.MatchPin => "Does the device show this same number?",
            _ => "Type the PIN for this device:"
        };
        Add(Wrapped(words, 11, Look.Ink));
        if (ask.Pin.Length > 0) Add(Wrapped(ask.Pin, 30, Look.Ink));
        if (ask.Step == BtStep.ShowPin) return;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var pin = new TextBox
        {
            FontFamily = Look.Mono, FontSize = 16, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover,
            BorderThickness = new Thickness(0), Padding = new Thickness(10, 6, 10, 6), MaxLength = 16
        };
        if (ask.Step == BtStep.EnterPin) Add(pin);
        buttons.Children.Add(Look.Button(ask.Step == BtStep.MatchPin ? "Yes, pair" : "Pair",
            () => Reply(ask.Step == BtStep.EnterPin ? pin.Text.Trim() : ""), true, 9));
        var no = Look.Button("Cancel", () => Reply(null), radius: 9);
        no.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(no);
        Add(buttons);
    }

    private void Add(FrameworkElement element)
    {
        element.Margin = new Thickness(0, 0, 0, 8);
        View.Children.Add(element);
    }

    private static TextBlock Wrapped(string text, double size, System.Windows.Media.Brush colour)
    {
        var line = Look.Text(text, size, colour);
        line.TextWrapping = TextWrapping.Wrap;
        return line;
    }

    private DockPanel Line(string name, string action, Action run)
    {
        var line = new DockPanel();
        var button = Look.Button(action, run, radius: 9);
        button.IsEnabled = !_working;
        DockPanel.SetDock(button, Dock.Right);
        line.Children.Add(button);
        line.Children.Add(Look.Text(name, 11));
        return line;
    }

    public void Dispose()
    {
        _closed = true;
        _closing.Cancel(); // before the answer below, so it cannot be taken as agreement
        _search?.Dispose();
        _answer?.TrySetResult(null);
        _answer = null;
    }
}
