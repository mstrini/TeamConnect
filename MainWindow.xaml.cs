using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Forms.Integration;
using EasyConnect.Poc.Models;
using EasyConnect.Poc.Services;
using Forms = System.Windows.Forms;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfBrush = System.Windows.Media.Brush;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfMessageBox = System.Windows.MessageBox;
using WpfButton = System.Windows.Controls.Button;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace EasyConnect.Poc;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<SessionTab> _sessions = [];
    private readonly ObservableCollection<RdpBookmark> _bookmarks = [];
    private readonly Dictionary<SessionTab, TabItem> _sessionItems = [];
    private readonly Dictionary<SessionTab, TextBlock> _sessionIndicators = [];
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly Dictionary<SessionTab, DispatcherTimer> _connectionWatchers = [];
    private bool _ready;

    public MainWindow()
    {
        InitializeComponent();
        SessionsTabs.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler(TitleBar_MouseLeftButtonDown), true);
        BookmarksList.ItemsSource = _bookmarks;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            foreach (var bookmark in await _bookmarkStore.LoadAsync())
                _bookmarks.Add(bookmark);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not load bookmarks: {ex.Message}";
        }

        _ready = true;
        SessionsTabs.SelectedItem = ConnectionsTab;
        if (_bookmarks.Count == 0)
        {
            _bookmarks.Add(new RdpBookmark { Name = "Office desktop", Host = "desktop-shoccll", Folder = "Favorites" });
            await SaveBookmarksAsync();
        }
        UpdateSummary();
    }

    private SessionTab AddSession(string title, int port)
    {
        var tab = new SessionTab { Title = title, Port = port };
        var header = new DockPanel { LastChildFill = false };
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
        closeButton.Click += CloseSession_Click;
        var indicator = new TextBlock { Text = "●", Foreground = new SolidColorBrush(WpfColor.FromRgb(154, 162, 178)), FontSize = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        _sessionIndicators.Add(tab, indicator);
        header.Children.Add(indicator);
        header.Children.Add(new TextBlock { Text = title, MaxWidth = 105, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        DockPanel.SetDock(closeButton, Dock.Right);
        header.Children.Add(closeButton);

        var tabItem = new TabItem { Header = header, Tag = tab };
        System.Windows.Automation.AutomationProperties.SetName(tabItem, title);
        _sessions.Add(tab);
        _sessionItems.Add(tab, tabItem);
        SessionsTabs.Items.Add(tabItem);
        SessionsTabs.SelectedItem = tabItem;
        UpdateSummary();
        return tab;
    }

    private void NewSession_Click(object sender, RoutedEventArgs e)
    {
        HostBox.Clear();
        UsernameBox.Clear();
        PasswordBox.Clear();
        StatusText.Text = "Ready · enter a computer or choose a saved connection";
        SessionsTabs.SelectedItem = ConnectionsTab;
        HostBox.Focus();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await ConnectCurrentAsync();

    private async void ConnectInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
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

        var selectedBookmark = BookmarksList.SelectedItem as RdpBookmark;
        var port = selectedBookmark is not null && string.Equals(selectedBookmark.Host, host, StringComparison.OrdinalIgnoreCase)
            ? selectedBookmark.Port
            : 3389;
        var title = selectedBookmark is not null && string.Equals(selectedBookmark.Host, host, StringComparison.OrdinalIgnoreCase)
            ? selectedBookmark.Label
            : host;
        var username = UsernameBox.Text.Trim();
        var password = PasswordBox.Password;
        var tab = AddSession(title, port);
        tab.Host = host;
        tab.Username = username;
        await StartSessionAsync(tab, password);
        await SaveBookmarkForConnectionAsync(host);
    }

    private async Task StartSessionAsync(SessionTab tab, string password)
    {
        if (tab.IsConnecting) return;

        tab.IsConnecting = true;
        UpdateSessionContentMargin();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        var sessionStarted = false;
        var host = tab.Host;
        var port = tab.Port;
        var username = tab.Username;
        SetSessionConnected(tab, false);
        SetSessionContent(tab, MakeConnectionPlaceholder("Checking RDP service…", $"Testing {host}:{port}", "Connecting"));
        StatusText.Text = $"Checking RDP availability on {host}:{port}…";

        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(host, port, timeout.Token);

            var ax = new RdpActiveXHost();
            ax.LoginCompleted += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ax.ResizeRemoteDesktop));
            ax.ResizeDiagnostics += (_, message) => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = message));
            ax.SessionEnded += (_, message) => Dispatcher.BeginInvoke(new Action(() => HandleSessionEnded(tab, ax, message)));
            var hostView = new WindowsFormsHost { Child = ax, Background = WpfBrushes.Black, HorizontalAlignment = WpfHorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0) };
            SetSessionContent(tab, hostView);
            hostView.SizeChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => ResizeRdpHost(ax, hostView)));
            hostView.Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => ResizeRdpHost(ax, hostView)));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            hostView.UpdateLayout();
            ResizeRdpHost(ax, hostView);
            ax.PerformLayout();
            StatusText.Text = "Starting the Windows Remote Desktop client…";
            if (string.IsNullOrEmpty(password))
            {
                var savedCredential = WindowsCredentialStore.ReadRemoteDesktopCredential(host);
                if (savedCredential is not null)
                {
                    if (string.IsNullOrEmpty(username)) username = savedCredential.Value.UserName;
                    password = savedCredential.Value.Password;
                    StatusText.Text = "Using Windows Credential Manager credentials…";
                }
            }
            tab.Username = username;
            ax.ConnectTo(host, port, username, password, Math.Max(640, ax.Width), Math.Max(480, ax.Height));
            PasswordBox.Clear();

            var watcher = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            var elapsed = 0;
            watcher.Tick += (_, _) =>
            {
                elapsed++;
                try
                {
                    if (ax.ConnectionState == 1)
                    {
                        if (!tab.IsConnected)
                        {
                            tab.IsConnecting = false;
                            SetSessionConnected(tab, true);
                            StatusText.Text = $"RDP session connected · {host}";
                        }
                    }
                    else if (ax.ConnectionState == 0 || elapsed >= 45)
                    {
                        watcher.Stop();
                        _connectionWatchers.Remove(tab);
                        if (tab.IsConnected)
                            HandleSessionEnded(tab, ax, $"The connection to {host} was lost.");
                        else
                        {
                            tab.IsConnecting = false;
                            CloseSessionContent(tab);
                            SetSessionContent(tab, MakeConnectionPlaceholder("RDP connection failed", elapsed >= 45 ? $"Timed out waiting for RDP authentication · {host}" : $"RDP could not connect · {host}", "Disconnected", tab));
                            StatusText.Text = elapsed >= 45 ? $"Timed out waiting for RDP authentication · {host}" : $"RDP could not connect · {host}";
                        }
                    }
                }
                catch (Exception ex)
                {
                    watcher.Stop();
                    _connectionWatchers.Remove(tab);
                    if (tab.IsConnected)
                        HandleSessionEnded(tab, ax, $"The connection to {host} was lost: {ex.Message}");
                    else
                    {
                        tab.IsConnecting = false;
                        CloseSessionContent(tab);
                        SetSessionContent(tab, MakeConnectionPlaceholder("RDP connection failed", $"Could not determine the connection state: {ex.Message}", "Disconnected", tab));
                        StatusText.Text = $"Could not determine RDP connection state · {host}: {ex.Message}";
                    }
                }
            };
            _connectionWatchers[tab] = watcher;
            watcher.Start();
            sessionStarted = true;
        }
        catch (OperationCanceledException)
        {
            CloseSessionContent(tab);
            SetSessionContent(tab, MakeConnectionPlaceholder("RDP host did not respond", $"Timed out checking {host}:{port}. Check VPN/firewall and try again.", "Unavailable", tab));
            StatusText.Text = $"Timed out connecting to {host}:{port}.";
        }
        catch (Exception ex)
        {
            CloseSessionContent(tab);
            SetSessionContent(tab, MakeConnectionPlaceholder("Could not start RDP", ex.Message, "Connection error", tab));
            StatusText.Text = $"RDP error · {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            if (!sessionStarted)
                tab.IsConnecting = false;
            UpdateSessionContentMargin();
            UpdateSummary();
        }
    }

    private async Task ReconnectSessionAsync(SessionTab tab)
    {
        StatusText.Text = $"Reconnecting to {tab.Host}…";
        await StartSessionAsync(tab, "");
    }

    private async Task SaveBookmarkForConnectionAsync(string host)
    {
        if (!_ready || _bookmarks.Any(b => string.Equals(b.Host, host, StringComparison.OrdinalIgnoreCase))) return;
        _bookmarks.Add(new RdpBookmark
        {
            Host = host,
            Name = host.Equals("desktop-shoccll", StringComparison.OrdinalIgnoreCase) ? "Office desktop" : host,
            Username = UsernameBox.Text.Trim(),
            Folder = "Favorites"
        });
        await SaveBookmarksAsync();
    }

    private FrameworkElement MakeConnectionPlaceholder(string title, string detail, string status, SessionTab? reconnectTab = null)
    {
        var panel = new StackPanel { HorizontalAlignment = WpfHorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 500 };
        panel.Children.Add(new Border
        {
            Width = 52, Height = 52, CornerRadius = new CornerRadius(15), Background = new SolidColorBrush(WpfColor.FromRgb(37, 54, 90)),
            Child = new TextBlock { Text = status == "Connected" ? "✓" : "▣", Foreground = new SolidColorBrush(WpfColor.FromRgb(145, 171, 247)), FontSize = 24, HorizontalAlignment = WpfHorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        });
        panel.Children.Add(new TextBlock { Text = title, Foreground = WpfBrushes.White, FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = WpfHorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) });
        panel.Children.Add(new TextBlock { Text = detail, Foreground = new SolidColorBrush(WpfColor.FromRgb(154, 162, 178)), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0) });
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
            reconnectButton.Click += async (_, _) => await ReconnectSessionAsync(reconnectTab);
            panel.Children.Add(reconnectButton);
        }
        return panel;
    }

    private void SetSessionConnected(SessionTab tab, bool connected)
    {
        tab.IsConnected = connected;
        if (_sessionIndicators.TryGetValue(tab, out var indicator))
            indicator.Foreground = connected
                ? new SolidColorBrush(WpfColor.FromRgb(102, 213, 160))
                : new SolidColorBrush(WpfColor.FromRgb(154, 162, 178));
        UpdateSummary();
        UpdateSessionContentMargin();
    }

    private void SetSessionContent(SessionTab tab, FrameworkElement content)
    {
        tab.Content = content;
        if (_sessionItems.TryGetValue(tab, out var tabItem))
            tabItem.Content = content;
    }

    private void HandleSessionEnded(SessionTab tab, RdpActiveXHost rdpHost, string message)
    {
        if (tab.Content is not WindowsFormsHost { Child: RdpActiveXHost currentHost } || currentHost != rdpHost)
            return;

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
        }
    }

    private void ResizeRdpHost(RdpActiveXHost rdpHost, WindowsFormsHost hostView)
    {
        if (hostView.ActualWidth < 1 || hostView.ActualHeight < 1) return;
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
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowProc);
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
            if (source is System.Windows.Controls.Primitives.ButtonBase or TabItem)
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
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        UpdateSessionContentMargin();
    }

    private void UpdateSessionContentMargin()
    {
        var hasActiveSession = SessionsTabs.SelectedItem is TabItem { Tag: SessionTab session }
            && (session.IsConnected || session.IsConnecting);
        SessionContentPresenter.Margin = WindowState == WindowState.Normal && hasActiveSession
            ? new Thickness(8, 0, 8, 8)
            : new Thickness(0);
    }

    private void CloseSession_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SessionTab tab)
            RemoveSession(tab);
    }

    private void RemoveSession(SessionTab tab)
    {
        CloseSessionContent(tab);
        if (_sessionItems.Remove(tab, out var tabItem))
            SessionsTabs.Items.Remove(tabItem);
        _sessionIndicators.Remove(tab);
        _sessions.Remove(tab);
        if (_sessions.Count == 0) SessionsTabs.SelectedItem = ConnectionsTab;
        UpdateSummary();
    }

    private void CloseSessionContent(SessionTab tab)
    {
        if (_connectionWatchers.Remove(tab, out var watcher)) watcher.Stop();
        try
        {
            if (tab.Content is WindowsFormsHost { Child: RdpActiveXHost client })
            {
                client.DisconnectSession();
                client.Dispose();
            }
            if (tab.Content is WindowsFormsHost host) host.Dispose();
        }
        catch { /* Best-effort ActiveX teardown during tab close/window shutdown. */ }
        tab.Content = null;
        SetSessionConnected(tab, false);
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
        _bookmarks.Add(bookmark);
        await SaveBookmarksAsync();
        StatusText.Text = $"Saved bookmark · {bookmark.Label}";
    }

    private async void EditBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (BookmarksList.SelectedItem is not RdpBookmark current) return;
        var updated = PromptForBookmark(current);
        if (updated is null) return;
        current.Name = updated.Name;
        current.Host = updated.Host;
        current.Username = updated.Username;
        current.Port = updated.Port;
        current.Folder = updated.Folder;
        BookmarksList.Items.Refresh();
        await SaveBookmarksAsync();
    }

    private async void DeleteBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (BookmarksList.SelectedItem is not RdpBookmark selected) return;
        if (WpfMessageBox.Show(this, $"Delete bookmark '{selected.Label}'?", "Delete bookmark", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _bookmarks.Remove(selected);
        await SaveBookmarksAsync();
    }

    private RdpBookmark? PromptForBookmark(RdpBookmark? existing = null)
    {
        var dialog = new Window
        {
            Title = existing is null ? "Add bookmark" : "Edit bookmark", Owner = this, Width = 420, Height = 380,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = (WpfBrush)FindResource("PanelBrush"), Foreground = (WpfBrush)FindResource("TextBrush")
        };
        var grid = new Grid { Margin = new Thickness(22) };
        for (var i = 0; i < 10; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i % 2 == 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        var name = new WpfTextBox { Text = existing?.Name ?? "", Margin = new Thickness(0, 5, 0, 8) };
        var host = new WpfTextBox { Text = existing?.Host ?? HostBox.Text, Margin = new Thickness(0, 5, 0, 8) };
        var username = new WpfTextBox { Text = existing?.Username ?? UsernameBox.Text, Margin = new Thickness(0, 5, 0, 8) };
        var port = new WpfTextBox { Text = (existing?.Port ?? 3389).ToString(), Margin = new Thickness(0, 5, 0, 8) };
        AddField(grid, 0, "Display name", name); AddField(grid, 2, "Computer / host", host); AddField(grid, 4, "Username (optional)", username); AddField(grid, 6, "RDP port", port);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        var cancel = new WpfButton { Content = "Cancel", Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var save = new WpfButton { Content = "Save bookmark", Background = (WpfBrush)FindResource("AccentBrush"), BorderBrush = (WpfBrush)FindResource("AccentBrush"), IsDefault = true };
        buttons.Children.Add(cancel); buttons.Children.Add(save); Grid.SetRow(buttons, 9); grid.Children.Add(buttons);
        save.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        dialog.Content = grid;
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(host.Text)) return null;
        if (!int.TryParse(port.Text, out var portNumber) || portNumber is < 1 or > 65535)
        {
            WpfMessageBox.Show(this, "Enter a valid TCP port from 1 to 65535.", "Invalid port", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return new RdpBookmark { Id = existing?.Id ?? Guid.NewGuid(), Name = name.Text.Trim(), Host = host.Text.Trim(), Username = username.Text.Trim(), Port = portNumber, Folder = "Favorites" };
    }

    private static void AddField(Grid grid, int row, string label, System.Windows.Controls.Control control)
    {
        var caption = new TextBlock { Text = label, Foreground = WpfBrushes.LightGray, FontSize = 12 };
        Grid.SetRow(caption, row); grid.Children.Add(caption);
        Grid.SetRow(control, row + 1); grid.Children.Add(control);
    }

    private void BookmarkSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BookmarksList is null) return;
        var query = BookmarkSearch.Text.Trim();
        BookmarksList.ItemsSource = string.IsNullOrEmpty(query)
            ? _bookmarks
            : _bookmarks.Where(b => b.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || b.Host.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void BookmarksList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BookmarksList.SelectedItem is not RdpBookmark bookmark) return;
        HostBox.Text = bookmark.Host;
        UsernameBox.Text = bookmark.Username;
        HostBox.Focus();
        HostBox.SelectAll();
    }

    private void BookmarksList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (BookmarksList.SelectedItem is not RdpBookmark bookmark) return;
        _ = ConnectBookmarkAsync(bookmark);
    }

    private async Task ConnectBookmarkAsync(RdpBookmark bookmark)
    {
        SessionsTabs.SelectedItem = ConnectionsTab;
        HostBox.Text = bookmark.Host;
        UsernameBox.Text = bookmark.Username;
        await ConnectCurrentAsync();
    }

    private async Task SaveBookmarksAsync()
    {
        try { await _bookmarkStore.SaveAsync(_bookmarks); }
        catch (Exception ex) { StatusText.Text = $"Could not save bookmarks: {ex.Message}"; }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        await SaveBookmarksAsync();
        foreach (var tab in _sessions.ToArray()) CloseSessionContent(tab);
    }
}
