using System.Text.Json.Serialization;

namespace TeamConnect.Client.Models;

public sealed class RdpBookmark
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 3389;
    public string Username { get; set; } = "";
    public string Folder { get; set; } = "Favorites";
    public int Order { get; set; }
    public string GatewayHost { get; set; } = "";
    public int GatewayUsageMethod { get; set; } = 2;
    public bool RedirectClipboard { get; set; } = true;
    public int KeyboardHookMode { get; set; } = 1;
    /// <summary>RDP only: keep the remote session active while it is not used (see SessionKeepAlive).</summary>
    public bool KeepSessionActive { get; set; }
    /// <summary>RDP only: ask KeePassXC for the user name and password when connecting (entries with URL rdp://host).</summary>
    public bool PasswordFromKeePassXc { get; set; }
    public List<string> Tags { get; set; } = [];
    /// <summary>"Rdp" (default) or "Ssh" for an SSH terminal.</summary>
    public string Protocol { get; set; } = RdpProtocol;
    public const string RdpProtocol = "Rdp";
    public const string SshProtocol = "Ssh";
    [JsonIgnore]
    public bool IsSsh => string.Equals(Protocol, SshProtocol, StringComparison.OrdinalIgnoreCase);
    /// <summary>A monitor icon for RDP, a ">_" prompt for SSH.</summary>
    [JsonIgnore]
    public string ProtocolGlyph => IsSsh ? ">_" : "\uE7F4";
    [JsonIgnore]
    public string ProtocolGlyphFont => IsSsh ? ProtocolTextFont : ProtocolIconFont;
    public const string ProtocolIconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
    public const string ProtocolTextFont = "Cascadia Mono, Consolas";
    [JsonIgnore]
    public string ProtocolLabel => IsSsh ? "SSH terminal" : "Remote desktop";
    public static string NormalizeProtocol(string? protocol) => string.Equals(protocol, SshProtocol, StringComparison.OrdinalIgnoreCase) ? SshProtocol : RdpProtocol;
    /// <summary>Optional ssh destination (alias from ~/.ssh/config, user@host or ssh://user@host:port) used as jump host.</summary>
    public string SshJumpHost { get; set; } = "";
    [JsonIgnore]
    public bool HasSshJumpHost => !string.IsNullOrWhiteSpace(SshJumpHost);
    [JsonIgnore]
    public bool HasTags => Tags is { Count: > 0 };
    [JsonIgnore]
    public bool IsCoordinatorManaged { get; set; }
    [JsonIgnore]
    public string CoordinatorFolderName { get; set; } = "";
    [JsonIgnore]
    public string CoordinatorStatus { get; set; } = "Unknown";
    [JsonIgnore]
    public string CoordinatorConnectedUser { get; set; } = "";
    [JsonIgnore]
    public string CoordinatorClientName { get; set; } = "";
    [JsonIgnore]
    public DateTimeOffset? CoordinatorConnectedSince { get; set; }
    /// <summary>When a client last connected or reconnected to the session; null from older Agents.</summary>
    [JsonIgnore]
    public DateTimeOffset? CoordinatorLastConnectedAt { get; set; }
    [JsonIgnore]
    public long? CoordinatorIdleSeconds { get; set; }
    [JsonIgnore]
    public string CoordinatorReservationMessage { get; set; } = "";
    [JsonIgnore]
    public bool CoordinatorHasReservationMessage => !string.IsNullOrWhiteSpace(CoordinatorReservationMessage);
    [JsonIgnore]
    public string CoordinatorReservationDisplay => CoordinatorReservationMessage;
    [JsonIgnore]
    public string CoordinatorReservationUpdatedBy { get; set; } = "";
    [JsonIgnore]
    public DateTimeOffset? CoordinatorReservationUpdatedAt { get; set; }
    /// <summary>"Last changed by DOMAIN\user · 07.12.2026 14:32", or empty when the Coordinator does not know (older notes).</summary>
    [JsonIgnore]
    public string CoordinatorReservationChangedInfo => FormatReservationChange(CoordinatorReservationUpdatedBy, CoordinatorReservationUpdatedAt);
    [JsonIgnore]
    public string CoordinatorReservationToolTip => string.IsNullOrEmpty(CoordinatorReservationChangedInfo)
        ? $"{CoordinatorReservationMessage}\n\nDouble-click to edit."
        : $"{CoordinatorReservationMessage}\n\n{CoordinatorReservationChangedInfo}\nDouble-click to edit.";

    public static string FormatReservationChange(string updatedBy, DateTimeOffset? updatedAt)
    {
        var at = updatedAt?.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? "";
        return (updatedBy.Length > 0, at.Length > 0) switch
        {
            (true, true) => $"Last changed by {updatedBy} · {at}",
            (true, false) => $"Last changed by {updatedBy}",
            (false, true) => $"Last changed {at}",
            _ => ""
        };
    }

    public string Label => string.IsNullOrWhiteSpace(Name) ? Host : Name;
    [JsonIgnore]
    public string CoordinatorStatusLabel => CoordinatorStatus switch
    {
        "Free" => "Available",
        "InUse" => "In use",
        "Reserved" => "Reserved",
        "Offline" => "Offline",
        _ => "Status unknown"
    };
    [JsonIgnore]
    public string CoordinatorConnectedDuration => CoordinatorConnectedSince is { } since
        ? FormatDuration(DateTimeOffset.UtcNow - since)
        : "";
    [JsonIgnore]
    public string CoordinatorIdleDuration => CoordinatorIdleSeconds is { } seconds
        ? FormatDuration(TimeSpan.FromSeconds(Math.Max(0, seconds)))
        : "";
    /// <summary>"Logged on: … / Last connected: …" for the session lines' tooltip, or null when nothing is known.</summary>
    [JsonIgnore]
    public string? CoordinatorSessionToolTip => FormatSessionTimes(CoordinatorConnectedSince, CoordinatorLastConnectedAt);

    public static string? FormatSessionTimes(DateTimeOffset? loggedOnAt, DateTimeOffset? lastConnectedAt)
    {
        var lines = new List<string>();
        if (loggedOnAt is { } logon)
            lines.Add($"Logged on: {FormatPointInTime(logon)}");
        if (lastConnectedAt is { } connect)
            lines.Add($"Last connected: {FormatPointInTime(connect)}");
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    private static string FormatPointInTime(DateTimeOffset value) =>
        $"{value.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)} ({FormatDuration(DateTimeOffset.UtcNow - value)} ago)";

    public const int MaximumTagCount = 12;
    public const int MaximumTagLength = 32;

    /// <summary>Trims tags, drops a leading '#', removes empty and duplicate entries and limits count and length.</summary>
    public static List<string> NormalizeTags(IEnumerable<string?>? tags) =>
        (tags ?? [])
            .Select(tag => (tag ?? "").Trim().TrimStart('#').Trim())
            .Where(tag => tag.Length > 0 && !tag.Any(char.IsControl))
            .Select(tag => tag.Length > MaximumTagLength ? tag[..MaximumTagLength] : tag)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaximumTagCount)
            .ToList();

    public static List<string> ParseTags(string? text) =>
        NormalizeTags((text ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries));

    private static string FormatDuration(TimeSpan duration) => duration.TotalDays >= 1
        ? $"{(int)duration.TotalDays}d {duration.Hours}h"
        : duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes}m"
            : $"{Math.Max(0, duration.Minutes)}m";
}
