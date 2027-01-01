using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DeskShelf.Bridge;
using DeskShelf.Context;
using DeskShelf.LocalAi;

namespace DeskShelf.Control;

internal sealed record DiscardDomainItem(string Domain, bool Protected)
{
    public string Label => Protected ? $"{Domain}  [PROTECTED VETO]" : $"{Domain}  [Eligible for LHD sleep]";
}

internal sealed record IaRuleItem(string Primitive, string TargetKey, string ValueJson, long Rev)
{
    public string Display => $"[{Primitive}] {TargetKey} = {ValueJson}  (rev {Rev})";
}

/// <summary>
/// DeskSpace Control local hub (Track U).
/// Every tab and button is wired end-to-end to real local state (FTS5 search, compaction, scrubbed handoff export,
/// HKCU bridge registration, tab-sleep vetoes, and Maru IA rules).
/// Enforces strict Unload-on-Close: OnClosed stops timers, detaches all event handlers, clears DataContext &amp;
/// collections, and clears static _activeWindow via ReferenceEquals (never Hide()).
/// </summary>
internal sealed class ControlWindow : Window
{
    private static ControlWindow? _activeWindow;
    private static readonly SolidColorBrush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 16, 20)));
    private static readonly SolidColorBrush CardBrush = Freeze(new SolidColorBrush(Color.FromRgb(24, 24, 30)));
    private static readonly SolidColorBrush InputBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(32, 32, 40)));
    private static readonly SolidColorBrush BorderBrushDef = Freeze(new SolidColorBrush(Color.FromRgb(64, 64, 76)));
    private static readonly SolidColorBrush FgBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 244, 246)));
    private static readonly SolidColorBrush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(161, 161, 170)));
    private static readonly SolidColorBrush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(215, 25, 33)));

    private readonly ContextDb? _db;
    private readonly EventRingBuffer? _ring;
    private readonly IAOverrideStore? _iaStore;
    private readonly Action<string>? _onWipeBroadcast;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<DeskShelf.Context.FeedEntry> _feedItems = new();
    private readonly ObservableCollection<DiscardDomainItem> _discardItems = new();
    private readonly ObservableCollection<IaRuleItem> _iaItems = new();

    private readonly TextBlock _statusText;
    private readonly TextBlock _metricsText;
    private readonly TextBlock _actionStatus;
    private readonly TextBlock _feedEmptyText;
    private readonly TextBlock _collectorsStatusText;
    private readonly TextBox _searchBox;
    private readonly TextBox _discardDomainBox;
    private readonly ComboBox _iaPrimitiveBox;
    private readonly TextBox _iaTargetBox;
    private readonly TextBox _iaValueBox;
    private readonly ListBox _feedList;
    private readonly ListBox _discardList;
    private readonly ListBox _iaList;
    private readonly Button _pauseBtn;
    private readonly Button _wipeBtn;
    private readonly Button _searchBtn;
    private readonly Button _clearSearchBtn;
    private readonly Button _delFeedBtn;
    private readonly Button _compactBtn;
    private readonly Button _exportHandoffBtn;
    private readonly Button _registerBridgeBtn;
    private readonly Button _protectDomainBtn;
    private readonly Button _allowDomainBtn;
    private readonly Button _addRuleBtn;
    private readonly Button _delRuleBtn;
    private readonly TabControl _tabs;
    private string _activeQuery = "";
    private bool _closed;

    public static ControlWindow? ActiveInstance => _activeWindow;

    /// <summary>Override in automated STA tests to avoid blocking on a modal MessageBox.</summary>
    internal Func<string, bool>? ConfirmWipe { get; set; }

    /// <summary>Override handoff output directory in tests.</summary>
    internal string? HandoffDirectoryOverride { get; set; }

    /// <summary>Override HKCU registration handler in tests so real registry stays untouched.</summary>
    internal Func<string>? RegisterBridgeOverride { get; set; }

    public TabControl Tabs => _tabs;
    public int FeedCount => _feedItems.Count;
    public int DiscardRuleCount => _discardItems.Count;
    public int IaRuleCount => _iaItems.Count;
    public string ActionStatusText => _actionStatus.Text;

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
        Width = 780;
        Height = 580;
        MinWidth = 620;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var bg = BgBrush;
        var card = CardBrush;
        var inputBg = InputBgBrush;
        var fg = FgBrush;
        var muted = MutedBrush;
        var accent = AccentBrush;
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
        _wipeBtn = MakeButton("Wipe All Data", accent, fg);
        _wipeBtn.Margin = new Thickness(8, 0, 0, 0);
        _wipeBtn.Click += OnWipeClick;
        actions.Children.Add(_pauseBtn);
        actions.Children.Add(_wipeBtn);
        header.Children.Add(actions);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // Metrics bar
        var metricsBorder = new Border { Background = card, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12) };
        _metricsText = new TextBlock { FontSize = 12, Foreground = muted, Text = "RAM: — | DB: — | Pending: 0 | Flushes: 0" };
        metricsBorder.Child = _metricsText;
        Grid.SetRow(metricsBorder, 1);
        root.Children.Add(metricsBorder);

        _tabs = new TabControl { Background = bg, Foreground = fg, BorderThickness = new Thickness(0) };

        // ---- Tab 1: Tracked Feed (with live FTS5 search & delete) ----
        var feedGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _clearSearchBtn = MakeButton("Clear", card, fg);
        _clearSearchBtn.Margin = new Thickness(6, 0, 0, 0);
        _clearSearchBtn.Click += OnClearSearchClick;
        DockPanel.SetDock(_clearSearchBtn, Dock.Right);
        searchBar.Children.Add(_clearSearchBtn);

        _searchBtn = MakeButton("Search FTS", accent, fg);
        _searchBtn.Margin = new Thickness(6, 0, 0, 0);
        _searchBtn.Click += OnSearchClick;
        DockPanel.SetDock(_searchBtn, Dock.Right);
        searchBar.Children.Add(_searchBtn);

        _searchBox = MakeTextBox(inputBg, fg, "Filter local entities via FTS5…");
        searchBar.Children.Add(_searchBox);
        Grid.SetRow(searchBar, 0);
        feedGrid.Children.Add(searchBar);

        var feedContainer = new Grid();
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
        feedContainer.Children.Add(_feedList);

        _feedEmptyText = new TextBlock
        {
            Text = "No tracked entries yet. Activity appears here while tracking is active.",
            Foreground = muted,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        feedContainer.Children.Add(_feedEmptyText);
        Grid.SetRow(feedContainer, 1);
        feedGrid.Children.Add(feedContainer);

        _delFeedBtn = MakeButton("Delete Selected Item", card, fg);
        _delFeedBtn.HorizontalAlignment = HorizontalAlignment.Right;
        _delFeedBtn.Margin = new Thickness(0, 8, 0, 0);
        _delFeedBtn.Click += OnDeleteSelectedClick;
        Grid.SetRow(_delFeedBtn, 2);
        feedGrid.Children.Add(_delFeedBtn);
        _tabs.Items.Add(new TabItem { Header = "Tracked Feed", Content = feedGrid });

        // ---- Tab 2: Collectors & Policies (real actions: Compact, Export Handoff, Register Bridge) ----
        var collectorsStack = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        collectorsStack.Children.Add(new Border
        {
            Background = card,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Child = new TextBlock
            {
                Foreground = muted,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Text = "Active Stage 1 Collectors (zero-UIA Electron deny-list enforced):\n" +
                       "• WinEvent foreground/title hook (0% idle polling)\n" +
                       "• VS Code / Cursor / Windsurf & JetBrains local state adapters\n" +
                       "• Direct .git/HEAD reader (zero git.exe spawns, UNC-blocked)\n" +
                       "• Office COM ROT & PDF/Jump List correlator\n" +
                       "• Opt-in ISOLATED-world browser snapshot extractor (requires host grant)\n" +
                       "• Stage 3 Local AI: OFF by default (idle-evicted worker)"
            }
        });

        var opsRow = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        _compactBtn = MakeButton("Compact DB Now", card, fg);
        _compactBtn.Margin = new Thickness(0, 0, 8, 8);
        _compactBtn.Click += OnCompactClick;
        _exportHandoffBtn = MakeButton("Export Scrubbed Handoff", card, fg);
        _exportHandoffBtn.Margin = new Thickness(0, 0, 8, 8);
        _exportHandoffBtn.Click += OnExportHandoffClick;
        _registerBridgeBtn = MakeButton("Register Browser Bridge (HKCU)", accent, fg);
        _registerBridgeBtn.Margin = new Thickness(0, 0, 8, 8);
        _registerBridgeBtn.Click += OnRegisterBridgeClick;
        opsRow.Children.Add(_compactBtn);
        opsRow.Children.Add(_exportHandoffBtn);
        opsRow.Children.Add(_registerBridgeBtn);
        collectorsStack.Children.Add(opsRow);

        _collectorsStatusText = new TextBlock
        {
            Foreground = fg,
            FontSize = 12,
            Margin = new Thickness(2, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Text = "Ready — all maintenance operations run locally with zero network calls."
        };
        collectorsStack.Children.Add(_collectorsStatusText);
        _tabs.Items.Add(new TabItem { Header = "Collectors & Policies", Content = collectorsStack });

        // ---- Tab 3: Auto Discardable (interactive domain vetoes backed by IAOverrideStore) ----
        var discardGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        discardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        discardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        discardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        discardGrid.Children.Add(new Border
        {
            Background = card,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 8),
            Child = new TextBlock
            {
                Foreground = muted,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Text = "Hard vetoes always protected: Active Tab • Pinned • Audio Playing • Dirty Form • Anti-Bot Challenge.\nAdd domain-level sleep vetoes below (persisted in encrypted ia_overrides)."
            }
        });

        var discardBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _allowDomainBtn = MakeButton("Allow Sleep", card, fg);
        _allowDomainBtn.Margin = new Thickness(6, 0, 0, 0);
        _allowDomainBtn.Click += OnAllowDomainClick;
        DockPanel.SetDock(_allowDomainBtn, Dock.Right);
        discardBar.Children.Add(_allowDomainBtn);

        _protectDomainBtn = MakeButton("Protect Domain (Veto)", accent, fg);
        _protectDomainBtn.Margin = new Thickness(6, 0, 0, 0);
        _protectDomainBtn.Click += OnProtectDomainClick;
        DockPanel.SetDock(_protectDomainBtn, Dock.Right);
        discardBar.Children.Add(_protectDomainBtn);

        _discardDomainBox = MakeTextBox(inputBg, fg, "docs.example.com");
        discardBar.Children.Add(_discardDomainBox);
        Grid.SetRow(discardBar, 1);
        discardGrid.Children.Add(discardBar);

        _discardList = new ListBox
        {
            ItemsSource = _discardItems,
            Background = card,
            Foreground = fg,
            BorderThickness = new Thickness(0),
            DisplayMemberPath = nameof(DiscardDomainItem.Label)
        };
        Grid.SetRow(_discardList, 2);
        discardGrid.Children.Add(_discardList);
        _tabs.Items.Add(new TabItem { Header = "Auto Discardable", Content = discardGrid });

        // ---- Tab 4: IA Rules (live Maru override CRUD with tombstones) ----
        var iaGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        iaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        iaGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        iaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var iaBar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        iaBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        iaBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        iaBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        iaBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _iaPrimitiveBox = new ComboBox { Background = inputBg, Foreground = Brushes.Black, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(6, 4, 6, 4) };
        _iaPrimitiveBox.Items.Add(IaPrimitive.Partition);
        _iaPrimitiveBox.Items.Add(IaPrimitive.Hierarchy);
        _iaPrimitiveBox.Items.Add(IaPrimitive.Order);
        _iaPrimitiveBox.Items.Add(IaPrimitive.Vocabulary);
        _iaPrimitiveBox.SelectedIndex = 0;
        Grid.SetColumn(_iaPrimitiveBox, 0);
        iaBar.Children.Add(_iaPrimitiveBox);

        _iaTargetBox = MakeTextBox(inputBg, fg, "target.example");
        _iaTargetBox.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(_iaTargetBox, 1);
        iaBar.Children.Add(_iaTargetBox);

        _iaValueBox = MakeTextBox(inputBg, fg, "{\"group\":\"dev\"}");
        _iaValueBox.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(_iaValueBox, 2);
        iaBar.Children.Add(_iaValueBox);

        _addRuleBtn = MakeButton("Add Rule", accent, fg);
        _addRuleBtn.Click += OnAddRuleClick;
        Grid.SetColumn(_addRuleBtn, 3);
        iaBar.Children.Add(_addRuleBtn);
        Grid.SetRow(iaBar, 0);
        iaGrid.Children.Add(iaBar);

        _iaList = new ListBox
        {
            ItemsSource = _iaItems,
            Background = card,
            Foreground = fg,
            BorderThickness = new Thickness(0),
            DisplayMemberPath = nameof(IaRuleItem.Display)
        };
        Grid.SetRow(_iaList, 1);
        iaGrid.Children.Add(_iaList);

        _delRuleBtn = MakeButton("Delete Selected Rule (Tombstone)", card, fg);
        _delRuleBtn.HorizontalAlignment = HorizontalAlignment.Right;
        _delRuleBtn.Margin = new Thickness(0, 8, 0, 0);
        _delRuleBtn.Click += OnDeleteRuleClick;
        Grid.SetRow(_delRuleBtn, 2);
        iaGrid.Children.Add(_delRuleBtn);
        _tabs.Items.Add(new TabItem { Header = "IA Rules", Content = iaGrid });

        Grid.SetRow(_tabs, 2);
        root.Children.Add(_tabs);

        var footerStack = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        _actionStatus = new TextBlock { FontSize = 11, Foreground = fg, Text = "" };
        footerStack.Children.Add(_actionStatus);
        footerStack.Children.Add(new TextBlock
        {
            FontSize = 11,
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap,
            Text = "Threat model: SQLite3MC + DPAPI protects against offline theft & other local accounts, not active same-user infostealers. Closing this window unloads it completely."
        });
        Grid.SetRow(footerStack, 3);
        root.Children.Add(footerStack);

        Content = root;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();
        RefreshNow();
    }

    internal void PerformSearch(string query)
    {
        _searchBox.Text = query;
        OnSearchClick(null, new RoutedEventArgs());
    }

    internal void ClearSearch() => OnClearSearchClick(null, new RoutedEventArgs());
    internal void TriggerPauseToggle() => OnPauseClick(null, new RoutedEventArgs());
    internal void TriggerCompact() => OnCompactClick(null, new RoutedEventArgs());
    internal void TriggerExportHandoff() => OnExportHandoffClick(null, new RoutedEventArgs());
    internal void TriggerRegisterBridge() => OnRegisterBridgeClick(null, new RoutedEventArgs());
    internal void TriggerProtectDomain(string domain) { _discardDomainBox.Text = domain; OnProtectDomainClick(null, new RoutedEventArgs()); }
    internal void TriggerAllowDomain(string domain) { _discardDomainBox.Text = domain; OnAllowDomainClick(null, new RoutedEventArgs()); }
    internal void TriggerAddIaRule(string primitive, string target, string valueJson) { _iaPrimitiveBox.SelectedItem = primitive; _iaTargetBox.Text = target; _iaValueBox.Text = valueJson; OnAddRuleClick(null, new RoutedEventArgs()); }
    internal void TriggerDeleteSelectedIaRule() => OnDeleteRuleClick(null, new RoutedEventArgs());
    internal void TriggerDeleteSelectedFeedItem() => OnDeleteSelectedClick(null, new RoutedEventArgs());
    internal void TriggerWipe() => OnWipeClick(null, new RoutedEventArgs());
    internal void SelectFirstFeedItem() { if (_feedList.Items.Count > 0) _feedList.SelectedIndex = 0; }
    internal void SelectFirstIaRule() { if (_iaList.Items.Count > 0) _iaList.SelectedIndex = 0; }
    internal void SelectFirstDiscardDomain() { if (_discardList.Items.Count > 0) _discardList.SelectedIndex = 0; }
    internal void ForceRefresh() => RefreshNow();

    private void OnPauseClick(object? sender, RoutedEventArgs e)
    {
        if (_ring is null) return;
        _ring.SetPaused(!_ring.IsPaused);
        _actionStatus.Text = _ring.IsPaused ? "Tracking paused — zero writes." : "Tracking resumed.";
        RefreshNow();
    }

    private void OnWipeClick(object? sender, RoutedEventArgs e)
    {
        if (_ring is null) return;
        var confirmed = ConfirmWipe is not null
            ? ConfirmWipe("Wipe All Tracked Data")
            : MessageBox.Show(
                "Permanently shred all locally tracked entities, snapshots, episodes, and keys?\n\nYour DeskShelf/DeskSpace layout and themes are kept.",
                "Wipe All Tracked Data",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) == MessageBoxResult.Yes;
        if (!confirmed) return;
        _ring.WipeAll(reopenFresh: true);
        _onWipeBroadcast?.Invoke("wipe");
        _activeQuery = "";
        _searchBox.Text = "";
        _feedItems.Clear();
        _discardItems.Clear();
        _iaItems.Clear();
        _actionStatus.Text = "All tracked entities, snapshots, episodes, and keys wiped.";
        RefreshNow();
    }

    private void OnSearchClick(object? sender, RoutedEventArgs e)
    {
        _activeQuery = (_searchBox.Text ?? "").Trim();
        _actionStatus.Text = _activeQuery.Length > 0 ? $"FTS5 filter: \"{_activeQuery}\"" : "Showing latest tracked items.";
        RefreshNow();
    }

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        _activeQuery = "";
        _searchBox.Text = "";
        _actionStatus.Text = "Search cleared.";
        RefreshNow();
    }

    private void OnDeleteSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (_feedList.SelectedItem is not DeskShelf.Context.FeedEntry entry || _ring is null)
        {
            _actionStatus.Text = "Select a feed entry first.";
            return;
        }
        _ring.DeleteEntityAndSuppress(entry.EntityId, entry.CanonicalKey);
        _feedItems.Remove(entry);
        _actionStatus.Text = $"Deleted & suppressed: {entry.CanonicalKey}";
        RefreshNow();
    }

    private void OnCompactClick(object? sender, RoutedEventArgs e)
    {
        if (_db is null) return;
        _db.Compact(maxEntities: 500, vacuumPages: 64);
        var mb = _db.DbSizeBytes() / (1024.0 * 1024.0);
        var msg = $"Compacted DB cleanly ({_db.EntityCount()} entities, {mb:F2} MB).";
        _collectorsStatusText.Text = msg;
        _actionStatus.Text = msg;
        RefreshNow();
    }

    private void OnExportHandoffClick(object? sender, RoutedEventArgs e)
    {
        if (_db is null) return;
        try
        {
            var dir = HandoffDirectoryOverride ?? Path.Combine(Paths.Data, "deskspace");
            Directory.CreateDirectory(dir);
            var outPath = Path.Combine(dir, "context-now.json");
            var recent = _db.GetRecentFeed(20).Select(f => new HandoffSnapshot(f.Title, f.CanonicalKey, f.Anchors));
            var json = HandoffExporter.BuildContextNowJson(
                activeEpisodeLabel: _ring?.IsPaused == true ? "Paused" : "Active Workspace",
                activeRepoRoot: null,
                activeGitBranch: null,
                recentItems: recent,
                generatedAtUnixSec: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            File.WriteAllText(outPath, json, new System.Text.UTF8Encoding(false));
            var msg = $"Exported scrubbed handoff: {outPath}";
            _collectorsStatusText.Text = msg;
            _actionStatus.Text = msg;
        }
        catch (Exception ex)
        {
            _collectorsStatusText.Text = $"Handoff export failed: {ex.Message}";
        }
    }

    private void OnRegisterBridgeClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (RegisterBridgeOverride is not null)
            {
                var status = RegisterBridgeOverride();
                _collectorsStatusText.Text = status;
                _actionStatus.Text = status;
                return;
            }
            var selfPath = Environment.ProcessPath;
            var appDir = string.IsNullOrEmpty(selfPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(selfPath))!;
            var hostExe = NativeMessagingInstaller.ResolvePreferredHostExe(appDir);
            var manifestDir = Path.Combine(Paths.Data, "deskspace");
            var extId = new string('a', 32); // Replaceable when pinned extension manifest key is present
            var extManifestPath = Path.Combine(appDir, "browser", "manifest.json");
            if (File.Exists(extManifestPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(extManifestPath));
                if (doc.RootElement.TryGetProperty("key", out var keyEl) && keyEl.GetString() is { Length: > 0 } key)
                    extId = NativeMessagingInstaller.ComputeExtensionId(key);
            }
            var manifestPath = NativeMessagingInstaller.WriteHostManifest(manifestDir, hostExe, new[] { extId });
            NativeMessagingInstaller.RegisterAllBrowsers(manifestPath);
            var msg = $"Registered HKCU Native Messaging for 5 browsers -> {Path.GetFileName(hostExe)}";
            _collectorsStatusText.Text = msg;
            _actionStatus.Text = msg;
        }
        catch (Exception ex)
        {
            _collectorsStatusText.Text = $"Bridge registration failed: {ex.Message}";
        }
    }

    private void OnProtectDomainClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null) return;
        var domain = (_discardDomainBox.Text ?? "").Trim().ToLowerInvariant();
        if (domain.Length == 0) { _actionStatus.Text = "Enter a domain to protect."; return; }
        _iaStore.SetOverride(IaPrimitive.Partition, domain, "{\"auto_discard\":false}");
        _discardDomainBox.Text = "";
        _actionStatus.Text = $"Protected domain from auto-sleep: {domain}";
        RefreshNow();
    }

    private void OnAllowDomainClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null) return;
        var domain = (_discardList.SelectedItem is DiscardDomainItem sel ? sel.Domain : (_discardDomainBox.Text ?? "")).Trim().ToLowerInvariant();
        if (domain.Length == 0) { _actionStatus.Text = "Select or enter a domain."; return; }
        _iaStore.DeleteOverride(IaPrimitive.Partition, domain);
        _discardDomainBox.Text = "";
        _actionStatus.Text = $"Removed sleep veto (tombstone): {domain}";
        RefreshNow();
    }

    private void OnAddRuleClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null) return;
        var prim = _iaPrimitiveBox.SelectedItem as string ?? IaPrimitive.Partition;
        var target = (_iaTargetBox.Text ?? "").Trim();
        var value = (_iaValueBox.Text ?? "").Trim();
        if (target.Length == 0) { _actionStatus.Text = "Enter a rule target key."; return; }
        if (value.Length == 0) value = "{}";
        _iaStore.SetOverride(prim, target, value);
        _iaTargetBox.Text = "";
        _iaValueBox.Text = "";
        _actionStatus.Text = $"Saved IA rule: [{prim}] {target}";
        RefreshNow();
    }

    private void OnDeleteRuleClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null || _iaList.SelectedItem is not IaRuleItem item)
        {
            _actionStatus.Text = "Select an IA rule first.";
            return;
        }
        _iaStore.DeleteOverride(item.Primitive, item.TargetKey);
        _actionStatus.Text = $"Deleted IA rule (tombstone): [{item.Primitive}] {item.TargetKey}";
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

        if (_db is null) return;
        try
        {
            _feedItems.Clear();
            if (_activeQuery.Length > 0)
            {
                foreach (var hit in _db.SearchFts(_activeQuery, 100))
                    _feedItems.Add(new DeskShelf.Context.FeedEntry(hit.EntityId, 0, "fts", "fts5", hit.Title, hit.CanonicalKey, $"bm25={hit.Bm25:F2}"));
            }
            else if (!paused)
            {
                foreach (var item in _db.GetRecentFeed(200))
                    _feedItems.Add(item);
            }
            _feedEmptyText.Visibility = _feedItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_iaStore is not null)
            {
                var rules = _iaStore.ActiveRules();
                _iaItems.Clear();
                _discardItems.Clear();
                foreach (var r in rules)
                {
                    _iaItems.Add(new IaRuleItem(r.Primitive, r.TargetKey, r.ValueJson, r.Rev));
                    if (r.Primitive == IaPrimitive.Partition && r.ValueJson.Contains("false", StringComparison.OrdinalIgnoreCase))
                        _discardItems.Add(new DiscardDomainItem(r.TargetKey, Protected: true));
                }
            }
        }
        catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefreshTick;
        _pauseBtn.Click -= OnPauseClick;
        _wipeBtn.Click -= OnWipeClick;
        _searchBtn.Click -= OnSearchClick;
        _clearSearchBtn.Click -= OnClearSearchClick;
        _delFeedBtn.Click -= OnDeleteSelectedClick;
        _compactBtn.Click -= OnCompactClick;
        _exportHandoffBtn.Click -= OnExportHandoffClick;
        _registerBridgeBtn.Click -= OnRegisterBridgeClick;
        _protectDomainBtn.Click -= OnProtectDomainClick;
        _allowDomainBtn.Click -= OnAllowDomainClick;
        _addRuleBtn.Click -= OnAddRuleClick;
        _delRuleBtn.Click -= OnDeleteRuleClick;
        _feedList.ItemsSource = null;
        _discardList.ItemsSource = null;
        _iaList.ItemsSource = null;
        _feedItems.Clear();
        _discardItems.Clear();
        _iaItems.Clear();
        _iaPrimitiveBox.Items.Clear();
        _tabs.Items.Clear();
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

    private static TextBox MakeTextBox(Brush bg, Brush fg, string tooltip) => new()
    {
        Background = bg,
        Foreground = fg,
        CaretBrush = fg,
        Padding = new Thickness(8, 5, 8, 5),
        BorderThickness = new Thickness(1),
        BorderBrush = BorderBrushDef,
        ToolTip = tooltip,
        VerticalContentAlignment = VerticalAlignment.Center
    };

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
