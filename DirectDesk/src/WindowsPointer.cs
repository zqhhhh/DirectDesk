using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace DirectDesk
{
    internal static class WindowsPointer
    {
        private const uint AbsoluteVirtualMove = 0x8000 | 0x4000 | 0x0001;
        private static readonly uint[] flags = { 0, 2, 4, 8, 16, 32, 64, 0x800 };
        private static readonly int inputSize = Marshal.SizeOf(typeof(Native.Input));

        internal static Native.Input Button(PointerAction action, int wheel)
        {
            return new Native.Input { Data = new Native.InputData { Mouse = new Native.MouseData {
                Flags=flags[(int)action], Data=action==PointerAction.Wheel ? wheel : 0 } } };
        }

        // Select the centre of the target pixel's interval in the 16-bit absolute input space.
        private static bool Normalize(int pixel, int start, int size, out int value)
        {
            long offset = (long)pixel-start;
            value=0;
            if (offset<0 || offset>=size) return false;
            value=(int)(((2*offset+1)*65536)/(2L*size));
            return ((long)value*size >> 16)==offset;
        }
        internal static bool AbsolutePacket(Rectangle desktop, Point target, PointerAction action, int wheel, out Native.Input packet)
        {
            packet=Button(action,wheel);
            int x,y;
            if (!Normalize(target.X,desktop.X,desktop.Width,out x) || !Normalize(target.Y,desktop.Y,desktop.Height,out y)) return false;
            packet.Data.Mouse.X=x; packet.Data.Mouse.Y=y; packet.Data.Mouse.Flags|=AbsoluteVirtualMove;
            return true;
        }
        internal static bool Place(PointerAction action, Point target, int wheel)
        {
            WinRect clip;
            if (!Native.GetClipCursor(out clip) || !clip.Bounds.Contains(target)) return false;
            // The process is PerMonitorV2. SetCursorPos takes physical desktop coordinates here.
            // Other mice and applications can move the shared cursor immediately after this call.
            if (action==PointerAction.Move && Native.SetCursorPos(target.X,target.Y)) return true;

            var desktop = new Rectangle(Native.GetSystemMetrics(76),Native.GetSystemMetrics(77),
                Native.GetSystemMetrics(78),Native.GetSystemMetrics(79));
            Native.Input packet;
            if (!AbsolutePacket(desktop,target,action,wheel,out packet))
            {
                // An exceptionally wide desktop can have physical pixels that have no 16-bit address.
                if (!desktop.Contains(target) || action==PointerAction.Move) return false;
                Point actual;
                if (!Native.SetCursorPos(target.X,target.Y) || !Native.GetCursorPos(out actual) || actual!=target) return false;
                packet=Button(action,wheel);
            }
            // Recheck the OS clipping area immediately before a click. Ordinary multi-monitor
            // clicks, releases and wheel events carry their own position in the same input record.
            if (!Native.GetClipCursor(out clip) || !clip.Bounds.Contains(target)) return false;
            return Native.SendInput(1,new[] { packet },inputSize)==1;
        }
    }
}
