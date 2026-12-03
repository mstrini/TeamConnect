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
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly Dictionary<SessionTab, DispatcherTimer> _connectionWatchers = [];
    private bool _ready;

    public MainWindow()
    {
        InitializeComponent();
        SessionsTabs.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler(TitleBar_MouseLeftButtonDown), true);
        SessionsTabs.ItemsSource = _sessions;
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
        AddSession("New connection");
        if (_bookmarks.Count == 0)
        {
            _bookmarks.Add(new RdpBookmark { Name = "Office desktop", Host = "desktop-shoccll", Folder = "Favorites" });
            await SaveBookmarksAsync();
        }
        UpdateSummary();
    }

    private void AddSession(string title)
    {
        var tab = new SessionTab { Title = title };
        _sessions.Add(tab);
        SessionsTabs.SelectedItem = tab;
        UpdateSummary();
    }

    private void NewSession_Click(object sender, RoutedEventArgs e)
    {
        HostBox.Clear();
        UsernameBox.Clear();
        PasswordBox.Clear();
        AddSession("New connection");
        UpdateHostPlaceholder();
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

        var tab = SessionsTabs.SelectedItem as SessionTab;
        if (tab is null)
        {
            AddSession("New connection");
            tab = SessionsTabs.SelectedItem as SessionTab;
        }

        if (tab is null) return;
        var selectedBookmark = BookmarksList.SelectedItem as RdpBookmark;
        if (selectedBookmark is not null && string.Equals(selectedBookmark.Host, host, StringComparison.OrdinalIgnoreCase))
            tab.Port = selectedBookmark.Port;
        else
            tab.Port = 3389;
        CloseSessionContent(tab);
        tab.Title = host;
        tab.Content = MakeConnectionPlaceholder("Checking RDP service…", $"Testing {host}:3389", "Connecting");
        SessionsTabs.Items.Refresh();
        SessionHint.Text = $"Checking {host}:{tab.Port}";
        StatusText.Text = $"Checking RDP availability on {host}:{tab.Port}…";

        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(host, tab.Port, timeout.Token);

            var ax = new RdpActiveXHost();
            ax.LoginCompleted += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ax.ResizeRemoteDesktop));
            ax.ResizeDiagnostics += (_, message) => Dispatcher.BeginInvoke(new Action(() => StatusText.Text = message));
            var hostView = new WindowsFormsHost { Child = ax, Background = WpfBrushes.Black, HorizontalAlignment = WpfHorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0) };
            tab.Content = hostView;
            ShowTabContent(tab);
            SessionsTabs.Items.Refresh();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            hostView.UpdateLayout();
            ax.PerformLayout();
            ax.ResizeRemoteDesktop();
            tab.IsConnected = false;
            StatusText.Text = "Starting the Windows Remote Desktop client…";
            var password = PasswordBox.Password;
            var username = UsernameBox.Text.Trim();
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
            ax.ConnectTo(host, tab.Port, username, password, Math.Max(640, ax.Width), Math.Max(480, ax.Height));
            PasswordBox.Clear();
            SessionHint.Text = $"Connecting to {host}";
            var watcher = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            var elapsed = 0;
            watcher.Tick += (_, _) =>
            {
                elapsed++;
                try
                {
                    if (ax.ConnectionState == 1)
                    {
                        tab.IsConnected = true;
                        watcher.Stop();
                        _connectionWatchers.Remove(tab);
                        SessionHint.Text = $"Connected to {host}";
                        StatusText.Text = $"RDP session connected · {host}";
                        PageSubtitle.Text = "Interactive Remote Desktop session";
                        UpdateSummary();
                    }
                    else if (ax.ConnectionState == 0 || elapsed >= 45)
                    {
                        watcher.Stop();
                        _connectionWatchers.Remove(tab);
                        tab.IsConnected = false;
                        SessionHint.Text = $"RDP connection failed · {host}";
                        PageSubtitle.Text = "RDP connection failed";
                        StatusText.Text = elapsed >= 45 ? $"Timed out waiting for RDP authentication · {host}" : $"RDP could not connect · {host}";
                        UpdateSummary();
                    }
                }
                catch
                {
                    watcher.Stop();
                    _connectionWatchers.Remove(tab);
                }
            };
            _connectionWatchers[tab] = watcher;
            watcher.Start();
            await SaveBookmarkForConnectionAsync(host);
        }
        catch (OperationCanceledException)
        {
            tab.Content = MakeConnectionPlaceholder("RDP host did not respond", $"Timed out checking {host}:{tab.Port}. Check VPN/firewall and try again.", "Unavailable");
            SessionHint.Text = "RDP service unavailable";
            StatusText.Text = $"Timed out connecting to {host}:{tab.Port}.";
        }
        catch (Exception ex)
        {
            CloseSessionContent(tab);
            tab.Content = MakeConnectionPlaceholder("Could not start RDP", ex.Message, "Connection error");
            ShowTabContent(tab);
            SessionHint.Text = "Connection failed";
            StatusText.Text = $"RDP error · {ex.GetType().Name}: {ex.Message}";
        }

        UpdateSummary();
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

    private static FrameworkElement MakeConnectionPlaceholder(string title, string detail, string status)
    {
        var panel = new StackPanel { HorizontalAlignment = WpfHorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 500 };
        panel.Children.Add(new Border
        {
            Width = 52, Height = 52, CornerRadius = new CornerRadius(15), Background = new SolidColorBrush(WpfColor.FromRgb(37, 54, 90)),
            Child = new TextBlock { Text = status == "Connected" ? "✓" : "▣", Foreground = new SolidColorBrush(WpfColor.FromRgb(145, 171, 247)), FontSize = 24, HorizontalAlignment = WpfHorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        });
        panel.Children.Add(new TextBlock { Text = title, Foreground = WpfBrushes.White, FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = WpfHorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) });
        panel.Children.Add(new TextBlock { Text = detail, Foreground = new SolidColorBrush(WpfColor.FromRgb(154, 162, 178)), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0) });
        return panel;
    }

    private void SessionsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != SessionsTabs) return;
        var tab = SessionsTabs.SelectedItem as SessionTab;
        if (tab is null) return;
        ShowTabContent(tab);
        if (tab.Content is null)
        {
            EmptyState.Visibility = Visibility.Visible;
            PageTitle.Text = "Connect to a desktop";
            PageSubtitle.Text = "Start a remote session or choose a saved connection.";
            SessionHint.Text = "No active session";
            return;
        }

        PageTitle.Text = tab.Title;
        PageSubtitle.Text = tab.IsConnected ? "Interactive Remote Desktop session" : "Remote session in progress";
        SessionHint.Text = tab.IsConnected ? $"Connected to {tab.Title}" : $"Session · {tab.Title}";
        HostBox.Text = tab.Title == "New connection" ? "" : tab.Title;
        UpdateHostPlaceholder();
        UpdateSummary();
    }

    private void ShowTabContent(SessionTab tab)
    {
        SessionHost.Children.Clear();
        if (tab.Content is UIElement content)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            SessionHost.Children.Add(content);
            if (tab.Content is WindowsFormsHost { Child: RdpActiveXHost rdpHost })
            {
                SessionHost.SizeChanged -= SessionHost_SizeChanged;
                SessionHost.SizeChanged += SessionHost_SizeChanged;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => ResizeRdpHost(rdpHost)));
            }
        }
        else
        {
            EmptyState.Visibility = Visibility.Visible;
        }
    }

    private void SessionHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SessionsTabs.SelectedItem is SessionTab { Content: WindowsFormsHost { Child: RdpActiveXHost rdpHost } })
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => ResizeRdpHost(rdpHost)));
    }

    private void ResizeRdpHost(RdpActiveXHost rdpHost)
    {
        if (SessionHost.ActualWidth < 1 || SessionHost.ActualHeight < 1) return;
        var dpi = VisualTreeHelper.GetDpi(SessionHost);
        var width = Math.Max(640, (int)(SessionHost.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(480, (int)(SessionHost.ActualHeight * dpi.DpiScaleY));
        if (rdpHost.Width != width || rdpHost.Height != height)
            rdpHost.Size = new System.Drawing.Size(width, height);
        rdpHost.PerformLayout();
        rdpHost.ResizeRemoteDesktop();
    }

    private void HostBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateHostPlaceholder();

    private void UpdateHostPlaceholder()
    {
        var tab = SessionsTabs?.SelectedItem as SessionTab;
        if (tab is null || tab.Content is null) return;
        var enteredHost = HostBox?.Text.Trim();
        if (string.IsNullOrEmpty(enteredHost) || string.Equals(enteredHost, tab.Title, StringComparison.OrdinalIgnoreCase))
        {
            PageTitle.Text = tab.Title;
            PageSubtitle.Text = tab.IsConnected ? "Interactive Remote Desktop session" : "Remote session in progress";
            return;
        }
        PageTitle.Text = enteredHost;
        PageSubtitle.Text = "Press Connect to open this computer in the selected tab";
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

    private void Window_StateChanged(object? sender, EventArgs e) => MaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";

    private void CloseSession_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SessionTab tab)
            RemoveSession(tab);
    }

    private void RemoveSession(SessionTab tab)
    {
        CloseSessionContent(tab);
        _sessions.Remove(tab);
        if (_sessions.Count == 0) AddSession("New connection");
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
        catch { /* Best-effort ActiveX teardown during tab close/reconnect. */ }
        tab.Content = null;
        tab.IsConnected = false;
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
        if (SessionsTabs.SelectedItem is not SessionTab current || current.Content is not null) AddSession(bookmark.Label);
        HostBox.Text = bookmark.Host;
        UsernameBox.Text = bookmark.Username;
        _ = ConnectBookmarkAsync(bookmark);
    }

    private async Task ConnectBookmarkAsync(RdpBookmark bookmark)
    {
        if (SessionsTabs.SelectedItem is SessionTab tab)
        {
            tab.Title = bookmark.Label;
            tab.Port = bookmark.Port;
            await ConnectCurrentAsync();
        }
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
