using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;

public sealed partial class CoordinatorAgentConnectionWorker(
    IConfiguration configuration,
    CoordinatorAgentHeartbeatStore heartbeatStore,
    CoordinatorAgentLinkRegistry linkRegistry,
    ILogger<CoordinatorAgentConnectionWorker> logger) : BackgroundService
{
    private const int MaximumFrameLength = 16 * 1024;
    private static readonly TimeSpan HeartbeatReadTimeout = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reloadSignal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });
        using var configurationSubscription = ChangeToken.OnChange(
            configuration.GetReloadToken,
            () => reloadSignal.Writer.TryWrite(0));
        var activeConnections = new Dictionary<string, ActiveAgentConnection>(StringComparer.OrdinalIgnoreCase);
        var hasAppliedConfiguration = false;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ApplyConfigurationAsync(activeConnections, stoppingToken);
                    hasAppliedConfiguration = true;
                }
                catch (Exception exception) when (exception is InvalidOperationException or FormatException or ArgumentException)
                {
                    if (!hasAppliedConfiguration)
                        throw;

                    logger.LogError(exception, "The reloaded coordinator agent configuration is invalid; retaining the last working agent connections.");
                }

                await reloadSignal.Reader.ReadAsync(stoppingToken);
                while (reloadSignal.Reader.TryRead(out _))
                {
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var connection in activeConnections.Values)
                connection.Cancellation.Cancel();
            await Task.WhenAll(activeConnections.Values.Select(connection => connection.Task));
            foreach (var connection in activeConnections.Values)
                connection.Cancellation.Dispose();
        }
    }

    private async Task ApplyConfigurationAsync(
        Dictionary<string, ActiveAgentConnection> activeConnections,
        CancellationToken stoppingToken)
    {
        var machines = configuration.GetSection("Catalog").Get<CoordinatorCatalogConfiguration>()?.Folders
            .SelectMany(folder => folder.Machines)
            .Where(machine => !string.IsNullOrWhiteSpace(machine.AgentCertificateSha256)
                || !string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint))
            .ToArray() ?? [];
        var clientCertificateSubject = configuration["AgentTransport:CoordinatorClientCertificateSubject"] ?? "";
        var clientCertificateIssuer = configuration["AgentTransport:CoordinatorClientCertificateIssuer"] ?? "";

        if (machines.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(clientCertificateSubject) || string.IsNullOrWhiteSpace(clientCertificateIssuer))
                throw new InvalidOperationException("AgentTransport:CoordinatorClientCertificateSubject and AgentTransport:CoordinatorClientCertificateIssuer must be configured when agents are enabled.");
            ValidateMachines(machines);
            // A machine may be listed in several folders (e.g. one per AD group); it needs only one connection.
            machines = machines.DistinctBy(machine => machine.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            using var selectedCertificate = LoadClientCertificate(clientCertificateSubject, clientCertificateIssuer);
            logger.LogInformation(
                "Coordinator client certificate {CertificateSubject} issued by {CertificateIssuer}, valid until {NotAfter}, SHA-256 {Fingerprint} is available.",
                selectedCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false),
                selectedCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true),
                selectedCertificate.NotAfter,
                selectedCertificate.GetCertHashString(HashAlgorithmName.SHA256));
        }

        var desiredConnections = machines.ToDictionary(
            machine => machine.Id,
            machine => new AgentConnectionSettings(machine, clientCertificateSubject, clientCertificateIssuer),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (machineId, connection) in activeConnections.ToArray())
        {
            if (desiredConnections.TryGetValue(machineId, out var desired)
                && connection.Settings.Matches(desired))
                continue;

            logger.LogInformation("Stopping coordinator connection for removed or changed agent {MachineId}.", machineId);
            activeConnections.Remove(machineId);
            connection.Cancellation.Cancel();
            await connection.Task;
            connection.Cancellation.Dispose();
            heartbeatStore.Remove(machineId);
        }

        foreach (var (machineId, settings) in desiredConnections)
        {
            if (activeConnections.ContainsKey(machineId))
                continue;

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var task = RunAgentConnectionSafelyAsync(settings, cancellation.Token);
            activeConnections.Add(machineId, new ActiveAgentConnection(settings, cancellation, task));
            logger.LogInformation("Started coordinator connection for agent {MachineId} at {AgentHost}:{AgentPort}.",
                machineId, settings.AgentHost, settings.Machine.AgentPort);
        }

        if (desiredConnections.Count == 0)
            logger.LogInformation("No machines have an agent certificate configured; agent connections are disabled.");
        else
            logger.LogInformation("Applied coordinator agent configuration for {AgentCount} agents.", desiredConnections.Count);
    }

    private async Task RunAgentConnectionSafelyAsync(AgentConnectionSettings settings, CancellationToken stoppingToken)
    {
        try
        {
            await RunAgentConnectionAsync(settings.Machine, settings.ClientCertificateSubject, settings.ClientCertificateIssuer, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Agent connection worker stopped unexpectedly for machine {MachineId}.", settings.Machine.Id);
        }
    }

    private async Task RunAgentConnectionAsync(
        CoordinatorMachineConfiguration machine,
        string clientCertificateSubject,
        string clientCertificateIssuer,
        CancellationToken stoppingToken)
    {
        var agentHost = string.IsNullOrWhiteSpace(machine.AgentHost) ? machine.Host : machine.AgentHost;
        if (string.IsNullOrWhiteSpace(agentHost) || machine.AgentPort is < 1 or > 65535)
            throw new InvalidOperationException($"AgentHost or AgentPort is invalid for machine '{machine.Id}'.");

        var retryDelay = TimeSpan.FromSeconds(5);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var clientCertificate = LoadClientCertificate(clientCertificateSubject, clientCertificateIssuer);
                using var client = new TcpClient();
                using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await client.ConnectAsync(agentHost, machine.AgentPort, connectTimeout.Token);
                }
                client.NoDelay = true;

                await using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
                    (_, certificate, chain, errors) => ValidateAgentCertificate(certificate, chain, errors, machine, agentHost));
                using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = agentHost,
                    ClientCertificates = new X509CertificateCollection { clientCertificate },
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.Online
                }, handshakeTimeout.Token);

                logger.LogInformation("Mutually authenticated connection established to agent {MachineId} at {AgentHost}:{AgentPort} using Coordinator certificate SHA-256 {CoordinatorCertificateFingerprint}.",
                    machine.Id, agentHost, machine.AgentPort, clientCertificate.GetCertHashString(HashAlgorithmName.SHA256));
                retryDelay = TimeSpan.FromSeconds(5);
                await ReceiveHeartbeatsAsync(tls, machine, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or AuthenticationException or SocketException or OperationCanceledException)
            {
                logger.LogWarning(exception, "Connection to agent {MachineId} at {AgentHost}:{AgentPort} failed; retrying in {RetryDelay}.",
                    machine.Id, agentHost, machine.AgentPort, retryDelay);
            }

            await Task.Delay(retryDelay, stoppingToken);
            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 60));
        }
    }

    private async Task ReceiveHeartbeatsAsync(Stream stream, CoordinatorMachineConfiguration machine, CancellationToken stoppingToken)
    {
        var link = new CoordinatorAgentLink(stream);
        linkRegistry.Register(machine.Id, link);
        try
        {
            await ReceiveHeartbeatsAsync(stream, machine, link, stoppingToken);
        }
        finally
        {
            linkRegistry.Unregister(machine.Id, link);
        }
    }

    private async Task ReceiveHeartbeatsAsync(Stream stream, CoordinatorMachineConfiguration machine, CoordinatorAgentLink link, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(HeartbeatReadTimeout);
            var header = new byte[sizeof(int)];
            await stream.ReadExactlyAsync(header, timeout.Token);
            var length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is < 1 or > MaximumFrameLength)
                throw new InvalidDataException($"Agent '{machine.Id}' sent an invalid heartbeat frame length.");

            var payload = new byte[length];
            await stream.ReadExactlyAsync(payload, timeout.Token);
            CoordinatorAgentHeartbeat? heartbeat;
            try
            {
                heartbeat = JsonSerializer.Deserialize<CoordinatorAgentHeartbeat>(payload);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"Agent '{machine.Id}' sent malformed heartbeat JSON.", exception);
            }
            if (heartbeat is null || !string.Equals(heartbeat.MachineId, machine.Id, StringComparison.OrdinalIgnoreCase)
                || !IsValidHeartbeat(heartbeat))
                throw new InvalidDataException($"Agent '{machine.Id}' sent an invalid or mismatched heartbeat.");

            // Only informative: an unexpected value is dropped rather than rejecting the heartbeat.
            if (heartbeat.AgentVersion is { } version && !AgentVersionPattern().IsMatch(version))
                heartbeat.AgentVersion = null;
            heartbeatStore.Update(heartbeat, DateTimeOffset.UtcNow);
            link.OnHeartbeat(heartbeat);
            logger.LogDebug("Heartbeat received from agent {MachineId}; status {Status}.", machine.Id, heartbeat.Status);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\d{1,9}(\.\d{1,9}){1,3}(-[0-9A-Za-z.]{1,40})?$")]
    private static partial System.Text.RegularExpressions.Regex AgentVersionPattern();

    private static bool IsValidHeartbeat(CoordinatorAgentHeartbeat heartbeat)
    {
        if (string.IsNullOrWhiteSpace(heartbeat.MachineId) || heartbeat.MachineId.Length > 100
            || heartbeat.Status is not ("Free" or "InUse" or "Unknown")
            || heartbeat.ConnectedUser is null || heartbeat.ConnectedUser.Length > 256
            || heartbeat.ClientName is null || heartbeat.ClientName.Length > 256
            || heartbeat.IdleSeconds is < 0 or > 31_536_000
            || heartbeat.LastConnectedAt is { } lastConnectedAt
                && (lastConnectedAt > DateTimeOffset.UtcNow.AddMinutes(5) || lastConnectedAt < DateTimeOffset.UtcNow.AddYears(-1))
            || heartbeat.MaxSessions is < 1 or > 100_000
            || heartbeat.Sessions is { Count: > MaximumReportedSessions }
            || heartbeat.Sessions?.Any(session => !IsValidSession(session)) == true)
            return false;

        if (heartbeat.Status == "Free")
            return string.IsNullOrEmpty(heartbeat.ConnectedUser)
                && string.IsNullOrEmpty(heartbeat.ClientName)
                && heartbeat.ConnectedSince is null
                && heartbeat.LastConnectedAt is null
                && heartbeat.IdleSeconds is null;

        if (heartbeat.Status == "Unknown")
            return true;

        return heartbeat.ConnectedSince is { } connectedSince
            && connectedSince <= DateTimeOffset.UtcNow.AddMinutes(5)
            && connectedSince >= DateTimeOffset.UtcNow.AddYears(-1);
    }

    private const int MaximumReportedSessions = 20;

    private static bool IsValidSession(CoordinatorSessionEntry? session) =>
        session is not null
        && !string.IsNullOrWhiteSpace(session.User) && session.User.Length <= 256
        && session.ClientName is not null && session.ClientName.Length <= 256
        && session.Kind is "Rdp" or "Console"
        && session.State is "Active" or "Disconnected"
        && session.IdleSeconds is null or (>= 0 and <= 31_536_000)
        && IsPlausibleTime(session.LoggedOnAt)
        && IsPlausibleTime(session.LastConnectedAt);

    private static bool IsPlausibleTime(DateTimeOffset? value) =>
        value is not { } time || (time <= DateTimeOffset.UtcNow.AddMinutes(5) && time >= DateTimeOffset.UtcNow.AddYears(-1));

    private static void ValidateMachines(IEnumerable<CoordinatorMachineConfiguration> machines)
    {
        // The same machine ID may appear in several folders, but every entry must describe the same Agent.
        var agents = new Dictionary<string, (string Host, int Port, string Fingerprint)>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in machines)
        {
            var agentHost = string.IsNullOrWhiteSpace(machine.AgentHost) ? machine.Host : machine.AgentHost;
            var fingerprint = NormalizeFingerprint(string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint)
                ? machine.AgentCertificateSha256
                : machine.AgentCertificateThumbprint);
            if (string.IsNullOrWhiteSpace(machine.Id) || machine.Id.Length > 100
                || string.IsNullOrWhiteSpace(agentHost) || machine.AgentPort is < 1 or > 65535
                || fingerprint.Length is not (40 or 64))
                throw new InvalidOperationException($"Agent connection configuration is invalid for machine '{machine.Id}'.");
            (string Host, int Port, string Fingerprint) agent = (agentHost.Trim(), machine.AgentPort, fingerprint);
            if (agents.TryGetValue(machine.Id, out var existing)
                && !(string.Equals(existing.Host, agent.Host, StringComparison.OrdinalIgnoreCase)
                    && existing.Port == agent.Port
                    && string.Equals(existing.Fingerprint, agent.Fingerprint, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Machine '{machine.Id}' is listed more than once with different Agent connection settings.");
            agents[machine.Id] = agent;
        }
    }

    private static X509Certificate2 LoadClientCertificate(string expectedSubject, string expectedIssuer)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var now = DateTime.UtcNow;
        var candidates = store.Certificates.Cast<X509Certificate2>()
            .Where(certificate => certificate.HasPrivateKey
                && now >= certificate.NotBefore.ToUniversalTime()
                && now <= certificate.NotAfter.ToUniversalTime()
                && string.Equals(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), expectedSubject, StringComparison.OrdinalIgnoreCase)
                && string.Equals(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true), expectedIssuer, StringComparison.OrdinalIgnoreCase)
                && HasEnhancedKeyUsage(certificate, "1.3.6.1.5.5.7.3.2"))
            .OrderByDescending(certificate => certificate.NotBefore)
            .ThenByDescending(certificate => certificate.NotAfter)
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException($"No current coordinator client certificate with private key, subject '{expectedSubject}', issuer '{expectedIssuer}', and Client Authentication EKU was found in Local Computer\\Personal.");

        return candidates[0];
    }

    private static bool HasEnhancedKeyUsage(X509Certificate2 certificate, string requiredOid) =>
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(extension => extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>())
            .Any(oid => oid.Value == requiredOid);

    private bool ValidateAgentCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        CoordinatorMachineConfiguration machine,
        string agentHost)
    {
        var presentedFingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256) ?? "(none)";
        var configuredFingerprint = string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint)
            ? machine.AgentCertificateSha256
            : machine.AgentCertificateThumbprint;
        var expectedFingerprint = NormalizeFingerprint(configuredFingerprint);
        var actualFingerprint = certificate is null
            ? "(none)"
            : expectedFingerprint.Length == 40
                ? certificate.GetCertHashString(HashAlgorithmName.SHA1)
                : presentedFingerprint;
        var fingerprintMatches = certificate is not null
            && string.Equals(NormalizeFingerprint(actualFingerprint), expectedFingerprint, StringComparison.OrdinalIgnoreCase);
        if (certificate is null || errors != SslPolicyErrors.None || !fingerprintMatches)
        {
            var chainStatuses = chain is null
                ? "unavailable"
                : string.Join(", ", chain.ChainStatus.Select(status => status.Status).Distinct());
            if (string.IsNullOrEmpty(chainStatuses))
                chainStatuses = "none";

            logger.LogWarning(
                "Rejected TLS certificate from agent {MachineId} at {AgentHost}:{AgentPort}. Subject {CertificateSubject}; policy errors {PolicyErrors}; chain statuses {ChainStatuses}; presented SHA-256 {PresentedFingerprint}; configured pin {ExpectedFingerprint}; pin matches: {FingerprintMatches}.",
                machine.Id,
                agentHost,
                machine.AgentPort,
                certificate?.Subject ?? "(none)",
                errors,
                chainStatuses,
                presentedFingerprint,
                expectedFingerprint,
                fingerprintMatches);
            return false;
        }

        return true;
    }

    private static string NormalizeFingerprint(string? fingerprint) =>
        new((fingerprint ?? "").Where(Uri.IsHexDigit).ToArray());

    private sealed record AgentConnectionSettings(
        CoordinatorMachineConfiguration Machine,
        string ClientCertificateSubject,
        string ClientCertificateIssuer)
    {
        public string AgentHost => string.IsNullOrWhiteSpace(Machine.AgentHost) ? Machine.Host : Machine.AgentHost;

        public bool Matches(AgentConnectionSettings other) =>
            string.Equals(Machine.Id, other.Machine.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(AgentHost, other.AgentHost, StringComparison.OrdinalIgnoreCase)
            && Machine.AgentPort == other.Machine.AgentPort
            && string.Equals(Machine.AgentCertificateSha256, other.Machine.AgentCertificateSha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Machine.AgentCertificateThumbprint, other.Machine.AgentCertificateThumbprint, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ClientCertificateSubject, other.ClientCertificateSubject, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ClientCertificateIssuer, other.ClientCertificateIssuer, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ActiveAgentConnection(
        AgentConnectionSettings Settings,
        CancellationTokenSource Cancellation,
        Task Task);
}
