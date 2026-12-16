<p align="center">
  <img src="docs/images/logo.png" alt="TeamConnect logo" width="96" height="96">
</p>

<h1 align="center">TeamConnect</h1>

<p align="center">
  <b>All your Remote Desktop connections in one window, and you can see who is already using a shared PC.</b>
</p>

<p align="center">
  <a href="https://github.com/mstrini/TeamConnect/releases/latest/download/TeamConnect.Client-win-Setup.exe"><b>Download for Windows</b></a>
  ·
  <a href="docs/client.md">User guide</a>
  ·
  <a href="docs/server-setup.md">Shared desktops setup</a>
  ·
  <a href="https://github.com/mstrini/TeamConnect/releases">All releases</a>
</p>

TeamConnect is a Remote Desktop (RDP) client for Windows. You keep your desktops and servers as tiles, sorted into folders and tags, and open them as tabs side by side. In a team, an optional Coordinator also shows shared desktops: whether they are free, who is connected and since when. Nobody gets kicked out of a session by accident anymore.

| Dark | Light |
| --- | --- |
| ![TeamConnect in dark mode](docs/images/screenshot-dark.png) | ![TeamConnect in light mode](docs/images/screenshot-light.png) |

## Features

- **Tabs instead of window chaos.** Every connection opens as a tab. Drag a tab out to get its own window, switch to full screen with F11, close with the middle mouse button. If a desktop is already open, TeamConnect offers to jump to its tab.
- **Bookmarks that stay tidy.** Folders, drag and drop (Ctrl+drag copies), import of `.rdp` files, export as JSON.
- **Tags and quick search.** Small tags on the tiles, such as `prod` or `windows 11`. Type to filter, use `#tag` to search tags only, or click a tag on a tile.
- **Shared desktops for teams.** With a Coordinator, shared PCs appear with their live status: free, in use (by whom, from where, idle time) or reserved with a note. If someone else is connected, or is connecting at that moment, TeamConnect warns you first. A status page shows the same overview in the browser, where reservation notes can be edited too and **Open in TeamConnect** connects right away. Each note shows who last changed it.
- **SSH terminals.** Bookmarks can be remote desktops or SSH terminals, side by side in the same tabs, with your existing SSH config and keys.
- **SSH jump hosts.** Desktops behind a bastion host can be reached through an SSH tunnel with your existing SSH configuration and keys. One login serves all tabs.
- **RD Gateway** support, clipboard and keyboard options per bookmark.
- **Keep session active.** Per tab or bookmark, TeamConnect gently keeps an idle remote desktop from being signed out, without touching your own computer's screen lock.
- **No password storage in the app.** Passwords are used for the session only, or Windows signs in with credentials saved in its Credential Manager.
- **Light and dark**, following your Windows setting or chosen with the theme button in the title bar.
- **Installs without admin rights** and updates itself from GitHub releases.

## Getting started

1. **Download and run** [TeamConnect.Client-win-Setup.exe](https://github.com/mstrini/TeamConnect/releases/latest/download/TeamConnect.Client-win-Setup.exe). It installs for your user only, needs no administrator rights and no separate .NET installation (Windows 10/11, x64). The installer is not code-signed, so Windows SmartScreen may ask for confirmation (*More info → Run anyway*).
2. **Connect.** Enter a computer name and click **Connect**, or add it as a bookmark with **+ Add**.
3. **Optional: shared desktops.** If your team runs a Coordinator, click **Coordinator** and enter the address you got from your administrator.

When a new version is released, an **Update** button appears in the title bar. One click installs it and restarts TeamConnect, and your bookmarks are kept.

Prefer not to install? Use `TeamConnect.Client-win-Portable.zip` from the [releases](https://github.com/mstrini/TeamConnect/releases): extract and run `TeamConnect.exe`.

## Shared desktops for teams

The client works on its own. Status of shared desktops needs two server components that an administrator sets up once:

- **Coordinator:** a small web API on IIS. It lists the shared desktops in folders, each visible to one or more AD groups, and collects their status.
- **Agent:** a Windows service on each shared desktop. It reports who is logged on, over a mutually authenticated TLS connection. It accepts no commands.

Setup, certificates and firewall rules are described in the **[Coordinator and Agent setup guide](docs/server-setup.md)**.

## Documentation

- [User guide](docs/client.md): bookmarks, tags, shared desktops, SSH jump hosts, credentials, updates
- [Coordinator and Agent setup](docs/server-setup.md): for administrators
- [Development](docs/development.md): building, testing the Coordinator locally, releases
- Component details: [Coordinator](Coordinator/README.md) · [Agent](Coordinator.Agent/README.md)

## License

TeamConnect is released under the [MIT License](LICENSE). Third-party components and their licenses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
