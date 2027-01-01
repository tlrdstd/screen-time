using System.Runtime.InteropServices;

namespace ScreenTime;

internal sealed class AudioMute : IDisposable
{
    private List<(IEndpointVolume Volume, bool WasMuted)>? endpoints;

    internal void Mute()
    {
        if (endpoints is not null)
            return;
        endpoints = [];
        var type = Type.GetTypeFromCLSID(new("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)!;
        var enumerator = (IDeviceEnumerator)Activator.CreateInstance(type)!;
        try
        {
            enumerator.EnumAudioEndpoints(0, 1, out var collection);
            try
            {
                collection.GetCount(out var count);
                for (uint i = 0; i < count; i++)
                {
                    collection.Item(i, out var device);
                    try
                    {
                        var iid = typeof(IEndpointVolume).GUID;
                        device.Activate(ref iid, 23, IntPtr.Zero, out var instance);
                        var volume = (IEndpointVolume)instance;
                        bool wasMuted;
                        try { volume.GetMute(out wasMuted); }
                        catch (COMException)
                        {
                            Marshal.ReleaseComObject(volume);
                            throw;
                        }
                        endpoints.Add((volume, wasMuted));
                        if (!wasMuted)
                            volume.SetMute(true, IntPtr.Zero);
                    }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(collection); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    internal void Restore()
    {
        if (endpoints is not { } muted)
            return;
        endpoints = null;
        foreach (var (volume, wasMuted) in muted)
        {
            try { volume.SetMute(wasMuted, IntPtr.Zero); }
            catch (COMException e) { Program.Log($"Could not restore an audio endpoint: {e.Message}"); }
            finally { Marshal.ReleaseComObject(volume); }
        }
    }

    public void Dispose() => Restore();

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint states, out IDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-C0A69DDA4ABB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr activation, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEndpointVolume
    {
        void Reserved1();
        void Reserved2();
        void Reserved3();
        void Reserved4();
        void Reserved5();
        void Reserved6();
        void Reserved7();
        void Reserved8();
        void Reserved9();
        void Reserved10();
        void Reserved11();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr eventContext);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
