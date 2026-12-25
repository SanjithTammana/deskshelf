using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DeskShelf;

internal static partial class Widgets
{
    internal static Func<DateTimeOffset> FocusNow = () => DateTimeOffset.UtcNow;
    internal static Action FocusBell = () => System.Media.SystemSounds.Exclamation.Play();

    private static readonly int[] FocusPresets = [5, 15, 25, 50];
    private const string TimerEnd = "_timerEnd", TimerLeft = "_timerLeft", TimerDone = "_timerDone";

    private static int FocusMinutes(Tile t) =>
        int.TryParse(Option(t, "_timerMinutes", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && FocusPresets.Contains(n) ? n : 25;

    private static bool Pomodoro(Tile t) => Option(t, "timerMode", "") == "pomodoro";
    private static bool OnBreak(Tile t) => Pomodoro(t) && Option(t, "_timerPhase", "") == "break";
    private static int FocusLength(Tile t) => (OnBreak(t) ? 5 : FocusMinutes(t)) * 60;

    private static DateTimeOffset? FocusDate(string? value) =>
        DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
        && result.Offset == TimeSpan.Zero ? result : null;

    private static string FocusStamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static int FocusPaused(Tile t) =>
        int.TryParse(Option(t, TimerLeft, ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && n > 0 && n <= FocusLength(t) * 1000 ? n : 0;

    private static Button FocusButton(string text, Action run, double size = 10)
    {
        var button = Look.Button(Look.Text(text, size), run, radius: 5);
        button.Padding = new Thickness(1, 0, 1, 0);
        button.Margin = new Thickness(1);
        button.Focusable = true;
        return button;
    }

    /// <summary>Ends a timer whose time has come, whether or not its widget can be seen: it may be behind a
    /// maximized window, on another page or under another card. True when this call ended it, and rang.</summary>
    internal static bool FocusElapse(Tile t, DateTimeOffset now)
    {
        if (FocusDate(Option(t, TimerEnd, "")) is not { } end || end > now) return false;
        t.Options.Remove(TimerEnd);
        t.Options.Remove(TimerLeft);
        t.Options[TimerDone] = "yes";
        if (Pomodoro(t)) t.Options["_timerPhase"] = OnBreak(t) ? "work" : "break";
        var bell = FocusBell;
        _ = Task.Run(() => { try { bell(); } catch (Exception e) { Log.Write($"timer: {e.GetType().Name}"); } });
        return true;
    }

    private static FrameworkElement FocusTimer(Tile t, Action changed)
    {
        var face = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var root = new Border { Margin = new Thickness(5), Padding = new Thickness(2), CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent, Child = face };
        var title = Look.Label("", 9, caps: false);
        var time = Look.Label("", 24);
        time.MaxWidth = double.PositiveInfinity;
        face.Children.Add(title);
        face.Children.Add(time);
        var controls = new UniformGrid { Columns = 2, Height = 21 };
        var presets = new UniformGrid { Columns = 4, Height = 19 };
        face.Children.Add(controls);
        face.Children.Add(presets);

        var (inactive, wasRunning) = (false, false);
        var flashingAt = long.MinValue;
        long? armedAt = null;
        DateTimeOffset? seenAt = null;
        Button start = null!, reset = null!;
        void Draw(bool allowFinish)
        {
            if (inactive) return;
            var now = FocusNow();
            var end = FocusDate(Option(t, TimerEnd, ""));
            if (allowFinish && end is { } running)
            {
                var remaining = (running - (seenAt is { } before && before > now ? before : now)).TotalMilliseconds;
                var capped = Math.Clamp(remaining, 0, FocusLength(t) * 1000);
                if ((running - now).TotalMilliseconds > capped && running > now)
                {
                    end = FocusAdd(now, (int)Math.Ceiling(capped));
                    t.Options[TimerEnd] = FocusStamp(end.Value);
                    if (capped > 0) changed();
                }
            }
            seenAt = now;
            var left = end is { } deadline ? (deadline - now).TotalSeconds : FocusPaused(t) / 1000d;
            if (end is not null && left <= 0 && allowFinish && FocusElapse(t, now))
            {
                end = null;
                left = 0;
                changed();
            }

            var done = end is null && Option(t, TimerDone, "") == "yes";
            if (done && wasRunning) (flashingAt, armedAt) = (Environment.TickCount64, null); // whoever noticed that it ran out
            wasRunning = end is not null;
            var paused = end is null && left > 0;
            var seconds = end is not null || paused ? (int)Math.Ceiling(Math.Clamp(left, 0, FocusLength(t)))
                : done && !Pomodoro(t) ? 0 : FocusLength(t);
            time.Text = FormattableString.Invariant($"{seconds / 60:00}:{seconds % 60:00}");
            title.Text = end is not null && left <= 0 ? "Time's up" : Pomodoro(t)
                ? (OnBreak(t) ? (done ? "Break ready" : "Break") : (done ? "Work ready" : "Work"))
                : done ? "Time's up" : "Focus timer";
            ((TextBlock)start.Content).Text = end is not null ? "Pause" : paused ? "Resume" : "Start";
            ((TextBlock)reset.Content).Text = armedAt is not null ? "Sure?" : "Reset";
            reset.IsEnabled = end is not null || paused || done || OnBreak(t);
            presets.IsEnabled = end is null && !paused;
            var flash = flashingAt == long.MinValue ? 2000 : Environment.TickCount64 - flashingAt;
            root.Background = flash < 1800 && flash / 300 % 2 == 0 ? Look.Faint : Brushes.Transparent;
        }

        void Save()
        {
            Draw(allowFinish: false);
            changed();
        }

        start = FocusButton("Start", () =>
        {
            if (inactive) return;
            armedAt = null;
            var now = FocusNow();
            if (FocusDate(Option(t, TimerEnd, "")) is { } end)
            {
                if (end <= now) { Draw(allowFinish: true); return; }
                t.Options[TimerLeft] = Math.Ceiling(Math.Min((end - now).TotalMilliseconds, FocusLength(t) * 1000))
                    .ToString(CultureInfo.InvariantCulture);
                t.Options.Remove(TimerEnd);
            }
            else
            {
                var left = FocusPaused(t);
                if (left == 0) left = FocusLength(t) * 1000;
                t.Options[TimerEnd] = FocusStamp(FocusAdd(now, left));
                t.Options.Remove(TimerLeft);
                t.Options.Remove(TimerDone);
            }
            Save();
        });
        reset = FocusButton("Reset", () =>
        {
            if (inactive || !reset.IsEnabled) return;
            if (FocusDate(Option(t, TimerEnd, "")) is not null || FocusPaused(t) > 0)
            {
                var now = Environment.TickCount64;
                if (armedAt is null) { armedAt = now; Draw(allowFinish: false); return; }
                if (now - armedAt < SureAfter) return;
            }
            armedAt = null;
            t.Options.Remove(TimerEnd);
            t.Options.Remove(TimerLeft);
            t.Options.Remove(TimerDone);
            t.Options.Remove("_timerPhase");
            Save();
        });
        reset.MouseLeave += (_, _) => { if (armedAt is null) return; armedAt = null; Draw(allowFinish: false); };
        reset.LostKeyboardFocus += (_, _) => { if (armedAt is null) return; armedAt = null; Draw(allowFinish: false); };
        controls.Children.Add(start);
        controls.Children.Add(reset);
        foreach (var minutes in FocusPresets)
        {
            var label = minutes.ToString(CultureInfo.InvariantCulture);
            var preset = FocusButton(label, () =>
            {
                if (inactive || !presets.IsEnabled) return;
                t.Options["_timerMinutes"] = label;
                t.Options.Remove(TimerDone);
                t.Options.Remove("_timerPhase");
                Save();
            }, 9);
            preset.ToolTip = $"{label} min";
            presets.Children.Add(preset);
        }

        root.Loaded += (_, _) => inactive = false;
        root.Unloaded += (_, _) => { if (!root.IsLoaded) (inactive, armedAt) = (true, null); }; // can arrive after it is back
        Live(root, 0.2, () => Draw(allowFinish: root.IsLoaded));
        return root;
    }

    private static DateTimeOffset FocusAdd(DateTimeOffset now, int milliseconds) =>
        new(Math.Min(DateTimeOffset.MaxValue.Ticks, now.UtcTicks + milliseconds * TimeSpan.TicksPerMillisecond), TimeSpan.Zero);

    private static IEnumerable<(string Text, Action Run)> FocusTimerMenu(Tile t, Action changed)
    {
        bool Busy() => FocusDate(Option(t, TimerEnd, "")) is not null || FocusPaused(t) > 0;
        if (Busy()) yield break;
        yield return (Pomodoro(t) ? "Use focus timer" : "Use Pomodoro", () =>
        {
            if (Busy()) return;
            t.Options["timerMode"] = Pomodoro(t) ? "focus" : "pomodoro";
            t.Options.Remove("_timerPhase");
            t.Options.Remove(TimerDone);
            changed();
        });
    }
}
