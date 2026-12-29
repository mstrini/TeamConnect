namespace TeamConnect.Client.Models;

/// <summary>A manual connection as it was made, for the connection history. Without password.</summary>
public sealed class ConnectionHistoryEntry
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 3389;
    public string Username { get; set; } = "";
    public string Protocol { get; set; } = RdpBookmark.RdpProtocol;
    public string SshJumpHost { get; set; } = "";
    public string GatewayHost { get; set; } = "";
    public int GatewayUsageMethod { get; set; } = 2;
    public bool RedirectClipboard { get; set; } = true;
    public int KeyboardHookMode { get; set; } = 1;
    public bool KeepSessionActive { get; set; }
    public bool PasswordFromKeePassXc { get; set; }
    public DateTimeOffset LastConnectedAt { get; set; }

    public bool IsSsh => string.Equals(Protocol, RdpBookmark.SshProtocol, StringComparison.OrdinalIgnoreCase);

    /// <summary>Same computer, port, type, user, jump host and gateway: one entry in the history.</summary>
    public bool IsSameConnection(ConnectionHistoryEntry other) =>
        string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
        && Port == other.Port
        && string.Equals(RdpBookmark.NormalizeProtocol(Protocol), RdpBookmark.NormalizeProtocol(other.Protocol), StringComparison.Ordinal)
        && string.Equals(Username, other.Username, StringComparison.OrdinalIgnoreCase)
        && string.Equals(SshJumpHost, other.SshJumpHost, StringComparison.OrdinalIgnoreCase)
        && string.Equals(GatewayHost, other.GatewayHost, StringComparison.OrdinalIgnoreCase);

    public static ConnectionHistoryEntry FromConnection(RdpBookmark connection, DateTimeOffset connectedAt) => new()
    {
        Host = connection.Host,
        Port = connection.Port,
        Username = connection.Username,
        Protocol = RdpBookmark.NormalizeProtocol(connection.Protocol),
        SshJumpHost = connection.SshJumpHost,
        GatewayHost = connection.GatewayHost,
        GatewayUsageMethod = connection.GatewayUsageMethod,
        RedirectClipboard = connection.RedirectClipboard,
        KeyboardHookMode = connection.KeyboardHookMode,
        KeepSessionActive = connection.KeepSessionActive,
        PasswordFromKeePassXc = connection.PasswordFromKeePassXc,
        LastConnectedAt = connectedAt
    };

    /// <summary>The connection as an unsaved bookmark, to put into the connect form.</summary>
    public RdpBookmark ToConnection() => new()
    {
        Host = Host,
        Port = Port is >= 1 and <= 65535 ? Port : IsSsh ? 22 : 3389,
        Username = Username,
        Protocol = RdpBookmark.NormalizeProtocol(Protocol),
        SshJumpHost = SshJumpHost,
        GatewayHost = GatewayHost,
        GatewayUsageMethod = GatewayUsageMethod is >= 1 and <= 3 ? GatewayUsageMethod : 2,
        RedirectClipboard = RedirectClipboard,
        KeyboardHookMode = KeyboardHookMode is >= 0 and <= 2 ? KeyboardHookMode : 1,
        KeepSessionActive = KeepSessionActive,
        PasswordFromKeePassXc = PasswordFromKeePassXc
    };
}
