using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DirectDesk
{
    internal sealed class ViewerToolbar : Grid
    {
        private readonly Button grip,fold;
        private readonly Border tray;
        private readonly DispatcherTimer hide=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(650) };
        private readonly Func<bool> popupOpen;
        private readonly Border canvas;
        private UIElement workspace;
        private TouchDevice touch;
        private double touchStart;
        private bool swiped,edgeArmed,suppressHover;

        internal ViewerToolbar(FrameworkElement commands,Border remoteCanvas,Func<bool> hasPopup)
        {
            canvas=remoteCanvas; popupOpen=hasPopup;
            VerticalAlignment=VerticalAlignment.Top; ClipToBounds=true;
            grip=ArrowButton("展开工具栏",false);
            grip.Width=80; grip.Height=12; grip.Opacity=0;
            grip.HorizontalAlignment=HorizontalAlignment.Center;
            grip.ToolTip="从顶部向下滑动，或点击展开工具栏";
            grip.IsKeyboardFocusedChanged+=(s,e)=>grip.Opacity=grip.IsKeyboardFocused ? 1 : 0;
            fold=ArrowButton("收起工具栏",true);
            fold.Width=28; fold.Height=32; fold.Margin=new Thickness(0,4,5,0);
            fold.ToolTip="收起工具栏（Esc）";
            var body=new DockPanel();
            DockPanel.SetDock(fold,Dock.Right); body.Children.Add(fold);
            var scroll=new ScrollViewer { Content=commands,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Focusable=false };
            body.Children.Add(scroll);
            tray=new Border { Child=body,Background=Ui.Brush("PanelBrush"),BorderBrush=Ui.Brush("LineBrush"),
                BorderThickness=new Thickness(1,0,1,1),CornerRadius=new CornerRadius(0,0,7,7),
                HorizontalAlignment=HorizontalAlignment.Center,Visibility=Visibility.Collapsed };
            AutomationProperties.SetName(tray,"会话工具栏");
            Children.Add(tray); Children.Add(grip);
            grip.MouseEnter+=(s,e)=>{ if(!suppressHover && CanReveal(e)) ShowCommands(); };
            foreach(var entry in new[]{grip,fold})
            {
                entry.PreviewMouseWheel+=(s,e)=>{ if(e.Delta<0) ShowCommands(); else if(e.Delta>0) HideCommands(); e.Handled=true; };
                entry.PreviewTouchDown+=TouchStarted;
            }
            PreviewTouchMove+=TouchMoved; PreviewTouchUp+=TouchEnded;
            LostTouchCapture+=(s,e)=>{ if(touch==e.TouchDevice) touch=null; };
            grip.Click+=(s,e)=>ShowCommands();
            fold.Click+=(s,e)=>HideCommands();
            MouseEnter+=(s,e)=>hide.Stop();
            MouseLeave+=(s,e)=>{ if(e.StylusDevice==null) ScheduleHide(); };
            canvas.PreviewTouchDown+=(s,e)=>{ if(Expanded && !popupOpen()) HideCommands(); };
            LostKeyboardFocus+=(s,e)=>{ if(!IsMouseOver) ScheduleHide(); };
            PreviewKeyDown+=(s,e)=>{
                if(e.Key==Key.Escape && Expanded && !popupOpen()) { HideCommands(); e.Handled=true; }
            };
            hide.Tick+=(s,e)=>{
                if(IsMouseOver) { hide.Stop(); return; }
                if(popupOpen() || IsMouseCaptureWithin || touch!=null ||
                    (IsKeyboardFocusWithin && InputManager.Current.MostRecentInputDevice is KeyboardDevice)) return;
                HideCommands();
            };
            Loaded+=(s,e)=>{
                workspace=(UIElement)Parent;
                workspace.PreviewMouseMove+=TrackEdge; workspace.PreviewMouseDown+=CancelEdge; workspace.MouseLeave+=LeaveEdge;
            };
            Unloaded+=(s,e)=>{
                hide.Stop(); edgeArmed=suppressHover=false;
                if(workspace!=null) { workspace.PreviewMouseMove-=TrackEdge; workspace.PreviewMouseDown-=CancelEdge; workspace.MouseLeave-=LeaveEdge; workspace=null; }
            };
        }

        private static Button ArrowButton(string label,bool up)
        {
            var arrow=new Path { Data=Geometry.Parse(up ? "M 1 5 L 6 1.5 L 11 5" : "M 1 1 L 6 4.5 L 11 1"),
                Stroke=Ui.Brush("SilverBrush"),StrokeThickness=1.5,StrokeLineJoin=PenLineJoin.Round,
                StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round };
            var button=new Button { Content=arrow,MinHeight=0,Padding=new Thickness(0),VerticalAlignment=VerticalAlignment.Top,
                Background=Ui.Brush("PanelBrush"),BorderBrush=Ui.Brush("LineBrush") };
            AutomationProperties.SetName(button,label); return button;
        }

        private static bool CanReveal(MouseEventArgs e)
        {
            return e.StylusDevice==null && Mouse.Captured==null && e.LeftButton==MouseButtonState.Released &&
                e.RightButton==MouseButtonState.Released && e.MiddleButton==MouseButtonState.Released;
        }

        // Observe the downstroke from the top without laying an input-catching strip over remote window buttons.
        private void TrackEdge(object sender,MouseEventArgs e)
        {
            if(Expanded) return;
            double y=e.GetPosition(workspace).Y;
            if(y>grip.Height) suppressHover=false;
            if(y<0 || y>36 || suppressHover || !CanReveal(e)) { edgeArmed=false; return; }
            if(y<=3) { edgeArmed=true; return; }
            if(edgeArmed) { ShowCommands(); e.Handled=true; }
            edgeArmed=false;
        }

        private void LeaveEdge(object sender,MouseEventArgs e) { edgeArmed=suppressHover=false; }
        private void CancelEdge(object sender,MouseButtonEventArgs e) { edgeArmed=false; }

        internal bool Expanded { get { return tray.Visibility==Visibility.Visible; } }

        internal void ShowCommands()
        {
            hide.Stop(); edgeArmed=false;
            if(Expanded) return;
            bool moveFocus=grip.IsKeyboardFocused;
            tray.Visibility=Visibility.Visible;
            if(moveFocus) fold.Focus();
            grip.Visibility=Visibility.Collapsed;
        }

        private void HideCommands()
        {
            hide.Stop();
            if(!Expanded) return;
            var window=Window.GetWindow(this);
            bool restore=IsKeyboardFocusWithin && window!=null && window.IsActive;
            var y=workspace==null ? -1 : Mouse.GetPosition(workspace).Y;
            suppressHover=y>=0 && y<=grip.Height; edgeArmed=false;
            tray.Visibility=Visibility.Collapsed; grip.Visibility=Visibility.Visible;
            if(restore) canvas.Focus();
        }

        private void ScheduleHide()
        { if(Expanded) { hide.Stop(); hide.Start(); } }

        private void TouchStarted(object sender,TouchEventArgs e)
        {
            if(touch!=null) return;
            touch=e.TouchDevice; touchStart=e.GetTouchPoint(this).Position.Y; swiped=false;
            touch.Capture(this); e.Handled=true;
        }

        private void TouchMoved(object sender,TouchEventArgs e)
        {
            if(touch!=e.TouchDevice) return;
            double delta=e.GetTouchPoint(this).Position.Y-touchStart;
            if(!swiped && Math.Abs(delta)>=8) { swiped=true; if(delta>0) ShowCommands(); else HideCommands(); }
            e.Handled=true;
        }

        private void TouchEnded(object sender,TouchEventArgs e)
        {
            if(touch!=e.TouchDevice) return;
            if(!swiped) { if(Expanded) HideCommands(); else ShowCommands(); }
            touch=null; e.TouchDevice.Capture(null); e.Handled=true;
        }
    }
}
