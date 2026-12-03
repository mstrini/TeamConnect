namespace EasyConnect.Poc.Models;

public sealed class SessionTab
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; set; } = "New connection";
    public object? Content { get; set; }
    public bool IsConnected { get; set; }
    public int Port { get; set; } = 3389;
}
