using System.IO;
using System.Text.Json;

namespace TeamConnect.Client.Services;

public sealed class FolderStore
{
    private readonly string _filePath = AppDataPaths.GetFilePath("Folders.json");

    public async Task<List<string>> LoadAsync()
    {
        if (!File.Exists(_filePath)) return [];
        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<List<string>>(stream) ?? [];
        }
        catch (JsonException ex)
        {
            throw new UnreadableDataFileException(_filePath, AppDataPaths.PreserveUnreadableFile(_filePath), ex);
        }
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
