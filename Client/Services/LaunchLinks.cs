using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace TeamConnect.Client.Services;

/// <summary>
/// teamconnect:// links, such as the Coordinator status page's "Open in TeamConnect": teamconnect://connect/&lt;desktop id&gt;.
/// A link is handed to a TeamConnect that is already running, if there is one; starting TeamConnect normally still
/// opens another instance.
/// </summary>
internal static class LaunchLinks
{
    public const string Scheme = "teamconnect";
    private const string KeyPath = @"Software\Classes\" + Scheme;
    private const int MaximumLength = 2048;

    // Per user and Windows session: someone signed in twice (console and RDP) gets the link in the session they clicked it.
    private static readonly string PipeName =
        $"TeamConnect.Links.{WindowsIdentity.GetCurrent().User?.Value}.{Process.GetCurrentProcess().SessionId}";

    public static string? FindLink(IEnumerable<string> args) =>
        args.FirstOrDefault(arg => arg.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The desktop a link names. Only an id: any web page can open a teamconnect:// link, so a link can pick one of the
    /// desktops the user already has, never a host or connection settings of its own.
    /// </summary>
    public static bool TryGetDesktopId(string? link, out Guid id)
    {
        id = Guid.Empty;
        return link is { Length: <= MaximumLength }
            && Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals("connect", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(uri.AbsolutePath.Trim('/'), out id);
    }

    public static void Register()
    {
        if (Environment.ProcessPath is not { } exe) return;
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue("", "URL:TeamConnect");
        key.SetValue("URL Protocol", "");
        using (var icon = key.CreateSubKey("DefaultIcon"))
            icon.SetValue("", $"\"{exe}\",0");
        using var command = key.CreateSubKey(@"shell\open\command");
        command.SetValue("", OpenCommand(exe));
    }

    /// <summary>Registers the link handler again when it is missing or points to another TeamConnect.exe.</summary>
    public static void EnsureRegistered()
    {
        if (Environment.ProcessPath is not { } exe) return;
        using (var command = Registry.CurrentUser.OpenSubKey(KeyPath + @"\shell\open\command"))
        {
            if (command?.GetValue("") as string == OpenCommand(exe)) return;
        }
        Register();
    }

    public static void Unregister() => Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);

    private static string OpenCommand(string exe) => $"\"{exe}\" \"%1\"";

    /// <summary>Hands the link to a running TeamConnect. False when none is running (or it does not answer).</summary>
    public static bool TrySendToRunningInstance(string link)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(500);
            // This process was started by the click and may bring a window to the front; let the running one do it.
            if (NativeWindowMethods.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverProcessId))
                NativeWindowMethods.AllowSetForegroundWindow(serverProcessId);
            pipe.Write(Encoding.UTF8.GetBytes(link));
            pipe.Flush();
            pipe.WaitForPipeDrain();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Receives links from later starts for as long as the process runs; <paramref name="onLink"/> runs on a pool thread.</summary>
    public static void StartListening(Action<string> onLink) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                // Every running TeamConnect listens; a link goes to whichever one Windows connects it to.
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var buffer = new byte[MaximumLength + 1];
                var length = 0;
                int read;
                while (length < buffer.Length && (read = await server.ReadAsync(buffer.AsMemory(length), timeout.Token)) > 0)
                    length += read;
                if (length is > 0 and <= MaximumLength)
                    onLink(Encoding.UTF8.GetString(buffer, 0, length));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
    });
}
