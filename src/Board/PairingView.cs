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
    /// <summary>How often an open panel looks again at what is paired and whether Bluetooth is on.</summary>
    internal static TimeSpan Again = TimeSpan.FromSeconds(5);

    private IDisposable? _search;
    private readonly DispatcherTimer _timer = new();
    private CancellationTokenSource? _attempt;
    private bool _reading, _failed;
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
        Search();
        View.Background = System.Windows.Media.Brushes.Transparent;
        View.MouseLeave += (_, _) => { _removing = ""; _found = _latest; Draw(); };
        Draw();
        _ = Load();
        _timer.Interval = Again;
        _timer.Tick += (_, _) => { if (!_working) _ = Load(); };
        _timer.Start();
    }

    private void Search()
    {
        _search?.Dispose();
        _search = null;
        try { _search = BluetoothDevices.Search(found => _dispatcher.BeginInvoke(() => Seen(found))); }
        catch (Exception e) { Failed(e, "Windows could not look for devices."); }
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
        if (_closed || _reading) return;
        _reading = true;
        var was = (_on, _failed, _listed, Listing(_paired));
        try
        {
            var now = await BluetoothDevices.Read().WaitAsync(Widgets.Patience);
            var back = _on == false && now.On == true; // the search stops with the radio
            if (_failed) _status = ""; // it can be listed again
            (_paired, _on, _failed) = (now.Paired, now.On, false);
            if (now.On != true) _found = _latest = Array.Empty<BtDevice>();
            if (back && !_closed) Search();
        }
        catch (Exception e)
        {
            if (!_failed) Failed(e, "Windows could not list your devices.");
            _failed = true;
            _paired = _found = _latest = Array.Empty<BtDevice>(); // what was there a while ago is not offered as there now
        }
        (_reading, _listed) = (false, true);
        if (was != (_on, _failed, _listed, Listing(_paired))) Draw(); // else the buttons stay as they are
    }

    private static string Listing(IReadOnlyList<BtDevice> devices) => string.Join("|", devices.Select(d => $"{d.Id}/{d.Name}"));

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
        var attempt = _attempt = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        try
        {
            var done = await BluetoothDevices.Pair(device.Id, ask => _dispatcher.Invoke(() => Ask(ask)), attempt.Token).WaitAsync(TimeSpan.FromMinutes(3));
            _status = done ? $"Paired with {device.Name}." : $"{device.Name} did not pair. Put it in pairing mode and try again.";
            if (done) _found = _found.Where(d => d.Id != device.Id).ToList();
        }
        catch (OperationCanceledException) { _status = $"Stopped pairing with {device.Name}."; }
        catch (Exception e)
        {
            attempt.Cancel(); // given up on: nothing may be accepted for it later
            Failed(e, $"{device.Name} did not pair.");
        }
        if (_closed) return;
        (_working, _ask) = (false, null);
        await Load();
        Draw();
    }

    private Task<string?> Ask(BtAsk ask)
    {
        if (_closed) return Task.FromResult<string?>(null);
        _answer?.TrySetResult(null); // a second question turns down the first, which no one can now answer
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
        try { _status = await BluetoothDevices.Remove(device).WaitAsync(Widgets.Patience) ? $"Removed {device.Name}." : $"Windows did not remove {device.Name}."; }
        catch (Exception e) { Failed(e, $"Windows did not remove {device.Name}."); }
        if (_closed) return;
        _working = false;
        await Load();
        Draw();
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
        else if (_failed) { }
        else if (_on is null) Add(Wrapped("This computer has no Bluetooth.", 10, Look.Dim));
        else if (_found.Count == 0) Add(Wrapped("Looking… put your device in pairing mode and keep it close.", 10, Look.Dim));
        foreach (var device in _listed && _on != false ? _found : Array.Empty<BtDevice>()) Add(Line(device.Name, "Pair", () => Pair(device)));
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
        if (ask.Step == BtStep.ShowPin)
        {
            var stop = Look.Button("Cancel", () => { _attempt?.Cancel(); Reply(null); }, radius: 9);
            stop.HorizontalAlignment = HorizontalAlignment.Left;
            Add(stop);
            return;
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var pin = new TextBox
        {
            FontFamily = Look.Mono, FontSize = 16, Foreground = Look.Ink, CaretBrush = Look.Ink, Background = Look.Hover,
            BorderThickness = new Thickness(0), Padding = new Thickness(10, 6, 10, 6), MaxLength = 16
        };
        if (ask.Step == BtStep.EnterPin) Add(pin);
        buttons.Children.Add(Look.Button(ask.Step == BtStep.MatchPin ? "Yes, pair" : "Pair",
            () =>
            {
                if (ask.Step == BtStep.EnterPin && pin.Text.Trim().Length == 0) return; // nothing typed yet
                Reply(ask.Step == BtStep.EnterPin ? pin.Text.Trim() : "");
            }, true, 9));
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
        _timer.Stop();
        _closing.Cancel(); // before the answer below, so it cannot be taken as agreement
        _search?.Dispose();
        _answer?.TrySetResult(null);
        _answer = null;
    }
}
