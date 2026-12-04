using System.IO;
using System.Text.Json;

namespace EasyConnect.Poc.Services;

public sealed class CoordinatorSettingsStore
{
    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyConnect.Poc", "Coordinator.json");

    public async Task<CoordinatorConnectionSettings> LoadAsync()
    {
        if (!File.Exists(_filePath)) return new CoordinatorConnectionSettings();
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<CoordinatorConnectionSettings>(stream)
            ?? new CoordinatorConnectionSettings();
    }

    public async Task SaveAsync(CoordinatorConnectionSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
            await JsonSerializer.SerializeAsync(stream, settings, new JsonSerializerOptions { WriteIndented = true });
        File.Move(tempPath, _filePath, true);
    }
}
