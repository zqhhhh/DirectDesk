using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace DirectDesk
{
    // Standard Windows cursor roles can be drawn by the viewer. An application-specific cursor stays in the image.
    internal sealed class StockCursor
    {
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr LoadCursorW(IntPtr instance,IntPtr name);
        private static readonly int[] resources = { 32512,32513,32514,32515,32516,32642,32643,32644,32645,32646,32648,32649,32650,32651 };
        private static readonly System.Windows.Input.Cursor[] pointers = { Cursors.Arrow,Cursors.IBeam,Cursors.Wait,Cursors.Cross,Cursors.UpArrow,
            Cursors.SizeNWSE,Cursors.SizeNESW,Cursors.SizeWE,Cursors.SizeNS,Cursors.SizeAll,Cursors.No,Cursors.Hand,Cursors.AppStarting,Cursors.Help };
        private static readonly StockCursor[] stock = Load();
        internal readonly IntPtr Handle;
        internal readonly System.Windows.Input.Cursor Pointer;
        internal readonly int Width,Height,HotX,HotY;
        private StockCursor(IntPtr handle,System.Windows.Input.Cursor pointer)
        {
            Handle=handle; Pointer=pointer;
            using (var cursor=new System.Windows.Forms.Cursor(handle))
            {
                var size=cursor.Size; var hot=cursor.HotSpot;
                Width=Math.Max(1,size.Width); Height=Math.Max(1,size.Height); HotX=hot.X; HotY=hot.Y;
            }
        }
        private static StockCursor[] Load()
        {
            var items=new StockCursor[resources.Length];
            for(int i=0;i<items.Length;i++)
            {
                var handle=LoadCursorW(IntPtr.Zero,new IntPtr(resources[i]));
                if(handle!=IntPtr.Zero) items[i]=new StockCursor(handle,pointers[i]);
            }
            return items;
        }
        internal static byte Role(IntPtr handle)
        {
            for(int i=0;i<stock.Length;i++) if(stock[i]!=null && stock[i].Handle==handle) return (byte)(i+1);
            return CursorState.InFrame;
        }
        internal static StockCursor Get(byte role) { return role>=1 && role<=stock.Length ? stock[role-1] : null; }
        internal static bool Known(byte role) { return role>=1 && role<=resources.Length; }
    }

    internal struct CursorState
    {
        internal const long Probe=long.MinValue+3;
        internal const byte Hidden=0, InFrame=255;
        internal byte Role;
        internal ushort X,Y;
        internal int Width,Height,Applied;
        internal bool Separate { get { return Role!=InFrame; } }
        internal static CursorState Capture(Display display)
        {
            var info=new Native.CursorInfo { Size=Marshal.SizeOf(typeof(Native.CursorInfo)) };
            if(!Native.GetCursorInfo(ref info)) return new CursorState { Width=display.Bounds.Width,Height=display.Bounds.Height,Role=InFrame };
            return At(display,info.Position,(info.Flags&3)==1 ? StockCursor.Role(info.Handle) : Hidden);
        }
        internal static CursorState At(Display display,Point physical,byte role)
        {
            var bounds=display.Bounds;
            var state=new CursorState { Width=bounds.Width,Height=bounds.Height };
            if(role==Hidden || !display.Contains(physical)) return state;
            state.Role=role;
            state.X=Normalize(physical.X-bounds.Left,bounds.Width);
            state.Y=Normalize(physical.Y-bounds.Top,bounds.Height);
            return state;
        }
        internal static ushort Normalize(int coordinate,int size)
        { return size<=1 ? (ushort)0 : (ushort)Math.Round(coordinate*65535.0/(size-1)); }
        internal bool Same(CursorState other)
        { return Role==other.Role && X==other.X && Y==other.Y && Width==other.Width && Height==other.Height && Applied==other.Applied; }
        internal byte[] Encode()
        {
            var sample=this;
            return Packet.Make(w=>{ w.Write(sample.Role); w.Write(sample.X); w.Write(sample.Y); w.Write(sample.Width); w.Write(sample.Height); w.Write(sample.Applied); });
        }
        internal static CursorState Decode(byte[] data)
        {
            Packet.Check(data.Length==17);
            using(var r=Packet.Reader(data))
            {
                var state=new CursorState { Role=r.ReadByte(),X=r.ReadUInt16(),Y=r.ReadUInt16(),Width=r.ReadInt32(),Height=r.ReadInt32(),Applied=r.ReadInt32() };
                Packet.Check((state.Role==InFrame || state.Role==Hidden || StockCursor.Known(state.Role)) &&
                    state.Width>0 && state.Width<=65536 && state.Height>0 && state.Height<=65536 && state.Applied>=0);
                return state;
            }
        }
    }
}
