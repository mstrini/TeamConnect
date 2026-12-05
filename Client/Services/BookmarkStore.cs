using System.IO;
using System.Text.Json;
using TeamConnect.Client.Models;

namespace TeamConnect.Client.Services;

public sealed class BookmarkStore
{
    private readonly string _filePath = AppDataPaths.GetFilePath("Bookmarks.json");

    public async Task<List<RdpBookmark>> LoadAsync()
    {
        if (!File.Exists(_filePath)) return [];
        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<List<RdpBookmark>>(stream) ?? [];
        }
        catch (JsonException ex)
        {
            throw new UnreadableDataFileException(_filePath, AppDataPaths.PreserveUnreadableFile(_filePath), ex);
        }
    }

    public async Task SaveAsync(IEnumerable<RdpBookmark> bookmarks)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
            await JsonSerializer.SerializeAsync(stream, bookmarks, new JsonSerializerOptions { WriteIndented = true });
        File.Move(tempPath, _filePath, true);
    }

    public async Task<List<RdpBookmark>> ImportAsync(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        return await JsonSerializer.DeserializeAsync<List<RdpBookmark>>(stream) ?? [];
    }

    public async Task<RdpBookmark> ImportRdpFileAsync(string filePath, string folder)
    {
        using var reader = new StreamReader(filePath, detectEncodingFromByteOrderMarks: true);
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync() is { } line)
        {
            var firstSeparator = line.IndexOf(':');
            if (firstSeparator <= 0) continue;
            var secondSeparator = line.IndexOf(':', firstSeparator + 1);
            if (secondSeparator < 0) continue;

            var key = line[..firstSeparator].Trim();
            var value = line[(secondSeparator + 1)..].Trim();
            if (key.Length > 0)
                settings[key] = value;
        }

        var host = settings.TryGetValue("full address", out var address) ? address : "";
        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidDataException("The RDP file does not contain a valid 'full address' setting.");

        var port = TryParseAddressPort(ref host);
        if (settings.TryGetValue("server port", out var configuredPort))
        {
            if (!int.TryParse(configuredPort, out var serverPort) || serverPort is < 1 or > 65535)
                throw new InvalidDataException("The RDP file contains an invalid server port.");
            port = serverPort;
        }

        var gatewayHost = settings.TryGetValue("gatewayhostname", out var configuredGateway) ? configuredGateway : "";
        var gatewayUsage = settings.TryGetValue("gatewayusagemethod", out var configuredUsage)
            && int.TryParse(configuredUsage, out var usageMethod) ? Math.Clamp(usageMethod, 0, 3) : 2;
        if (gatewayUsage == 0)
            gatewayHost = "";

        var clipboard = !settings.TryGetValue("redirectclipboard", out var configuredClipboard)
            || !int.TryParse(configuredClipboard, out var clipboardValue)
            || clipboardValue != 0;
        var keyboardMode = settings.TryGetValue("keyboardhook", out var configuredKeyboard)
            && int.TryParse(configuredKeyboard, out var configuredKeyboardMode)
            ? Math.Clamp(configuredKeyboardMode, 0, 2)
            : 2;

        return new RdpBookmark
        {
            Name = Path.GetFileNameWithoutExtension(filePath),
            Host = host,
            Port = port,
            Username = settings.TryGetValue("username", out var username) ? username : "",
            Folder = string.IsNullOrWhiteSpace(folder) ? "Favorites" : folder.Trim(),
            GatewayHost = gatewayHost,
            GatewayUsageMethod = gatewayUsage,
            RedirectClipboard = clipboard,
            KeyboardHookMode = keyboardMode
        };
    }

    private static int TryParseAddressPort(ref string address)
    {
        if (address.StartsWith('['))
        {
            var closingBracket = address.IndexOf(']');
            if (closingBracket <= 1)
                throw new InvalidDataException("The RDP file contains an invalid bracketed server address.");

            var suffix = address[(closingBracket + 1)..];
            address = address[1..closingBracket];
            if (suffix.Length == 0)
                return 3389;
            if (suffix.StartsWith(':') && int.TryParse(suffix[1..], out var ipv6Port) && ipv6Port is >= 1 and <= 65535)
                return ipv6Port;
            throw new InvalidDataException("The RDP file contains an invalid port in 'full address'.");
        }

        var separator = address.LastIndexOf(':');
        if (separator > 0 && address.IndexOf(':') == separator)
        {
            var portText = address[(separator + 1)..];
            if (!int.TryParse(portText, out var addressPort) || addressPort is < 1 or > 65535)
                throw new InvalidDataException("The RDP file contains an invalid port in 'full address'.");
            address = address[..separator];
            return addressPort;
        }
        return 3389;
    }

    public async Task ExportAsync(string filePath, IEnumerable<RdpBookmark> bookmarks)
    {
        await using var stream = File.Create(filePath);
        await JsonSerializer.SerializeAsync(stream, bookmarks, new JsonSerializerOptions { WriteIndented = true });
    }
}
