using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DirectDesk
{
    // Match the driver's standard VB-CABLE pair, independently of the user-editable endpoint label.
    internal static class WindowsAudioBridge
    {
        private static readonly WindowsAudioNative.PropertyKey HardwareIds = new WindowsAudioNative.PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 3);
        private static readonly WindowsAudioNative.PropertyKey Service = new WindowsAudioNative.PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 6);
        private static readonly WindowsAudioNative.PropertyKey Provider = new WindowsAudioNative.PropertyKey("a8b865dd-2e3d-4094-ad97-e593a70c75d6", 9);
        [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint device,string id,uint flags);
        [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Parent(out uint parent,uint child,uint flags);
        [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node,StringBuilder id,uint size,uint flags);
        [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)] private static extern uint CM_Get_DevNode_PropertyW(uint node,ref WindowsAudioNative.PropertyKey key,
            out uint type,[Out] byte[] value,ref uint size,uint flags);
        [ComImport,Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITopology
        {
            [PreserveSig] int GetConnectorCount(out uint count);
            [PreserveSig] int GetConnector(uint index,out IConnector connector);
        }
        [ComImport,Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IConnector
        {
            [PreserveSig] int GetConnectorType(out int type);
            [PreserveSig] int GetDataFlow(out int flow);
            [PreserveSig] int ConnectTo(IntPtr other);
            [PreserveSig] int Disconnect();
            [PreserveSig] int IsConnected(out int connected);
            [PreserveSig] int GetConnectedTo(out IConnector other);
            [PreserveSig] int GetConnectorIdConnectedTo(out IntPtr id);
            [PreserveSig] int GetDeviceIdConnectedTo(out IntPtr id);
        }
        private static bool Same(string a,string b) { return string.Equals(a,b,StringComparison.OrdinalIgnoreCase); }
        internal static bool StandardDriver(string hardware,string service,string provider)
        {
            return Same(service,"VBAudioVACMME") && Same(provider,"VB-Audio Software") && hardware != null &&
                hardware.Split('\0').Any(v => Same(v,"VBAudioVACWDM") || Same(v,@"ROOT\VBAudioVACWDM"));
        }
        internal static bool StandardEndpoint(string adapterName,string description,WindowsAudioSource source)
        {
            return Same(adapterName,"VB-Audio Virtual Cable") &&
                Same(description,source==WindowsAudioSource.System?"CABLE Input":"CABLE Output");
        }
        private static string Read(uint node, WindowsAudioNative.PropertyKey key, uint expected)
        {
            uint size = 0, type;
            CM_Get_DevNode_PropertyW(node, ref key, out type, null, ref size, 0);
            if (size < 2 || size > 32768 || (size & 1) != 0) return null;
            byte[] value = new byte[size];
            if (CM_Get_DevNode_PropertyW(node,ref key,out type,value,ref size,0) != 0 || type != expected || size > value.Length) return null;
            return Encoding.Unicode.GetString(value,0,(int)size).TrimEnd('\0');
        }
        private static string Ancestor(string instance)
        {
            uint node;
            if (string.IsNullOrEmpty(instance) || CM_Locate_DevNodeW(out node,instance,0) != 0) return null;
            for (int depth = 0; depth < 16; depth++)
            {
                string service = Read(node,Service,18);
                if (Same(service,"VBAudioVACMME") && StandardDriver(Read(node,HardwareIds,0x2012),service,Read(node,Provider,18)))
                {
                    var id = new StringBuilder(240);
                    return CM_Get_Device_IDW(node,id,(uint)id.Capacity,0) == 0 ? id.ToString() : null;
                }
                uint parent; if (CM_Get_Parent(out parent,node,0) != 0 || parent == node) break;
                node = parent;
            }
            return null;
        }
        private static string ConnectedAdapter(WindowsAudioNative.IDevice endpoint)
        {
            // Some endpoints sit under an SWD node without the adapter in its PnP parent chain.
            // The documented topology connector resolves the actual neighboring device, without decoding opaque endpoint IDs.
            Guid iid=typeof(ITopology).GUID;object topology;
            if(endpoint.Activate(ref iid,23,IntPtr.Zero,out topology)<0 || topology==null)return null;
            try
            {
                IConnector connector;
                if(((ITopology)topology).GetConnector(0,out connector)<0 || connector==null)return null;
                try
                {
                    IntPtr raw;if(connector.GetDeviceIdConnectedTo(out raw)<0 || raw==IntPtr.Zero)return null;
                    string id;try{id=Marshal.PtrToStringUni(raw);}finally{Marshal.FreeCoTaskMem(raw);}
                    var devices=WindowsAudioNative.Enumerator();WindowsAudioNative.IDevice adapter=null;
                    try
                    {
                        if(devices.GetDevice(id,out adapter)<0 || adapter==null) return null;
                        WindowsAudioNative.IPropertyStore store;
                        if(adapter.OpenPropertyStore(0,out store)<0) return null;
                        try{return Ancestor(WindowsAudioNative.Property(store,WindowsAudioNative.InstanceId));}
                        finally{WindowsAudioNative.Release(store);}
                    }
                    finally{WindowsAudioNative.Release(adapter);WindowsAudioNative.Release(devices);}
                }
                finally{WindowsAudioNative.Release(connector);}
            }
            finally{WindowsAudioNative.Release(topology);}
        }
        internal static string Adapter(WindowsAudioNative.IDevice endpoint,WindowsAudioSource source,bool anyRenderPin=false)
        {
            WindowsAudioNative.IPropertyStore store;
            if (endpoint.OpenPropertyStore(0,out store) < 0) return null;
            try
            {
                // These are adapter / driver-supplied endpoint properties. PKEY_Device_FriendlyName is only a UI label.
                string name=WindowsAudioNative.Property(store,WindowsAudioNative.InterfaceName);
                if(!Same(name,"VB-Audio Virtual Cable"))return null;
                if(!anyRenderPin && !StandardEndpoint(name,WindowsAudioNative.Property(store,WindowsAudioNative.DeviceDescription),source))return null;
                string instance = WindowsAudioNative.Property(store,WindowsAudioNative.InstanceId);
                return Ancestor(instance) ?? Ancestor(@"SWD\MMDEVAPI\" + WindowsAudioNative.Id(endpoint)) ?? ConnectedAdapter(endpoint);
            }
            finally { WindowsAudioNative.Release(store); }
        }
        internal static string Find(string expected)
        {
            var devices = WindowsAudioNative.Enumerator();
            try
            {
                var render = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                var capture = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
                WindowsAudioNative.Visit(devices,WindowsAudioSource.System,ep => {
                    string adapter = Adapter(ep,WindowsAudioSource.System);
                    if (adapter != null) render.Add(WindowsAudioNative.Id(ep),adapter);
                });
                WindowsAudioNative.Visit(devices,WindowsAudioSource.Microphone,ep => {
                    string adapter = Adapter(ep,WindowsAudioSource.Microphone);
                    if (adapter != null) { int count; capture.TryGetValue(adapter,out count); capture[adapter] = count + 1; }
                });
                return Paired(render,capture,expected);
            }
            finally { WindowsAudioNative.Release(devices); }
        }
        internal static string Paired(Dictionary<string,string> render,Dictionary<string,int> capture,string expected)
        {
            var matches = render.Where(p => capture.ContainsKey(p.Value) && capture[p.Value] == 1 &&
                render.Values.Count(v => Same(v,p.Value)) == 1 && (expected == null || Same(p.Key,expected))).ToArray();
            return matches.Length == 1 ? matches[0].Key : null;
        }
    }
}
