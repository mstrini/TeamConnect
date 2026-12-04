using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace TeamConnect.Client.Services;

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

    /// <summary>Reads the current user's saved TERMSRV credential without displaying or persisting its secret.</summary>
    public static (string UserName, string Password)? ReadRemoteDesktopCredential(string host)
    {
        foreach (var target in new[] { $"TERMSRV/{host}", $"TERMSRV/{host}:3389" })
        {
            if (!CredRead(target, CredentialTypeDomainPassword, 0, out var pointer)) continue;
            try
            {
                var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
                var userName = Marshal.PtrToStringUni(credential.UserName) ?? "";
                var password = credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0
                    ? ""
                    : Marshal.PtrToStringUni(credential.CredentialBlob, checked((int)credential.CredentialBlobSize / sizeof(char))) ?? "";
                return (userName, password);
            }
            finally
            {
                CredFree(pointer);
            }
        }
        return null;
    }
}
