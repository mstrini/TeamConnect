namespace EasyConnect.Poc.Models;

public sealed class RdpBookmark
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 3389;
    public string Username { get; set; } = "";
    public string Folder { get; set; } = "Favorites";

    public string Label => string.IsNullOrWhiteSpace(Name) ? Host : Name;
}
