using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

public sealed class CoordinatorAgentConnectionWorker(
    IConfiguration configuration,
    CoordinatorAgentHeartbeatStore heartbeatStore,
    ILogger<CoordinatorAgentConnectionWorker> logger) : BackgroundService
{
    private const int MaximumFrameLength = 16 * 1024;
    private static readonly TimeSpan HeartbeatReadTimeout = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var machines = configuration.GetSection("Catalog").Get<CoordinatorCatalogConfiguration>()?.Folders
            .SelectMany(folder => folder.Machines)
            .Where(machine => !string.IsNullOrWhiteSpace(machine.AgentCertificateSha256)
                || !string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint))
            .ToArray() ?? [];
        if (machines.Length == 0)
        {
            logger.LogInformation("No machines have an agent certificate configured; agent connections are disabled.");
            return;
        }

        var clientCertificateSubject = configuration["AgentTransport:CoordinatorClientCertificateSubject"] ?? "";
        var clientCertificateIssuer = configuration["AgentTransport:CoordinatorClientCertificateIssuer"] ?? "";
        if (string.IsNullOrWhiteSpace(clientCertificateSubject) || string.IsNullOrWhiteSpace(clientCertificateIssuer))
            throw new InvalidOperationException("AgentTransport:CoordinatorClientCertificateSubject and AgentTransport:CoordinatorClientCertificateIssuer must be configured when agents are enabled.");
        ValidateMachines(machines);

        using (var selectedCertificate = LoadClientCertificate(clientCertificateSubject, clientCertificateIssuer))
        {
            logger.LogInformation(
                "Selected Coordinator client certificate {CertificateSubject} issued by {CertificateIssuer}, valid until {NotAfter}, SHA-256 {Fingerprint}.",
                selectedCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false),
                selectedCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true),
                selectedCertificate.NotAfter,
                selectedCertificate.GetCertHashString(HashAlgorithmName.SHA256));
        }
        logger.LogInformation("Starting coordinator-initiated connections to {AgentCount} configured agents.", machines.Length);
        await Task.WhenAll(machines.Select(machine => RunAgentConnectionAsync(
            machine, clientCertificateSubject, clientCertificateIssuer, stoppingToken)));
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
            catch (Exception exception) when (exception is IOException or AuthenticationException or SocketException or OperationCanceledException)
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

            heartbeatStore.Update(heartbeat, DateTimeOffset.UtcNow);
            logger.LogDebug("Heartbeat received from agent {MachineId}; status {Status}.", machine.Id, heartbeat.Status);
        }
    }

    private static bool IsValidHeartbeat(CoordinatorAgentHeartbeat heartbeat)
    {
        if (string.IsNullOrWhiteSpace(heartbeat.MachineId) || heartbeat.MachineId.Length > 100
            || heartbeat.Status is not ("Free" or "InUse" or "Unknown")
            || heartbeat.ConnectedUser is null || heartbeat.ConnectedUser.Length > 256
            || heartbeat.ClientName is null || heartbeat.ClientName.Length > 256
            || heartbeat.IdleSeconds is < 0 or > 31_536_000)
            return false;

        if (heartbeat.Status == "Free")
            return string.IsNullOrEmpty(heartbeat.ConnectedUser)
                && string.IsNullOrEmpty(heartbeat.ClientName)
                && heartbeat.ConnectedSince is null
                && heartbeat.IdleSeconds is null;

        if (heartbeat.Status == "Unknown")
            return true;

        return heartbeat.ConnectedSince is { } connectedSince
            && connectedSince <= DateTimeOffset.UtcNow.AddMinutes(5)
            && connectedSince >= DateTimeOffset.UtcNow.AddYears(-1);
    }

    private static void ValidateMachines(IEnumerable<CoordinatorMachineConfiguration> machines)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in machines)
        {
            var agentHost = string.IsNullOrWhiteSpace(machine.AgentHost) ? machine.Host : machine.AgentHost;
            var fingerprint = NormalizeFingerprint(string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint)
                ? machine.AgentCertificateSha256
                : machine.AgentCertificateThumbprint);
            if (string.IsNullOrWhiteSpace(machine.Id) || machine.Id.Length > 100 || !ids.Add(machine.Id)
                || string.IsNullOrWhiteSpace(agentHost) || machine.AgentPort is < 1 or > 65535
                || fingerprint.Length is not (40 or 64))
                throw new InvalidOperationException($"Agent connection configuration is invalid or duplicated for machine '{machine.Id}'.");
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
}
