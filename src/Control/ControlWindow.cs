using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskShelf.Bridge;
using DeskShelf.Context;
using DeskShelf.LocalAi;

namespace DeskShelf.Control;

internal sealed record DiscardDomainItem(string Domain, bool Protected)
{
    public string DomainUpper => Domain;
    public string StatusTag => Protected ? "PROTECTED" : "ELIGIBLE";
}

internal sealed record IaRuleItem(string Primitive, string TargetKey, string ValueJson, long Rev)
{
    public string Display => $"{TargetKey}  =  {ValueJson}";
    public string Meta => $"{Primitive.ToUpperInvariant()}  ·  REV {Rev}";
}

/// <summary>
/// DeskSpace Control — frameless DeskShelf-native panel using Look.* design tokens.
/// Zero white WPF tab strips, zero white scrollbars, zero white comboboxes, zero visual clutter.
/// Strict Unload-on-Close: stops timers, detaches events, clears items &amp; Content, clears static _activeWindow.
/// </summary>
internal sealed class ControlWindow : Window
{
    private static ControlWindow? _activeWindow;
    private static readonly string[] Primitives =
    {
        IaPrimitive.Partition,
        IaPrimitive.Hierarchy,
        IaPrimitive.Order,
        IaPrimitive.Vocabulary
    };
    private static readonly string[] PrimitiveLabels = { "PARTITION", "HIERARCHY", "ORDER", "VOCAB" };
    private static readonly string[] NavLabels = { "FEED", "POLICIES", "SLEEP", "RULES" };

    private readonly ContextDb? _db;
    private readonly EventRingBuffer? _ring;
    private readonly IAOverrideStore? _iaStore;
    private readonly DeskSpaceRuntime? _runtime;
    private readonly Action<string>? _onWipeBroadcast;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<DeskShelf.Context.FeedEntry> _feedItems = new();
    private readonly ObservableCollection<DiscardDomainItem> _discardItems = new();
    private readonly ObservableCollection<IaRuleItem> _iaItems = new();
    private CancellationTokenSource? _refreshCts;
    private int _refreshRunning;
    private int _refreshDirty;

    private readonly TextBlock _dotText;
    private readonly TextBlock _titleText;
    private readonly TextBlock _metaText;
    private readonly TextBlock _actionStatus;
    private readonly TextBlock _disclaimerText;
    private readonly TextBlock _feedEmptyText;
    private readonly TextBlock _collectorsStatusText;
    private readonly TextBlock _vetoesText;
    private readonly TextBox _searchBox;
    private readonly TextBox _discardDomainBox;
    private readonly TextBox _iaTargetBox;
    private readonly TextBox _iaValueBox;
    private readonly ListBox _feedList;
    private readonly ListBox _discardList;
    private readonly ListBox _iaList;
    private readonly Button _pauseBtn;
    private readonly Button _wipeBtn;
    private readonly Button _closeBtn;
    private readonly Button[] _navPills = new Button[4];
    private readonly Button _primCycleBtn;
    private readonly Border _header;
    private readonly Border _navTrack;
    private readonly Border _feedCard;
    private readonly Border _policiesCard;
    private readonly Border _sleepCard;
    private readonly Border _iaCard;
    private readonly Border _searchWrap;
    private readonly Border _discardWrap;
    private readonly Border _targetWrap;
    private readonly Border _valueWrap;
    private readonly Border _shell;
    private readonly StackPanel _collectorRows;
    private readonly TabControl _tabs;
    private string _selectedPrimitive = IaPrimitive.Partition;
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

    public static ControlWindow ShowSingle(ContextDb? db, EventRingBuffer? ring, IAOverrideStore? iaStore, DeskSpaceRuntime? runtime, Action<string>? onWipeBroadcast = null)
    {
        if (_activeWindow is { _closed: false } existing)
        {
            existing.Activate();
            return existing;
        }
        var win = new ControlWindow(db, ring, iaStore, onWipeBroadcast, runtime);
        _activeWindow = win;
        win.Show();
        return win;
    }

    public static ControlWindow ShowSingle(ContextDb? db, EventRingBuffer? ring, IAOverrideStore? iaStore, Action<string>? onWipeBroadcast = null)
        => ShowSingle(db, ring, iaStore, runtime: null, onWipeBroadcast);

    internal ControlWindow(ContextDb? db, EventRingBuffer? ring, IAOverrideStore? iaStore, Action<string>? onWipeBroadcast = null, DeskSpaceRuntime? runtime = null)
    {
        _db = db;
        _ring = ring;
        _iaStore = iaStore;
        _runtime = runtime;
        _onWipeBroadcast = onWipeBroadcast;

        Title = "DeskSpace Control";
        Width = 760;
        Height = 560;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Foreground = Look.Ink;

        var scrollStyle = Look.ScrollStyle();
        var itemStyle = BuildItemStyle();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Segmented pill nav
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Tab content
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Quiet footer

        // ---- Draggable DeskShelf Header ----
        _header = new Border { Background = Brushes.Transparent, Cursor = Cursors.SizeAll, Margin = new Thickness(0, 0, 0, 14) };
        _header.MouseLeftButtonDown += OnHeaderDrag;
        var headDock = new DockPanel();

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _pauseBtn = Look.Button("PAUSE", () => OnPauseClick(null, new RoutedEventArgs()), radius: 14);
        _pauseBtn.Padding = new Thickness(12, 5, 12, 5);
        _pauseBtn.Margin = new Thickness(0, 0, 6, 0);

        var wipeBtn = Look.Button(Look.Text("WIPE", 10, Look.Red), () => OnWipeClick(null, new RoutedEventArgs()), radius: 14);
        wipeBtn.Padding = new Thickness(12, 5, 12, 5);
        wipeBtn.Margin = new Thickness(0, 0, 8, 0);
        _wipeBtn = wipeBtn;

        var closeBtn = Look.Button("×", Close, radius: 12);
        closeBtn.Width = 26;
        closeBtn.Height = 26;
        closeBtn.Padding = new Thickness(0, 0, 0, 2);
        _closeBtn = closeBtn;

        rightControls.Children.Add(_pauseBtn);
        rightControls.Children.Add(wipeBtn);
        rightControls.Children.Add(closeBtn);
        DockPanel.SetDock(rightControls, Dock.Right);
        headDock.Children.Add(rightControls);

        var leftTitle = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _titleText = Look.Text("⠿  DESKSPACE", 13, Look.Ink);
        titleRow.Children.Add(_titleText);
        _dotText = Look.Text("  ●", 10, Look.Red);
        titleRow.Children.Add(_dotText);
        leftTitle.Children.Add(titleRow);

        _metaText = Look.Text("ACTIVE  ·  0.0 MB / 50 MB  ·  LOCAL", 9.5, Look.Dim);
        _metaText.Margin = new Thickness(0, 4, 0, 0);
        leftTitle.Children.Add(_metaText);
        headDock.Children.Add(leftTitle);

        _header.Child = headDock;
        Grid.SetRow(_header, 0);
        root.Children.Add(_header);

        // ---- Segmented Pill Nav (replaces ugly white WPF tab header strip) ----
        var navGrid = new UniformGrid { Columns = 4, Rows = 1 };
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var pill = BuildSegPill(NavLabels[i], () => { if (_tabs is not null) _tabs.SelectedIndex = idx; });
            _navPills[i] = pill;
            navGrid.Children.Add(pill);
        }
        var navTrack = new Border
        {
            BorderBrush = Look.Edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 14),
            Child = navGrid
        };
        _navTrack = navTrack;
        Grid.SetRow(navTrack, 1);
        root.Children.Add(navTrack);

        // ---- Headless TabControl (content presenter only — zero default WPF tab chrome) ----
        _tabs = new TabControl
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Template = BuildHeadlessTabControlTemplate()
        };
        _tabs.SelectionChanged += OnTabSelectionChanged;

        // ---- Tab 1: FEED ----
        var feedGrid = new Grid();
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        feedGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var clearBtn = Look.Button("CLEAR", () => OnClearSearchClick(null, new RoutedEventArgs()), radius: 12);
        clearBtn.Padding = new Thickness(12, 7, 12, 7);
        clearBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(clearBtn, Dock.Right);
        searchRow.Children.Add(clearBtn);

        var searchBtn = Look.Button("SEARCH", () => OnSearchClick(null, new RoutedEventArgs()), filled: true, radius: 12);
        searchBtn.Padding = new Thickness(14, 7, 14, 7);
        searchBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(searchBtn, Dock.Right);
        searchRow.Children.Add(searchBtn);

        _searchBox = BuildMonoInput("Search local FTS5 index…");
        _searchWrap = WrapInput(_searchBox);
        searchRow.Children.Add(_searchWrap);
        Grid.SetRow(searchRow, 0);
        feedGrid.Children.Add(searchRow);

        var feedCard = new Border { Background = Brushes.Transparent, BorderBrush = Look.Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(4) };
        _feedCard = feedCard;
        var feedInner = new Grid();
        _feedList = new ListBox
        {
            ItemsSource = _feedItems,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ItemContainerStyle = itemStyle,
            ItemTemplate = BuildFeedTemplate()
        };
        _feedList.Resources[typeof(ScrollBar)] = scrollStyle;
        VirtualizingPanel.SetIsVirtualizing(_feedList, true);
        VirtualizingPanel.SetVirtualizationMode(_feedList, VirtualizationMode.Recycling);
        feedInner.Children.Add(_feedList);

        _feedEmptyText = Look.Text("No tracked entries yet.", 11, Look.Dim);
        _feedEmptyText.HorizontalAlignment = HorizontalAlignment.Center;
        _feedEmptyText.VerticalAlignment = VerticalAlignment.Center;
        _feedEmptyText.IsHitTestVisible = false;
        feedInner.Children.Add(_feedEmptyText);
        feedCard.Child = feedInner;
        Grid.SetRow(feedCard, 1);
        feedGrid.Children.Add(feedCard);

        var delFeedBtn = Look.Button("DELETE SELECTED", () => OnDeleteSelectedClick(null, new RoutedEventArgs()), radius: 12);
        delFeedBtn.HorizontalAlignment = HorizontalAlignment.Right;
        delFeedBtn.Padding = new Thickness(12, 6, 12, 6);
        delFeedBtn.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(delFeedBtn, 2);
        feedGrid.Children.Add(delFeedBtn);
        _tabs.Items.Add(new TabItem { Header = "FEED", Content = feedGrid });

        // ---- Tab 2: POLICIES (honest runtime collector status — zero hardcoded active dots) ----
        var policiesStack = new StackPanel();
        _collectorRows = new StackPanel();
        RebuildCollectorRows();
        _policiesCard = new Border
        {
            BorderBrush = Look.Edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 14, 16, 14),
            Child = _collectorRows
        };
        policiesStack.Children.Add(_policiesCard);

        var opsRow = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        var compactBtn = Look.Button("COMPACT DB", () => OnCompactClick(null, new RoutedEventArgs()), radius: 12);
        compactBtn.Padding = new Thickness(14, 8, 14, 8);
        compactBtn.Margin = new Thickness(0, 0, 8, 8);
        var exportBtn = Look.Button("EXPORT HANDOFF", () => OnExportHandoffClick(null, new RoutedEventArgs()), radius: 12);
        exportBtn.Padding = new Thickness(14, 8, 14, 8);
        exportBtn.Margin = new Thickness(0, 0, 8, 8);
        var bridgeBtn = Look.Button("REGISTER BRIDGE", () => OnRegisterBridgeClick(null, new RoutedEventArgs()), filled: true, radius: 12);
        bridgeBtn.Padding = new Thickness(14, 8, 14, 8);
        bridgeBtn.Margin = new Thickness(0, 0, 8, 8);
        opsRow.Children.Add(compactBtn);
        opsRow.Children.Add(exportBtn);
        opsRow.Children.Add(bridgeBtn);
        policiesStack.Children.Add(opsRow);

        _collectorsStatusText = Look.Text("ALL MAINTENANCE RUNS LOCALLY  ·  ZERO NETWORK CALLS", 10, Look.Dim);
        _collectorsStatusText.TextWrapping = TextWrapping.Wrap;
        _collectorsStatusText.Margin = new Thickness(2, 8, 0, 0);
        policiesStack.Children.Add(_collectorsStatusText);
        _tabs.Items.Add(new TabItem { Header = "POLICIES", Content = policiesStack });

        // ---- Tab 3: SLEEP (Auto Discardable) ----
        var sleepGrid = new Grid();
        sleepGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sleepGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sleepGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var vetoes = Look.Text("HARD VETOES  ·  ACTIVE  ·  PINNED  ·  AUDIO  ·  DIRTY FORM  ·  CHALLENGE", 9.5, Look.Dim);
        _vetoesText = vetoes;
        vetoes.Margin = new Thickness(2, 0, 0, 12);
        Grid.SetRow(vetoes, 0);
        sleepGrid.Children.Add(vetoes);

        var sleepBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var allowBtn = Look.Button("ALLOW", () => OnAllowDomainClick(null, new RoutedEventArgs()), radius: 12);
        allowBtn.Padding = new Thickness(12, 7, 12, 7);
        allowBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(allowBtn, Dock.Right);
        sleepBar.Children.Add(allowBtn);

        var protectBtn = Look.Button("PROTECT", () => OnProtectDomainClick(null, new RoutedEventArgs()), filled: true, radius: 12);
        protectBtn.Padding = new Thickness(14, 7, 14, 7);
        protectBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(protectBtn, Dock.Right);
        sleepBar.Children.Add(protectBtn);

        _discardDomainBox = BuildMonoInput("docs.example.com");
        _discardWrap = WrapInput(_discardDomainBox);
        sleepBar.Children.Add(_discardWrap);
        Grid.SetRow(sleepBar, 1);
        sleepGrid.Children.Add(sleepBar);

        _discardList = new ListBox
        {
            ItemsSource = _discardItems,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ItemContainerStyle = itemStyle,
            ItemTemplate = BuildDiscardTemplate()
        };
        _discardList.Resources[typeof(ScrollBar)] = scrollStyle;
        var sleepCard = new Border { BorderBrush = Look.Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(4), Child = _discardList };
        _sleepCard = sleepCard;
        Grid.SetRow(sleepCard, 2);
        sleepGrid.Children.Add(sleepCard);
        _tabs.Items.Add(new TabItem { Header = "SLEEP", Content = sleepGrid });

        // ---- Tab 4: RULES (single-row composer with inline primitive cycle pill — no double-decker bar) ----
        var rulesGrid = new Grid();
        rulesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rulesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rulesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var iaInputs = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        iaInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        iaInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        iaInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        iaInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _primCycleBtn = Look.Button("PARTITION ▾", CyclePrimitive, radius: 12);
        _primCycleBtn.Padding = new Thickness(10, 7, 10, 7);
        _primCycleBtn.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(_primCycleBtn, 0);
        iaInputs.Children.Add(_primCycleBtn);

        _iaTargetBox = BuildMonoInput("target.example");
        var targetWrap = WrapInput(_iaTargetBox);
        _targetWrap = targetWrap;
        targetWrap.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(targetWrap, 1);
        iaInputs.Children.Add(targetWrap);

        _iaValueBox = BuildMonoInput("{\"group\":\"dev\"}");
        var valueWrap = WrapInput(_iaValueBox);
        _valueWrap = valueWrap;
        valueWrap.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(valueWrap, 2);
        iaInputs.Children.Add(valueWrap);

        var addRuleBtn = Look.Button("ADD", () => OnAddRuleClick(null, new RoutedEventArgs()), filled: true, radius: 12);
        addRuleBtn.Padding = new Thickness(14, 7, 14, 7);
        Grid.SetColumn(addRuleBtn, 3);
        iaInputs.Children.Add(addRuleBtn);
        Grid.SetRow(iaInputs, 0);
        rulesGrid.Children.Add(iaInputs);

        _iaList = new ListBox
        {
            ItemsSource = _iaItems,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ItemContainerStyle = itemStyle,
            ItemTemplate = BuildIaTemplate()
        };
        _iaList.Resources[typeof(ScrollBar)] = scrollStyle;
        var iaCard = new Border { BorderBrush = Look.Edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(4), Child = _iaList };
        _iaCard = iaCard;
        Grid.SetRow(iaCard, 1);
        rulesGrid.Children.Add(iaCard);

        var delRuleBtn = Look.Button("DELETE SELECTED", () => OnDeleteRuleClick(null, new RoutedEventArgs()), radius: 12);
        delRuleBtn.HorizontalAlignment = HorizontalAlignment.Right;
        delRuleBtn.Padding = new Thickness(12, 6, 12, 6);
        delRuleBtn.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(delRuleBtn, 2);
        rulesGrid.Children.Add(delRuleBtn);
        _tabs.Items.Add(new TabItem { Header = "RULES", Content = rulesGrid });

        Grid.SetRow(_tabs, 2);
        root.Children.Add(_tabs);

        // ---- Quiet Minimal Footer ----
        var footerStack = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        _actionStatus = Look.Text("", 10, Look.Ink);
        _actionStatus.TextWrapping = TextWrapping.Wrap;
        footerStack.Children.Add(_actionStatus);
        var disclaimer = Look.Text("LOCAL SQLITE3MC  ·  DPAPI  ·  UNLOADS ON CLOSE", 9, Look.Dim);
        _disclaimerText = disclaimer;
        disclaimer.Margin = new Thickness(0, 3, 0, 0);
        disclaimer.TextWrapping = TextWrapping.Wrap;
        footerStack.Children.Add(disclaimer);
        Grid.SetRow(footerStack, 3);
        root.Children.Add(footerStack);

        _shell = Look.Panel(28);
        _shell.Padding = new Thickness(22, 18, 22, 16);
        _shell.Child = root;
        Content = _shell;

        UpdateNavPillStyles();
        UpdatePrimitivePillStyles();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();
        RefreshNow();
    }

    internal void PerformSearch(string query)
    {
        _searchBox.Text = query;
        OnSearchClick(null, new RoutedEventArgs());
        RefreshNowSyncForTests();
    }

    internal void ClearSearch() { OnClearSearchClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerPauseToggle() { OnPauseClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerCompact() { OnCompactClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerExportHandoff() => OnExportHandoffClick(null, new RoutedEventArgs());
    internal void TriggerRegisterBridge() => OnRegisterBridgeClick(null, new RoutedEventArgs());
    internal void TriggerProtectDomain(string domain) { _discardDomainBox.Text = domain; OnProtectDomainClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerAllowDomain(string domain) { _discardDomainBox.Text = domain; OnAllowDomainClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerAddIaRule(string primitive, string target, string valueJson) { SelectPrimitive(primitive); _iaTargetBox.Text = target; _iaValueBox.Text = valueJson; OnAddRuleClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerDeleteSelectedIaRule() { OnDeleteRuleClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerDeleteSelectedFeedItem() { OnDeleteSelectedClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void TriggerWipe() { OnWipeClick(null, new RoutedEventArgs()); RefreshNowSyncForTests(); }
    internal void SelectFirstFeedItem() { if (_feedList.Items.Count > 0) _feedList.SelectedIndex = 0; }
    internal void SelectFirstIaRule() { if (_iaList.Items.Count > 0) _iaList.SelectedIndex = 0; }
    internal void SelectFirstDiscardDomain() { if (_discardList.Items.Count > 0) _discardList.SelectedIndex = 0; }
    internal void ForceRefresh() => RefreshNowSyncForTests();
    internal void TriggerAsyncRefreshForTests() => RefreshNow();
    internal Brush ShellBackgroundBrush => _shell.Background;

    /// <summary>Live re-theming hook invoked by BoardWindow.Keep() when the DeskShelf theme changes.</summary>
    public void RefreshTheme()
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(RefreshTheme); return; }
        _shell.Background = Look.Surface;
        _shell.BorderBrush = Look.Edge;
        _navTrack.BorderBrush = Look.Edge;
        _feedCard.BorderBrush = Look.Edge;
        _policiesCard.BorderBrush = Look.Edge;
        _sleepCard.BorderBrush = Look.Edge;
        _iaCard.BorderBrush = Look.Edge;
        foreach (var wrap in new[] { _searchWrap, _discardWrap, _targetWrap, _valueWrap })
            wrap.Background = Look.Hover;
        foreach (var tb in new[] { _searchBox, _discardDomainBox, _iaTargetBox, _iaValueBox })
        {
            tb.Foreground = Look.Ink;
            tb.CaretBrush = Look.Ink;
        }
        _titleText.Foreground = Look.Ink;
        _metaText.Foreground = Look.Dim;
        _actionStatus.Foreground = Look.Ink;
        _disclaimerText.Foreground = Look.Dim;
        _feedEmptyText.Foreground = Look.Dim;
        _collectorsStatusText.Foreground = Look.Dim;
        _vetoesText.Foreground = Look.Dim;
        _dotText.Foreground = (_ring?.IsPaused ?? false) ? Look.Dim : Look.Red;
        _pauseBtn.Content = Look.Text((_ring?.IsPaused ?? false) ? "RESUME" : "PAUSE", 10, Look.Ink);
        _wipeBtn.Content = Look.Text("WIPE", 10, Look.Red);
        _closeBtn.Content = Look.Text("×", 10, Look.Ink);
        Foreground = Look.Ink;
        UpdateNavPillStyles();
        UpdatePrimitivePillStyles();
        RebuildCollectorRows();
        var itemStyle = BuildItemStyle();
        var scrollStyle = Look.ScrollStyle();
        _feedList.ItemContainerStyle = itemStyle;
        _discardList.ItemContainerStyle = itemStyle;
        _iaList.ItemContainerStyle = itemStyle;
        _feedList.ItemTemplate = BuildFeedTemplate();
        _discardList.ItemTemplate = BuildDiscardTemplate();
        _iaList.ItemTemplate = BuildIaTemplate();
        _feedList.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = scrollStyle;
        _discardList.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = scrollStyle;
        _iaList.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = scrollStyle;
    }

    private void RebuildCollectorRows()
    {
        _collectorRows.Children.Clear();
        var states = _runtime?.CollectorStates ?? new[]
        {
            new CollectorStatus("WINEVENT HOOK", false, "standalone mode"),
            new CollectorStatus("STAGE 3 LOCAL AI", false, "OFF · ONNX runtime not bundled")
        };
        for (var i = 0; i < states.Count; i++)
        {
            var st = states[i];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, i == 0 ? 0 : 8, 0, 0) };
            row.Children.Add(Look.Text(st.Active ? "●  " : "○  ", 9, st.Active ? Look.Red : Look.Dim));
            row.Children.Add(Look.Text($"{st.Name}  ·  {st.Detail}", 10.5, st.Active ? Look.Ink : Look.Dim));
            _collectorRows.Children.Add(row);
        }
        if (!string.IsNullOrEmpty(_runtime?.StartupError))
        {
            var errRow = Look.Text($"STARTUP NOTE: {_runtime.StartupError}", 9.5, Look.Red);
            errRow.Margin = new Thickness(0, 10, 0, 0);
            errRow.TextWrapping = TextWrapping.Wrap;
            _collectorRows.Children.Add(errRow);
        }
    }

    private void CyclePrimitive()
    {
        var idx = Array.IndexOf(Primitives, _selectedPrimitive);
        var next = (idx + 1) % Primitives.Length;
        SelectPrimitive(Primitives[next]);
    }

    private void SelectPrimitive(string primitive)
    {
        _selectedPrimitive = primitive;
        UpdatePrimitivePillStyles();
    }

    private void UpdateNavPillStyles()
    {
        var sel = _tabs.SelectedIndex;
        for (var i = 0; i < _navPills.Length; i++)
        {
            var active = i == sel;
            _navPills[i].Background = active ? Look.Ink : Brushes.Transparent;
            _navPills[i].Content = Look.Text(NavLabels[i], 9.5, active ? Look.OnInk : Look.Dim);
        }
    }

    private void UpdatePrimitivePillStyles()
    {
        var idx = Array.IndexOf(Primitives, _selectedPrimitive);
        var label = idx >= 0 ? PrimitiveLabels[idx] : PrimitiveLabels[0];
        _primCycleBtn.Content = Look.Text(label + " ▾", 9.5, Look.Ink);
    }

    private void OnHeaderDrag(object? sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateNavPillStyles();

    private void OnPauseClick(object? sender, RoutedEventArgs e)
    {
        if (_ring is null) return;
        _ring.SetPaused(!_ring.IsPaused);
        _actionStatus.Text = _ring.IsPaused ? "TRACKING PAUSED  ·  ZERO WRITES" : "TRACKING RESUMED";
        RefreshNow();
    }

    private void OnWipeClick(object? sender, RoutedEventArgs e)
    {
        if (_ring is null) return;
        var confirmed = ConfirmWipe is not null
            ? ConfirmWipe("Wipe All Tracked Data")
            : MessageBox.Show(
                "Permanently shred all locally tracked entities, snapshots, episodes, and keys?\n\nYour DeskSpace layout and themes are kept.",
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
        _actionStatus.Text = "ALL TRACKED DATA & KEYS WIPED";
        RefreshNow();
    }

    private void OnSearchClick(object? sender, RoutedEventArgs e)
    {
        _activeQuery = (_searchBox.Text ?? "").Trim();
        _actionStatus.Text = _activeQuery.Length > 0 ? $"FTS5 filter: \"{_activeQuery}\"" : "SHOWING LATEST ITEMS";
        RefreshNow();
    }

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        _activeQuery = "";
        _searchBox.Text = "";
        _actionStatus.Text = "SEARCH CLEARED";
        RefreshNow();
    }

    private void OnDeleteSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (_feedList.SelectedItem is not DeskShelf.Context.FeedEntry entry || _ring is null)
        {
            _actionStatus.Text = "SELECT A FEED ENTRY FIRST";
            return;
        }
        _ring.DeleteEntityAndSuppress(entry.EntityId, entry.CanonicalKey);
        _feedItems.Remove(entry);
        _actionStatus.Text = $"DELETED: {entry.CanonicalKey}";
        RefreshNow();
    }

    private void OnCompactClick(object? sender, RoutedEventArgs e)
    {
        if (_db is null) return;
        _db.Compact(maxEntities: 500, vacuumPages: 64);
        var mb = _db.DbSizeBytes() / (1024.0 * 1024.0);
        var msg = $"Compacted DB ({_db.EntityCount()} entities, {mb:F2} MB)";
        _collectorsStatusText.Text = msg.ToUpperInvariant();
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
                activeRepoRoot: _runtime?.ActiveRepoRoot,
                activeGitBranch: _runtime?.ActiveGitBranch,
                recentItems: recent,
                generatedAtUnixSec: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            File.WriteAllText(outPath, json, new System.Text.UTF8Encoding(false));
            var msg = $"Exported scrubbed handoff: {Path.GetFileName(outPath)}";
            _collectorsStatusText.Text = msg.ToUpperInvariant();
            _actionStatus.Text = msg;
        }
        catch (Exception ex)
        {
            _collectorsStatusText.Text = $"HANDOFF FAILED: {ex.Message}";
        }
    }

    private void OnRegisterBridgeClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (RegisterBridgeOverride is not null)
            {
                var status = RegisterBridgeOverride();
                _collectorsStatusText.Text = status.ToUpperInvariant();
                _actionStatus.Text = status;
                return;
            }
            var selfPath = Environment.ProcessPath;
            var appDir = string.IsNullOrEmpty(selfPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(selfPath))!;
            var hostExe = NativeMessagingInstaller.ResolvePreferredHostExe(appDir);
            var manifestDir = Path.Combine(Paths.Data, "deskspace");
            var manifestPath = NativeMessagingInstaller.WriteHostManifest(manifestDir, hostExe, new[] { NativeMessagingInstaller.OfficialExtensionId });
            NativeMessagingInstaller.RegisterAllBrowsers(manifestPath);
            var msg = $"Registered HKCU Native Messaging -> {Path.GetFileName(hostExe)}";
            _collectorsStatusText.Text = msg.ToUpperInvariant();
            _actionStatus.Text = msg;
        }
        catch (Exception ex)
        {
            _collectorsStatusText.Text = $"BRIDGE REGISTRATION FAILED: {ex.Message}";
        }
    }

    internal static string NormalizeDomainInput(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return "";
        if (s.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(s, UriKind.Absolute, out var uri))
            s = uri.Host;
        else
        {
            var slash = s.IndexOfAny(new[] { '/', '?', '#' });
            if (slash >= 0) s = s[..slash];
            var colon = s.IndexOf(':');
            if (colon >= 0) s = s[..colon];
        }
        s = s.Trim().ToLowerInvariant().TrimStart('.');
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        return s;
    }

    private void OnProtectDomainClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null) return;
        var domain = NormalizeDomainInput(_discardDomainBox.Text ?? "");
        if (domain.Length == 0) { _actionStatus.Text = "ENTER A DOMAIN FIRST"; return; }
        _iaStore.SetOverride(IaPrimitive.Partition, domain, "{\"auto_discard\":false}");
        _discardDomainBox.Text = "";
        _actionStatus.Text = $"PROTECTED: {domain}";
        RefreshNow();
    }

    private void OnAllowDomainClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null) return;
        var domain = _discardList.SelectedItem is DiscardDomainItem sel
            ? sel.Domain
            : NormalizeDomainInput(_discardDomainBox.Text ?? "");
        if (domain.Length == 0) { _actionStatus.Text = "SELECT OR ENTER A DOMAIN"; return; }
        _iaStore.DeleteOverride(IaPrimitive.Partition, domain);
        _discardDomainBox.Text = "";
        _actionStatus.Text = $"SLEEP ALLOWED: {domain}";
        RefreshNow();
    }

    private void OnAddRuleClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null) return;
        var target = (_iaTargetBox.Text ?? "").Trim();
        var value = (_iaValueBox.Text ?? "").Trim();
        if (target.Length == 0) { _actionStatus.Text = "ENTER A TARGET KEY"; return; }
        if (value.Length == 0) value = "{}";
        try { using var _ = System.Text.Json.JsonDocument.Parse(value); }
        catch { _actionStatus.Text = "INVALID JSON VALUE"; return; }
        _iaStore.SetOverride(_selectedPrimitive, target, value);
        _iaTargetBox.Text = "";
        _iaValueBox.Text = "";
        _actionStatus.Text = $"SAVED [{_selectedPrimitive.ToUpperInvariant()}] {target}";
        RefreshNow();
    }

    private void OnDeleteRuleClick(object? sender, RoutedEventArgs e)
    {
        if (_iaStore is null || _iaList.SelectedItem is not IaRuleItem item)
        {
            _actionStatus.Text = "SELECT A RULE FIRST";
            return;
        }
        _iaStore.DeleteOverride(item.Primitive, item.TargetKey);
        _actionStatus.Text = $"DELETED [{item.Primitive.ToUpperInvariant()}] {item.TargetKey}";
        RefreshNow();
    }

    private void OnRefreshTick(object? sender, EventArgs e) => RefreshNow();

    private void RefreshNowSyncForTests()
    {
        if (_closed) return;
        var snap = LoadSnapshot(_activeQuery);
        ApplySnapshot(snap);
    }

    private sealed record UiSnapshot(bool Paused, double DbMb, double WsMb, List<DeskShelf.Context.FeedEntry> Feed, List<IaRuleItem> IaRules, List<DiscardDomainItem> DiscardDomains);

    private UiSnapshot LoadSnapshot(string activeQuery)
    {
        var paused = _ring?.IsPaused ?? false;
        var dbMb = (_db?.DbSizeBytes() ?? 0) / (1024.0 * 1024.0);
        var wsMb = Process.GetCurrentProcess().PrivateMemorySize64 / (1024.0 * 1024.0);
        var feed = new List<DeskShelf.Context.FeedEntry>();
        var iaList = new List<IaRuleItem>();
        var discardList = new List<DiscardDomainItem>();

        if (_db is not null)
        {
            try
            {
                if (activeQuery.Length > 0)
                {
                    foreach (var hit in _db.SearchFts(activeQuery, 100))
                        feed.Add(new DeskShelf.Context.FeedEntry(hit.EntityId, 0, "fts", "fts5", hit.Title, hit.CanonicalKey, $"bm25={hit.Bm25:F2}"));
                }
                else if (!paused)
                {
                    feed.AddRange(_db.GetRecentFeed(200));
                }
                if (_iaStore is not null)
                {
                    foreach (var r in _iaStore.ActiveRules())
                    {
                        iaList.Add(new IaRuleItem(r.Primitive, r.TargetKey, r.ValueJson, r.Rev));
                        if (r.Primitive == IaPrimitive.Partition && IsAutoDiscardDisabled(r.ValueJson))
                            discardList.Add(new DiscardDomainItem(r.TargetKey, Protected: true));
                    }
                }
            }
            catch { }
        }
        return new UiSnapshot(paused, dbMb, wsMb, feed, iaList, discardList);
    }

    private void ApplySnapshot(UiSnapshot s)
    {
        if (_closed) return;
        _pauseBtn.Content = Look.Text(s.Paused ? "RESUME" : "PAUSE", 10, Look.Ink);
        _dotText.Text = s.Paused ? "  ○" : "  ●";
        _dotText.Foreground = s.Paused ? Look.Dim : Look.Red;
        _metaText.Text = s.Paused
            ? $"PAUSED  ·  0 WRITES  ·  DB {s.DbMb:F2} MB"
            : $"ACTIVE  ·  DB {s.DbMb:F2} / 50 MB  ·  MEM {s.WsMb:F0} MB  ·  LOCAL";

        _feedItems.Clear();
        foreach (var item in s.Feed) _feedItems.Add(item);
        _feedEmptyText.Visibility = _feedItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _iaItems.Clear();
        foreach (var r in s.IaRules) _iaItems.Add(r);
        _discardItems.Clear();
        foreach (var d in s.DiscardDomains) _discardItems.Add(d);
        RebuildCollectorRows();
    }

    private static bool IsAutoDiscardDisabled(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("auto_discard", out var prop) &&
                   prop.ValueKind == System.Text.Json.JsonValueKind.False;
        }
        catch { return false; }
    }

    /// <summary>Executes SQLite reads off the WPF UI thread so lock contention never stalls UI frames (P-RT-6).</summary>
    private void RefreshNow()
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(RefreshNow); return; }
        if (Interlocked.Exchange(ref _refreshRunning, 1) != 0)
        {
            Interlocked.Exchange(ref _refreshDirty, 1);
            return;
        }
        var query = _activeQuery;
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _refreshCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        var token = cts.Token;
        _ = Task.Run(() =>
        {
            try
            {
                if (token.IsCancellationRequested || _closed) return;
                var snap = LoadSnapshot(query);
                if (token.IsCancellationRequested || _closed) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (!token.IsCancellationRequested && !_closed) ApplySnapshot(snap);
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
                if (!_closed && Interlocked.Exchange(ref _refreshDirty, 0) != 0)
                    Dispatcher.BeginInvoke(RefreshNow);
            }
        }, token);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try { _refreshCts?.Cancel(); _refreshCts?.Dispose(); } catch { }
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefreshTick;
        _header.MouseLeftButtonDown -= OnHeaderDrag;
        _tabs.SelectionChanged -= OnTabSelectionChanged;
        _feedList.ItemsSource = null;
        _discardList.ItemsSource = null;
        _iaList.ItemsSource = null;
        _feedItems.Clear();
        _discardItems.Clear();
        _iaItems.Clear();
        _tabs.Items.Clear();
        Content = null;
        DataContext = null;
        if (ReferenceEquals(_activeWindow, this)) _activeWindow = null;
        base.OnClosed(e);
    }

    private static ControlTemplate BuildHeadlessTabControlTemplate()
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.ContentSourceProperty, "SelectedContent");
        return new ControlTemplate(typeof(TabControl)) { VisualTree = presenter };
    }

    private static Button BuildSegPill(string label, Action onClick)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new Thickness(10, 6, 10, 6));
        var inner = new FrameworkElementFactory(typeof(ContentPresenter));
        inner.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        inner.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(inner);

        var btn = new Button
        {
            Content = Look.Text(label, 9.5, Look.Dim),
            Template = new ControlTemplate(typeof(Button)) { VisualTree = border },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Style BuildItemStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "ItemBd";
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        bd.SetValue(Border.PaddingProperty, new Thickness(10, 8, 10, 8));
        bd.SetValue(Border.MarginProperty, new Thickness(2, 1, 2, 1));
        bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));

        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = bd };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Look.Hover, "ItemBd"));
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, Look.Hover, "ItemBd"));
        template.Triggers.Add(hover);
        template.Triggers.Add(selected);

        style.Setters.Add(new Setter(TemplateProperty, template));
        style.Setters.Add(new Setter(FocusVisualStyleProperty, null));
        return style;
    }

    private static TextBox BuildMonoInput(string tooltip) => new()
    {
        FontFamily = Look.Mono,
        FontSize = 11.5,
        Foreground = Look.Ink,
        CaretBrush = Look.Ink,
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(0),
        VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = tooltip
    };

    private static Border WrapInput(TextBox box) => new()
    {
        Background = Look.Hover,
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(12, 7, 12, 7),
        Child = box
    };

    private static DataTemplate BuildFeedTemplate()
    {
        var template = new DataTemplate(typeof(DeskShelf.Context.FeedEntry));
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DeskShelf.Context.FeedEntry.Title)));
        title.SetValue(TextBlock.FontFamilyProperty, Look.Mono);
        title.SetValue(TextBlock.FontSizeProperty, 11.5);
        title.SetValue(TextBlock.ForegroundProperty, Look.Ink);
        title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var sub = new FrameworkElementFactory(typeof(TextBlock));
        sub.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DeskShelf.Context.FeedEntry.CanonicalKey)));
        sub.SetValue(TextBlock.FontFamilyProperty, Look.Mono);
        sub.SetValue(TextBlock.FontSizeProperty, 9.5);
        sub.SetValue(TextBlock.ForegroundProperty, Look.Dim);
        sub.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        sub.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
        stack.AppendChild(title);
        stack.AppendChild(sub);
        template.VisualTree = stack;
        return template;
    }

    private static DataTemplate BuildDiscardTemplate()
    {
        var template = new DataTemplate(typeof(DiscardDomainItem));
        var dock = new FrameworkElementFactory(typeof(DockPanel));
        var tag = new FrameworkElementFactory(typeof(TextBlock));
        tag.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DiscardDomainItem.StatusTag)));
        tag.SetValue(TextBlock.FontFamilyProperty, Look.Mono);
        tag.SetValue(TextBlock.FontSizeProperty, 9.0);
        tag.SetValue(TextBlock.ForegroundProperty, Look.Red);
        tag.SetValue(DockPanel.DockProperty, Dock.Right);
        tag.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var dom = new FrameworkElementFactory(typeof(TextBlock));
        dom.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DiscardDomainItem.DomainUpper)));
        dom.SetValue(TextBlock.FontFamilyProperty, Look.Mono);
        dom.SetValue(TextBlock.FontSizeProperty, 11.5);
        dom.SetValue(TextBlock.ForegroundProperty, Look.Ink);
        dock.AppendChild(tag);
        dock.AppendChild(dom);
        template.VisualTree = dock;
        return template;
    }

    private static DataTemplate BuildIaTemplate()
    {
        var template = new DataTemplate(typeof(IaRuleItem));
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        var disp = new FrameworkElementFactory(typeof(TextBlock));
        disp.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(IaRuleItem.Display)));
        disp.SetValue(TextBlock.FontFamilyProperty, Look.Mono);
        disp.SetValue(TextBlock.FontSizeProperty, 11.0);
        disp.SetValue(TextBlock.ForegroundProperty, Look.Ink);
        disp.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var meta = new FrameworkElementFactory(typeof(TextBlock));
        meta.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(IaRuleItem.Meta)));
        meta.SetValue(TextBlock.FontFamilyProperty, Look.Mono);
        meta.SetValue(TextBlock.FontSizeProperty, 9.0);
        meta.SetValue(TextBlock.ForegroundProperty, Look.Dim);
        meta.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
        stack.AppendChild(disp);
        stack.AppendChild(meta);
        template.VisualTree = stack;
        return template;
    }
}
