using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace DirectDesk
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct WinRect
    {
        internal int Left, Top, Right, Bottom;
        internal Rectangle Bounds { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
    }

    // The GDI display name alone (e.g. DISPLAY2) can be reassigned. Pin the live
    // HMONITOR, monitor interface(s), physical desktop coordinates and rotation.
    internal sealed class WindowsMonitor
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfo
        {
            internal int Size;
            internal WinRect Monitor, Work;
            internal int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Device;
        }
        // DEVMODEW has a union of printer fields and display position/rotation at byte 76.
        [StructLayout(LayoutKind.Explicit, Size = 220)]
        private struct DisplayMode
        {
            [FieldOffset(68)] internal ushort Size;
            [FieldOffset(76)] internal int X;
            [FieldOffset(80)] internal int Y;
            [FieldOffset(84)] internal uint Rotation;
            [FieldOffset(172)] internal int Width;
            [FieldOffset(176)] internal int Height;
            internal Rectangle Bounds { get { return new Rectangle(X, Y, Width, Height); } }
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInterface
        {
            internal int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
            internal uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Key;
        }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsExW(string device, int index, ref DisplayMode mode, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string source, uint index, ref MonitorInterface info, uint flags);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDCW(string driver, string device, string port, IntPtr mode);
        [DllImport("gdi32.dll")] private static extern int GetClipBox(IntPtr dc, out WinRect clip);
        private static readonly int infoSize = Marshal.SizeOf(typeof(MonitorInfo));
        private static readonly int interfaceSize = Marshal.SizeOf(typeof(MonitorInterface));
        internal readonly string Device;
        internal readonly Rectangle Bounds;
        internal readonly bool Primary;
        private readonly IntPtr handle;
        private readonly uint rotation;
        private readonly string[] targets;

        internal WindowsMonitor(Forms.Screen screen)
        {
            Device = screen.DeviceName.TrimEnd('\0'); Primary = screen.Primary; Bounds = screen.Bounds;
            var mode = new DisplayMode { Size = 220 };
            if (!EnumDisplaySettingsExW(Device, -1, ref mode, 0) || !DesktopLayout.ValidBounds(new[] { mode.Bounds })) return;
            // EnumDisplaySettingsEx returns physical pixels even if a caller's thread is DPI-virtualized.
            Bounds = mode.Bounds; rotation = mode.Rotation;
            var center = new Point(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);
            handle = MonitorFromPoint(center, 0);
            targets = ActiveInterfaces();
        }

        private string[] ActiveInterfaces()
        {
            var ids = new List<string>();
            for (uint i = 0; i <= 32; i++)
            {
                var info = new MonitorInterface { Size = interfaceSize };
                if (!EnumDisplayDevicesW(Device, i, ref info, 1))
                {
                    ids.Sort(StringComparer.OrdinalIgnoreCase);
                    return ids.ToArray();
                }
                if ((info.Flags & 1) == 0) continue;
                // Some virtual outputs expose only an HMONITOR. Every available monitor
                // interface is still part of the authorization, including clone targets.
                if (string.IsNullOrEmpty(info.Id)) return null;
                ids.Add(info.Id);
            }
            return null;
        }
        internal bool IsCurrent()
        {
            if (handle == IntPtr.Zero || targets == null) return false;
            var info = new MonitorInfo { Size = infoSize };
            if (!GetMonitorInfoW(handle, ref info) || info.Monitor.Bounds != Bounds ||
                !string.Equals(Device, info.Device, StringComparison.OrdinalIgnoreCase)) return false;
            var mode = new DisplayMode { Size = 220 };
            if (!EnumDisplaySettingsExW(Device, -1, ref mode, 0) || mode.Bounds != Bounds || mode.Rotation != rotation) return false;
            var present = ActiveInterfaces();
            if (present == null || present.Length != targets.Length) return false;
            for (int i = 0; i < targets.Length; i++)
                if (!string.Equals(present[i], targets[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        internal IMonitorPixels Open()
        {
            if (!IsCurrent()) throw new InvalidOperationException("这块显示器已变化，请重新选择并开启共享。");
            return new Surface(Device, Bounds.Size);
        }

        private sealed class Surface : IMonitorPixels
        {
            private IntPtr dc;
            private readonly Rectangle source;
            private Dib staging;
            internal Surface(string device, Size size)
            {
                dc = CreateDCW(device, device, null, IntPtr.Zero);
                WinRect clip;
                // A named DC can use monitor-local or desktop coordinates. Only ever copy
                // its actual full monitor surface and reject an aggregate or partial DC.
                if (dc == IntPtr.Zero || GetClipBox(dc, out clip) != 2 || clip.Bounds.Size != size)
                {
                    Dispose();
                    throw new InvalidOperationException("无法打开已共享显示器的独立采集区域。");
                }
                source = clip.Bounds;
            }
            public void Copy(Dib target, Rectangle destination, bool fastScale)
            {
                if (staging == null && target.TryCopyFrom(dc, source, destination, fastScale)) return;
                // StretchBlt cannot cross certain GPU/device pairs. Stage only this
                // monitor's *scaled* pixels in a memory DC compatible with its own GPU.
                if (staging == null) staging = new Dib(destination.Size, dc);
                CopyAcrossDevices(staging, dc, source, target, destination, fastScale);
            }
            public void Dispose()
            {
                if (staging != null) { staging.Dispose(); staging = null; }
                if (dc != IntPtr.Zero) { Native.DeleteDC(dc); dc = IntPtr.Zero; }
            }
        }
        internal static unsafe void CopyAcrossDevices(Dib staging, IntPtr source, Rectangle sourceBounds, Dib target,
            Rectangle destination, bool fastScale)
        {
            if (destination.X < 0 || destination.Y < 0 || destination.Width != staging.Width || destination.Height != staging.Height ||
                destination.Width > target.Width - destination.X || destination.Height > target.Height - destination.Y)
                throw new ArgumentOutOfRangeException("destination");
            staging.CopyFrom(source, sourceBounds, fastScale);
            if (!Native.GdiFlush()) throw new InvalidOperationException("无法完成跨显卡屏幕采集。");
            long rowBytes = (long)staging.Width * 4;
            byte* src = (byte*)staging.Bits, dst = (byte*)target.Bits + (destination.Y * target.Width + destination.X) * 4;
            for (int y = 0; y < staging.Height; y++)
            {
                Buffer.MemoryCopy(src, dst, rowBytes, rowBytes);
                src += rowBytes; dst += target.Width * 4;
            }
        }
    }
}
