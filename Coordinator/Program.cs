using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Server.IISIntegration;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
// Production (IIS) requires coordinator.json. For local testing (F5 / dotnet run, environment Development)
// coordinator.Development.json is used instead, so a real coordinator.json next to the sources is not mixed in.
var isLocalDevelopment = builder.Environment.IsDevelopment();
var useDevelopmentCatalog = isLocalDevelopment
    && File.Exists(Path.Combine(builder.Environment.ContentRootPath, "coordinator.Development.json"));
builder.Configuration.AddJsonFile(useDevelopmentCatalog ? "coordinator.Development.json" : "coordinator.json", optional: false, reloadOnChange: true);
builder.Host.UseSerilog((context, _, loggerConfiguration) =>
{
    var configuredDirectory = context.Configuration["FileLogging:Directory"] ?? "logs";
    var logDirectory = Path.GetFullPath(configuredDirectory, AppContext.BaseDirectory);
    Directory.CreateDirectory(logDirectory);

    loggerConfiguration
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(logDirectory, "teamconnect-.log"),
            rollingInterval: RollingInterval.Day,
            fileSizeLimitBytes: 10 * 1024 * 1024,
            rollOnFileSizeLimit: true,
            retainedFileCountLimit: 10);
});
// IIS performs Windows Authentication in production. Locally (Kestrel) the API authenticates the Windows user itself.
if (isLocalDevelopment)
    builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
else
    builder.Services.AddAuthentication(IISDefaults.AuthenticationScheme);
builder.Services.AddAuthorization();
builder.Services.AddSingleton<CoordinatorAgentHeartbeatStore>();
builder.Services.AddSingleton<CoordinatorAgentLinkRegistry>();
builder.Services.AddSingleton<CoordinatorConnectIntentStore>();
builder.Services.AddHostedService<CoordinatorAgentConnectionWorker>();
var reservationDirectory = Path.GetFullPath(builder.Configuration["FileLogging:Directory"] ?? "logs", AppContext.BaseDirectory);
builder.Services.AddSingleton(new CoordinatorReservationStore(Path.Combine(reservationDirectory, "reservations.json")));

var app = builder.Build();
InvalidGroupSids.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Catalog");
app.UseSerilogRequestLogging();
app.UseAuthentication();
app.UseAuthorization();

app.MapDashboard();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapGet("/api/v1/catalog", (ClaimsPrincipal user, IConfiguration configuration, CoordinatorAgentHeartbeatStore heartbeatStore, CoordinatorReservationStore reservationStore) =>
{
    var catalog = configuration.GetSection("Catalog").Get<CoordinatorCatalogConfiguration>()
        ?? new CoordinatorCatalogConfiguration();
    var reservations = reservationStore.GetAll();
    var now = DateTimeOffset.UtcNow;
    var visibleFolders = catalog.Folders
        .Where(folder => IsAllowed(user, folder.AllowedGroupSids))
        .Select(folder => new CoordinatorFolderResponse
        {
            Id = folder.Id,
            Name = folder.Name,
            Machines = folder.Machines.Select(machine =>
            {
                var heartbeat = heartbeatStore.GetLive(machine.Id, now);
                var state = ResolveMachineState(machine, heartbeat);
                var reservation = Guid.TryParse(machine.Id, out var reservationMachineId) ? reservations.GetValueOrDefault(reservationMachineId) : null;
                return new CoordinatorMachineResponse
                {
                    // Null without a connected Agent; "" for a connected Agent too old to report its version.
                    AgentVersion = heartbeat is null ? null : heartbeat.AgentVersion ?? "",
                    Id = machine.Id,
                    Name = machine.Name,
                    Host = machine.Host,
                    Port = machine.Port,
                    Username = machine.Username,
                    GatewayHost = machine.GatewayHost,
                    GatewayUsageMethod = machine.GatewayUsageMethod,
                    RedirectClipboard = machine.RedirectClipboard,
                    KeyboardHookMode = machine.KeyboardHookMode,
                    Tags = (machine.Tags ?? []).Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList(),
                    Description = machine.GetDescription(),
                    Status = state.Status,
                    ConnectedUser = state.ConnectedUser,
                    ClientName = state.ClientName,
                    ConnectedSince = state.ConnectedSince,
                    LastConnectedAt = state.LastConnectedAt,
                    IdleSeconds = state.IdleSeconds,
                    Sessions = state.Sessions ?? [],
                    MaxSessions = state.MaxSessions,
                    HasFreeSession = state.HasFreeSession,
                    ReservationMessage = reservation?.Message ?? "",
                    ReservationUpdatedBy = reservation?.UpdatedBy ?? "",
                    ReservationUpdatedAt = reservation?.UpdatedAt
                };
            }).ToList()
        })
        .ToList();
    return Results.Ok(new CoordinatorCatalogResponse { Folders = visibleFolders, CoordinatorVersion = CoordinatorCatalogResponse.CurrentVersion });
}).RequireAuthorization();
app.MapPut("/api/v1/folders/{folderId}/machines/{machineId:guid}/reservation",
    async (string folderId, Guid machineId, CoordinatorReservationUpdateRequest request, ClaimsPrincipal user, IConfiguration configuration,
        CoordinatorReservationStore reservationStore, ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
    {
        var userName = user.Identity?.Name ?? "";
        if (FindAllowedMachine(configuration, user, folderId, machineId) is null || userName.Length == 0)
            return Results.NotFound();
        if (request.Message is null || request.Message.Length > CoordinatorReservationUpdateRequest.MaximumLength)
            return Results.BadRequest($"Reservation messages must be no more than {CoordinatorReservationUpdateRequest.MaximumLength} characters.");

        var reservation = await reservationStore.SetAsync(machineId, request.Message.Trim(), userName, cancellationToken);
        loggerFactory.CreateLogger("Reservation").LogInformation(
            "Reservation message for machine {MachineId} {Action} by {User}.", machineId, reservation is null ? "cleared" : "set", userName);
        return Results.Ok(new CoordinatorReservationResponse
        {
            Message = reservation?.Message ?? "",
            UpdatedBy = reservation?.UpdatedBy ?? "",
            UpdatedAt = reservation?.UpdatedAt
        });
    }).RequireAuthorization().AddEndpointFilter(BrowserRequestGuard.RejectCrossSite);
app.MapPost("/api/v1/folders/{folderId}/machines/{machineId:guid}/connect-check",
    async (string folderId, Guid machineId, CoordinatorConnectCheckRequest? request, ClaimsPrincipal user, IConfiguration configuration,
        CoordinatorAgentHeartbeatStore heartbeatStore, CoordinatorAgentLinkRegistry linkRegistry, CoordinatorConnectIntentStore intentStore,
        CoordinatorReservationStore reservationStore, ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
    {
        var machine = FindAllowedMachine(configuration, user, folderId, machineId);
        var userName = user.Identity?.Name ?? "";
        if (machine is null || userName.Length == 0)
            return Results.NotFound();
        var clientName = new string((request?.ClientName ?? "").Trim().Take(64).Where(character => !char.IsControl(character)).ToArray());

        // Ask the Agent directly unless a heartbeat arrived within the last two seconds; fall back to the last heartbeat.
        var heartbeat = heartbeatStore.GetNewerThan(machine.Id, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(2));
        var verified = heartbeat is not null;
        if (heartbeat is null && linkRegistry.Get(machine.Id) is { } link)
        {
            heartbeat = await link.RequestStatusAsync(TimeSpan.FromSeconds(3), cancellationToken);
            verified = heartbeat is not null;
        }
        var now = DateTimeOffset.UtcNow;
        heartbeat ??= heartbeatStore.GetLive(machine.Id, now);
        var state = ResolveMachineState(machine, heartbeat);
        // On a Windows Server the caller may have one of several sessions; connecting takes them back to it.
        var isOwnSession = state.ConnectedUser.Length > 0 && string.Equals(state.ConnectedUser, userName, StringComparison.OrdinalIgnoreCase)
            || (state.Sessions ?? []).Any(session => string.Equals(session.User, userName, StringComparison.OrdinalIgnoreCase));
        var otherIntent = intentStore.Claim(machineId, userName, clientName, now);
        if (otherIntent is not null && string.Equals(otherIntent.User, state.ConnectedUser, StringComparison.OrdinalIgnoreCase))
            otherIntent = null; // Their session is already reported as InUse; no need to warn twice.
        var reservation = reservationStore.GetAll().GetValueOrDefault(machineId);

        loggerFactory.CreateLogger("ConnectCheck").LogInformation(
            "Connect check by {User} from {ClientName} for machine {MachineId}: status {Status} (verified: {Verified}), pending connect by {PendingUser}.",
            userName, clientName, machine.Id, state.Status, verified, otherIntent?.User ?? "(none)");
        return Results.Ok(new CoordinatorConnectCheckResponse
        {
            Status = state.Status,
            StatusVerified = verified,
            ConnectedUser = state.ConnectedUser,
            ClientName = state.ClientName,
            ConnectedSince = state.ConnectedSince,
            LastConnectedAt = state.LastConnectedAt,
            IdleSeconds = state.IdleSeconds,
            Sessions = state.Sessions ?? [],
            MaxSessions = state.MaxSessions,
            HasFreeSession = state.HasFreeSession,
            IsOwnSession = isOwnSession,
            ReservationMessage = reservation?.Message ?? "",
            ReservationUpdatedBy = reservation?.UpdatedBy ?? "",
            ReservationUpdatedAt = reservation?.UpdatedAt,
            PendingConnectUser = otherIntent?.User ?? "",
            PendingConnectClientName = otherIntent?.ClientName ?? "",
            PendingConnectStartedAt = otherIntent?.StartedAt
        });
    }).RequireAuthorization().AddEndpointFilter(BrowserRequestGuard.RejectCrossSite);
app.MapDelete("/api/v1/folders/{folderId}/machines/{machineId:guid}/connect-intent",
    (string folderId, Guid machineId, ClaimsPrincipal user, IConfiguration configuration, CoordinatorConnectIntentStore intentStore) =>
    {
        if (FindAllowedMachine(configuration, user, folderId, machineId) is null || user.Identity?.Name is not { Length: > 0 } userName)
            return Results.NotFound();
        intentStore.Release(machineId, userName);
        return Results.NoContent();
    }).RequireAuthorization().AddEndpointFilter(BrowserRequestGuard.RejectCrossSite);

app.Run();

static CoordinatorMachineConfiguration? FindAllowedMachine(IConfiguration configuration, ClaimsPrincipal user, string folderId, Guid machineId)
{
    var catalog = configuration.GetSection("Catalog").Get<CoordinatorCatalogConfiguration>()
        ?? new CoordinatorCatalogConfiguration();
    var folder = catalog.Folders.FirstOrDefault(candidate => string.Equals(candidate.Id, folderId, StringComparison.OrdinalIgnoreCase));
    if (folder is null || !IsAllowed(user, folder.AllowedGroupSids))
        return null;
    return folder.Machines.FirstOrDefault(machine => Guid.TryParse(machine.Id, out var configuredMachineId) && configuredMachineId == machineId);
}

static CoordinatorMachineState ResolveMachineState(CoordinatorMachineConfiguration machine, CoordinatorAgentHeartbeat? heartbeat)
{
    var agentConfigured = !string.IsNullOrWhiteSpace(machine.AgentCertificateSha256)
        || !string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint)
        || !string.IsNullOrWhiteSpace(machine.AgentTokenSha256);
    return new CoordinatorMachineState(
        heartbeat?.Status ?? (agentConfigured ? "Offline" : IsValidStatus(machine.Status) ? machine.Status : "Unknown"),
        heartbeat?.ConnectedUser ?? (agentConfigured ? "" : machine.ConnectedUser),
        heartbeat?.ClientName ?? (agentConfigured ? "" : machine.ClientName),
        heartbeat?.ConnectedSince ?? (agentConfigured ? null : machine.ConnectedSince),
        heartbeat?.LastConnectedAt ?? (agentConfigured ? null : machine.LastConnectedAt),
        heartbeat?.IdleSeconds ?? (agentConfigured ? null : machine.IdleSeconds),
        heartbeat?.Sessions,
        heartbeat?.Sessions is null ? null : heartbeat.MaxSessions);
}

static bool IsAllowed(ClaimsPrincipal user, IEnumerable<string> allowedGroupSids)
{
    var configuredSids = allowedGroupSids
        .Where(sid => !string.IsNullOrWhiteSpace(sid))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (configuredSids.Count == 0)
        return false;

    if (user.Identity is WindowsIdentity windowsIdentity)
    {
        var principal = new WindowsPrincipal(windowsIdentity);
        foreach (var sid in configuredSids)
        {
            // An invalid entry (e.g. a typo) never grants access, but must not break the other groups of the folder.
            if (InvalidGroupSids.TryParse(sid) is { } securityIdentifier && principal.IsInRole(securityIdentifier))
                return true;
        }
        return false;
    }

    return user.Claims
        .Where(claim => claim.Type == ClaimTypes.GroupSid || claim.Type == ClaimTypes.Role)
        .Any(claim => configuredSids.Contains(claim.Value));
}

static bool IsValidStatus(string? status) => status is "Free" or "InUse" or "Reserved" or "Offline";

/// <summary>Parses configured group SIDs; invalid entries are skipped and reported once in the log.</summary>
public static class InvalidGroupSids
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Reported = new(StringComparer.OrdinalIgnoreCase);

    public static Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    public static SecurityIdentifier? TryParse(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid.Trim());
        }
        catch (ArgumentException)
        {
            if (Reported.TryAdd(sid, 0))
                Logger?.LogError("coordinator.json contains an invalid group SID '{Sid}' in AllowedGroupSids. It is ignored and grants no access; fix or remove it.", sid);
            return null;
        }
    }
}

public sealed class CoordinatorCatalogConfiguration
{
    public List<CoordinatorFolderConfiguration> Folders { get; set; } = [];
}

public sealed class CoordinatorFolderConfiguration
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> AllowedGroupSids { get; set; } = [];
    public List<CoordinatorMachineConfiguration> Machines { get; set; } = [];
}

public sealed class CoordinatorMachineConfiguration
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public string AgentHost { get; set; } = "";
    public int AgentPort { get; set; } = 8467;
    public string AgentCertificateSha256 { get; set; } = "";
    public string AgentCertificateThumbprint { get; set; } = "";
    public string AgentTokenSha256 { get; set; } = "";
    public int Port { get; set; } = 3389;
    public string Username { get; set; } = "";
    public string GatewayHost { get; set; } = "";
    public int GatewayUsageMethod { get; set; } = 2;
    public bool RedirectClipboard { get; set; } = true;
    public int KeyboardHookMode { get; set; } = 1;
    public List<string> Tags { get; set; } = [];
    /// <summary>Optional free text shown on the tile; "\n" starts a new line. DescriptionLines is easier to write for longer texts.</summary>
    public string Description { get; set; } = "";
    /// <summary>Alternative to Description: one entry per line (used when Description is empty).</summary>
    public List<string> DescriptionLines { get; set; } = [];
    public const int MaximumDescriptionLength = 8000;

    public string GetDescription()
    {
        var text = string.IsNullOrWhiteSpace(Description) ? string.Join("\n", DescriptionLines ?? []) : Description;
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        text = new string(text.Where(character => !char.IsControl(character) || character is '\n' or '\t').ToArray());
        return text.Length > MaximumDescriptionLength ? text[..MaximumDescriptionLength] : text;
    }
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
}

public sealed class CoordinatorCatalogResponse
{
    /// <summary>The Coordinator's release version (e.g. 0.0.28), without the commit that .NET appends after '+'.</summary>
    public static readonly string CurrentVersion =
        (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(CoordinatorCatalogResponse).Assembly)?.InformationalVersion ?? "").Split('+')[0];

    public List<CoordinatorFolderResponse> Folders { get; set; } = [];
    /// <summary>Lets the status page mark Agents that are older than the Coordinator.</summary>
    public string CoordinatorVersion { get; set; } = "";
}

public sealed class CoordinatorFolderResponse
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<CoordinatorMachineResponse> Machines { get; set; } = [];
}

public sealed class CoordinatorMachineResponse
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    public string GatewayHost { get; set; } = "";
    public int GatewayUsageMethod { get; set; }
    public bool RedirectClipboard { get; set; }
    public int KeyboardHookMode { get; set; }
    public List<string> Tags { get; set; } = [];
    public string Description { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
    /// <summary>All signed-in sessions; empty for older Agents.</summary>
    public List<CoordinatorSessionEntry> Sessions { get; set; } = [];
    /// <summary>How many remote sessions Windows allows at once; null if unlimited or unknown.</summary>
    public int? MaxSessions { get; set; }
    /// <summary>In use, but another remote session is possible (Windows Server).</summary>
    public bool HasFreeSession { get; set; }
    public string ReservationMessage { get; set; } = "";
    /// <summary>Windows account (DOMAIN\user) that last changed the reservation message; empty for older entries.</summary>
    public string ReservationUpdatedBy { get; set; } = "";
    public DateTimeOffset? ReservationUpdatedAt { get; set; }
    /// <summary>The connected Agent's version; "" when it is too old to report one, null without a connected Agent.</summary>
    public string? AgentVersion { get; set; }
}

public sealed class CoordinatorReservationUpdateRequest
{
    public const int MaximumLength = 1000;
    public string? Message { get; set; } = "";
}

public sealed class CoordinatorReservationResponse
{
    public string Message { get; set; } = "";
    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>
/// Browsers sign in to the Coordinator automatically (Windows Authentication), also when another web site sends the
/// request. Changing endpoints therefore accept browser requests only from the Coordinator's own pages. The TeamConnect
/// app sends neither Origin nor Sec-Fetch-Site and is not affected. Request bodies must also be JSON, which a plain
/// HTML form on another site cannot send.
/// </summary>
public static class BrowserRequestGuard
{
    public static async ValueTask<object?> RejectCrossSite(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0 && !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                || !string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.ContentLength > 0 && !request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        return await next(context);
    }
}

public sealed record CoordinatorMachineState(string Status, string ConnectedUser, string ClientName, DateTimeOffset? ConnectedSince, DateTimeOffset? LastConnectedAt, long? IdleSeconds,
    List<CoordinatorSessionEntry>? Sessions, int? MaxSessions)
{
    /// <summary>
    /// True when the machine is in use but Windows allows another remote session (a Windows Server allows two besides
    /// the console), so connecting does not take over anyone's session. Remote sessions count, active or disconnected;
    /// with a limit of one (Windows 10/11) the console session counts too. Unknown for Agents that send no session list.
    /// </summary>
    public bool HasFreeSession => Status == "InUse" && Sessions is { } sessions
        && (MaxSessions is not { } limit
            || limit >= 2 && sessions.Count(session => session.Kind == "Rdp") < limit);
}

public sealed class CoordinatorConnectCheckRequest
{
    public string? ClientName { get; set; } = "";
}

public sealed class CoordinatorConnectCheckResponse
{
    public string Status { get; set; } = "Unknown";
    /// <summary>True when the status was confirmed by the Agent within the last few seconds.</summary>
    public bool StatusVerified { get; set; }
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
    /// <summary>All signed-in sessions; empty for older Agents.</summary>
    public List<CoordinatorSessionEntry> Sessions { get; set; } = [];
    /// <summary>How many remote sessions Windows allows at once; null if unlimited or unknown.</summary>
    public int? MaxSessions { get; set; }
    /// <summary>In use, but another remote session is possible (Windows Server).</summary>
    public bool HasFreeSession { get; set; }
    /// <summary>True when the connected session belongs to the calling user (reconnecting to it is harmless).</summary>
    public bool IsOwnSession { get; set; }
    public string ReservationMessage { get; set; } = "";
    public string ReservationUpdatedBy { get; set; } = "";
    public DateTimeOffset? ReservationUpdatedAt { get; set; }
    /// <summary>Another user who started connecting within the last two minutes, or empty.</summary>
    public string PendingConnectUser { get; set; } = "";
    public string PendingConnectClientName { get; set; } = "";
    public DateTimeOffset? PendingConnectStartedAt { get; set; }
}
