using System.IO;
using System.Text.Json;

namespace EasyConnect.Poc.Services;

public sealed class WindowPlacementStore
{
    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyConnect.Poc", "WindowPlacement.json");

    public async Task<WindowPlacementSettings?> LoadAsync()
    {
        if (!File.Exists(_filePath)) return null;
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<WindowPlacementSettings>(stream);
    }

    public async Task SaveAsync(WindowPlacementSettings placement)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
            await JsonSerializer.SerializeAsync(stream, placement, new JsonSerializerOptions { WriteIndented = true });
        File.Move(tempPath, _filePath, true);
    }
}

public sealed class WindowPlacementSettings
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsMaximized { get; set; }
    public string MonitorDeviceName { get; set; } = "";
}
