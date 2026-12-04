using Microsoft.Extensions.Options;

public sealed class HeartbeatWorker(
    RdpSessionCollector sessionCollector,
    CoordinatorHeartbeatClient coordinatorClient,
    IOptions<AgentOptions> options,
    ILogger<HeartbeatWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.HeartbeatIntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var status = sessionCollector.GetStatus();
                await coordinatorClient.SendAsync(status, stoppingToken);
                logger.LogDebug("Coordinator heartbeat sent; status {Status}.", status.Status);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning("Coordinator heartbeat failed: {Message}", exception.Message);
            }

            await Task.Delay(interval, stoppingToken);
        }
    }
}
