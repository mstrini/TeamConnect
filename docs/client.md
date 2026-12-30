# TeamConnect user guide

[← Back to overview](../README.md)

## Installation and updates

`TeamConnect.Client-win-Setup.exe` from the [latest release](https://github.com/mstrini/TeamConnect/releases/latest) installs the client for the current user into `%LocalAppData%\TeamConnect.Client`. It needs no administrator rights and creates Start menu and desktop shortcuts. The client is self-contained for Windows x64; only the Windows Remote Desktop components, which are part of Windows, are required. Uninstall via **Settings → Apps**; your bookmarks and settings in `%LocalAppData%\TeamConnect` are kept.

`TeamConnect.Client-win-Portable.zip` is the same client without installation: extract it anywhere and run `TeamConnect.exe`. It updates itself as well.

The client checks the GitHub releases at startup and every four hours. When a newer version is available, an **Update** button appears in the title bar. Clicking it downloads the update, saves your bookmarks and restarts TeamConnect. Stable installations only receive stable releases; installations of a pre-release also receive newer pre-releases. The check needs `github.com` to be reachable.

## Connecting

Enter a computer name or IP address, optionally a user name and a password, and click **Connect**. The password is used for this session only and never stored. If it is left empty and credentials are saved in the Windows Credential Manager for `TERMSRV/<host>` (for example via `cmdkey /add:TERMSRV/<host> /user:<user> /pass`), TeamConnect fills in their user name and Windows signs in with the saved password. TeamConnect cannot read that password; Windows keeps it to itself. Whether Windows may use it for a computer is a group policy ("Allow delegating saved credentials", for computers outside the domain the variant "with NTLM-only server authentication"). Otherwise Windows asks for the password.

A badge above the fields shows what **Connect** will use:

- **Bookmark · <name>**: a tile is selected (the badge has the colours of the selected tile), and Connect uses that bookmark's settings: type, port, SSH jump host, RD Gateway and the rest. You may type another user name or a password; to change the other settings, use **Edit…** on the tile. The bookmark stays in the form when you open another folder, and the badge then says that its tile is not shown there.
- **Manual connection**: no tile is selected. You get there by typing another computer than the bookmark's, by **Enter manually** (it keeps the bookmark's values) or with **＋** in the title bar. **Options** sets the connection type (remote desktop or SSH terminal), the port, an SSH jump host and, for remote desktops, an RD Gateway and the shared clipboard. **Save as bookmark…** opens the bookmark dialog with these values; the form then shows the new bookmark. If the same connection is a bookmark already, it opens that bookmark for editing instead of saving a second one.

Manual connections are not saved as bookmarks, but kept in a **history**: the clock button next to the computer (or **Alt+Down** in the computer field) lists the last 25, newest first, with type, port, user, jump host or gateway and when you connected. Choosing one puts it back into the form as a manual connection, with its options; connecting again moves it to the top instead of adding it twice. The **×** next to an entry removes it, **Clear history** removes all. Passwords are never kept. The history is saved in `ConnectionHistory.json`; connections to bookmarks are not recorded.

What you typed stays when the list of tiles is refreshed (for example every 30 seconds with a Coordinator) or when you switch tabs; only selecting a tile puts that bookmark in the form.

Each connection opens as a tab:

- **Drag** a tab out of the window to give it its own window, or between windows.
- **F11** or the tab's context menu switches to full screen; **Esc** or F11 leaves it.
- **Middle-click** a tab to close it.
- Closing the window with **×** or Alt+F4 asks first while one of its connections is open or connecting, so you do not quit by accident. Updates and signing out of Windows close without asking.
- The **theme button** in the title bar (next to **＋**) switches between light, dark and your Windows setting. The choice is kept, and open SSH terminals switch along.
- **Keep session active** (RDP tabs, in the tab's context menu): for servers that sign you out or disconnect you after some idle minutes, for example when you work from that desktop on further remote connections. Once the session has not been used for a minute, TeamConnect sends it a short press of the Shift key once a minute, alternating left and right Shift (Shift alone types nothing), and, while the session is visible, a tiny mouse movement (1 pixel, at the last position of your mouse in the session). A session counts as used while its tab is selected in the active TeamConnect window and you are working on this computer. Sessions in other tabs and in a minimized window are kept active as well; there the Remote Desktop window is hidden and passes on only the first mouse movement, so only the Shift key is sent. The input goes only into the remote session: your own computer still locks as usual. A lightning symbol on the tab shows that it is on; its tooltip shows the time of the last nudge, what was sent and how many nudges so far. For a shared desktop with a Coordinator Agent, the idle time on its tile should not grow beyond about two minutes while the session is kept active. To switch it on for every connection to a desktop, tick **Keep the session active while I'm away** in the bookmark's settings. A further connection opened inside the remote desktop is kept alive only if its window is in front there and the mouse pointer is over it. Idle sign-out is often a company policy; use this only where that is acceptable.
- **Type clipboard text** (RDP tabs, in the tab's context menu): types the text from your clipboard into the remote session as key presses, where its cursor is. Use it where pasting does not work: without clipboard sharing, on a Windows lock or sign-in screen, or in a further remote connection opened on that desktop. Each character is typed with the key that produces it on your keyboard layout (with Shift or AltGr as needed; dead keys such as ^ are followed by a space), so the remote desktop must use the same layout, which it does unless someone changed it there. Characters your layout has no key for (for example → or emoji) are left out; TeamConnect lists them first. For text with line breaks (typed as Enter, which runs commands in a terminal), more than 200 characters or such characters it asks before typing. It types about 20 to 40 characters a second, and only while TeamConnect is in front and the session has the keyboard focus: if you switch to another program or tab, it stops, so nothing is typed elsewhere. To stop it yourself, choose **Stop typing clipboard text** in the tab's context menu. Turn off Caps Lock first, otherwise TeamConnect does not start, because upper and lower case would be swapped.
- If the RDP session ends, the tab shows a **Reconnect** button.
- If a connection to the same host, port, RD Gateway and SSH jump host is already open in a tab, TeamConnect asks whether to **go to that tab** or **connect again**. The user name is not compared, so the dialog shows who the open tab is signed in as.

### Passwords from KeePassXC

If you keep your passwords in [KeePassXC](https://keepassxc.org), TeamConnect can take the user name and password from there instead of you typing them. It uses KeePassXC's browser integration, so switch that on once in KeePassXC: **Tools → Settings → Browser Integration → Enable browser integration**.

- Give each entry the URL `rdp://<computer>`, written as you enter the computer in TeamConnect, for example `rdp://desktop-01` or `rdp://server.example.com`. Several entries with the same URL (for example an admin and a normal account) are fine.
- Click the **key button** next to the password field: TeamConnect fills in the user name and password of the matching entry. If there are several, it lists them (title, user name, group) and you choose one.
- In a bookmark's settings, tick **Get the password from KeePassXC** to do this every time you connect with that bookmark, and also when you reconnect a tab. If KeePassXC has no entry or does not answer, TeamConnect says why and offers to connect without it.
- The first time, KeePassXC asks whether to allow the connection and for a name for it (for example "TeamConnect"). TeamConnect keeps that connection's key in `%LocalAppData%\TeamConnect\KeePassXC.json`, encrypted for your Windows user. KeePassXC may also ask before it hands out an entry; tick **Remember** there to stop that. To revoke the access, remove the connection in KeePassXC (**Database → Database Settings → Browser Integration**).
- If the database is locked, KeePassXC shows its unlock dialog.
- The password is used for that connection only: TeamConnect neither stores it nor writes it to a log.

## Bookmarks and folders

Connections are saved as bookmark tiles. **+ Add** creates one; right-click a tile to connect, edit, duplicate or delete it. **Duplicate…** opens the edit dialog for a copy; the copy is only added when you save it, and lands right after the original. Right-click a folder to add a bookmark directly to it, or to rename or delete the folder. Renaming moves its bookmarks along (a name that already exists merges the two folders); deleting asks whether its bookmarks move to **Favorites** or are deleted too. **Favorites** is the default folder and cannot be deleted. Tiles can be dragged to another folder; **Ctrl+drag** copies. **+ Folder** adds a folder.

Per bookmark you can set the port, an RD Gateway, clipboard redirection, keyboard handling (where Windows key combinations go), whether to get the password from KeePassXC, tags, a description and an SSH jump host.

The optional **description** is free text over several lines, for example what the computer is used for or whom to ask. Tiles with a description show an (i) icon: point at it to see the first lines, click it to read the whole text in a read-only window that scrolls for long texts. Shared desktops get their description from the Coordinator. The search also finds words in the description.

**Import JSON / RDP** reads `.rdp` files or a TeamConnect JSON export; **Export** writes all bookmarks to JSON. Your data lives in `%LocalAppData%\TeamConnect` (`Bookmarks.json`, `Folders.json`). If one of these files ever cannot be read, TeamConnect keeps a copy named `….unreadable-<date>` next to it before anything can overwrite it, and tells you about it.

## Tags and search

Tags are short labels such as `prod`, `office` or `windows 11`, shown as small chips on the tiles. Enter them comma-separated in the bookmark dialog (up to 12 per bookmark). Shared desktops get their tags from the Coordinator.

The search box above the folders filters all tiles:

- Several words must all match (name, host, user, folder, tag or description).
- `#tag` matches tags only, e.g. `#prod`. Spaces in tags can be left out: `#windows11`.
- Clicking a tag on a tile adds it to the search.

## Shared desktops

If your team runs a Coordinator, click **Coordinator** and enter its address, e.g. `https://server.example.com/teamconnect` (a missing `https://` or final `/` is added, and the address of its status page works too). **Connect** first tries the address: if it does not work, the dialog says why, for example that nothing answers there or that your account has no access, and **Save anyway** keeps it nevertheless. Shared desktops then appear under **Shared by coordinator**, in the folders your Windows account is allowed to see. Each tile shows the current status as a badge in its top right corner: **Available**, **In use** (by whom, from which computer, when they last connected, idle time; the tooltip shows the logon time, i.e. how long the session has been running, and since when the user has been idle, as a time and as a duration), **Reserved** with a note, or **Offline**.

A Windows Server allows two remote sessions at the same time (besides the console). While one of them is free, its tile stays **Available** and shows how many are in use, for example **Available · 1/2**; connecting then gives you a session of your own without disconnecting anyone, so TeamConnect does not warn. Only when all are in use does it warn, listing every session (user, computer, disconnected, idle time). The tile's tooltip lists all sessions. A reservation note applies to the whole server.

Right before you connect, TeamConnect asks the Coordinator for the live status of that desktop. You get a warning, and connect only after confirming, if:

- someone else is connected (connecting would usually disconnect them),
- someone else started connecting within the last two minutes,
- a reservation note is set.

Right-click a shared desktop and choose **Reservation message…** to leave a note for others, e.g. "Running tests until 3 pm". It is shown on the tile and in the warning; it does not lock the desktop. Hover over the note to see who last changed it and when; the dialog shows this too. Notes can also be edited on the Coordinator's status page in the browser.

The Coordinator only shares status. Your RDP connection still goes directly to the desktop, with your own credentials.

### Opening a desktop from the status page

Each tile on the Coordinator's status page has an **Open in TeamConnect** button. It opens a `teamconnect://` link, which TeamConnect registers for your Windows account when it is installed or updated (and removes when it is uninstalled). The first time, the browser asks whether it may open TeamConnect; allow it for the status page to skip the question from then on.

If TeamConnect is already running, the desktop opens there, in a new tab; otherwise TeamConnect starts. Starting TeamConnect yourself still opens another window as before. The connection goes through the same checks as a double-click on the tile, including the warning when someone else is connected or the desktop is reserved.

A link only names a desktop by its id: TeamConnect opens it only if it already knows that desktop from your Coordinator (or your own bookmarks). Host names or connection settings in a link are never used, so a link on another web site cannot make TeamConnect connect anywhere else.

### Your own settings for a shared desktop

The connection of a shared desktop (computer, port, RD Gateway, name, folder, tags, description) is set on the Coordinator. Right-click the tile and choose **Edit…** to change these settings for yourself:

- **Your Windows username**, saved so you don't have to type it every time
- **Get the password from KeePassXC**
- **Windows key and keyboard shortcuts**
- **Keep the session active while I'm away**. Others then do not see that your session is idle, so use it with care on a desktop you share.
- **Share clipboard**: you can turn it off, but not on when the Coordinator has turned it off for this desktop.

Your settings are saved only on your computer (`SharedDesktopSettings.json`). Only what you changed is kept, so later changes on the Coordinator still apply to the other settings. A person icon on the tile shows that your own settings are in use. **Use shared settings** in the dialog brings back the Coordinator's values.

## SSH terminals

When adding a bookmark, choose the **Connection type**: *Remote desktop (RDP)* or *SSH terminal*. SSH bookmarks show a `>_` symbol on the tile and tab, remote desktops a monitor.

An SSH terminal opens as a tab like a remote desktop. TeamConnect runs the Windows OpenSSH client (`ssh.exe`) in a real console and shows it with [xterm.js](https://xtermjs.org), so passwords, key passphrases and host key questions are answered right in the terminal, and full-screen programs such as `top` or `vim` work. Your `~/.ssh/config`, keys, `known_hosts` and ssh-agent apply unchanged:

- **Host** can be a host name, IP address or a host alias from your SSH config.
- **User** and **port** are optional; empty user and port 22 leave them to your SSH config.
- **SSH jump host** connects through a bastion (`ssh -J`).

In the terminal, **Ctrl+C** copies when text is selected (otherwise it interrupts the program), **Ctrl+V** or **Ctrl+Shift+V** pastes, and a right-click copies the selection or pastes. Programs that handle the mouse themselves, such as Claude Code, tmux or vim, copy their selection into your clipboard through the terminal (OSC 52; they can only write to it, never read it); to select with the terminal instead, hold **Shift** while dragging. **Ctrl+click** opens a web address in your browser (only http and https); the tooltip shows where a link goes. **F11** switches to full screen. **Ctrl+mouse wheel** or **Ctrl+Plus/Minus** changes the font size, **Ctrl+0** resets it; the size is kept for new terminals. When the connection ends, the terminal stays open with its output; press **Enter** to reconnect. Several terminals to the same host are fine, so TeamConnect does not ask about already open SSH tabs.

The terminal needs the Microsoft Edge WebView2 Runtime, which is part of current Windows 10 and 11.

## SSH jump hosts

Some desktops are only reachable through an SSH jump host (bastion) that allows port forwarding. For remote desktop bookmarks, TeamConnect can open the tunnel for you (SSH terminal bookmarks simply use `ssh -J`, see above):

1. Set up SSH as usual, ideally with a host entry in `%USERPROFILE%\.ssh\config` that names the jump host, user and key file.
2. In the bookmark, set **SSH jump host** to that host alias (or `user@host`, or `ssh://user@host:port`).
3. Set **Computer** and **port** to the desktop as seen from the jump host, e.g. its internal IP and `3389`.

When connecting, TeamConnect starts the Windows OpenSSH client (`ssh.exe`) and connects RDP through a local tunnel. Your SSH config, keys, `known_hosts` and ssh-agent are used unchanged, host keys are always verified, and TeamConnect never stores keys or passphrases.

- **Passphrase:** if ssh needs your key passphrase, or the first-time confirmation of the jump host's key, TeamConnect opens an SSH window for it. Enter the passphrase promptly, since jump hosts only wait a limited time. Keep the window open; it carries the tunnel. To avoid that window, load your key into the Windows ssh-agent once (`ssh-add <keyfile>`); the *OpenSSH Authentication Agent* service must be running.
- **One login for all tabs:** one SSH connection per jump host is shared by all tabs. It forwards every bookmarked desktop behind that jump host, so only the first connection asks for the passphrase. It stays open while a tab uses it and closes 10 minutes after the last one ends. A bookmark added later behind the same jump host needs one new login.
- **Security:** each forward listens on a free port on `127.0.0.1` only, so other computers cannot use it. The tunnel also ends when TeamConnect exits.
- **Notes:** RD Gateway settings are ignored for jump host connections. RDP may show a certificate warning because it connects to `127.0.0.1`. Jump hosts are available for your own bookmarks, not for shared desktops.

## Troubleshooting

| Problem | What to check |
| --- | --- |
| "RDP endpoint did not respond" | Is the computer on and reachable from your network, and is Remote Desktop enabled? |
| Windows does not offer to save the password | Usually a policy set by your administrator (for example for computers outside the domain). Enter the password per session. |
| "SSH jump host did not respond" | The jump host is often reachable only from certain networks, e.g. the company network. |
| "Host key has CHANGED" | TeamConnect will not connect. Check with your administrator before changing `known_hosts`. |
| Shared desktops are missing | Is the Coordinator address right, and is your Windows account a member of the allowed group? |
