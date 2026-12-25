using System.Runtime.InteropServices;

namespace DeskShelf;

internal sealed record SoundOutput(string Id, string Name);

/// <summary><see cref="Current"/> is the output in use, or null when there is none. <see cref="Level"/> runs from 0 to 1.</summary>
internal sealed record SoundState(string? Current, double Level, bool Muted, IReadOnlyList<SoundOutput> Outputs);

/// <summary>Calls to a driver, one at a time and off the UI thread, in the order they were asked for.
/// A stuck one holds up its own kind and uses no further threads.</summary>
internal sealed class Lane
{
    private Task _last = Task.CompletedTask;
    private int _waiting;

    public Task<T> Run<T>(Func<T> work)
    {
        lock (this)
        {
            // Behind a driver that has hung for hours there must not be an ever longer queue.
            if (Volatile.Read(ref _waiting) >= 8) return Task.FromException<T>(new TimeoutException());
            Interlocked.Increment(ref _waiting);
            var next = _last.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            next.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // the caller may have given up
            next.ContinueWith(_ => Interlocked.Decrement(ref _waiting), TaskContinuationOptions.ExecuteSynchronously);
            _last = next;
            return next;
        }
    }

    /// <summary>A change. One that waited behind a stuck call is dropped: applied minutes later it would be a surprise.</summary>
    public Task<T> Change<T>(Func<T> work)
    {
        var asked = Environment.TickCount64;
        return Run(() => Environment.TickCount64 - asked < 2000 ? work() : throw new TimeoutException());
    }

    public Task Change(Action work) => Change(() => { work(); return true; });
}

/// <summary>
/// Windows' own sound outputs and their volume (Core Audio). Changes name the output they are for, so one that
/// arrives after the headphones were pulled out is never applied to the speakers. The members can be replaced,
/// so tests never touch the computer's sound.
/// </summary>
internal static class Sound
{
    private static readonly Lane Calls = new();

    public static Func<Task<SoundState>> Read = () => Calls.Run(ReadReal);
    public static Func<string, double, Task> SetLevel = (id, level) => Calls.Change(() => On(id, volume =>
    {
        var none = Guid.Empty;
        if (double.IsFinite(level)) volume.SetMasterVolumeLevelScalar((float)Math.Clamp(level, 0, 1), ref none);
    }));
    public static Func<string, bool, Task> SetMute = (id, muted) => Calls.Change(() => On(id, volume =>
    {
        var none = Guid.Empty;
        volume.SetMute(muted, ref none);
    }));
    /// <summary>Makes an output the one in use. False or a failure means Windows would not.</summary>
    public static Func<string, Task<bool>> Use = id => Calls.Change(() => UseReal(id));
    public static Action OpenSettings = () =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }); }
        catch (Exception e) { Log.Write($"launch failed: {e.GetType().Name} {e.HResult:X8}"); }
    };

    private const int Render = 0, Active = 1, NotFound = unchecked((int)0x80070490);
    private const int Console = 0, Multimedia = 1, Communications = 2;

    private static SoundState ReadReal()
    {
        var all = (IMMDeviceEnumerator)new DeviceEnumerator();
        IMMDeviceCollection? list = null;
        IMMDevice? current = null;
        IAudioEndpointVolume? volume = null;
        try
        {
            all.EnumAudioEndpoints(Render, Active, out list);
            list.GetCount(out var count);
            var outputs = new List<SoundOutput>();
            for (var i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    list.Item(i, out device);
                    device.GetId(out var id);
                    outputs.Add(new SoundOutput(id, Name(device)));
                }
                catch (COMException) { } // unplugged while being listed
                finally { Free(device); }
            }
            outputs = outputs.OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o.Id).ToList();
            var found = all.GetDefaultAudioEndpoint(Render, Multimedia, out current);
            if (found == NotFound) return new SoundState(null, 0, false, outputs);
            Marshal.ThrowExceptionForHR(found);
            current!.GetId(out var chosen);
            volume = Volume(current);
            volume.GetMasterVolumeLevelScalar(out var level);
            volume.GetMute(out var muted);
            return new SoundState(chosen, level, muted, outputs);
        }
        finally
        {
            Free(volume);
            Free(current);
            Free(list);
            Free(all);
        }
    }

    private static void On(string id, Action<IAudioEndpointVolume> change)
    {
        var all = (IMMDeviceEnumerator)new DeviceEnumerator();
        IMMDevice? device = null;
        IAudioEndpointVolume? volume = null;
        try
        {
            all.GetDevice(id, out device);
            device.GetState(out var state);
            if (state != Active) throw new InvalidOperationException("output gone");
            volume = Volume(device);
            change(volume);
        }
        finally
        {
            Free(volume);
            Free(device);
            Free(all);
        }
    }

    // Windows has no public way to choose the output; this is what its own volume tools use.
    private static bool UseReal(string id)
    {
        var all = (IMMDeviceEnumerator)new DeviceEnumerator();
        IMMDevice? device = null;
        object? policy = null;
        try
        {
            all.GetDevice(id, out device);
            device.GetState(out var state);
            if (state != Active) return false;
            var (was, calls) = (Default(all, Multimedia), Default(all, Communications));
            policy = new PolicyConfig();
            var config = (IPolicyConfig)policy;
            config.SetDefaultEndpoint(id, Console);
            config.SetDefaultEndpoint(id, Multimedia);
            // A separate headset chosen for calls stays chosen.
            if (calls == was) config.SetDefaultEndpoint(id, Communications);
            return Default(all, Multimedia) == id;
        }
        finally
        {
            Free(policy);
            Free(device);
            Free(all);
        }
    }

    /// <summary>Whether Windows still offers the way to choose an output. Changes nothing.</summary>
    internal static bool CanSwitch()
    {
        var policy = new PolicyConfig();
        try { return policy is IPolicyConfig; }
        finally { Free(policy); }
    }

    private static string? Default(IMMDeviceEnumerator all, int role)
    {
        if (all.GetDefaultAudioEndpoint(Render, role, out var device) != 0 || device is null) return null;
        try
        {
            device.GetId(out var id);
            return id;
        }
        finally { Free(device); }
    }

    private static IAudioEndpointVolume Volume(IMMDevice device)
    {
        var kind = typeof(IAudioEndpointVolume).GUID;
        device.Activate(ref kind, 23, IntPtr.Zero, out var volume);
        return (IAudioEndpointVolume)volume;
    }

    private static string Name(IMMDevice device)
    {
        device.OpenPropertyStore(0, out var store);
        var key = new PropertyKey { Set = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 }; // the friendly name
        var value = default(PropVariant);
        try
        {
            store.GetValue(ref key, out value);
            return value.Kind == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : "";
        }
        finally
        {
            PropVariantClear(ref value);
            Free(store);
        }
    }

    private static void Free(object? o)
    {
        if (o is not null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Set; public int Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Kind, R1, R2, R3; public IntPtr Pointer, Rest; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class DeviceEnumerator { }
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] private class PolicyConfig { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        void GetCount(out int count);
        void Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid kind, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object made);
        void OpenPropertyStore(int access, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    // The order of the methods is the interface: unused ones hold their places.
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out int count);
        void SetMasterVolumeLevel(float decibels, ref Guid context);
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float decibels);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(int channel, float decibels, ref Guid context);
        void SetChannelVolumeLevelScalar(int channel, float level, ref Guid context);
        void GetChannelVolumeLevel(int channel, out float decibels);
        void GetChannelVolumeLevelScalar(int channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }
}
