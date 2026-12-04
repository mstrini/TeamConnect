using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using WpfButton = System.Windows.Controls.Button;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace TeamConnect.Client;

internal sealed class FullScreenOverlayWindow : Window
{
    private const double ToolbarWidth = 520;
    private const double ToolbarHeight = 42;
    private readonly Forms.Screen _screen;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _revealTimer;
    private readonly DockPanel _toolbar;
    private readonly WpfButton _pinButton;
    private int? _leftPx;
    private bool _isPinned = true;

    public event EventHandler? MinimizeRequested;
    public event EventHandler? ExitRequested;

    public FullScreenOverlayWindow(Window owner, Forms.Screen screen, string sessionTitle, string host)
    {
        Owner = owner;
        _screen = screen;
        Title = "RDP full-screen controls";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Width = ToolbarWidth;
        Height = ToolbarHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var title = string.Equals(sessionTitle, host, StringComparison.OrdinalIgnoreCase)
            ? host
            : $"{sessionTitle} · {host}";
        _toolbar = new DockPanel
        {
            LastChildFill = true,
            Height = ToolbarHeight,
            Background = new SolidColorBrush(WpfColor.FromRgb(25, 29, 39)),
            ClipToBounds = true
        };
        var buttons = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _pinButton = CreateButton("Unpin", (_, _) => TogglePinned(), 62);
        _pinButton.ToolTip = "Unpin: hide after moving the pointer away";
        buttons.Children.Add(_pinButton);
        buttons.Children.Add(CreateButton("−", (_, _) => MinimizeRequested?.Invoke(this, EventArgs.Empty), 40));
        buttons.Children.Add(CreateButton("Exit", (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty), 52));
        DockPanel.SetDock(buttons, Dock.Right);
        _toolbar.Children.Add(buttons);

        var titleArea = new Border
        {
            Background = WpfBrushes.Transparent,
            Cursor = WpfCursors.SizeAll,
            Padding = new Thickness(12, 0, 8, 0),
            Child = new TextBlock
            {
                Text = title,
                Foreground = WpfBrushes.White,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = title
            }
        };
        titleArea.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            e.Handled = true;
            DragMove();
            RememberAndClampPosition();
        };
        _toolbar.Children.Add(titleArea);
        Content = _toolbar;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_isPinned && !IsMouseOver)
                Hide();
        };
        _revealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _revealTimer.Tick += (_, _) => RevealAtTopEdge();
        MouseEnter += (_, _) => _hideTimer.Stop();
        MouseLeave += (_, _) => ScheduleHide();
        SourceInitialized += (_, _) => PositionOnScreen();
        Closed += (_, _) =>
        {
            _hideTimer.Stop();
            _revealTimer.Stop();
        };
    }

    private static WpfButton CreateButton(string label, RoutedEventHandler onClick, double width)
    {
        var button = new WpfButton
        {
            Content = label,
            Width = width,
            Height = 32,
            Margin = new Thickness(2),
            Padding = new Thickness(5, 2, 5, 2),
            Background = new SolidColorBrush(WpfColor.FromRgb(48, 57, 75)),
            Foreground = WpfBrushes.White,
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(82, 96, 123)),
            BorderThickness = new Thickness(1),
            FontSize = 11,
            Cursor = WpfCursors.Hand
        };
        button.Click += onClick;
        return button;
    }

    public void ShowOnScreen()
    {
        if (!IsVisible)
            Show();
        PositionOnScreen();
        _revealTimer.Start();
    }

    public void HideForOwnerMinimized()
    {
        _hideTimer.Stop();
        _revealTimer.Stop();
        Hide();
    }

    private void TogglePinned()
    {
        _isPinned = !_isPinned;
        _pinButton.Content = _isPinned ? "Unpin" : "Pin";
        _pinButton.ToolTip = _isPinned
            ? "Unpin: hide after moving the pointer away"
            : "Pin: keep the toolbar visible";
        if (_isPinned)
            _hideTimer.Stop();
        else
            ScheduleHide();
    }

    private void ScheduleHide()
    {
        if (_isPinned || !IsVisible) return;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void RevealAtTopEdge()
    {
        if (_isPinned || IsVisible) return;
        var pointer = Forms.Cursor.Position;
        var bounds = _screen.Bounds;
        if (pointer.X < bounds.Left || pointer.X >= bounds.Right || pointer.Y > bounds.Top + 2)
            return;

        Show();
        PositionOnScreen();
        ScheduleHide();
    }

    private void RememberAndClampPosition()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!NativeWindowMethods.TryGetActualWindowBounds(handle, out var current))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());

        var bounds = _screen.Bounds;
        var left = Math.Clamp(current.Left, bounds.Left, bounds.Right - current.Width);
        _leftPx = left;
        if (left != current.Left && !NativeWindowMethods.SetWindowBounds(handle, left, bounds.Top, current.Width, current.Height))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    }

    private void PositionOnScreen()
    {
        if (!IsLoaded && !IsVisible)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (int)Math.Ceiling(Width * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(Height * dpi.DpiScaleY);
        var bounds = _screen.Bounds;
        var left = _leftPx ?? bounds.Left + (bounds.Width - width) / 2;
        left = Math.Clamp(left, bounds.Left, bounds.Right - width);
        _leftPx = left;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero && !NativeWindowMethods.SetWindowBounds(handle, left, bounds.Top, width, height))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    }
}
