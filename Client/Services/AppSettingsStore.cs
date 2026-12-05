using System.IO;
using System.Text.Json;

namespace TeamConnect.Client.Services;

/// <summary>Color theme: follow Windows, or always light / dark.</summary>
public enum ThemePreference
{
    System,
    Light,
    Dark
}

/// <summary>Small app-wide preferences (Settings.json). Read synchronously at startup, before the first window.</summary>
public sealed class AppSettings
{
    public ThemePreference Theme { get; set; } = ThemePreference.System;
}

public static class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static string FilePath => AppDataPaths.GetFilePath("Settings.json");

    /// <summary>Returns the saved settings, or defaults when there are none or the file cannot be read.</summary>
    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings();
            if (!Enum.IsDefined(settings.Theme)) settings.Theme = ThemePreference.System;
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tempPath, FilePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A preference that cannot be saved still applies for this session.
        }
    }
}
