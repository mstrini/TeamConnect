using System.Collections.Concurrent;

public sealed class CoordinatorAgentHeartbeat
{
    public string MachineId { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    /// <summary>When the user signed in to the session.</summary>
    public DateTimeOffset? ConnectedSince { get; set; }
    /// <summary>When a client last connected or reconnected to the session; null from older Agents.</summary>
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
    /// <summary>All signed-in sessions (the fields above describe the most relevant one); null from older Agents.</summary>
    public List<CoordinatorSessionEntry>? Sessions { get; set; }
    /// <summary>How many remote sessions Windows allows at once (1 on Windows 10/11, 2 on a Server); null if unlimited or unknown.</summary>
    public int? MaxSessions { get; set; }
    /// <summary>The Agent's release version (e.g. 0.0.28); null from older Agents or when not a plain version.</summary>
    public string? AgentVersion { get; set; }
    /// <summary>Set by the Agent when the heartbeat answers a status request from the Coordinator.</summary>
    public long? RequestId { get; set; }
}

public sealed class CoordinatorAgentHeartbeatStore
{
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(90);
    private readonly ConcurrentDictionary<string, (CoordinatorAgentHeartbeat Heartbeat, DateTimeOffset ReceivedAt)> _heartbeats = new(StringComparer.OrdinalIgnoreCase);

    public void Update(CoordinatorAgentHeartbeat heartbeat, DateTimeOffset receivedAt) =>
        _heartbeats[heartbeat.MachineId] = (heartbeat, receivedAt);

    public void Remove(string machineId) => _heartbeats.TryRemove(machineId, out _);

    public CoordinatorAgentHeartbeat? GetLive(string machineId, DateTimeOffset now) =>
        GetNewerThan(machineId, now, HeartbeatTimeout);

    public CoordinatorAgentHeartbeat? GetNewerThan(string machineId, DateTimeOffset now, TimeSpan maximumAge)
    {
        if (_heartbeats.TryGetValue(machineId, out var stored)
            && now - stored.ReceivedAt <= maximumAge)
            return stored.Heartbeat;

        return null;
    }
}

/// <summary>One signed-in session on a machine, as reported by its Agent.</summary>
public sealed class CoordinatorSessionEntry
{
    public string User { get; set; } = "";
    public string ClientName { get; set; } = "";
    /// <summary>"Rdp" or "Console".</summary>
    public string Kind { get; set; } = "Rdp";
    /// <summary>"Active" or "Disconnected".</summary>
    public string State { get; set; } = "Active";
    public DateTimeOffset? LoggedOnAt { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
}
