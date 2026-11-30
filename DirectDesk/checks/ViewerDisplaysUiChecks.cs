using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Draw=System.Drawing;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class DisplayUiInput : IRemoteInput
        {
            internal int Moves,Keys,Released,X,Y;
            public bool Pointer(PointerAction action,ushort x,ushort y,int wheel)
            { X=x; Y=y; Interlocked.Increment(ref Moves); return true; }
            public void Key(byte key,bool down,bool extended) { Interlocked.Increment(ref Keys); }
            public void Text(string text) {}
            public void Release() { Interlocked.Increment(ref Released); }
        }

        private sealed class DisplayUiFrames
        {
            internal readonly Draw.Rectangle[] Outputs;
            private readonly Draw.Size overviewSize;
            internal readonly DisplayUiInput[] Input={new DisplayUiInput(),new DisplayUiInput(),new DisplayUiInput()};
            internal int Green;
            internal DisplayUiFrames() : this(new[]{new Draw.Rectangle(0,0,180,100),new Draw.Rectangle(-40,-144,108,144)},Draw.Size.Empty) {}
            internal DisplayUiFrames(Draw.Rectangle[] outputs,Draw.Size overview) { Outputs=outputs; overviewSize=overview; }
            internal HostSource Source(int index)
            {
                var region=index==2 ? Draw.Rectangle.Union(Outputs[0],Outputs[1]) : Outputs[index];
                var name=index==2 ? "Synthetic overview" : (index==0 ? "显示器 2（主屏）" : "显示器 1")+" · "+region.Width+" × "+region.Height;
                var size=index==2 && !overviewSize.IsEmpty ? overviewSize : region.Size;
                return new HostSource { Name=name,Available=()=>true,Input=()=>Input[index],
                    Frames=q=>new FrameEncoder(size,q.Jpeg,dib=>{
                        using(var bitmap=dib.View(new Draw.Rectangle(0,0,dib.Width,dib.Height)))
                        using(var graphics=Draw.Graphics.FromImage(bitmap))
                        {
                            graphics.Clear(Draw.Color.Black);
                            graphics.ScaleTransform((float)size.Width/region.Width,(float)size.Height/region.Height);
                            for(int i=0;i<Outputs.Length;i++)
                            {
                                if(index!=i && index!=2) continue;
                                var screen=Outputs[i]; screen.Offset(-region.X,-region.Y);
                                var paint=i==0 ? Draw.Brushes.Blue : Volatile.Read(ref Green)==0 ? Draw.Brushes.Red : Draw.Brushes.Lime;
                                graphics.FillRectangle(paint,screen);
                            }
                        }
                    }) };
            }
        }

        internal static void ViewerDisplaysUiCheck(string root,bool focusedFixture=false)
        {
            if(focusedFixture) DisplayFocusWindow.RequirePrivateStation();
            var fixture=new DisplayUiFrames();
            string dir=Path.Combine(root,"display-ui");
            CheckFittedDisplayWindow(Path.Combine(dir,"fitted"));
            CheckHostDisplaySwitch(Path.Combine(dir,"switch"),fixture);
            CheckVanishingDisplay(Path.Combine(dir,"small-screen"),focusedFixture);
            var inputs=Enumerable.Range(0,3).Select(fixture.Source).ToArray();
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,inputs,true,new ExchangeOptions(),
                true,new TrustedDevices(dir),AllowOnce))
            {
                CheckDisplayWindows(host,dir,fixture,false,focusedFixture);
                PumpUntil(()=>host.OnlineMembers().Length==0,"two visual windows held a second host connection");
                CheckDisplayWindows(host,dir,fixture,true,focusedFixture);
            }
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,new[]{inputs[0]},false,new ExchangeOptions(),
                true,new TrustedDevices(dir),AllowOnce))
            using(var client=new ViewerConnection(Path.Combine(dir,"single")))
            {
                client.OpenMode(host.Invitation,0,SessionMode.Watch);
                var viewer=new ViewerWindow(client,host.Invitation,0,()=>{});
                try
                {
                    ShowForCheck(viewer);
                    var bar=DisplayToolbar(viewer);
                    var selector=bar.Children.OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="远端屏幕");
                    var split=bar.Children.OfType<Button>().Single(c=>AutomationProperties.GetName(c)=="双窗口显示远端屏幕");
                    PumpUntil(()=>Interlocked.Read(ref client.Frames)>0,"exclusive single screen did not start");
                    Require(selector.Items.Count==1 && !split.IsEnabled && split.ToolTip.ToString().Contains("至少两块"),
                        "a single-screen host offered a second desktop or lacked its permission explanation");
                }
                finally { viewer.Close(); }
            }
        }

        private static WrapPanel DisplayToolbar(Window viewer)
        {
            var toolbar=FindControl<ViewerToolbar>(viewer);
            if(!toolbar.Expanded) AudioControl<Button>(toolbar,"展开工具栏").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            viewer.UpdateLayout();
            return FindControl<WrapPanel>(toolbar);
        }

        private static Window SecondaryDisplay(Window viewer)
        { return Application.Current.Windows.Cast<Window>().Single(w=>w!=viewer && AudioControl<Border>(w,"副窗口远端画面")!=null); }

        private static void CheckFittedDisplayWindow(string folder)
        {
            var screens=new[]{new Draw.Rectangle(-2560,0,2560,1440),new Draw.Rectangle(0,0,1920,1080)};
            var fixture=new DisplayUiFrames(screens,new Draw.Size(1920,617));
            using(var host=new HostService(Vault.GetIdentity(folder,false),IPAddress.Loopback,0,Enumerable.Range(0,3).Select(fixture.Source).ToArray(),
                true,new ExchangeOptions(),true,new TrustedDevices(folder),AllowOnce))
            using(var peer=new ViewerConnection(Path.Combine(folder,"viewer")))
            {
                peer.Open(host.Invitation,0);
                peer.Monitors=peer.Monitors.Take(2).ToArray(); peer.MonitorBounds=screens;
                var viewer=new ViewerWindow(peer,host.Invitation,0,()=>{}) { Width=1240,Height=615 };
                try
                {
                    CheckFullscreenBeforeShow(viewer);
                    ShowForCheck(viewer);
                    var canvas=AudioControl<Border>(viewer,"远端画面");
                    var strip=FindControl<ViewerToolbar>(viewer);
                    var grip=AudioControl<Button>(strip,"展开工具栏");
                    Require(grip!=null && !strip.Expanded && grip.ActualHeight<=18,"toolbar did not start as a small handle");
                    var stage=(Grid)strip.Parent;
                    Require(stage.InputHitTest(new Point(3,1))==canvas && stage.InputHitTest(new Point(stage.ActualWidth-3,1))==canvas,
                        "a hidden toolbar intercepted a remote top corner in the live viewer");
                    var initialSize=canvas.RenderSize;
                    var down=new MouseWheelEventArgs(Mouse.PrimaryDevice,0,-120) { RoutedEvent=Mouse.PreviewMouseWheelEvent };
                    grip.RaiseEvent(down); viewer.UpdateLayout();
                    Require(down.Handled && strip.Expanded && canvas.RenderSize==initialSize,"unfolding the toolbar resized the remote picture or leaked a wheel");
                    var bar=DisplayToolbar(viewer);
                    var select=bar.Children.OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="远端屏幕");
                    var zoom=bar.Children.OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="画面缩放");
                    PumpUntil(()=>select.IsEnabled,"initial monitor never became ready");
                    var stats=AudioControl<TextBlock>(viewer,"画面与网络状态");
                    PumpUntil(()=>stats.Text.Contains("本周期无画面更新") && !stats.Text.Contains("等待画面"),
                        "the stationary synthetic desktop was reported as a zero-rate failure");
                    Require(select.SelectedItem.ToString()=="屏幕 2（主屏）" && select.ToolTip.ToString().Contains("2560 × 1440"),
                        "compact screen face lost its full resolution");
                    var face=FindControl<TextBlock>(select);
                    Require(face!=null && face.Text==select.SelectedItem.ToString() && face.ActualWidth>0,
                        "the selected monitor still displayed a clipped resolution");
                    Require(!zoom.Items.Contains("按远端排列"),"single desktop offered a multi-screen layout");
                    DisplayToolbar(viewer);
                    select.SelectedIndex=2;
                    PumpUntil(()=>select.IsEnabled && canvas.Child is FittedDisplayOverview && ((FrameworkElement)canvas.Child).ActualWidth>0,
                        "fit did not become the default overview");
                    double w=canvas.ActualWidth,h=canvas.ActualHeight, tile=w*9/32,top=(h-tile)/2;
                    Require(top>5 && SampleAt(canvas,new Point(w*.25,top+.96*tile),0) && SampleAt(canvas,new Point(w*.75,top+.96*tile),2),
                        "the lower edge of the 1080p screen remained black beside the 1440p screen");
                    Func<Point,bool,Draw.Point?> map=(p,capture)=>{
                        object[] args={canvas,p,capture,(ushort)0,(ushort)0};
                        if(!(bool)typeof(ViewerWindow).GetMethod("MapDisplayPoint",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(viewer,args)) return null;
                        return new Draw.Point(-2560+(int)Math.Round((ushort)args[3]*4479.0/65535),(int)Math.Round((ushort)args[4]*1439.0/65535));
                    };
                    var left=map(new Point(w/2-.01,top+tile*.92),false);
                    var right=map(new Point(w/2,top+tile*.92),false);
                    Require(left.HasValue && right.HasValue && left.Value.X==-1 && right.Value.X==0 &&
                        Math.Abs(left.Value.Y-.92*1439)<4 && Math.Abs(right.Value.Y-.92*1079)<4,
                        "the fitted seam or taskbar pointed into a different physical monitor");
                    Require(!map(new Point(w*.75,top-4),false).HasValue && map(new Point(w*.75,top+tile+4),true).Value.Y==1079,
                        "outer margin accepted a fresh click or lost the captured release");
                    var probe=fixture.Input[2];
                    object[] click={canvas,new Point(w*.75,top+tile*.96),false,(ushort)0,(ushort)0};
                    Require((bool)typeof(ViewerWindow).GetMethod("MapDisplayPoint",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(viewer,click),"lower taskbar had no input");
                    viewer.ForwardPointer(PointerAction.LeftDown,(ushort)click[3],(ushort)click[4],0);
                    viewer.ForwardPointer(PointerAction.LeftUp,(ushort)click[3],(ushort)click[4],0);
                    PumpUntil(()=>Volatile.Read(ref probe.Moves)>=2,"fitted taskbar click did not reach the authenticated synthetic host");
                    Require(Math.Abs(probe.Y*1439.0/65535-.96*1079)<4,"TLS click landed below the 1080p desktop");

                    DisplayToolbar(viewer);
                    Require(strip.Expanded && select.IsVisible,"the monitor picker was not accessible before opening its list");
                    select.IsDropDownOpen=true;
                    viewer.UpdateLayout();
                    var monitorItem=(ComboBoxItem)select.ItemContainerGenerator.ContainerFromIndex(1);
                    monitorItem.UpdateLayout();
                    Require(FindControl<TextBlock>(monitorItem).Text.Contains("1920 × 1080"),"the open monitor list omitted the second screen's resolution");
                    strip.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice,0){RoutedEvent=Mouse.MouseLeaveEvent});
                    var held=System.Diagnostics.Stopwatch.StartNew();
                    PumpUntil(()=>held.ElapsedMilliseconds>=800,"dropdown dwell");
                    Require(strip.Expanded && select.IsDropDownOpen,"toolbar/popup state during menu use: "+strip.Expanded+"/"+select.IsDropDownOpen);
                    // Compare the same streamed screen. Negotiation notices and the bottom status
                    // line may change height between first opening the viewer and selecting overview.
                    var beforeFold=canvas.RenderSize;
                    select.IsDropDownOpen=false;
                    PumpUntil(()=>!strip.Expanded,"toolbar did not retract on returning to the picture");
                    viewer.UpdateLayout();
                    Require(canvas.RenderSize==beforeFold,"retracting the toolbar resized the remote picture from "+beforeFold+" to "+canvas.RenderSize);
                    grip.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice,0){ RoutedEvent=Mouse.MouseEnterEvent });
                    Require(strip.Expanded,"entering the top handle did not reveal the options");
                    AudioControl<Button>(strip,"收起工具栏").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(!strip.Expanded && Volatile.Read(ref probe.Moves)==2,"manual collapse sent input to the remote desktop");

                    viewer.Width=650; viewer.Height=850; viewer.UpdateLayout();
                    w=canvas.ActualWidth; h=canvas.ActualHeight; tile=Math.Min(w*9/16,h/2); top=(h-2*tile)/2;
                    Require(SampleAt(canvas,new Point(w/2,top+tile*.5),0) && SampleAt(canvas,new Point(w/2,top+tile*1.95),2),
                        "a narrow viewport failed to stack both full screens");
                    var lower=map(new Point(w/2,top+tile*1.95),false);
                    Require(lower.HasValue && Math.Abs(lower.Value.X-960)<4 && Math.Abs(lower.Value.Y-.95*1079)<4,
                        "resizing left stale input coordinates on the lower screen");
                    DisplayToolbar(viewer);
                    zoom.SelectedItem="按远端排列";
                    Require(!(canvas.Child is FittedDisplayOverview),"physical overview still used fitted tiles");
                    zoom.SelectedItem="适应窗口"; viewer.UpdateLayout();
                    select.SelectedIndex=1;
                    PumpUntil(()=>select.IsEnabled && !(canvas.Child is FittedDisplayOverview),"switching out of the overview left old screen tiles");
                    Require(!zoom.Items.Contains("按远端排列"),"overview-only zoom remained on a single monitor");
                }
                finally { viewer.Close(); }
            }
        }

        private static void CheckVanishingDisplay(string folder,bool focused)
        {
            var colors=new DisplayUiFrames(new[]{new Draw.Rectangle(0,0,1000,100),new Draw.Rectangle(1000,0,1,100)},new Draw.Size(100,10));
            using(var host=new HostService(Vault.GetIdentity(folder,false),IPAddress.Loopback,0,Enumerable.Range(0,3).Select(colors.Source).ToArray(),
                true,new ExchangeOptions(),true,new TrustedDevices(folder),AllowOnce))
            using(var peer=new ViewerConnection(Path.Combine(folder,"peer")))
            {
                peer.Open(host.Invitation,0);
                peer.Monitors=peer.Monitors.Take(2).ToArray(); peer.MonitorBounds=colors.Outputs;
                var viewer=new ViewerWindow(peer,host.Invitation,0,()=>{});
                try
                {
                    ShowForCheck(viewer);
                    var bar=DisplayToolbar(viewer);
                    var selector=bar.Children.OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="远端屏幕");
                    var split=bar.Children.OfType<Button>().Single(c=>AutomationProperties.GetName(c)=="双窗口显示远端屏幕");
                    var image=FindControl<Image>(viewer); PumpUntil(()=>split.IsEnabled,"tiny display handshake missing");
                    split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var second=SecondaryDisplay(viewer);
                    var canvas=AudioControl<Border>(second,"副窗口远端画面");
                    PumpUntil(()=>selector.IsEnabled && ((BitmapSource)image.Source).PixelWidth==100,"downscaled overview was not shown");
                    var visible=typeof(ViewerWindow).GetMethod("HasDisplayPixels",BindingFlags.Instance|BindingFlags.NonPublic);
                    var point=typeof(ViewerWindow).GetMethod("MapDisplayPoint",BindingFlags.Instance|BindingFlags.NonPublic);
                    Require(!(bool)visible.Invoke(viewer,new object[]{canvas}) &&
                        !(bool)point.Invoke(viewer,new object[]{canvas,new Point(canvas.ActualWidth/2,canvas.ActualHeight/2),false,(ushort)0,(ushort)0}),
                        "zero-pixel display acquired its neighbor's image or an input point");
                    if(focused)
                    {
                        DisplayFocusWindow.Focus(second,canvas);
                        Require(!DisplayFocusWindow.Key(canvas,Keyboard.PreviewKeyDownEvent) && colors.Input[2].Keys==0,
                            "zero-pixel secondary window routed a key from its blank canvas");
                    }
                    second.Close();
                    PumpUntil(()=>selector.IsEnabled && ((BitmapSource)image.Source).PixelWidth==1000,"original screen did not recover after small display");
                    selector.SelectedIndex=1;
                    PumpUntil(()=>selector.IsEnabled && ((BitmapSource)image.Source).PixelWidth==1,"tiny physical display could not be selected independently");
                }
                finally { viewer.Close(); }
            }
        }

        private static void CheckHostDisplaySwitch(string folder,DisplayUiFrames fixture)
        {
            var controller=new MainController(folder);
            var shell=controller.Window; bool attached=false;
            var screens=(ComboBox)shell.FindName("Displays");
            var outputs=fixture.Outputs.Select((r,i)=>new Display(@"\\.\DISPLAY"+(i+1),r,i==0,()=>true,
                ()=>{throw new InvalidOperationException("the settings fixture must never capture an output");})).ToArray();
            var primary=fixture.Source(0); primary.Physical=outputs[0];
            using(var host=new HostService(Vault.GetIdentity(folder,false),IPAddress.Loopback,0,new[]{primary},true,
                new ExchangeOptions { AllowCollaboration=true },true,new TrustedDevices(folder),AllowOnce))
            {
                try
                {
                    ShowForCheck(shell); screens.ItemsSource=outputs; screens.SelectedIndex=0;
                    var home=(CheckBox)shell.FindName("HomeDisplaySharing"); var advanced=(CheckBox)shell.FindName("SwitchDisplay");
                    Require(home.IsVisible && home.IsEnabled && home.Content.ToString()=="双屏共享" && home.IsChecked==false &&
                        advanced.IsChecked==false,"homepage did not expose an opt-in dual-screen switch");
                    ToggleCollaborationOption(home);
                    Require(advanced.IsChecked==true,"homepage preference did not update advanced display settings");
                    var reopened=new MainController(folder);
                    try { Require(((CheckBox)reopened.Window.FindName("HomeDisplaySharing")).IsChecked==true,
                        "pre-sharing display selection was not saved automatically"); }
                    finally { reopened.Window.Close(); }
                    Click(shell,"HostSettings"); ToggleCollaborationOption(advanced); Click(shell,"BackHome");
                    Require(home.IsChecked==false,"advanced display option did not update home");
                    controller.AttachHost(host); attached=true;
                    using(var single=new ViewerConnection(Path.Combine(folder,"one-screen-peer")))
                    using(var multi=new ViewerConnection(Path.Combine(folder,"two-screen-peer")))
                    {
                        single.OpenMode(host.Invitation,0,SessionMode.Watch);
                        using(var first=new Receiver(single))
                        {
                            PumpUntil(()=>first.Width==180 && host.OnlineMembers().Length==1,"single-display member did not start");
                            Require(home.IsEnabled,"homepage switch disabled while a member was using the desktop");
                            ToggleCollaborationOption(home);
                            Require(host.SharedDisplayCount==2 && advanced.IsChecked==true && single.Monitors.Length==1 &&
                                host.SharedSourcesSnapshot[0]==primary,"expanding host sharing changed a current member's scope or the first display");
                            multi.OpenMode(host.Invitation,0,SessionMode.Watch);
                            using(var second=new Receiver(multi))
                            {
                                PumpUntil(()=>second.Width==180 && host.OnlineMembers().Length==2,"expanded screen set was unavailable to the new member");
                                Require(multi.Monitors.Length==2,"newly approved viewer did not get the second display");
                                Click(shell,"HostSettings");
                                Require(advanced.IsEnabled && advanced.ToolTip.ToString().Contains("断开"),"live opt-out was blocked or its effect was hidden");
                                ToggleCollaborationOption(advanced);
                                PumpUntil(()=>host.SharedDisplayCount==1 && host.OnlineMembers().Length==1 && !second.Thread.IsAlive,
                                    "revoked multi-screen session survived or single-screen member was also removed");
                                Require(home.IsChecked==false && first.Thread.IsAlive && host.SharedSourcesSnapshot[0]==primary,
                                    "closing extra screens changed primary selection or the single-screen connection");
                            }
                        }
                    }
                    var saved=new MainController(folder);
                    try { Require(((CheckBox)saved.Window.FindName("SwitchDisplay")).IsChecked==false,"live opt-out did not survive restart"); }
                    finally { saved.Window.Close(); }
                }
                finally { if(attached) Click(shell,"Share"); shell.Close(); }
            }
        }

        private static class DisplayFocusWindow
        {
            [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
            [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle,int index,StringBuilder text,int bytes,out int used);
            [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr hwnd);
            internal static void RequirePrivateStation()
            {
                var name=new StringBuilder(260); int used; Guid id;
                const string prefix="DirectDeskDisplaysUi-";
                Require(GetUserObjectInformation(GetProcessWindowStation(),2,name,name.Capacity*2,out used) &&
                    name.ToString().StartsWith(prefix,StringComparison.Ordinal) && Guid.TryParseExact(name.ToString().Substring(prefix.Length),"N",out id),
                    "focused display test requires its own noninteractive Windows station");
            }
            internal static void Focus(Window window,UIElement target)
            {
                RequirePrivateStation();
                SetActiveWindow(new WindowInteropHelper(window).Handle);
                target.Focus(); Keyboard.Focus(target);
                PumpUntil(()=>window.IsActive && target.IsKeyboardFocusWithin,"isolated WPF auxiliary window did not obtain focus");
            }
            internal static bool Key(Border canvas,RoutedEvent routed)
            {
                var e=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(canvas),Environment.TickCount,System.Windows.Input.Key.T);
                e.RoutedEvent=routed; canvas.RaiseEvent(e); return e.Handled;
            }
        }

        private static void CheckDisplayWindows(HostService host,string dir,DisplayUiFrames fixture,bool watch,bool focusedFixture)
        {
            using(var client=new ViewerConnection(Path.Combine(dir,watch ? "watch" : "control")))
            {
                client.OpenMode(host.Invitation,0,watch ? SessionMode.Watch : SessionMode.Desktop);
                // The third synthetic source supplies overview pixels over the real TLS connection. Substitute the
                // layout normally advertised by Windows physical sources; the wire-layout tests exercise negotiation.
                client.Monitors=client.Monitors.Take(2).ToArray();
                client.MonitorBounds=fixture.Outputs;
                var viewer=new ViewerWindow(client,host.Invitation,0,()=>{});
                Window other=null;
                try
                {
                    ShowForCheck(viewer);
                    var bar=DisplayToolbar(viewer);
                    var select=bar.Children.OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="远端屏幕");
                    var split=bar.Children.OfType<Button>().Single(c=>AutomationProperties.GetName(c)=="双窗口显示远端屏幕");
                    var picture=FindControl<Image>(viewer);
                    var mainCanvas=(Border)((FrameworkElement)picture.Parent).Parent;
                    PumpUntil(()=>select.IsEnabled && picture.Source!=null,"first screen not shown");
                    Require(select.Items.Count==3 && select.Items[0].ToString().Contains("屏幕 2（主屏）") &&
                        select.Items[1].ToString()=="屏幕 1" && select.Items[2].ToString().Contains("全部屏幕"),
                        "compact screen identity or overview missing");
                    if(!watch)
                    {
                        split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var pending=SecondaryDisplay(viewer);
                        pending.Close();
                        PumpUntil(()=>select.IsEnabled && select.SelectedIndex==0 && picture.Visibility==Visibility.Visible &&
                            ((BitmapSource)picture.Source).PixelWidth==180,"immediately merging a pending overview stranded the original screen");
                    }
                    select.SelectedIndex=1;
                    PumpUntil(()=>select.IsEnabled && ((BitmapSource)picture.Source).PixelWidth==108,"second physical display was not selected");
                    select.SelectedIndex=2;
                    PumpUntil(()=>select.IsEnabled && ((BitmapSource)picture.Source).PixelHeight==244,"overview was not selected");
                    var zoom=bar.Children.OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="画面缩放");
                    zoom.SelectedItem="按远端排列";
                    viewer.UpdateLayout();
                    Require(DisplaySample(mainCanvas,110.0/220,194.0/244,220,244,0),"full desktop lost translated blue screen");
                    Require(DisplaySample(mainCanvas,54.0/220,72.0/244,220,244,Volatile.Read(ref fixture.Green)==0 ? 2 : 1),
                        "full desktop lost upper red/green screen");
                    split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    other=SecondaryDisplay(viewer);
                    var otherCanvas=AudioControl<Border>(other,"副窗口远端画面");
                    var second=DisplayToolbar(other).Children.OfType<ComboBox>().Single();
                    PumpUntil(()=>second.IsEnabled && DisplaySample(mainCanvas,.5,.5,180,100,0) &&
                        DisplaySample(otherCanvas,.5,.5,108,144,Volatile.Read(ref fixture.Green)==0 ? 2 : 1),
                        "split windows did not paint distinct physical screens");
                    Require(host.OnlineMembers().Length==1 && select.SelectedIndex==0 && second.SelectedIndex==1,
                        "split windows opened another authorised session or duplicated a display");
                    if(!watch)
                    {
                        Interlocked.Exchange(ref fixture.Green,1);
                        PumpUntil(()=>DisplaySample(otherCanvas,.5,.5,108,144,1),"secondary screen stopped repainting the live shared bitmap");
                    }
                    var probe=fixture.Input[2]; int moves=Volatile.Read(ref probe.Moves),keys=Volatile.Read(ref probe.Keys);
                    var pointer=typeof(ViewerWindow).GetMethod("Pointer",BindingFlags.Instance|BindingFlags.NonPublic);
                    var centre=new Point(otherCanvas.ActualWidth/2,otherCanvas.ActualHeight/2);
                    if(focusedFixture)
                    {
                        DisplayFocusWindow.Focus(viewer,mainCanvas);
                        Require(!other.IsActive && !(bool)pointer.Invoke(viewer,new object[]{otherCanvas,PointerAction.Move,centre,0}),
                            "inactive auxiliary HWND forwarded a pointer while the main window was active");
                        DisplayFocusWindow.Focus(other,otherCanvas);
                    }
                    bool activeAtPointer=other.IsActive;
                    bool forwarded=(bool)pointer.Invoke(viewer,new object[]{otherCanvas,PointerAction.Move,centre,0});
                    bool keyDown=focusedFixture ? DisplayFocusWindow.Key(otherCanvas,Keyboard.PreviewKeyDownEvent) :
                        viewer.ForwardKey(0x54,true,false,ModifierKeys.None,false);
                    if(watch)
                    {
                        Require(!forwarded && !keyDown && probe.Moves==moves && probe.Keys==keys,
                            "view-only secondary canvas transmitted mouse or keyboard");
                        viewer.Close();
                        Require(!other.IsVisible,"closing the session retained a secondary window");
                        return;
                    }
                    if(focusedFixture)
                    {
                        Require(forwarded && keyDown && DisplayFocusWindow.Key(otherCanvas,Keyboard.PreviewKeyUpEvent),
                            "focused auxiliary window did not route the mouse and both WPF key events");
                        DisplayFocusWindow.Focus(other,second);
                        Require(!DisplayFocusWindow.Key(otherCanvas,Keyboard.PreviewKeyDownEvent),
                            "secondary toolbar focus still allowed a canvas key");
                    }
                    else
                    {
                        Require(forwarded==activeAtPointer && keyDown,"auxiliary pointer foreground mismatch or missing authorised keyboard input");
                        if(!forwarded)
                        {
                            object[] args={otherCanvas,centre,false,(ushort)0,(ushort)0};
                            var map=typeof(ViewerWindow).GetMethod("MapDisplayPoint",BindingFlags.Instance|BindingFlags.NonPublic);
                            Require((bool)map.Invoke(viewer,args),"secondary projection lost its mapping");
                            viewer.ForwardPointer(PointerAction.Move,(ushort)args[3],(ushort)args[4],0);
                        }
                        viewer.ForwardKey(0x54,false,false,ModifierKeys.None,false);
                    }
                    PumpUntil(()=>probe.Moves>moves && probe.Keys>=keys+2,"mapped input did not arrive through authorised TLS session");
                    int hostX=(int)Math.Round(probe.X*219.0/65535),hostY=(int)Math.Round(probe.Y*243.0/65535);
                    Require(Math.Abs(hostX-54)<=1 && Math.Abs(hostY-72)<=1,"secondary canvas sent pointer to wrong physical coordinates");
                    second.SelectedIndex=0;
                    PumpUntil(()=>select.SelectedIndex==1 && DisplaySample(mainCanvas,.5,.5,108,144,1) && DisplaySample(otherCanvas,.5,.5,180,100,0),
                        "screen swap lost pixels or showed the same display twice");
                    other.Close();
                    PumpUntil(()=>select.IsEnabled && ((BitmapSource)picture.Source).PixelWidth==108 && !other.IsVisible,
                        "merging did not restore the main window's physical screen");
                }
                finally { if(other!=null && other.IsVisible) other.Close(); if(viewer.IsVisible) viewer.Close(); }
            }
        }

        private static bool DisplaySample(FrameworkElement canvas,double x,double y,int width,int height,int channel)
        {
            if(canvas.ActualWidth<2 || canvas.ActualHeight<2) return false;
            var content=ViewerCursor.ContentRect(canvas.ActualWidth,canvas.ActualHeight,width,height,false);
            return SampleAt(canvas,new Point(content.X+content.Width*x,content.Y+content.Height*y),channel);
        }

        private static bool SampleAt(FrameworkElement canvas,Point point,int channel)
        {
            var brush=new VisualBrush(canvas) { AutoLayoutContent=false,ViewboxUnits=BrushMappingMode.Absolute,
                Viewbox=new Rect(point.X,point.Y,1,1),Stretch=Stretch.Fill };
            var sample=new DrawingVisual();
            using(var paint=sample.RenderOpen()) paint.DrawRectangle(brush,null,new Rect(0,0,1,1));
            var bitmap=new RenderTargetBitmap(1,1,96,96,PixelFormats.Pbgra32); bitmap.Render(sample);
            var pixel=new byte[4]; bitmap.CopyPixels(pixel,4,0);
            return pixel[channel]>165 && pixel[(channel+1)%3]<80 && pixel[(channel+2)%3]<80;
        }
    }
}
