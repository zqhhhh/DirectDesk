using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Forms = System.Windows.Forms;

namespace DirectDesk
{
    internal static class DesktopLayout
    {
        internal static bool ValidBounds(Rectangle[] bounds)
        {
            if (bounds == null || bounds.Length == 0 || bounds.Length > 32) return false;
            int left = int.MaxValue, top = int.MaxValue;
            long right = int.MinValue, bottom = int.MinValue;
            for (int i = 0; i < bounds.Length; i++)
            {
                var rect = bounds[i];
                long endX = (long)rect.X + rect.Width, endY = (long)rect.Y + rect.Height;
                if (rect.Width <= 0 || rect.Height <= 0 || endX > int.MaxValue || endY > int.MaxValue) return false;
                left = Math.Min(left, rect.X); top = Math.Min(top, rect.Y);
                right = Math.Max(right, endX); bottom = Math.Max(bottom, endY);
                for (int j = 0; j < i; j++) if (rect.IntersectsWith(bounds[j])) return false;
            }
            return right - left <= 65536 && bottom - top <= 65536;
        }

        // Project shared edges once with the same rounding for both neighboring screens.
        // The complementary horizontal bands form the black mask, including internal holes.
        internal sealed class Projection
        {
            internal readonly Rectangle[] Areas;
            private readonly Rectangle[] gaps;
            internal Projection(Rectangle desktop, Rectangle[] monitors, Size target)
            {
                Areas = monitors.Select(r => Rectangle.FromLTRB(
                    Scale(r.Left - desktop.Left, desktop.Width, target.Width), Scale(r.Top - desktop.Top, desktop.Height, target.Height),
                    Scale(r.Right - desktop.Left, desktop.Width, target.Width), Scale(r.Bottom - desktop.Top, desktop.Height, target.Height))).ToArray();
                var holes = new List<Rectangle>();
                var boundaries = Areas.SelectMany(r => new[] { r.Top, r.Bottom }).Concat(new[] { 0, target.Height }).Distinct().OrderBy(y => y).ToArray();
                for (int i = 1; i < boundaries.Length; i++)
                {
                    int top = boundaries[i - 1], bottom = boundaries[i], x = 0;
                    foreach (var area in Areas.Where(r => r.Width > 0 && r.Top <= top && r.Bottom >= bottom).OrderBy(r => r.Left))
                    {
                        if (x < area.Left) holes.Add(Rectangle.FromLTRB(x, top, area.Left, bottom));
                        x = area.Right;
                    }
                    if (x < target.Width) holes.Add(Rectangle.FromLTRB(x, top, target.Width, bottom));
                }
                gaps = holes.ToArray();
            }
            private static int Scale(int coordinate, int source, int target)
            { return (int)(((long)coordinate * target + source / 2) / source); }
            internal void MaskGaps(Dib target)
            {
                const uint blackness = 0x00000042;
                foreach (var gap in gaps)
                    if (!Native.PatBlt(target.DC, gap.X, gap.Y, gap.Width, gap.Height, blackness))
                        throw new InvalidOperationException("无法遮住未共享的屏幕区域。");
            }
        }
    }

    // Each source is opened for one approved physical output. It never receives the
    // virtual desktop's bounding rectangle as a screen-capture request.
    internal interface IMonitorPixels : IDisposable
    {
        void Copy(Dib target, Rectangle destination, bool fastScale);
    }

    internal sealed class Display
    {
        internal readonly string Device;
        internal readonly Rectangle Bounds;
        private readonly bool primary;
        private readonly Display[] parts;
        private readonly Func<bool> current;
        private readonly Func<IMonitorPixels> open;
        private int expired;
        internal bool IsOverview { get { return parts.Length > 1; } }

        internal Display(Forms.Screen screen) : this(new WindowsMonitor(screen)) { }
        private Display(WindowsMonitor monitor) : this(monitor.Device, monitor.Bounds, monitor.Primary, monitor.IsCurrent, monitor.Open) { }
        internal Display(string device, Rectangle bounds, bool isPrimary, Func<bool> isCurrent, Func<IMonitorPixels> openPixels)
        {
            Device = device; Bounds = bounds; primary = isPrimary;
            current = isCurrent; open = openPixels; parts = new[] { this };
        }
        private Display(Display[] selected)
        {
            parts = selected;
            Bounds = selected.Select(d => d.Bounds).Aggregate(Rectangle.Union);
            Device = "DirectDesk.Overview";
        }
        internal static Display Overview(IEnumerable<Display> explicitlyShared)
        {
            if (explicitlyShared == null) return null;
            var members = explicitlyShared.Take(33).ToArray();
            if (members.Length < 2 || members.Length > 32 || members.Any(d => d == null || d.IsOverview || string.IsNullOrWhiteSpace(d.Device)) ||
                members.Select(d => d.Device).Distinct(StringComparer.OrdinalIgnoreCase).Count() != members.Length ||
                !DesktopLayout.ValidBounds(members.Select(d => d.Bounds).ToArray()) || members.Any(d => !d.Available())) return null;
            return new Display(members);
        }
        public override string ToString()
        {
            string name = IsOverview ? "全部已共享屏幕" : Device.Replace(@"\\.\DISPLAY", "显示器 ") + (primary ? "（主屏）" : "");
            return name + "   ·   " + Bounds.Width + " × " + Bounds.Height;
        }
        internal bool Available()
        {
            foreach (var part in parts) if (!part.StillShared()) return false;
            return true;
        }
        private bool StillShared()
        {
            if (Volatile.Read(ref expired) != 0) return false;
            if (!current()) Interlocked.Exchange(ref expired, 1);
            return Volatile.Read(ref expired) == 0;
        }
        internal bool Contains(Point point)
        {
            foreach (var part in parts) if (part.Bounds.Contains(point)) return true;
            return false;
        }
        internal bool ContainsPointer(ushort x, ushort y)
        {
            Point point;
            return TryMapPointer(x, y, out point);
        }
        internal bool TryMapPointer(ushort x, ushort y, out Point point)
        {
            point = new Point(Bounds.X + (int)(((long)x * (Bounds.Width - 1) + 32767) / 65535),
                Bounds.Y + (int)(((long)y * (Bounds.Height - 1) + 32767) / 65535));
            return Contains(point);
        }
        internal CursorState SampleCursor()
        {
            RequireCurrent();
            return CursorState.Capture(this);
        }
        private void RequireCurrent()
        {
            if (!Available()) throw new InvalidOperationException("远端已共享的显示器发生变化，请重新开启共享。");
        }
        internal IFrames Create(Quality quality) { return Create(quality, true); }
        internal IFrames Create(Quality quality, bool includePointer)
        { return Create(quality, Native.InteractiveDesktop, includePointer ? (Action<Dib>)DrawPointer : null); }
        internal IFrames Create(Quality quality, Func<bool> unlocked, Action<Dib> pointer)
        { return new DisplayFrames(this, quality, unlocked, pointer); }

        private sealed class DisplayFrames : IFrames
        {
            private readonly Display display;
            private readonly Func<bool> unlocked;
            private readonly Action<Dib> pointer;
            private readonly bool fast;
            private readonly DesktopLayout.Projection projection;
            private readonly IMonitorPixels[] sources;
            private FrameEncoder frames;
            internal DisplayFrames(Display d, Quality quality, Func<bool> interactive, Action<Dib> cursor)
            {
                display = d; unlocked = interactive; pointer = cursor; fast = quality == Quality.All[0];
                var size = quality.SizeFor(d.Bounds.Size);
                projection = new DesktopLayout.Projection(d.Bounds, d.parts.Select(p => p.Bounds).ToArray(), size);
                sources = new IMonitorPixels[d.parts.Length];
                try
                {
                    Check();
                    for (int i = 0; i < sources.Length; i++) sources[i] = d.parts[i].open();
                    Check();
                    frames = new FrameEncoder(size, quality.Jpeg, Capture);
                }
                catch { Dispose(); throw; }
            }
            private void Check()
            {
                if (!unlocked()) throw new InvalidOperationException("远端已锁屏或进入受保护桌面。");
                display.RequireCurrent();
            }
            private void Capture(Dib target)
            {
                Check();
                for (int i = 0; i < sources.Length; i++)
                {
                    var area = projection.Areas[i];
                    if (i != 0 && !display.parts[i].StillShared())
                        throw new InvalidOperationException("远端已共享的显示器发生变化，请重新开启共享。");
                    if (area.Width > 0 && area.Height > 0) sources[i].Copy(target, area, fast);
                }
                if (pointer != null) pointer(target);
                projection.MaskGaps(target);
                if (!Native.GdiFlush()) throw new InvalidOperationException("无法完成本帧屏幕采集。");
                // Do not encode a partially changed/locked desktop, even if a hot-plug or
                // session lock happened between the monitor copies.
                Check();
            }
            public byte[] Next(int sequence, bool enhanced = false) { return frames.Next(sequence, enhanced); }
            public void Dispose()
            {
                if (frames != null) { frames.Dispose(); frames = null; }
                for (int i = 0; i < sources.Length; i++)
                    if (sources[i] != null) { sources[i].Dispose(); sources[i] = null; }
            }
        }

        private void DrawPointer(Dib target)
        {
            var cursor = new Native.CursorInfo { Size = Marshal.SizeOf(typeof(Native.CursorInfo)) };
            if (!Native.GetCursorInfo(ref cursor) || (cursor.Flags & 3) != 1 || !Contains(cursor.Position)) return;
            Native.IconInfo icon;
            if (!Native.GetIconInfo(cursor.Handle, out icon)) return;
            try
            {
                double sx = (double)target.Width / Bounds.Width, sy = (double)target.Height / Bounds.Height;
                Native.DrawIconEx(target.DC, (int)((cursor.Position.X - Bounds.X - icon.HotX) * sx),
                    (int)((cursor.Position.Y - Bounds.Y - icon.HotY) * sy), cursor.Handle,
                    Math.Max(1, (int)(Native.GetSystemMetrics(13) * sx)), Math.Max(1, (int)(Native.GetSystemMetrics(14) * sy)), 0, IntPtr.Zero, 3);
            }
            finally { if (icon.Color != IntPtr.Zero) Native.DeleteObject(icon.Color); if (icon.Mask != IntPtr.Zero) Native.DeleteObject(icon.Mask); }
        }
    }
}
