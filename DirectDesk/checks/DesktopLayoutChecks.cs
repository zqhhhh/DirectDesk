using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace DirectDesk
{
    internal static partial class Checks
    {
        // Every source is a colored memory bitmap. The input sink records only these
        // generated events; these checks never open a screen DC or move an OS cursor.
        private sealed class LayoutMonitor
        {
            internal readonly Display Screen;
            internal readonly Rectangle Bounds;
            internal Color Color;
            internal int Opened, Copies, Closed, Generation = 1;
            internal Action Copied;
            internal LayoutMonitor(string name, Rectangle bounds, Color color)
            {
                Bounds = bounds; Color = color;
                Screen = new Display(name, bounds, false, () => Generation == 1, () => new Pixels(this));
            }
            private sealed class Pixels : IMonitorPixels
            {
                private readonly LayoutMonitor owner;
                private readonly Dib source;
                private Color lastColor;
                internal Pixels(LayoutMonitor monitor)
                {
                    owner = monitor; source = new Dib(monitor.Bounds.Size); owner.Opened++;
                }
                public void Copy(Dib target, Rectangle destination, bool fastScale)
                {
                    if (lastColor != owner.Color)
                    {
                        using (var bitmap = source.View(new Rectangle(Point.Empty, owner.Bounds.Size)))
                        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(owner.Color);
                        lastColor = owner.Color;
                    }
                    Require(target.TryCopyFrom(source.DC, new Rectangle(Point.Empty, owner.Bounds.Size), destination, fastScale),
                        "synthetic monitor blit");
                    owner.Copies++;
                    if (owner.Copied != null) owner.Copied();
                }
                public void Dispose() { source.Dispose(); owner.Closed++; }
            }
        }

        private static void ValidateLayoutBitmap(FramePresenter presenter, LayoutMonitor[] monitors, Rectangle desktop, bool exact = true)
        {
            int width = presenter.Bitmap.PixelWidth, height = presenter.Bitmap.PixelHeight;
            var projection = new DesktopLayout.Projection(desktop, monitors.Select(m => m.Bounds).ToArray(), new Size(width, height));
            int stride = width * 4;
            var pixels = new byte[stride * height];
            presenter.Bitmap.CopyPixels(pixels, stride, 0);
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                var expected = Color.Black;
                for (int i = 0; i < monitors.Length; i++)
                    if (projection.Areas[i].Contains(x,y)) { expected = monitors[i].Color; break; }
                int position = y * stride + x * 4;
                int tolerance = exact ? 0 : 5;
                if (Math.Abs(pixels[position] - expected.B) <= tolerance && Math.Abs(pixels[position+1] - expected.G) <= tolerance &&
                    Math.Abs(pixels[position+2] - expected.R) <= tolerance) continue;
                if (!exact)
                {
                    // A JPEG block crossing a high-contrast boundary may carry ringing.
                    var block = new Rectangle(x/16*16,y/16*16,16,16);
                    if (projection.Areas.Any(area => area.IntersectsWith(block) && !area.Contains(block))) continue;
                }
                throw new Exception(string.Format("monitor pixel or privacy mask mismatch on {0}x{1} at {2},{3}: expected {4},{5},{6}, saw {7},{8},{9}",
                    width,height,x,y,expected.R,expected.G,expected.B,pixels[position+2],pixels[position+1],pixels[position]));
            }
        }
        private static void LayoutCaptureCheck()
        {
            var main = new LayoutMonitor("main", new Rectangle(0,0,160,96), Color.SteelBlue);
            var left = new LayoutMonitor("portrait", new Rectangle(-60,-16,60,128), Color.OrangeRed);
            var above = new LayoutMonitor("above", new Rectangle(16,-72,112,72), Color.SeaGreen);
            var other = new LayoutMonitor("unshared", new Rectangle(128,-60,32,60), Color.Magenta);
            var selected = new[] { main, left, above };
            var all = Display.Overview(selected.Select(m => m.Screen));
            Require(all != null && all.IsOverview && !main.Screen.IsOverview && all.Bounds == new Rectangle(-60,-72,220,184),
                "negative origin and portrait extent");
            using (var frames = all.Create(Quality.All[1], () => true, dib => {
                // A legacy baked cursor/tail extending into a gap must also be masked.
                Require(Native.PatBlt(dib.DC,3,3,7,7,0x00ff0062), "synthetic cursor");
            }))
            {
                var presenter = new FramePresenter();
                presenter.Apply(frames.Next(1,true),true); ValidateLayoutBitmap(presenter,selected,all.Bounds);
                Require(frames.Next(2,true) == null, "stationary overview was resent");
                above.Color = Color.DarkSlateBlue;
                presenter.Apply(frames.Next(2,true),true); ValidateLayoutBitmap(presenter,selected,all.Bounds);
                other.Generation = 2;
                Require(all.Available() && other.Opened == 0 && other.Copies == 0 && !all.Contains(new Point(140,-30)),
                    "an unshared or hot-added display was captured");
                Require(frames.Next(3,true) == null, "unrelated monitor changed overview");
                int currentCopies = left.Copies;
                main.Copied = () => left.Generation = 2;
                Reject(() => frames.Next(3,true));
                Require(left.Copies == currentCopies && !all.Available() && main.Screen.Available(), "replaced monitor read during hotplug");
            }
            Require(selected.All(s => s.Opened == 1 && s.Closed == 1), "monitor source cleanup");
            Require(Display.Overview(new[] { main.Screen, left.Screen }) == null, "unavailable overview offered");

            // Unequal physical sizes simulate different desktop scaling and orientation.
            var wide = new LayoutMonitor("wide",new Rectangle(0,0,1920,1080),Color.White);
            var tall = new LayoutMonitor("tall",new Rectangle(-900,-120,900,1600),Color.DarkBlue);
            var pair = new[] { wide, tall };
            var scaled = Display.Overview(pair.Select(p => p.Screen));
            using (var frames = scaled.Create(Quality.All[0],() => true,null))
            {
                var view = new FramePresenter(); view.Apply(frames.Next(1,true),true);
                Size size = Quality.All[0].SizeFor(scaled.Bounds.Size);
                Require(view.Bitmap.PixelWidth == size.Width && view.Bitmap.PixelHeight == size.Height && size.Width == 1280, "quality cap");
                ValidateLayoutBitmap(view,pair,scaled.Bounds,false);
            }
            bool unlocked = true;
            using (var frames = wide.Screen.Create(Quality.Thumbnail,() => unlocked,null))
            {
                wide.Copied = () => unlocked = false;
                Reject(() => frames.Next(1,true));
            }
        }

        private static void LayoutInputCheck()
        {
            var a = new LayoutMonitor("A",new Rectangle(-120,0,120,90),Color.Green);
            var b = new LayoutMonitor("B",new Rectangle(0,-20,160,90),Color.Blue);
            var all = Display.Overview(new[] { a.Screen,b.Screen });
            var cursor = CursorState.At(all,new Point(-51,3),1);
            Point restored;
            Require(all.TryMapPointer(cursor.X,cursor.Y,out restored) && restored == new Point(-51,3), "negative physical cursor roundtrip");
            cursor = CursorState.At(all,new Point(-50,-10),1);
            Require(cursor.Role == CursorState.Hidden && cursor.X == 0 && cursor.Y == 0, "gap exposed remote cursor location");
            var positions = new List<Point>(); var events = new List<Native.Input>();
            Func<PointerAction,Point,int,bool> place=(action,p,wheel)=>{
                positions.Add(p);
                if(action!=PointerAction.Move) events.Add(WindowsPointer.Button(action,wheel));
                return true;
            };
            var input = new DesktopInput(all,() => true,place,batch => events.AddRange(batch));
            Action<PointerAction,int,int> point = (action,x,y) => input.Pointer(action,CursorState.Normalize(x-all.Bounds.Left,all.Bounds.Width),
                CursorState.Normalize(y-all.Bounds.Top,all.Bounds.Height),120);
            point(PointerAction.LeftDown,-50,-10); point(PointerAction.Wheel,-50,-10);
            point(PointerAction.Move,-50,-10); point(PointerAction.LeftUp,-50,-10);
            Require(positions.Count == 0 && events.Count == 0, "gap input escaped");
            point(PointerAction.LeftDown,-4,25);
            for (int x = -3; x <= 5; x++) point(PointerAction.Move,x,25);
            point(PointerAction.LeftUp,6,25);
            Require(positions.SequenceEqual(Enumerable.Range(-4,11).Select(x => new Point(x,25))) &&
                events.Select(e => e.Data.Mouse.Flags).SequenceEqual(new uint[] { 2,4 }), "drag split or jumped at monitor seam");
            positions.Clear(); events.Clear();
            point(PointerAction.RightDown,32,-15); point(PointerAction.Move,0,-15);
            point(PointerAction.Move,-25,-15); point(PointerAction.RightUp,-25,-15); point(PointerAction.RightUp,-25,-15);
            Require(positions.SequenceEqual(new[] { new Point(32,-15),new Point(0,-15),new Point(0,-15) }) &&
                events.Select(e => e.Data.Mouse.Flags).SequenceEqual(new uint[] { 8,16 }), "release in gap did not finish at last valid pixel");
            positions.Clear(); events.Clear();
            input.Key(0xa2,true,false); point(PointerAction.LeftDown,40,0);
            b.Generation++;
            Reject(() => point(PointerAction.Move,32,0));
            input.Release();
            Require(positions.Count == 1 && events.Count == 4 && events[2].Type == 1 && (events[2].Data.Key.Flags & 2) != 0 &&
                events[3].Type == 0 && events[3].Data.Mouse.Flags == 4, "key/button stuck after removal");
            Reject(() => point(PointerAction.Wheel,-10,10));
            Require(positions.Count == 1 && events.Count == 4, "stale pointer still submitted input");
            var isolated = new DesktopInput(a.Screen,() => true,place,batch => events.AddRange(batch));
            isolated.Pointer(PointerAction.Move,0,65535,0);
            Require(positions.Last() == new Point(-120,89), "single source was disabled or remapped by unrelated topology change");
        }

        private static void CrossDeviceLayoutCheck()
        {
            using (var source = new Dib(new Size(14,10)))
            using (var staging = new Dib(new Size(7,5),source.DC))
            using (var target = new Dib(new Size(19,12)))
            {
                using (var bitmap = source.View(new Rectangle(0,0,14,10)))
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.Gold); graphics.FillRectangle(Brushes.Blue,4,2,4,4);
                }
                Native.PatBlt(target.DC,0,0,19,12,0x00ff0062);
                var destination = new Rectangle(5,4,7,5);
                WindowsMonitor.CopyAcrossDevices(staging,source.DC,new Rectangle(0,0,14,10),target,destination,true);
                using (var bitmap = target.View(new Rectangle(0,0,19,12)))
                {
                    for (int y = 0; y < 12; y++) for (int x = 0; x < 19; x++)
                    {
                        var expected = !destination.Contains(x,y) ? Color.White : x >= 7 && x < 9 && y >= 5 && y < 7 ? Color.Blue : Color.Gold;
                        Require(bitmap.GetPixel(x,y).ToArgb() == expected.ToArgb(), "cross-device scaled rows or destination stride");
                    }
                }
                Reject(() => WindowsMonitor.CopyAcrossDevices(staging,source.DC,new Rectangle(0,0,14,10),target,new Rectangle(16,4,7,5),true));
            }
        }

        internal static void DesktopLayoutCheck()
        {
            Require(!DesktopLayout.ValidBounds(null) && !DesktopLayout.ValidBounds(new Rectangle[0]) &&
                !DesktopLayout.ValidBounds(new[] { new Rectangle(0,0,0,15) }) &&
                !DesktopLayout.ValidBounds(new[] { new Rectangle(int.MaxValue,0,1,4) }) &&
                !DesktopLayout.ValidBounds(new[] { new Rectangle(int.MinValue,0,1,4),new Rectangle(0,0,10,4) }) &&
                !DesktopLayout.ValidBounds(new[] { new Rectangle(0,0,12,12),new Rectangle(11,11,2,2) }) &&
                !DesktopLayout.ValidBounds(Enumerable.Range(0,33).Select(i => new Rectangle(i,0,1,1)).ToArray()), "invalid topology");
            Require(DesktopLayout.ValidBounds(new[] { new Rectangle(-65535,0,2,1024),new Rectangle(0,0,1,1024) }) &&
                DesktopLayout.ValidBounds(new[] { new Rectangle(-1,-1,1,1),new Rectangle(0,-1,1,1) }), "valid bounds rejected");
            LayoutCaptureCheck(); LayoutInputCheck(); CrossDeviceLayoutCheck();
            Console.WriteLine("PASS physical monitor layout, exact masks, mixed-size scaling, continuous drag, gap release and topology invalidation (synthetic only)");
        }
    }
}
