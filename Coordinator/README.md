# EasyConnect Coordinator API (initial catalog slice)

The API serves coordinator-managed folders and machines to the current Windows user. It must be hosted behind IIS with Windows Authentication enabled and Anonymous Authentication disabled. The API filters each folder by its configured AD group SID before returning any machine names or connection details. Empty `AllowedGroupSids` lists deny access.

## Configure

1. Publish `EasyConnect.Coordinator.Api.csproj` to a Windows Server with IIS and the ASP.NET Core Hosting Bundle installed.
2. Copy `coordinator.example.json` beside the published API as `coordinator.json`.
3. Replace the example SID and host with real values. Use the AD security-group SID (not a display name); one matching group grants access to that folder.
4. Configure an HTTPS binding. IIS Windows Authentication remains required for catalog access; only `/api/v1/agent/heartbeat` allows anonymous IIS transport because that endpoint validates its own per-machine bearer token.
5. In EasyConnect, choose **Coordinator** and enter the HTTPS site root. The client uses the signed-in Windows credentials and refreshes the catalog every 30 seconds.
6. For each host, provision a unique agent token as described in `../Coordinator.Agent/README.md`. Store only its SHA-256 hash in that machine's `AgentTokenSha256` field; a configured agent machine is shown Offline until a recent heartbeat arrives.

The catalog endpoint is `GET /api/v1/catalog`; `/health` is anonymous and contains no machine data. No passwords are stored in the catalog. Keep the API reachable only from the intended corporate network/VPN.

## Current limitations

The Windows service in `../Coordinator.Agent` reports active/disconnected logged-on session state, user, client name, logon time, and idle time. Heartbeats are held in memory; after 90 seconds without one the machine is shown Offline. The API does not yet create reservations or prevent simultaneous RDP connections; shared visibility must not be treated as an exclusive lease. The app still connects directly to the configured RDP host after the user selects a shared tile.
