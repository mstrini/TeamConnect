using System.Collections.Concurrent;

public sealed class CoordinatorAgentHeartbeat
{
    public string MachineId { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public long? IdleSeconds { get; set; }
}

public sealed class CoordinatorAgentHeartbeatStore
{
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(90);
    private readonly ConcurrentDictionary<string, (CoordinatorAgentHeartbeat Heartbeat, DateTimeOffset ReceivedAt)> _heartbeats = new(StringComparer.OrdinalIgnoreCase);

    public void Update(CoordinatorAgentHeartbeat heartbeat, DateTimeOffset receivedAt) =>
        _heartbeats[heartbeat.MachineId] = (heartbeat, receivedAt);

    public void Remove(string machineId) => _heartbeats.TryRemove(machineId, out _);

    public CoordinatorAgentHeartbeat? GetLive(string machineId, DateTimeOffset now)
    {
        if (_heartbeats.TryGetValue(machineId, out var stored)
            && now - stored.ReceivedAt <= HeartbeatTimeout)
            return stored.Heartbeat;

        return null;
    }
}
