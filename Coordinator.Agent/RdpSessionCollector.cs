using System.Runtime.InteropServices;

public sealed class RdpSessionCollector
{
    /// <summary>Keeps the heartbeat well below its 16 KB frame limit.</summary>
    public const int MaximumListedSessions = 20;

    public RdpSessionStatus GetStatus()
    {
        if (!NativeMethods.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var sessionsPointer, out var sessionCount))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not enumerate Windows sessions.");

        try
        {
            var sessionSize = Marshal.SizeOf<WtsSessionInfo>();
            var sessions = new List<(int SessionId, WtsConnectState State, bool IsConsole)>();
            for (var index = 0; index < sessionCount; index++)
            {
                var current = IntPtr.Add(sessionsPointer, index * sessionSize);
                var session = Marshal.PtrToStructure<WtsSessionInfo>(current);
                var stationName = Marshal.PtrToStringUni(session.WinStationName) ?? "";
                var isConsole = string.Equals(stationName, "Console", StringComparison.OrdinalIgnoreCase);
                var isRdp = stationName.StartsWith("RDP-Tcp", StringComparison.OrdinalIgnoreCase);
                if ((isRdp && session.State is WtsConnectState.Active or WtsConnectState.Disconnected)
                    || (isConsole && session.State == WtsConnectState.Active))
                    sessions.Add((session.SessionId, session.State, isConsole));
            }

            var loggedOn = sessions
                .Select(session => (Status: ReadSession(session.SessionId, session.State, session.IsConsole), session.State, session.IsConsole))
                .Where(session => session.Status is not null)
                .ToList();
            // The machine's status follows its most relevant session; all sessions are listed as well, because a
            // Windows Server allows more than one.
            var primary = loggedOn
                .Select(session => session.Status!)
                .OrderByDescending(session => session.Status == "InUse")
                .ThenByDescending(session => session.Status == "Unknown")
                .ThenByDescending(session => session.ClientName == "Console")
                .ThenByDescending(session => session.ConnectedSince)
                .FirstOrDefault();

            var result = primary ?? new RdpSessionStatus();
            result.MaxSessions = SessionLimit.MaximumRemoteSessions();
            result.Sessions = loggedOn
                .OrderByDescending(session => session.Status!.ConnectedSince)
                .Take(MaximumListedSessions)
                .Select(session => new RdpSessionEntry
                {
                    User = session.Status!.ConnectedUser,
                    ClientName = session.IsConsole ? "" : session.Status.ClientName,
                    Kind = session.IsConsole ? "Console" : "Rdp",
                    State = session.State == WtsConnectState.Disconnected ? "Disconnected" : "Active",
                    LoggedOnAt = session.Status.ConnectedSince,
                    LastConnectedAt = session.Status.LastConnectedAt,
                    IdleSeconds = session.Status.IdleSeconds
                })
                .ToList();
            return result;
        }
        finally
        {
            NativeMethods.WTSFreeMemory(sessionsPointer);
        }
    }

    private static RdpSessionStatus? ReadSession(int sessionId, WtsConnectState state, bool isConsole)
    {
        var userName = QueryString(sessionId, WtsInfoClass.UserName);
        if (string.IsNullOrWhiteSpace(userName))
            return null;

        var domain = QueryString(sessionId, WtsInfoClass.DomainName);
        var clientName = isConsole ? "Console" : QueryString(sessionId, WtsInfoClass.ClientName);

        var info = QuerySessionInfoEx(sessionId);
        if (isConsole && info is { SessionFlags: WtsSessionStateLocked })
            return null;

        var status = isConsole && info is not { SessionFlags: WtsSessionStateUnlocked }
            ? "Unknown"
            : state is WtsConnectState.Active or WtsConnectState.Disconnected ? "InUse" : "Free";
        var connectedSince = DateTimeOffset.UtcNow;
        DateTimeOffset? lastConnectedAt = null;
        long? idleSeconds = null;
        if (info is { } sessionInfo)
        {
            if (sessionInfo.LogonTime > 0)
                connectedSince = FromWindowsFileTime(sessionInfo.LogonTime);
            // ConnectTime is renewed whenever a client (re)connects to the session, e.g. when the same user takes over
            // a disconnected session; LogonTime stays at the original sign-in.
            if (sessionInfo.ConnectTime > 0)
                lastConnectedAt = FromWindowsFileTime(sessionInfo.ConnectTime);
            if (sessionInfo.LastInputTime > 0 && sessionInfo.CurrentTime > 0)
                idleSeconds = Math.Max(0, (sessionInfo.CurrentTime - sessionInfo.LastInputTime) / TimeSpan.TicksPerSecond);
        }

        return new RdpSessionStatus
        {
            Status = status,
            ConnectedUser = string.IsNullOrWhiteSpace(domain) ? userName : $"{domain}\\{userName}",
            ClientName = clientName,
            ConnectedSince = connectedSince,
            LastConnectedAt = lastConnectedAt,
            IdleSeconds = idleSeconds
        };
    }

    private static string QueryString(int sessionId, WtsInfoClass infoClass)
    {
        if (!NativeMethods.WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytesReturned))
            return "";

        try
        {
            return bytesReturned > 2 ? Marshal.PtrToStringUni(buffer) ?? "" : "";
        }
        finally
        {
            NativeMethods.WTSFreeMemory(buffer);
        }
    }

    private static WtsInfoExLevel1? QuerySessionInfoEx(int sessionId)
    {
        if (!NativeMethods.WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.InfoEx, out var buffer, out var bytesReturned))
            return null;

        try
        {
            if (bytesReturned < Marshal.SizeOf<WtsInfoEx>())
                return null;
            var info = Marshal.PtrToStructure<WtsInfoEx>(buffer);
            return info.Level == 1 ? info.Level1 : null;
        }
        finally
        {
            NativeMethods.WTSFreeMemory(buffer);
        }
    }

    private static DateTimeOffset FromWindowsFileTime(long value)
    {
        try
        {
            return DateTimeOffset.FromFileTime(value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UtcNow;
        }
    }

    private enum WtsConnectState
    {
        Active = 0,
        Connected = 1,
        ConnectQuery = 2,
        Shadow = 3,
        Disconnected = 4,
        Idle = 5,
        Listen = 6,
        Reset = 7,
        Down = 8,
        Init = 9
    }

    private const int WtsSessionStateLocked = 0;
    private const int WtsSessionStateUnlocked = 1;

    private enum WtsInfoClass
    {
        UserName = 5,
        DomainName = 7,
        ClientName = 10,
        InfoEx = 25
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public int SessionId;
        public IntPtr WinStationName;
        public WtsConnectState State;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsInfoEx
    {
        public int Level;
        public WtsInfoExLevel1 Level1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsInfoExLevel1
    {
        public int SessionId;
        public int SessionState;
        public int SessionFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 33)] public string WinStationName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string UserName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 18)] public string DomainName;
        public long LogonTime;
        public long ConnectTime;
        public long DisconnectTime;
        public long LastInputTime;
        public long CurrentTime;
        public int IncomingBytes;
        public int OutgoingBytes;
        public int IncomingFrames;
        public int OutgoingFrames;
        public int IncomingCompressedBytes;
        public int OutgoingCompressedBytes;
    }

    private static class NativeMethods
    {
        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, WtsInfoClass infoClass, out IntPtr buffer, out int bytesReturned);

        [DllImport("wtsapi32.dll")]
        public static extern void WTSFreeMemory(IntPtr memory);
    }
}

public sealed class RdpSessionStatus
{
    public string Status { get; init; } = "Free";
    public string ConnectedUser { get; init; } = "";
    public string ClientName { get; init; } = "";
    /// <summary>When the user signed in to the session (WTS LogonTime).</summary>
    public DateTimeOffset? ConnectedSince { get; init; }
    /// <summary>When a client last connected or reconnected to the session (WTS ConnectTime).</summary>
    public DateTimeOffset? LastConnectedAt { get; init; }
    public long? IdleSeconds { get; init; }
    /// <summary>All signed-in sessions: remote ones (active or disconnected) and an unlocked console session.</summary>
    public List<RdpSessionEntry> Sessions { get; set; } = [];
    /// <summary>How many remote sessions Windows allows at the same time; null when there is no fixed limit.</summary>
    public int? MaxSessions { get; set; }
}

public sealed class RdpSessionEntry
{
    public string User { get; init; } = "";
    public string ClientName { get; init; } = "";
    /// <summary>"Rdp" or "Console".</summary>
    public string Kind { get; init; } = "Rdp";
    /// <summary>"Active" or "Disconnected".</summary>
    public string State { get; init; } = "Active";
    public DateTimeOffset? LoggedOnAt { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
    public long? IdleSeconds { get; init; }
}

/// <summary>
/// How many remote desktop sessions this Windows allows at once: one on Windows 10/11, two on a Windows Server without
/// the Remote Desktop Session Host role ("Remote Desktop for Administration"), and on a Session Host as many as the
/// "Limit number of connections" setting allows (no fixed limit without it). That setting can lower the other limits too.
/// </summary>
public static class SessionLimit
{
    private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string RdpListenerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";

    public static int? MaximumRemoteSessions()
    {
        int? limit = IsServer()
            ? IsSessionHost() ? null : 2
            : 1;
        if (ConfiguredConnectionLimit() is { } configured)
            limit = limit is { } fixedLimit ? Math.Min(fixedLimit, configured) : configured;
        return limit;
    }

    private static bool IsServer()
    {
        var version = new OsVersionInfoEx { Size = Marshal.SizeOf<OsVersionInfoEx>() };
        return RtlGetVersion(ref version) == 0 && version.ProductType != ProductTypeWorkstation;
    }

    /// <summary>TSAppCompat is 1 when the Remote Desktop Session Host role is installed (Win32_TerminalServiceSetting.TerminalServerMode).</summary>
    private static bool IsSessionHost() => ReadDword(TerminalServerKey, "TSAppCompat") == 1;

    /// <summary>"Limit number of connections" (group policy, otherwise the RDP listener); 0xFFFFFFFF means unlimited.</summary>
    private static int? ConfiguredConnectionLimit()
    {
        var value = ReadDword(PolicyKey, "MaxInstanceCount") ?? ReadDword(RdpListenerKey, "MaxInstanceCount");
        return value is { } count and > 0 and < 100_000 ? count : null;
    }

    private static int? ReadDword(string keyPath, string valueName)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyPath);
            return key?.GetValue(valueName) is int value ? value : null;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private const byte ProductTypeWorkstation = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersionInfoEx
    {
        public int Size;
        public int MajorVersion;
        public int MinorVersion;
        public int BuildNumber;
        public int PlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string CsdVersion;
        public ushort ServicePackMajor;
        public ushort ServicePackMinor;
        public ushort SuiteMask;
        public byte ProductType;
        public byte Reserved;
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlGetVersion(ref OsVersionInfoEx versionInfo);
}
