using System.IO;
using System.Text.Json;

namespace TeamConnect.Client.Services;

/// <summary>
/// The user's own settings for one shared (coordinator-managed) desktop. A null value means "use the coordinator's".
/// </summary>
public sealed class SharedDesktopSettings
{
    public string? Username { get; set; }
    /// <summary>Only false is kept: a user can turn the clipboard off, but not on when the coordinator turned it off.</summary>
    public bool? RedirectClipboard { get; set; }
    public int? KeyboardHookMode { get; set; }
    public bool? KeepSessionActive { get; set; }
    public bool? PasswordFromKeePassXc { get; set; }

    public bool IsEmpty => Username is null && RedirectClipboard is null && KeyboardHookMode is null
        && KeepSessionActive is null && PasswordFromKeePassXc is null;
}

/// <summary>
/// Keeps the user's own settings for shared desktops (SharedDesktopSettings.json), by coordinator machine ID.
/// Machine IDs are GUIDs, so the settings survive a changed coordinator URL or moving the desktop to another folder.
/// </summary>
public sealed class SharedDesktopSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath = AppDataPaths.GetFilePath("SharedDesktopSettings.json");
    private readonly Dictionary<Guid, SharedDesktopSettings> _settings;
    // The file exists but could not be read (and was not copied aside): never overwrite it.
    private bool _readOnly;

    public SharedDesktopSettingsStore()
    {
        _settings = Load();
    }

    /// <summary>Set when the file could not be read. It was copied aside, or (if that failed) is never overwritten.</summary>
    public string? LoadError { get; private set; }

    public SharedDesktopSettings? Get(Guid machineId) => _settings.GetValueOrDefault(machineId);

    /// <summary>Stores the settings (an empty one removes the entry) and returns false when the file could not be written.</summary>
    public bool Set(Guid machineId, SharedDesktopSettings settings)
    {
        if (_readOnly) return false;
        if (settings.IsEmpty)
            _settings.Remove(machineId);
        else
            _settings[machineId] = settings;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(new SharedDesktopSettingsFile { Desktops = _settings }, JsonOptions));
            File.Move(tempPath, _filePath, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private Dictionary<Guid, SharedDesktopSettings> Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return [];
            var file = JsonSerializer.Deserialize<SharedDesktopSettingsFile>(File.ReadAllText(_filePath), JsonOptions);
            return file?.Desktops?
                .Where(entry => entry.Value is not null)
                .ToDictionary(entry => entry.Key, entry => entry.Value) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            try
            {
                LoadError = $"Your settings for shared desktops could not be read. A copy was saved as {AppDataPaths.PreserveUnreadableFile(_filePath)}.";
            }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                LoadError = $"Your settings for shared desktops could not be read ({ex.Message}).";
                _readOnly = true;
            }
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoadError = $"Your settings for shared desktops could not be read ({ex.Message}).";
            _readOnly = true;
            return [];
        }
    }

    private sealed class SharedDesktopSettingsFile
    {
        public Dictionary<Guid, SharedDesktopSettings> Desktops { get; set; } = [];
    }
}
