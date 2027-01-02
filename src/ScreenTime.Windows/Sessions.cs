using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ScreenTime;

internal static class Sessions
{
    private const int Active = 0, Unlocked = 1, SessionInfoEx = 25;
    private const string Administrators = "S-1-5-32-544";

    internal static uint? EligibleConsole(SecurityIdentifier child)
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == uint.MaxValue || !WTSQueryUserToken(session, out var token))
            return null;
        using (token)
        using (var user = new WindowsIdentity(token.DangerousGetHandle()))
        {
            // Claims include deny-only groups, so a filtered administrator token is still recognized.
            if (user.User != child || user.Claims.Any(c => c.Value == Administrators))
                return null;
        }
        return IsUnlockedConsole(session) ? session : null;
    }

    private static bool IsUnlockedConsole(uint session)
    {
        if (session != WTSGetActiveConsoleSessionId() ||
            !WTSQuerySessionInformation(IntPtr.Zero, session, SessionInfoEx, out var buffer, out var size))
            return false;
        try
        {
            if (size < Marshal.SizeOf<SessionInfoPrefix>())
                return false;
            var info = Marshal.PtrToStructure<SessionInfoPrefix>(buffer);
            return info.Level == 1 && info.Id == session && info.State == Active && info.Flags == Unlocked;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    // The tray and lock screen run as the signed-in child, not SYSTEM.
    internal static SafeProcessHandle StartAsChild(uint session, string mode, string pipe)
    {
        if (!WTSQueryUserToken(session, out var token))
            throw new Win32Exception();
        using (token)
        {
            if (!CreateEnvironmentBlock(out var environment, token, false))
                throw new Win32Exception();
            try
            {
                var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Missing application path.");
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
                if (!CreateProcessAsUser(token, exe, new StringBuilder($"\"{exe}\" {mode} {pipe}"), IntPtr.Zero,
                        IntPtr.Zero, false, 0x400, environment, AppContext.BaseDirectory, ref startup, out var process))
                    throw new Win32Exception();
                // Keep the creation handle so the exit code is readable even if the process exits at once.
                CloseHandle(process.Thread);
                return new SafeProcessHandle(process.Process, true);
            }
            finally
            {
                DestroyEnvironmentBlock(environment);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfoPrefix
    {
        internal int Level;
        private readonly int alignment;
        internal uint Id;
        internal int State, Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string? Reserved, Desktop, Title;
        private readonly int x, y, xSize, ySize, xCount, yCount, fill, flags;
        private readonly ushort show, reservedSize;
        private readonly IntPtr reservedBytes, input, output, error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal IntPtr Process, Thread;
        internal int Id;
        private readonly int threadId;
    }

    [DllImport("kernel32")]
    internal static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("wtsapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int kind,
        out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32")]
    private static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("kernel32")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
    [DllImport("userenv", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv")]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application,
        System.Text.StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inherit,
        int flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo process);
}
