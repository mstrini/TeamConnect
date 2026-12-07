# Development

[← Back to overview](../README.md)

## Building

The solution `TeamConnect.slnx` contains the WPF client (`Client`), the Coordinator API (`Coordinator`) and the Agent service (`Coordinator.Agent`). It targets .NET 10 on Windows:

```powershell
dotnet build TeamConnect.slnx -c Release
```

Open the solution in Visual Studio to run and debug; the client project builds `TeamConnect.exe`.

## Testing the Coordinator locally

The Coordinator can run on a developer workstation without IIS, certificates or Agents:

1. Open `TeamConnect.slnx` in Visual Studio, select `TeamConnect.Coordinator.Api` as startup project and press **F5** (or run `dotnet run --project Coordinator`). The API starts on `http://localhost:57086` and opens `/health`; `http://localhost:57086/` shows the status page in the browser (reservation notes can be edited there).
2. In the TeamConnect client, set the coordinator URL to `http://localhost:57086` (plain HTTP is accepted only for localhost).

In this local mode (environment `Development`) the API authenticates your Windows account itself instead of relying on IIS, and loads `Coordinator/coordinator.Development.json` instead of `coordinator.json`. That file grants access to all authenticated users (`S-1-5-11`) and contains three sample desktops (free, in use with a connected user, untagged) with tags, so tiles, search, reservation messages and the connect warning can be tried immediately. Edit it freely for experiments; it is reloaded on save and never included in published packages. Connecting to the sample hosts fails by design; replace a `Host` with a real machine to test an RDP connection. Reservation messages are stored in `Coordinator/bin/Debug/.../logs/reservations.json`.

For production, do not publish from Visual Studio; use the packages from the GitHub release, which the release workflow builds from a tag.

## Demo data and screenshots

Two environment variables let you run the client with sample data, without touching your own bookmarks:

| Variable | Effect |
| --- | --- |
| `TEAMCONNECT_DATA_DIRECTORY` | Folder for `Bookmarks.json`, `Folders.json`, `Coordinator.json` and window placement instead of `%LocalAppData%\TeamConnect`. |
| `TEAMCONNECT_THEME` | `light` or `dark` instead of following Windows. |

```powershell
$env:TEAMCONNECT_DATA_DIRECTORY = 'C:\Temp\teamconnect-demo'
$env:TEAMCONNECT_THEME = 'light'
.\Client\bin\Release\net10.0-windows\TeamConnect.exe
```

The screenshots in `docs/images` were taken this way, with fictional bookmarks (`*.example.invalid`) and the local Coordinator described above. The status line at the bottom shows the signed-in Windows account; blank it out before publishing a screenshot.

## Releases

Pushing a tag such as `v0.1.0` starts the release workflow. It builds all components, creates the client installer and update packages with [Velopack](https://velopack.io) (`releases.win.json`, `*.nupkg`, `Setup.exe`, `Portable.zip`) and attaches everything to a GitHub release, together with the Coordinator, Agent and install guide ZIPs. A tag like `v0.1.0-preview.1` creates a pre-release.

Do not delete the update assets from releases, or installed clients cannot update. The update check requires the repository to be public.
