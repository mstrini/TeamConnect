using AxMSTSCLib;
using Forms = System.Windows.Forms;

namespace EasyConnect.Poc;

/// <summary>Hosts the Windows RDP Client 9 ActiveX control with its generated, versioned COM interop.</summary>
internal sealed class RdpActiveXHost : AxMsRdpClient9NotSafeForScripting
{
    private readonly Forms.Timer _resizeTimer;
    private int _lastDisplayWidth;
    private int _lastDisplayHeight;
    private int _resizeRetriesRemaining;
    private bool _loginCompleted;

    public event EventHandler? LoginCompleted;
    public event EventHandler<string>? ResizeDiagnostics;

    public RdpActiveXHost()
    {
        Dock = Forms.DockStyle.Fill;
        Size = new System.Drawing.Size(1280, 800);
        Margin = Forms.Padding.Empty;
        _resizeTimer = new Forms.Timer { Interval = 350 };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (!_loginCompleted || Connected != 1)
            {
                ResizeDiagnostics?.Invoke(this, $"Resize skipped · login={_loginCompleted}, state={Connected}");
                return;
            }
            if (!TryApplyRemoteResolution() && _resizeRetriesRemaining > 0)
            {
                _resizeRetriesRemaining--;
                _resizeTimer.Start();
            }
        };
        OnLoginComplete += RdpActiveXHost_OnLoginComplete;
        OnRemoteDesktopSizeChange += RdpActiveXHost_OnRemoteDesktopSizeChange;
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

        if (_loginCompleted && Connected == 2)
        {
            _resizeRetriesRemaining = 0;
            _resizeTimer.Stop();
            _resizeTimer.Start();
            return;
        }

        if (Connected == 0)
        {
            DesktopWidth = Math.Clamp(ClientSize.Width, 640, 8192);
            DesktopHeight = Math.Clamp(ClientSize.Height, 480, 8192);
        }
    }

    private void RdpActiveXHost_OnRemoteDesktopSizeChange(object sender, AxMSTSCLib.IMsTscAxEvents_OnRemoteDesktopSizeChangeEvent e)
    {
        _resizeRetriesRemaining = 0;
        _lastDisplayWidth = e.width;
        _lastDisplayHeight = e.height;
        ResizeDiagnostics?.Invoke(this, $"Remote desktop resized · {e.width}×{e.height}");
    }

    private void RdpActiveXHost_OnLoginComplete(object? sender, EventArgs e)
    {
        if (_loginCompleted) return;
        _loginCompleted = true;
        ResizeDiagnostics?.Invoke(this, $"RDP login complete · control={Width}×{Height}, desktop={DesktopWidth}×{DesktopHeight}");
        LoginCompleted?.Invoke(this, EventArgs.Empty);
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

        try
        {
            // IMsRdpClient8::Reconnect is the API used by embedded RDP clients to apply a new
            // desktop size. It performs the required display-control renegotiation in the control.
            Reconnect((uint)width, (uint)height);
            ResizeDiagnostics?.Invoke(this, $"RDP server accepted resize request · {width}×{height}");
            _lastDisplayWidth = width;
            _lastDisplayHeight = height;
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

    public void ConnectTo(string host, int port, string username, string password, int width, int height)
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
        _lastDisplayWidth = 0;
        _lastDisplayHeight = 0;
        _loginCompleted = false;
        _resizeRetriesRemaining = 0;
        if (!string.IsNullOrEmpty(password)) AdvancedSettings9.ClearTextPassword = password;
        Connect();
    }

    public int ConnectionState => Connected;

    public void DisconnectSession()
    {
        _resizeTimer.Stop();
        try { if (Connected != 0) Disconnect(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _resizeTimer.Stop();
            _resizeTimer.Dispose();
            OnLoginComplete -= RdpActiveXHost_OnLoginComplete;
        }
        base.Dispose(disposing);
    }
}
