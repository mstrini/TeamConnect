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
    public List<string> Tags { get; set; } = [];
    /// <summary>Optional free text from the Coordinator configuration; empty from older Coordinators.</summary>
    public string Description { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
    /// <summary>All signed-in sessions; empty from older Coordinators and Agents.</summary>
    public List<CoordinatorSession> Sessions { get; set; } = [];
    /// <summary>How many remote sessions Windows allows at once (1 on Windows 10/11, 2 on a Server); null if unlimited or unknown.</summary>
    public int? MaxSessions { get; set; }
    /// <summary>In use, but Windows allows another remote session (Windows Server): connecting takes over no one.</summary>
    public bool HasFreeSession { get; set; }
    public string ReservationMessage { get; set; } = "";
    public string ReservationUpdatedBy { get; set; } = "";
    public DateTimeOffset? ReservationUpdatedAt { get; set; }
}

public sealed class CoordinatorReservationUpdateRequest
{
    public string Message { get; set; } = "";
}

public sealed class CoordinatorReservationResponse
{
    public string Message { get; set; } = "";
    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class CoordinatorConnectionSettings
{
    public string BaseUrl { get; set; } = "";
}

public sealed class CoordinatorConnectCheckRequest
{
    public string ClientName { get; set; } = "";
}

public sealed class CoordinatorConnectCheckResponse
{
    public string Status { get; set; } = "Unknown";
    public bool StatusVerified { get; set; }
    public string ConnectedUser { get; set; } = "";
    public string ClientName { get; set; } = "";
    public DateTimeOffset? ConnectedSince { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
    /// <summary>All signed-in sessions; empty from older Coordinators and Agents.</summary>
    public List<CoordinatorSession> Sessions { get; set; } = [];
    /// <summary>How many remote sessions Windows allows at once (1 on Windows 10/11, 2 on a Server); null if unlimited or unknown.</summary>
    public int? MaxSessions { get; set; }
    /// <summary>In use, but Windows allows another remote session (Windows Server): connecting takes over no one.</summary>
    public bool HasFreeSession { get; set; }
    public bool IsOwnSession { get; set; }
    public string ReservationMessage { get; set; } = "";
    public string ReservationUpdatedBy { get; set; } = "";
    public DateTimeOffset? ReservationUpdatedAt { get; set; }
    public string PendingConnectUser { get; set; } = "";
    public string PendingConnectClientName { get; set; } = "";
    public DateTimeOffset? PendingConnectStartedAt { get; set; }
}

/// <summary>One signed-in session on a shared desktop.</summary>
public sealed class CoordinatorSession
{
    public string User { get; set; } = "";
    public string ClientName { get; set; } = "";
    /// <summary>"Rdp" or "Console".</summary>
    public string Kind { get; set; } = "Rdp";
    /// <summary>"Active" or "Disconnected".</summary>
    public string State { get; set; } = "Active";
    public DateTimeOffset? LoggedOnAt { get; set; }
    public DateTimeOffset? LastConnectedAt { get; set; }
    public long? IdleSeconds { get; set; }
}
