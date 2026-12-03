namespace EasyConnect.Poc.Models;

public sealed class SessionTab
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; set; } = "New connection";
    public string Host { get; set; } = "";
    public string Username { get; set; } = "";
    public object? Content { get; set; }
    public bool IsConnected { get; set; }
    public bool IsConnecting { get; set; }
    public int Port { get; set; } = 3389;
}
