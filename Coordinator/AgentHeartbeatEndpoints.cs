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
