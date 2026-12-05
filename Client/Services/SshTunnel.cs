using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace TeamConnect.Client.Services;

/// <summary>A target behind the jump host (as seen from the jump host).</summary>
internal readonly record struct SshForwardTarget(string Host, int Port)
{
    public static SshForwardTarget Create(string host, int port) => new(host.Trim().ToLowerInvariant(), port);
    public override string ToString() => $"{Host}:{Port}";
}

/// <summary>
/// One ssh connection to a jump host with local port forwards to one or more targets, provided by the
/// Windows OpenSSH client (ssh.exe). The user's ~/.ssh/config, keys, known_hosts and ssh-agent apply unchanged;
/// host keys are always verified by ssh. Every forward listens on its own free port on 127.0.0.1 only.
/// The ssh process is bound to a job object, so it also ends when TeamConnect exits or crashes.
/// </summary>
internal sealed class SshTunnel : IDisposable
{
    public const int MaximumForwardCount = 32;
    private static readonly TimeSpan BackgroundStartTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan InteractiveStartTimeout = TimeSpan.FromMinutes(3);
    private readonly Process _process;
    private readonly IReadOnlyDictionary<SshForwardTarget, int> _localPorts;
    private readonly StringBuilder _errors = new();

    private SshTunnel(Process process, string destination, IReadOnlyDictionary<SshForwardTarget, int> localPorts, bool interactive)
    {
        _process = process;
        Destination = destination;
        _localPorts = localPorts;
        IsInteractive = interactive;
    }

    public string Destination { get; }
    public bool IsInteractive { get; }
    public bool IsRunning
    {
        get
        {
            try { return !_process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    public bool TryGetLocalPort(SshForwardTarget target, out int localPort) => _localPorts.TryGetValue(target, out localPort);

    /// <summary>Last error lines written by ssh (background mode only).</summary>
    public string Errors
    {
        get { lock (_errors) return _errors.ToString().Trim(); }
    }

    /// <summary>
    /// Validates the ssh destination: a host alias from ~/.ssh/config, user@host, or ssh://user@host:port.
    /// Returns an error message or null.
    /// </summary>
    public static string? ValidateDestination(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination)) return "Enter an SSH jump host.";
        if (destination.StartsWith('-')) return "The SSH jump host must not start with '-'.";
        if (destination.Length > 255 || destination.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '"' or '\'' or '`'))
            return "The SSH jump host must be an ssh destination without spaces or quotes, e.g. a host alias from your SSH config or user@host.";
        return null;
    }

    /// <summary>
    /// Starts the tunnel without any window. Fails fast (BatchMode) when ssh would have to ask for a key passphrase,
    /// a password or a host key confirmation; <see cref="SshTunnelException.NeedsInteraction"/> is then set.
    /// </summary>
    public static Task<SshTunnel> StartInBackgroundAsync(string destination, IReadOnlyCollection<SshForwardTarget> targets, CancellationToken cancellationToken) =>
        StartAsync(destination, targets, interactive: false, cancellationToken);

    /// <summary>Starts the tunnel in a console window so the user can enter a passphrase or confirm the host key.</summary>
    public static Task<SshTunnel> StartInteractiveAsync(string destination, IReadOnlyCollection<SshForwardTarget> targets, CancellationToken cancellationToken) =>
        StartAsync(destination, targets, interactive: true, cancellationToken);

    private static async Task<SshTunnel> StartAsync(string destination, IReadOnlyCollection<SshForwardTarget> targets, bool interactive, CancellationToken cancellationToken)
    {
        if (ValidateDestination(destination) is { } destinationError)
            throw new SshTunnelException(destinationError, needsInteraction: false);
        if (targets.Count is 0 or > MaximumForwardCount)
            throw new SshTunnelException($"An SSH tunnel needs between 1 and {MaximumForwardCount} targets.", needsInteraction: false);
        var sshPath = FindSsh() ?? throw new SshTunnelException(
            "The Windows OpenSSH client (ssh.exe) was not found. Install it under Settings → System → Optional features → OpenSSH Client.", needsInteraction: false);

        var localPorts = GetFreeLoopbackPorts(targets);
        var startInfo = new ProcessStartInfo(sshPath)
        {
            UseShellExecute = false,
            CreateNoWindow = !interactive,
            RedirectStandardError = !interactive,
            RedirectStandardOutput = !interactive,
            RedirectStandardInput = !interactive
        };
        foreach (var argument in new[]
        {
            "-N",
            "-o", "ExitOnForwardFailure=yes",
            "-o", "ServerAliveInterval=30",
            "-o", "ServerAliveCountMax=3",
            "-o", "ConnectTimeout=10"
        })
            startInfo.ArgumentList.Add(argument);
        foreach (var (target, localPort) in localPorts)
        {
            var forwardHost = target.Host.Contains(':') && !target.Host.StartsWith('[') ? $"[{target.Host}]" : target.Host;
            startInfo.ArgumentList.Add("-L");
            startInfo.ArgumentList.Add($"127.0.0.1:{localPort}:{forwardHost}:{target.Port}");
        }
        if (!interactive)
        {
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add("BatchMode=yes");
        }
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(destination);

        var process = Process.Start(startInfo) ?? throw new SshTunnelException("ssh.exe could not be started.", needsInteraction: false);
        ProcessJob.Assign(process);
        var tunnel = new SshTunnel(process, destination, localPorts, interactive);
        if (!interactive)
        {
            process.ErrorDataReceived += (_, e) => tunnel.AppendError(e.Data);
            process.BeginErrorReadLine();
            process.StandardInput.Close();
        }

        try
        {
            // ssh opens all local listeners together, only after authenticating to the jump host.
            var probePort = localPorts.Values.First();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(interactive ? InteractiveStartTimeout : BackgroundStartTimeout);
            while (true)
            {
                if (process.HasExited)
                {
                    await Task.Delay(100, CancellationToken.None); // let the last stderr lines arrive
                    var errors = tunnel.Errors;
                    throw new SshTunnelException(
                        interactive ? "The SSH window was closed or ssh ended before the tunnel was ready." : DescribeFailure(errors),
                        needsInteraction: !interactive && NeedsInteraction(errors),
                        details: errors);
                }
                if (await IsListeningAsync(probePort))
                    return tunnel;
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            tunnel.Dispose();
            throw new SshTunnelException(interactive
                ? "Timed out waiting for the SSH tunnel. Was the passphrase entered in the SSH window?"
                : "Timed out opening the SSH tunnel to the jump host.", needsInteraction: false, details: tunnel.Errors);
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    private static Dictionary<SshForwardTarget, int> GetFreeLoopbackPorts(IEnumerable<SshForwardTarget> targets)
    {
        // Keep all listeners open until every port is chosen, so the ports are distinct.
        var listeners = new List<TcpListener>();
        try
        {
            var ports = new Dictionary<SshForwardTarget, int>();
            foreach (var target in targets.Distinct())
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                listeners.Add(listener);
                ports[target] = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            return ports;
        }
        finally
        {
            foreach (var listener in listeners) listener.Stop();
        }
    }

    private void AppendError(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_errors)
        {
            if (_errors.Length > 4000) _errors.Remove(0, _errors.Length - 2000);
            _errors.AppendLine(line.Trim());
        }
    }

    private static bool NeedsInteraction(string errors) =>
        errors.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
        || errors.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)
        || errors.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
        || errors.Contains("No ED25519 host key is known", StringComparison.OrdinalIgnoreCase)
        || errors.Contains("host key is known", StringComparison.OrdinalIgnoreCase);

    private static string DescribeFailure(string errors)
    {
        if (errors.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "The SSH jump host did not respond (connection timed out). Is it reachable from this network?";
        if (errors.Contains("Could not resolve hostname", StringComparison.OrdinalIgnoreCase))
            return "The SSH jump host name could not be resolved. Check the host alias in your SSH config.";
        if (errors.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase))
            return "The jump host's SSH host key has CHANGED. TeamConnect will not connect; check with your administrator before updating known_hosts.";
        if (errors.Contains("UNPROTECTED PRIVATE KEY FILE", StringComparison.OrdinalIgnoreCase) || errors.Contains("bad permissions", StringComparison.OrdinalIgnoreCase))
            return "ssh rejected the private key because its file permissions are too open. Keep the key in your .ssh folder.";
        if (errors.Contains("Address already in use", StringComparison.OrdinalIgnoreCase) || errors.Contains("cannot listen", StringComparison.OrdinalIgnoreCase))
            return "The local tunnel port was taken; please try again.";
        var lastLine = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        return string.IsNullOrEmpty(lastLine) ? "ssh ended before the tunnel was ready." : $"ssh: {lastLine}";
    }

    private static async Task<bool> IsListeningAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }


    /// <summary>Test hook only (set via reflection by test harnesses); not configurable by users.</summary>
    private static string? _sshPathOverride = null;

    private static string? FindSsh()
    {
        if (_sshPathOverride is not null) return _sshPathOverride;
        var systemSsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (File.Exists(systemSsh)) return systemSsh;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), "ssh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        _process.Dispose();
    }

    /// <summary>Kills all ssh processes started by TeamConnect when the TeamConnect process ends, even after a crash.</summary>
    private static class ProcessJob
    {
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;
        private static readonly Lazy<IntPtr> Job = new(CreateJob);

        public static void Assign(Process process)
        {
            if (Job.Value != IntPtr.Zero)
                AssignProcessToJobObject(Job.Value, process.Handle);
        }

        private static IntPtr CreateJob()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var info = new JobObjectExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            var length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var pointer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, pointer, false);
                SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, pointer, (uint)length);
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
            return job; // Intentionally never closed: the handle closes when TeamConnect exits.
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}

internal sealed class SshTunnelException(string message, bool needsInteraction, string details = "") : Exception(message)
{
    public bool NeedsInteraction { get; } = needsInteraction;
    public string Details { get; } = details;
}
