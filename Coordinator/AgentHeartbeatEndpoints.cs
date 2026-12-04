using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;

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

    public CoordinatorAgentHeartbeat? GetLive(string machineId, DateTimeOffset now)
    {
        if (_heartbeats.TryGetValue(machineId, out var stored)
            && now - stored.ReceivedAt <= HeartbeatTimeout)
            return stored.Heartbeat;

        return null;
    }
}

public static class CoordinatorAgentEndpoints
{
    public static WebApplication MapCoordinatorAgentEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/agent/heartbeat", (
            HttpRequest request,
            CoordinatorAgentHeartbeat? heartbeat,
            IConfiguration configuration,
            CoordinatorAgentHeartbeatStore heartbeatStore) =>
        {
            if (heartbeat is null || !IsValid(heartbeat))
                return Results.BadRequest(new { error = "Invalid heartbeat payload." });

            var machine = configuration.GetSection("Catalog").Get<CoordinatorCatalogConfiguration>()?.Folders
                .SelectMany(folder => folder.Machines)
                .FirstOrDefault(candidate => string.Equals(candidate.Id, heartbeat.MachineId, StringComparison.OrdinalIgnoreCase));
            if (machine is null || !HasValidToken(request, machine.AgentTokenSha256))
                return Results.Unauthorized();

            heartbeatStore.Update(heartbeat, DateTimeOffset.UtcNow);
            return Results.Accepted();
        })
        .AllowAnonymous()
        .WithMetadata(new RequestSizeLimitAttribute(16 * 1024));

        return app;
    }

    private static bool IsValid(CoordinatorAgentHeartbeat heartbeat)
    {
        if (string.IsNullOrWhiteSpace(heartbeat.MachineId) || heartbeat.MachineId.Length > 100
            || heartbeat.Status is not ("Free" or "InUse" or "Unknown")
            || heartbeat.ConnectedUser is null || heartbeat.ConnectedUser.Length > 256
            || heartbeat.ClientName is null || heartbeat.ClientName.Length > 256
            || heartbeat.IdleSeconds is < 0 or > 31_536_000)
            return false;

        if (heartbeat.Status == "Free")
            return string.IsNullOrEmpty(heartbeat.ConnectedUser)
                && string.IsNullOrEmpty(heartbeat.ClientName)
                && heartbeat.ConnectedSince is null
                && heartbeat.IdleSeconds is null;

        if (heartbeat.Status == "Unknown")
            return true;

        return heartbeat.ConnectedSince is { } connectedSince
            && connectedSince <= DateTimeOffset.UtcNow.AddMinutes(5)
            && connectedSince >= DateTimeOffset.UtcNow.AddYears(-1);
    }

    private static bool HasValidToken(HttpRequest request, string? expectedHash)
    {
        if (expectedHash is null || expectedHash.Length != 64
            || !AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var authorization)
            || !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(authorization.Parameter)
            || authorization.Parameter.Length > 256)
            return false;

        try
        {
            var expectedBytes = Convert.FromHexString(expectedHash);
            var actualBytes = SHA256.HashData(Encoding.UTF8.GetBytes(authorization.Parameter));
            return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
