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
    [JsonIgnore]
    public long? CoordinatorIdleSeconds { get; set; }
    [JsonIgnore]
    public string CoordinatorReservationMessage { get; set; } = "";
    [JsonIgnore]
    public bool CoordinatorHasReservationMessage => !string.IsNullOrWhiteSpace(CoordinatorReservationMessage);
    [JsonIgnore]
    public string CoordinatorReservationDisplay => CoordinatorReservationMessage;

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

    private static string FormatDuration(TimeSpan duration) => duration.TotalDays >= 1
        ? $"{(int)duration.TotalDays}d {duration.Hours}h"
        : duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes}m"
            : $"{Math.Max(0, duration.Minutes)}m";
}
