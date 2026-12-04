# TeamConnect Coordinator API

The API serves coordinator-managed folders and machines to the current Windows user. It must be hosted behind IIS with Windows Authentication enabled and Anonymous Authentication disabled. The API filters each folder by its configured AD group SID before returning any machine names or connection details. Empty `AllowedGroupSids` lists deny access.

## Configure

1. Extract the self-contained `TeamConnect-Coordinator-win-x64.zip` package to a Windows Server with IIS and the ASP.NET Core Hosting Bundle installed. The bundle supplies IIS's ASP.NET Core Module (ANCM); TeamConnect's bundled `TeamConnect.Coordinator.Api.exe` includes its .NET runtime, so no separate runtime installation is needed for this API. Use the `win-x64` package on a 64-bit Windows server.
2. Copy `coordinator.example.json` beside `TeamConnect.Coordinator.Api.exe` as `coordinator.json`. IIS launches the bundled EXE through the included `web.config`; keep `processPath` pointing at the EXE rather than `dotnet` and a DLL.
3. Replace the example SID and host with real values. Use the AD security-group SID (not a display name); one matching group grants access to that folder.
4. Configure an HTTPS binding for catalog access. The API requires Windows Authentication; `/health` is the only anonymous HTTP endpoint.
5. In TeamConnect, choose **Coordinator** and enter the HTTPS site root. The client uses the signed-in Windows credentials and refreshes the catalog every 30 seconds.
6. Configure `AgentTransport:CoordinatorClientCertificateSubject` and `AgentTransport:CoordinatorClientCertificateIssuer` in `coordinator.json` to match the subject and issuer of your Coordinator client certificate. The API selects the newest currently valid certificate in `Local Computer\Personal` matching both values, with a private key and Client Authentication EKU. Grant the IIS application-pool identity read access to that key and ensure CA revocation checks succeed.
7. For each Agent, set `AgentHost` to its FQDN and `AgentPort` to `8467`. Pin its certificate using `AgentCertificateThumbprint` with the 40-character Windows thumbprint supplied by your PKI administrator, or use `AgentCertificateSha256` with a 64-character SHA-256 fingerprint. The Agent certificate SAN must match `AgentHost`; chain and online revocation validation remain enabled. Remove the old `AgentTokenSha256` setting.
8. Create the `logs` directory beside the API executable and grant the IIS application-pool identity Modify permission. Alternatively, set `FileLogging:Directory` in `coordinator.json` to a dedicated directory and grant permission there. The API writes HTTP request summaries and application events to `teamconnect-<date>.log`, rolling at 10 MB and retaining at most 10 files; it also stores shared reservation messages in `reservations.json` in this directory. Protect this directory as operational data.
9. Allow outbound TCP from the coordinator to each configured agent on port 8467. Do not configure a client-to-agent or agent-to-coordinator internet path.

## Agent transport security

The coordinator initiates a persistent TCP connection to each agent. TLS 1.2/1.3 mutual authentication is required: the coordinator presents its Client Authentication certificate selected by subject, issuer, validity, and private-key availability; each Agent requires the coordinator certificate chain, online revocation, Client Authentication EKU, configured subject/SAN DNS name, and issuer to match. The coordinator validates each Agent's server certificate chain, DNS name, validity, online revocation, and configured leaf thumbprint. Only bounded, length-prefixed status-heartbeat frames are accepted.
There is no remote command channel. Install the agent certificate in `Local Computer\Personal` on each agent host and the trusted issuing CA chain on both sides. Keep certificate private keys accessible only to the service identities and administrators.

The catalog endpoint is `GET /api/v1/catalog`; `/health` is anonymous and contains no machine data. Authorized folder users can update a shared machine's reservation message with `PUT /api/v1/folders/{folderId}/machines/{machineId}/reservation`; access is checked against that folder's `AllowedGroupSids`, and messages are limited to 1000 characters. An empty message clears it. These messages are shared notes only and do not reserve the machine or prevent simultaneous RDP connections. No passwords are stored in the catalog. Keep the API reachable only from the intended corporate network/VPN.

## Current limitations

The Windows service in `../Coordinator.Agent` reports active/disconnected logged-on session state, user, client name, logon time, and idle time. Agents stream status every 20 seconds over the authenticated connection; after 90 seconds without a heartbeat the machine is shown Offline. Connections and heartbeat state are held in memory and reconnect after coordinator or agent restarts. Reservation messages are shared notes only; they do not create an exclusive lease or prevent simultaneous RDP connections. The app still connects directly to the configured RDP host after the user selects a shared tile.
