using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TeamConnect.Client.Services;

/// <summary>
/// Runs a console program (ssh.exe) attached to a Windows pseudo console (ConPTY), so it behaves exactly as in a
/// terminal: prompts for passwords and passphrases, full-screen programs, colors. Output arrives as UTF-8 text with
/// VT escape sequences, input is written as UTF-8. The process is bound to TeamConnect's kill-on-close job object.
/// </summary>
internal sealed class PseudoConsoleProcess : IDisposable
{
    private readonly IntPtr _pseudoConsole;
    private readonly SafeWaitHandle _processHandle;
    private readonly FileStream _input;
    private readonly FileStream _output;
    private readonly object _closeLock = new();
    private bool _pseudoConsoleClosed;
    private bool _disposed;

    private PseudoConsoleProcess(IntPtr pseudoConsole, SafeWaitHandle processHandle, FileStream input, FileStream output)
    {
        _pseudoConsole = pseudoConsole;
        _processHandle = processHandle;
        _input = input;
        _output = output;
    }

    /// <summary>Text output (already decoded from UTF-8); raised on a background thread.</summary>
    public event Action<string>? OutputReceived;

    /// <summary>Raised once on a background thread when the process has ended and all output was delivered.</summary>
    public event Action<int>? Exited;

    public static PseudoConsoleProcess Start(string executable, IReadOnlyList<string> arguments, int columns, int rows)
    {
        var commandLine = new StringBuilder(QuoteArgument(executable));
        foreach (var argument in arguments)
            commandLine.Append(' ').Append(QuoteArgument(argument));

        if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0) ||
            !CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the terminal pipes.");

        var size = new Coord((short)Math.Clamp(columns, 2, 500), (short)Math.Clamp(rows, 2, 300));
        var result = CreatePseudoConsole(size, inputRead, outputWrite, 0, out var pseudoConsole);
        // The pseudo console holds its own references to its ends of the pipes.
        inputRead.Dispose();
        outputWrite.Dispose();
        if (result != 0)
        {
            inputWrite.Dispose();
            outputRead.Dispose();
            throw new Win32Exception(result, "Could not create a pseudo console. Windows 10 version 1809 or later is required.");
        }

        var attributeListSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
        var attributeList = Marshal.AllocHGlobal(attributeListSize);
        try
        {
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize) ||
                !UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributePseudoConsole, pseudoConsole, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not attach the pseudo console.");

            var startupInfo = new StartupInfoEx { AttributeList = attributeList };
            startupInfo.StartupInfo.Size = Marshal.SizeOf<StartupInfoEx>();
            // Empty standard handles: otherwise a child inherits TeamConnect's own (e.g. when started from a console)
            // and writes there instead of to the pseudo console.
            startupInfo.StartupInfo.Flags = StartfUseStdHandles;
            if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment, IntPtr.Zero, null, ref startupInfo, out var processInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not start {Path.GetFileName(executable)}.");

            CloseHandle(processInfo.Thread);
            ChildProcessJob.Assign(processInfo.Process);
            var process = new PseudoConsoleProcess(
                pseudoConsole,
                new SafeWaitHandle(processInfo.Process, ownsHandle: true),
                new FileStream(inputWrite, FileAccess.Write, 1),
                new FileStream(outputRead, FileAccess.Read, 1));
            return process;
        }
        catch
        {
            ClosePseudoConsole(pseudoConsole);
            inputWrite.Dispose();
            outputRead.Dispose();
            throw;
        }
        finally
        {
            DeleteProcThreadAttributeList(attributeList);
            Marshal.FreeHGlobal(attributeList);
        }
    }

    /// <summary>Starts delivering output and waiting for exit. Subscribe to the events first.</summary>
    public void BeginReading()
    {
        var reader = new Thread(ReadOutput) { IsBackground = true, Name = "TeamConnect terminal output" };
        reader.Start();
        var waiter = new Thread(WaitForExit) { IsBackground = true, Name = "TeamConnect terminal exit" };
        waiter.Start();
    }

    public void Write(string text)
    {
        if (_disposed || text.Length == 0) return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            _input.Write(bytes, 0, bytes.Length);
            _input.Flush();
        }
        catch (IOException)
        {
            // The program has ended; its exit is reported separately.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Resize(int columns, int rows)
    {
        lock (_closeLock)
        {
            if (_pseudoConsoleClosed) return;
            ResizePseudoConsole(_pseudoConsole, new Coord((short)Math.Clamp(columns, 2, 500), (short)Math.Clamp(rows, 2, 300)));
        }
    }

    private void ReadOutput()
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var buffer = new byte[16 * 1024];
        var characters = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        try
        {
            while (true)
            {
                var count = _output.Read(buffer, 0, buffer.Length);
                if (count <= 0) break;
                var charCount = decoder.GetChars(buffer, 0, count, characters, 0, flush: false);
                if (charCount > 0)
                    OutputReceived?.Invoke(new string(characters, 0, charCount));
            }
        }
        catch (IOException)
        {
            // Pipe closed: the pseudo console is gone.
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            // Never let the reader thread take TeamConnect down.
            System.Diagnostics.Debug.WriteLine($"Terminal output reader failed: {ex}");
        }
    }

    private void WaitForExit()
    {
        // Runs on its own thread: an exception here would end TeamConnect, so nothing may escape.
        // Dispose (closing the tab) releases the process handle concurrently; a released handle just means "closed".
        try
        {
            WaitForSingleObject(_processHandle, uint.MaxValue);
            var exitCode = GetExitCodeProcess(_processHandle, out var code) ? (int)code : -1;
            // Give the reader a moment for the last output, then close the console so the reader sees the end.
            Thread.Sleep(150);
            ClosePseudoConsoleOnce();
            if (!_disposed)
                Exited?.Invoke(exitCode);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Terminal exit watcher failed: {ex}");
        }
    }

    private void ClosePseudoConsoleOnce()
    {
        lock (_closeLock)
        {
            if (_pseudoConsoleClosed) return;
            _pseudoConsoleClosed = true;
        }
        ClosePseudoConsole(_pseudoConsole);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_processHandle.IsClosed && !_processHandle.IsInvalid)
                TerminateProcess(_processHandle, 1);
        }
        catch (ObjectDisposedException)
        {
        }
        // ClosePseudoConsole can block until output is drained; never do that on the UI thread.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                ClosePseudoConsoleOnce();
                _input.Dispose();
                _output.Dispose();
                _processHandle.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Terminal cleanup failed: {ex}");
            }
        });
    }

    /// <summary>Quotes one argument for the Windows command line (CommandLineToArgvW rules).</summary>
    internal static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
            return argument;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            if (character == '"')
            {
                quoted.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                quoted.Append('\\', backslashes).Append(character);
            }
            backslashes = 0;
        }
        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }

    private const int ExtendedStartupInfoPresent = 0x00080000;
    private const int CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private static readonly IntPtr ProcThreadAttributePseudoConsole = (IntPtr)0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved2Pointer, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, IntPtr attributes, int size);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr pseudoConsole);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(IntPtr pseudoConsole, Coord size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr pseudoConsole);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, int attributeCount, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributeList, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, int creationFlags, IntPtr environment, string? currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint exitCode);
}
