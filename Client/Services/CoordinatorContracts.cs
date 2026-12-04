namespace TeamConnect.Client.Services;

public sealed class CoordinatorCatalog
{
    public List<CoordinatorFolder> Folders { get; set; } = [];
}

public sealed class CoordinatorFolder
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<CoordinatorMachine> Machines { get; set; } = [];
}

public sealed class CoordinatorMachine
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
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
    public string ReservationMessage { get; set; } = "";
}

public sealed class CoordinatorReservationUpdateRequest
{
    public string Message { get; set; } = "";
}

public sealed class CoordinatorReservationResponse
{
    public string Message { get; set; } = "";
}

public sealed class CoordinatorConnectionSettings
{
    public string BaseUrl { get; set; } = "";
}
