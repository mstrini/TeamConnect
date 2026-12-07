using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace TeamConnect.Client.Services;

/// <summary>
/// Looks up Remote Desktop credentials saved in the Windows Credential Manager (TERMSRV/&lt;host&gt;, e.g. via cmdkey /add).
/// These are "domain password" credentials: Windows hands only the user name to applications, never the password.
/// The password is used by Windows itself (CredSSP in the RDP client) when it signs in, if policy allows delegating
/// saved credentials to that computer. TeamConnect therefore only takes over the user name.
/// </summary>
internal static class WindowsCredentialStore
{
    private const uint CredentialTypeDomainPassword = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr credential);

    /// <summary>The user name of the current user's saved TERMSRV credential for the host, or null if there is none.</summary>
    public static string? ReadRemoteDesktopUserName(string host)
    {
        foreach (var target in new[] { $"TERMSRV/{host}", $"TERMSRV/{host}:3389" })
        {
            if (!CredRead(target, CredentialTypeDomainPassword, 0, out var pointer)) continue;
            try
            {
                var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
                return Marshal.PtrToStringUni(credential.UserName) ?? "";
            }
            finally
            {
                CredFree(pointer);
            }
        }
        return null;
    }
}
