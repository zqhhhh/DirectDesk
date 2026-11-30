using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DirectDesk
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfo
        {
            internal int Header, Width, Height;
            internal ushort Planes, Bits;
            internal int Compression, ImageSize, Xppm, Yppm, Used, Important;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct CursorInfo { internal int Size, Flags; internal IntPtr Handle; internal Point Position; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct IconInfo { internal int IsIcon, HotX, HotY; internal IntPtr Mask, Color; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct MouseData { internal int X, Y, Data; internal uint Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct KeyData { internal ushort Key, Scan; internal uint Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)]
        internal struct InputData { [FieldOffset(0)] internal MouseData Mouse; [FieldOffset(0)] internal KeyData Key; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Input { internal uint Type; internal InputData Data; }
        [DllImport("kernel32.dll")] internal static extern uint SetThreadExecutionState(uint flags);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool GdiFlush();
        [DllImport("gdi32.dll")] internal static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] internal static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
        [DllImport("gdi32.dll", SetLastError=true)] internal static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll", SetLastError=true)] internal static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
        [DllImport("gdi32.dll", SetLastError=true)] internal static extern bool PatBlt(IntPtr dc, int x, int y, int width, int height, uint operation);
        [DllImport("user32.dll")] internal static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32.dll")] internal static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
        [DllImport("user32.dll")] internal static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, uint step, IntPtr brush, uint flags);
        [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", SetLastError=true)] internal static extern uint SendInput(uint count, Input[] items, int size);
        [DllImport("user32.dll")] internal static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] internal static extern bool GetClipCursor(out WinRect bounds);
        [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder buf, int bytes, out int needed);
        [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
        internal static bool InteractiveDesktop()
        {
            var desktop = OpenInputDesktop(0, false, 1);
            if (desktop == IntPtr.Zero) return false;
            try
            {
                int used; var name = new StringBuilder(256);
                return GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out used)
                    && string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseDesktop(desktop); }
        }
    }

    // Two top-down DIBs let capture, region comparison and JPEG encoding share pixel memory.
    internal sealed class Dib : IDisposable
    {
        // The capture surface is BGRX. GDI reserves the high byte of each pixel.
        internal const uint RgbMask = 0x00ffffff;
        internal const ulong RgbPairMask = 0x00ffffff00ffffffUL;
        internal readonly int Width, Height;
        internal IntPtr DC, Bits;
        private IntPtr handle, old;
        private int stretchMode;
        internal Dib(Size size, IntPtr compatibleDevice = default(IntPtr))
        {
            Width = size.Width; Height = size.Height;
            try
            {
                DC = Native.CreateCompatibleDC(compatibleDevice);
                var info = new Native.BitmapInfo { Header = 40, Width = Width, Height = -Height, Planes = 1, Bits = 32 };
                handle = Native.CreateDIBSection(DC, ref info, 0, out Bits, IntPtr.Zero, 0);
                if (DC == IntPtr.Zero || handle == IntPtr.Zero || Bits == IntPtr.Zero) throw new InvalidOperationException("无法分配屏幕采集缓冲区。");
                old = Native.SelectObject(DC, handle);
                if (old == IntPtr.Zero || old == new IntPtr(-1)) throw new InvalidOperationException("无法初始化屏幕采集缓冲区。");
            }
            catch { Dispose(); throw; }
        }
        internal Bitmap View(Rectangle area)
        {
            return new Bitmap(area.Width, area.Height, Width * 4, PixelFormat.Format32bppRgb,
                IntPtr.Add(Bits, (area.Y * Width + area.X) * 4));
        }
        internal void CopyFrom(IntPtr source, Rectangle bounds, bool fastScale)
        {
            if (!TryCopyFrom(source, bounds, new Rectangle(0, 0, Width, Height), fastScale))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "屏幕采集失败，请检查远端的显示器和登录状态。");
        }
        internal bool TryCopyFrom(IntPtr source, Rectangle bounds, Rectangle destination, bool fastScale)
        {
            const uint copy = 0x40CC0020;
            if (destination.Size == bounds.Size)
                return Native.BitBlt(DC, destination.X, destination.Y, destination.Width, destination.Height, source, bounds.X, bounds.Y, copy);
            const int colorOnColor = 3, halftone = 4;
            int mode = fastScale ? colorOnColor : halftone;
            if (mode != stretchMode)
            {
                if (Native.SetStretchBltMode(DC, mode) == 0) throw new InvalidOperationException("无法设置采集缩放模式。");
                if (mode == halftone) Native.SetBrushOrgEx(DC, 0, 0, IntPtr.Zero);
                stretchMode = mode;
            }
            return Native.StretchBlt(DC, destination.X, destination.Y, destination.Width, destination.Height,
                source, bounds.X, bounds.Y, bounds.Width, bounds.Height, copy);
        }
        public void Dispose()
        {
            if (old != IntPtr.Zero && old != new IntPtr(-1)) Native.SelectObject(DC, old);
            if (handle != IntPtr.Zero) Native.DeleteObject(handle);
            if (DC != IntPtr.Zero) Native.DeleteDC(DC);
            old = handle = DC = Bits = IntPtr.Zero;
        }
    }

    internal interface IFrames : IDisposable { byte[] Next(int sequence, bool enhanced = false); }
    internal sealed class FrameEncoder : IFrames
    {
        private const int Tile = 96;
        private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        private Dib current, previous;
        private bool first = true;
        private readonly Action<Dib> capture;
        private readonly EncoderParameters parameters;
        private readonly ScrollMatcher scrolling;
        private readonly byte[] scanline;
        private readonly List<Rectangle> damage = new List<Rectangle>(24);
        private int[] priorBand, currentBand;
        internal FrameEncoder(Size size, int quality, Action<Dib> capturePixels)
        {
            capture = capturePixels;
            scrolling = new ScrollMatcher(size.Height); scanline = new byte[size.Width * 4];
            int columns = (size.Width + Tile - 1) / Tile;
            priorBand = new int[columns]; currentBand = new int[columns];
            try
            {
                current = new Dib(size); previous = new Dib(size);
                parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            }
            catch { Dispose(); throw; }
        }
        private unsafe bool Changed(int x, int y, int width, int height)
        {
            for (int row = y; row < y + height; row++)
            {
                int index = row * current.Width + x;
                uint* a = (uint*)current.Bits + index, b = (uint*)previous.Bits + index;
                int i = 0;
                for (; i + 1 < width; i += 2)
                    if (((*(ulong*)(a + i) ^ *(ulong*)(b + i)) & Dib.RgbPairMask) != 0) return true;
                if (i < width && ((a[i] ^ b[i]) & Dib.RgbMask) != 0) return true;
            }
            return false;
        }
        private List<Rectangle> Changes()
        {
            var full = new Rectangle(0, 0, current.Width, current.Height);
            damage.Clear();
            if (first) { damage.Add(full); return damage; }
            Rectangle bounds = Rectangle.Empty;
            int changedPixels = 0;
            Array.Clear(priorBand,0,priorBand.Length);
            for (int y = 0; y < current.Height; y += Tile)
            {
                int h = Math.Min(Tile, current.Height - y), x = 0;
                Array.Clear(currentBand,0,currentBand.Length);
                while (x < current.Width)
                {
                    int w = Math.Min(Tile, current.Width - x);
                    if (!Changed(x, y, w, h)) { x += w; continue; }
                    int start = x; x += w;
                    while (x < current.Width && Changed(x, y, Math.Min(Tile, current.Width - x), h)) x += Math.Min(Tile, current.Width - x);
                    var patch = new Rectangle(start, y, x - start, h);
                    changedPixels += patch.Width * h;
                    bounds = bounds.IsEmpty ? patch : Rectangle.Union(bounds, patch);
                    int column = start / Tile, index = priorBand[column] - 1;
                    if (index >= 0 && damage[index].Width == patch.Width)
                        damage[index] = Rectangle.Union(damage[index],patch);
                    else { index = damage.Count; damage.Add(patch); }
                    currentBand[column] = index + 1;
                    // The run ended at a tile already checked and found unchanged.
                    if (x < current.Width) x += Math.Min(Tile,current.Width - x);
                }
                var swap = priorBand; priorBand = currentBand; currentBand = swap;
            }
            if (damage.Count > 24 || changedPixels > (long)full.Width * full.Height / 2)
            { damage.Clear(); damage.Add(bounds); }
            return damage;
        }
        private unsafe Rectangle TrimSmallChange(Rectangle tile)
        {
            int left = tile.Right, top = tile.Bottom, right = tile.Left - 1, bottom = tile.Top - 1;
            for (int y = tile.Top; y < tile.Bottom; y++)
            {
                uint* a = (uint*)current.Bits + y * current.Width;
                uint* b = (uint*)previous.Bits + y * current.Width;
                int from = tile.Left, to = tile.Right - 1;
                while (from < to && ((*(ulong*)(a + from) ^ *(ulong*)(b + from)) & Dib.RgbPairMask) == 0) from += 2;
                if (from <= to && ((a[from] ^ b[from]) & Dib.RgbMask) == 0) from++;
                if (from > to) continue;
                while (to > from && ((*(ulong*)(a + to - 1) ^ *(ulong*)(b + to - 1)) & Dib.RgbPairMask) == 0) to -= 2;
                if (((a[to] ^ b[to]) & Dib.RgbMask) == 0) to--;
                left = Math.Min(left,from); right = Math.Max(right,to);
                top = Math.Min(top,y); bottom = y;
            }
            return Rectangle.FromLTRB(left,top,right+1,bottom+1);
        }
        public byte[] Next(int sequence, bool enhanced = false)
        {
            capture(current);
            var regions = Changes();
            if (regions.Count == 0) return null;
            Rectangle copy = Rectangle.Empty; int shift = 0;
            if (enhanced && !first && regions.Count == 1 && scrolling.Find(current, previous, regions[0], out copy, out shift))
                regions = ScrollMatcher.Outside(regions[0], copy);
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write(sequence); writer.Write((ushort)current.Width); writer.Write((ushort)current.Height);
                writer.Write((ushort)(regions.Count + (copy.IsEmpty ? 0 : 1)));
                if (!copy.IsEmpty)
                {
                    WriteBounds(writer, copy); writer.Write(DesktopFormat.CopyRect);
                    writer.Write((ushort)copy.X); writer.Write((ushort)(copy.Y - shift));
                }
                foreach (var region in regions)
                {
                    // Keep large moving images on the fast tile path. A caret may cover only two columns in a tile.
                    var rect = !first && copy.IsEmpty && region.Width * region.Height <= 4 * Tile * Tile ? TrimSmallChange(region) : region;
                    WriteBounds(writer, rect);
                    if (enhanced && rect.Width * rect.Height <= 128 && WriteLossless(writer,rect,long.MaxValue)) continue;
                    using (var image = current.View(rect))
                    using (var jpeg = new MemoryStream())
                    {
                        image.Save(jpeg, Jpeg, parameters);
                        if (enhanced && (first || rect.Width * rect.Height <= 160000) && HasFlatAreas(rect) && WriteLossless(writer, rect, jpeg.Length)) continue;
                        writer.Write((int)jpeg.Length); buffer.Write(jpeg.GetBuffer(), 0, (int)jpeg.Length);
                    }
                }
                first = false;
                Dib swap = previous; previous = current; current = swap;
                return buffer.ToArray();
            }
        }
        private static void WriteBounds(BinaryWriter writer, Rectangle rect)
        {
            writer.Write((ushort)rect.X); writer.Write((ushort)rect.Y);
            writer.Write((ushort)rect.Width); writer.Write((ushort)rect.Height);
        }
        private unsafe bool HasFlatAreas(Rectangle rect)
        {
            if (rect.Width < 4) return true;
            int flat = 0, samples = 0;
            for (int y = rect.Top; y < rect.Bottom; y += Math.Max(1, rect.Height / 8))
            {
                uint* row = (uint*)current.Bits + y * current.Width;
                for (int x = rect.Left; x + 3 < rect.Right; x += Math.Max(4, rect.Width / 12))
                {
                    if ((((row[x] ^ row[x+1]) | (row[x] ^ row[x+3])) & Dib.RgbMask) == 0) flat++;
                    samples++;
                }
            }
            return flat * 3 >= samples * 2;
        }
        private bool WriteLossless(BinaryWriter writer, Rectangle rect, long jpegBytes)
        {
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, true))
                {
                    for (int y = rect.Top; y < rect.Bottom; y++)
                    {
                        var start = IntPtr.Add(current.Bits, (y * current.Width + rect.X) * 4);
                        Marshal.Copy(start, scanline, 0, rect.Width * 4);
                        // BI_RGB reserves the fourth byte. Only visible color channels belong on the wire.
                        for (int x = 3; x < rect.Width * 4; x += 4) scanline[x] = 0;
                        deflate.Write(scanline, 0, rect.Width * 4);
                        if (output.Length + 4 >= jpegBytes) return false;
                    }
                }
                if (output.Length + 4 >= jpegBytes) return false;
                writer.Write(DesktopFormat.Lossless); writer.Write((int)output.Length);
                writer.Write(output.GetBuffer(), 0, (int)output.Length); return true;
            }
        }
        public void Dispose()
        {
            if (current != null) current.Dispose(); if (previous != null) previous.Dispose();
            if (parameters != null) parameters.Dispose();
        }
    }

    internal enum PointerAction : byte { Move, LeftDown, LeftUp, RightDown, RightUp, MiddleDown, MiddleUp, Wheel }
    internal interface IRemoteInput
    {
        bool Pointer(PointerAction action, ushort x, ushort y, int wheel);
        void Key(byte key, bool down, bool extended);
        void Text(string text);
        void Release();
    }
    internal sealed class DesktopInput : IRemoteInput
    {
        private readonly Display display;
        private readonly Func<bool> interactive;
        private readonly Func<PointerAction,Point,int,bool> place;
        private readonly Action<Native.Input[]> send;
        private readonly HashSet<int> keys = new HashSet<int>();
        private readonly HashSet<PointerAction> buttons = new HashSet<PointerAction>();
        private readonly HashSet<PointerAction> pendingUps = new HashSet<PointerAction>();
        private Point lastPosition;
        internal DesktopInput(Display monitor) : this(monitor, Native.InteractiveDesktop, WindowsPointer.Place, Submit) { }
        internal DesktopInput(Display monitor, Func<bool> unlocked, Func<PointerAction,Point,int,bool> position, Action<Native.Input[]> submit)
        { display = monitor; interactive = unlocked; place = position; send = submit; }
        private void Check()
        {
            if (interactive() && display.Available()) return;
            Release();
            throw new InvalidOperationException("远端桌面或显示器已切换，请重新开启共享。");
        }
        private static void Submit(params Native.Input[] input)
        {
            if (Native.SendInput((uint)input.Length, input, Marshal.SizeOf(typeof(Native.Input))) != (uint)input.Length)
                throw new InvalidOperationException("Windows 拒绝了键鼠操作，请检查远端是否已锁屏或打开了管理员窗口。");
        }
        private static Native.Input Keyboard(ushort key, ushort scan, uint flags)
        {
            return new Native.Input { Type = 1, Data = new Native.InputData { Key = new Native.KeyData { Key = key, Scan = scan, Flags = flags } } };
        }
        private bool ReleaseButton(PointerAction press)
        {
            try { send(new[] { WindowsPointer.Button((PointerAction)((int)press+1),0) }); }
            catch (InvalidOperationException) { pendingUps.Add(press); return false; }
            buttons.Remove(press); pendingUps.Remove(press); return true;
        }
        public bool Pointer(PointerAction action, ushort x, ushort y, int wheel)
        {
            Check();
            bool button = action >= PointerAction.LeftDown && action <= PointerAction.MiddleUp;
            bool down = button && ((int)action & 1) != 0;
            var press = button && !down ? (PointerAction)((int)action - 1) : action;
            bool up = button && !down;
            if (up && !buttons.Contains(press)) return true;
            if (up && pendingUps.Contains(press)) return ReleaseButton(press);
            Point point;
            if (!display.TryMapPointer(x, y, out point))
            {
                // A drag can pass through a gap. Never move into the gap. A release there
                // finishes the gesture at its last authorized physical pixel.
                if (!up) return true;
                point = lastPosition;
            }
            if (!place(action,point,wheel)) return up && ReleaseButton(press);
            lastPosition = point;
            if (down) buttons.Add(press);
            else if (up) buttons.Remove(press);
            return true;
        }
        public void Key(byte key, bool down, bool extended)
        {
            Check();
            int id = key | (extended ? 256 : 0);
            if (!down && !keys.Contains(id)) return;
            send(new[] { Keyboard(key, 0, (extended ? 1u : 0u) | (down ? 0u : 2u)) });
            if (down) keys.Add(id); else keys.Remove(id);
        }
        public void Text(string text)
        {
            Check();
            var batch = new List<Native.Input>(128);
            foreach (char c in text)
            {
                if (c == '\r') continue;
                if (c == '\n' || c == '\t')
                {
                    ushort vk = (ushort)(c == '\n' ? 13 : 9);
                    batch.Add(Keyboard(vk, 0, 0)); batch.Add(Keyboard(vk, 0, 2));
                }
                else { batch.Add(Keyboard(0, c, 4)); batch.Add(Keyboard(0, c, 6)); }
                if (batch.Count == 128) { Check(); send(batch.ToArray()); batch.Clear(); }
            }
            if (batch.Count > 0) send(batch.ToArray());
        }
        public void Release()
        {
            foreach (int k in keys) { try { send(new[] { Keyboard((byte)k, 0, (k > 255 ? 1u : 0u) | 2u) }); } catch (InvalidOperationException) { } }
            foreach (var b in buttons.ToArray()) ReleaseButton(b);
            keys.Clear(); buttons.Clear(); pendingUps.Clear();
        }
    }
}
