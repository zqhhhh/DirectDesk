using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void ReportViewerMove(Window window,Border canvas,double fx,double fy)
        {
            // A private Windows station has no hardware cursor (GetCursorPos fails), so USER32
            // won't promote a posted WM_MOUSEMOVE. Supply the corresponding WPF input report
            // to this test process only. No cursor positioning, global input, or window activation.
            DisplayFocusWindow.RequirePrivateStation();
            var source=PresentationSource.FromVisual(window);
            var dip=canvas.TranslatePoint(new Point(canvas.ActualWidth*fx,canvas.ActualHeight*fy),window);
            var pt=source.CompositionTarget.TransformToDevice.Transform(dip);
            var lib=typeof(InputManager).Assembly;
            Func<string,Type> inputType=name=>lib.GetType("System.Windows.Input."+name,true);
            const BindingFlags ctor=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
            var actions=Mouse.PrimaryDevice.ActiveSource==source ? new[]{"AbsoluteMove"} : new[]{"Activate","AbsoluteMove"};
            foreach(var action in actions)
            {
                var report=Activator.CreateInstance(inputType("RawMouseInputReport"),ctor,null,new object[]{
                    Enum.Parse(inputType("InputMode"),"Foreground"),Environment.TickCount,source,
                    Enum.Parse(inputType("RawMouseActions"),action),
                    (int)Math.Round(pt.X),(int)Math.Round(pt.Y),0,IntPtr.Zero},null);
                var input=(InputEventArgs)Activator.CreateInstance(inputType("InputReportEventArgs"),ctor,null,new object[]{null,report},null);
                input.RoutedEvent=(RoutedEvent)typeof(InputManager).GetField("PreviewInputReportEvent",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
                InputManager.Current.ProcessInput(input);
            }
        }
        private static void WaitForIdlePointer(Border canvas)
        {
            // WPF samples the button state even for this test process's synthetic
            // moves. A pressed button is a drag, which the viewer refuses by design.
            PumpUntil(()=>canvas.IsVisible && canvas.IsArrangeValid && Mouse.Captured==null &&
                Mouse.LeftButton==MouseButtonState.Released && Mouse.RightButton==MouseButtonState.Released &&
                Mouse.MiddleButton==MouseButtonState.Released && Mouse.XButton1==MouseButtonState.Released &&
                Mouse.XButton2==MouseButtonState.Released,"the hover fixture needs an idle pointer");
        }
        private static void CheckInactiveHover(string directory)
        {
            DisplayFocusWindow.RequirePrivateStation();
            string root=Path.Combine(directory,"inactive-hover");
            var input=new PointerFixture();
            var source=new HostSource { Name="Hover fixture",Available=()=>true,Input=()=>input,Cursor=input.Sample };
            source.CleanFrames=source.Frames=q=>new FrameEncoder(new System.Drawing.Size(320,160),q.Jpeg,d=>DrawCursorFixture(d,0,false,4));
            using(var host=new HostService(Vault.GetIdentity(root,false),IPAddress.Loopback,0,new[]{source},true,
                new ExchangeOptions(),true,new TrustedDevices(root),AllowOnce))
            using(var peer=new ViewerConnection(Path.Combine(root,"viewer")))
            {
                peer.Open(host.Invitation,0);
                var viewer=new ViewerWindow(peer,host.Invitation,0,()=>{});
                var text=new TextBox();
                var local=new Window { Content=text,Width=120,Height=70,ShowInTaskbar=false,Left=853,Top=20,WindowStartupLocation=WindowStartupLocation.Manual };
                try
                {
                    viewer.WindowStartupLocation=WindowStartupLocation.Manual; viewer.Width=840; viewer.Height=590;
                    viewer.Left=50; viewer.Top=40; viewer.ShowInTaskbar=false; viewer.ShowActivated=false; viewer.Show();
                    var canvas=(Border)typeof(ViewerWindow).GetField("surface",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(viewer);
                    PumpUntil(()=>peer.SeparateCursor && canvas.ActualWidth>100 && peer.Frames>0,"inactive viewer frame");
                    local.Show(); DisplayFocusWindow.Focus(local,text);
                    Require(!viewer.IsActive && !viewer.SystemShortcutsActive,"viewer unexpectedly active");
                    WaitForIdlePointer(canvas);
                    int moves=0; bool transientCursor=false;
                    string trace="";
                    canvas.PreviewMouseMove+=(s,e)=>{
                        moves++;
                        if(moves<=8) trace+=" ["+e.GetPosition(canvas)+" hover="+ViewerCursor.CanHover(canvas,e)+
                            " over="+canvas.IsMouseOver+" captured="+(Mouse.Captured!=null)+" buttons="+e.LeftButton+"/"+e.RightButton+"/"+e.MiddleButton+"]";
                        transientCursor=canvas.IsMouseOver && canvas.Cursor!=null && canvas.Cursor!=Cursors.None;
                    };
                    ReportViewerMove(viewer,canvas,.31,.5);
                    ReportViewerMove(viewer,canvas,.5,.5);
                    // Windows has no hardware pointer on this station and resets IsMouseOver
                    // on the next dispatcher pass, so inspect the pointer during routing above.
                    try { PumpUntil(()=>input.Sample().X>30000,"hover did not reach the inactive viewer through TLS"); }
                    catch(Exception failure)
                    {
                        throw new InvalidOperationException(failure.Message+" moves="+moves+" active="+viewer.IsActive+
                            " size="+canvas.RenderSize+" cursor="+input.Sample().X+","+input.Sample().Y+" frames="+peer.Frames+trace);
                    }
                    Require(Math.Abs(input.Sample().X-32768)<640 && Math.Abs(input.Sample().Y-32768)<640 &&
                        moves>0 && transientCursor && input.Edges==0 &&
                        text.IsKeyboardFocused && !viewer.IsActive && !viewer.SystemShortcutsActive,"hover clicked, disappeared, missed the point or stole focus");
                    WaitForIdlePointer(canvas);
                    ReportViewerMove(viewer,canvas,.72,.50);
                    PumpUntil(()=>input.Sample().X>44500,"second hover stalled");
                    Require(text.IsKeyboardFocused && input.Edges==0 && !viewer.IsActive,"motion transferred keyboard ownership");
                }
                finally { viewer.Close(); local.Close(); }
            }
        }

        internal static void InteractionWindowChecks(string root,string output)
        {
            DisplayFocusWindow.RequirePrivateStation();
            var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
            try
            {
                Ui.InstallTheme();
                TransferNoticeCheck(output);
                LocalPasteWindowCheck(root);
                NegotiatedPasteWindowCheck(root);
                RealRecentPopupCheck(Path.Combine(root,"picker"),output);
                CheckInactiveHover(root);
                MemberClipboardWindowCheck(root);
                ViewerDisplaysUiCheck(root,true);
            }
            finally { app.Shutdown(); }
        }
    }
}
