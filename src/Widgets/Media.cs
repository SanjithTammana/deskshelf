using System.Windows;
using System.Windows.Controls;
using Windows.Media.Control;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- now playing ----

    /// <summary>Between two tracks a player can report a name that is neither, so a change is shown only
    /// once it has lasted.</summary>
    internal sealed class Steady
    {
        internal const int Wait = 1200; // milliseconds
        private (string Title, string Artist)? _shown, _next;
        private long _since;

        public (string Title, string Artist) Take((string Title, string Artist) seen, long now)
        {
            if (_shown is null || seen == _shown) (_shown, _next) = (seen, null);
            else if (seen != _next) (_next, _since) = (seen, now);
            else if (now - _since >= Wait) (_shown, _next) = (seen, null);
            return _shown.Value;
        }
    }

    private static string Short(string? words) => BluetoothDevices.Clean(words ?? "", 200).Trim();

    private static FrameworkElement Media()
    {
        var root = new StackPanel { Margin = new Thickness(12, 8, 12, 8), VerticalAlignment = VerticalAlignment.Center };
        var title = Look.Text("Nothing playing", 11);
        var artist = Look.Text("", 9, Look.Dim);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        void Control(string glyph, Func<GlobalSystemMediaTransportControlsSession, Task> run)
        {
            var button = Look.Button(glyph, async () =>
            {
                try { if (manager?.GetCurrentSession() is { } session) await run(session); }
                catch (Exception e) { Log.Write($"media: {e.GetType().Name}"); } // the player went away
            });
            (button.Width, button.Margin) = (38, new Thickness(3, 0, 3, 0));
            buttons.Children.Add(button);
        }
        Control("⏮", async s => await s.TrySkipPreviousAsync());
        Control("⏯", async s => await s.TryTogglePlayPauseAsync());
        Control("⏭", async s => await s.TrySkipNextAsync());
        title.HorizontalAlignment = artist.HorizontalAlignment = HorizontalAlignment.Center;
        root.Children.Add(title);
        root.Children.Add(artist);
        root.Children.Add(buttons);
        var asking = false;
        var steady = new Steady();
        Live(root, 0.7, async () =>
        {
            if (asking) return;
            asking = true;
            var seen = ("Nothing playing", "");
            try
            {
                // A frozen player must not leave the last song up for ever.
                manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().WaitAsync(Patience);
                if (manager.GetCurrentSession() is { } session
                    && await session.TryGetMediaPropertiesAsync().AsTask().WaitAsync(Patience) is { } info && !string.IsNullOrWhiteSpace(info.Title))
                    seen = (Short(info.Title), Short(info.Artist)); // a web page chooses these
            }
            catch (Exception e)
            {
                manager = null; // ask afresh next time: the media service may have restarted
                seen = ("Unavailable", "");
                Log.Write($"media: {e.GetType().Name}");
            }
            finally { asking = false; }
            (title.Text, artist.Text) = steady.Take(seen, Environment.TickCount64);
        });
        return root;
    }
}
