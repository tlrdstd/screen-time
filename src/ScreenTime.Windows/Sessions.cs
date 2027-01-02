using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ScreenTime;

internal static class Sessions
{
    private const int Active = 0, Unlocked = 1, SessionInfoEx = 25, TokenSessionId = 12;
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    internal static uint? EligibleConsole(SecurityIdentifier child)
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == uint.MaxValue || !WTSQueryUserToken(session, out var token))
            return null;
        using (token)
        using (var user = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (user.User != child || !IsNonAdministrator(token))
                return null;
        }
        return IsUnlockedConsole(session) ? session : null;
    }

    private static bool IsNonAdministrator(SafeAccessTokenHandle token)
    {
        // Inspect raw groups because WindowsIdentity.Groups omits deny-only administrator groups.
        GetTokenInformation(token, 2, IntPtr.Zero, 0, out var size);
        if (size < sizeof(int))
            return false;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, 2, buffer, size, out _))
                return false;
            var count = Marshal.ReadInt32(buffer);
            var offset = Marshal.OffsetOf<GroupList>(nameof(GroupList.First)).ToInt32();
            var entrySize = Marshal.SizeOf<Group>();
            if (count <= 0 || count > (size - offset) / entrySize)
                return false;
            for (var i = 0; i < count; i++)
                if (new SecurityIdentifier(Marshal.ReadIntPtr(buffer, offset + i * entrySize)) == Administrators)
                    return false;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static bool IsUnlockedConsole(uint session)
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

    internal static double AwakeSeconds()
    {
        if (!QueryUnbiasedInterruptTime(out var ticks))
            throw new Win32Exception();
        return ticks / 10_000_000d;
    }

    internal static SafeProcessHandle StartHelper(uint session, string pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!DuplicateTokenEx(identity.AccessToken, 0x02000000, IntPtr.Zero, 2, 1, out var primary))
            throw new Win32Exception();
        using (primary)
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Missing application path.");
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
            if (!SetTokenInformation(primary, TokenSessionId, ref session, sizeof(uint)) ||
                !CreateProcessAsUser(primary, exe, new StringBuilder($"\"{exe}\" --helper {pipe}"), IntPtr.Zero,
                    IntPtr.Zero, false, 0x08000000, IntPtr.Zero, AppContext.BaseDirectory,
                    ref startup, out var process))
                throw new Win32Exception();
            // Keep the creation handle so the exit code is readable even if the process exits at once.
            CloseHandle(process.Thread);
            return new SafeProcessHandle(process.Process, true);
        }
    }

    // The tray runs as the signed-in child, not SYSTEM, because it shows ordinary windows on the child's desktop.
    internal static SafeProcessHandle StartTray(uint session, string pipe)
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
                if (!CreateProcessAsUser(token, exe, new StringBuilder($"\"{exe}\" --tray {pipe}"), IntPtr.Zero,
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
    private struct GroupList { internal uint Count; internal Group First; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Group { internal IntPtr Sid; internal uint Attributes; }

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
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong time);
    [DllImport("kernel32")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
    [DllImport("advapi32", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer,
        int length, out int required);
    [DllImport("advapi32", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes,
        int impersonation, int type, out SafeAccessTokenHandle duplicate);
    [DllImport("advapi32", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, ref uint value, int length);
    [DllImport("userenv", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv")]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application,
        System.Text.StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inherit,
        int flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo process);
}
