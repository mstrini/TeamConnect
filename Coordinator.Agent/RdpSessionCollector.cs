using System.Runtime.InteropServices;

public sealed class RdpSessionCollector
{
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
                .Select(session => ReadSession(session.SessionId, session.State, session.IsConsole))
                .Where(session => session is not null)
                .Cast<RdpSessionStatus>()
                .OrderByDescending(session => session.Status == "InUse")
                .ThenByDescending(session => session.Status == "Unknown")
                .ThenByDescending(session => session.ClientName == "Console")
                .ThenByDescending(session => session.ConnectedSince)
                .FirstOrDefault();

            return loggedOn ?? new RdpSessionStatus();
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
}
