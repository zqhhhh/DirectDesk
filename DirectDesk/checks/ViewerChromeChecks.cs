using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal static partial class Checks
    {
        internal static void ViewerChromeCheck()
        {
            var canvas=new Border { Background=Brushes.SteelBlue };
            var commands=new WrapPanel { Margin=new Thickness(6,4,4,4) };
            foreach(string label in new[]{"画质","60 帧/秒","适应窗口","屏幕 5（主屏）","双窗口","操作键鼠","快捷键","音频","会话工具","全屏 F11","断开"})
                commands.Children.Add(Ui.Button(label));
            var toolbar=new ViewerToolbar(commands,canvas,()=>false);
            var root=new Grid { UseLayoutRounding=true }; root.Children.Add(canvas); root.Children.Add(toolbar);
            foreach(int width in new[]{350,620,1440})
            {
                var area=new Rect(0,0,width,260);
                root.Width=area.Width; root.Height=area.Height;
                Action arrange=()=>{ root.Measure(area.Size); root.Arrange(area); root.UpdateLayout(); };
                arrange();
                var grip=AudioControl<Button>(root,"展开工具栏");
                var fold=AudioControl<Button>(root,"收起工具栏");
                var tray=AudioControl<Border>(root,"会话工具栏");
                Require(!toolbar.Expanded && grip.Opacity==0 && VisualTreeHelper.HitTest(root,new Point(3,1)).VisualHit==canvas &&
                    VisualTreeHelper.HitTest(root,new Point(width-3,1)).VisualHit==canvas,"hidden toolbar covered remote top corners");
                foreach(double scale in new[]{1.0,1.25,1.5})
                    CheckTopPixels(root,width,scale,new[]{3.0,width*.5,width-3.0},Colors.SteelBlue);
                grip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); arrange();
                var bounds=tray.TransformToAncestor(root).TransformBounds(new Rect(tray.RenderSize));
                var target=fold.TransformToAncestor(root).TransformBounds(new Rect(fold.RenderSize));
                Require(toolbar.Expanded && bounds.Top==0 && bounds.Contains(target) && fold.ActualHeight>=28 &&
                    canvas.RenderSize==area.Size,"toolbar at "+width+" DIPs: expanded="+toolbar.Expanded+
                    ", tray="+bounds+", fold="+target+", canvas="+canvas.RenderSize);
                foreach(double scale in new[]{1.0,1.25,1.5})
                    CheckTopPixels(root,width,scale,new[]{bounds.Left+3,bounds.Left+bounds.Width*.5,bounds.Right-3},
                        ((SolidColorBrush)Ui.Brush("PanelBrush")).Color);
                fold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); arrange();
                Require(!toolbar.Expanded && grip.Visibility==Visibility.Visible && canvas.RenderSize==area.Size,
                    "fold did not restore the top edge and keep the canvas stable");
            }
        }

        private static void CheckTopPixels(FrameworkElement view,int width,double scale,double[] points,Color expected)
        {
            var visual=new DrawingVisual();
            var strip=new Rect(0,0,width,4);
            var brush=new VisualBrush { AutoLayoutContent=false,ViewboxUnits=BrushMappingMode.Absolute,Viewbox=strip,Stretch=Stretch.Fill,Visual=view };
            using(var dc=visual.RenderOpen()) dc.DrawRectangle(brush,null,strip);
            var bmp=new RenderTargetBitmap((int)Math.Ceiling(width*scale),(int)Math.Ceiling(4*scale),96*scale,96*scale,PixelFormats.Pbgra32);
            bmp.Render(visual);
            var sample=new byte[4];
            foreach(double x in points)
            {
                bmp.CopyPixels(new Int32Rect((int)Math.Floor(x*scale),0,1,1),sample,4,0);
                Require(sample[0]==expected.B && sample[1]==expected.G && sample[2]==expected.R && sample[3]==255,
                    "unexpected first pixel row at width "+width+", scale "+scale+", x "+x);
            }
        }

        // Exercise F11 and the live menu on a window that has never been shown on the user's desktop.
        private static void CheckFullscreenBeforeShow(ViewerWindow viewer)
        {
            var root=(Grid)viewer.Content;
            var workspace=root.Children.OfType<Grid>().Single();
            var toolbar=workspace.Children.OfType<ViewerToolbar>().Single();
            var viewport=workspace.Children.OfType<ScrollViewer>().Single();
            var footer=root.Children.OfType<Border>().Single();
            var area=new Rect(0,0,980,580);
            Action layout=()=>{ root.Measure(area.Size); root.Arrange(area); root.UpdateLayout(); };
            toolbar.ShowCommands(); layout();
            var buttons=FindControl<WrapPanel>(toolbar).Children.OfType<Button>().ToArray();
            var full=buttons.Single(b=>Equals(b.Content,"全屏 F11"));
            var details=buttons.Single(b=>b.ContextMenu!=null && b.Content.ToString().StartsWith("会话工具")).ContextMenu.Items
                .OfType<MenuItem>().Single(i=>Equals(i.Header,"连接信息"));
            double original=viewport.ActualHeight;
            full.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); layout();
            Require(!viewer.IsVisible && viewer.WindowState==WindowState.Maximized && footer.Visibility==Visibility.Collapsed &&
                viewport.ActualHeight==area.Height && original<viewport.ActualHeight,"F11 reserved a status strip");
            details.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); layout();
            Require(footer.Visibility==Visibility.Visible && Grid.GetRow(footer)==0 && !footer.IsHitTestVisible &&
                viewport.ActualHeight==area.Height,"fullscreen connection information displaced the picture or blocked its taskbar");
            details.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); full.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); layout();
            Require(!viewer.IsVisible && viewer.WindowState==WindowState.Normal && Grid.GetRow(footer)==1 &&
                footer.Visibility==Visibility.Visible && footer.IsHitTestVisible && viewport.ActualHeight==original,"normal window status or viewport lost on F11 exit");
            AudioControl<Button>(toolbar,"收起工具栏").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }
}
