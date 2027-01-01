using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DeskShelf.Context;

namespace DeskShelf.Control;

/// <summary>
/// DeskSpace Control local hub (Track U).
/// Enforces strict Unload-on-Close: OnClosed stops timers, detaches events, clears DataContext &amp;
/// collections, and clears static _activeWindow via ReferenceEquals (never Hide()).
/// </summary>
internal sealed class ControlWindow : Window
{
    private static ControlWindow? _activeWindow;

    private readonly ContextDb? _db;
    private readonly EventRingBuffer? _ring;
    private readonly IAOverrideStore? _iaStore;
    private readonly Action<string>? _onWipeBroadcast;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<DeskShelf.Context.FeedEntry> _feedItems = new();
    private readonly TextBlock _statusText;
    private readonly TextBlock _metricsText;
    private readonly Button _pauseBtn;
    private readonly ListBox _feedList;
    private bool _closed;

    public static ControlWindow? ActiveInstance => _activeWindow;

    public static ControlWindow ShowSingle(ContextDb? db, EventRingBuffer? ring, IAOverrideStore? iaStore, Action<string>? onWipeBroadcast = null)
    {
        if (_activeWindow is { _closed: false } existing)
        {
            existing.Activate();
            return existing;
        }
        var win = new ControlWindow(db, ring, iaStore, onWipeBroadcast);
        _activeWindow = win;
        win.Show();
        return win;
    }

    internal ControlWindow(ContextDb? db, EventRingBuffer? ring, IAOverrideStore? iaStore, Action<string>? onWipeBroadcast = null)
    {
        _db = db;
        _ring = ring;
        _iaStore = iaStore;
        _onWipeBroadcast = onWipeBroadcast;

        Title = "DeskSpace Control";
        Width = 760;
        Height = 560;
        MinWidth = 600;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var bg = Freeze(new SolidColorBrush(Color.FromRgb(16, 16, 20)));
        var card = Freeze(new SolidColorBrush(Color.FromRgb(24, 24, 30)));
        var fg = Freeze(new SolidColorBrush(Color.FromRgb(244, 244, 246)));
        var muted = Freeze(new SolidColorBrush(Color.FromRgb(161, 161, 170)));
        var accent = Freeze(new SolidColorBrush(Color.FromRgb(225, 29, 72)));
        Background = bg;
        Foreground = fg;

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock { Text = "DeskSpace Control", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = fg });
        _statusText = new TextBlock { Text = "Local-only • Zero cloud • Optional", FontSize = 12, Foreground = muted };
        titleStack.Children.Add(_statusText);
        DockPanel.SetDock(titleStack, Dock.Left);
        header.Children.Add(titleStack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _pauseBtn = MakeButton("Pause All", card, fg);
        _pauseBtn.Click += OnPauseClick;
        var wipeBtn = MakeButton("Wipe All Data", accent, fg);
        wipeBtn.Margin = new Thickness(8, 0, 0, 0);
        wipeBtn.Click += OnWipeClick;
        actions.Children.Add(_pauseBtn);
        actions.Children.Add(wipeBtn);
        header.Children.Add(actions);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Metrics bar
        var metricsBorder = new Border { Background = card, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12) };
        _metricsText = new TextBlock { FontSize = 12, Foreground = muted, Text = "RAM: — | DB: — | Pending: 0 | Tx: 0" };
        metricsBorder.Child = _metricsText;
        Grid.SetRow(metricsBorder, 1);
        root.Children.Add(metricsBorder);

        // Virtualized live tracked feed (capped at 200 items)
        var tabs = new TabControl { Background = bg, Foreground = fg, BorderThickness = new Thickness(0) };

        _feedList = new ListBox
        {
            ItemsSource = _feedItems,
            Background = card,
            Foreground = fg,
            BorderThickness = new Thickness(0)
        };
        VirtualizingPanel.SetIsVirtualizing(_feedList, true);
        VirtualizingPanel.SetVirtualizationMode(_feedList, VirtualizationMode.Recycling);
        _feedList.ItemTemplate = BuildFeedTemplate(fg, muted);
        var feedGrid = new Grid();
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        feedGrid.Children.Add(_feedList);

        var delBtn = MakeButton("Delete Selected Item", card, fg);
        delBtn.HorizontalAlignment = HorizontalAlignment.Right;
        delBtn.Margin = new Thickness(0, 8, 0, 0);
        delBtn.Click += OnDeleteSelectedClick;
        Grid.SetRow(delBtn, 1);
        feedGrid.Children.Add(delBtn);
        tabs.Items.Add(new TabItem { Header = "Tracked Feed", Content = feedGrid });

        tabs.Items.Add(new TabItem
        {
            Header = "Collectors & Policies",
            Content = new Border
            {
                Background = card,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Foreground = muted,
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Active Stage 1 Collectors (zero-UIA Electron deny-list enforced):\n" +
                           "• WinEvent foreground/title hook (0% idle polling)\n" +
                           "• VS Code / Cursor / Windsurf & JetBrains local state adapters\n" +
                           "• Direct .git/HEAD reader (zero git.exe spawns, UNC-blocked)\n" +
                           "• Office COM ROT & PDF/Jump List correlator\n" +
                           "• Opt-in ISOLATED-world browser snapshot extractor (requires host grant)\n" +
                           "• Stage 3 Local AI: OFF by default (idle-evicted worker)"
                }
            }
        });

        tabs.Items.Add(new TabItem
        {
            Header = "Auto Discardable",
            Content = new Border
            {
                Background = card,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Foreground = muted,
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Open tabs eligible for learned sleep (Stage 2 LHD hit-density policy).\n" +
                           "Hard vetoes always protected: active tab, pinned tab, audio playing, dirty form, anti-bot challenge page."
                }
            }
        });

        tabs.Items.Add(new TabItem
        {
            Header = "IA Rules",
            Content = new Border
            {
                Background = card,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Foreground = muted,
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Persistent Maru overrides (Partition, Hierarchy, Order, Vocabulary) with rev + tombstone merge.\n" +
                           "Background suggestions never overwrite user-placed tiles or rules."
                }
            }
        });

        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        var footer = new TextBlock
        {
            Margin = new Thickness(0, 10, 0, 0),
            FontSize = 11,
            Foreground = muted,
            Text = "Threat model: SQLite3MC + DPAPI protects against offline theft & other local accounts, not active same-user infostealers. Closing this window unloads it completely."
        };
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();
        RefreshNow();
    }

    private void OnPauseClick(object? sender, RoutedEventArgs e)
    {
        if (_ring is null) return;
        _ring.SetPaused(!_ring.IsPaused);
        RefreshNow();
    }

    private void OnWipeClick(object? sender, RoutedEventArgs e)
    {
        if (_ring is null) return;
        var res = MessageBox.Show(
            "Permanently shred all locally tracked entities, snapshots, episodes, and keys?\n\nYour DeskShelf/DeskSpace layout and themes are kept.",
            "Wipe All Tracked Data",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;
        _ring.WipeAll(reopenFresh: true);
        _onWipeBroadcast?.Invoke("wipe");
        _feedItems.Clear();
        RefreshNow();
    }

    private void OnDeleteSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (_feedList.SelectedItem is not DeskShelf.Context.FeedEntry entry || _ring is null) return;
        _ring.DeleteEntityAndSuppress(entry.EntityId, entry.CanonicalKey);
        _feedItems.Remove(entry);
        RefreshNow();
    }

    private void OnRefreshTick(object? sender, EventArgs e) => RefreshNow();

    private void RefreshNow()
    {
        if (_closed) return;
        var paused = _ring?.IsPaused ?? false;
        _pauseBtn.Content = paused ? "Resume Tracking" : "Pause All";
        _statusText.Text = paused ? "PAUSED • 0 writes" : "Active • Local encrypted SQLite3MC • Zero cloud";

        var wsMb = Process.GetCurrentProcess().PrivateMemorySize64 / (1024.0 * 1024.0);
        var dbMb = (_db?.DbSizeBytes() ?? 0) / (1024.0 * 1024.0);
        var pending = _ring?.PendingCount ?? 0;
        var tx = _ring?.FlushTxCount ?? 0;
        _metricsText.Text = $"Private Mem: {wsMb:F1} MB  |  DB: {dbMb:F2} / 50.0 MB  |  Pending: {pending}  |  Flushes: {tx}";

        if (_db is null || paused) return;
        try
        {
            var latest = _db.GetRecentFeed(200);
            _feedItems.Clear();
            foreach (var item in latest) _feedItems.Add(item);
        }
        catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefreshTick;
        _pauseBtn.Click -= OnPauseClick;
        _feedList.ItemsSource = null;
        _feedItems.Clear();
        Content = null;
        DataContext = null;
        if (ReferenceEquals(_activeWindow, this)) _activeWindow = null;
        base.OnClosed(e);
    }

    private static DataTemplate BuildFeedTemplate(Brush fg, Brush muted)
    {
        var template = new DataTemplate(typeof(DeskShelf.Context.FeedEntry));
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        stack.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 4, 6, 4));
        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DeskShelf.Context.FeedEntry.Title)));
        title.SetValue(TextBlock.ForegroundProperty, fg);
        title.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
        var sub = new FrameworkElementFactory(typeof(TextBlock));
        sub.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DeskShelf.Context.FeedEntry.CanonicalKey)));
        sub.SetValue(TextBlock.ForegroundProperty, muted);
        sub.SetValue(TextBlock.FontSizeProperty, 11.0);
        stack.AppendChild(title);
        stack.AppendChild(sub);
        template.VisualTree = stack;
        return template;
    }

    private static Button MakeButton(string text, Brush bg, Brush fg) => new()
    {
        Content = text,
        Background = bg,
        Foreground = fg,
        Padding = new Thickness(12, 6, 12, 6),
        BorderThickness = new Thickness(0),
        Cursor = System.Windows.Input.Cursors.Hand
    };

    private static T Freeze<T>(T obj) where T : Freezable
    {
        if (obj.CanFreeze) obj.Freeze();
        return obj;
    }
}
