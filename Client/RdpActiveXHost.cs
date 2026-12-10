using AxMSTSCLib;
using Forms = System.Windows.Forms;

namespace TeamConnect.Client;

/// <summary>Hosts the Windows RDP Client 9 ActiveX control with its generated, versioned COM interop.</summary>
internal sealed class RdpActiveXHost : AxMsRdpClient9NotSafeForScripting
{
    private readonly Forms.Timer _resizeTimer;
    private int _lastDisplayWidth;
    private int _lastDisplayHeight;
    private int _lastRequestedWidth;
    private int _lastRequestedHeight;
    private int _resizeRetriesRemaining;
    private bool _loginCompleted;
    private bool _backgroundInput;

    /// <summary>
    /// Background input lets the keep-alive nudge reach the session while TeamConnect or its tab is in the background.
    /// It is on only for sessions kept active: with it, the control also passes mouse input on while hidden, for
    /// example when this computer is locked and unlocked, which resets the remote session's idle time.
    /// Returns false if the control refuses the change while connected.
    /// </summary>
    public bool SetBackgroundInput(bool enabled)
    {
        _backgroundInput = enabled;
        if (!IsHandleCreated) return true;
        try
        {
            AdvancedSettings9.allowBackgroundInput = enabled ? 1 : 0;
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or AxHost.InvalidActiveXStateException)
        {
            ResizeDiagnostics?.Invoke(this, $"Background input change refused · 0x{ex.HResult:X8}");
            return false;
        }
    }
    private int _keyboardHookPreference = 2;
    private bool _isFullScreen;

    public event EventHandler? LoginCompleted;
    public event EventHandler<string>? ResizeDiagnostics;
    /// <summary>
    /// Whether the session is on screen. A session in a background tab or a minimized window keeps its resolution:
    /// changing it there (for example when monitors are rearranged on unlock) is not needed, and a renegotiation
    /// counts as input on the remote PC. The resolution follows when the session is shown again.
    /// </summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<bool>? IsShown { get; set; }
    public event EventHandler<string>? SessionEnded;
    public event Action<object?, Forms.Keys>? FullScreenShortcutPressed;

    public RdpActiveXHost()
    {
        Dock = Forms.DockStyle.Fill;
        Size = new System.Drawing.Size(1280, 800);
        Margin = Forms.Padding.Empty;
        _resizeTimer = new Forms.Timer { Interval = 350 };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (!_loginCompleted)
            {
                ResizeDiagnostics?.Invoke(this, "Resize waiting for RDP login completion");
                return;
            }
            if (IsShown?.Invoke() == false)
            {
                _resizeRetriesRemaining = 0;
                return;
            }
            if (Connected != 1)
            {
                ResizeDiagnostics?.Invoke(this, $"Resize waiting for connected state · state={Connected}");
                if (_resizeRetriesRemaining > 0)
                {
                    _resizeRetriesRemaining--;
                    _resizeTimer.Start();
                }
                return;
            }
            if (!TryApplyRemoteResolution() && _resizeRetriesRemaining > 0)
            {
                _resizeRetriesRemaining--;
                _resizeTimer.Start();
            }
            else
            {
                _resizeRetriesRemaining = 0;
            }
        };
        OnLoginComplete += RdpActiveXHost_OnLoginComplete;
        OnRemoteDesktopSizeChange += RdpActiveXHost_OnRemoteDesktopSizeChange;
        OnDisconnected += RdpActiveXHost_OnDisconnected;
        OnFatalError += RdpActiveXHost_OnFatalError;
    }

    protected override void OnLayout(Forms.LayoutEventArgs e)
    {
        base.OnLayout(e);
        ResizeRemoteDesktop();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        ResizeRemoteDesktop();
    }

    public void ResizeRemoteDesktop()
    {
        if (!IsHandleCreated || ClientSize.Width < 200 || ClientSize.Height < 120) return;

        var width = Math.Clamp(ClientSize.Width, 640, 8192);
        var height = Math.Clamp(ClientSize.Height, 480, 8192);
        if (_loginCompleted && Connected == 1)
        {
            if (IsShown?.Invoke() == false) return;
            _resizeRetriesRemaining = Math.Max(_resizeRetriesRemaining, 10);
            _resizeTimer.Stop();
            _resizeTimer.Start();
            return;
        }

        if (Connected == 0)
        {
            DesktopWidth = width;
            DesktopHeight = height;
        }
    }

    private void RdpActiveXHost_OnRemoteDesktopSizeChange(object sender, AxMSTSCLib.IMsTscAxEvents_OnRemoteDesktopSizeChangeEvent e)
    {
        _lastDisplayWidth = e.width;
        _lastDisplayHeight = e.height;
        _lastRequestedWidth = 0;
        _lastRequestedHeight = 0;
        ResizeDiagnostics?.Invoke(this, $"Remote desktop resized · {e.width}×{e.height}");

        var targetWidth = Math.Clamp(ClientSize.Width, 640, 8192);
        var targetHeight = Math.Clamp(ClientSize.Height, 480, 8192);
        if (_loginCompleted && Connected == 1 && (targetWidth != e.width || targetHeight != e.height))
        {
            _resizeRetriesRemaining = Math.Max(_resizeRetriesRemaining, 10);
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
        else
        {
            _resizeRetriesRemaining = 0;
            _resizeTimer.Stop();
        }
    }

    private void RdpActiveXHost_OnDisconnected(object sender, AxMSTSCLib.IMsTscAxEvents_OnDisconnectedEvent e)
    {
        if (!_disconnecting)
            SessionEnded?.Invoke(this, $"Remote desktop disconnected (reason {e.discReason}, 0x{e.discReason:X8}).");
    }

    private void RdpActiveXHost_OnFatalError(object sender, AxMSTSCLib.IMsTscAxEvents_OnFatalErrorEvent e)
    {
        if (!_disconnecting)
            SessionEnded?.Invoke(this, $"The Remote Desktop client reported a fatal error (code {e.errorCode}, 0x{e.errorCode:X8}).");
    }

    private bool _disconnecting;

    private void RdpActiveXHost_OnLoginComplete(object? sender, EventArgs e)
    {
        if (_loginCompleted) return;
        _loginCompleted = true;
        ResizeDiagnostics?.Invoke(this, $"RDP login complete · control={Width}×{Height}, desktop={DesktopWidth}×{DesktopHeight}");
        LoginCompleted?.Invoke(this, EventArgs.Empty);
        InputWindowWatcher.Attach(ref _inputWatcher, Handle);
        // IMsRdpClient9 can return E_UNEXPECTED during login negotiation; retry briefly afterwards.
        _resizeRetriesRemaining = 10;
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private bool TryApplyRemoteResolution()
    {
        var width = Math.Clamp(ClientSize.Width, 640, 8192);
        var height = Math.Clamp(ClientSize.Height, 480, 8192);
        if (width == _lastDisplayWidth && height == _lastDisplayHeight) return true;
        if (width == _lastRequestedWidth && height == _lastRequestedHeight) return true;

        try
        {
            try
            {
                UpdateSessionDisplaySettings((uint)width, (uint)height, 0, 0, 0, 100, 100);
                _lastRequestedWidth = width;
                _lastRequestedHeight = height;
                ResizeDiagnostics?.Invoke(this, $"RDP display-control resize requested · {width}×{height}");
                return true;
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                ResizeDiagnostics?.Invoke(this, $"Display-control resize unavailable · 0x{ex.HResult:X8}; trying reconnect");
            }

            // IMsRdpClient8::Reconnect is the compatibility path for servers without display control.
            var status = Reconnect((uint)width, (uint)height);
            if (status != MSTSCLib.ControlReconnectStatus.controlReconnectStarted)
            {
                ResizeDiagnostics?.Invoke(this, $"Resize waiting for RDP reconnect · {width}×{height}");
                return false;
            }

            _lastRequestedWidth = width;
            _lastRequestedHeight = height;
            ResizeDiagnostics?.Invoke(this, $"RDP resize renegotiation started · {width}×{height}");
            return true;
        }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x8000FFFF)
        {
            ResizeDiagnostics?.Invoke(this, $"Resize pending · 0x{ex.HResult:X8}");
            return false;
        }
        catch (Exception ex)
        {
            ResizeDiagnostics?.Invoke(this, $"Resize failed · {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            _resizeRetriesRemaining = 0;
            return true;
        }
    }

    public void ConnectTo(string host, int port, string username, string password, int width, int height, string gatewayHost, int gatewayUsageMethod, bool redirectClipboard, int keyboardHookMode)
    {
        width = Math.Clamp(width, 640, 8192);
        height = Math.Clamp(height, 480, 8192);
        Size = new System.Drawing.Size(width, height);
        DesktopWidth = width;
        DesktopHeight = height;
        Server = host;
        UserName = username;
        ColorDepth = 32;
        AdvancedSettings9.RDPPort = port;
        AdvancedSettings9.EnableCredSspSupport = true;
        AdvancedSettings9.AuthenticationLevel = 2;
        AdvancedSettings9.SmartSizing = false;
        AdvancedSettings9.RedirectClipboard = redirectClipboard;
        // Keyboard input goes to the session right after connecting, without clicking into it first.
        AdvancedSettings9.GrabFocusOnConnect = true;
        AdvancedSettings9.allowBackgroundInput = _backgroundInput ? 1 : 0;
        // Network keep-alive: stops firewalls and VPNs from dropping a quiet connection (does not count as user input).
        AdvancedSettings9.keepAliveInterval = 60000;
        _keyboardHookPreference = Math.Clamp(keyboardHookMode, 0, 2);
        _isFullScreen = false;
        ApplyKeyboardHookMode();
        TransportSettings4.GatewayHostname = gatewayHost;
        TransportSettings4.GatewayUsageMethod = string.IsNullOrWhiteSpace(gatewayHost) ? 0u : (uint)Math.Clamp(gatewayUsageMethod, 1, 3);
        TransportSettings4.GatewayProfileUsageMethod = 1u;
        _lastDisplayWidth = 0;
        _lastDisplayHeight = 0;
        _lastRequestedWidth = 0;
        _lastRequestedHeight = 0;
        _loginCompleted = false;
        _resizeRetriesRemaining = 0;
        if (!string.IsNullOrEmpty(password)) AdvancedSettings9.ClearTextPassword = password;
        Connect();
    }

    public int ConnectionState => Connected;

    public void SetFullScreen(bool fullScreen)
    {
        _isFullScreen = fullScreen;
        ApplyKeyboardHookMode();
    }

    private void ApplyKeyboardHookMode()
    {
        var mode = _keyboardHookPreference == 2
            ? (_isFullScreen ? 1 : 0)
            : _keyboardHookPreference;
        SecuredSettings3.KeyboardHookMode = mode;
    }

    protected override bool ProcessCmdKey(ref Forms.Message msg, Forms.Keys keyData)
    {
        var key = keyData & Forms.Keys.KeyCode;
        if (key == Forms.Keys.F11 || (key == Forms.Keys.Escape && _isFullScreen))
        {
            FullScreenShortcutPressed?.Invoke(this, key);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>
    /// Sends a minimal input to the remote session so the server does not end it as idle: a short Shift key press,
    /// alternating left and right (Shift alone types nothing), and, while the session is visible, a 1 px mouse move
    /// at the last position of the user's mouse in the session.
    /// <paramref name="hidden"/> is true while the window is minimized or the session's tab is not selected: the control's
    /// window is then hidden and drops repeated mouse moves, so only the key is sent, both as a window message and
    /// through the control's SendKeys (which may need the keyboard focus, so it is not relied on alone).
    /// Returns a short description of what was sent, or null if nothing could be sent.
    /// </summary>
    public string? NudgeSession(bool hidden)
    {
        if (!IsHandleCreated || Connected != 1) return null;
        const int leftShiftScanCode = 0x2A, rightShiftScanCode = 0x36;
        _nudgeRightShift = !_nudgeRightShift;
        var shiftScanCode = _nudgeRightShift ? rightShiftScanCode : leftShiftScanCode;
        var sent = new List<string>();
        try
        {
            var inputWindow = InputWindowWatcher.Attach(ref _inputWatcher, Handle);
            if (inputWindow != IntPtr.Zero)
            {
                if (!hidden)
                {
                    var (x, y) = _inputWatcher!.LastPosition ?? (ClientSize.Width / 2, ClientSize.Height / 2);
                    // One move per nudge, alternating between the position and 1 px to the right: the control drops a
                    // move to the position it sent last.
                    _nudgeOffset = _nudgeOffset == 0 ? 1 : 0;
                    _inputWatcher.PostMouseMove(x + _nudgeOffset, y);
                    sent.Add("mouse");
                }
                const int vkShift = 0x10;
                _inputWatcher!.PostKey(new Services.KeyStroke(vkShift, shiftScanCode, false, false));
                _inputWatcher.PostKey(new Services.KeyStroke(vkShift, shiftScanCode, false, true));
                sent.Add(_nudgeRightShift ? "right Shift" : "left Shift");
            }

            if (hidden && GetOcx() is MSTSCLib.IMsRdpClientNonScriptable input)
            {
                var keyUp = false;
                var scanCode = shiftScanCode;
                input.SendKeys(1, ref keyUp, ref scanCode);
                keyUp = true;
                input.SendKeys(1, ref keyUp, ref scanCode);
                if (sent.Count == 0) sent.Add(_nudgeRightShift ? "right Shift" : "left Shift");
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            System.Diagnostics.Debug.WriteLine($"Keep-alive nudge failed: {ex.Message}");
        }
        return sent.Count > 0 ? string.Join(" + ", sent) : null;
    }

    /// <summary>
    /// Types key strokes (scan codes, see KeystrokePlanner) into the remote session as real keyboard input, but only
    /// while this control has the keyboard focus in the foreground window: otherwise the keys would go to another
    /// program, so nothing is sent and false is returned. Real input is used because the control reconciles Shift, Ctrl
    /// and Alt with this computer's keyboard state: posted window messages and its own SendKeys lose the modifiers.
    /// </summary>
    public bool TypeKeyStrokes(IReadOnlyList<Services.KeyStroke> strokes)
    {
        if (!IsHandleCreated || Connected != 1 || !HasKeyboardFocus()) return false;
        return SendInput(strokes);
    }

    /// <summary>Releases keys (key-up strokes) wherever the focus is now, so that no modifier stays pressed.</summary>
    public void ReleaseKeys(IReadOnlyList<Services.KeyStroke> keyUps) =>
        SendInput(keyUps.Where(stroke => stroke.KeyUp).ToList());

    private static bool SendInput(IReadOnlyList<Services.KeyStroke> strokes)
    {
        if (strokes.Count == 0) return true;
        var inputs = new KeyboardNativeMethods.Input[strokes.Count];
        for (var index = 0; index < strokes.Count; index++)
        {
            var stroke = strokes[index];
            var flags = KeyboardNativeMethods.KeyEventScanCode;
            if (stroke.Extended) flags |= KeyboardNativeMethods.KeyEventExtendedKey;
            if (stroke.KeyUp) flags |= KeyboardNativeMethods.KeyEventKeyUp;
            inputs[index] = new KeyboardNativeMethods.Input
            {
                Type = KeyboardNativeMethods.InputKeyboard,
                Keyboard = new KeyboardNativeMethods.KeyboardInput { ScanCode = (ushort)stroke.ScanCode, Flags = flags }
            };
        }
        return KeyboardNativeMethods.SendInput((uint)inputs.Length, inputs, System.Runtime.InteropServices.Marshal.SizeOf<KeyboardNativeMethods.Input>()) == inputs.Length;
    }

    /// <summary>True while the keyboard focus of the foreground window is in this control (or its input window).</summary>
    public bool HasKeyboardFocus()
    {
        var foreground = KeyboardNativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;
        var info = new KeyboardNativeMethods.GuiThreadInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<KeyboardNativeMethods.GuiThreadInfo>() };
        var thread = KeyboardNativeMethods.GetWindowThreadProcessId(foreground, out _);
        if (!KeyboardNativeMethods.GetGUIThreadInfo(thread, ref info) || info.Focus == IntPtr.Zero) return false;
        return info.Focus == Handle || KeyboardNativeMethods.IsChild(Handle, info.Focus);
    }

    private static class KeyboardNativeMethods
    {
        public const uint InputKeyboard = 1;
        public const uint KeyEventExtendedKey = 0x0001, KeyEventKeyUp = 0x0002, KeyEventScanCode = 0x0008;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct KeyboardInput
        {
            public ushort VirtualKey;
            public ushort ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        // INPUT is a union; its size is that of the largest member (MOUSEINPUT), so the keyboard part is padded.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct Input
        {
            public uint Type;
            public KeyboardInput Keyboard;
            private readonly long _padding;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct GuiThreadInfo
        {
            public int Size;
            public uint Flags;
            public IntPtr Active;
            public IntPtr Focus;
            public IntPtr Capture;
            public IntPtr MenuOwner;
            public IntPtr MoveSize;
            public IntPtr Caret;
            public int CaretLeft, CaretTop, CaretRight, CaretBottom;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint count, Input[] inputs, int size);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool IsChild(IntPtr parent, IntPtr window);
    }

    private int _nudgeOffset;
    private bool _nudgeRightShift;
    private InputWindowWatcher? _inputWatcher;

    /// <summary>Watches the RDP control's input window to know where the user's mouse last was in the session.</summary>
    private sealed class InputWindowWatcher : Forms.NativeWindow
    {
        private const int WmMouseMove = 0x0200;
        private IntPtr _lastPosted = -1;

        public (int X, int Y)? LastPosition { get; private set; }

        /// <summary>Returns the current input window, (re)attaching the watcher if the control recreated it.</summary>
        public static IntPtr Attach(ref InputWindowWatcher? watcher, IntPtr controlHandle)
        {
            if (watcher is { Handle: var current } && current != IntPtr.Zero && IsWindow(current))
                return current;
            var inputWindow = FindInputWindow(controlHandle);
            if (inputWindow == IntPtr.Zero) return IntPtr.Zero;
            watcher?.ReleaseHandle();
            watcher = new InputWindowWatcher();
            watcher.AssignHandle(inputWindow);
            return inputWindow;
        }

        public void PostMouseMove(int x, int y)
        {
            _lastPosted = (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
            PostMessage(Handle, WmMouseMove, IntPtr.Zero, _lastPosted);
        }

        /// <summary>Posts a WM_KEYDOWN or WM_KEYUP as the keyboard would send it: the control forwards its scan code.</summary>
        public void PostKey(Services.KeyStroke stroke)
        {
            const int wmKeyDown = 0x0100, wmKeyUp = 0x0101;
            var lParam = 1 | (stroke.ScanCode & 0xFF) << 16;                        // repeat count 1, scan code
            if (stroke.Extended) lParam |= 1 << 24;
            if (stroke.KeyUp) lParam |= 1 << 30 | unchecked((int)0x80000000);       // previous state down, transition up
            PostMessage(Handle, stroke.KeyUp ? wmKeyUp : wmKeyDown, stroke.VirtualKey, lParam);
        }

        protected override void WndProc(ref Forms.Message m)
        {
            // Our own nudge must not move the remembered position, or the next nudge would repeat it.
            if (m.Msg == WmMouseMove && m.LParam == _lastPosted)
            {
                _lastPosted = -1;
            }
            else if (m.Msg == WmMouseMove)
            {
                var packed = (int)(long)m.LParam;
                LastPosition = ((short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF));
            }
            base.WndProc(ref m);
        }

        private static IntPtr FindInputWindow(IntPtr root)
        {
            var found = IntPtr.Zero;
            EnumChildWindows(root, (window, _) =>
            {
                var name = new System.Text.StringBuilder(64);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() != "IHWindowClass") return true;
                found = window;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int capacity);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr window);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    }

    public void DisconnectSession()
    {
        _disconnecting = true;
        _resizeTimer.Stop();
        try { if (Connected != 0) Disconnect(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _resizeTimer.Stop();
            _resizeTimer.Dispose();
            _inputWatcher?.ReleaseHandle();
            _inputWatcher = null;
            OnLoginComplete -= RdpActiveXHost_OnLoginComplete;
            OnRemoteDesktopSizeChange -= RdpActiveXHost_OnRemoteDesktopSizeChange;
            OnDisconnected -= RdpActiveXHost_OnDisconnected;
            OnFatalError -= RdpActiveXHost_OnFatalError;
        }
        base.Dispose(disposing);
    }
}
