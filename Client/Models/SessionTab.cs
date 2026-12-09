namespace TeamConnect.Client.Models;

public sealed class SessionTab
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; set; } = "New connection";
    public string Host { get; set; } = "";
    public string Username { get; set; } = "";
    public string GatewayHost { get; set; } = "";
    public int GatewayUsageMethod { get; set; } = 2;
    public bool RedirectClipboard { get; set; } = true;
    public int KeyboardHookMode { get; set; } = 1;
    /// <summary>RDP only: send a small input to the session while it is not used, so the server does not end it as idle.</summary>
    public bool KeepSessionActive { get; set; }
    /// <summary>RDP only: get the password from KeePassXC whenever the session (re)connects without a typed password.</summary>
    public bool PasswordFromKeePassXc { get; set; }
    /// <summary>Last time the session was in use or nudged; the next nudge follows a minute later.</summary>
    internal DateTime KeepAliveLastActivity { get; set; } = DateTime.UtcNow;
    internal DateTime? KeepAliveLastNudge { get; set; }
    /// <summary>What the last nudge sent, e.g. "mouse + left Shift"; shown in the tab's tooltip.</summary>
    internal string KeepAliveLastNudgeInput { get; set; } = "";
    internal int KeepAliveNudgeCount { get; set; }
    /// <summary>Set while clipboard text is being typed into the session; cancel it to stop.</summary>
    internal CancellationTokenSource? TypingCancellation { get; set; }
    internal System.Windows.Controls.TextBlock? KeepAliveIcon { get; set; }
    public string SshJumpHost { get; set; } = "";
    public string Protocol { get; set; } = RdpBookmark.RdpProtocol;
    public bool IsSsh => string.Equals(Protocol, RdpBookmark.SshProtocol, StringComparison.OrdinalIgnoreCase);
    internal Services.SshTunnelLease? TunnelLease { get; set; }
    public object? Content { get; set; }
    public bool IsConnected { get; set; }
    public bool IsConnecting { get; set; }
    public int Port { get; set; } = 3389;
    internal MainWindow OwnerWindow { get; set; } = null!;
}
