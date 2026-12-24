using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Windows.Media.Control;

namespace DeskShelf;

internal static partial class Widgets
{
    // ---- now playing ----

    private static FrameworkElement Media(Tile t)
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
                if (manager?.GetCurrentSession() is { } session) await run(session);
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
        Live(root, 2, async () =>
        {
            try
            {
                manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (manager.GetCurrentSession() is not { } session) { title.Text = "Nothing playing"; artist.Text = ""; return; }
                var info = await session.TryGetMediaPropertiesAsync();
                (title.Text, artist.Text) = (info.Title, info.Artist);
            }
            catch (Exception e) { title.Text = "Unavailable"; Log.Write($"media: {e.GetType().Name}"); }
        });
        return root;
    }
}
