# Shared desktops: Coordinator and Agent setup

[← Back to overview](https://github.com/mstrini/TeamConnect#readme)

This guide is for administrators. The TeamConnect client works without any server; the Coordinator and Agents add the shared desktops list with live status (who is connected, idle time, reservation notes).

## How it fits together

```
TeamConnect clients ──HTTPS + Windows auth──► Coordinator (IIS) ──mutual TLS, TCP 8467──► Agent on each shared desktop
        │                                                                                        ▲
        └──────────────────────────────────── RDP, directly ─────────────────────────────────────┘
```

- The **Coordinator** is an ASP.NET Core API on IIS. It lists shared desktops per folder, each visible to one or more AD groups (`coordinator.json`) and keeps their status in memory.
- The **Agent** is a Windows service on each shared desktop. It reports logged-on session state, user, client name, logon time, last (re)connect time and idle time. On a Windows Server, which allows two remote sessions, it lists every session and the session limit, so a server with a free session shows as available. It opens no connection itself, exposes no HTTP, shell or command endpoint, and only answers status requests from the Coordinator.
- The client connects to the desktops **directly** via RDP; the Coordinator shares status, not a tunnel. Status shows who is connected; it does not lock a desktop.

## Packages

From the [latest release](https://github.com/mstrini/TeamConnect/releases/latest):

- **TeamConnect-Coordinator-win-x64.zip**: IIS API and `coordinator.example.json`.
- **TeamConnect-Agent-win-x64.zip**: Windows service, configuration template and service installer.
- **TeamConnect-Install-Guide.zip**: this guide and the preview certificate script.

Pre-release tags (`-preview`, `-alpha`, `-beta`, `-rc`) are intended for evaluation, not production.

## Network layout

The client connects to the Coordinator's HTTPS catalog endpoint (normally TCP 443) using Windows Authentication. The Coordinator initiates a persistent outbound TCP connection **from the Coordinator to each Agent** on TCP 8467. The Agent streams status heartbeats over that connection every 20 seconds. After 90 seconds without a heartbeat, the catalog reports the machine Offline. The Agent does not initiate a connection to the Coordinator and exposes no HTTP, shell, or command endpoint.

Permit only these paths:

| Source | Destination | Port | Purpose |
| --- | --- | ---: | --- |
| TeamConnect clients | Coordinator IIS site | TCP 443 (or your HTTPS binding) | Windows-authenticated catalog |
| Coordinator server | Each Agent host | TCP 8467 | Mutual-TLS status stream |
| Agent host | Coordinator server | none required | The Agent opens no outbound session |

Restrict TCP 8467 at network firewalls to the Coordinator's fixed address(es). The Agent installer adds a Windows Firewall rule scoped to the configured Coordinator IPs, listener port and program, in all network profiles: a VPN connection can put the Coordinator's network in the Public profile, and the rule would then block it. `-FirewallProfile Domain,Private` narrows it. Do not expose the port to user or public networks.

## 1. Install and configure the Coordinator

1. On a Windows Server, install IIS, enable Windows Authentication, disable Anonymous Authentication for the site, and install the ASP.NET Core Hosting Bundle to provide IIS's ASP.NET Core Module (ANCM). The API package is self-contained for `win-x64`, so no separate .NET runtime installation is needed for TeamConnect. Configure an HTTPS binding and a certificate trusted by client computers.
2. Extract `TeamConnect-Coordinator-win-x64.zip` to the IIS site's application directory. IIS starts the bundled `TeamConnect.Coordinator.Api.exe`; do not change `web.config` back to `dotnet` plus a DLL. Keep the included `coordinator.example.json` as a template; copy it to `coordinator.json` beside the published API. The example is not production-ready.
3. Set each folder's `AllowedGroupSids` to the SIDs of the AD security groups that may see it, and replace example machine IDs, names, RDP hostnames, and values. Empty group lists deny catalog access. Do not put RDP passwords in this file. See [Folder access for several AD groups](#folder-access-for-several-ad-groups).
4. Secure `coordinator.json` to administrators and the IIS application-pool identity. The `/health` endpoint is anonymous and returns no machine information; the catalog and the browser status page (`/dashboard`) require Windows Authentication.
5. The API writes structured logs to `logs` beside the published executable by default. Create that directory and grant the IIS application-pool identity Modify permission before starting the site, or set `FileLogging:Directory` in `coordinator.json` to a dedicated log directory and grant permission there. Logs include HTTP request summaries and Coordinator/Agent connection events; rotation retains at most 10 files of up to 10 MB each. Protect the logs as operational data.
6. Keep the Coordinator server's HTTPS certificate for client-to-IIS access separate from the mTLS Agent certificates described below.

### Updating the Coordinator

The Coordinator package contains `Update-Coordinator.ps1`. To update to the newest release, run it in an elevated PowerShell session on the Coordinator server:

```powershell
& 'C:\inetpub\TeamConnect\Update-Coordinator.ps1' -AppPoolName TeamConnect -TargetDirectory 'C:\inetpub\TeamConnect'
```

Without `-AppPoolName` or `-TargetDirectory`, the script asks for them. It lists the application pools and suggests the directory IIS uses for the chosen pool. It downloads `TeamConnect-Coordinator-win-x64.zip` from the latest GitHub release, checks its SHA-256 digest, stops the application pool, replaces the files and starts the pool again. The script does nothing when the installed version is already the newest one.

- **Kept:** `coordinator.json`, the `logs` directory with the reservation notes, and any other file that is not in the package. An existing `web.config` is kept too. If it differs from the one in the package, the new one is saved as `web.config.new` for comparison; `-ReplaceWebConfig` replaces it.
- **Rollback:** the previous version is copied to `<directory>.previous`. After the update the script calls `/health`, using the site's IIS bindings or `-HealthUrl`. If the Coordinator answers with a server error, such as a failed start, the script restores the previous version. If `/health` cannot be reached at all, it only warns.
- **Other options:** `-PackagePath 'C:\Install\TeamConnect-Coordinator-win-x64.zip'` installs a package you have already downloaded, for servers without internet access. `-Prerelease` also considers pre-releases, `-Force` reinstalls the same version.
- **First installation:** pointed at an empty directory, the script installs the Coordinator there and creates `logs` with Modify permission for the pool identity. Steps 3 and 4 above, `coordinator.json` and its permissions, are still yours to do.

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

The IIS application-pool identity needs read access to the Coordinator client certificate private key. Use `certlm.msc` → **Personal → Certificates** → the TeamConnect Coordinator client certificate → **All Tasks → Manage Private Keys**, then grant Read to the actual `IIS AppPool\<pool-name>` identity. On Agents, the service runs as `NT AUTHORITY\LocalService` by default; the Agent installer grants it read access to the Agent certificate's private key. Keep private-key ACLs narrow.


## 4. Configure and install Agents

On each Agent host, create `%ProgramData%\TeamConnect\Agent\appsettings.json` from the Agent package's `appsettings.example.json`. Fill in the machine ID, Agent certificate thumbprint or SHA-256 fingerprint, expected Coordinator certificate DNS name and issuer, the Coordinator source IP allow-list, and the listener address/port (`0.0.0.0:8467` is suitable only when host firewall/network ACLs restrict access). The installer grants the selected service identity read access to the configuration file; SYSTEM and local Administrators retain full access.

Extract the Agent package to a local directory, open an elevated PowerShell session, then run:

```powershell
.\Install-AgentService.ps1 -PublishedDirectory 'C:\Install\TeamConnectAgent'
```

The installer validates the configuration, installs/updates the Windows service (as `NT AUTHORITY\LocalService` by default; `-ServiceAccount` can select another built-in service account), creates the scoped inbound Windows Firewall rule, and prepares a restricted log directory. It also grants the selected service identity read access to the Agent certificate's private key, which must be imported into Local Computer\Personal first; if it cannot, it says so, and the permission is set in `certlm.msc` (**Manage Private Keys**). The Agent writes rotating structured logs under `%ProgramData%\TeamConnect\Agent\logs` by default (up to 10 files, 10 MB each); the location can be changed through `FileLogging:Directory`. If no TeamConnect configuration exists, the installer copies the example template and stops instead of copying legacy bearer-token credentials; configure the new certificate settings and run it again. The old EasyConnect configuration remains untouched.

On network firewalls, allow Coordinator → Agent TCP 8467. No Agent → Coordinator firewall rule is needed. The Coordinator process must be able to reach every configured Agent and the certificate revocation endpoints. Agent connection settings in `coordinator.json` are reloaded automatically; restart the Agent service after changing its local settings.

### Updating Agents

The installer also copies `Update-AgentService.ps1` into the installation directory. To update an Agent to the newest release, run it in an elevated PowerShell session on the Agent host:

```powershell
& "$env:ProgramFiles\TeamConnect\CoordinatorAgent\Update-AgentService.ps1"
```

The script downloads `TeamConnect-Agent-win-x64.zip` from the latest GitHub release and checks its SHA-256 digest. It then stops the service, replaces the binaries in the installation directory and starts the service again. If the service does not keep running, the script restores the previous version, which it keeps in `CoordinatorAgent.previous`. The configuration and logs in `%ProgramData%\TeamConnect\Agent` are not changed. To find Agents that need an update, look at the status page: each tile with a connected Agent shows its version at the bottom right, in orange when it is older than the Coordinator, and the footer counts the outdated Agents. The script does nothing when the installed version is already the newest one.

- `-Prerelease` also considers pre-releases.
- `-PackagePath 'C:\Install\TeamConnect-Agent-win-x64.zip'` installs a package you have already downloaded, for hosts without internet access.
- `-Force` reinstalls the same version.

Only the update script connects to GitHub, and only while you run it. The Agent service itself still opens no outbound connection.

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

## 6. Point the clients to the Coordinator

Install the client as described in the [user guide](https://github.com/mstrini/TeamConnect/blob/master/docs/client.md) and enter the Coordinator's HTTPS URL via the **Coordinator** button. The signed-in Windows account must belong to a group allowed by the folder's `AllowedGroupSids`.

Shared desktops can carry tags: set `"Tags": [ "build", "windows 11" ]` on the machine entry in `coordinator.json` (up to 12 per desktop).

A desktop can also have a description, shown behind an (i) icon on the tile in the client and on the dashboard. Write it as `"Description": "First line
Second line"`, or for longer texts as one entry per line: `"DescriptionLines": [ "Build server for the nightly pipeline.", "Ask the build team before rebooting." ]` (used when `Description` is empty; up to 8000 characters). The Coordinator reloads `coordinator.json` on save.

Before connecting to a shared desktop, the client asks the Coordinator, which asks the machine's Agent for its current state over the existing mutually authenticated connection (the Agent accepts only this status request; older Agents fall back to the last heartbeat after 3 seconds). The Coordinator also remembers for two minutes who has just started connecting, so two users connecting at nearly the same moment are warned about each other. Update the Coordinator and the Agents together to get live checks; the client falls back to the last known catalog status when the Coordinator is older or unreachable.

### Folder access for several AD groups

A folder can be shared with several AD security groups. List all their SIDs in `AllowedGroupSids`; membership in **any one** of them is enough:

```json
{
  "Id": "engineering",
  "Name": "Engineering lab",
  "AllowedGroupSids": [
    "S-1-5-21-1111111111-2222222222-3333333333-1201",
    "S-1-5-21-1111111111-2222222222-3333333333-1202"
  ],
  "Machines": [ ... ]
}
```

- Use group **SIDs**, not names. Look one up with PowerShell: `(Get-ADGroup "Engineering").SID.Value` (RSAT AD module) or `(New-Object System.Security.Principal.NTAccount("CONTOSO\Engineering")).Translate([System.Security.Principal.SecurityIdentifier]).Value`.
- Membership is read from the user's Windows sign-in token, so nested groups count as well. After adding someone to a group, they need to sign in again (or wait for a new Kerberos ticket) before the change takes effect.
- The same rule applies everywhere the folder is used: catalog, status page, reservation notes and the connect check.
- A desktop can also appear in several folders, each with its own groups.

### Folders with the same name

Several folders can have the same `Name` but different `Id`s and groups, for example one folder per AD group. The client and the status page show them as **one** folder (the name comparison ignores case and leading/trailing spaces) containing every desktop the user may see in any of them. Permissions are still checked per folder: reservation notes and the connect check use the folder the desktop comes from.

If the same desktop (same machine `Id`) is listed in several folders that a user can see, it is shown once, in the first of these folders in `coordinator.json`. Give such entries the same Agent settings (`AgentHost`, `AgentPort`, certificate pin); the Coordinator keeps one Agent connection per machine and rejects entries for the same machine that point to different Agents. Folder `Id`s must stay unique.
- An entry that is not a valid SID (for example a typo) is ignored and grants no access; the other groups of the folder keep working. The Coordinator logs an error naming the invalid entry once, so check the log after editing the file.
- `coordinator.json` is reloaded automatically when saved; no restart is needed.

### Status page in the browser

Opening the Coordinator's HTTPS URL in a browser (for example `https://teamconnect.example.invalid/`) redirects to `/dashboard`: an overview of the shared desktops with status, connected user, idle time, reservation notes and tags. It refreshes every 30 seconds while the page is visible, and right away when it becomes visible again. The page uses the same Windows Authentication and folder permissions as the client, so everyone sees only the folders their groups allow. Reservation notes can be added, edited and cleared there (**Add note** / **Edit note** on a tile); everything else is read-only. **Open in TeamConnect** on a tile connects with the TeamConnect client on the visitor's computer (through a `teamconnect://` link the client registers; see the [user guide](client.md#opening-a-desktop-from-the-status-page)). Each note shows who last changed it and when. Only the Coordinator's own page can change notes: requests that browsers send from other web sites are rejected, so a foreign page cannot use a visitor's automatic Windows sign-in. Browsers sign in automatically when the site is in the Local intranet zone; otherwise they ask for Windows credentials.

## Operational notes

The Coordinator's and Agents' status is held in memory and rebuilt after restarts. Agent heartbeats show status only and do not reserve a machine or prevent multiple RDP connections. Reservation messages are shared notes only. Keep deployment artifacts and real configuration files restricted to authorized administrators.

More details: [Coordinator](https://github.com/mstrini/TeamConnect/blob/master/Coordinator/README.md) · [Agent](https://github.com/mstrini/TeamConnect/blob/master/Coordinator.Agent/README.md)
