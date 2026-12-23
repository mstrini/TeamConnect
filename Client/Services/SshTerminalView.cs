using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TeamConnect.Client.Services;

internal sealed record SshTerminalOptions(string Host, int Port, string Username, string JumpHost);

/// <summary>
/// An SSH terminal tab: xterm.js in WebView2, connected to ssh.exe running in a pseudo console.
/// The page is served from the local Terminal folder only; it cannot navigate anywhere else.
/// After the connection ends, Enter in the terminal reconnects.
/// </summary>
internal sealed class SshTerminalView : Grid, IDisposable
{
    private const string VirtualHost = "terminal.teamconnect.invalid";
    private static Task<CoreWebView2Environment>? _environment;
    private readonly SshTerminalOptions _options;
    private readonly WebView2 _webView = new();
    private readonly StringBuilder _pendingOutput = new();
    private PseudoConsoleProcess? _process;
    private bool _flushScheduled;
    private bool _pageReady;
    private bool _exited;
    private bool _disposed;
    private int _columns = 120;
    private int _rows = 30;

    public SshTerminalView(SshTerminalOptions options)
    {
        _options = options;
        ApplyThemeColors();
        App.ThemeChanged += OnThemeChanged;
        Children.Add(_webView);
        Loaded += async (_, _) => await InitializeAsync();
    }

    /// <summary>ssh.exe is running.</summary>
    public event Action? Connected;

    /// <summary>ssh.exe has ended (exit code).</summary>
    public event Action<int>? Disconnected;

    public event Action? FullScreenRequested;

    private void ApplyThemeColors()
    {
        var background = App.IsLightTheme ? System.Drawing.Color.White : System.Drawing.Color.FromArgb(0x12, 0x15, 0x1b);
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(background.R, background.G, background.B));
        _webView.DefaultBackgroundColor = background;
    }

    /// <summary>Light / dark was switched: recolor the open terminal without restarting it.</summary>
    private void OnThemeChanged()
    {
        if (_disposed) return;
        ApplyThemeColors();
        Post(new { type = "theme", name = App.IsLightTheme ? "light" : "dark" });
    }

    public bool IsRunning => _process is not null && !_exited;

    public static string? Validate(SshTerminalOptions options)
    {
        if (SshTunnel.ValidateDestination(options.Host) is not null)
            return "The SSH host must be a host name, IP address or alias from your SSH config, without spaces.";
        if (options.Username.Length > 0 && (options.Username.StartsWith('-') || options.Username.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
            return "The SSH user name must not contain spaces or start with '-'.";
        if (options.JumpHost.Length > 0 && SshTunnel.ValidateDestination(options.JumpHost) is { } jumpError)
            return jumpError;
        return null;
    }

    /// <summary>The ssh arguments; a port of 22 and an empty user are left to ~/.ssh/config.</summary>
    internal static List<string> BuildArguments(SshTerminalOptions options)
    {
        var arguments = new List<string> { "-o", "ServerAliveInterval=30" };
        if (options.Port != 22)
            arguments.AddRange(["-p", options.Port.ToString()]);
        if (options.Username.Length > 0)
            arguments.AddRange(["-l", options.Username]);
        if (options.JumpHost.Length > 0)
            arguments.AddRange(["-J", options.JumpHost]);
        arguments.Add("--");
        arguments.Add(options.Host);
        return arguments;
    }

    public void FocusTerminal()
    {
        // While WebView2 is still starting, the "ready" message focuses the terminal if its tab is visible.
        if (!_pageReady) return;
        _webView.Focus();
        Post(new { type = "focus" });
    }

    private async Task InitializeAsync()
    {
        if (_webView.CoreWebView2 is not null || _disposed) return;
        try
        {
            _environment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(AppDataPaths.DataDirectory, "WebView2"));
            await _webView.EnsureCoreWebView2Async(await _environment);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowError("The Microsoft Edge WebView2 Runtime is required for SSH terminals. Install it from https://developer.microsoft.com/microsoft-edge/webview2/ and try again.");
            return;
        }
        catch (Exception ex)
        {
            ShowError($"The terminal could not be started: {ex.Message}");
            return;
        }
        if (_disposed) return;

        var core = _webView.CoreWebView2!;
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        core.SetVirtualHostNameToFolderMapping(VirtualHost, Path.Combine(AppContext.BaseDirectory, "Terminal"), CoreWebView2HostResourceAccessKind.DenyCors);
        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith($"https://{VirtualHost}/", StringComparison.OrdinalIgnoreCase))
                e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.WebMessageReceived += OnWebMessage;
        core.Navigate($"https://{VirtualHost}/terminal.html?theme={(App.IsLightTheme ? "light" : "dark")}");
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var document = JsonDocument.Parse(e.WebMessageAsJson);
        var message = document.RootElement;
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var typeElement)) return;
        switch (typeElement.GetString())
        {
            case "ready":
                ReadSize(message);
                _pageReady = true;
                StartProcess();
                // A new terminal in the visible tab gets the keyboard, so a password prompt can be answered right away.
                if (IsVisible)
                    FocusTerminal();
                break;
            case "resize":
                ReadSize(message);
                _process?.Resize(_columns, _rows);
                break;
            case "input":
                var data = message.GetProperty("data").GetString() ?? "";
                if (_exited)
                {
                    if (data.Contains('\r')) StartProcess();
                }
                else
                {
                    _process?.Write(data);
                }
                break;
            case "copy":
                var text = message.GetProperty("text").GetString() ?? "";
                if (text.Length > 0)
                {
                    try { System.Windows.Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { }
                }
                break;
            case "paste":
                string clipboardText;
                try { clipboardText = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : ""; }
                catch (System.Runtime.InteropServices.ExternalException) { clipboardText = ""; }
                if (clipboardText.Length > 0 && !_exited)
                    Post(new { type = "paste", data = clipboardText });
                break;
            case "fullscreen":
                FullScreenRequested?.Invoke();
                break;
            case "openLink":
                OpenLink(message.TryGetProperty("url", out var url) ? url.GetString() : null);
                break;
        }
    }

    /// <summary>
    /// Opens a link from the terminal in the default browser. Only web addresses: the text comes from the remote
    /// server, so file:, ms-settings: or other protocol handlers are never started.
    /// </summary>
    private static void OpenLink(string? url)
    {
        if (url is null || url.Length > 8192 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private void ReadSize(JsonElement message)
    {
        if (message.TryGetProperty("cols", out var cols) && cols.TryGetInt32(out var columns) && columns > 0) _columns = columns;
        if (message.TryGetProperty("rows", out var rowsElement) && rowsElement.TryGetInt32(out var rows) && rows > 0) _rows = rows;
    }

    private void StartProcess()
    {
        if (_disposed || !_pageReady) return;
        _process?.Dispose();
        _process = null;
        var sshPath = SshTunnel.FindSshExecutable();
        if (sshPath is null)
        {
            WriteNotice("The Windows OpenSSH client (ssh.exe) was not found. Install it under Settings → System → Optional features → OpenSSH Client.");
            _exited = true;
            return;
        }
        try
        {
            var process = PseudoConsoleProcess.Start(sshPath, BuildArguments(_options), _columns, _rows);
            process.OutputReceived += QueueOutput;
            process.Exited += code => Dispatcher.BeginInvoke(() => OnProcessExited(process, code));
            _process = process;
            _exited = false;
            process.BeginReading();
            Connected?.Invoke();
        }
        catch (Exception ex)
        {
            _exited = true;
            WriteNotice($"ssh could not be started: {ex.Message}");
        }
    }

    private void OnProcessExited(PseudoConsoleProcess process, int exitCode)
    {
        if (_disposed || !ReferenceEquals(process, _process)) return;
        FlushOutput();
        _exited = true;
        WriteNotice($"Connection closed (exit code {exitCode}). Press Enter to reconnect.");
        Disconnected?.Invoke(exitCode);
    }

    private void WriteNotice(string text) =>
        Post(new { type = "output", data = $"\r\n\u001b[90m[{text}]\u001b[0m\r\n" });

    private void QueueOutput(string text)
    {
        lock (_pendingOutput)
        {
            _pendingOutput.Append(text);
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, FlushOutput);
    }

    private void FlushOutput()
    {
        string text;
        lock (_pendingOutput)
        {
            _flushScheduled = false;
            if (_pendingOutput.Length == 0) return;
            text = _pendingOutput.ToString();
            _pendingOutput.Clear();
        }
        Post(new { type = "output", data = text });
    }

    private void Post(object message)
    {
        if (_disposed || _webView.CoreWebView2 is null) return;
        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void ShowError(string text)
    {
        Children.Clear();
        Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24),
            Foreground = App.IsLightTheme ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.White
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        App.ThemeChanged -= OnThemeChanged;
        _process?.Dispose();
        _process = null;
        _webView.Dispose();
    }
}
