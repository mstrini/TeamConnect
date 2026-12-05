# TeamConnect

TeamConnect consists of a Windows WPF client, an IIS-hosted Coordinator API, and an optional Windows Agent installed on each managed desktop. This README is the central installation and certificate setup guide; the project-specific READMEs contain component details.

## Packages

Download the matching packages from the [latest GitHub release](https://github.com/mstrini/TeamConnect/releases):

- **TeamConnect.Client-win-Setup.exe** — recommended client installer (see below).
- **TeamConnect.Client-win-Portable.zip** — client without installation: extract anywhere and run `TeamConnect.exe`; also updates itself.
- **TeamConnect-Coordinator-win-x64.zip** — IIS API and `coordinator.example.json`.
- **TeamConnect-Agent-win-x64.zip** — Windows service, agent configuration template, and service installer.
- **TeamConnect-Install-Guide.zip** — this guide and the preview certificate provisioning script.

Pre-release tags (`-preview`, `-alpha`, `-beta`, `-rc`) are intended for evaluation, not production.

### Client installation and updates

`TeamConnect.Client-win-Setup.exe` installs the client for the current user into `%LocalAppData%\TeamConnect.Client` without administrator rights and creates Start menu and desktop shortcuts. It can be removed via **Settings → Apps**; user data (bookmarks, settings in `%LocalAppData%\TeamConnect`) is kept.

The installed client checks the GitHub releases of this repository at startup and every four hours. When a newer version is available, an **Update** button appears in the title bar; clicking it downloads the update, saves bookmarks and restarts TeamConnect. Stable installations only receive stable releases; installations of a pre-release also receive newer pre-releases. The update check requires the repository to be public and `github.com` to be reachable from the client.

Releases are created by pushing a tag such as `v0.1.0`; the workflow builds the installer and update packages (`releases.win.json`, `*.nupkg`) and attaches them to the release. Do not delete these assets from releases, or installed clients cannot update.

## Network layout

The client connects to the Coordinator's HTTPS catalog endpoint (normally TCP 443) using Windows Authentication. The Coordinator initiates a persistent outbound TCP connection **from the Coordinator to each Agent** on TCP 8467. The Agent streams status heartbeats over that connection every 20 seconds. After 90 seconds without a heartbeat, the catalog reports the machine Offline. The Agent does not initiate a connection to the Coordinator and exposes no HTTP, shell, or command endpoint.

Permit only these paths:

| Source | Destination | Port | Purpose |
| --- | --- | ---: | --- |
| TeamConnect clients | Coordinator IIS site | TCP 443 (or your HTTPS binding) | Windows-authenticated catalog |
| Coordinator server | Each Agent host | TCP 8467 | Mutual-TLS status stream |
| Agent host | Coordinator server | none required | The Agent opens no outbound session |

Restrict TCP 8467 at network firewalls to the Coordinator's fixed address(es). The Agent installer adds a Windows Firewall rule scoped to the configured Coordinator IPs, listener port, program, and Domain/Private profiles. Do not expose the port to user or public networks.

## 1. Install and configure the Coordinator

1. On a Windows Server, install IIS, enable Windows Authentication, disable Anonymous Authentication for the site, and install the ASP.NET Core Hosting Bundle to provide IIS's ASP.NET Core Module (ANCM). The API package is self-contained for `win-x64`, so no separate .NET runtime installation is needed for TeamConnect. Configure an HTTPS binding and a certificate trusted by client computers.
2. Extract `TeamConnect-Coordinator-win-x64.zip` to the IIS site's application directory. IIS starts the bundled `TeamConnect.Coordinator.Api.exe`; do not change `web.config` back to `dotnet` plus a DLL. Keep the included `coordinator.example.json` as a template; copy it to `coordinator.json` beside the published API. The example is not production-ready.
3. Set each folder's `AllowedGroupSids` to the SID of its AD security group, and replace example machine IDs, names, RDP hostnames, and values. Empty group lists deny catalog access. Do not put RDP passwords in this file.
4. Secure `coordinator.json` to administrators and the IIS application-pool identity. The `/health` endpoint is anonymous and returns no machine information; catalog access requires Windows Authentication.
5. The API writes structured logs to `logs` beside the published executable by default. Create that directory and grant the IIS application-pool identity Modify permission before starting the site, or set `FileLogging:Directory` in `coordinator.json` to a dedicated log directory and grant permission there. Logs include HTTP request summaries and Coordinator/Agent connection events; rotation retains at most 10 files of up to 10 MB each. Protect the logs as operational data.
6. Keep the Coordinator server's HTTPS certificate for client-to-IIS access separate from the mTLS Agent certificates described below.

If the Coordinator log reports `RevocationStatusUnknown` while the certificate fingerprint matches, allow the Coordinator server to reach the issuing CA's CRL/OCSP distribution endpoints over the network. Keep online revocation checking enabled; do not work around the error by disabling certificate validation.

## 2. Create preview mTLS certificates

For production, use the organization's AD CS/PKI. Issue a unique Agent certificate per host with **Server Authentication** EKU and a DNS SAN matching that host's `AgentHost`, plus a Coordinator certificate with **Client Authentication** EKU. Trust the issuing CA on the Coordinator and Agent hosts, allow revocation checks to reach the CA, and protect private keys. The included script creates a private, self-signed **preview/test CA** and these leaf certificates; it is not a replacement for corporate PKI.

Run certificate issuance on a dedicated, trusted Windows admin workstation with PowerShell 5.1 or later. Do not issue from a source repository folder. This creates a new, access-restricted output directory; the PFX files contain private keys and must be transferred securely and deleted from temporary locations after installation.

```powershell
$script = '.\scripts\New-TeamConnectPreviewCertificates.ps1'
$machineIds = @(
	'6b35a722-d53d-45e0-930e-67c4e60f6270',
	'REPLACE-WITH-SECOND-MACHINE-ID'
)
$agentDnsNames = @(
	'desktop01.contoso.example',
	'desktop02.contoso.example'
)
& $script -Mode Issue `
	-OutputDirectory 'C:\Secure\TeamConnectPreviewPki' `
	-AgentMachineIds $machineIds `
	-AgentDnsNames $agentDnsNames `
	-CoordinatorDnsName 'coordinator01.contoso.example'
```

The script prompts for a strong PFX password (at least 16 characters). It creates a five-year preview root CA in the issuing user's certificate store, one-year leaf certificates, and `certificate-config.json` containing the Coordinator certificate DNS name/issuer, SHA-256 fingerprints, and the machine-to-certificate mapping. Set `CoordinatorDnsName` when issuing so it matches the name configured on Agents. The issuing CA private key is non-exportable and stays on the admin workstation; generated leaf private keys are exported to password-protected PFX files and removed from its certificate store. Protect the workstation. If the CA key is lost, issue a new preview CA and replace the trusted root on all hosts. Do not commit the bundle, PFX files, passwords, or real configuration.

`certificate-config.json` is not secret. For the preview certificates, copy the Coordinator DNS name and issuer into the identity settings and copy each Agent SHA-256 pin into both corresponding runtime configurations:

- `CoordinatorClientCertificateDnsName` and `CoordinatorClientCertificateIssuer` → `AgentTransport:CoordinatorClientCertificateSubject` and `AgentTransport:CoordinatorClientCertificateIssuer` in `coordinator.json`. The Coordinator selects the newest currently valid certificate matching the subject and issuer, with a private key and Client Authentication EKU; it does not pin the Coordinator certificate thumbprint.
- Each Agent's `AgentCertificateSha256`, `AgentHost`, `AgentPort`, and `MachineId` → its matching `Catalog.Folders[].Machines[]` entry (`AgentPort` is TCP 8467).
- `CoordinatorClientCertificateDnsName` and `CoordinatorClientCertificateIssuer` → `Agent.CoordinatorCertificateDnsName` and `Agent.CoordinatorCertificateIssuer` on every Agent.
- The matching Agent's `MachineId` and `AgentCertificateSha256` → `Agent.MachineId` and `Agent.AgentCertificateSha256` in that Agent's settings. For certificates supplied by IT, configure their 40-character Windows thumbprints using `AgentCertificateThumbprint` on the Agent and Coordinator instead.
- `Agent.AllowedCoordinatorAddresses` → the Coordinator's actual source IP address(es) as seen by the Agent. Do not use a broad subnet unless it is explicitly required and approved.

The Agent certificate thumbprint pins its leaf certificate; the trusted CA chain and online revocation checks are validated independently. Coordinator certificate selection and Agent-side identity checks use the configured subject/SAN DNS name and issuer so Coordinator certificate renewal does not require updating a thumbprint. Do not disable TLS validation.

## 3. Install certificates on target hosts

Securely transfer the root `.cer` and only the appropriate leaf PFX to each destination host. The Coordinator needs `CoordinatorClient.pfx`; each Agent needs only its numbered `Agent-XX.pfx`. Use elevated PowerShell on each destination. Import the Coordinator certificate on the Coordinator server:

```powershell
& 'C:\Secure\TeamConnectInstall\scripts\New-TeamConnectPreviewCertificates.ps1' `
	-Mode Install `
	-BundleDirectory 'C:\Secure\TeamConnectPreviewPki' `
	-Role Coordinator

```

Import an Agent certificate on its matching host; use the `Index` from `certificate-config.json`:

```powershell
& 'C:\Secure\TeamConnectInstall\scripts\New-TeamConnectPreviewCertificates.ps1' `
	-Mode Install `
	-BundleDirectory 'C:\Secure\TeamConnectPreviewPki' `
	-Role Agent `
	-AgentIndex 1
```

Install mode adds the public preview CA to **Local Computer → Trusted Root Certification Authorities**, imports only the requested leaf PFX into **Local Computer → Personal**, prompts for its password, and verifies its SHA-256 fingerprint against the manifest. For production CA-issued certificates, install the organization CA chain and the appropriate leaf certificates by your normal PKI process.

The IIS application-pool identity needs read access to the Coordinator client certificate private key. Use `certlm.msc` → **Personal → Certificates** → the TeamConnect Coordinator client certificate → **All Tasks → Manage Private Keys**, then grant Read to the actual `IIS AppPool\<pool-name>` identity. On Agents, the service runs as `NT AUTHORITY\LocalService` by default; grant that identity read access to the Agent private key. Keep private-key ACLs narrow.


## 4. Configure and install Agents

On each Agent host, create `%ProgramData%\TeamConnect\Agent\appsettings.json` from the Agent package's `appsettings.example.json`. Fill in the machine ID, Agent certificate thumbprint or SHA-256 fingerprint, expected Coordinator certificate DNS name and issuer, the Coordinator source IP allow-list, and the listener address/port (`0.0.0.0:8467` is suitable only when host firewall/network ACLs restrict access). The installer grants the selected service identity read access to the configuration file; SYSTEM and local Administrators retain full access.

Extract the Agent package to a local directory, open an elevated PowerShell session, then run:

```powershell
.\Install-AgentService.ps1 -PublishedDirectory 'C:\Install\TeamConnectAgent'
```

The installer validates the configuration, installs/updates the Windows service (as `NT AUTHORITY\LocalService` by default; `-ServiceAccount` can select another built-in service account), creates the scoped inbound Windows Firewall rule, and prepares a restricted log directory. The selected service identity needs read access to the Agent certificate's private key. The Agent writes rotating structured logs under `%ProgramData%\TeamConnect\Agent\logs` by default (up to 10 files, 10 MB each); the location can be changed through `FileLogging:Directory`. If no TeamConnect configuration exists, the installer copies the example template and stops instead of copying legacy bearer-token credentials; configure the new certificate settings and run it again. The old EasyConnect configuration remains untouched.

On network firewalls, allow Coordinator → Agent TCP 8467. No Agent → Coordinator firewall rule is needed. The Coordinator process must be able to reach every configured Agent and the certificate revocation endpoints. Agent connection settings in `coordinator.json` are reloaded automatically; restart the Agent service after changing its local settings.

## 5. Configure Coordinator agent entries and test

In `coordinator.json`, configure the Coordinator client certificate subject and issuer, then each Agent entry. A representative Agent entry is:

```json
{
  "Id": "6b35a722-d53d-45e0-930e-67c4e60f6270",
  "Host": "desktop01.contoso.example",
  "AgentHost": "desktop01.contoso.example",
  "AgentPort": 8467,
  "AgentCertificateThumbprint": "40-CHARACTER-WINDOWS-THUMBPRINT",
  "Port": 3389
}
```

`Host`/`Port` describe the RDP target. `AgentHost`/`AgentPort` independently describe the Agent listener. Remove `AgentTokenSha256`; the HTTP bearer-token heartbeat endpoint has been removed. Changes to Agent connection entries are applied automatically without recycling the IIS application pool.

Check the Coordinator application log for a mutually authenticated connection and incoming heartbeat. Check `%ProgramData%\TeamConnect\Agent\logs` on the Agent for its listener, authenticated connections, and certificate-validation details. The catalog should show the configured machine Offline before the first heartbeat, then report its session status. Confirm it becomes Offline after stopping the Agent service. The Coordinator retries unreachable Agents with backoff; heartbeat state is in memory and is rebuilt after the Coordinator restarts.

## 6. Install the WPF client

Install the client with `TeamConnect.Client-win-Setup.exe` (or extract `TeamConnect.Client-win-Portable.zip` to a trusted location and run `TeamConnect.exe`). The client package is self-contained for Windows x64; Windows Remote Desktop ActiveX components must still be available on the client OS. Configure the Coordinator HTTPS URL in the client. The signed-in Windows account must belong to a group allowed by the corresponding folder's `AllowedGroupSids`.

Bookmarks and shared desktops can carry tags, shown as small labels on the tiles. Edit local tags in the bookmark dialog (comma-separated); for shared desktops, set `"Tags": [ "build", "windows 11" ]` on the machine entry in `coordinator.json`. The search box matches tags as well; several words must all match, `#tag` searches tags only, and clicking a tag on a tile filters by it.

### Connecting through an SSH jump host

A bookmark can reach a desktop through an SSH jump host (bastion) that only allows port forwarding. Set **SSH jump host** in the bookmark dialog to an ssh destination: a host alias from your `~/.ssh/config` (recommended; it carries user, key file and port), `user@host`, or `ssh://user@host:port`. Set **Computer / host** and **RDP port** to the target as seen from the jump host (for example its internal IP and 3389).

When connecting, TeamConnect starts the Windows OpenSSH client (`ssh -N -L 127.0.0.1:<free port>:<target>:<port> …`) and connects RDP to the local end of the tunnel. One ssh connection per jump host is shared by all tabs: it forwards every bookmarked target behind that jump host, each on its own free port on 127.0.0.1, so only the first connection asks for the passphrase. It stays open while any tab uses it and closes 10 minutes after the last one ends (reconnecting in between needs no new login); a bookmark added later behind the same jump host opens a new connection once. Your SSH configuration, keys, `known_hosts` and ssh-agent apply unchanged, host keys are always verified by ssh, and TeamConnect never stores keys or passphrases. If ssh needs a key passphrase or a first-time host key confirmation, TeamConnect opens an SSH window for it; keep that window open, it carries the tunnel. To connect without that window, load the key into the Windows ssh-agent once (`ssh-add <keyfile>`; the *OpenSSH Authentication Agent* service must be running, which an administrator can enable). RD Gateway settings are ignored for jump host connections, and RDP may show a certificate warning because it connects to `127.0.0.1`. Jump hosts are available for local bookmarks.

Before connecting to a shared desktop, the client asks the Coordinator, which in turn asks the machine's Agent for its current state over the existing mutually authenticated connection (the Agent accepts only this status request and answers within milliseconds; older Agents fall back to the last heartbeat after 3 seconds). The Coordinator also remembers for two minutes who has just started connecting, so two users who connect at nearly the same moment are warned about each other. If the desktop is in use by someone else, someone is just connecting, or a reservation message is set, the client shows a warning and connects only after confirmation. Update the Coordinator and the Agents together to get live checks; the client falls back to the last known catalog status when the Coordinator is older or unreachable.

The Coordinator shares catalog metadata and status, not an RDP tunnel. When a user selects a tile, the client connects to the configured RDP host directly; client-to-RDP reachability and RDP credentials remain separate requirements.

## Release and operational notes

A tag `vX.Y.Z-preview.N` creates a GitHub **pre-release**; a stable `vX.Y.Z` tag creates a normal release. Both include client, Coordinator, Agent, and installation-guide ZIP assets. The API and Agent status are in memory. Agent heartbeats show status only and do not reserve a machine or prevent multiple RDP connections. Keep this repository and all deployment artifacts restricted to authorized users.

See [Coordinator details](Coordinator/README.md) and [Agent details](Coordinator.Agent/README.md).

## Testing the Coordinator locally

The Coordinator can run on a developer workstation without IIS, certificates or Agents:

1. Open `TeamConnect.slnx` in Visual Studio, select `TeamConnect.Coordinator.Api` as startup project and press **F5** (or run `dotnet run --project Coordinator`). The API starts on `http://localhost:57086` and opens `/health`.
2. In the TeamConnect client, set the coordinator URL to `http://localhost:57086` (plain HTTP is accepted only for localhost).

In this local mode (environment `Development`) the API authenticates your Windows account itself instead of relying on IIS, and loads `Coordinator/coordinator.Development.json` instead of `coordinator.json`. That file grants access to all authenticated users (`S-1-5-11`) and contains three sample desktops (free, in use with a connected user, untagged) with tags, so tiles, search, reservation messages and the connect warning can be tried immediately. Edit it freely for experiments; it is reloaded on save and never included in published packages. Connecting to the sample hosts fails by design; replace a `Host` with a real machine to test an RDP connection. Reservation messages are stored in `Coordinator/bin/Debug/.../logs/reservations.json`.

For production, do not publish from Visual Studio; use the packages from the GitHub release, which the release workflow builds from a tag.

## License

TeamConnect is released under the [MIT License](LICENSE). Third-party components and their licenses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt); both files are included in every release package.
