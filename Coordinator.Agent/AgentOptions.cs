public sealed class AgentOptions
{
    public string MachineId { get; set; } = "";
    public string ListenAddress { get; set; } = "0.0.0.0";
    public int ListenPort { get; set; } = 8467;
    public string AgentCertificateSha256 { get; set; } = "";
    public string AgentCertificateThumbprint { get; set; } = "";
    public string CoordinatorCertificateDnsName { get; set; } = "";
    public string CoordinatorCertificateIssuer { get; set; } = "";
    public List<string> AllowedCoordinatorAddresses { get; set; } = [];
    public int HeartbeatIntervalSeconds { get; set; } = 20;
}
