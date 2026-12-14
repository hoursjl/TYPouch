using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace TYPouch.FlyingMouse.InputHost;

internal static class AdministratorInputPipe
{
    // Opening the pipe also requires FILE_READ_ATTRIBUTES. Keep instance creation out of this grant.
    private const string LogonPipeAccess = "0x00100083";

    internal static SecurityIdentifier? GetLogonSid(SafeAccessTokenHandle token)
    {
        const int tokenLogonSid = 28;
        GetTokenInformation(token, tokenLogonSid, IntPtr.Zero, 0, out int required);
        if (required <= 0 || required > 1024) return null;
        IntPtr buffer = Marshal.AllocHGlobal(required);
        try
        {
            // WindowsIdentity.Groups omits groups marked as logon IDs.
            if (!GetTokenInformation(token, tokenLogonSid, buffer, required, out _) || Marshal.ReadInt32(buffer) != 1)
                return null;
            IntPtr sid = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return sid == IntPtr.Zero ? null : new SecurityIdentifier(sid);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static NamedPipeServerStream Create(SecurityIdentifier user, SecurityIdentifier logon, int session)
    {
        // The medium label admits the unelevated relay from this logon.
        string descriptor = $"O:BAG:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;{LogonPipeAccess};;;{logon.Value})S:(ML;;NW;;;ME)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(descriptor, 1, out var nativeDescriptor, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = nativeDescriptor };
            string name = $@"\\.\pipe\TYPouch.FlyingMouse.InputHost.v1.{user.Value}.{session}";
            const uint duplexOverlappedFirstInstance = 0x40080003;
            const uint rejectRemoteClients = 8;
            var handle = CreateNamedPipe(name, duplexOverlappedFirstInstance, rejectRemoteClients, 1, 4096, 4096, 0, ref security);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try { return new(PipeDirection.InOut, true, false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(nativeDescriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        internal int Inherit;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        IntPtr information, int size, out int required);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string descriptor, uint revision, out IntPtr result, IntPtr size);
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint instances,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
