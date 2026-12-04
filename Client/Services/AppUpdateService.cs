using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace TeamConnect.Client.Services;

/// <summary>
/// Checks GitHub Releases for new client versions and installs them through Velopack.
/// Only active when the app was installed with the Velopack setup (not when run from bin/ or a portable copy without Update.exe).
/// </summary>
internal sealed class AppUpdateService
{
    private const string RepositoryUrl = "https://github.com/mstrini/TeamConnect";

    private readonly UpdateManager? _manager;
    private UpdateInfo? _availableUpdate;

    public AppUpdateService()
    {
        try
        {
            var stableManager = new UpdateManager(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false));
            // Installations of a preview build keep receiving previews; stable installations only get stable releases.
            _manager = stableManager.CurrentVersion?.IsPrerelease == true
                ? new UpdateManager(new GithubSource(RepositoryUrl, accessToken: null, prerelease: true))
                : stableManager;
        }
        catch
        {
            _manager = null;
        }
    }

    public bool IsInstalled => _manager?.IsInstalled == true;

    public string CurrentVersion =>
        _manager?.CurrentVersion?.ToString()
        ?? Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? "dev";

    public string? AvailableVersion => _availableUpdate?.TargetFullRelease.Version.ToString();

    /// <summary>Returns the new version number, or null when no update is available.</summary>
    public async Task<string?> CheckForUpdateAsync()
    {
        if (_manager is null || !_manager.IsInstalled)
            return null;

        // An update that was already downloaded but not applied yet can be installed right away.
        _availableUpdate = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
        return AvailableVersion;
    }

    public async Task DownloadUpdateAsync(Action<int> progress)
    {
        if (_manager is null || _availableUpdate is null)
            throw new InvalidOperationException("No update available.");
        await _manager.DownloadUpdatesAsync(_availableUpdate, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the Velopack updater, which waits for this process to exit, applies the update and restarts the app.
    /// The caller must shut down the application afterwards (so that settings are saved normally).
    /// </summary>
    public void ApplyOnExitAndRestart()
    {
        if (_manager is null || _availableUpdate is null)
            throw new InvalidOperationException("No update available.");
        _manager.WaitExitThenApplyUpdates(_availableUpdate.TargetFullRelease, silent: false, restart: true);
    }
}
