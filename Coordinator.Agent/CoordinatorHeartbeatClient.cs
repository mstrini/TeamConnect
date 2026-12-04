using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

public sealed class CoordinatorHeartbeatClient(HttpClient httpClient, IOptions<AgentOptions> options)
{
    private readonly AgentOptions _options = Validate(options.Value);

    public async Task SendAsync(RdpSessionStatus status, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(_options.CoordinatorUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && !(baseUri.IsLoopback && baseUri.Scheme == Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(baseUri.UserInfo))
            throw new InvalidOperationException("CoordinatorUrl must use HTTPS (HTTP is allowed only for localhost testing).");

        var endpoint = new Uri(baseUri, "api/v1/agent/heartbeat");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new CoordinatorAgentHeartbeat
            {
                MachineId = _options.MachineId,
                Status = status.Status,
                ConnectedUser = status.ConnectedUser,
                ClientName = status.ClientName,
                ConnectedSince = status.ConnectedSince,
                IdleSeconds = status.IdleSeconds
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static AgentOptions Validate(AgentOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.MachineId) || options.MachineId.Length > 100)
            throw new InvalidOperationException("Agent MachineId is missing or invalid.");
        if (string.IsNullOrWhiteSpace(options.Token) || options.Token.Length < 32 || options.Token.Length > 256)
            throw new InvalidOperationException("Agent Token must be a unique random value of at least 32 characters.");
        if (options.HeartbeatIntervalSeconds is < 10 or > 300)
            throw new InvalidOperationException("HeartbeatIntervalSeconds must be between 10 and 300 seconds.");
        return options;
    }
}

public sealed class CoordinatorAgentHeartbeat
{
    public string MachineId { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public long? IdleSeconds { get; set; }
}
