namespace TeamConnect.Client.Services;

/// <summary>
/// Shares one ssh connection per jump host between all tabs. A new connection forwards every bookmarked target
/// behind that jump host, so later connections to those targets need no further passphrase. A connection stays
/// open while any tab uses it and for <see cref="IdleTimeout"/> after the last tab has let go of it.
/// Must be used from the UI thread.
/// </summary>
internal static class SshTunnelPool
{
    public static TimeSpan IdleTimeout { get; internal set; } = TimeSpan.FromMinutes(10);
    private static readonly Dictionary<string, Entry> Current = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Task> Starting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a lease on a tunnel through <paramref name="jumpHost"/> that forwards <paramref name="target"/>.
    /// A running tunnel is reused when it already forwards the target; otherwise a new one is opened for
    /// <paramref name="target"/> plus <paramref name="otherTargets"/>. When ssh needs a passphrase or a host key
    /// confirmation, <paramref name="confirmInteractive"/> is asked whether to open an SSH window; null means declined.
    /// </summary>
    public static async Task<SshTunnelLease?> AcquireAsync(string jumpHost, SshForwardTarget target, IEnumerable<SshForwardTarget> otherTargets, Func<bool> confirmInteractive)
    {
        jumpHost = jumpHost.Trim();
        while (true)
        {
            if (Current.TryGetValue(jumpHost, out var entry) && entry.Tunnel.IsRunning && entry.Tunnel.TryGetLocalPort(target, out var localPort))
            {
                entry.Leases++;
                entry.IdleGeneration++;
                return new SshTunnelLease(entry, localPort, reused: true);
            }
            if (Starting.TryGetValue(jumpHost, out var pending))
            {
                // Another tab is opening a tunnel through this jump host (maybe waiting for the passphrase): wait for it.
                try { await pending; } catch { /* that tab reports its own error */ }
                continue;
            }
            break;
        }

        var targets = new List<SshForwardTarget> { target };
        targets.AddRange(otherTargets.Where(other => other != target).Distinct().Take(SshTunnel.MaximumForwardCount - 1));
        var start = StartAsync(jumpHost, targets, confirmInteractive);
        Starting[jumpHost] = start;
        SshTunnel? tunnel;
        try
        {
            tunnel = await start;
        }
        finally
        {
            Starting.Remove(jumpHost);
        }
        if (tunnel is null)
            return null;

        if (Current.Remove(jumpHost, out var previous))
        {
            previous.Superseded = true;
            if (previous.Leases == 0)
                previous.Tunnel.Dispose();
        }
        var created = new Entry(jumpHost, tunnel) { Leases = 1 };
        Current[jumpHost] = created;
        tunnel.TryGetLocalPort(target, out var port);
        return new SshTunnelLease(created, port, reused: false);
    }

    private static async Task<SshTunnel?> StartAsync(string jumpHost, IReadOnlyCollection<SshForwardTarget> targets, Func<bool> confirmInteractive)
    {
        try
        {
            return await SshTunnel.StartInBackgroundAsync(jumpHost, targets, CancellationToken.None);
        }
        catch (SshTunnelException ex) when (ex.NeedsInteraction)
        {
            if (!confirmInteractive())
                return null;
            return await SshTunnel.StartInteractiveAsync(jumpHost, targets, CancellationToken.None);
        }
    }

    internal static void Release(Entry entry)
    {
        entry.Leases = Math.Max(0, entry.Leases - 1);
        if (entry.Leases > 0)
            return;
        if (entry.Superseded || !entry.Tunnel.IsRunning)
        {
            Close(entry);
            return;
        }
        var generation = ++entry.IdleGeneration;
        var context = SynchronizationContext.Current;
        _ = Task.Delay(IdleTimeout).ContinueWith(_ =>
        {
            void CloseIfStillIdle()
            {
                if (entry.Leases == 0 && entry.IdleGeneration == generation)
                    Close(entry);
            }
            if (context is null) CloseIfStillIdle();
            else context.Post(_ => CloseIfStillIdle(), null);
        }, TaskScheduler.Default);
    }

    private static void Close(Entry entry)
    {
        if (Current.TryGetValue(entry.JumpHost, out var current) && ReferenceEquals(current, entry))
            Current.Remove(entry.JumpHost);
        entry.Tunnel.Dispose();
    }

    internal sealed class Entry(string jumpHost, SshTunnel tunnel)
    {
        public string JumpHost { get; } = jumpHost;
        public SshTunnel Tunnel { get; } = tunnel;
        public int Leases { get; set; }
        public long IdleGeneration { get; set; }
        public bool Superseded { get; set; }
    }
}

/// <summary>A tab's use of a pooled tunnel. Disposing it lets go of the tunnel (it may stay open for reuse).</summary>
internal sealed class SshTunnelLease(SshTunnelPool.Entry entry, int localPort, bool reused) : IDisposable
{
    private bool _released;

    public int LocalPort { get; } = localPort;
    /// <summary>True when an already open tunnel was reused (no new ssh login).</summary>
    public bool Reused { get; } = reused;
    public bool IsRunning => !_released && entry.Tunnel.IsRunning;

    public void Dispose()
    {
        if (_released) return;
        _released = true;
        SshTunnelPool.Release(entry);
    }
}
