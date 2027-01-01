using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ScreenTime;

internal sealed class Desktop : SafeHandleZeroOrMinusOneIsInvalid
{
    private const uint ReadObjects = 1, Switch = 0x100;
    private Desktop() : base(true) { }

    protected override bool ReleaseHandle() => CloseDesktop(handle);

    internal static Desktop Create(string name)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor("D:P(A;;GA;;;SY)", 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            var attributes = new Attributes { Length = Marshal.SizeOf<Attributes>(), Descriptor = descriptor };
            var desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x01FF, ref attributes);
            if (desktop.IsInvalid || !SetThreadDesktop(desktop))
            {
                var error = new Win32Exception();
                desktop.Dispose();
                throw error;
            }
            return desktop;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    internal static Desktop OpenDefault()
    {
        var desktop = OpenDesktop("Default", 0, false, Switch);
        if (!desktop.IsInvalid)
            return desktop;
        var error = new Win32Exception();
        desktop.Dispose();
        throw error;
    }

    internal static string? InputName()
    {
        using var input = OpenInputDesktop(0, false, ReadObjects);
        if (input.IsInvalid)
            return null;
        var name = new StringBuilder(256);
        return GetUserObjectInformation(input, 2, name, name.Capacity * sizeof(char), out _)
            ? name.ToString() : null;
    }

    internal void Activate()
    {
        if (!SwitchDesktop(this))
            throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        private readonly int inherit;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Desktop CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags,
        uint access, ref Attributes attributes);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Desktop OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)]
    private static extern Desktop OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)]
    private static extern bool SetThreadDesktop(Desktop desktop);
    [DllImport("user32", SetLastError = true)]
    private static extern bool SwitchDesktop(Desktop desktop);
    [DllImport("user32", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(Desktop desktop, int index, StringBuilder information,
        int bytes, out int required);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl,
        uint revision, out IntPtr descriptor, IntPtr size);
    [DllImport("kernel32")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
