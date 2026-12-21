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
    /// <summary>Optional free text (several lines) shown behind an icon on the tile.</summary>
    public string Description { get; set; } = "";
    public const int MaximumDescriptionLength = 8000;
    [JsonIgnore]
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    /// <summary>The first lines of the description for the tile icon's tooltip; the dialog shows all of it.</summary>
    [JsonIgnore]
    public string DescriptionToolTip => HasDescription ? $"{PreviewText(Description)}\n\nClick to show the description." : "";

    public static string NormalizeDescription(string? description)
    {
        var text = (description ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        text = new string(text.Where(character => !char.IsControl(character) || character is '\n' or '\t').ToArray());
        return text.Length > MaximumDescriptionLength ? text[..MaximumDescriptionLength] : text;
    }

    private static string PreviewText(string text)
    {
        const int maximumLines = 12, maximumLength = 600;
        var lines = text.Split('\n');
        var preview = string.Join("\n", lines.Take(maximumLines));
        var shortened = lines.Length > maximumLines;
        if (preview.Length > maximumLength)
        {
            preview = preview[..maximumLength].TrimEnd();
            shortened = true;
        }
        return shortened ? preview + " …" : preview;
    }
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
    /// <summary>The coordinator's values for the settings a user can change for a shared desktop.</summary>
    [JsonIgnore]
    public string CoordinatorDefaultUsername { get; set; } = "";
    [JsonIgnore]
    public bool CoordinatorDefaultRedirectClipboard { get; set; } = true;
    [JsonIgnore]
    public int CoordinatorDefaultKeyboardHookMode { get; set; } = 1;
    /// <summary>The user changed settings of this shared desktop for themselves.</summary>
    [JsonIgnore]
    public bool HasPersonalSettings { get; set; }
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
    /// <summary>All signed-in sessions; empty from older Coordinators and Agents.</summary>
    [JsonIgnore]
    public List<Services.CoordinatorSession> CoordinatorSessions { get; set; } = [];
    /// <summary>How many remote sessions Windows allows at once; null if unlimited or unknown.</summary>
    [JsonIgnore]
    public int? CoordinatorMaxSessions { get; set; }
    /// <summary>In use, but Windows allows another remote session (Windows Server).</summary>
    [JsonIgnore]
    public bool CoordinatorHasFreeSession { get; set; }
    /// <summary>The status shown: a Server in use that still allows another remote session counts as available.</summary>
    [JsonIgnore]
    public string CoordinatorDisplayStatus => CoordinatorStatus == "InUse" && CoordinatorHasFreeSession ? "Free" : CoordinatorStatus;
    /// <summary>"1/2" on machines that allow more than one remote session, otherwise empty.</summary>
    [JsonIgnore]
    public string CoordinatorSessionUsage => CoordinatorMaxSessions is >= 2 and var limit && CoordinatorSessions.Count > 0
        ? $"{CoordinatorSessions.Count(session => session.Kind == "Rdp")}/{limit}"
        : "";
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
    public string CoordinatorStatusLabel => CoordinatorSessionUsage.Length > 0
        ? $"{StatusLabel(CoordinatorDisplayStatus)} · {CoordinatorSessionUsage}"
        : StatusLabel(CoordinatorDisplayStatus);

    private static string StatusLabel(string status) => status switch
    {
        "Free" => "Available",
        "InUse" => "In use",
        "Reserved" => "Reserved",
        "Offline" => "Offline",
        _ => "Status unknown"
    };
    /// <summary>" · from LAPTOP-42" after the user name, as on the status page; empty when the computer is unknown.</summary>
    [JsonIgnore]
    public string CoordinatorClientSuffix => CoordinatorClientName.Length > 0 ? $" · from {CoordinatorClientName}" : "";

    /// <summary>
    /// "Last connected 8d 1h ago · idle 15m", as on the status page. The last (re)connect rather than the logon: a user
    /// who takes over a disconnected session keeps the old logon time, so the session length says little; it is in the
    /// tooltip. Older Agents report only the logon, which is then shown as "Session 15d 2h".
    /// </summary>
    [JsonIgnore]
    public string CoordinatorTimesDisplay
    {
        get
        {
            var parts = new List<string>();
            if (CoordinatorLastConnectedAt is { } connected)
                parts.Add($"last connected {FormatDuration(DateTimeOffset.UtcNow - connected)} ago");
            else if (CoordinatorConnectedSince is { } since)
                parts.Add($"session {FormatDuration(DateTimeOffset.UtcNow - since)}");
            if (CoordinatorIdleSeconds is { } idle)
                parts.Add($"idle {FormatDuration(TimeSpan.FromSeconds(Math.Max(0, idle)))}");
            var text = string.Join(" · ", parts);
            return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : "";
        }
    }
    /// <summary>"Session: … (logged on …) / Last connected: … / Idle since: …" for the session lines' tooltip, or null when nothing is known.</summary>
    [JsonIgnore]
    public string? CoordinatorSessionToolTip => CoordinatorSessions.Count > 1
        ? FormatSessions(CoordinatorSessions)
        : FormatSessionTimes(CoordinatorConnectedSince, CoordinatorLastConnectedAt, CoordinatorIdleSeconds);

    /// <summary>One block per session: user, where from, state, then its logon, connect and idle times.</summary>
    public static string FormatSessions(IEnumerable<Services.CoordinatorSession> sessions) => string.Join("\n\n", sessions.Select(session =>
    {
        var where = session.Kind == "Console" ? "at the console" : session.ClientName.Length > 0 ? $"from {session.ClientName}" : "";
        var state = session.State == "Disconnected" ? "disconnected" : "";
        var details = string.Join(", ", new[] { where, state }.Where(part => part.Length > 0));
        var lines = new List<string> { details.Length > 0 ? $"{session.User} · {details}" : session.User };
        if (FormatSessionTimes(session.LoggedOnAt, session.LastConnectedAt, session.IdleSeconds) is { } times)
            lines.Add(times);
        return string.Join("\n", lines);
    }));

    public static string? FormatSessionTimes(DateTimeOffset? loggedOnAt, DateTimeOffset? lastConnectedAt, long? idleSeconds)
    {
        var lines = new List<string>();
        if (loggedOnAt is { } logon)
            lines.Add($"Session: {FormatDuration(DateTimeOffset.UtcNow - logon)} (logged on {logon.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)})");
        if (lastConnectedAt is { } connect)
            lines.Add($"Last connected: {FormatPointInTime(connect)}");
        // When the user last did something: sometimes the time matters, sometimes how long ago.
        if (idleSeconds is { } idle)
        {
            var idleFor = TimeSpan.FromSeconds(Math.Max(0, idle));
            lines.Add($"Idle since: {(DateTimeOffset.UtcNow - idleFor).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)} ({FormatDuration(idleFor)})");
        }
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
