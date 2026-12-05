using System.IO;

namespace TeamConnect.Client.Services;

internal static class AppDataPaths
{
    /// <summary>
    /// Optional data folder for demos and tests (e.g. screenshots with sample bookmarks); when set, no legacy data is migrated.
    /// </summary>
    public const string DataDirectoryVariable = "TEAMCONNECT_DATA_DIRECTORY";

    private static readonly string? OverrideDirectory = Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } directory
        ? Path.GetFullPath(directory)
        : null;
    private static readonly string CurrentDirectory = OverrideDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TeamConnect");
    private static readonly string LegacyDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyConnect.Poc");

    /// <summary>Copies an unreadable data file aside (so a later save cannot destroy it) and returns the copy's path.</summary>
    public static string PreserveUnreadableFile(string filePath)
    {
        var backupPath = $"{filePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(filePath, backupPath, overwrite: true);
        return backupPath;
    }

    /// <summary>The folder holding TeamConnect's user data.</summary>
    public static string DataDirectory => CurrentDirectory;

    public static string GetFilePath(string fileName)
    {
        var currentPath = Path.Combine(CurrentDirectory, fileName);
        var legacyPath = Path.Combine(LegacyDirectory, fileName);
        if (OverrideDirectory is null && !File.Exists(currentPath) && File.Exists(legacyPath))
        {
            Directory.CreateDirectory(CurrentDirectory);
            File.Copy(legacyPath, currentPath);
        }

        return currentPath;
    }
}

/// <summary>A data file could not be read; it was copied to <see cref="BackupPath"/> before anything could overwrite it.</summary>
internal sealed class UnreadableDataFileException(string filePath, string backupPath, Exception inner)
    : IOException($"{Path.GetFileName(filePath)} could not be read ({inner.Message}). A copy was saved as {backupPath}.", inner)
{
    public string FilePath { get; } = filePath;
    public string BackupPath { get; } = backupPath;
}
