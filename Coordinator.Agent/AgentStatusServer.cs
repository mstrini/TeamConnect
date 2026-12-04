using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Options;

public sealed class AgentStatusServer(
    RdpSessionCollector sessionCollector,
    IOptions<AgentOptions> options,
    ILogger<AgentStatusServer> logger)
{
    private const int MaximumFrameLength = 16 * 1024;
    private readonly AgentOptions _options = Validate(options.Value);
    private readonly X509Certificate2 _serverCertificate = LoadCertificate(
        string.IsNullOrWhiteSpace(options.Value.AgentCertificateThumbprint)
            ? options.Value.AgentCertificateSha256
            : options.Value.AgentCertificateThumbprint,
        "server");
    private readonly string _coordinatorCertificateDnsName = options.Value.CoordinatorCertificateDnsName;
    private readonly string _coordinatorCertificateIssuer = options.Value.CoordinatorCertificateIssuer;
    private readonly HashSet<IPAddress> _allowedCoordinatorAddresses = ParseAllowedAddresses(options.Value.AllowedCoordinatorAddresses);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var address = IPAddress.Parse(_options.ListenAddress);
        var listener = new TcpListener(address, _options.ListenPort);
        listener.Start(20);
        logger.LogInformation("Agent status listener started on {Address}:{Port}.", address, _options.ListenPort);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                client.NoDelay = true;
                if (client.Client.RemoteEndPoint is not IPEndPoint remoteEndPoint
                    || !_allowedCoordinatorAddresses.Contains(NormalizeAddress(remoteEndPoint.Address)))
                {
                    logger.LogWarning("Rejected coordinator connection from {RemoteEndPoint}: address is not allow-listed.", client.Client.RemoteEndPoint);
                    continue;
                }

                await ServeCoordinatorAsync(client, remoteEndPoint, cancellationToken);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task ServeCoordinatorAsync(TcpClient client, IPEndPoint remoteEndPoint, CancellationToken cancellationToken)
    {
        await using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _serverCertificate,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    ValidateCoordinatorCertificate(certificate, chain, errors, remoteEndPoint)
            }, handshakeTimeout.Token);

            logger.LogInformation("Mutually authenticated coordinator connection established from {RemoteEndPoint}.", remoteEndPoint);
            while (!cancellationToken.IsCancellationRequested)
            {
                var status = sessionCollector.GetStatus();
                var heartbeat = new CoordinatorAgentHeartbeat
                {
                    MachineId = _options.MachineId,
                    Status = status.Status,
                    ConnectedUser = status.ConnectedUser,
                    ClientName = status.ClientName,
                    ConnectedSince = status.ConnectedSince,
                    IdleSeconds = status.IdleSeconds
                };
                await WriteFrameAsync(tls, heartbeat, cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(_options.HeartbeatIntervalSeconds), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException exception)
        {
            logger.LogWarning(exception, "Coordinator TLS handshake from {RemoteEndPoint} timed out.", remoteEndPoint);
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException or SocketException)
        {
            logger.LogWarning(exception, "Coordinator connection from {RemoteEndPoint} ended.", remoteEndPoint);
        }
    }

    private static async Task WriteFrameAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length is 0 or > MaximumFrameLength)
            throw new InvalidDataException("Agent status frame has an invalid length.");

        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static AgentOptions Validate(AgentOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.MachineId) || options.MachineId.Length > 100)
            throw new InvalidOperationException("Agent MachineId is missing or invalid.");
        if (!IPAddress.TryParse(options.ListenAddress, out _))
            throw new InvalidOperationException("Agent ListenAddress must be an IP address.");
        if (options.ListenPort is < 1 or > 65535)
            throw new InvalidOperationException("Agent ListenPort must be between 1 and 65535.");
        if (options.HeartbeatIntervalSeconds is < 10 or > 300)
            throw new InvalidOperationException("HeartbeatIntervalSeconds must be between 10 and 300 seconds.");
        var agentCertificatePin = string.IsNullOrWhiteSpace(options.AgentCertificateThumbprint)
            ? NormalizeFingerprint(options.AgentCertificateSha256)
            : NormalizeFingerprint(options.AgentCertificateThumbprint);
        if (agentCertificatePin.Length is not (40 or 64))
            throw new InvalidOperationException("Configure the Agent certificate's 40-character Windows thumbprint or 64-character SHA-256 fingerprint.");
        if (string.IsNullOrWhiteSpace(options.CoordinatorCertificateDnsName)
            || Uri.CheckHostName(options.CoordinatorCertificateDnsName) != UriHostNameType.Dns
            || string.IsNullOrWhiteSpace(options.CoordinatorCertificateIssuer))
            throw new InvalidOperationException("Configure the Coordinator client certificate DNS name and issuer.");
        if (options.AllowedCoordinatorAddresses.Count == 0)
            throw new InvalidOperationException("At least one AllowedCoordinatorAddresses IP address must be configured.");
        return options;
    }

    private static HashSet<IPAddress> ParseAllowedAddresses(IEnumerable<string> addresses)
    {
        var parsed = new HashSet<IPAddress>();
        foreach (var address in addresses)
        {
            if (!IPAddress.TryParse(address, out var ipAddress))
                throw new InvalidOperationException($"Allowed coordinator address '{address}' is not a valid IP address.");
            parsed.Add(NormalizeAddress(ipAddress));
        }
        return parsed;
    }

    private static IPAddress NormalizeAddress(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static X509Certificate2 LoadCertificate(string thumbprint, string usage)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var normalizedFingerprint = NormalizeFingerprint(thumbprint);
        var certificate = store.Certificates
            .Cast<X509Certificate2>()
            .FirstOrDefault(candidate => string.Equals(
                GetCertificateFingerprint(candidate, normalizedFingerprint.Length),
                normalizedFingerprint,
                StringComparison.OrdinalIgnoreCase));

        if (certificate is null || !certificate.HasPrivateKey
            || DateTime.UtcNow < certificate.NotBefore.ToUniversalTime()
            || DateTime.UtcNow > certificate.NotAfter.ToUniversalTime())
            throw new InvalidOperationException($"A valid certificate with a private key and configured fingerprint '{normalizedFingerprint}' was not found in Local Computer\\Personal for {usage} use.");
        EnsureEnhancedKeyUsage(certificate, usage);
        return certificate;
    }

    private static void EnsureEnhancedKeyUsage(X509Certificate2 certificate, string usage)
    {
        var requiredOid = usage == "server" ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2";
        var hasRequiredUsage = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(extension => extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>())
            .Any(oid => oid.Value == requiredOid);
        if (!hasRequiredUsage)
            throw new InvalidOperationException($"The configured {usage} certificate is missing the required EKU {requiredOid}.");
    }

    private bool ValidateCoordinatorCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        IPEndPoint remoteEndPoint)
    {
        using var presentedCertificate = certificate is null
            ? null
            : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var presentedFingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256) ?? "(none)";
        var expectedSubject = NormalizeDnsName(_coordinatorCertificateDnsName);
        var actualSubject = presentedCertificate?.GetNameInfo(X509NameType.SimpleName, forIssuer: false) ?? "(none)";
        var actualIssuer = presentedCertificate?.GetNameInfo(X509NameType.SimpleName, forIssuer: true) ?? "(none)";
        var subjectMatches = string.Equals(NormalizeDnsName(actualSubject), expectedSubject, StringComparison.OrdinalIgnoreCase);
        var issuerMatches = string.Equals(actualIssuer, _coordinatorCertificateIssuer, StringComparison.OrdinalIgnoreCase);
        var sanMatches = presentedCertificate is not null && HasDnsSubjectAlternativeName(presentedCertificate, expectedSubject);
        var hasClientAuthenticationUsage = presentedCertificate is not null && HasEnhancedKeyUsage(presentedCertificate, "1.3.6.1.5.5.7.3.2");
        if (certificate is null || errors != SslPolicyErrors.None || !subjectMatches || !issuerMatches || !sanMatches || !hasClientAuthenticationUsage)
        {
            var chainStatuses = chain is null
                ? "unavailable"
                : string.Join(", ", chain.ChainStatus.Select(status => status.Status).Distinct());
            if (string.IsNullOrEmpty(chainStatuses))
                chainStatuses = "none";

            logger.LogWarning(
                "Rejected TLS certificate from coordinator at {RemoteEndPoint}. Subject {CertificateSubject}; issuer {CertificateIssuer}; policy errors {PolicyErrors}; chain statuses {ChainStatuses}; presented SHA-256 {PresentedFingerprint}; expected DNS name {ExpectedDnsName}; SAN matches: {SanMatches}; subject matches: {SubjectMatches}; expected issuer {ExpectedIssuer}; issuer matches: {IssuerMatches}; Client Authentication EKU: {HasClientAuthenticationUsage}.",
                remoteEndPoint,
                certificate?.Subject ?? "(none)",
                certificate?.Issuer ?? "(none)",
                errors,
                chainStatuses,
                presentedFingerprint,
                _coordinatorCertificateDnsName,
                sanMatches,
                subjectMatches,
                _coordinatorCertificateIssuer,
                issuerMatches,
                hasClientAuthenticationUsage);
            return false;
        }

        return true;
    }

    private static string GetCertificateFingerprint(X509Certificate2 certificate, int fingerprintLength) =>
        fingerprintLength == 40
            ? certificate.Thumbprint
            : certificate.GetCertHashString(HashAlgorithmName.SHA256);

    private static bool HasEnhancedKeyUsage(X509Certificate2 certificate, string requiredOid) =>
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(extension => extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>())
            .Any(oid => oid.Value == requiredOid);

    private static bool HasDnsSubjectAlternativeName(X509Certificate2 certificate, string expectedDnsName) =>
        certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(extension => extension.EnumerateDnsNames())
            .Any(dnsName => string.Equals(NormalizeDnsName(dnsName), expectedDnsName, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeDnsName(string dnsName) => dnsName.TrimEnd('.');

    private static string NormalizeFingerprint(string? fingerprint) =>
        new((fingerprint ?? "").Where(Uri.IsHexDigit).ToArray());
}

public sealed class CoordinatorAgentHeartbeat
{
    public string MachineId { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public long? IdleSeconds { get; set; }
}
