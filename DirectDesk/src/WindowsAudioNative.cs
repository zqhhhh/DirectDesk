using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DirectDesk
{
    internal enum WindowsAudioSource { System, Microphone }

    internal sealed class WindowsAudioDevice
    {
        internal readonly string Id, Name;
        internal readonly bool IsDefault;
        internal WindowsAudioDevice(string id, string name, bool isDefault) { Id = id; Name = name; IsDefault = isDefault; }
        public override string ToString() { return Name; }
    }

    // Signatures and interface order follow Windows SDK mmdeviceapi.idl and audioclient.idl.
    internal static class WindowsAudioNative
    {
        internal const uint Loopback = 0x00020000, AutoConvert = 0x80000000, DefaultSrcQuality = 0x08000000;
        internal const uint Silent = 2, Discontinuity = 1;
        internal static readonly Guid AudioClientId = typeof(IAudioClient).GUID;
        internal static readonly Guid CaptureClientId = typeof(IAudioCaptureClient).GUID;
        internal static readonly Guid RenderClientId = typeof(IAudioRenderClient).GUID;
        internal static readonly PropertyKey FriendlyName = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
        internal static readonly PropertyKey DeviceDescription = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
        internal static readonly PropertyKey InterfaceName = new PropertyKey("026e516e-b814-414b-83cd-856d6fef4822", 2);
        internal static readonly PropertyKey InstanceId = new PropertyKey("78c34fc8-104a-4aca-9ea4-524d52996e57", 256);

        [StructLayout(LayoutKind.Sequential)]
        internal struct PropertyKey
        {
            internal Guid Family; internal uint Id;
            internal PropertyKey(string family, uint id) { Family = new Guid(family); Id = id; }
        }
        // PROPVARIANT is 24 bytes on x64, with the data union at offset 8.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        internal struct PropertyValue { [FieldOffset(0)] internal ushort Type; [FieldOffset(8)] internal IntPtr Pointer; }
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropertyValue value);
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class EnumeratorClass { }
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, uint state, out IDeviceCollection collection);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice endpoint);
        }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint i, out IDevice endpoint);
        }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr activation, [MarshalAs(UnmanagedType.IUnknown)] out object value);
            [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
            [PreserveSig] int GetId(out IntPtr id);
            [PreserveSig] int GetState(out uint state);
        }
        [ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IEndpoint { [PreserveSig] int GetDataFlow(out int flow); }
        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropertyValue value);
        }
        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioClient
        {
            [PreserveSig] int Initialize(int mode, uint flags, long duration, long periodicity, IntPtr format, IntPtr session);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long duration);
            [PreserveSig] int GetCurrentPadding(out uint frames);
            [PreserveSig] int IsFormatSupported(int mode, IntPtr format, IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long standard, out long minimum);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr signal);
            [PreserveSig] int GetService(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }
        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, IntPtr devicePosition, IntPtr counter);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }
        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioRenderClient
        {
            [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
            [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
        }
        internal static IDeviceEnumerator Enumerator() { return (IDeviceEnumerator)new EnumeratorClass(); }
        internal static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
        internal static void Release(object obj) { if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
        internal static int Flow(WindowsAudioSource source)
        {
            if(source!=WindowsAudioSource.System && source!=WindowsAudioSource.Microphone) throw new ArgumentOutOfRangeException("source");
            return source == WindowsAudioSource.System ? 0 : 1;
        }
        private static int Role(WindowsAudioSource source) { return source == WindowsAudioSource.System ? 1 : 2; }
        internal static string Id(IDevice device)
        {
            IntPtr raw; Check(device.GetId(out raw));
            try { return Marshal.PtrToStringUni(raw); } finally { Marshal.FreeCoTaskMem(raw); }
        }
        internal static string Property(IPropertyStore store, PropertyKey key)
        {
            PropertyValue value; int hr = store.GetValue(ref key, out value);
            try { return hr >= 0 && value.Type == 31 && value.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(value.Pointer) : null; }
            finally { PropVariantClear(ref value); }
        }
        internal static string DefaultId(IDeviceEnumerator enumerator, WindowsAudioSource source)
        {
            IDevice endpoint; int result = enumerator.GetDefaultAudioEndpoint(Flow(source), Role(source), out endpoint);
            try { return result >= 0 && endpoint != null ? Id(endpoint) : null; } finally { Release(endpoint); }
        }
        internal static IDevice Open(IDeviceEnumerator enumerator, WindowsAudioSource source, string id)
        {
            IDevice device;
            if (string.IsNullOrEmpty(id)) Check(enumerator.GetDefaultAudioEndpoint(Flow(source), Role(source), out device));
            else Check(enumerator.GetDevice(id, out device));
            try
            {
                int flow; uint state; Check(((IEndpoint)device).GetDataFlow(out flow)); Check(device.GetState(out state));
                if (flow != Flow(source) || (state & 1) == 0) throw new InvalidOperationException("所选音频设备已断开，或设备类型不符。");
                return device;
            }
            catch { Release(device); throw; }
        }
        internal static void Visit(IDeviceEnumerator enumerator, WindowsAudioSource source, Action<IDevice> visit)
        {
            IDeviceCollection devices; Check(enumerator.EnumAudioEndpoints(Flow(source), 1, out devices));
            try
            {
                uint count; Check(devices.GetCount(out count));
                for (uint i = 0; i < count; i++)
                {
                    IDevice device; Check(devices.Item(i, out device));
                    try { visit(device); } finally { Release(device); }
                }
            }
            finally { Release(devices); }
        }
        internal static WindowsAudioDevice[] List(WindowsAudioSource source)
        {
            var result = new List<WindowsAudioDevice>(); var devices = Enumerator();
            try
            {
                string selected = DefaultId(devices, source);
                Visit(devices, source, endpoint => {
                    string id = Id(endpoint); IPropertyStore store;
                    Check(endpoint.OpenPropertyStore(0, out store));
                    try { result.Add(new WindowsAudioDevice(id, Property(store, FriendlyName) ?? id, string.Equals(selected,id,StringComparison.OrdinalIgnoreCase))); }
                    finally { Release(store); }
                });
                return result.ToArray();
            }
            finally { Release(devices); }
        }
        internal static IAudioClient Activate(IDevice device)
        {
            Guid iid = AudioClientId; object stream; Check(device.Activate(ref iid, 23, IntPtr.Zero, out stream));
            return (IAudioClient)stream;
        }
        internal static T Service<T>(IAudioClient client, Guid iid)
        {
            object obj; Check(client.GetService(ref iid,out obj)); return (T)obj;
        }
    }
}
