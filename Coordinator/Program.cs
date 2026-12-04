using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Server.IISIntegration;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("coordinator.json", optional: false, reloadOnChange: true);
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
builder.Services.AddAuthentication(IISDefaults.AuthenticationScheme);
builder.Services.AddAuthorization();
builder.Services.AddSingleton<CoordinatorAgentHeartbeatStore>();
builder.Services.AddHostedService<CoordinatorAgentConnectionWorker>();
var reservationDirectory = Path.GetFullPath(builder.Configuration["FileLogging:Directory"] ?? "logs", AppContext.BaseDirectory);
builder.Services.AddSingleton(new CoordinatorReservationStore(Path.Combine(reservationDirectory, "reservations.json")));

var app = builder.Build();
app.UseSerilogRequestLogging();
app.UseAuthentication();
app.UseAuthorization();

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
                var agentConfigured = !string.IsNullOrWhiteSpace(machine.AgentCertificateSha256)
                    || !string.IsNullOrWhiteSpace(machine.AgentCertificateThumbprint)
                    || !string.IsNullOrWhiteSpace(machine.AgentTokenSha256);
                return new CoordinatorMachineResponse
                {
                    Id = machine.Id,
                    Name = machine.Name,
                    Host = machine.Host,
                    Port = machine.Port,
                    Username = machine.Username,
                    GatewayHost = machine.GatewayHost,
                    GatewayUsageMethod = machine.GatewayUsageMethod,
                    RedirectClipboard = machine.RedirectClipboard,
                    KeyboardHookMode = machine.KeyboardHookMode,
                    Status = heartbeat?.Status ?? (agentConfigured ? "Offline" : IsValidStatus(machine.Status) ? machine.Status : "Unknown"),
                    ConnectedUser = heartbeat?.ConnectedUser ?? (agentConfigured ? "" : machine.ConnectedUser),
                    ClientName = heartbeat?.ClientName ?? (agentConfigured ? "" : machine.ClientName),
                    ConnectedSince = heartbeat?.ConnectedSince ?? (agentConfigured ? null : machine.ConnectedSince),
                    IdleSeconds = heartbeat?.IdleSeconds ?? (agentConfigured ? null : machine.IdleSeconds),
                    ReservationMessage = Guid.TryParse(machine.Id, out var reservationMachineId)
                        && reservations.TryGetValue(reservationMachineId, out var reservationMessage)
                            ? reservationMessage
                            : ""
                };
            }).ToList()
        })
        .ToList();
    return Results.Ok(new CoordinatorCatalogResponse { Folders = visibleFolders });
}).RequireAuthorization();
app.MapPut("/api/v1/folders/{folderId}/machines/{machineId:guid}/reservation",
    async (string folderId, Guid machineId, CoordinatorReservationUpdateRequest request, ClaimsPrincipal user, IConfiguration configuration, CoordinatorReservationStore reservationStore, CancellationToken cancellationToken) =>
    {
        var catalog = configuration.GetSection("Catalog").Get<CoordinatorCatalogConfiguration>()
            ?? new CoordinatorCatalogConfiguration();
        var folder = catalog.Folders.FirstOrDefault(candidate => string.Equals(candidate.Id, folderId, StringComparison.OrdinalIgnoreCase));
        if (folder is null || !IsAllowed(user, folder.AllowedGroupSids)
            || !folder.Machines.Any(machine => Guid.TryParse(machine.Id, out var configuredMachineId) && configuredMachineId == machineId))
            return Results.NotFound();
        if (request.Message is null || request.Message.Length > CoordinatorReservationUpdateRequest.MaximumLength)
            return Results.BadRequest($"Reservation messages must be no more than {CoordinatorReservationUpdateRequest.MaximumLength} characters.");

        var message = request.Message.Trim();
        await reservationStore.SetAsync(machineId, message, cancellationToken);
        return Results.Ok(new CoordinatorReservationResponse { Message = string.IsNullOrWhiteSpace(message) ? "" : message });
    }).RequireAuthorization();

app.Run();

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
            try
            {
                if (principal.IsInRole(new SecurityIdentifier(sid)))
                    return true;
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException($"Coordinator configuration contains an invalid group SID: '{sid}'.");
            }
        }
        return false;
    }

    return user.Claims
        .Where(claim => claim.Type == ClaimTypes.GroupSid || claim.Type == ClaimTypes.Role)
        .Any(claim => configuredSids.Contains(claim.Value));
}

static bool IsValidStatus(string? status) => status is "Free" or "InUse" or "Reserved" or "Offline";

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
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public long? IdleSeconds { get; set; }
}

public sealed class CoordinatorCatalogResponse
{
    public List<CoordinatorFolderResponse> Folders { get; set; } = [];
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
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public long? IdleSeconds { get; set; }
    public string ReservationMessage { get; set; } = "";
}

public sealed class CoordinatorReservationUpdateRequest
{
    public const int MaximumLength = 1000;
    public string? Message { get; set; } = "";
}

public sealed class CoordinatorReservationResponse
{
    public string Message { get; set; } = "";
}
