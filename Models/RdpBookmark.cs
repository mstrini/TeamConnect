namespace EasyConnect.Poc.Models;

public sealed class RdpBookmark
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 3389;
    public string Username { get; set; } = "";
    public string Folder { get; set; } = "Favorites";
    public int Order { get; set; }
    public string GatewayHost { get; set; } = "";
    public int GatewayUsageMethod { get; set; } = 2;
    public bool RedirectClipboard { get; set; } = true;
    public int KeyboardHookMode { get; set; } = 2;

    public string Label => string.IsNullOrWhiteSpace(Name) ? Host : Name;
}
