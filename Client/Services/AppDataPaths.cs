using System.IO;

namespace TeamConnect.Client.Services;

internal static class AppDataPaths
{
    private static readonly string CurrentDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TeamConnect");
    private static readonly string LegacyDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EasyConnect.Poc");

    public static string GetFilePath(string fileName)
    {
        var currentPath = Path.Combine(CurrentDirectory, fileName);
        var legacyPath = Path.Combine(LegacyDirectory, fileName);
        if (!File.Exists(currentPath) && File.Exists(legacyPath))
        {
            Directory.CreateDirectory(CurrentDirectory);
            File.Copy(legacyPath, currentPath);
        }

        return currentPath;
    }
}
