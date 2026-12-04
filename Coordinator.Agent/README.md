# TeamConnect Coordinator Agent

The agent is a Windows service that periodically reports RDP session state to the Coordinator over HTTPS. It only sends status metadata; it has no remote-control, command-execution, or inbound-listener functionality.

## Provision each host

1. Add that host to a Coordinator folder and copy its machine `Id`.
2. Generate a unique token on a secure admin workstation: `$token = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48)); $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($token)))`. Keep the token in a secure password manager until installation completes.
3. Set `AgentTokenSha256` on that machine in the Coordinator's `coordinator.json` to `$hash`. Keep the token itself out of the coordinator configuration and source control.
4. On the host, publish the service for Windows, create `%ProgramData%\TeamConnect\Agent\appsettings.json` from `appsettings.example.json`, and set the coordinator URL, machine ID, and generated token.
5. Restrict the config file ACL to `SYSTEM` and local Administrators. Install the published executable as a Windows service running as `LocalSystem`, or use the provided deployment script. When upgrading an earlier EasyConnect agent, the installer migrates its existing service and protected configuration. The agent needs access to WTS session information and outbound HTTPS only.
6. Configure the coordinator site for HTTPS before connecting real hosts. The bearer-token endpoint is anonymous at IIS but validates a unique token per configured machine; catalog access continues to require Windows Authentication.
7. Ensure every agent host trusts the coordinator certificate chain in the **Local Computer** trusted root store and that `CoordinatorUrl` uses a DNS name present in the certificate. Never disable certificate validation. A self-signed `localhost` certificate is suitable only when the agent and coordinator run on the same computer; remote hosts need a certificate for the coordinator's reachable DNS name, preferably issued by the organization's CA.

The API retains heartbeats in memory. Agents report every 20 seconds; after 90 seconds without a valid heartbeat a configured machine is shown Offline. On API restart machines remain Offline until they report again. Active or disconnected RDP sessions are reported as InUse. A physical console session is reported as InUse only when a user is logged in and Windows explicitly reports the session unlocked; a locked console is not counted, and an unavailable lock-state signal is reported as Unknown. Session idle time is derived from Windows Terminal Services data when available.

For local HTTP development, use only a loopback URL. Do not expose the HTTP development endpoint or commit per-host configuration/tokens.
