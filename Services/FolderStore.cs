using System.IO;
using System.Text.Json;

namespace EasyConnect.Poc.Services;

public sealed class FolderStore
{
    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyConnect.Poc", "Folders.json");

    public async Task<List<string>> LoadAsync()
    {
        if (!File.Exists(_filePath)) return [];
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<string>>(stream) ?? [];
    }

    public async Task SaveAsync(IEnumerable<string> folders)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
            await JsonSerializer.SerializeAsync(stream, folders.OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase), new JsonSerializerOptions { WriteIndented = true });
        File.Move(tempPath, _filePath, true);
    }
}
