using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Forms.Integration;
using Dragablz;
using TeamConnect.Client.Models;
using TeamConnect.Client.Services;
using Forms = System.Windows.Forms;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfBrush = System.Windows.Media.Brush;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;
using WpfMessageBox = System.Windows.MessageBox;
using WpfButton = System.Windows.Controls.Button;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfCheckBox = System.Windows.Controls.CheckBox;

namespace TeamConnect.Client;

public partial class MainWindow : Window, IInterTabClient
{
    private const string AllFolders = "All folders";
    private const string CoordinatorFolderPrefix = "coordinator:";
    private static readonly List<MainWindow> OpenWindows = [];
    private static MainWindow? _mainWindow;
    private readonly bool _isDetachedWindow;
    private readonly ObservableCollection<SessionTab> _sessions = [];
    private readonly ObservableCollection<RdpBookmark> _bookmarks = [];
    private readonly ObservableCollection<RdpBookmark> _coordinatorBookmarks = [];
    private readonly ObservableCollection<RdpBookmark> _visibleBookmarks = [];
    private readonly ConnectionHistoryStore _connectionHistoryStore = new();
    private readonly ObservableCollection<string> _folders = [];
    private readonly List<CoordinatorFolder> _coordinatorFolders = [];
    // The bookmark whose connection the connect form shows; null while the form holds a manual connection.
    // The selected tile is always this bookmark (or none, when it is not shown in the current folder or search).
    private RdpBookmark? _formBookmark;
    // Set while code fills the form, so that only the user's own typing turns a bookmark into a manual connection.
    private bool _fillingConnectForm;
    // Set while the tile selection is changed by code (the list is rebuilt, a tile is hidden): the form stays as it is.
    private bool _settingTileSelection;
    private bool _manualOptionsOpen;
    // Settings of a manual connection that the form does not show, taken over from the bookmark it started from.
    private RdpBookmark _manualSettings = new();
    // Opens on Favorites; RefreshFolderTree falls back to "All folders" when there is no such folder.
    private string _selectedBookmarkFolder = DefaultFolder;
    private System.Windows.Point _bookmarkDragStart;
    private RdpBookmark? _draggedBookmark;
    private readonly Dictionary<SessionTab, TabItem> _sessionItems = [];
    private readonly Dictionary<SessionTab, TextBlock> _sessionIndicators = [];
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly FolderStore _folderStore = new();
    private readonly WindowPlacementStore _windowPlacementStore = new();
    private readonly CoordinatorSettingsStore _coordinatorSettingsStore = new();
    private readonly CoordinatorClient _coordinatorClient = new();
    private readonly SharedDesktopSettingsStore _sharedDesktopSettings = new();
    private readonly DispatcherTimer _coordinatorRefreshTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly AppUpdateService _updateService = new();
    private readonly DispatcherTimer _updateCheckTimer = new() { Interval = TimeSpan.FromHours(4) };
    private bool _isUpdating;
    private string _coordinatorBaseUrl = "";
    private bool _isRefreshingCoordinator;
    private readonly Dictionary<SessionTab, DispatcherTimer> _connectionWatchers = [];
    private ICollectionView? _bookmarkView;
    private bool _isClosing;
    /// <summary>Set when TeamConnect quits for an update or because Windows signs out: no question about open sessions then.</summary>
    private static bool _closeWithoutConfirmation;
    private WindowState _lastNonMinimizedState = WindowState.Normal;
    private SessionTab? _fullScreenSession;
    private FullScreenOverlayWindow? _fullScreenOverlay;
    private NativeWindowMethods.WindowBounds? _fullScreenRestoreBounds;
    private string _fullScreenMonitor = "";
    private bool _fullScreenWasTopmost;
    private ResizeMode _fullScreenRestoreResizeMode;
    private double _fullScreenRestoreCaptionHeight;
    private GridLength _fullScreenRestoreTitleRowHeight = new(34);
    private Thickness _fullScreenRestoreResizeBorder;

    public MainWindow() : this(false)
    {
    }

    private MainWindow(bool isDetachedWindow)
    {
        _isDetachedWindow = isDetachedWindow;
        InitializeComponent();
        SessionsTabs.FixedHeaderCount = isDetachedWindow ? 0 : 1;
        if (isDetachedWindow)
            SessionsTabs.Items.Remove(ConnectionsTab);
        SessionsTabs.InterTabController.InterTabClient = this;
        UpdateConnectSource();
        ((INotifyCollectionChanged)SessionsTabs.Items).CollectionChanged += SessionsTabs_ItemsChanged;
        SessionsTabs.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler(TitleBar_MouseLeftButtonDown), true);
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Window_GotKeyboardFocus), true);
        // A click into the page is no focus change for WPF when its element already counted as focused.
        AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => ReclaimKeyboardFromHiddenSessions()), true);
        Activated += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, ReclaimKeyboardFromHiddenSessions);
        _bookmarkView = CollectionViewSource.GetDefaultView(_visibleBookmarks);
        _bookmarkView.Filter = BookmarkMatchesFilter;
        _bookmarkView.SortDescriptions.Add(new SortDescription(nameof(RdpBookmark.Label), ListSortDirection.Ascending));
        _bookmarkView.SortDescriptions.Add(new SortDescription(nameof(RdpBookmark.Host), ListSortDirection.Ascending));
        BookmarkTiles.ItemsSource = _bookmarkView;
        _coordinatorRefreshTimer.Tick += async (_, _) => await RefreshCoordinatorCatalogAsync();
        OpenWindows.Add(this);
        if (!isDetachedWindow)
        {
            _mainWindow = this;
            // Windows signing out or shutting down must not wait for the question about open sessions.
            System.Windows.Application.Current.SessionEnding += (_, _) => _closeWithoutConfirmation = true;
        }
        UpdateThemeButton();
        App.ThemeChanged += UpdateThemeButton;
        Closed += (_, _) => App.ThemeChanged -= UpdateThemeButton;
    }

    /// <summary>Shows the current theme choice as icon: monitor = follows Windows, sun = light, moon = dark.</summary>
    private void UpdateThemeButton()
    {
        var setting = App.ThemeSetting;
        ThemeButton.Content = setting switch
        {
            ThemePreference.Light => "",
            ThemePreference.Dark => "",
            _ => ""
        };
        ThemeButton.ToolTip = setting switch
        {
            ThemePreference.Light => "Theme: light",
            ThemePreference.Dark => "Theme: dark",
            _ => $"Theme: Windows setting ({(App.IsLightTheme ? "light" : "dark")})"
        };
        ThemeSystemItem.IsChecked = setting == ThemePreference.System;
        ThemeLightItem.IsChecked = setting == ThemePreference.Light;
        ThemeDarkItem.IsChecked = setting == ThemePreference.Dark;
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (ThemeButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = ThemeButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: string tag } && Enum.TryParse<ThemePreference>(tag, out var preference))
            App.SetThemePreference(preference);
        else
            UpdateThemeButton();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isDetachedWindow)
            return;

        try
        {
            RestoreWindowPlacement(await _windowPlacementStore.LoadAsync());
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not restore window placement: {ex.Message}";
        }

        try
        {
            foreach (var folder in await _folderStore.LoadAsync())
                EnsureFolderExists(folder);
        }
        catch (Exception ex)
        {
            ReportDataLoadFailure("folders", ex);
        }

        try
        {
            foreach (var bookmark in await _bookmarkStore.LoadAsync())
            {
                bookmark.Tags = RdpBookmark.NormalizeTags(bookmark.Tags);
                bookmark.Description = RdpBookmark.NormalizeDescription(bookmark.Description);
                bookmark.SshJumpHost = SshTunnel.ValidateDestination(bookmark.SshJumpHost ?? "") is null ? bookmark.SshJumpHost!.Trim() : "";
                bookmark.Protocol = RdpBookmark.NormalizeProtocol(bookmark.Protocol);
                _bookmarks.Add(bookmark);
                EnsureFolderExists(bookmark.Folder);
            }
        }
        catch (Exception ex)
        {
            ReportDataLoadFailure("bookmarks", ex);
        }

        SessionsTabs.SelectedItem = ConnectionsTab;
        var obsoleteTestBookmark = _bookmarks.FirstOrDefault(bookmark =>
            bookmark.Host.Equals("desktop-shoccll", StringComparison.OrdinalIgnoreCase)
            && bookmark.Name.Equals("Office desktop", StringComparison.OrdinalIgnoreCase));
        if (obsoleteTestBookmark is not null)
        {
            _bookmarks.Remove(obsoleteTestBookmark);
            await SaveBookmarksAsync();
        }
        try
        {
            _coordinatorBaseUrl = (await _coordinatorSettingsStore.LoadAsync()).BaseUrl.Trim();
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            StatusText.Text = $"Could not load coordinator settings: {ex.Message}";
        }
        if (_sharedDesktopSettings.LoadError is { } sharedSettingsError)
        {
            StatusText.Text = sharedSettingsError;
        }
        RefreshFolderTree();
        UpdateBookmarkView();
        UpdateSummary();
        AppIconBorder.ToolTip = $"TeamConnect {_updateService.CurrentVersion}";
        if (_updateService.IsInstalled)
        {
            _updateCheckTimer.Tick += async (_, _) => await CheckForUpdateAsync();
            _updateCheckTimer.Start();
            _ = CheckForUpdateAsync();
            // Install and update register it too; this repairs a handler that was removed or points elsewhere.
            try { LaunchLinks.EnsureRegistered(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        if (_coordinatorBaseUrl.Length > 0)
        {
            await RefreshCoordinatorCatalogAsync();
            _coordinatorRefreshTimer.Start();
        }

        LaunchLinks.StartListening(link => Dispatcher.InvokeAsync(() => OpenLaunchLinkAsync(link)));
        if (App.PendingLaunchLink is { } pendingLink)
        {
            App.PendingLaunchLink = null;
            await OpenLaunchLinkAsync(pendingLink);
        }
    }

    /// <summary>Opens the desktop a teamconnect:// link names, through the same checks and warnings as a double-click.</summary>
    private async Task OpenLaunchLinkAsync(string link)
    {
        BringToFront();
        if (!LaunchLinks.TryGetDesktopId(link, out var id))
        {
            StatusText.Text = "The TeamConnect link is not valid.";
            return;
        }
        var bookmark = _coordinatorBookmarks.FirstOrDefault(candidate => candidate.Id == id)
            ?? _bookmarks.FirstOrDefault(candidate => candidate.Id == id);
        if (bookmark is null && _coordinatorBaseUrl.Length > 0)
        {
            // Shared since the last refresh, perhaps.
            await RefreshCoordinatorCatalogAsync();
            bookmark = _coordinatorBookmarks.FirstOrDefault(candidate => candidate.Id == id);
        }
        if (bookmark is null)
        {
            StatusText.Text = _coordinatorBaseUrl.Length > 0
                ? "The linked desktop is not shared with you by this coordinator."
                : "The linked desktop is unknown: connect TeamConnect to the coordinator first.";
            return;
        }
        await ConnectBookmarkAsync(bookmark);
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = _lastNonMinimizedState;
        Activate();
    }

    private async Task CheckForUpdateAsync()
    {
        if (_isUpdating) return;
        try
        {
            var version = await _updateService.CheckForUpdateAsync();
            if (version is null)
            {
                UpdateButton.Visibility = Visibility.Collapsed;
                return;
            }
            UpdateButton.Content = $"⬆ Update {version}";
            UpdateButton.ToolTip = $"TeamConnect {version} is available (installed: {_updateService.CurrentVersion}). Click to install and restart.";
            UpdateButton.Visibility = Visibility.Visible;
        }
        catch
        {
            // No network / GitHub unreachable: silently retry at the next interval.
        }
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdating || _updateService.AvailableVersion is not { } version) return;

        var connectedSessions = OpenWindows.Sum(window => window._sessions.Count);
        var question = connectedSessions > 0
            ? $"Install TeamConnect {version} now?\n\nTeamConnect will restart and {connectedSessions} open session(s) will be disconnected."
            : $"Install TeamConnect {version} now?\n\nTeamConnect will restart.";
        if (WpfMessageBox.Show(this, question, "Update TeamConnect", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _isUpdating = true;
        _updateCheckTimer.Stop();
        UpdateButton.IsEnabled = false;
        try
        {
            await _updateService.DownloadUpdateAsync(percent =>
                Dispatcher.BeginInvoke(() => UpdateButton.Content = $"Downloading… {percent}%"));
            UpdateButton.Content = "Restarting…";
            _updateService.ApplyOnExitAndRestart();
        }
        catch (Exception ex)
        {
            _isUpdating = false;
            UpdateButton.IsEnabled = true;
            UpdateButton.Content = $"⬆ Update {version}";
            _updateCheckTimer.Start();
            WpfMessageBox.Show(this, $"The update could not be installed:\n{ex.Message}", "Update failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // The updater waits for this process to exit. Close normally so bookmarks and window placement are saved.
        // The user already agreed to disconnect the open sessions.
        _closeWithoutConfirmation = true;
        foreach (var window in OpenWindows.Where(window => window._isDetachedWindow).ToArray())
            window.Close();
        Closed += (_, _) => System.Windows.Application.Current.Shutdown();
        Close();
    }

    private SessionTab AddSession(string title, int port, string protocol = RdpBookmark.RdpProtocol)
    {
        var tab = new SessionTab { Title = title, Port = port, Protocol = RdpBookmark.NormalizeProtocol(protocol), OwnerWindow = this };
        var headerContent = new DockPanel { LastChildFill = false };
        var closeButton = new WpfButton
        {
            Content = "×",
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(5, 0, 0, 0),
            Background = WpfBrushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            ToolTip = "Close tab",
            Tag = tab,
            FontSize = 13
        };
        System.Windows.Automation.AutomationProperties.SetName(closeButton, $"Close {title} session");
        closeButton.Click += (_, _) => tab.OwnerWindow.RemoveSession(tab);
        var indicator = new TextBlock { Text = "●", FontSize = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        indicator.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _sessionIndicators.Add(tab, indicator);
        headerContent.Children.Add(indicator);
        var protocolIcon = new TextBlock
        {
            Text = tab.IsSsh ? ">_" : "\uE7F4",
            FontFamily = new WpfFontFamily(tab.IsSsh ? RdpBookmark.ProtocolTextFont : RdpBookmark.ProtocolIconFont),
            FontSize = tab.IsSsh ? 10 : 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 6, 0),
            ToolTip = tab.IsSsh ? "SSH terminal" : "Remote desktop"
        };
        protocolIcon.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        headerContent.Children.Add(protocolIcon);
        if (!tab.IsSsh)
        {
            var keepAliveIcon = new TextBlock
            {
                Text = KeepAliveGlyph,
                FontFamily = new WpfFontFamily(RdpBookmark.ProtocolIconFont),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 6, 0),
                Visibility = Visibility.Collapsed
            };
            keepAliveIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            tab.KeepAliveIcon = keepAliveIcon;
            headerContent.Children.Add(keepAliveIcon);
        }
        var titleText = new TextBlock { Text = title, MaxWidth = 105, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        titleText.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(System.Windows.Controls.Control.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(DragablzItem), 1)
        });
        headerContent.Children.Add(titleText);
        var dragThumb = new Thumb
        {
            Tag = headerContent,
            Style = (Style)FindResource("SessionTabDragThumbStyle"),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        DragablzItem.SetIsCustomThumb(dragThumb, true);

        // Transparent background keeps the header hit-testable: Dragablz disables the drag thumb on right-click,
        // so without it the click would fall through to the tab border and the context menu would never open.
        var header = new Grid { Background = WpfBrushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(dragThumb);
        Grid.SetColumn(closeButton, 1);
        header.Children.Add(closeButton);

        var tabItem = new TabItem { Header = header, Tag = tab };
        var fullScreenMenuItem = new System.Windows.Controls.MenuItem { Header = "Enter full screen (F11)" };
        var tabContextMenu = new System.Windows.Controls.ContextMenu();
        tabContextMenu.Items.Add(fullScreenMenuItem);
        var keepAliveMenuItem = new System.Windows.Controls.MenuItem
        {
            Header = "Keep session active",
            IsCheckable = true,
            ToolTip = "Sends a short Shift press and a tiny mouse movement to the remote PC once a minute while the session is not used, so the server does not end it as idle.",
            Visibility = tab.IsSsh ? Visibility.Collapsed : Visibility.Visible
        };
        keepAliveMenuItem.Click += (_, _) => tab.OwnerWindow.SetKeepSessionActive(tab, keepAliveMenuItem.IsChecked);
        tabContextMenu.Items.Add(keepAliveMenuItem);
        var typeClipboardMenuItem = new System.Windows.Controls.MenuItem
        {
            Header = "Type clipboard text",
            ToolTip = "Types the text from the clipboard into the remote session as key presses, where its cursor is. Works where pasting does not, e.g. without clipboard sharing, on a lock screen or in a further remote connection.",
            Visibility = tab.IsSsh ? Visibility.Collapsed : Visibility.Visible
        };
        typeClipboardMenuItem.Click += (_, _) => tab.OwnerWindow.TypeClipboardText(tab);
        tabContextMenu.Items.Add(typeClipboardMenuItem);
        header.ContextMenu = tabContextMenu;
        header.ContextMenuOpening += (_, _) =>
        {
            keepAliveMenuItem.IsChecked = tab.KeepSessionActive;
            typeClipboardMenuItem.Header = tab.TypingCancellation is null ? "Type clipboard text" : "Stop typing clipboard text";
            tab.OwnerWindow.SessionsTabs.SelectedItem = tabItem;
            fullScreenMenuItem.Header = ReferenceEquals(tab.OwnerWindow._fullScreenSession, tab)
                ? "Exit full screen (F11 / Esc)"
                : "Enter full screen (F11)";
        };
        fullScreenMenuItem.Click += (_, _) => tab.OwnerWindow.ToggleFullScreen(tab);
        System.Windows.Automation.AutomationProperties.SetName(tabItem, title);
        _sessions.Add(tab);
        _sessionItems.Add(tab, tabItem);
        SessionsTabs.Items.Add(tabItem);
        SessionsTabs.SelectedItem = tabItem;
        UpdateSummary();
        EnsureKeepAliveTimer();
        return tab;
    }

    // Keep session active ---------------------------------------------------------------------------------------
    // A session counts as in use while its tab is selected in the active, not minimized TeamConnect window and this
    // computer had input within the last minute. Otherwise it is nudged once a minute (see RdpActiveXHost.NudgeSession).
    private const string KeepAliveGlyph = ""; // LightningBolt
    private static readonly TimeSpan KeepAliveIdleTime = TimeSpan.FromMinutes(1);
    private static DispatcherTimer? _keepAliveTimer;

    private void EnsureKeepAliveTimer()
    {
        if (_keepAliveTimer is not null) return;
        _keepAliveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        _keepAliveTimer.Tick += (_, _) => KeepSessionsActive();
        _keepAliveTimer.Start();
    }

    private void SetKeepSessionActive(SessionTab tab, bool enabled)
    {
        tab.KeepSessionActive = enabled;
        tab.KeepAliveLastActivity = DateTime.UtcNow;
        if (tab.Content is WindowsFormsHost { Child: RdpActiveXHost rdpHost })
            rdpHost.SetBackgroundInput(enabled);
        UpdateKeepAliveIcon(tab);
        StatusText.Text = enabled
            ? $"{tab.Title}: the session is kept active while you are away (a short Shift press and a tiny mouse movement once a minute)"
            : $"{tab.Title}: keep session active is off";
    }

    private static void UpdateKeepAliveIcon(SessionTab tab)
    {
        if (tab.KeepAliveIcon is not { } icon) return;
        icon.Visibility = tab.KeepSessionActive ? Visibility.Visible : Visibility.Collapsed;
        icon.ToolTip = tab.KeepAliveLastNudge is { } nudged
            ? $"Keeps the session active while you are away\nLast nudge {nudged.ToLocalTime():HH:mm:ss}: {tab.KeepAliveLastNudgeInput} ({tab.KeepAliveNudgeCount} so far)"
            : "Keeps the session active while you are away\nNo nudge yet: the first follows one minute after the session was last used";
    }

    private static void KeepSessionsActive()
    {
        var now = DateTime.UtcNow;
        var localIdle = NativeWindowMethods.GetLocalIdleTime();
        foreach (var window in OpenWindows.ToArray())
        {
            foreach (var tab in window._sessions.ToArray())
            {
                if (!tab.KeepSessionActive || tab.Content is not WindowsFormsHost { Child: RdpActiveXHost rdpHost } || rdpHost.ConnectionState != 1)
                    continue;
                var minimized = window.WindowState == WindowState.Minimized;
                var tabSelected = window.SessionsTabs.SelectedItem is TabItem { Tag: SessionTab selected } && ReferenceEquals(selected, tab);
                var inUse = !minimized && window.IsActive && localIdle < KeepAliveIdleTime && tabSelected;
                if (inUse || now - tab.KeepAliveLastActivity < KeepAliveIdleTime)
                {
                    if (inUse) tab.KeepAliveLastActivity = now;
                    continue;
                }
                tab.KeepAliveLastActivity = now;
                // A tab that is not selected keeps its connection, but its remote desktop window is hidden like a
                // minimized one.
                if (rdpHost.NudgeSession(hidden: minimized || !tabSelected) is not { } sent) continue;
                tab.KeepAliveLastNudge = now;
                tab.KeepAliveLastNudgeInput = sent;
                tab.KeepAliveNudgeCount++;
                UpdateKeepAliveIcon(tab);
                System.Diagnostics.Debug.WriteLine($"Keep-alive: nudged {tab.Title} ({sent})");
            }
        }
    }

    // Type clipboard text --------------------------------------------------------------------------------------
    // Types the clipboard's text into the remote session as key presses, translated with the local keyboard layout
    // (see KeystrokePlanner). Typing stops when the tab is no longer selected, so the keys cannot end up elsewhere.
    private static readonly TimeSpan TypingDelay = TimeSpan.FromMilliseconds(25);
    private const int TypingConfirmLength = 200;

    private async void TypeClipboardText(SessionTab tab)
    {
        if (tab.TypingCancellation is { } running)
        {
            running.Cancel();
            return;
        }
        if (tab.Content is not WindowsFormsHost { Child: RdpActiveXHost rdpHost } || rdpHost.ConnectionState != 1)
        {
            WpfMessageBox.Show(this, "The remote desktop is not connected.", "Type clipboard text", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string text;
        try
        {
            text = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : "";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            text = ""; // Another program holds the clipboard open.
        }
        if (text.Length == 0)
        {
            WpfMessageBox.Show(this, "The clipboard holds no text.", "Type clipboard text", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (text.Length > KeystrokePlanner.MaximumLength)
        {
            WpfMessageBox.Show(this, $"The clipboard text is too long to type ({text.Length:N0} characters; at most {KeystrokePlanner.MaximumLength:N0}).",
                "Type clipboard text", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (Keyboard.IsKeyToggled(Key.CapsLock))
        {
            // The session takes over this computer's Caps Lock state, which would swap upper and lower case.
            WpfMessageBox.Show(this, "Caps Lock is on. Turn it off and try again, otherwise upper and lower case would be swapped.",
                "Type clipboard text", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var layout = KeystrokePlanner.CurrentLayout;
        var plan = KeystrokePlanner.Create(text, layout);
        if (plan.Characters.Count == 0)
        {
            WpfMessageBox.Show(this, $"None of the characters in the clipboard can be typed with {KeystrokePlanner.LayoutDisplayName(layout)}.",
                "Type clipboard text", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var lineBreaks = text.Replace("\r\n", "\n").Count(character => character is '\n' or '\r');
        if (lineBreaks > 0 || plan.Characters.Count > TypingConfirmLength || plan.Unsupported.Length > 0)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(plan.Characters.Count * 0.045));
            var details = new List<string>
            {
                $"{plan.Characters.Count:N0} characters will be typed where the cursor is in {tab.Title}. This takes about {seconds} s while TeamConnect stays in front; to stop, right-click the tab and choose Stop typing."
            };
            if (lineBreaks > 0)
                details.Add($"The text has {lineBreaks:N0} line break{(lineBreaks == 1 ? "" : "s")}, typed as Enter: in a terminal or a form this runs commands or submits.");
            if (plan.Unsupported.Length > 0)
            {
                var shown = plan.Unsupported.EnumerateRunes().Take(12).Select(rune => rune.ToString()).ToList();
                var more = plan.Unsupported.EnumerateRunes().Count() > shown.Count ? " …" : "";
                details.Add($"These characters have no key on {KeystrokePlanner.LayoutDisplayName(layout)} and are left out: {string.Join(" ", shown)}{more}");
            }
            if (!ConfirmConnectionWarning("Type the clipboard text?", string.Join("\n\n", details), "Type clipboard text", "Type text", warning: lineBreaks > 0 || plan.Unsupported.Length > 0))
                return;
        }

        using var cancellation = new CancellationTokenSource();
        tab.TypingCancellation = cancellation;
        var typed = 0;
        string? stopReason = null;
        try
        {
            // Let the menu or dialog close and give the keyboard focus back to the session first.
            await Task.Delay(250);
            FocusSessionContent(tab);
            await Task.Delay(250);
            foreach (var strokes in plan.Characters)
            {
                if (cancellation.IsCancellationRequested)
                    break;
                // The keys are real keyboard input: they must only be sent while the session has the keyboard focus,
                // otherwise they would be typed into whatever program is in front now. A character's keys are sent
                // in groups split after each Shift/AltGr change, with a short pause there: RDP drops a modifier that
                // arrives in the same instant as the key it modifies.
                if (!await TypeCharacterAsync(tab, rdpHost, strokes))
                {
                    stopReason = "the remote desktop no longer had the keyboard focus";
                    break;
                }
                typed++;
                await Task.Delay(TypingDelay);
            }
        }
        finally
        {
            tab.TypingCancellation = null;
        }
        if (typed == plan.Characters.Count)
        {
            tab.OwnerWindow.StatusText.Text = $"{tab.Title}: typed {typed:N0} characters from the clipboard";
            return;
        }
        var stopped = $"Typing stopped after {typed:N0} of {plan.Characters.Count:N0} characters";
        tab.OwnerWindow.StatusText.Text = $"{tab.Title}: {stopped.ToLowerInvariant()}";
        if (stopReason is not null)
            WpfMessageBox.Show(tab.OwnerWindow, $"{stopped}, because {stopReason}. Keep TeamConnect in front while it types.",
                "Type clipboard text", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static readonly TimeSpan ModifierDelay = TimeSpan.FromMilliseconds(20);

    private static async Task<bool> TypeCharacterAsync(SessionTab tab, RdpActiveXHost rdpHost, KeyStroke[] strokes)
    {
        var group = new List<KeyStroke>();
        for (var index = 0; index < strokes.Length; index++)
        {
            group.Add(strokes[index]);
            var last = index == strokes.Length - 1;
            if (!last && !strokes[index].IsModifier && !strokes[index + 1].IsModifier)
                continue;
            if (rdpHost.ConnectionState != 1 || !IsSelectedSession(tab) || !rdpHost.TypeKeyStrokes(group))
            {
                // Never leave a modifier pressed on this computer or in the session.
                var pressed = strokes.Take(index + 1 - group.Count).Where(stroke => stroke.IsModifier && !stroke.KeyUp)
                    .Select(stroke => stroke with { KeyUp = true }).ToList();
                if (pressed.Count > 0) rdpHost.ReleaseKeys(pressed);
                return false;
            }
            group.Clear();
            if (!last && (strokes[index].IsModifier || strokes[index + 1].IsModifier))
                await Task.Delay(ModifierDelay);
        }
        return true;
    }

    // KeePassXC --------------------------------------------------------------------------------------------------
    // Logins come from KeePassXC's browser integration (see KeePassXcClient), looked up by the URL rdp://<computer>.

    private sealed record KeePassXcLookup(KeePassXcEntry? Entry, bool Cancelled);

    private async void KeePassXcButton_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            StatusText.Text = "Enter a computer name first, then get its password from KeePassXC.";
            HostBox.Focus();
            return;
        }
        var lookup = await LookUpKeePassXcLoginAsync(host, offerToContinue: false);
        if (lookup.Entry is not { } entry) return;
        if (entry.UserName.Length > 0) UsernameBox.Text = entry.UserName;
        PasswordBox.Password = entry.Password;
        StatusText.Text = $"User name and password from KeePassXC: {entry.Title}";
        PasswordBox.Focus();
    }

    /// <summary>
    /// Asks KeePassXC for the logins of a computer and lets the user choose when there are several. Problems are shown
    /// to the user; with <paramref name="offerToContinue"/> the user can then connect without KeePassXC (Entry null) or
    /// cancel (Cancelled).
    /// </summary>
    private async Task<KeePassXcLookup> LookUpKeePassXcLoginAsync(string host, bool offerToContinue)
    {
        var url = $"rdp://{host}";
        string problem;
        var previousStatus = StatusText.Text;
        StatusText.Text = "Asking KeePassXC… (confirm in KeePassXC if it asks)";
        try
        {
            await using var client = await KeePassXcClient.ConnectAsync(CancellationToken.None);
            var entries = await client.GetLoginsAsync(url, CancellationToken.None);
            StatusText.Text = previousStatus;
            if (entries.Count == 1)
                return new KeePassXcLookup(entries[0], false);
            if (entries.Count > 1)
                return PickKeePassXcEntry(host, entries) is { } chosen
                    ? new KeePassXcLookup(chosen, false)
                    : new KeePassXcLookup(null, true);
            problem = $"KeePassXC has no entry for {host}. Give the entry the URL {url} (or allow TeamConnect to access it in KeePassXC).";
        }
        catch (KeePassXcException ex)
        {
            problem = ex.Message;
        }
        StatusText.Text = previousStatus;

        if (!offerToContinue)
        {
            WpfMessageBox.Show(this, problem, "KeePassXC", MessageBoxButton.OK, MessageBoxImage.Information);
            return new KeePassXcLookup(null, true);
        }
        return ConfirmConnectionWarning("No password from KeePassXC", $"{problem}\n\nConnect to {host} without it? Windows then signs in with saved credentials if there are any, or asks for them.",
                "KeePassXC", "Connect without", warning: false)
            ? new KeePassXcLookup(null, false)
            : new KeePassXcLookup(null, true);
    }

    /// <summary>Shows the matching KeePassXC entries (title, user name, group) and returns the chosen one, or null.</summary>
    private KeePassXcEntry? PickKeePassXcEntry(string host, IReadOnlyList<KeePassXcEntry> entries)
    {
        var dialog = new Window
        {
            Title = "KeePassXC",
            Owner = this,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new Grid { Margin = new Thickness(22) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock { Text = $"Which login for {host}?", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });

        var list = new System.Windows.Controls.ListBox
        {
            Margin = new Thickness(0, 12, 0, 14),
            MaxHeight = 380,
            Background = (WpfBrush)FindResource("InputFieldBrush"),
            BorderBrush = (WpfBrush)FindResource("InputFieldBorderBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        foreach (var entry in entries.OrderBy(entry => entry.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new StackPanel { Margin = new Thickness(4, 5, 4, 5) };
            item.Children.Add(new TextBlock { Text = entry.Title.Length > 0 ? entry.Title : "(no title)", FontWeight = FontWeights.SemiBold });
            var detail = string.Join(" · ", new[] { entry.UserName, entry.Group }.Where(part => part.Length > 0));
            if (detail.Length > 0)
                item.Children.Add(new TextBlock { Text = detail, Foreground = (WpfBrush)FindResource("MutedBrush"), FontSize = 11, Margin = new Thickness(0, 2, 0, 0) });
            list.Items.Add(new ListBoxItem { Content = item, Tag = entry });
        }
        list.SelectedIndex = 0;
        Grid.SetRow(list, 1);
        layout.Children.Add(list);

        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        var cancel = new WpfButton { Content = "Cancel", MinWidth = 86, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var use = new WpfButton
        {
            Content = "Use this login",
            MinWidth = 130,
            IsDefault = true,
            Background = (WpfBrush)FindResource("AccentBrush"),
            BorderBrush = (WpfBrush)FindResource("AccentBrush"),
            Foreground = WpfBrushes.White
        };
        use.Click += (_, _) => { dialog.DialogResult = list.SelectedItem is not null; dialog.Close(); };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is not null) { dialog.DialogResult = true; dialog.Close(); } };
        buttons.Children.Add(cancel);
        buttons.Children.Add(use);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.Loaded += (_, _) => (list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
        return dialog.ShowDialog() == true && list.SelectedItem is ListBoxItem { Tag: KeePassXcEntry chosen } ? chosen : null;
    }

    private static bool IsSelectedSession(SessionTab tab) =>
        tab.OwnerWindow.SessionsTabs.SelectedItem is TabItem { Tag: SessionTab selected } && ReferenceEquals(selected, tab);

    private void NewSession_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionsTabs.Items.Contains(ConnectionsTab))
        {
            SessionsTabs.AddLocationHint = AddLocationHint.First;
            SessionsTabs.Items.Insert(0, ConnectionsTab);
            SessionsTabs.AddLocationHint = AddLocationHint.Last;
            SessionsTabs.FixedHeaderCount = 1;
        }

        SwitchToManual();
        _fillingConnectForm = true;
        try
        {
            HostBox.Clear();
            UsernameBox.Clear();
            FillManualOptions(new RdpBookmark());
        }
        finally
        {
            _fillingConnectForm = false;
        }
        PasswordBox.Clear();
        UpdateConnectSource();
        StatusText.Text = "Ready · enter a computer or choose a saved connection";
        SessionsTabs.SelectedItem = ConnectionsTab;
        HostBox.Focus();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await ConnectCurrentAsync();

    private async void ConnectInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (ReferenceEquals(sender, HostBox) && e.Key == Key.System && e.SystemKey == Key.Down)
        {
            e.Handled = true;
            await ShowConnectionHistoryAsync();
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectCurrentAsync();
        }
    }

    private async Task ConnectCurrentAsync()
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            StatusText.Text = "Enter a computer name or IP address first.";
            HostBox.Focus();
            return;
        }

        // The form shows either a bookmark (its settings are used) or a manual connection (the options below the form).
        var bookmark = _formBookmark;
        var source = bookmark ?? ReadManualConnection();
        if (source is null) return;
        // Several terminals to the same host are normal; only remote desktops are checked for an open tab.
        var existingTab = source.IsSsh ? null : FindOpenSession(host, source.Port, source.GatewayHost, source.SshJumpHost);
        if (existingTab is not null)
        {
            switch (AskExistingSessionAction(existingTab))
            {
                case ExistingSessionAction.GoToTab:
                    ShowSession(existingTab);
                    return;
                case ExistingSessionAction.Cancel:
                    return;
            }
        }
        if (bookmark is { IsCoordinatorManaged: true } && !await ConfirmCoordinatorConnectionAsync(bookmark))
            return;
        var password = PasswordBox.Password;
        var tab = AddSession(bookmark?.Label ?? host, source.Port, source.Protocol);
        tab.Host = host;
        tab.Username = UsernameBox.Text.Trim();
        tab.GatewayHost = source.GatewayHost;
        tab.GatewayUsageMethod = source.GatewayUsageMethod;
        tab.RedirectClipboard = source.RedirectClipboard;
        tab.KeyboardHookMode = source.KeyboardHookMode;
        tab.KeepSessionActive = source.KeepSessionActive && !source.IsSsh;
        tab.PasswordFromKeePassXc = source.PasswordFromKeePassXc && !source.IsSsh;
        tab.SshJumpHost = source.SshJumpHost;
        tab.Protocol = RdpBookmark.NormalizeProtocol(source.Protocol);
        UpdateKeepAliveIcon(tab);
        await StartSessionAsync(tab, password);
        // Manual connections go into the history (bookmarks are in their tiles already). Never the password.
        if (bookmark is null)
            await RecordConnectionHistoryAsync(source);
    }

    private async Task RecordConnectionHistoryAsync(RdpBookmark connection)
    {
        try
        {
            await _connectionHistoryStore.RecordAsync(ConnectionHistoryEntry.FromConnection(connection, DateTimeOffset.Now));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not save the connection history: {ex.Message}";
        }
    }

    private async void HistoryButton_Click(object sender, RoutedEventArgs e) => await ShowConnectionHistoryAsync();

    /// <summary>The recent manual connections as a menu below the computer field: choosing one puts it into the form.</summary>
    private async Task ShowConnectionHistoryAsync()
    {
        List<ConnectionHistoryEntry> entries;
        try
        {
            entries = await _connectionHistoryStore.LoadAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not read the connection history: {ex.Message}";
            return;
        }

        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = HostBox,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            MinWidth = HostBox.ActualWidth + HistoryButton.ActualWidth + 6
        };
        if (entries.Count == 0)
        {
            menu.Items.Add(new System.Windows.Controls.MenuItem
            {
                Header = "No manual connections yet. They appear here once you connect.",
                IsEnabled = false
            });
        }
        foreach (var entry in entries)
        {
            var title = new TextBlock { Text = entry.Host, FontWeight = FontWeights.SemiBold };
            var details = new List<string> { entry.IsSsh ? "SSH" : "RDP" };
            if (entry.Port != (entry.IsSsh ? 22 : 3389)) details.Add($"port {entry.Port}");
            if (entry.Username.Length > 0) details.Add(entry.Username);
            if (entry.SshJumpHost.Length > 0) details.Add($"via {entry.SshJumpHost}");
            else if (!entry.IsSsh && entry.GatewayHost.Length > 0) details.Add($"gateway {entry.GatewayHost}");
            details.Add(FormatHistoryTime(entry.LastConnectedAt));
            var subtitle = new TextBlock { Text = string.Join(" · ", details), FontSize = 11 };
            subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            var texts = new StackPanel();
            texts.Children.Add(title);
            texts.Children.Add(subtitle);
            var remove = new WpfButton
            {
                Content = "\uE711",
                FontFamily = new WpfFontFamily(RdpBookmark.ProtocolIconFont),
                FontSize = 10,
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(12, 0, 0, 0),
                Background = WpfBrushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Remove from the history"
            };
            remove.SetResourceReference(ForegroundProperty, "MutedBrush");
            System.Windows.Automation.AutomationProperties.SetName(remove, $"Remove {entry.Host} from the history");
            var header = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(remove, Dock.Right);
            header.Children.Add(remove);
            header.Children.Add(texts);
            var item = new System.Windows.Controls.MenuItem { Header = header, Padding = new Thickness(4, 4, 4, 4) };
            item.Click += (_, _) => LoadConnectionIntoForm(entry.ToConnection());
            remove.Click += async (_, args) =>
            {
                args.Handled = true;
                menu.IsOpen = false;
                try
                {
                    await _connectionHistoryStore.RemoveAsync(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText.Text = $"Could not change the connection history: {ex.Message}";
                    return;
                }
                await ShowConnectionHistoryAsync();
            };
            menu.Items.Add(item);
        }
        if (entries.Count > 0)
        {
            menu.Items.Add(new Separator());
            var clear = new System.Windows.Controls.MenuItem { Header = "Clear history" };
            clear.Click += async (_, _) =>
            {
                try
                {
                    await _connectionHistoryStore.ClearAsync();
                    StatusText.Text = "Connection history cleared.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText.Text = $"Could not clear the connection history: {ex.Message}";
                }
            };
            menu.Items.Add(clear);
        }
        menu.IsOpen = true;
    }

    private static string FormatHistoryTime(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today) return $"today {local:HH:mm}";
        if (local.Date == today.AddDays(-1)) return $"yesterday {local:HH:mm}";
        return local.ToString("g", System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>Puts a connection from the history into the form, as a manual connection with its options.</summary>
    private void LoadConnectionIntoForm(RdpBookmark connection)
    {
        SwitchToManual();
        _fillingConnectForm = true;
        try
        {
            HostBox.Text = connection.Host;
            UsernameBox.Text = connection.Username;
            FillManualOptions(connection);
        }
        finally
        {
            _fillingConnectForm = false;
        }
        PasswordBox.Clear();
        // Options other than the defaults are shown, so that it is clear how Connect will connect.
        if (connection.IsSsh || connection.Port != 3389 || connection.HasSshJumpHost || !string.IsNullOrWhiteSpace(connection.GatewayHost) || !connection.RedirectClipboard)
            _manualOptionsOpen = true;
        UpdateConnectSource();
        StatusText.Text = $"From the history · {connection.Host}. Press Enter or Connect.";
        if (connection.IsSsh) ConnectButton.Focus();
        else PasswordBox.Focus();
    }

    /// <summary>
    /// The manual connection the form holds, as a bookmark that is not saved; null (and a message) when an option is not valid.
    /// </summary>
    private RdpBookmark? ReadManualConnection()
    {
        var host = HostBox.Text.Trim();
        var ssh = IsManualSsh();
        if (!int.TryParse(ManualPortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            ShowManualOptionError(ManualPortBox, "Enter a valid port from 1 to 65535 in the connection options.");
            return null;
        }
        var jumpHost = ManualJumpHostBox.Text.Trim();
        if (jumpHost.Length > 0 && SshTunnel.ValidateDestination(jumpHost) is { } jumpHostError)
        {
            ShowManualOptionError(ManualJumpHostBox, $"SSH jump host: {jumpHostError}");
            return null;
        }
        if (ssh && host.Length > 0
            && SshTerminalView.Validate(new SshTerminalOptions(host, port, UsernameBox.Text.Trim(), jumpHost)) is { } sshError)
        {
            ShowManualOptionError(HostBox, sshError);
            return null;
        }
        return new RdpBookmark
        {
            Host = host,
            Username = UsernameBox.Text.Trim(),
            Port = port,
            Protocol = ssh ? RdpBookmark.SshProtocol : RdpBookmark.RdpProtocol,
            SshJumpHost = jumpHost,
            // With an SSH jump host the RD Gateway is not used (see StartSessionAsync); SSH has none.
            GatewayHost = ssh ? "" : ManualGatewayBox.Text.Trim(),
            GatewayUsageMethod = _manualSettings.GatewayUsageMethod,
            RedirectClipboard = ManualClipboardBox.IsChecked == true,
            KeyboardHookMode = _manualSettings.KeyboardHookMode,
            KeepSessionActive = _manualSettings.KeepSessionActive,
            PasswordFromKeePassXc = _manualSettings.PasswordFromKeePassXc,
            Folder = DefaultFolderForNewBookmark()
        };
    }

    private void ShowManualOptionError(UIElement field, string message)
    {
        StatusText.Text = message;
        if (!ReferenceEquals(field, HostBox) && !_manualOptionsOpen)
        {
            _manualOptionsOpen = true;
            UpdateConnectSource();
        }
        field.Focus();
    }

    private bool IsManualSsh() => (ManualProtocolBox.SelectedItem as ComboBoxItem)?.Tag as string == RdpBookmark.SshProtocol;

    /// <summary>The selected own folder, otherwise Favorites: where a new bookmark goes.</summary>
    private string DefaultFolderForNewBookmark() =>
        !string.IsNullOrWhiteSpace(_selectedBookmarkFolder)
        && _selectedBookmarkFolder != AllFolders
        && !_selectedBookmarkFolder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase)
            ? _selectedBookmarkFolder
            : DefaultFolder;

    private static bool IsSameBookmark(RdpBookmark left, RdpBookmark right) =>
        left.Id == right.Id && left.IsCoordinatorManaged == right.IsCoordinatorManaged;

    /// <summary>The bookmark as it is now in the lists (shared desktops are new objects after each coordinator refresh); null when it is gone.</summary>
    private RdpBookmark? FindCurrentBookmark(RdpBookmark bookmark) =>
        (bookmark.IsCoordinatorManaged ? _coordinatorBookmarks : _bookmarks).FirstOrDefault(candidate => candidate.Id == bookmark.Id);

    /// <summary>Shows a bookmark in the connect form: computer, user name and (hidden) the options a manual connection starts from.</summary>
    private void LoadBookmarkIntoForm(RdpBookmark bookmark)
    {
        _fillingConnectForm = true;
        try
        {
            HostBox.Text = bookmark.Host;
            UsernameBox.Text = bookmark.Username;
            FillManualOptions(bookmark);
        }
        finally
        {
            _fillingConnectForm = false;
        }
        _formBookmark = bookmark;
        UpdateConnectSource();
    }

    /// <summary>Puts a bookmark into the form and selects its tile, if the tile is shown.</summary>
    private void ShowBookmarkInForm(RdpBookmark bookmark)
    {
        LoadBookmarkIntoForm(bookmark);
        SetTileSelection(bookmark);
    }

    private void SetTileSelection(RdpBookmark? bookmark)
    {
        _settingTileSelection = true;
        try
        {
            BookmarkTiles.SelectedItem = bookmark;
        }
        finally
        {
            _settingTileSelection = false;
        }
    }

    private void FillManualOptions(RdpBookmark settings)
    {
        var wasFilling = _fillingConnectForm;
        _fillingConnectForm = true;
        try
        {
            ManualProtocolBox.SelectedIndex = settings.IsSsh ? 1 : 0;
            ManualPortBox.Text = settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ManualJumpHostBox.Text = settings.SshJumpHost;
            ManualGatewayBox.Text = settings.GatewayHost;
            ManualClipboardBox.IsChecked = settings.RedirectClipboard;
        }
        finally
        {
            _fillingConnectForm = wasFilling;
        }
        _manualSettings = new RdpBookmark
        {
            GatewayUsageMethod = settings.GatewayUsageMethod,
            KeyboardHookMode = settings.KeyboardHookMode,
            KeepSessionActive = settings.KeepSessionActive,
            PasswordFromKeePassXc = settings.PasswordFromKeePassXc
        };
    }

    /// <summary>The form keeps its values, but no longer stands for a bookmark: its options can then be changed.</summary>
    private void SwitchToManual()
    {
        _formBookmark = null;
        SetTileSelection(null);
        UpdateConnectSource();
    }

    private void HostBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Another computer than the bookmark's: from now on it is a manual connection, and a list refresh cannot
        // put the bookmark back into the form. User name and password may differ from the bookmark's.
        if (!_fillingConnectForm && _formBookmark is not null
            && !string.Equals(HostBox.Text.Trim(), _formBookmark.Host, StringComparison.OrdinalIgnoreCase))
            SwitchToManual();
        else
            UpdateConnectSource();
    }

    private void SwitchToManual_Click(object sender, RoutedEventArgs e)
    {
        SwitchToManual();
        HostBox.Focus();
        HostBox.CaretIndex = HostBox.Text.Length;
    }

    private void ManualOptions_Click(object sender, RoutedEventArgs e)
    {
        _manualOptionsOpen = !_manualOptionsOpen;
        UpdateConnectSource();
    }

    private void ManualProtocolBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Also raised while the window is built, before the other fields exist.
        if (ManualPortBox is null || ManualClipboardBox is null) return;
        if (!_fillingConnectForm && ManualPortBox.Text.Trim() is "" or "22" or "3389")
            ManualPortBox.Text = IsManualSsh() ? "22" : "3389";
        UpdateConnectSource();
    }

    /// <summary>
    /// Shows where the connection of the form comes from: a bookmark (badge in the colours of the selected tile, with
    /// its name and settings) or a manual entry (with its options and "Save as bookmark…"). The Connect button's
    /// tooltip says the same.
    /// </summary>
    private void UpdateConnectSource()
    {
        // Also called while the window is built.
        if (ManualClipboardBox is null || ConnectionSourceBadge is null) return;
        var bookmark = _formBookmark;
        var ssh = bookmark?.IsSsh ?? IsManualSsh();
        var host = HostBox.Text.Trim();
        if (bookmark is not null)
        {
            ConnectionSourceGlyph.Text = "";
            ConnectionSourceTitle.Text = $"Bookmark · {bookmark.Label}";
            ConnectionSourceBadge.SetResourceReference(Border.BackgroundProperty, "TileSelectedBrush");
            ConnectionSourceBadge.SetResourceReference(Border.BorderBrushProperty, "TileSelectedBorderBrush");
            var details = new List<string> { bookmark.ProtocolLabel };
            var defaultPort = bookmark.IsSsh ? 22 : 3389;
            if (bookmark.Port != defaultPort) details.Add($"port {bookmark.Port}");
            if (bookmark.HasSshJumpHost) details.Add($"via {bookmark.SshJumpHost}");
            else if (!bookmark.IsSsh && !string.IsNullOrWhiteSpace(bookmark.GatewayHost)) details.Add($"gateway {bookmark.GatewayHost}");
            details.Add(bookmark.IsCoordinatorManaged ? "shared by the coordinator" : $"in {bookmark.Folder}");
            if (!ReferenceEquals(BookmarkTiles.SelectedItem, bookmark)) details.Add("tile not shown here");
            ConnectionSourceDetail.Text = string.Join(" · ", details);
            ConnectionSourceDetail.ToolTip = "Connect uses the bookmark's settings. Change them with Edit… on its tile, or choose \"Enter manually\" to connect differently.";
            ConnectButton.ToolTip = $"Connect to the bookmark \"{bookmark.Label}\" ({bookmark.Host}) with its settings";
        }
        else
        {
            ConnectionSourceGlyph.Text = "";
            ConnectionSourceTitle.Text = "Manual connection";
            ConnectionSourceBadge.Background = WpfBrushes.Transparent;
            ConnectionSourceBadge.SetResourceReference(Border.BorderBrushProperty, "HoverBorderBrush");
            ConnectionSourceDetail.Text = (ssh ? "SSH terminal" : "Remote desktop")
                + " · not a bookmark · goes into the history";
            ConnectionSourceDetail.ToolTip = "Set the connection type, port, SSH jump host and more under Options; \"Save as bookmark…\" saves it with a name and folder. Recent manual connections are under the clock button next to the computer.";
            ConnectButton.ToolTip = host.Length > 0
                ? $"Connect to {host} with the options of this manual connection"
                : "Enter a computer first";
        }
        ConnectionSourceTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        ConnectionSourceGlyph.SetResourceReference(TextBlock.ForegroundProperty, bookmark is not null ? "TileSelectedBorderBrush" : "MutedBrush");

        var manual = bookmark is null;
        SwitchToManualButton.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        ManualOptionsButton.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        SaveManualButton.Visibility = manual && !_isDetachedWindow ? Visibility.Visible : Visibility.Collapsed;
        SaveManualButton.IsEnabled = host.Length > 0;
        ManualOptionsButton.Content = _manualOptionsOpen ? "Options ▴" : "Options ▾";
        ManualOptionsPanel.Visibility = manual && _manualOptionsOpen ? Visibility.Visible : Visibility.Collapsed;
        var manualSsh = IsManualSsh();
        ManualPortLabel.Text = manualSsh ? "SSH PORT" : "RDP PORT";
        ManualGatewayField.Visibility = manualSsh ? Visibility.Hidden : Visibility.Visible;
        ManualClipboardBox.Visibility = manualSsh ? Visibility.Collapsed : Visibility.Visible;
        UsernameLabel.Text = ssh ? "SSH USER (OPTIONAL)" : "USERNAME (OPTIONAL)";
        // ssh asks for a password in the terminal itself, if it needs one.
        PasswordField.IsEnabled = !ssh;
        PasswordField.ToolTip = ssh ? "Not used for SSH: ssh signs in with your keys or asks in the terminal." : null;
        ToolTipService.SetShowOnDisabled(PasswordField, true);
    }

    private async void SaveManualConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_isDetachedWindow)
        {
            StatusText.Text = "Bookmarks are saved in the main window.";
            return;
        }
        if (HostBox.Text.Trim().Length == 0)
        {
            StatusText.Text = "Enter a computer name or IP address first.";
            HostBox.Focus();
            return;
        }
        if (ReadManualConnection() is not { } template) return;
        // The same connection is a bookmark already: that bookmark is edited instead of saving a second one.
        if (_bookmarks.FirstOrDefault(existing => IsSameConnectionProfile(existing, template)) is { } saved)
        {
            _selectedBookmarkFolder = saved.Folder;
            ShowBookmarkInForm(saved);
            RefreshFolderTree();
            UpdateBookmarkView();
            StatusText.Text = $"This connection is saved already as \"{saved.Label}\" in {saved.Folder}.";
            EditBookmark_Click(SaveManualButton, e);
            return;
        }

        var bookmark = PromptForBookmark(template, fromManualConnection: true);
        if (bookmark is null) return;
        EnsureFolderExists(bookmark.Folder);
        bookmark.Order = _bookmarks.Where(existing => string.Equals(existing.Folder, bookmark.Folder, StringComparison.OrdinalIgnoreCase)).Select(existing => existing.Order).DefaultIfEmpty(-1).Max() + 1;
        _bookmarks.Add(bookmark);
        _selectedBookmarkFolder = bookmark.Folder;
        // From now on the form shows the new bookmark; the password typed in stays.
        LoadBookmarkIntoForm(bookmark);
        RefreshFolderTree();
        UpdateBookmarkView();
        if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
        StatusText.Text = $"Saved bookmark · {bookmark.Label}";
    }

    private async Task StartSessionAsync(SessionTab tab, string password)
    {
        if (tab.IsConnecting) return;
        if (tab.IsSsh)
        {
            StartTerminalSession(tab);
            return;
        }

        // Also on Reconnect: the password is never kept, so it is asked from KeePassXC again.
        if (tab.PasswordFromKeePassXc && string.IsNullOrEmpty(password))
        {
            tab.IsConnecting = true;
            KeePassXcLookup lookup;
            try
            {
                lookup = await tab.OwnerWindow.LookUpKeePassXcLoginAsync(tab.Host, offerToContinue: true);
            }
            finally
            {
                tab.IsConnecting = false;
            }
            if (lookup.Cancelled)
            {
                tab.OwnerWindow.StatusText.Text = $"Connecting to {tab.Host} cancelled.";
                return;
            }
            if (lookup.Entry is { } entry)
            {
                password = entry.Password;
                if (entry.UserName.Length > 0) tab.Username = entry.UserName;
            }
        }

        tab.IsConnecting = true;
        tab.OwnerWindow.UpdateSessionContentMargin();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        var sessionStarted = false;
        var host = tab.Host;
        var port = tab.Port;
        var username = tab.Username;
        var jumpHost = tab.SshJumpHost.Trim();
        // With an SSH jump host, RDP connects to the local end of the tunnel; RD Gateway is not used.
        var gatewayHost = jumpHost.Length > 0 ? "" : tab.GatewayHost;
        var rdpHost = host;
        var rdpPort = port;
        tab.OwnerWindow.SetSessionConnected(tab, false);
        tab.TunnelLease?.Dispose();
        tab.TunnelLease = null;
        if (jumpHost.Length > 0)
        {
            tab.OwnerWindow.SetSessionContent(tab, MakeConnectionPlaceholder("Opening SSH tunnel…", $"Through {jumpHost} to {host}:{port}", "Connecting"));
            tab.OwnerWindow.StatusText.Text = $"Opening SSH tunnel through {jumpHost}…";
            try
            {
                tab.TunnelLease = await OpenSshTunnelAsync(jumpHost, host, port);
            }
            catch (SshTunnelException ex)
            {
                tab.IsConnecting = false;
                var detail = ex.Details.Length > 0 && !ex.Message.Contains(ex.Details, StringComparison.Ordinal) ? $"{ex.Message}\n\n{ex.Details}" : ex.Message;
                tab.OwnerWindow.SetSessionContent(tab, tab.OwnerWindow.MakeConnectionPlaceholder("SSH tunnel failed", detail, "Unavailable", tab));
                tab.OwnerWindow.StatusText.Text = $"SSH tunnel through {jumpHost} failed: {ex.Message}";
                tab.OwnerWindow.UpdateSessionContentMargin();
                tab.OwnerWindow.UpdateSummary();
                return;
            }
            if (tab.TunnelLease is null)
            {
                tab.IsConnecting = false;
                tab.OwnerWindow.SetSessionContent(tab, tab.OwnerWindow.MakeConnectionPlaceholder("Connection cancelled", $"The SSH tunnel through {jumpHost} was not opened.", "Disconnected", tab));
                tab.OwnerWindow.StatusText.Text = "SSH tunnel cancelled.";
                tab.OwnerWindow.UpdateSessionContentMargin();
                tab.OwnerWindow.UpdateSummary();
                return;
            }
            rdpHost = "127.0.0.1";
            rdpPort = tab.TunnelLease.LocalPort;
            if (tab.TunnelLease.Reused)
                tab.OwnerWindow.StatusText.Text = $"Using the open SSH tunnel through {jumpHost}…";
        }
        var endpointHost = string.IsNullOrWhiteSpace(gatewayHost) ? rdpHost : gatewayHost;
        var endpointPort = string.IsNullOrWhiteSpace(gatewayHost) ? rdpPort : 443;
        tab.OwnerWindow.SetSessionContent(tab, MakeConnectionPlaceholder("Checking RDP service…", $"Testing {endpointHost}:{endpointPort}", "Connecting"));
        tab.OwnerWindow.StatusText.Text = string.IsNullOrWhiteSpace(gatewayHost)
            ? $"Checking RDP availability on {endpointHost}:{endpointPort}…"
            : $"Checking RD Gateway availability on {endpointHost}:{endpointPort}…";

        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(endpointHost, endpointPort, timeout.Token);

            var ax = new RdpActiveXHost();
            ax.LoginCompleted += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ax.ResizeRemoteDesktop));
            ax.IsShown = () => tab.OwnerWindow.IsSessionShown(tab);
            ax.ResizeDiagnostics += (_, message) => Dispatcher.BeginInvoke(new Action(() => tab.OwnerWindow.StatusText.Text = message));
            ax.SessionEnded += (_, message) => Dispatcher.BeginInvoke(new Action(() => tab.OwnerWindow.HandleSessionEnded(tab, ax, message)));
            ax.FullScreenShortcutPressed += (_, key) => Dispatcher.BeginInvoke(new Action(() => tab.OwnerWindow.HandleFullScreenShortcut(tab, key)));
            var hostView = new WindowsFormsHost { Child = ax, Background = WpfBrushes.Black, HorizontalAlignment = WpfHorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0) };
            SetSessionContent(tab, hostView);
            hostView.SizeChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => tab.OwnerWindow.ResizeRdpHost(ax, hostView)));
            hostView.Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => tab.OwnerWindow.ResizeRdpHost(ax, hostView)));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            hostView.UpdateLayout();
            tab.OwnerWindow.ResizeRdpHost(ax, hostView);
            ax.PerformLayout();
            tab.OwnerWindow.StatusText.Text = "Starting the Windows Remote Desktop client…";
            // Without a typed password, a credential saved for TERMSRV/<host> can sign in: TeamConnect takes over only
            // its user name; Windows itself supplies the password (TeamConnect cannot read it).
            if (string.IsNullOrEmpty(password) && WindowsCredentialStore.ReadRemoteDesktopUserName(host) is { } savedUserName)
            {
                if (string.IsNullOrEmpty(username)) username = savedUserName;
                tab.OwnerWindow.StatusText.Text = "Found saved Windows credentials for this computer; Windows signs in with them if allowed…";
            }
            tab.Username = username;
            ax.SetBackgroundInput(tab.KeepSessionActive);
            ax.ConnectTo(rdpHost, rdpPort, username, password, Math.Max(640, ax.Width), Math.Max(480, ax.Height), gatewayHost, tab.GatewayUsageMethod, tab.RedirectClipboard, tab.KeyboardHookMode);
            PasswordBox.Clear();

            var watcher = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            var elapsed = 0;
            watcher.Tick += (_, _) =>
            {
                var owner = tab.OwnerWindow;
                elapsed++;
                try
                {
                    if (ax.ConnectionState == 1)
                    {
                        if (!tab.IsConnected)
                        {
                            tab.IsConnecting = false;
                            owner.SetSessionConnected(tab, true);
                            owner.StatusText.Text = $"RDP session connected · {host}";
                        }
                    }
                    else if (ax.ConnectionState == 0 || elapsed >= 45)
                    {
                        watcher.Stop();
                        owner._connectionWatchers.Remove(tab);
                        if (tab.IsConnected)
                            owner.HandleSessionEnded(tab, ax, $"The connection to {host} was lost.");
                        else
                        {
                            tab.IsConnecting = false;
                            owner.CloseSessionContent(tab);
                            owner.SetSessionContent(tab, owner.MakeConnectionPlaceholder("RDP connection failed", elapsed >= 45 ? $"Timed out waiting for RDP authentication · {host}" : $"RDP could not connect · {host}", "Disconnected", tab));
                            owner.StatusText.Text = elapsed >= 45 ? $"Timed out waiting for RDP authentication · {host}" : $"RDP could not connect · {host}";
                        }
                    }
                }
                catch (Exception ex)
                {
                    watcher.Stop();
                    owner._connectionWatchers.Remove(tab);
                    if (tab.IsConnected)
                        owner.HandleSessionEnded(tab, ax, $"The connection to {host} was lost: {ex.Message}");
                    else
                    {
                        tab.IsConnecting = false;
                        owner.CloseSessionContent(tab);
                        owner.SetSessionContent(tab, owner.MakeConnectionPlaceholder("RDP connection failed", $"Could not determine the connection state: {ex.Message}", "Disconnected", tab));
                        owner.StatusText.Text = $"Could not determine RDP connection state · {host}: {ex.Message}";
                    }
                }
            };
            tab.OwnerWindow._connectionWatchers[tab] = watcher;
            watcher.Start();
            sessionStarted = true;
        }
        catch (OperationCanceledException)
        {
            tab.OwnerWindow.CloseSessionContent(tab);
            tab.OwnerWindow.SetSessionContent(tab, tab.OwnerWindow.MakeConnectionPlaceholder("RDP endpoint did not respond", $"Timed out checking {endpointHost}:{endpointPort}. Check network/firewall settings and try again.", "Unavailable", tab));
            tab.OwnerWindow.StatusText.Text = $"Timed out connecting to {endpointHost}:{endpointPort}.";
        }
        catch (Exception ex)
        {
            tab.OwnerWindow.CloseSessionContent(tab);
            tab.OwnerWindow.SetSessionContent(tab, tab.OwnerWindow.MakeConnectionPlaceholder("Could not start RDP", ex.Message, "Connection error", tab));
            tab.OwnerWindow.StatusText.Text = $"RDP connection error · {endpointHost}:{endpointPort} · {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            if (!sessionStarted)
                tab.IsConnecting = false;
            tab.OwnerWindow.UpdateSessionContentMargin();
            tab.OwnerWindow.UpdateSummary();
        }
    }

    /// <summary>
    /// Gets a tunnel through the jump host from the shared pool. A new tunnel also forwards every other bookmarked
    /// target behind the same jump host, so connecting to those later reuses it without another passphrase.
    /// Returns null when the user declines the SSH window.
    /// </summary>
    private Task<SshTunnelLease?> OpenSshTunnelAsync(string jumpHost, string targetHost, int targetPort)
    {
        var otherTargets = _bookmarks
            .Where(bookmark => !bookmark.IsCoordinatorManaged
                && string.Equals(bookmark.SshJumpHost.Trim(), jumpHost, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(bookmark.Host)
                && bookmark.Port is > 0 and <= 65535)
            .Select(bookmark => SshForwardTarget.Create(bookmark.Host, bookmark.Port))
            .ToList();
        return SshTunnelPool.AcquireAsync(jumpHost, SshForwardTarget.Create(targetHost, targetPort), otherTargets, () =>
        {
            var answer = WpfMessageBox.Show(this,
                $"SSH needs your key passphrase or a confirmation of the jump host's identity ({jumpHost}).\n\n" +
                "An SSH window will open: enter the passphrase there promptly (the jump host only waits a limited time), and on the first connection compare and confirm the host key.\n\n" +
                "Keep that window open: it carries the tunnel for all your connections through this jump host. " +
                $"TeamConnect closes it {SshTunnelPool.IdleTimeout.TotalMinutes:0} minutes after the last of these connections has ended.\n\n" +
                "Tip: load your key once into the Windows ssh-agent (ssh-add) to connect without this window.",
                "SSH jump host", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (answer != MessageBoxResult.OK)
                return false;
            StatusText.Text = $"Waiting for the SSH window ({jumpHost})…";
            return true;
        });
    }

    /// <summary>Opens an SSH terminal in the tab (ssh.exe in a pseudo console, shown with xterm.js).</summary>
    private void StartTerminalSession(SessionTab tab)
    {
        var owner = tab.OwnerWindow;
        owner.CloseSessionContent(tab);
        var options = new SshTerminalOptions(tab.Host.Trim(), tab.Port, tab.Username.Trim(), tab.SshJumpHost.Trim());
        if (SshTerminalView.Validate(options) is { } error)
        {
            owner.SetSessionContent(tab, owner.MakeConnectionPlaceholder("Cannot open SSH terminal", error, "Connection error", tab));
            owner.StatusText.Text = error;
            return;
        }
        var terminal = new SshTerminalView(options);
        terminal.Connected += () =>
        {
            tab.OwnerWindow.SetSessionConnected(tab, true);
            tab.OwnerWindow.StatusText.Text = $"SSH terminal · {tab.Host}";
            tab.OwnerWindow.UpdateSummary();
        };
        terminal.Disconnected += exitCode =>
        {
            tab.OwnerWindow.SetSessionConnected(tab, false);
            tab.OwnerWindow.StatusText.Text = $"SSH connection to {tab.Host} closed (exit code {exitCode}). Press Enter in the terminal to reconnect.";
            tab.OwnerWindow.UpdateSummary();
        };
        terminal.FullScreenRequested += () => tab.OwnerWindow.ToggleFullScreen(tab);
        owner.SetSessionContent(tab, terminal);
        owner.StatusText.Text = $"Opening SSH terminal to {tab.Host}…";
        owner.UpdateSessionContentMargin();
        owner.UpdateSummary();
    }

    private async Task ReconnectSessionAsync(SessionTab tab)
    {
        StatusText.Text = $"Reconnecting to {tab.Host}…";
        await StartSessionAsync(tab, "");
    }

    private static bool IsSameConnectionProfile(RdpBookmark left, RdpBookmark right) =>
        string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port
        && string.Equals(left.Username, right.Username, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.GatewayHost, right.GatewayHost, StringComparison.OrdinalIgnoreCase)
        && left.GatewayUsageMethod == right.GatewayUsageMethod
        && left.RedirectClipboard == right.RedirectClipboard
        && left.KeyboardHookMode == right.KeyboardHookMode
        && string.Equals(left.SshJumpHost, right.SshJumpHost, StringComparison.OrdinalIgnoreCase)
        && string.Equals(RdpBookmark.NormalizeProtocol(left.Protocol), RdpBookmark.NormalizeProtocol(right.Protocol), StringComparison.Ordinal);

    private FrameworkElement MakeConnectionPlaceholder(string title, string detail, string status, SessionTab? reconnectTab = null)
    {
        var panel = new StackPanel { HorizontalAlignment = WpfHorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 500 };
        var icon = new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(15) };
        icon.SetResourceReference(Border.BackgroundProperty, "DialogIconBrush");
        var iconText = new TextBlock { Text = status == "Connected" ? "✓" : "▣", FontSize = 24, HorizontalAlignment = WpfHorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        iconText.SetResourceReference(TextBlock.ForegroundProperty, "DialogIconForegroundBrush");
        icon.Child = iconText;
        panel.Children.Add(icon);
        var titleText = new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = WpfHorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(titleText);
        var detailText = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        detailText.SetResourceReference(TextBlock.ForegroundProperty, "DialogDetailBrush");
        panel.Children.Add(detailText);
        if (reconnectTab is not null)
        {
            var reconnectButton = new WpfButton
            {
                Content = "Reconnect",
                Padding = new Thickness(16, 8, 16, 8),
                Margin = new Thickness(0, 16, 0, 0),
                Background = (WpfBrush)FindResource("AccentBrush"),
                BorderBrush = (WpfBrush)FindResource("AccentBrush"),
                FontWeight = FontWeights.SemiBold,
                Tag = reconnectTab
            };
            System.Windows.Automation.AutomationProperties.SetName(reconnectButton, $"Reconnect to {reconnectTab.Host}");
            reconnectButton.Click += async (_, _) => await reconnectTab.OwnerWindow.ReconnectSessionAsync(reconnectTab);
            panel.Children.Add(reconnectButton);
        }
        return panel;
    }

    private void SetSessionConnected(SessionTab tab, bool connected)
    {
        if (!ReferenceEquals(tab.OwnerWindow, this))
        {
            tab.OwnerWindow.SetSessionConnected(tab, connected);
            return;
        }

        tab.IsConnected = connected;
        if (_sessionIndicators.TryGetValue(tab, out var indicator))
            indicator.SetResourceReference(TextBlock.ForegroundProperty, connected ? "StatusAvailableBrush" : "MutedBrush");
        UpdateSummary();
        UpdateSessionContentMargin();
    }

    private void SetSessionContent(SessionTab tab, FrameworkElement content)
    {
        if (!ReferenceEquals(tab.OwnerWindow, this))
        {
            tab.OwnerWindow.SetSessionContent(tab, content);
            return;
        }

        tab.Content = content;
        if (_sessionItems.TryGetValue(tab, out var tabItem))
            tabItem.Content = content;
    }

    private void HandleSessionEnded(SessionTab tab, RdpActiveXHost rdpHost, string message)
    {
        if (tab.Content is not WindowsFormsHost { Child: RdpActiveXHost currentHost } || currentHost != rdpHost)
            return;

        if (ReferenceEquals(_fullScreenSession, tab))
            ExitFullScreen();
        tab.IsConnecting = false;
        CloseSessionContent(tab);
        SetSessionContent(tab, MakeConnectionPlaceholder("Session disconnected", message, "Disconnected", tab));
        StatusText.Text = $"{tab.Title}: {message}";
    }

    private void SessionsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == SessionsTabs)
        {
            UpdateSummary();
            UpdateSessionContentMargin();
            if (SessionsTabs.SelectedItem is TabItem { Tag: SessionTab tab })
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusSessionContent(tab));
            else
                Dispatcher.BeginInvoke(DispatcherPriority.Input, ReclaimKeyboardFromHiddenSessions);
            ResizeShownSession();
        }
    }

    /// <summary>
    /// A remote desktop keeps the Windows keyboard focus in its own input window, also once its tab is hidden: WPF then
    /// shows another element as focused (the search box, for example) while the keys still go to the remote session.
    /// When no session is on screen, the focus is taken back to this window; if no visible element has the WPF focus,
    /// the bookmark search gets it.
    /// </summary>
    private void ReclaimKeyboardFromHiddenSessions()
    {
        if (_fullScreenSession is not null || SessionsTabs.SelectedItem is TabItem { Tag: SessionTab }) return;
        if (!MoveWindowsFocusToWindow()) return;
        if (Keyboard.FocusedElement is not UIElement { IsVisible: true } && ConnectionsTab.IsSelected)
            BookmarkSearch.Focus();
    }

    /// <summary>
    /// When a WPF element of this window gets the keyboard focus, the Windows focus must be on this window too, not in
    /// a hosted window (a remote desktop or terminal) that still had it: WPF does not take it back from its own child
    /// windows by itself.
    /// </summary>
    private void Window_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is HwndHost) return;
        MoveWindowsFocusToWindow();
    }

    /// <summary>Moves the Windows keyboard focus from a child window (a hosted control) to this window; false if it was not in one.</summary>
    private bool MoveWindowsFocusToWindow()
    {
        var window = new WindowInteropHelper(this).Handle;
        var focus = NativeWindowMethods.GetFocus();
        if (window == IntPtr.Zero || focus == IntPtr.Zero || focus == window)
            return false;
        // A session in a tab that is not shown is parked by WPF in a hidden window of its own, so a hidden focus
        // window counts as well as a child of this one.
        if (!NativeWindowMethods.IsChild(window, focus) && NativeWindowMethods.IsWindowVisible(focus))
            return false;
        NativeWindowMethods.SetFocus(window);
        return true;
    }

    /// <summary>A session is on screen while its tab is selected (or it is in full screen) and the window is not minimized.</summary>
    private bool IsSessionShown(SessionTab tab) =>
        WindowState != WindowState.Minimized
        && (ReferenceEquals(_fullScreenSession, tab)
            || SessionsTabs.SelectedItem is TabItem { Tag: SessionTab selected } && ReferenceEquals(selected, tab));

    /// <summary>Background sessions skip resolution changes; the session shown now catches up with its current size.</summary>
    private void ResizeShownSession()
    {
        if (SessionsTabs.SelectedItem is TabItem { Tag: SessionTab { Content: WindowsFormsHost { Child: RdpActiveXHost ax } hostView } })
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ResizeRdpHost(ax, hostView));
    }

    /// <summary>Puts the keyboard focus into the tab's terminal or remote desktop, so typing goes there right away.</summary>
    private static void FocusSessionContent(SessionTab tab)
    {
        switch (tab.Content)
        {
            case SshTerminalView terminal:
                terminal.FocusTerminal();
                break;
            case WindowsFormsHost { Child: RdpActiveXHost ax } host when ax.IsHandleCreated:
                host.Focus();
                ax.Focus();
                break;
        }
    }

    private void SessionsTabs_ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is not null)
        {
            foreach (var tabItem in e.OldItems.OfType<TabItem>())
            {
                if (tabItem.Tag is not SessionTab tab || !ReferenceEquals(tab.OwnerWindow, this))
                    continue;
                if (ReferenceEquals(_fullScreenSession, tab))
                    ExitFullScreen();
                _sessions.Remove(tab);
                _sessionItems.Remove(tab);
            }
        }

        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
        {
            foreach (var tabItem in e.NewItems.OfType<TabItem>())
            {
                if (tabItem.Tag is not SessionTab tab)
                    continue;

                var source = tab.OwnerWindow;
                if (!ReferenceEquals(source, this))
                {
                    source._sessionItems.Remove(tab);
                    source._sessionIndicators.Remove(tab, out var indicator);
                    if (indicator is not null)
                        _sessionIndicators[tab] = indicator;
                    if (source._connectionWatchers.Remove(tab, out var watcher))
                        _connectionWatchers[tab] = watcher;
                    source.UpdateSummary();
                    source.UpdateSessionContentMargin();
                    tab.OwnerWindow = this;
                }

                _sessionItems[tab] = tabItem;
                if (!_sessions.Contains(tab))
                {
                    var tabIndex = SessionsTabs.Items.IndexOf(tabItem);
                    var sessionIndex = tabIndex - (SessionsTabs.Items.Contains(ConnectionsTab) ? 1 : 0);
                    _sessions.Insert(Math.Clamp(sessionIndex, 0, _sessions.Count), tab);
                }
            }
        }

        if (e.Action == NotifyCollectionChangedAction.Move)
            SynchronizeSessionOrder();

        UpdateSummary();
        UpdateSessionContentMargin();
    }

    private void SynchronizeSessionOrder()
    {
        var orderedSessions = SessionsTabs.Items.OfType<TabItem>()
            .Select(item => item.Tag)
            .OfType<SessionTab>()
            .ToArray();
        for (var index = 0; index < orderedSessions.Length; index++)
        {
            var currentIndex = _sessions.IndexOf(orderedSessions[index]);
            if (currentIndex >= 0 && currentIndex != index)
                _sessions.Move(currentIndex, index);
        }
    }

    public INewTabHost<Window> GetNewHost(IInterTabClient interTabClient, object partition, TabablzControl source)
    {
        var window = new MainWindow(true);
        return new NewTabHost<Window>(window, window.SessionsTabs);
    }

    public TabEmptiedResponse TabEmptiedHandler(TabablzControl tabControl, Window window) =>
        window is MainWindow { _isDetachedWindow: true }
            ? TabEmptiedResponse.CloseWindowOrLayoutBranch
            : TabEmptiedResponse.DoNothing;

    private void SessionsTabs_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if (FindTabItem(e.OriginalSource as DependencyObject) is { Tag: SessionTab tab })
        {
            e.Handled = true;
            tab.OwnerWindow.RemoveSession(tab);
        }
    }

    // Dragablz renders a TabItem's header inside a DragablzItem, so the TabItem itself is not a visual ancestor
    // of the clicked element: resolve it via the header's logical parent or the DragablzItem's content.
    private static TabItem? FindTabItem(DependencyObject? source)
    {
        while (source is not null)
        {
            switch (source)
            {
                case TabItem tabItem:
                    return tabItem;
                case DragablzItem { Content: TabItem tabItem }:
                    return tabItem;
                case DragablzItem { DataContext: TabItem tabItem }:
                    return tabItem;
                case FrameworkElement { Parent: TabItem tabItem }:
                    return tabItem;
                case DragablzItem or DragablzItemsControl:
                    return null;
            }
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private void ResizeRdpHost(RdpActiveXHost rdpHost, WindowsFormsHost hostView)
    {
        // A minimized window has no visible size worth sending to the remote session.
        if (WindowState == WindowState.Minimized || hostView.ActualWidth < 1 || hostView.ActualHeight < 1) return;
        var dpi = VisualTreeHelper.GetDpi(hostView);
        var width = Math.Clamp((int)(hostView.ActualWidth * dpi.DpiScaleX), 640, 8192);
        var height = Math.Clamp((int)(hostView.ActualHeight * dpi.DpiScaleY), 480, 8192);
        if (rdpHost.Width != width || rdpHost.Height != height)
            rdpHost.Size = new System.Drawing.Size(width, height);
        rdpHost.PerformLayout();
        rdpHost.ResizeRemoteDesktop();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        // Windows 11 look for the custom title bar: rounded corners and thin border (the shadow comes from the DWM frame).
        NativeWindowMethods.SetRoundedCorners(handle, rounded: true);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F11 && SessionsTabs.SelectedItem is TabItem { Tag: SessionTab tab })
        {
            HandleFullScreenShortcut(tab, Forms.Keys.F11);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _fullScreenSession is not null)
        {
            HandleFullScreenShortcut(_fullScreenSession, Forms.Keys.Escape);
            e.Handled = true;
        }
    }

    private void HandleFullScreenShortcut(SessionTab? tab, Forms.Keys key)
    {
        if (key == Forms.Keys.Escape)
        {
            if (_fullScreenSession is not null)
                ExitFullScreen();
            return;
        }

        if (tab is not null)
            ToggleFullScreen(tab);
    }

    private void ToggleFullScreen(SessionTab tab)
    {
        if (ReferenceEquals(_fullScreenSession, tab))
        {
            ExitFullScreen();
            return;
        }

        if (_fullScreenSession is not null)
            ExitFullScreen();

        if (tab.Content is not WindowsFormsHost { Child: RdpActiveXHost rdpHost })
        {
            StatusText.Text = "Full screen is available when an RDP session is open.";
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (!NativeWindowMethods.TryGetWindowBounds(handle, out var bounds))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());

        var screen = Forms.Screen.FromHandle(handle);
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this)
            ?? throw new InvalidOperationException("The window chrome is not available.");
        _fullScreenRestoreBounds = bounds;
        _fullScreenMonitor = screen.DeviceName;
        _fullScreenWasTopmost = Topmost;
        _fullScreenRestoreResizeMode = ResizeMode;
        _fullScreenRestoreCaptionHeight = chrome.CaptionHeight;
        _fullScreenRestoreTitleRowHeight = MainLayout.RowDefinitions[0].Height;
        _fullScreenRestoreResizeBorder = chrome.ResizeBorderThickness;
        _fullScreenSession = tab;
        rdpHost.SetFullScreen(true);

        try
        {
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            chrome.CaptionHeight = 0;
            chrome.ResizeBorderThickness = new Thickness(0);
            NativeWindowMethods.SetRoundedCorners(handle, rounded: false);
            WindowChromeArea.Visibility = Visibility.Collapsed;
            MainLayout.RowDefinitions[0].Height = new GridLength(0);
            UpdateSessionContentMargin();
            UpdateLayout();
            if (!NativeWindowMethods.SetWindowBounds(handle, screen.Bounds.Left, screen.Bounds.Top, screen.Bounds.Width, screen.Bounds.Height))
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            _fullScreenOverlay = new FullScreenOverlayWindow(this, screen, tab.Title, tab.Host);
            _fullScreenOverlay.MinimizeRequested += (_, _) => WindowState = WindowState.Minimized;
            _fullScreenOverlay.ExitRequested += (_, _) => ExitFullScreen();
            _fullScreenOverlay.ShowOnScreen();
            StatusText.Text = $"Full screen · {tab.Title} · use the top-edge bar to minimize or exit";
        }
        catch
        {
            ExitFullScreen();
            throw;
        }
    }

    private void ExitFullScreen()
    {
        var session = _fullScreenSession;
        if (session is null) return;

        _fullScreenSession = null;
        if (_fullScreenOverlay is { } overlay)
        {
            _fullScreenOverlay = null;
            overlay.Close();
        }
        if (session.Content is WindowsFormsHost { Child: RdpActiveXHost rdpHost })
            rdpHost.SetFullScreen(false);

        WindowChromeArea.Visibility = Visibility.Visible;
        MainLayout.RowDefinitions[0].Height = _fullScreenRestoreTitleRowHeight;
        ResizeMode = _fullScreenRestoreResizeMode;
        Topmost = _fullScreenWasTopmost;
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (chrome is not null)
        {
            chrome.CaptionHeight = _fullScreenRestoreCaptionHeight;
            chrome.ResizeBorderThickness = _fullScreenRestoreResizeBorder;
        }
        NativeWindowMethods.SetRoundedCorners(new WindowInteropHelper(this).Handle, rounded: true);

        WindowState = WindowState.Normal;
        if (_fullScreenRestoreBounds is { } bounds)
        {
            var screens = Forms.Screen.AllScreens;
            if (screens.Length > 0)
            {
                var target = screens.FirstOrDefault(candidate => string.Equals(candidate.DeviceName, _fullScreenMonitor, StringComparison.OrdinalIgnoreCase));
                var fallback = target is null;
                target ??= Forms.Screen.PrimaryScreen ?? screens[0];
                var work = target.WorkingArea;
                var width = Math.Clamp(bounds.Width, Math.Min((int)MinWidth, work.Width), work.Width);
                var height = Math.Clamp(bounds.Height, Math.Min((int)MinHeight, work.Height), work.Height);
                var left = fallback ? work.Left + (work.Width - width) / 2 : Math.Clamp(bounds.Left, work.Left, work.Right - width);
                var top = fallback ? work.Top + (work.Height - height) / 2 : Math.Clamp(bounds.Top, work.Top, work.Bottom - height);
                var handle = new WindowInteropHelper(this).Handle;
                if (!NativeWindowMethods.SetNormalWindowBounds(handle, left, top, width, height))
                    throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                if (bounds.IsMaximized)
                    WindowState = WindowState.Maximized;
            }
        }

        _fullScreenRestoreBounds = null;
        UpdateResizeBorder();
        UpdateSessionContentMargin();
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0084 && WindowState == WindowState.Normal && ResizeMode != ResizeMode.NoResize)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var hitTest = NativeWindowMethods.GetResizeHitTest(
                hwnd,
                lParam,
                (int)Math.Ceiling(8 * dpi.DpiScaleX),
                (int)Math.Ceiling(8 * dpi.DpiScaleY));
            if (hitTest != IntPtr.Zero)
            {
                handled = true;
                return hitTest;
            }
        }

        if (message == 0x0024 && NativeWindowMethods.SetMaximizedBounds(hwnd, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        var source = e.OriginalSource as DependencyObject;
        if (e.ClickCount == 2 && IsTabHeaderSource(source))
        {
            e.Handled = true;
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        if (IsInteractiveTitleSource(source)) return;
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (e.ButtonState == MouseButtonState.Pressed)
        {
            e.Handled = true;
            NativeWindowMethods.ReleaseCapture();
            NativeWindowMethods.SendMessage(new WindowInteropHelper(this).Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
        }
    }

    private bool IsTabHeaderSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase) return false;
            if (ReferenceEquals(source, SessionsTabs)) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private bool IsInteractiveTitleSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or TabItem or DragablzItem)
                return true;
            if (ReferenceEquals(source, SessionsTabs.Parent)) break;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
            _lastNonMinimizedState = WindowState;
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        UpdateResizeBorder();
        if (WindowState != WindowState.Minimized)
            ResizeShownSession();
        if (_fullScreenSession is not null && _fullScreenOverlay is not null)
        {
            if (WindowState == WindowState.Minimized)
                _fullScreenOverlay.HideForOwnerMinimized();
            else
                _fullScreenOverlay.ShowOnScreen();
        }
        UpdateSessionContentMargin();
    }

    private void RestoreWindowPlacement(WindowPlacementSettings? saved)
    {
        if (saved is null || !IsLoaded) return;
        var screens = Forms.Screen.AllScreens;
        if (screens.Length == 0) return;

        var target = screens.FirstOrDefault(screen => string.Equals(screen.DeviceName, saved.MonitorDeviceName, StringComparison.OrdinalIgnoreCase));
        var fallback = target is null;
        target ??= Forms.Screen.PrimaryScreen ?? screens[0];
        var work = target.WorkingArea;
        var minWidth = Math.Min((int)MinWidth, work.Width);
        var minHeight = Math.Min((int)MinHeight, work.Height);
        var width = Math.Clamp(saved.Width, minWidth, work.Width);
        var height = Math.Clamp(saved.Height, minHeight, work.Height);
        var left = fallback ? work.Left + (work.Width - width) / 2 : Math.Clamp(saved.Left, work.Left, work.Right - width);
        var top = fallback ? work.Top + (work.Height - height) / 2 : Math.Clamp(saved.Top, work.Top, work.Bottom - height);

        WindowState = WindowState.Normal;
        var handle = new WindowInteropHelper(this).Handle;
        if (!NativeWindowMethods.SetNormalWindowBounds(handle, left, top, width, height))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        if (saved.IsMaximized)
            WindowState = WindowState.Maximized;
    }

    private void UpdateResizeBorder()
    {
        if (_fullScreenSession is not null) return;
        // A maximized window cannot be resized, but WindowChrome still reports its resize border, so the topmost pixels
        // of the screen were a dead edge instead of the title bar: the window could only be dragged a little lower.
        if (System.Windows.Shell.WindowChrome.GetWindowChrome(this) is { } chrome)
            chrome.ResizeBorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(8);
    }

    private void UpdateSessionContentMargin()
    {
        var hasActiveSession = SessionsTabs.SelectedItem is TabItem { Tag: SessionTab session }
            && (session.IsConnected || session.IsConnecting);
        // Keep the margin of the last visible state while minimized: changing it would resize the remote desktop
        // twice (on minimize and on restore), which makes the RDP session flicker.
        var visibleState = WindowState == WindowState.Minimized ? _lastNonMinimizedState : WindowState;
        SessionContentPresenter.Margin = _fullScreenSession is not null
            ? new Thickness(0)
            : visibleState == WindowState.Normal && hasActiveSession
            ? new Thickness(8, 0, 8, 8)
            : new Thickness(0);
    }

    private void RemoveSession(SessionTab tab)
    {
        if (ReferenceEquals(_fullScreenSession, tab))
            ExitFullScreen();
        CloseSessionContent(tab);
        if (_sessionItems.Remove(tab, out var tabItem))
            SessionsTabs.Items.Remove(tabItem);
        _sessionIndicators.Remove(tab);
        _sessions.Remove(tab);
        if (_sessions.Count == 0)
        {
            if (_isDetachedWindow && !SessionsTabs.Items.Contains(ConnectionsTab))
                Close();
            else if (SessionsTabs.Items.Contains(ConnectionsTab))
                SessionsTabs.SelectedItem = ConnectionsTab;
        }
        UpdateSummary();
    }

    private void CloseSessionContent(SessionTab tab)
    {
        if (!ReferenceEquals(tab.OwnerWindow, this))
        {
            tab.OwnerWindow.CloseSessionContent(tab);
            return;
        }

        if (_connectionWatchers.Remove(tab, out var watcher)) watcher.Stop();
        try
        {
            if (tab.Content is WindowsFormsHost { Child: RdpActiveXHost client })
            {
                client.DisconnectSession();
                client.Dispose();
            }
            if (tab.Content is WindowsFormsHost host) host.Dispose();
            if (tab.Content is SshTerminalView terminal)
                terminal.Dispose();
        }
        catch { /* Best-effort ActiveX teardown during tab close/window shutdown. */ }
        tab.TunnelLease?.Dispose();
        tab.TunnelLease = null;
        tab.Content = null;
        SetSessionConnected(tab, false);
    }

    private void ReportDataLoadFailure(string what, Exception exception)
    {
        StatusText.Text = $"Could not load {what}: {exception.Message}";
        var detail = exception is UnreadableDataFileException unreadable
            ? $"The file could not be read and was copied to:\n{unreadable.BackupPath}\n\nTeamConnect starts without these {what}. Restore the copy (rename it back) or import it after fixing it."
            : exception.Message;
        WpfMessageBox.Show(this, detail, $"Could not load {what}", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void UpdateSummary()
    {
        var connected = _sessions.Count(s => s.IsConnected);
        ConnectionSummary.Text = $"{_sessions.Count} tab{(_sessions.Count == 1 ? "" : "s")} · {connected} connected";
    }

    private async void AddBookmark_Click(object sender, RoutedEventArgs e)
    {
        var bookmark = PromptForBookmark();
        if (bookmark is null) return;
        EnsureFolderExists(bookmark.Folder);
        bookmark.Order = _bookmarks.Where(existing => string.Equals(existing.Folder, bookmark.Folder, StringComparison.OrdinalIgnoreCase)).Select(existing => existing.Order).DefaultIfEmpty(-1).Max() + 1;
        _bookmarks.Add(bookmark);
        _selectedBookmarkFolder = bookmark.Folder;
        RefreshFolderTree();
        UpdateBookmarkView();
        if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
        StatusText.Text = $"Saved bookmark · {bookmark.Label}";
    }

    private async void EditBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (GetBookmarkFromSender(sender) is not { } current) return;
        if (current.IsCoordinatorManaged)
        {
            // The connection itself is managed by the coordinator; the user changes only their own settings.
            if (PromptForBookmark(current, readOnly: true) is not { } edited) return;
            if (!_sharedDesktopSettings.Set(current.Id, GetSharedDesktopSettings(current, edited)))
            {
                StatusText.Text = "Your settings for this shared desktop could not be saved.";
                return;
            }
            // Re-applied from the coordinator's values, which the bookmark keeps as defaults.
            current.Username = current.CoordinatorDefaultUsername;
            current.RedirectClipboard = current.CoordinatorDefaultRedirectClipboard;
            current.KeyboardHookMode = current.CoordinatorDefaultKeyboardHookMode;
            ApplySharedDesktopSettings(current);
            UpdateBookmarkView();
            if (_formBookmark is not null && IsSameBookmark(_formBookmark, current))
                LoadBookmarkIntoForm(current);
            StatusText.Text = current.HasPersonalSettings
                ? $"Saved your settings · {current.Label}"
                : $"Using the shared settings again · {current.Label}";
            return;
        }

        var updated = PromptForBookmark(current);
        if (updated is null) return;
        var folderChanged = !string.Equals(current.Folder, updated.Folder, StringComparison.OrdinalIgnoreCase);
        current.Name = updated.Name;
        current.Host = updated.Host;
        current.Username = updated.Username;
        current.Port = updated.Port;
        current.Folder = updated.Folder;
        if (folderChanged)
            current.Order = _bookmarks.Where(bookmark => !ReferenceEquals(bookmark, current) && string.Equals(bookmark.Folder, current.Folder, StringComparison.OrdinalIgnoreCase)).Select(bookmark => bookmark.Order).DefaultIfEmpty(-1).Max() + 1;
        current.GatewayHost = updated.GatewayHost;
        current.GatewayUsageMethod = updated.GatewayUsageMethod;
        current.RedirectClipboard = updated.RedirectClipboard;
        current.KeyboardHookMode = updated.KeyboardHookMode;
        current.KeepSessionActive = updated.KeepSessionActive;
        current.PasswordFromKeePassXc = updated.PasswordFromKeePassXc;
        current.Tags = updated.Tags;
        current.Description = updated.Description;
        current.SshJumpHost = updated.SshJumpHost;
        current.Protocol = updated.Protocol;
        EnsureFolderExists(current.Folder);
        RefreshFolderTree();
        UpdateBookmarkView();
        if (_formBookmark is not null && IsSameBookmark(_formBookmark, current))
            LoadBookmarkIntoForm(current);
        if (!await SaveBookmarksAsync()) return;
        await SaveFoldersAsync();
    }

    /// <summary>Opens the edit dialog for a copy of an own bookmark; the copy is added only when the dialog is saved.</summary>
    private async void DuplicateBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (GetBookmarkFromSender(sender) is not { IsCoordinatorManaged: false } source) return;
        var template = CloneBookmark(source);
        template.Name = $"{source.Label} (copy)";
        var copy = PromptForBookmark(template, duplicate: true);
        if (copy is null) return;

        EnsureFolderExists(copy.Folder);
        if (string.Equals(copy.Folder, source.Folder, StringComparison.OrdinalIgnoreCase))
        {
            // Right after the original.
            foreach (var bookmark in _bookmarks.Where(bookmark => string.Equals(bookmark.Folder, copy.Folder, StringComparison.OrdinalIgnoreCase) && bookmark.Order > source.Order))
                bookmark.Order++;
            copy.Order = source.Order + 1;
        }
        else
        {
            copy.Order = _bookmarks.Where(bookmark => string.Equals(bookmark.Folder, copy.Folder, StringComparison.OrdinalIgnoreCase)).Select(bookmark => bookmark.Order).DefaultIfEmpty(-1).Max() + 1;
        }
        _bookmarks.Add(copy);
        RefreshFolderTree();
        UpdateBookmarkView();
        BookmarkTiles.SelectedItem = copy;
        if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
        StatusText.Text = $"Duplicated bookmark · {copy.Label}";
    }

    private async void ReservationMessage_Click(object sender, RoutedEventArgs e)
    {
        if (GetBookmarkFromSender(sender) is not { IsCoordinatorManaged: true } bookmark
            || !bookmark.Folder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase))
            return;

        var message = PromptForReservationMessage(bookmark.CoordinatorReservationMessage, bookmark.CoordinatorReservationChangedInfo);
        if (message is null) return;
        var folderId = bookmark.Folder[CoordinatorFolderPrefix.Length..];
        try
        {
            var savedMessage = await _coordinatorClient.UpdateReservationMessageAsync(_coordinatorBaseUrl, folderId, bookmark.Id, message);
            await RefreshCoordinatorCatalogAsync();
            if (_coordinatorBookmarks.Any(current => current.Id == bookmark.Id
                && string.Equals(current.CoordinatorReservationMessage, savedMessage, StringComparison.Ordinal)))
                StatusText.Text = $"Reservation message updated · {bookmark.Label}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusText.Text = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
        {
            StatusText.Text = $"Could not update reservation message: {ex.Message}";
        }
    }

    private async void DeleteBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (GetBookmarkFromSender(sender) is not { IsCoordinatorManaged: false } selected) return;
        if (!ConfirmDeleteBookmark(selected)) return;
        _bookmarks.Remove(selected);
        RefreshFolderTree();
        UpdateBookmarkView();
        await SaveBookmarksAsync();
    }

    private string? PromptForReservationMessage(string currentMessage, string changedInfo)
    {
        var dialog = new Window
        {
            Title = "Reservation message",
            Owner = this,
            Width = 520,
            // Fits the content (with or without the "last changed" line); a manual resize then grows the text box.
            SizeToContent = SizeToContent.Height,
            MinWidth = 440,
            MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        dialog.Resources.Add(typeof(WpfTextBox), FindResource("BookmarkDialogTextBoxStyle"));
        var grid = new Grid { Margin = new Thickness(22) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock { Text = "Reservation message", FontSize = 20, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = "Visible to everyone who can access this folder. Leave it empty to clear the message.", Foreground = (WpfBrush)FindResource("MutedBrush"), FontSize = 12, Margin = new Thickness(0, 5, 0, 14), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(currentMessage) && changedInfo.Length > 0)
            heading.Children.Insert(1, new TextBlock { Text = changedInfo, Foreground = (WpfBrush)FindResource("ReservationHeaderBrush"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap });
        grid.Children.Add(heading);

        var message = new WpfTextBox
        {
            Text = currentMessage,
            MaxLength = 1000,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = WpfVerticalAlignment.Top,
            // The shared dialog text box style has a fixed single-line height; this one fills its row instead.
            Height = double.NaN,
            VerticalAlignment = WpfVerticalAlignment.Stretch,
            MinHeight = 140,
            // Limits only the initial size for long notes; lifted once the dialog is shown (see Loaded below).
            MaxHeight = 260,
            Padding = new Thickness(10)
        };
        Grid.SetRow(message, 1);
        grid.Children.Add(message);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancel = new WpfButton { Content = "Cancel", MinWidth = 96, Height = 38, IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        buttons.Children.Add(cancel);
        if (!string.IsNullOrWhiteSpace(currentMessage))
        {
            var delete = new WpfButton { Content = "Delete message", MinWidth = 124, Height = 38, Margin = new Thickness(0, 0, 8, 0) };
            buttons.Children.Add(delete);
            delete.Click += (_, _) => { message.Clear(); dialog.DialogResult = true; dialog.Close(); };
        }
        var save = new WpfButton { Content = "Save message", MinWidth = 130, Height = 38, Background = (WpfBrush)FindResource("AccentBrush"), BorderBrush = (WpfBrush)FindResource("AccentBrush"), IsDefault = true };
        buttons.Children.Add(save);
        save.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        Grid.SetRow(buttons, 2);
        grid.Children.Add(buttons);
        dialog.Content = grid;
        dialog.Loaded += (_, _) =>
        {
            // Keep the fitted size, then let the text box follow manual resizing.
            dialog.SizeToContent = SizeToContent.Manual;
            message.MaxHeight = double.PositiveInfinity;
            message.Focus();
        };
        return dialog.ShowDialog() == true ? message.Text : null;
    }

    private bool ConfirmDeleteBookmark(RdpBookmark bookmark)
    {
        var dialog = new Window
        {
            Title = "Delete connection?",
            Owner = this,
            Width = 430,
            Height = 205,
            MinWidth = 430,
            MinHeight = 205,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new Grid { Margin = new Thickness(22) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock { Text = $"Delete ‘{bookmark.Label}’?", FontSize = 18, FontWeight = FontWeights.SemiBold });
        var detail = new TextBlock
        {
            Text = $"This removes the saved connection to {bookmark.Host}.",
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 12)
        };
        Grid.SetRow(detail, 1);
        layout.Children.Add(detail);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        var cancel = new WpfButton { Content = "Cancel", MinWidth = 86, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var delete = new WpfButton
        {
            Content = "Delete",
            MinWidth = 86,
            IsDefault = true,
            Background = new SolidColorBrush(WpfColor.FromRgb(157, 56, 67)),
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(187, 76, 86)),
            Foreground = WpfBrushes.White
        };
        delete.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        buttons.Children.Add(cancel);
        buttons.Children.Add(delete);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        return dialog.ShowDialog() == true;
    }

    /// <summary>
    /// Asks the coordinator, which asks the machine's agent, whether the desktop is free right now, and warns when it is
    /// in use, another user is just connecting, or it is reserved. Returns false when the user cancels.
    /// </summary>
    private async Task<bool> ConfirmCoordinatorConnectionAsync(RdpBookmark bookmark)
    {
        if (!bookmark.Folder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase) || _coordinatorBaseUrl.Length == 0)
            return true;
        var folderId = bookmark.Folder[CoordinatorFolderPrefix.Length..];
        var coordinatorUrl = _coordinatorBaseUrl;

        StatusText.Text = $"Checking whether {bookmark.Label} is free…";
        CoordinatorConnectCheckResponse check;
        var verifiedByCoordinator = true;
        try
        {
            check = await _coordinatorClient.CheckConnectAsync(coordinatorUrl, folderId, bookmark.Id);
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusText.Text = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // Coordinator unreachable or an older version without live checks: use the last known catalog state.
            verifiedByCoordinator = false;
            check = new CoordinatorConnectCheckResponse
            {
                Status = bookmark.CoordinatorStatus,
                ConnectedUser = bookmark.CoordinatorConnectedUser,
                ClientName = bookmark.CoordinatorClientName,
                ConnectedSince = bookmark.CoordinatorConnectedSince,
                LastConnectedAt = bookmark.CoordinatorLastConnectedAt,
                IdleSeconds = bookmark.CoordinatorIdleSeconds,
                Sessions = bookmark.CoordinatorSessions,
                MaxSessions = bookmark.CoordinatorMaxSessions,
                HasFreeSession = bookmark.CoordinatorHasFreeSession,
                IsOwnSession = string.Equals(bookmark.CoordinatorConnectedUser, $"{Environment.UserDomainName}\\{Environment.UserName}", StringComparison.OrdinalIgnoreCase)
                    || bookmark.CoordinatorSessions.Any(session => string.Equals(session.User, $"{Environment.UserDomainName}\\{Environment.UserName}", StringComparison.OrdinalIgnoreCase)),
                ReservationMessage = bookmark.CoordinatorReservationMessage,
                ReservationUpdatedBy = bookmark.CoordinatorReservationUpdatedBy,
                ReservationUpdatedAt = bookmark.CoordinatorReservationUpdatedAt
            };
        }

        check.Sessions = ValidSessions(check.Sessions);
        var warnings = new List<string>();
        // A Windows Server allows a further remote session: connecting takes over no one, so there is nothing to warn about.
        var takesOverSession = check.Status == "InUse" && !check.IsOwnSession && !check.HasFreeSession;
        var usage = check.MaxSessions is >= 2 and var limit && check.Sessions.Count > 0
            ? $"{check.Sessions.Count(session => session.Kind == "Rdp")} of {limit} remote sessions in use"
            : "";
        if (takesOverSession && check.Sessions.Count > 1)
        {
            warnings.Add($"• {(usage.Length > 0 ? usage : "In use")}:");
            foreach (var session in check.Sessions)
            {
                var where = session.Kind == "Console" ? " at the console" : session.ClientName.Length > 0 ? $" from {session.ClientName}" : "";
                var details = new List<string>();
                if (session.State == "Disconnected") details.Add("disconnected");
                if (session.IdleSeconds is { } sessionIdle && sessionIdle >= 60)
                    details.Add($"idle {FormatShortDuration(TimeSpan.FromSeconds(sessionIdle))}");
                warnings.Add($"   – {session.User}{where}{(details.Count > 0 ? $" ({string.Join(", ", details)})" : "")}");
            }
        }
        else if (takesOverSession)
        {
            var who = check.ConnectedUser.Length > 0 ? check.ConnectedUser : "another user";
            var from = check.ClientName.Length > 0 ? $" from {check.ClientName}" : "";
            var since = check.ConnectedSince is { } connectedSince ? $" for {FormatShortDuration(DateTimeOffset.UtcNow - connectedSince)}" : "";
            var details = new List<string>();
            // Only worth mentioning when the session was taken over later than it was signed in to.
            if (check.LastConnectedAt is { } lastConnectedAt
                && (check.ConnectedSince is not { } loggedOnAt || lastConnectedAt - loggedOnAt >= TimeSpan.FromMinutes(1)))
                details.Add($"last connected {FormatShortDuration(DateTimeOffset.UtcNow - lastConnectedAt)} ago");
            if (check.IdleSeconds is { } idleSeconds && idleSeconds >= 60)
                details.Add($"idle {FormatShortDuration(TimeSpan.FromSeconds(idleSeconds))}");
            var extra = details.Count > 0 ? $" ({string.Join(", ", details)})" : "";
            warnings.Add($"• In use by {who}{from}{since}{extra}.");
        }
        else if (check.Status == "Reserved")
        {
            warnings.Add("• Marked as reserved.");
        }
        if (check.PendingConnectUser.Length > 0)
        {
            var from = check.PendingConnectClientName.Length > 0 ? $" from {check.PendingConnectClientName}" : "";
            var ago = check.PendingConnectStartedAt is { } startedAt
                ? $" {Math.Max(1, (int)(DateTimeOffset.UtcNow - startedAt).TotalSeconds)} s ago"
                : " just now";
            warnings.Add($"• {check.PendingConnectUser}{from} started connecting{ago}.");
        }
        if (!string.IsNullOrWhiteSpace(check.ReservationMessage))
        {
            var by = (check.ReservationUpdatedBy ?? "").Length > 0 ? $" (by {check.ReservationUpdatedBy})" : "";
            warnings.Add($"• Reservation{by}: {check.ReservationMessage}");
        }

        var verificationNote = !verifiedByCoordinator
            ? "The coordinator could not be reached; this is the last known status."
            : !check.StatusVerified && check.Status != "Offline"
                ? "The live status could not be confirmed by the machine's agent; this is the last known status."
                : "";
        if (warnings.Count == 0)
        {
            StatusText.Text = verificationNote.Length > 0 ? verificationNote
                : check.HasFreeSession && check.Status == "InUse" && !check.IsOwnSession
                    ? $"{bookmark.Label}: {(usage.Length > 0 ? usage : "in use")}, a further session is possible · connecting…"
                    : $"{bookmark.Label} is free · connecting…";
            return true;
        }

        var someoneElseConnected = takesOverSession || check.PendingConnectUser.Length > 0;
        var message = string.Join("\n", warnings)
            + (verificationNote.Length > 0 ? $"\n\n{verificationNote}" : "")
            + (someoneElseConnected ? "\n\nConnecting may disconnect the other user." : "")
            + "\n\nDo you want to connect anyway?";
        if (ConfirmConnectionWarning($"{bookmark.Label} is not free", message))
            return true;

        StatusText.Text = $"Connection to {bookmark.Label} cancelled.";
        if (verifiedByCoordinator)
        {
            try
            {
                await _coordinatorClient.ReleaseConnectIntentAsync(coordinatorUrl, folderId, bookmark.Id);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                // The coordinator forgets the intent after two minutes anyway.
            }
        }
        return false;
    }

    /// <summary>Keeps the plausible sessions from a catalog entry (at most 20, known kinds and states, a user name).</summary>
    private static List<CoordinatorSession> ValidSessions(List<CoordinatorSession>? sessions) =>
        (sessions ?? [])
            .Where(session => session is not null && !string.IsNullOrWhiteSpace(session.User)
                && session.Kind is "Rdp" or "Console" && session.State is "Active" or "Disconnected"
                && session.IdleSeconds is null or (>= 0 and <= 315360000))
            .Select(session => { session.ClientName ??= ""; return session; })
            .Take(20)
            .ToList();

    private static string FormatShortDuration(TimeSpan duration) => duration.TotalDays >= 1
        ? $"{(int)duration.TotalDays}d {duration.Hours}h"
        : duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes}m"
            : $"{Math.Max(1, (int)duration.TotalMinutes)}m";

    private enum ExistingSessionAction { GoToTab, ConnectAgain, Cancel }

    /// <summary>
    /// Finds a tab in any TeamConnect window that targets the same endpoint: host, port, SSH jump host and
    /// (without a jump host) RD Gateway. The user name is deliberately not compared. Connected tabs come first.
    /// </summary>
    private static SessionTab? FindOpenSession(string host, int port, string gatewayHost, string sshJumpHost)
    {
        static string Normalize(string? value) => (value ?? "").Trim();
        var jumpHost = Normalize(sshJumpHost);
        var gateway = jumpHost.Length > 0 ? "" : Normalize(gatewayHost);
        return OpenWindows
            .SelectMany(window => window._sessions)
            .Where(tab => !tab.IsSsh
                && string.Equals(Normalize(tab.Host), host, StringComparison.OrdinalIgnoreCase)
                && tab.Port == port
                && string.Equals(Normalize(tab.SshJumpHost), jumpHost, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Normalize(tab.SshJumpHost).Length > 0 ? "" : Normalize(tab.GatewayHost), gateway, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(tab => tab.IsConnected)
            .ThenByDescending(tab => tab.IsConnecting)
            .FirstOrDefault();
    }

    private static void ShowSession(SessionTab tab)
    {
        var window = tab.OwnerWindow;
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = window._lastNonMinimizedState;
        window.Activate();
        if (window._sessionItems.TryGetValue(tab, out var tabItem))
            window.SessionsTabs.SelectedItem = tabItem;
        window.StatusText.Text = $"Switched to the open connection · {tab.Title}";
    }

    private ExistingSessionAction AskExistingSessionAction(SessionTab existing)
    {
        var state = existing.IsConnected ? "is connected" : existing.IsConnecting ? "is connecting" : "is open but not connected";
        var user = string.IsNullOrWhiteSpace(existing.Username) ? "" : $" as {existing.Username}";
        var where = ReferenceEquals(existing.OwnerWindow, this) ? "" : " in another TeamConnect window";
        var dialog = new Window
        {
            Title = "Connection already open",
            Owner = this,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            MinWidth = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new StackPanel { Margin = new Thickness(22) };
        layout.Children.Add(new TextBlock { Text = $"{existing.Title} is already open", TextWrapping = TextWrapping.Wrap, FontSize = 18, FontWeight = FontWeights.SemiBold });
        layout.Children.Add(new TextBlock
        {
            Text = $"A tab for {existing.Host}:{existing.Port}{user} {state}{where}.\n\n" +
                "Go to that tab, or open another connection in a new tab? A second connection with the same user usually takes over the session from the first tab.",
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 14)
        });
        var result = ExistingSessionAction.Cancel;
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        var cancel = new WpfButton { Content = "Cancel", MinWidth = 86, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var connectAgain = new WpfButton { Content = "Connect again", MinWidth = 120, Margin = new Thickness(0, 0, 8, 0) };
        var goToTab = new WpfButton { Content = "Go to tab", MinWidth = 110, IsDefault = true };
        goToTab.SetResourceReference(BackgroundProperty, "AccentBrush");
        goToTab.Foreground = WpfBrushes.White;
        goToTab.BorderThickness = new Thickness(0);
        connectAgain.Click += (_, _) => { result = ExistingSessionAction.ConnectAgain; dialog.Close(); };
        goToTab.Click += (_, _) => { result = ExistingSessionAction.GoToTab; dialog.Close(); };
        buttons.Children.Add(cancel);
        buttons.Children.Add(connectAgain);
        buttons.Children.Add(goToTab);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.Loaded += (_, _) => goToTab.Focus();
        dialog.ShowDialog();
        return result;
    }

    private bool ConfirmConnectionWarning(string title, string message, string windowTitle = "Connection notice", string confirmText = "Connect anyway", bool warning = true)
    {
        var dialog = new Window
        {
            Title = windowTitle,
            Owner = this,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            MinWidth = 440,
            MaxHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new Grid { Margin = new Thickness(22) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontSize = 18, FontWeight = FontWeights.SemiBold });
        var detail = new TextBlock
        {
            Text = message,
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 12)
        };
        Grid.SetRow(detail, 1);
        layout.Children.Add(detail);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        var cancel = new WpfButton { Content = "Cancel", MinWidth = 86, Margin = new Thickness(0, 0, 8, 0), IsCancel = true, IsDefault = true };
        var connect = new WpfButton
        {
            Content = confirmText,
            MinWidth = 130,
            Background = warning ? new SolidColorBrush(WpfColor.FromRgb(157, 56, 67)) : (WpfBrush)FindResource("AccentBrush"),
            BorderBrush = warning ? new SolidColorBrush(WpfColor.FromRgb(187, 76, 86)) : (WpfBrush)FindResource("AccentBrush"),
            Foreground = WpfBrushes.White
        };
        connect.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        buttons.Children.Add(cancel);
        buttons.Children.Add(connect);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        return dialog.ShowDialog() == true;
    }

    private RdpBookmark? PromptForBookmark(RdpBookmark? existing = null, bool readOnly = false, bool duplicate = false, bool fromManualConnection = false)
    {
        // A manual connection is saved as a new bookmark: the dialog starts from its values.
        var workArea = SystemParameters.WorkArea;
        var dialogHeight = Math.Min(860, Math.Floor(workArea.Height * 0.8));
        var dialog = new Window
        {
            Title = existing is null ? "Add bookmark" : fromManualConnection ? "Save as bookmark" : readOnly ? "Shared connection settings" : duplicate ? "Duplicate bookmark" : "Edit bookmark",
            Owner = this,
            Width = 560,
            Height = dialogHeight,
            MinWidth = 500,
            MinHeight = Math.Min(600, dialogHeight),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };

        dialog.Resources.Add(typeof(WpfTextBox), FindResource("BookmarkDialogTextBoxStyle"));
        dialog.Resources.Add(typeof(WpfComboBox), FindResource("BookmarkDialogComboBoxStyle"));
        dialog.Resources.Add(typeof(WpfCheckBox), FindResource("BookmarkDialogCheckBoxStyle"));

        var grid = new Grid { Margin = new Thickness(24) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        heading.Children.Add(new TextBlock { Text = existing is null ? "Add a connection" : fromManualConnection ? "Save connection as bookmark" : readOnly ? "Shared connection settings" : duplicate ? "Duplicate connection" : "Edit connection", FontSize = 21, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = readOnly ? "Managed by the coordinator. You can change the user name and the options below for yourself." : "Connection details and remote desktop options", TextWrapping = TextWrapping.Wrap, Foreground = (WpfBrush)FindResource("MutedBrush"), FontSize = 12, Margin = new Thickness(0, 4, 0, 0) });
        grid.Children.Add(heading);

        var fields = new StackPanel();
        var scrollViewer = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 18, 0, 12) };
        Grid.SetRow(scrollViewer, 1);
        grid.Children.Add(scrollViewer);

        var name = new WpfTextBox { Text = existing?.Name ?? "", IsReadOnly = readOnly };
        var host = new WpfTextBox { Text = existing?.Host ?? HostBox.Text, IsReadOnly = readOnly };
        // For a shared desktop (readOnly), the connection is the coordinator's, but the user name, clipboard (off only),
        // keyboard, keep-active and KeePassXC settings are the user's own.
        var username = new WpfTextBox { Text = existing?.Username ?? UsernameBox.Text };
        var port = new WpfTextBox { Text = (existing?.Port ?? 3389).ToString(), IsReadOnly = readOnly };
        var defaultFolder = DefaultFolderForNewBookmark();
        var folder = new WpfComboBox
        {
            IsEditable = true,
            IsEnabled = !readOnly,
            Text = readOnly ? existing?.CoordinatorFolderName ?? existing?.Folder ?? defaultFolder : existing?.Folder ?? defaultFolder,
            ItemsSource = _folders
        };
        var tags = new WpfTextBox
        {
            Text = string.Join(", ", existing?.Tags ?? []),
            IsReadOnly = readOnly,
            ToolTip = $"Separate tags with commas, e.g. \"build, windows 11, gpu\". Up to {RdpBookmark.MaximumTagCount} tags."
        };
        var description = new WpfTextBox
        {
            Text = (existing?.Description ?? "").Replace("\n", Environment.NewLine),
            IsReadOnly = readOnly,
            MaxLength = RdpBookmark.MaximumDescriptionLength,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = WpfVerticalAlignment.Top,
            // The shared dialog text box style has a fixed single-line height.
            Height = double.NaN,
            MinHeight = 76,
            MaxHeight = 180,
            Padding = new Thickness(8, 6, 8, 6),
            ToolTip = "Optional notes about this computer, e.g. what it is used for or whom to ask. Shown behind the (i) icon on the tile."
        };
        var sshJumpHost = new WpfTextBox
        {
            Text = existing?.SshJumpHost ?? "",
            IsReadOnly = readOnly,
            ToolTip = "Optional. An ssh destination: a host alias from your ~/.ssh/config, user@host or ssh://user@host:port.\n" +
                "TeamConnect opens an SSH tunnel through it to \"Computer / host\" and the RDP port (use the address as seen from the jump host).\n" +
                "The RD Gateway is not used for such connections."
        };
        var gateway = new WpfTextBox { Text = existing?.GatewayHost ?? "", IsReadOnly = readOnly };
        var gatewayUsage = new WpfComboBox { IsEnabled = !readOnly };
        gatewayUsage.Items.Add(new ComboBoxItem { Content = "Use if direct connection fails", Tag = 1 });
        gatewayUsage.Items.Add(new ComboBoxItem { Content = "Always use gateway", Tag = 2 });
        gatewayUsage.Items.Add(new ComboBoxItem { Content = "Detect automatically", Tag = 3 });
        gatewayUsage.SelectedIndex = Math.Clamp((existing?.GatewayUsageMethod ?? 2) - 1, 0, 2);
        var clipboard = new WpfCheckBox
        {
            Content = "Share clipboard with the remote PC",
            IsChecked = existing?.RedirectClipboard ?? true,
            // On a shared desktop the user may turn the clipboard off, but not on when the coordinator turned it off.
            IsEnabled = !readOnly || existing?.CoordinatorDefaultRedirectClipboard == true,
            ToolTip = readOnly && existing?.CoordinatorDefaultRedirectClipboard == false ? "Turned off by the coordinator for this desktop." : null,
            Margin = new Thickness(0, 0, 0, 12)
        };
        ToolTipService.SetShowOnDisabled(clipboard, true);
        var keepActive = new WpfCheckBox
        {
            Content = "Keep the session active while I'm away",
            ToolTip = "Sends a short Shift press and a tiny mouse movement to the remote PC once a minute while the session is not used, so the server does not end it as idle. Can also be switched per tab (right-click the tab)."
                + (readOnly ? "\nOn a shared desktop, others then do not see that the session is idle." : ""),
            IsChecked = existing?.KeepSessionActive ?? false,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var passwordFromKeePassXc = new WpfCheckBox
        {
            Content = "Get the password from KeePassXC",
            ToolTip = "When connecting, TeamConnect asks KeePassXC for the entries whose URL is rdp://<computer> and uses the user name and password of the one you choose. KeePassXC must be running with browser integration on.",
            IsChecked = existing?.PasswordFromKeePassXc ?? false,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var keyboardMode = new WpfComboBox();
        keyboardMode.Items.Add(new ComboBoxItem { Content = "On this computer", Tag = 0 });
        keyboardMode.Items.Add(new ComboBoxItem { Content = "On the remote computer", Tag = 1 });
        keyboardMode.Items.Add(new ComboBoxItem { Content = "Only when using full screen", Tag = 2 });
        keyboardMode.SelectedIndex = Math.Clamp(existing?.KeyboardHookMode ?? 1, 0, 2);

        var protocol = new WpfComboBox { IsEnabled = !readOnly && existing is not { IsCoordinatorManaged: true } };
        protocol.Items.Add(new ComboBoxItem { Content = "Remote desktop (RDP)", Tag = RdpBookmark.RdpProtocol });
        protocol.Items.Add(new ComboBoxItem { Content = "SSH terminal", Tag = RdpBookmark.SshProtocol });
        protocol.SelectedIndex = existing?.IsSsh == true ? 1 : 0;
        bool IsSshSelected() => (protocol.SelectedItem as ComboBoxItem)?.Tag as string == RdpBookmark.SshProtocol;

        AddField(fields, "Connection type", protocol);
        AddField(fields, "Display name (optional)", name);
        var hostPortRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        hostPortRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hostPortRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        var hostField = CreateBookmarkField("Computer / host", host);
        var portField = CreateBookmarkField("RDP port", port);
        portField.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(portField, 1);
        hostPortRow.Children.Add(hostField);
        hostPortRow.Children.Add(portField);
        fields.Children.Add(hostPortRow);
        var usernameField = CreateBookmarkField(readOnly ? "Your Windows username" : "Windows username", username);
        fields.Children.Add(usernameField);
        AddField(fields, "Folder", folder);
        AddField(fields, readOnly ? "Tags" : "Tags (comma-separated, optional)", tags);
        AddField(fields, readOnly ? "Description" : "Description (optional)", description);
        var jumpHostField = CreateBookmarkField("SSH jump host (optional, e.g. a host alias from your SSH config)", sshJumpHost);
        fields.Children.Add(jumpHostField);
        var rdpOnlyFields = new StackPanel();
        AddField(rdpOnlyFields, "RD Gateway (leave blank to disable)", gateway);
        AddField(rdpOnlyFields, "RD Gateway usage", gatewayUsage);
        rdpOnlyFields.Children.Add(clipboard);
        rdpOnlyFields.Children.Add(keepActive);
        rdpOnlyFields.Children.Add(passwordFromKeePassXc);
        AddField(rdpOnlyFields, "Windows key and keyboard shortcuts", keyboardMode);
        fields.Children.Add(rdpOnlyFields);

        void ApplyProtocol()
        {
            var ssh = IsSshSelected();
            ((TextBlock)portField.Children[0]).Text = ssh ? "SSH port" : "RDP port";
            ((TextBlock)usernameField.Children[0]).Text = ssh ? "SSH user (optional, otherwise from your SSH config)" : readOnly ? "Your Windows username" : "Windows username";
            ((TextBlock)jumpHostField.Children[0]).Text = ssh
                ? "SSH jump host (optional, ProxyJump; e.g. a host alias from your SSH config)"
                : "SSH jump host (optional, e.g. a host alias from your SSH config)";
            sshJumpHost.ToolTip = ssh
                ? "Optional. ssh connects through this jump host (ssh -J). A host alias from your ~/.ssh/config, user@host or ssh://user@host:port."
                : "Optional. An ssh destination: a host alias from your ~/.ssh/config, user@host or ssh://user@host:port.\n" +
                    "TeamConnect opens an SSH tunnel through it to \"Computer / host\" and the RDP port (use the address as seen from the jump host).\n" +
                    "The RD Gateway is not used for such connections.";
            rdpOnlyFields.Visibility = ssh ? Visibility.Collapsed : Visibility.Visible;
            if (!readOnly && (port.Text.Trim() is "" or "22" or "3389"))
                port.Text = ssh ? "22" : "3389";
        }
        protocol.SelectionChanged += (_, _) => ApplyProtocol();
        ApplyProtocol();

        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        var close = new WpfButton { Content = "Cancel", MinWidth = 96, Height = 38, IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        if (readOnly && existing is not null)
        {
            // Fills in the coordinator's values; saving then removes the user's own settings.
            var reset = new WpfButton { Content = "Use shared settings", MinWidth = 150, Height = 38, Margin = new Thickness(0, 0, 8, 0), ToolTip = "Replace your own settings with the coordinator's. Takes effect when you save." };
            reset.Click += (_, _) =>
            {
                username.Text = existing.CoordinatorDefaultUsername;
                clipboard.IsChecked = existing.CoordinatorDefaultRedirectClipboard;
                keyboardMode.SelectedIndex = Math.Clamp(existing.CoordinatorDefaultKeyboardHookMode, 0, 2);
                keepActive.IsChecked = false;
                passwordFromKeePassXc.IsChecked = false;
            };
            buttons.Children.Add(reset);
        }
        buttons.Children.Add(close);
        var save = new WpfButton { Content = readOnly ? "Save my settings" : duplicate ? "Save copy" : "Save bookmark", MinWidth = 130, Height = 38, Background = (WpfBrush)FindResource("AccentBrush"), BorderBrush = (WpfBrush)FindResource("AccentBrush"), IsDefault = true };
        buttons.Children.Add(save);
        save.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        Grid.SetRow(buttons, 2);
        grid.Children.Add(buttons);
        dialog.Content = grid;
        dialog.Loaded += (_, _) => { if (readOnly) username.Focus(); else name.Focus(); };
        if (readOnly)
        {
            if (dialog.ShowDialog() != true) return null;
            // Only the settings a user may change for a shared desktop.
            return new RdpBookmark
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                Username = username.Text.Trim(),
                RedirectClipboard = clipboard.IsChecked == true,
                KeyboardHookMode = (keyboardMode.SelectedItem as ComboBoxItem)?.Tag is int sharedMode ? sharedMode : 1,
                KeepSessionActive = keepActive.IsChecked == true,
                PasswordFromKeePassXc = passwordFromKeePassXc.IsChecked == true
            };
        }
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(host.Text)) return null;
        if (!int.TryParse(port.Text, out var portNumber) || portNumber is < 1 or > 65535)
        {
            WpfMessageBox.Show(this, "Enter a valid TCP port from 1 to 65535.", "Invalid port", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        var jumpHostText = sshJumpHost.Text.Trim();
        if (jumpHostText.Length > 0 && SshTunnel.ValidateDestination(jumpHostText) is { } jumpHostError)
        {
            WpfMessageBox.Show(this, jumpHostError, "Invalid SSH jump host", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        var selectedProtocol = IsSshSelected() ? RdpBookmark.SshProtocol : RdpBookmark.RdpProtocol;
        if (selectedProtocol == RdpBookmark.SshProtocol
            && SshTerminalView.Validate(new SshTerminalOptions(host.Text.Trim(), portNumber, username.Text.Trim(), jumpHostText)) is { } sshError)
        {
            WpfMessageBox.Show(this, sshError, "Invalid SSH connection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        var folderName = string.IsNullOrWhiteSpace(folder.Text) ? "Favorites" : folder.Text.Trim();
        var selectedGatewayUsage = (gatewayUsage.SelectedItem as ComboBoxItem)?.Tag is int usageMethod ? usageMethod : 2;
        var selectedKeyboardMode = (keyboardMode.SelectedItem as ComboBoxItem)?.Tag is int mode ? mode : 1;
        return new RdpBookmark
        {
            Id = existing is not null && !fromManualConnection ? existing.Id : Guid.NewGuid(),
            Name = name.Text.Trim(),
            Host = host.Text.Trim(),
            Username = username.Text.Trim(),
            Port = portNumber,
            Folder = folderName,
            GatewayHost = gateway.Text.Trim(),
            GatewayUsageMethod = selectedGatewayUsage,
            RedirectClipboard = clipboard.IsChecked == true,
            KeyboardHookMode = selectedKeyboardMode,
            KeepSessionActive = keepActive.IsChecked == true,
            PasswordFromKeePassXc = passwordFromKeePassXc.IsChecked == true,
            Tags = RdpBookmark.ParseTags(tags.Text),
            Description = RdpBookmark.NormalizeDescription(description.Text),
            SshJumpHost = jumpHostText,
            Protocol = selectedProtocol
        };
    }

    /// <summary>
    /// Takes the coordinator's values of a freshly loaded shared desktop as its defaults and applies the user's own settings.
    /// The clipboard can only be turned off: a user cannot share it when the coordinator does not.
    /// </summary>
    private void ApplySharedDesktopSettings(RdpBookmark bookmark)
    {
        bookmark.CoordinatorDefaultUsername = bookmark.Username;
        bookmark.CoordinatorDefaultRedirectClipboard = bookmark.RedirectClipboard;
        bookmark.CoordinatorDefaultKeyboardHookMode = bookmark.KeyboardHookMode;
        var own = _sharedDesktopSettings.Get(bookmark.Id);
        bookmark.Username = own?.Username ?? bookmark.CoordinatorDefaultUsername;
        bookmark.RedirectClipboard = bookmark.CoordinatorDefaultRedirectClipboard && own?.RedirectClipboard != false;
        bookmark.KeyboardHookMode = own?.KeyboardHookMode is int mode ? Math.Clamp(mode, 0, 2) : bookmark.CoordinatorDefaultKeyboardHookMode;
        bookmark.KeepSessionActive = own?.KeepSessionActive == true;
        bookmark.PasswordFromKeePassXc = own?.PasswordFromKeePassXc == true;
        bookmark.HasPersonalSettings = own is { IsEmpty: false };
    }

    /// <summary>Only what differs from the coordinator's values is kept, so later changes by the administrator still apply.</summary>
    private static SharedDesktopSettings GetSharedDesktopSettings(RdpBookmark shared, RdpBookmark edited) => new()
    {
        Username = string.Equals(edited.Username, shared.CoordinatorDefaultUsername, StringComparison.Ordinal) ? null : edited.Username,
        RedirectClipboard = shared.CoordinatorDefaultRedirectClipboard && !edited.RedirectClipboard ? false : null,
        KeyboardHookMode = edited.KeyboardHookMode == shared.CoordinatorDefaultKeyboardHookMode ? null : edited.KeyboardHookMode,
        KeepSessionActive = edited.KeepSessionActive ? true : null,
        PasswordFromKeePassXc = edited.PasswordFromKeePassXc ? true : null
    };

    private void AddField(System.Windows.Controls.Panel fields, string label, System.Windows.Controls.Control control) =>
        fields.Children.Add(CreateBookmarkField(label, control));

    private StackPanel CreateBookmarkField(string label, System.Windows.Controls.Control control)
    {
        var field = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        field.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 0, 0, 5)
        });
        control.Margin = new Thickness(0);
        field.Children.Add(control);
        return field;
    }

    private async void CoordinatorSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Title = "Connect to coordinator",
            Owner = this,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MinWidth = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new Grid { Margin = new Thickness(24) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock { Text = "Shared connection catalog", FontSize = 20, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = "Sign-in uses your current Windows account. The coordinator controls which AD-managed folders you can see.", Foreground = (WpfBrush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
        layout.Children.Add(heading);
        var url = new WpfTextBox { Text = _coordinatorBaseUrl, Height = 40, VerticalContentAlignment = VerticalAlignment.Center };
        var urlField = CreateBookmarkField("Coordinator HTTPS URL", url);
        urlField.Margin = new Thickness(0, 18, 0, 0);
        Grid.SetRow(urlField, 1);
        layout.Children.Add(urlField);
        // The result of the test request made when Connect is clicked.
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 0, 0), Visibility = Visibility.Collapsed };
        Grid.SetRow(result, 2);
        layout.Children.Add(result);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        buttons.Children.Add(new WpfButton { Content = "Cancel", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), IsCancel = true });
        var save = new WpfButton { Content = "Connect", MinWidth = 100, Background = (WpfBrush)FindResource("AccentBrush"), BorderBrush = (WpfBrush)FindResource("AccentBrush"), IsDefault = true };
        buttons.Children.Add(save);
        Grid.SetRow(buttons, 3);
        layout.Children.Add(buttons);

        // Connect first tries the address and shows what went wrong; a second click saves it anyway (for a Coordinator
        // that is not reachable from here right now). Changing the address starts over.
        var failedUrl = (string?)null;
        url.TextChanged += (_, _) =>
        {
            failedUrl = null;
            save.Content = "Connect";
            result.Visibility = Visibility.Collapsed;
        };
        save.Click += async (_, _) =>
        {
            var candidate = CoordinatorClient.NormalizeBaseUrl(url.Text);
            if (candidate.Length == 0 || candidate == failedUrl)
            {
                dialog.DialogResult = true;
                return;
            }
            save.IsEnabled = false;
            url.IsEnabled = false;
            result.Foreground = (WpfBrush)FindResource("MutedBrush");
            result.Text = $"Checking {candidate} …";
            result.Visibility = Visibility.Visible;
            var problem = await TestCoordinatorAsync(candidate);
            if (!dialog.IsVisible) return;
            save.IsEnabled = true;
            url.IsEnabled = true;
            if (problem is null)
            {
                url.Text = candidate;
                dialog.DialogResult = true;
                return;
            }
            url.Text = candidate;
            failedUrl = candidate;
            result.Foreground = (WpfBrush)FindResource("StatusOfflineBrush");
            result.Text = problem + "\nCheck the address, or click Save anyway to keep it.";
            result.Visibility = Visibility.Visible;
            save.Content = "Save anyway";
            url.Focus();
        };
        dialog.Content = layout;
        dialog.Loaded += (_, _) => url.Focus();
        if (dialog.ShowDialog() != true) return;

        _coordinatorBaseUrl = CoordinatorClient.NormalizeBaseUrl(url.Text);
        try
        {
            await _coordinatorSettingsStore.SaveAsync(new CoordinatorConnectionSettings { BaseUrl = _coordinatorBaseUrl });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not save coordinator settings: {ex.Message}";
            return;
        }

        if (_coordinatorBaseUrl.Length == 0)
        {
            _coordinatorRefreshTimer.Stop();
            ClearCoordinatorCatalog();
            StatusText.Text = "Disconnected from coordinator · shared desktops hidden";
            return;
        }
        await RefreshCoordinatorCatalogAsync();
        _coordinatorRefreshTimer.Start();
    }

    /// <summary>Loads the catalog once from <paramref name="baseUrl"/>; null when that works, otherwise what went wrong.</summary>
    private async Task<string?> TestCoordinatorAsync(string baseUrl)
    {
        try
        {
            var catalog = await _coordinatorClient.GetCatalogAsync(baseUrl);
            return catalog.Folders is null ? "The address answered, but not like a TeamConnect Coordinator." : null;
        }
        catch (UnauthorizedAccessException ex)
        {
            return ex.Message;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status)
        {
            return status == System.Net.HttpStatusCode.NotFound
                ? "No TeamConnect Coordinator was found at this address (HTTP 404). Is the path right, e.g. https://server/teamconnect/?"
                : $"The Coordinator answered with an error (HTTP {(int)status} {status}).";
        }
        catch (HttpRequestException ex)
        {
            return $"The Coordinator could not be reached: {ex.InnerException?.Message ?? ex.Message}";
        }
        catch (TaskCanceledException)
        {
            return "The Coordinator did not answer in time.";
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            return "The address answered, but not like a TeamConnect Coordinator.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            return ex.Message;
        }
    }

    private async Task RefreshCoordinatorCatalogAsync()
    {
        if (_isRefreshingCoordinator || _coordinatorBaseUrl.Length == 0) return;
        _isRefreshingCoordinator = true;
        var requestedUrl = _coordinatorBaseUrl;
        try
        {
            var catalog = await _coordinatorClient.GetCatalogAsync(requestedUrl);
            if (!string.Equals(requestedUrl, _coordinatorBaseUrl, StringComparison.OrdinalIgnoreCase)) return;
            var folders = new List<CoordinatorFolder>();
            var bookmarks = new List<RdpBookmark>();
            var folderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var machineIds = new HashSet<Guid>();
            foreach (var folder in catalog.Folders)
            {
                if (string.IsNullOrWhiteSpace(folder.Id) || string.IsNullOrWhiteSpace(folder.Name)
                    || !folderIds.Add(folder.Id) || folder.Machines is null)
                    throw new InvalidDataException("The coordinator returned an invalid or duplicate folder.");
                folders.Add(folder);
                foreach (var machine in folder.Machines)
                {
                    if (!Guid.TryParse(machine.Id, out var machineId)
                        || string.IsNullOrWhiteSpace(machine.Host)
                        || machine.Port is < 1 or > 65535
                        || machine.IdleSeconds is < 0 or > 315360000)
                        throw new InvalidDataException($"The coordinator returned an invalid machine in folder '{folder.Name}'.");
                    // The same machine can be shared through several folders (e.g. one per AD group); it is shown once,
                    // in the first folder that lists it.
                    if (!machineIds.Add(machineId))
                        continue;
                    var status = machine.Status is "Free" or "InUse" or "Reserved" or "Offline" ? machine.Status : "Unknown";
                    bookmarks.Add(new RdpBookmark
                    {
                        Id = machineId,
                        Name = machine.Name,
                        Host = machine.Host,
                        Port = machine.Port,
                        Username = machine.Username,
                        Folder = CoordinatorFolderPrefix + folder.Id,
                        GatewayHost = machine.GatewayHost,
                        GatewayUsageMethod = Math.Clamp(machine.GatewayUsageMethod, 0, 3),
                        RedirectClipboard = machine.RedirectClipboard,
                        KeyboardHookMode = Math.Clamp(machine.KeyboardHookMode, 0, 2),
                        Tags = RdpBookmark.NormalizeTags(machine.Tags),
                        Description = RdpBookmark.NormalizeDescription(machine.Description),
                        IsCoordinatorManaged = true,
                        CoordinatorFolderName = folder.Name.Trim(),
                        CoordinatorStatus = status,
                        CoordinatorConnectedUser = machine.ConnectedUser,
                        CoordinatorClientName = machine.ClientName,
                        CoordinatorConnectedSince = machine.ConnectedSince,
                        CoordinatorLastConnectedAt = machine.LastConnectedAt,
                        CoordinatorIdleSeconds = machine.IdleSeconds,
                        CoordinatorSessions = ValidSessions(machine.Sessions),
                        CoordinatorMaxSessions = machine.MaxSessions is >= 1 and <= 100_000 ? machine.MaxSessions : null,
                        CoordinatorHasFreeSession = machine.HasFreeSession,
                        CoordinatorReservationMessage = machine.ReservationMessage,
                        CoordinatorReservationUpdatedBy = machine.ReservationUpdatedBy ?? "",
                        CoordinatorReservationUpdatedAt = machine.ReservationUpdatedAt
                    });
                }
            }
            foreach (var bookmark in bookmarks)
                ApplySharedDesktopSettings(bookmark);

            _coordinatorFolders.Clear();
            _coordinatorFolders.AddRange(folders);
            _coordinatorBookmarks.Clear();
            foreach (var bookmark in bookmarks)
                _coordinatorBookmarks.Add(bookmark);
            RefreshFolderTree();
            UpdateBookmarkView();
            StatusText.Text = $"Coordinator connected · {bookmarks.Count} shared desktops · Windows: {Environment.UserDomainName}\\{Environment.UserName}";
        }
        catch (UnauthorizedAccessException ex)
        {
            if (string.Equals(requestedUrl, _coordinatorBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                ClearCoordinatorCatalog();
                StatusText.Text = ex.Message;
            }
        }
        catch (HttpRequestException ex)
        {
            if (string.Equals(requestedUrl, _coordinatorBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                ClearCoordinatorCatalog();
                StatusText.Text = $"Coordinator unavailable; shared desktops hidden: {ex.Message}";
            }
        }
        catch (TaskCanceledException)
        {
            if (string.Equals(requestedUrl, _coordinatorBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                ClearCoordinatorCatalog();
                StatusText.Text = "Coordinator request timed out; shared desktops hidden.";
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (string.Equals(requestedUrl, _coordinatorBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                ClearCoordinatorCatalog();
                StatusText.Text = $"Coordinator catalog error; shared desktops hidden: {ex.Message}";
            }
        }
        finally
        {
            _isRefreshingCoordinator = false;
        }
    }

    private void ClearCoordinatorCatalog()
    {
        _coordinatorFolders.Clear();
        _coordinatorBookmarks.Clear();
        if (BookmarkFolders is not null)
            RefreshFolderTree();
        if (BookmarkTiles is not null)
            UpdateBookmarkView();
    }

    private void BookmarkSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshFolderTree();
        UpdateBookmarkView();
    }

    private void ClearBookmarkSearch_Click(object sender, RoutedEventArgs e)
    {
        BookmarkSearch.Clear();
        BookmarkSearch.Focus();
    }

    private RdpBookmark? GetBookmarkFromSender(object sender) =>
        sender is FrameworkElement { Tag: RdpBookmark bookmark } ? bookmark : BookmarkTiles.SelectedItem as RdpBookmark;

    private void BookmarkContextMenu_Click(object sender, RoutedEventArgs e)
    {
        if (GetBookmarkFromSender(sender) is { } bookmark)
            _ = ConnectBookmarkAsync(bookmark);
    }

    private void BookmarkTiles_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _bookmarkDragStart = e.GetPosition(BookmarkTiles);
        _draggedBookmark = FindBookmarkFromSource(e.OriginalSource as DependencyObject);
        if (_draggedBookmark?.IsCoordinatorManaged == true)
            _draggedBookmark = null;
    }

    private void BookmarkTiles_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedBookmark is null) return;
        var current = e.GetPosition(BookmarkTiles);
        if (Math.Abs(current.X - _bookmarkDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _bookmarkDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var bookmark = _draggedBookmark;
        _draggedBookmark = null;
        try
        {
            System.Windows.DragDrop.DoDragDrop(BookmarkTiles, bookmark, System.Windows.DragDropEffects.Move | System.Windows.DragDropEffects.Copy);
        }
        finally
        {
            _draggedBookmark = null;
        }
    }

    private void BookmarkTiles_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(RdpBookmark))
            || e.Data.GetData(typeof(RdpBookmark)) is not RdpBookmark source
            || source.IsCoordinatorManaged
            || _selectedBookmarkFolder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            e.Effects = System.Windows.DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.Move;
        e.Handled = true;
    }

    private async void BookmarkTiles_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(typeof(RdpBookmark)) is not RdpBookmark source || source.IsCoordinatorManaged) return;
        var targetFolder = _selectedBookmarkFolder == AllFolders ? source.Folder : _selectedBookmarkFolder;
        await PlaceBookmarkAsync(source, targetFolder, e.KeyStates.HasFlag(DragDropKeyStates.ControlKey));
        e.Handled = true;
    }

    private void BookmarkTile_DragOver(object sender, System.Windows.DragEventArgs e) => BookmarkTiles_DragOver(sender, e);

    private async void BookmarkTile_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(typeof(RdpBookmark)) is not RdpBookmark source
            || source.IsCoordinatorManaged
            || sender is not FrameworkElement tile
            || tile.DataContext is not RdpBookmark target
            || target.IsCoordinatorManaged)
            return;
        await PlaceBookmarkAsync(source, target.Folder, e.KeyStates.HasFlag(DragDropKeyStates.ControlKey));
        e.Handled = true;
    }

    private void BookmarkFolders_PreviewDragOver(object sender, System.Windows.DragEventArgs e)
    {
        var folder = GetFolderFromSource(e.OriginalSource as DependencyObject);
        if (!e.Data.GetDataPresent(typeof(RdpBookmark))
            || e.Data.GetData(typeof(RdpBookmark)) is not RdpBookmark source
            || source.IsCoordinatorManaged
            || folder is null
            || folder == AllFolders
            || folder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            e.Effects = System.Windows.DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.Move;
        e.Handled = true;
    }

    private async void BookmarkFolders_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(typeof(RdpBookmark)) is not RdpBookmark source || source.IsCoordinatorManaged)
            return;
        var folder = GetFolderFromSource(e.OriginalSource as DependencyObject);
        if (folder is null || folder == AllFolders || folder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase))
            return;
        await PlaceBookmarkAsync(source, folder, e.KeyStates.HasFlag(DragDropKeyStates.ControlKey));
        e.Handled = true;
    }

    private async Task PlaceBookmarkAsync(RdpBookmark source, string targetFolder, bool copy)
    {
        if (source.IsCoordinatorManaged || targetFolder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase))
            return;
        if (!copy && string.Equals(source.Folder, targetFolder, StringComparison.OrdinalIgnoreCase))
            return;

        var item = copy ? CloneBookmark(source) : source;
        item.Folder = targetFolder;
        item.Order = _bookmarks
            .Where(bookmark => !ReferenceEquals(bookmark, source) && string.Equals(bookmark.Folder, targetFolder, StringComparison.OrdinalIgnoreCase))
            .Select(bookmark => bookmark.Order)
            .DefaultIfEmpty(-1)
            .Max() + 1;
        if (copy)
            _bookmarks.Add(item);

        EnsureFolderExists(targetFolder);
        _selectedBookmarkFolder = targetFolder;
        RefreshFolderTree();
        UpdateBookmarkView();
        BookmarkTiles.SelectedItem = item;
        if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
        StatusText.Text = copy ? $"Copied bookmark · {item.Label}" : $"Moved bookmark · {item.Label}";
    }

    private static RdpBookmark CloneBookmark(RdpBookmark source) => new()
    {
        Name = source.Name,
        Host = source.Host,
        Port = source.Port,
        Username = source.Username,
        Folder = source.Folder,
        Order = source.Order,
        GatewayHost = source.GatewayHost,
        GatewayUsageMethod = source.GatewayUsageMethod,
        RedirectClipboard = source.RedirectClipboard,
        KeyboardHookMode = source.KeyboardHookMode,
        KeepSessionActive = source.KeepSessionActive,
        PasswordFromKeePassXc = source.PasswordFromKeePassXc,
        Tags = [.. source.Tags],
        Description = source.Description,
        SshJumpHost = source.SshJumpHost,
        Protocol = source.Protocol
    };

    private static RdpBookmark? FindBookmarkFromSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is FrameworkElement { DataContext: RdpBookmark bookmark })
                return bookmark;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private static string? GetFolderFromSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is TreeViewItem { Tag: string folder })
                return folder;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private void BookmarkFolders_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (BookmarkFolders.SelectedItem is TreeViewItem { Tag: string folder })
        {
            _selectedBookmarkFolder = folder;
            UpdateBookmarkView();
        }
    }

    private void UpdateBookmarkView()
    {
        if (_bookmarkView is null) return;
        // Shared desktops cannot be moved or copied, so the drag hint only applies to own folders.
        BookmarkDragHint.Visibility = _selectedBookmarkFolder.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Collapsed
            : Visibility.Visible;
        // Clearing and refilling the list deselects the tile; the form must not follow that (it held a manual entry
        // or the user's own user name), so the selection is restored from the form, not the other way round.
        _settingTileSelection = true;
        try
        {
            _visibleBookmarks.Clear();
            foreach (var bookmark in _bookmarks)
                _visibleBookmarks.Add(bookmark);
            foreach (var bookmark in _coordinatorBookmarks)
                _visibleBookmarks.Add(bookmark);
            _bookmarkView.Refresh();
        }
        finally
        {
            _settingTileSelection = false;
        }
        if (_formBookmark is not null)
        {
            if (FindCurrentBookmark(_formBookmark) is { } current)
            {
                // A shared desktop is a new object after each coordinator refresh, and its computer may have changed.
                _formBookmark = current;
                if (!string.Equals(HostBox.Text.Trim(), current.Host, StringComparison.OrdinalIgnoreCase))
                {
                    _fillingConnectForm = true;
                    try { HostBox.Text = current.Host; }
                    finally { _fillingConnectForm = false; }
                }
                FillManualOptions(current);
            }
            else
            {
                // Deleted, or no longer shared: the values stay as a manual connection.
                _formBookmark = null;
            }
        }
        // The tile of the bookmark in the form, if this folder and search show it.
        SetTileSelection(_formBookmark);
        UpdateConnectSource();
    }

    private bool BookmarkMatchesFilter(object item)
    {
        if (item is not RdpBookmark bookmark) return false;
        var selectedFolder = _selectedBookmarkFolder;
        if (!string.IsNullOrEmpty(selectedFolder) && selectedFolder != AllFolders && !string.Equals(GetFolderTag(bookmark), selectedFolder, StringComparison.OrdinalIgnoreCase))
            return false;

        var query = BookmarkSearch?.Text.Trim() ?? "";
        return MatchesBookmarkQuery(bookmark, query);
    }

    // Every whitespace-separated term must match (AND). "#term" matches only tags (prefix), other terms match
    // name, host, user, folder or tags (substring).
    private static bool MatchesBookmarkQuery(RdpBookmark bookmark, string query)
    {
        var tags = bookmark.Tags ?? [];
        foreach (var term in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (term.StartsWith('#'))
            {
                var tagQuery = term[1..];
                if (tagQuery.Length > 0 && !tags.Any(tag => tag.StartsWith(tagQuery, StringComparison.OrdinalIgnoreCase)
                    || tag.Replace(" ", "").StartsWith(tagQuery, StringComparison.OrdinalIgnoreCase)))
                    return false;
                continue;
            }
            if (!(bookmark.Label.Contains(term, StringComparison.OrdinalIgnoreCase)
                || bookmark.Host.Contains(term, StringComparison.OrdinalIgnoreCase)
                || bookmark.Username.Contains(term, StringComparison.OrdinalIgnoreCase)
                || bookmark.Folder.Contains(term, StringComparison.OrdinalIgnoreCase)
                || bookmark.CoordinatorFolderName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase))
                || (bookmark.Description ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    private void BookmarkTag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: string tag }) return;
        e.Handled = true;
        // Tags with spaces are searched without them, since terms are split on whitespace.
        var term = "#" + tag.Replace(" ", "");
        var current = BookmarkSearch.Text.Trim();
        var alreadyFiltered = current.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(existing => string.Equals(existing, term, StringComparison.OrdinalIgnoreCase));
        BookmarkSearch.Text = alreadyFiltered ? current : (current.Length > 0 ? $"{current} {term}" : term);
        BookmarkSearch.CaretIndex = BookmarkSearch.Text.Length;
    }

    private void EnsureFolderExists(string? folder)
    {
        var name = string.IsNullOrWhiteSpace(folder) ? "Favorites" : folder.Trim();
        if (!_folders.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))
            _folders.Add(name);
    }

    private void RefreshFolderTree()
    {
        BookmarkFolders.Items.Clear();
        var query = BookmarkSearch?.Text.Trim() ?? "";
        var matchingBookmarks = _bookmarks.Concat(_coordinatorBookmarks)
            .Where(bookmark => MatchesBookmarkQuery(bookmark, query))
            .ToList();
        var allFoldersItem = CreateFolderTreeItem(AllFolders, "All folders", matchingBookmarks.Count);
        BookmarkFolders.Items.Add(allFoldersItem);

        var localBookmarks = matchingBookmarks.Where(bookmark => !bookmark.IsCoordinatorManaged).ToList();
        // Favorites always comes right after "All folders"; the other folders follow by name.
        foreach (var folder in _folders.OrderBy(name => IsDefaultFolder(name) ? 0 : 1).ThenBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            var count = localBookmarks.Count(bookmark => string.Equals(bookmark.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (query.Length > 0 && count == 0)
                continue;
            BookmarkFolders.Items.Add(CreateFolderTreeItem(folder, folder, count));
        }

        var sharedHeader = new TextBlock { Text = "Shared by coordinator", FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(5, 5, 0, 5) };
        sharedHeader.SetResourceReference(TextBlock.ForegroundProperty, "FolderAccentBrush");
        var sharedFolders = new TreeViewItem
        {
            Header = sharedHeader,
            IsExpanded = true,
            Tag = null
        };
        // Coordinator folders with the same name (e.g. one per AD group) are shown as one folder.
        var sharedFolderNames = _coordinatorFolders
            .Select(folder => folder.Name.Trim())
            .DistinctBy(name => name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
        foreach (var folderName in sharedFolderNames)
        {
            var folderTag = GetCoordinatorFolderTag(folderName);
            var count = matchingBookmarks.Count(bookmark => string.Equals(GetFolderTag(bookmark), folderTag, StringComparison.OrdinalIgnoreCase));
            if (query.Length > 0 && count == 0)
                continue;
            sharedFolders.Items.Add(CreateFolderTreeItem(folderTag, folderName, count));
        }
        if (sharedFolders.Items.Count > 0)
            BookmarkFolders.Items.Add(sharedFolders);

        var selectedItem = BookmarkFolders.Items
            .OfType<TreeViewItem>()
            .SelectMany(item => item.Items.OfType<TreeViewItem>().Prepend(item))
            .FirstOrDefault(item => string.Equals(item.Tag as string, _selectedBookmarkFolder, StringComparison.OrdinalIgnoreCase));
        if (selectedItem is null)
        {
            _selectedBookmarkFolder = AllFolders;
            selectedItem = allFoldersItem;
        }
        selectedItem.IsSelected = true;
    }

    private TreeViewItem CreateFolderTreeItem(string tag, string label, int count)
    {
        var isCoordinatorFolder = tag.StartsWith(CoordinatorFolderPrefix, StringComparison.OrdinalIgnoreCase);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = tag == AllFolders ? "▦" : isCoordinatorFolder ? "◈" : IsDefaultFolder(tag) ? "★" : "▰",
            FontSize = 17,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, tag == AllFolders || isCoordinatorFolder ? "FolderAccentBrush" : "FolderLocalBrush");
        var name = new TextBlock
        {
            Text = label,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var countText = new TextBlock { Text = count.ToString(), FontSize = 12, FontWeight = FontWeights.SemiBold };
        countText.SetResourceReference(TextBlock.ForegroundProperty, "FolderCountTextBrush");
        var countBadge = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(10, 0, 2, 0),
            Child = countText
        };
        countBadge.SetResourceReference(Border.BackgroundProperty, "FolderCountBrush");
        Grid.SetColumn(name, 1);
        Grid.SetColumn(countBadge, 2);
        grid.Children.Add(icon);
        grid.Children.Add(name);
        grid.Children.Add(countBadge);
        var item = new TreeViewItem
        {
            Header = new Border { Padding = new Thickness(5, 3, 5, 3), Background = WpfBrushes.Transparent, Child = grid },
            Tag = tag,
            AllowDrop = tag != AllFolders && !isCoordinatorFolder
        };
        if (!isCoordinatorFolder)
        {
            // Own folders (and "All folders", which adds to Favorites): add a bookmark right there.
            var add = new System.Windows.Controls.MenuItem { Header = tag == AllFolders ? "Add bookmark…" : $"Add bookmark to \"{label}\"…" };
            add.Click += (_, e) =>
            {
                _selectedBookmarkFolder = tag;
                item.IsSelected = true;
                AddBookmark_Click(add, e);
            };
            item.ContextMenu = new System.Windows.Controls.ContextMenu();
            item.ContextMenu.Items.Add(add);
            if (tag != AllFolders)
            {
                var rename = new System.Windows.Controls.MenuItem { Header = "Rename folder…" };
                rename.Click += async (_, _) => await RenameFolderAsync(tag);
                var delete = new System.Windows.Controls.MenuItem
                {
                    Header = "Delete folder…",
                    // The default folder: new and imported bookmarks land there.
                    IsEnabled = !IsDefaultFolder(tag),
                    ToolTip = IsDefaultFolder(tag) ? "Favorites is the default folder and cannot be deleted." : null
                };
                ToolTipService.SetShowOnDisabled(delete, true);
                delete.Click += async (_, _) => await DeleteFolderAsync(tag);
                item.ContextMenu.Items.Add(new Separator());
                item.ContextMenu.Items.Add(rename);
                item.ContextMenu.Items.Add(delete);
            }
        }
        return item;
    }

    private const string DefaultFolder = "Favorites";

    private static bool IsDefaultFolder(string folder) => string.Equals(folder, DefaultFolder, StringComparison.OrdinalIgnoreCase);

    // Tree tag of a shared folder: built from its name, so that coordinator folders with the same name are one entry.
    // The bookmark itself keeps "coordinator:<folder id>" in Folder, which the coordinator API calls need.
    private static string GetCoordinatorFolderTag(string folderName) => CoordinatorFolderPrefix + folderName.Trim();

    private static string GetFolderTag(RdpBookmark bookmark) =>
        bookmark.IsCoordinatorManaged ? GetCoordinatorFolderTag(bookmark.CoordinatorFolderName) : bookmark.Folder;

    private static bool IsInFolder(RdpBookmark bookmark, string folder) => string.Equals(bookmark.Folder, folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Renames a folder and moves its bookmarks along; a name that already exists merges the two folders.</summary>
    private async Task RenameFolderAsync(string folder)
    {
        var newName = PromptForFolderName("Rename folder", "Rename", folder);
        if (newName is null || string.Equals(newName, folder, StringComparison.Ordinal)) return;
        var target = _folders.FirstOrDefault(existing => !string.Equals(existing, folder, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing, newName, StringComparison.OrdinalIgnoreCase));
        var merge = target is not null;
        target ??= newName;

        var moved = _bookmarks.Where(bookmark => IsInFolder(bookmark, folder)).OrderBy(bookmark => bookmark.Order).ToList();
        var nextOrder = merge ? _bookmarks.Where(bookmark => IsInFolder(bookmark, target)).Select(bookmark => bookmark.Order).DefaultIfEmpty(-1).Max() + 1 : 0;
        foreach (var bookmark in moved)
        {
            bookmark.Folder = target;
            if (merge) bookmark.Order = nextOrder++;
        }
        var index = _folders.IndexOf(_folders.First(existing => string.Equals(existing, folder, StringComparison.OrdinalIgnoreCase)));
        if (merge) _folders.RemoveAt(index);
        else _folders[index] = target;

        _selectedBookmarkFolder = target;
        RefreshFolderTree();
        UpdateBookmarkView();
        if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
        StatusText.Text = merge
            ? $"Merged folder {folder} into {target} · {moved.Count} {(moved.Count == 1 ? "bookmark" : "bookmarks")} moved"
            : $"Renamed folder {folder} to {target}";
    }

    /// <summary>Deletes a folder; its bookmarks are moved to Favorites or deleted, as the user chooses.</summary>
    private async Task DeleteFolderAsync(string folder)
    {
        if (IsDefaultFolder(folder)) return;
        var contained = _bookmarks.Where(bookmark => IsInFolder(bookmark, folder)).OrderBy(bookmark => bookmark.Order).ToList();
        var choice = ConfirmDeleteFolder(folder, contained.Count);
        if (choice == FolderDeleteChoice.Cancel) return;

        if (choice == FolderDeleteChoice.MoveToDefault)
        {
            EnsureFolderExists(DefaultFolder);
            var nextOrder = _bookmarks.Where(bookmark => IsInFolder(bookmark, DefaultFolder)).Select(bookmark => bookmark.Order).DefaultIfEmpty(-1).Max() + 1;
            foreach (var bookmark in contained)
            {
                bookmark.Folder = DefaultFolder;
                bookmark.Order = nextOrder++;
            }
        }
        else
        {
            foreach (var bookmark in contained)
                _bookmarks.Remove(bookmark);
        }
        if (_folders.FirstOrDefault(existing => string.Equals(existing, folder, StringComparison.OrdinalIgnoreCase)) is { } entry)
            _folders.Remove(entry);

        if (string.Equals(_selectedBookmarkFolder, folder, StringComparison.OrdinalIgnoreCase))
            _selectedBookmarkFolder = choice == FolderDeleteChoice.MoveToDefault ? DefaultFolder : AllFolders;
        RefreshFolderTree();
        UpdateBookmarkView();
        if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
        StatusText.Text = contained.Count == 0
            ? $"Deleted folder · {folder}"
            : choice == FolderDeleteChoice.MoveToDefault
                ? $"Deleted folder {folder} · {contained.Count} {(contained.Count == 1 ? "bookmark" : "bookmarks")} moved to {DefaultFolder}"
                : $"Deleted folder {folder} and {contained.Count} {(contained.Count == 1 ? "bookmark" : "bookmarks")}";
    }

    private enum FolderDeleteChoice { Cancel, MoveToDefault, DeleteBookmarks }

    private FolderDeleteChoice ConfirmDeleteFolder(string folder, int bookmarkCount)
    {
        var dialog = new Window
        {
            Title = "Delete folder?",
            Owner = this,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new StackPanel { Margin = new Thickness(22) };
        layout.Children.Add(new TextBlock { Text = $"Delete folder ‘{folder}’?", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        layout.Children.Add(new TextBlock
        {
            Text = bookmarkCount == 0
                ? "The folder is empty."
                : $"It contains {bookmarkCount} {(bookmarkCount == 1 ? "bookmark" : "bookmarks")}. Move {(bookmarkCount == 1 ? "it" : "them")} to {DefaultFolder}, or delete {(bookmarkCount == 1 ? "it" : "them")} together with the folder?",
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 18)
        });
        var choice = FolderDeleteChoice.Cancel;
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        WpfButton AddButton(string text, FolderDeleteChoice result, bool accent = false, bool danger = false)
        {
            var button = new WpfButton { Content = text, MinWidth = 86, Height = 36, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(8, 0, 0, 0) };
            if (accent) { button.Background = (WpfBrush)FindResource("AccentBrush"); button.BorderBrush = button.Background; }
            if (danger) { button.Background = new SolidColorBrush(WpfColor.FromRgb(157, 56, 67)); button.BorderBrush = button.Background; button.Foreground = WpfBrushes.White; }
            button.Click += (_, _) => { choice = result; dialog.Close(); };
            buttons.Children.Add(button);
            return button;
        }
        var cancel = AddButton("Cancel", FolderDeleteChoice.Cancel);
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0);
        if (bookmarkCount == 0)
        {
            AddButton("Delete folder", FolderDeleteChoice.MoveToDefault, danger: true).IsDefault = true;
        }
        else
        {
            AddButton($"Delete folder and {(bookmarkCount == 1 ? "bookmark" : "bookmarks")}", FolderDeleteChoice.DeleteBookmarks, danger: true);
            AddButton($"Move to {DefaultFolder}", FolderDeleteChoice.MoveToDefault, accent: true).IsDefault = true;
        }
        layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.Loaded += (_, _) => cancel.Focus();
        dialog.ShowDialog();
        return choice;
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = PromptForFolderName();
        if (string.IsNullOrWhiteSpace(folder)) return;
        EnsureFolderExists(folder);
        _selectedBookmarkFolder = _folders.First(existing => string.Equals(existing, folder, StringComparison.OrdinalIgnoreCase));
        RefreshFolderTree();
        UpdateBookmarkView();
        if (!await SaveFoldersAsync()) return;
        StatusText.Text = $"Created folder · {folder}";
    }

    private string? PromptForFolderName(string title = "Create folder", string confirmText = "Create folder", string initialName = "")
    {
        var dialog = new Window
        {
            Title = title,
            Owner = this,
            Width = 400,
            Height = 220,
            MinWidth = 400,
            MinHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var layout = new Grid { Margin = new Thickness(22) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock { Text = "Folder name", FontSize = 14, FontWeight = FontWeights.SemiBold });
        var name = new WpfTextBox { Text = initialName, MinWidth = 300, Margin = new Thickness(0, 9, 0, 0), Padding = new Thickness(8, 6, 8, 6) };
        Grid.SetRow(name, 1);
        layout.Children.Add(name);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right };
        buttons.Children.Add(new WpfButton { Content = "Cancel", MinWidth = 88, Margin = new Thickness(0, 0, 8, 0), IsCancel = true });
        var create = new WpfButton { Content = confirmText, MinWidth = 100, IsDefault = true, Background = (WpfBrush)FindResource("AccentBrush"), BorderBrush = (WpfBrush)FindResource("AccentBrush") };
        create.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        buttons.Children.Add(create);
        Grid.SetRow(buttons, 3);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(name.Text)) return null;
        return name.Text.Trim();
    }

    private async void ImportBookmarks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Supported imports (*.json;*.rdp)|*.json;*.rdp|TeamConnect bookmarks (*.json)|*.json|Microsoft Remote Desktop files (*.rdp)|*.rdp",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var currentFolder = _selectedBookmarkFolder;
            if (string.IsNullOrWhiteSpace(currentFolder) || currentFolder == AllFolders)
                currentFolder = "Favorites";

            var imports = new List<(RdpBookmark Bookmark, bool UseCurrentFolder)>();
            foreach (var filePath in dialog.FileNames)
            {
                if (string.Equals(Path.GetExtension(filePath), ".rdp", StringComparison.OrdinalIgnoreCase))
                {
                    imports.Add((await _bookmarkStore.ImportRdpFileAsync(filePath, currentFolder), true));
                }
                else
                {
                    foreach (var bookmark in await _bookmarkStore.ImportAsync(filePath))
                        imports.Add((bookmark, false));
                }
            }

            var added = 0;
            var skipped = 0;
            foreach (var (bookmark, useCurrentFolder) in imports)
            {
                if (bookmark is null || string.IsNullOrWhiteSpace(bookmark.Host) || bookmark.Port is < 1 or > 65535)
                    throw new InvalidDataException("The selected file contains a bookmark with an invalid host or port.");
                if (useCurrentFolder)
                    bookmark.Folder = currentFolder;
                if (_bookmarks.Any(existing => IsSameConnectionProfile(existing, bookmark)))
                {
                    skipped++;
                    continue;
                }
                if (bookmark.Id == Guid.Empty || _bookmarks.Any(existing => existing.Id == bookmark.Id))
                    bookmark.Id = Guid.NewGuid();
                bookmark.Folder = string.IsNullOrWhiteSpace(bookmark.Folder) ? "Favorites" : bookmark.Folder.Trim();
                bookmark.Name ??= "";
                bookmark.Username ??= "";
                bookmark.GatewayHost ??= "";
                bookmark.GatewayUsageMethod = Math.Clamp(bookmark.GatewayUsageMethod, 0, 3);
                bookmark.KeyboardHookMode = Math.Clamp(bookmark.KeyboardHookMode, 0, 2);
                bookmark.Tags = RdpBookmark.NormalizeTags(bookmark.Tags);
                bookmark.Description = RdpBookmark.NormalizeDescription(bookmark.Description);
                bookmark.SshJumpHost = SshTunnel.ValidateDestination(bookmark.SshJumpHost ?? "") is null ? bookmark.SshJumpHost!.Trim() : "";
                bookmark.Protocol = RdpBookmark.NormalizeProtocol(bookmark.Protocol);
                EnsureFolderExists(bookmark.Folder);
                bookmark.Order = Math.Max(bookmark.Order, _bookmarks.Where(existing => string.Equals(existing.Folder, bookmark.Folder, StringComparison.OrdinalIgnoreCase)).Select(existing => existing.Order).DefaultIfEmpty(-1).Max() + 1);
                _bookmarks.Add(bookmark);
                added++;
            }
            RefreshFolderTree();
            UpdateBookmarkView();
            if (!await SaveBookmarksAsync() || !await SaveFoldersAsync()) return;
            StatusText.Text = $"Imported {added} bookmark{(added == 1 ? "" : "s")}; skipped {skipped} duplicates.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not import bookmarks: {ex.Message}";
            WpfMessageBox.Show(this, ex.Message, "Import failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportBookmarks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "TeamConnect bookmarks (*.json)|*.json", FileName = "TeamConnect-bookmarks.json", AddExtension = true, DefaultExt = ".json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await _bookmarkStore.ExportAsync(dialog.FileName, _bookmarks);
            StatusText.Text = $"Exported {_bookmarks.Count} bookmarks · {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not export bookmarks: {ex.Message}";
            WpfMessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task<bool> SaveFoldersAsync()
    {
        try
        {
            await _folderStore.SaveAsync(_folders);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not save folders: {ex.Message}";
            return false;
        }
    }

    private void BookmarkTiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Only a tile the user (or an action on a tile) selects fills the form; rebuilding the list does not.
        if (_settingTileSelection || BookmarkTiles.SelectedItem is not RdpBookmark bookmark) return;
        // The bookmark already in the form keeps the user name and password typed in.
        if (_formBookmark is not null && IsSameBookmark(_formBookmark, bookmark))
        {
            _formBookmark = bookmark;
            UpdateConnectSource();
            return;
        }
        LoadBookmarkIntoForm(bookmark);
    }

    private void BookmarkTile_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RdpBookmark bookmark }) return;
        BookmarkTiles.SelectedItem = bookmark;
        if (e.ClickCount != 2) return;
        e.Handled = true;
        _ = ConnectBookmarkAsync(bookmark);
    }

    private void BookmarkDescription_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Handled for every click, so a double-click on the icon does not also connect.
        e.Handled = true;
        if (e.ClickCount != 1 || sender is not FrameworkElement { DataContext: RdpBookmark { HasDescription: true } bookmark }) return;
        BookmarkTiles.SelectedItem = bookmark;
        ShowBookmarkDescription(bookmark);
    }

    /// <summary>Read-only view of a bookmark's description; long texts scroll, and the text can be selected and copied.</summary>
    private void ShowBookmarkDescription(RdpBookmark bookmark)
    {
        var workArea = SystemParameters.WorkArea;
        var dialog = new Window
        {
            Title = $"Description · {bookmark.Label}",
            Owner = this,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MinWidth = 400,
            MinHeight = 240,
            MaxHeight = Math.Floor(workArea.Height * 0.85),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false,
            Background = (WpfBrush)FindResource("PanelBrush"),
            Foreground = (WpfBrush)FindResource("TextBrush")
        };
        dialog.Resources.Add(typeof(WpfTextBox), FindResource("BookmarkDialogTextBoxStyle"));
        var grid = new Grid { Margin = new Thickness(22) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = bookmark.Label, FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        heading.Children.Add(new TextBlock
        {
            Text = bookmark.IsCoordinatorManaged ? $"{bookmark.Host} · shared by the Coordinator" : bookmark.Host,
            Foreground = (WpfBrush)FindResource("MutedBrush"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        grid.Children.Add(heading);

        var text = new WpfTextBox
        {
            Text = bookmark.Description.Replace("\n", Environment.NewLine),
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalContentAlignment = WpfVerticalAlignment.Top,
            // The shared dialog text box style has a fixed single-line height; this one fills its row instead.
            Height = double.NaN,
            VerticalAlignment = WpfVerticalAlignment.Stretch,
            MinHeight = 100,
            // Limits only the initial size for long texts; lifted once the dialog is shown (see Loaded below).
            MaxHeight = 420,
            Padding = new Thickness(10)
        };
        Grid.SetRow(text, 1);
        grid.Children.Add(text);
        var close = new WpfButton { Content = "Close", MinWidth = 96, Height = 38, IsCancel = true, IsDefault = true, HorizontalAlignment = WpfHorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        close.Click += (_, _) => dialog.Close();
        Grid.SetRow(close, 2);
        grid.Children.Add(close);
        dialog.Content = grid;
        dialog.Loaded += (_, _) =>
        {
            // Keep the fitted size, then let the text follow manual resizing.
            dialog.SizeToContent = SizeToContent.Manual;
            text.MaxHeight = double.PositiveInfinity;
            text.Focus();
            text.ScrollToHome();
        };
        dialog.ShowDialog();
    }

    private void ReservationMessage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: RdpBookmark bookmark }) return;
        e.Handled = true;
        BookmarkTiles.SelectedItem = bookmark;
        ReservationMessage_Click(sender, e);
    }

    private void BookmarkTile_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RdpBookmark bookmark } tile)
            return;
        BookmarkTiles.SelectedItem = bookmark;
        if (tile.ContextMenu is null) return;
        foreach (var item in tile.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>())
        {
            if (item.Header?.ToString() is "Edit…" or "View settings…")
            {
                item.Header = bookmark.IsCoordinatorManaged ? "View settings…" : "Edit…";
                item.IsEnabled = true;
            }
            else if (item.Header?.ToString() == "Delete")
            {
                item.IsEnabled = !bookmark.IsCoordinatorManaged;
            }
            else if (item.Header?.ToString() == "Duplicate…")
            {
                item.Visibility = bookmark.IsCoordinatorManaged ? Visibility.Collapsed : Visibility.Visible;
            }
            else if (item.Header?.ToString() == "Reservation message…")
            {
                item.Visibility = bookmark.IsCoordinatorManaged ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private async Task ConnectBookmarkAsync(RdpBookmark bookmark)
    {
        if (bookmark.IsCoordinatorManaged && !_coordinatorBookmarks.Any(current => current.Id == bookmark.Id))
        {
            StatusText.Text = "This shared desktop is no longer available from the coordinator.";
            return;
        }
        SessionsTabs.SelectedItem = ConnectionsTab;
        _selectedBookmarkFolder = GetFolderTag(bookmark);
        RefreshFolderTree();
        UpdateBookmarkView();
        ShowBookmarkInForm(bookmark);
        await ConnectCurrentAsync();
    }

    private async Task<bool> SaveBookmarksAsync()
    {
        try
        {
            await _bookmarkStore.SaveAsync(_bookmarks);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not save bookmarks: {ex.Message}";
            return false;
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isClosing) return;

        if (!_closeWithoutConfirmation && !ConfirmCloseWithActiveSessions())
        {
            e.Cancel = true;
            return;
        }

        if (_isDetachedWindow)
        {
            _isClosing = true;
            if (_fullScreenSession is not null)
                ExitFullScreen();
            CleanupWindowResources();
            return;
        }

        e.Cancel = true;
        _isClosing = true;
        if (_fullScreenSession is not null)
            ExitFullScreen();
        await SaveBookmarksAsync();
        await SaveFoldersAsync();
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (NativeWindowMethods.TryGetWindowBounds(handle, out var bounds))
            {
                var screen = Forms.Screen.FromHandle(handle);
                await _windowPlacementStore.SaveAsync(new WindowPlacementSettings
                {
                    Left = bounds.Left,
                    Top = bounds.Top,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    IsMaximized = WindowState == WindowState.Maximized || bounds.IsMaximized || (WindowState == WindowState.Minimized && _lastNonMinimizedState == WindowState.Maximized),
                    MonitorDeviceName = screen.DeviceName
                });
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not save window placement: {ex.Message}";
        }
        CleanupWindowResources();
        Close();
    }

    /// <summary>
    /// Asks before a window with connected (or connecting) sessions is closed, so the title bar's × or Alt+F4
    /// does not end remote work by accident. True when the window may close.
    /// </summary>
    private bool ConfirmCloseWithActiveSessions()
    {
        var active = _sessions.Where(session => session.IsConnected || session.IsConnecting).ToList();
        if (active.Count == 0) return true;

        var names = string.Join(", ", active.Take(5).Select(session => session.Title));
        if (active.Count > 5) names += $" and {active.Count - 5} more";
        var title = active.Count == 1 ? "A connection is still open" : $"{active.Count} connections are still open";
        var message = (_isDetachedWindow ? "Closing this window disconnects: " : "Closing TeamConnect disconnects: ") + names + ".";
        return ConfirmConnectionWarning(title, message, _isDetachedWindow ? "Close window" : "Close TeamConnect",
            _isDetachedWindow ? "Close window" : "Close and disconnect");
    }

    private void CleanupWindowResources()
    {
        _coordinatorRefreshTimer.Stop();
        _updateCheckTimer.Stop();
        _coordinatorClient.Dispose();
        foreach (var tab in _sessions.ToArray())
            CloseSessionContent(tab);
        OpenWindows.Remove(this);
        if (ReferenceEquals(_mainWindow, this))
            _mainWindow = OpenWindows.FirstOrDefault(window => !window._isDetachedWindow);
    }
}
