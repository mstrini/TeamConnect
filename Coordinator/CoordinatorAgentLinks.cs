using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;

/// <summary>An established, mutually authenticated connection to one Agent, used to request an immediate status.</summary>
public sealed class CoordinatorAgentLink(Stream stream)
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<CoordinatorAgentHeartbeat>> _pending = new();
    private long _nextRequestId;

    /// <summary>Returns a fresh heartbeat, or null when the Agent does not answer in time (for example an older Agent version).</summary>
    public async Task<CoordinatorAgentHeartbeat?> RequestStatusAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var requestId = Interlocked.Increment(ref _nextRequestId);
        var response = new TaskCompletionSource<CoordinatorAgentHeartbeat>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = response;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new CoordinatorAgentRequest { RequestId = requestId });
            var header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                await stream.WriteAsync(header, cancellationToken);
                await stream.WriteAsync(payload, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeGate.Release();
            }

            return await response.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    public void OnHeartbeat(CoordinatorAgentHeartbeat heartbeat)
    {
        if (heartbeat.RequestId is { } requestId && _pending.TryRemove(requestId, out var response))
            response.TrySetResult(heartbeat);
    }
}

public sealed class CoordinatorAgentRequest
{
    public string Type { get; set; } = "StatusRequest";
    public long RequestId { get; set; }
}

public sealed class CoordinatorAgentLinkRegistry
{
    private readonly ConcurrentDictionary<string, CoordinatorAgentLink> _links = new(StringComparer.OrdinalIgnoreCase);

    public void Register(string machineId, CoordinatorAgentLink link) => _links[machineId] = link;

    public void Unregister(string machineId, CoordinatorAgentLink link) =>
        _links.TryRemove(new KeyValuePair<string, CoordinatorAgentLink>(machineId, link));

    public CoordinatorAgentLink? Get(string machineId) => _links.TryGetValue(machineId, out var link) ? link : null;
}

/// <summary>
/// Remembers for a short time who is about to connect to a machine, so that two users who check at nearly the
/// same moment (before the Agent can see the first RDP logon) are warned about each other.
/// </summary>
public sealed class CoordinatorConnectIntentStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly Dictionary<Guid, CoordinatorConnectIntent> _intents = [];
    private readonly Lock _gate = new();

    /// <summary>Records the caller's intent unless another user's intent is still active; returns that other intent.</summary>
    public CoordinatorConnectIntent? Claim(Guid machineId, string user, string clientName, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_intents.TryGetValue(machineId, out var existing)
                && now - existing.StartedAt < Lifetime
                && !string.Equals(existing.User, user, StringComparison.OrdinalIgnoreCase))
                return existing;

            _intents[machineId] = new CoordinatorConnectIntent(user, clientName, now);
            foreach (var expired in _intents.Where(entry => now - entry.Value.StartedAt >= Lifetime).Select(entry => entry.Key).ToArray())
                _intents.Remove(expired);
            return null;
        }
    }

    public void Release(Guid machineId, string user)
    {
        lock (_gate)
        {
            if (_intents.TryGetValue(machineId, out var existing)
                && string.Equals(existing.User, user, StringComparison.OrdinalIgnoreCase))
                _intents.Remove(machineId);
        }
    }
}

public sealed record CoordinatorConnectIntent(string User, string ClientName, DateTimeOffset StartedAt);
