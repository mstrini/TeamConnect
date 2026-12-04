public sealed class AgentOptions
{
    public string CoordinatorUrl { get; set; } = "";
    public string MachineId { get; set; } = "";
    public string Token { get; set; } = "";
    public int HeartbeatIntervalSeconds { get; set; } = 20;
}
