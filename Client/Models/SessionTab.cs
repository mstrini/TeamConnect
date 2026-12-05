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
