using Microsoft.Extensions.Options;

public sealed class HeartbeatWorker(
    AgentStatusServer statusServer,
    IOptions<AgentOptions> options,
    ILogger<HeartbeatWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Starting agent status listener on port {Port}.", options.Value.ListenPort);
        await statusServer.RunAsync(stoppingToken);
    }
}
