using System.IO;
using System.Text.Json;
using TeamConnect.Client.Models;

namespace TeamConnect.Client.Services;

/// <summary>
/// The recent manual connections (ConnectionHistory.json), newest first. Passwords are never stored.
/// Every change reads the file first, so that all windows of TeamConnect share one history.
/// </summary>
public sealed class ConnectionHistoryStore
{
    public const int MaximumEntries = 25;
    private static readonly SemaphoreSlim FileLock = new(1, 1);
    private readonly string _filePath = AppDataPaths.GetFilePath("ConnectionHistory.json");

    public async Task<List<ConnectionHistoryEntry>> LoadAsync()
    {
        await FileLock.WaitAsync();
        try
        {
            return await ReadAsync();
        }
        finally
        {
            FileLock.Release();
        }
    }

    /// <summary>Puts the connection at the top; an entry for the same connection moves up instead of being repeated.</summary>
    public Task RecordAsync(ConnectionHistoryEntry entry) => ChangeAsync(entries =>
    {
        entries.RemoveAll(existing => existing.IsSameConnection(entry));
        entries.Insert(0, entry);
        if (entries.Count > MaximumEntries)
            entries.RemoveRange(MaximumEntries, entries.Count - MaximumEntries);
    });

    public Task RemoveAsync(ConnectionHistoryEntry entry) => ChangeAsync(entries => entries.RemoveAll(existing => existing.IsSameConnection(entry)));

    public Task ClearAsync() => ChangeAsync(entries => entries.Clear());

    private async Task ChangeAsync(Action<List<ConnectionHistoryEntry>> change)
    {
        await FileLock.WaitAsync();
        try
        {
            List<ConnectionHistoryEntry> entries;
            try
            {
                entries = await ReadAsync();
            }
            catch (UnreadableDataFileException)
            {
                // The unreadable file was copied aside; the history starts again.
                entries = [];
            }
            change(entries);
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tempPath = _filePath + ".tmp";
            await using (var stream = File.Create(tempPath))
                await JsonSerializer.SerializeAsync(stream, entries, new JsonSerializerOptions { WriteIndented = true });
            File.Move(tempPath, _filePath, true);
        }
        finally
        {
            FileLock.Release();
        }
    }

    private async Task<List<ConnectionHistoryEntry>> ReadAsync()
    {
        if (!File.Exists(_filePath)) return [];
        try
        {
            await using var stream = File.OpenRead(_filePath);
            var entries = await JsonSerializer.DeserializeAsync<List<ConnectionHistoryEntry>>(stream) ?? [];
            entries.RemoveAll(entry => string.IsNullOrWhiteSpace(entry.Host));
            return entries;
        }
        catch (JsonException ex)
        {
            throw new UnreadableDataFileException(_filePath, AppDataPaths.PreserveUnreadableFile(_filePath), ex);
        }
    }
}
