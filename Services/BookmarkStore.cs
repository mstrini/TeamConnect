using System.IO;
using System.Text.Json;
using EasyConnect.Poc.Models;

namespace EasyConnect.Poc.Services;

public sealed class BookmarkStore
{
    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyConnect.Poc", "Bookmarks.json");

    public async Task<List<RdpBookmark>> LoadAsync()
    {
        if (!File.Exists(_filePath)) return [];
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<RdpBookmark>>(stream) ?? [];
    }

    public async Task SaveAsync(IEnumerable<RdpBookmark> bookmarks)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
            await JsonSerializer.SerializeAsync(stream, bookmarks, new JsonSerializerOptions { WriteIndented = true });
        File.Move(tempPath, _filePath, true);
    }
}
