using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DrawSize = System.Drawing.Size;
using GdiBrushes = System.Drawing.Brushes;
using GdiColor = System.Drawing.Color;
using WpfPoint = System.Windows.Point;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void DrawDocument(Dib scene)
        {
            using (var pixels = scene.View(new Rectangle(0,0,scene.Width,scene.Height)))
            using (var g = Graphics.FromImage(pixels))
            using (var font = new Font("Segoe UI",15,GraphicsUnit.Pixel))
            {
                g.Clear(GdiColor.White);
                for (int row=0; row*37 < scene.Height; row++)
                {
                    int y = row*37;
                    if (row%2 == 0) g.FillRectangle(GdiBrushes.AliceBlue,0,y,scene.Width,36);
                    g.DrawString("Project notes  /  "+(row+1),font,GdiBrushes.Black,18,y+8);
                    for (int col=0; col<12; col++)
                    {
                        int height = 3 + (row*13+col*9)%16, width = 11 + (row*31+col*19)%62;
                        g.FillRectangle(col%3 == 0 ? GdiBrushes.SteelBlue : GdiBrushes.Gray,212+col*85,y+25-height,width,height);
                    }
                    g.DrawLine(Pens.LightGray,0,y+36,scene.Width-1,y+36);
                }
            }
        }
        private static void OfficeFramesCheck()
        {
            var flat = new FramePresenter();
            using (var f = new FrameEncoder(new DrawSize(400,240),64,d => Paint(d,1)))
            {
                byte[] first = f.Next(1,true);
                Require(BitConverter.ToInt32(first,18) == DesktopFormat.Lossless,"flat document did not use lossless encoding");
                flat.Apply(first,true); byte[] pixel = Pixel(flat,25,20);
                Require(pixel[0]==GdiColor.Crimson.B && pixel[1]==GdiColor.Crimson.G && pixel[2]==GdiColor.Crimson.R,"lossless pixel mismatch");
                Reject(() => new FramePresenter().Apply(first,false));
            }
            const int width=1280, height=720, updates=40;
            using (var scene = new Dib(new DrawSize(width,1200)))
            {
                DrawDocument(scene); int offset = 0; bool changedDuringScroll = false;
                Action<Dib> draw = target => {
                    target.CopyFrom(scene.DC,new Rectangle(0,offset,width,height),false); Native.GdiFlush();
                    if (changedDuringScroll)
                        using (var pixels=target.View(new Rectangle(0,0,width,height)))
                        using (var g=Graphics.FromImage(pixels)) g.FillRectangle(GdiBrushes.Red,603,322,31,23);
                };
                using (var old = new FrameEncoder(new DrawSize(width,height),64,draw))
                using (var current = new FrameEncoder(new DrawSize(width,height),64,draw))
                {
                    var shown = new FramePresenter(); var oldShown = new FramePresenter();
                    oldShown.Apply(old.Next(1)); shown.Apply(current.Next(1,true),true);
                    long baseline = 0, enhanced = 0; int copies = 0;
                    for (int i=1; i<=updates; i++)
                    {
                        offset = 19 * (i <= updates/2 ? i : updates-i);
                        byte[] plain = old.Next(i+1), improved = current.Next(i+1,true);
                        baseline += plain.Length; enhanced += improved.Length; oldShown.Apply(plain);
                        byte[] prior = null; Int32Rect target = Int32Rect.Empty;
                        if (BitConverter.ToInt32(improved,18) == DesktopFormat.CopyRect)
                        {
                            copies++;
                            using (var reader = Packet.Reader(improved))
                            {
                                reader.BaseStream.Position = 10;
                                target = new Int32Rect(reader.ReadUInt16(),reader.ReadUInt16(),reader.ReadUInt16(),reader.ReadUInt16());
                                reader.ReadInt32(); int sx=reader.ReadUInt16(), sy=reader.ReadUInt16();
                                Require(sy-target.Y == (i<=updates/2 ? 19 : -19),"unexpected document displacement");
                                if (i == 1 || i == updates/2+1)
                                {
                                    prior = new byte[target.Width*target.Height*4];
                                    shown.Bitmap.CopyPixels(new Int32Rect(sx,sy,target.Width,target.Height),prior,target.Width*4,0);
                                }
                            }
                        }
                        shown.Apply(improved,true);
                        if (prior != null)
                        {
                            var moved = new byte[prior.Length]; shown.Bitmap.CopyPixels(target,moved,target.Width*4,0);
                            Require(moved.SequenceEqual(prior),"overlapping copy damaged pixels");
                        }
                    }
                    Require(copies >= 36 && enhanced < baseline/3,"scroll compression regression");
                    Require(current.Next(updates+2,true)==null,"static document resent");
                    offset=19; changedDuringScroll=true; shown.Apply(current.Next(updates+2,true),true);
                    byte[] badge=Pixel(shown,615,332);
                    Require(badge[2]>220 && badge[1]<40 && badge[0]<40,"edit during scroll was hidden by a copy");
                    Console.WriteLine("MEASURE  1280x720 document, {0} up/down scroll updates; JPEG-only {1} bytes, negotiated {2} bytes, {3} copied updates, {4:0.0}% smaller (frame payloads)",
                        updates,baseline,enhanced,copies,(1-enhanced/(double)baseline)*100);
                }
            }
        }
        private sealed class ShortcutProbe : IRemoteInput
        {
            internal readonly ConcurrentQueue<int> Keys = new ConcurrentQueue<int>();
            public void Key(byte code,bool down,bool extended) { Keys.Enqueue(code | (down ? 256 : 0) | (extended ? 512 : 0)); }
            public bool Pointer(PointerAction a,ushort x,ushort y,int wheel) { return true; }
            public void Text(string text) { }
            public void Release() { }
        }
        private static void OfficeWindowCheck(string directory)
        {
            var input = new ShortcutProbe();
            var screen = new HostSource { Name="Fixture monitor", Available=()=>true, Input=()=>input,
                Frames=q=>new FrameEncoder(new DrawSize(1920,1080),q.Jpeg,d=>Paint(d,1)) };
            using (var host=new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,new[]{screen},true,
                new ExchangeOptions(),true,new TrustedDevices(directory),AllowOnce))
            using (var connection=new ViewerConnection(directory))
            {
                connection.Open(host.Invitation,1);
                var viewer = new ViewerWindow(connection,host.Invitation,1,()=>{}) { Width=650,Height=410 };
                ShowForCheck(viewer);
                try
                {
                    PumpUntil(()=> connection.EnhancedFrames && Interlocked.Read(ref connection.Frames)>0,"connection feature negotiation");
                    var root=(Grid)viewer.Content; var viewport=root.Children.OfType<Grid>().Single().Children.OfType<ScrollViewer>().Single();
                    var surface=(Border)((Grid)viewport.Content).Children[0];
                    var bar=DisplayToolbar(viewer);
                    var zoom=bar.Children.OfType<ComboBox>().Single(b=>b.Items.Contains("原始像素 1:1"));
                    zoom.SelectedIndex=1;
                    PumpUntil(()=> viewport.ScrollableWidth>100 && viewport.ScrollableHeight>100,"native pixel scrollbars");
                    var dpi=VisualTreeHelper.GetDpi(viewer);
                    Require(Math.Abs(surface.ActualWidth*dpi.DpiScaleX-1920)<1.1 && Math.Abs(surface.ActualHeight*dpi.DpiScaleY-1080)<1.1,"physical 1:1 at Windows DPI");
                    var horizontal=(ScrollBar)viewport.Template.FindName("PART_HorizontalScrollBar",viewport);
                    var vertical=(ScrollBar)viewport.Template.FindName("PART_VerticalScrollBar",viewport);
                    var across=(Track)horizontal.Template.FindName("PART_Track",horizontal);
                    var down=(Track)vertical.Template.FindName("PART_Track",vertical);
                    Require(horizontal.ActualWidth>=viewport.ViewportWidth-2 && across.ValueFromDistance(12,0)>0 &&
                        !across.IsDirectionReversed && down.IsDirectionReversed,"scroll track width or thumb direction");
                    viewport.ScrollToHorizontalOffset(0); viewport.ScrollToVerticalOffset(0);
                    PumpUntil(()=>viewport.HorizontalOffset==0 && viewport.VerticalOffset==0,"initial scroll position");
                    var clickPage=typeof(RepeatButton).GetMethod("OnClick",BindingFlags.Instance|BindingFlags.NonPublic);
                    clickPage.Invoke(across.IncreaseRepeatButton,null);
                    PumpUntil(()=>viewport.HorizontalOffset>100 && viewport.VerticalOffset==0,"right-hand track click did not page horizontally");
                    clickPage.Invoke(across.DecreaseRepeatButton,null);
                    PumpUntil(()=>viewport.HorizontalOffset==0 && viewport.VerticalOffset==0,"left-hand track click did not return to the first page");
                    clickPage.Invoke(down.IncreaseRepeatButton,null);
                    PumpUntil(()=>viewport.VerticalOffset>65 && viewport.HorizontalOffset==0,"vertical track lost PageDown");
                    viewport.ScrollToHorizontalOffset(80); viewport.ScrollToVerticalOffset(65);
                    PumpUntil(()=>viewport.HorizontalOffset>=79 && viewport.VerticalOffset>=64,"scrolling native image");
                    var point=viewport.TranslatePoint(new WpfPoint(30,25),surface); ushort x,y;
                    Require(ViewerWindow.MapPoint(point,surface.ActualWidth,surface.ActualHeight,1920,1080,false,out x,out y,true) &&
                        Math.Abs(x*1919.0/65535-110*dpi.DpiScaleX)<3 && Math.Abs(y*1079.0/65535-90*dpi.DpiScaleY)<3,"pointer coordinates after scrolling");
                    zoom.SelectedIndex=0; PumpUntil(()=>viewport.ScrollableWidth==0 && double.IsNaN(surface.Width),"return to fit");
                    var menu=bar.Children.OfType<Button>().Single(b=>b.Content.ToString().StartsWith("会话工具")).ContextMenu;
                    var items=menu.Items.OfType<MenuItem>().ToArray();
                    items.Single(m=>(string)m.Header=="连接信息").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var bottom=(StackPanel)root.Children.OfType<Border>().Single().Child;
                    Require(bottom.Children.OfType<TextBlock>().Any(t=>t.IsVisible && t.Text.Contains(Environment.UserName) &&
                        t.Text.Contains(connection.HostName) && t.Text.Contains("TCP 直连") && !t.Text.Contains("DD1-")),"session identity details");
                    var shortcuts=bar.Children.OfType<Button>().Single(b=>b.Content.ToString().StartsWith("快捷键")).ContextMenu.Items.OfType<MenuItem>();
                    shortcuts.Single(m=>System.Windows.Automation.AutomationProperties.GetAcceleratorKey(m)=="Win+D").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Until(()=>input.Keys.Count==4,"remote shortcut");
                    Require(input.Keys.ToArray().SequenceEqual(new[]{0x35b,0x144,0x44,0x25b}),"shortcut key order");
                    ((CheckBox)bar.Children.OfType<CheckBox>().Single()).IsChecked=false;
                    shortcuts.Single(m=>System.Windows.Automation.AutomationProperties.GetAcceleratorKey(m)=="Alt+Tab").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Require(input.Keys.Count==4,"input toggle");
                }
                finally { viewer.Close(); }
            }
        }
    }
}
