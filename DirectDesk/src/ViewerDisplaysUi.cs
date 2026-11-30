using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Drawing.Rectangle;

namespace DirectDesk
{
    // Each view samples the same live bitmap. A change of layout never requires a second stream.
    internal sealed class DisplayRegion
    {
        private readonly ImageBrush view=new ImageBrush { ViewboxUnits=BrushMappingMode.Absolute,
            Stretch=Stretch.Fill, TileMode=TileMode.None };
        internal Int32Rect Pixels { get; private set; }

        internal void Set(BitmapSource source,Int32Rect region)
        {
            if(view.ImageSource!=source) view.ImageSource=source;
            if(Pixels!=region)
            {
                Pixels=region;
                if(!region.IsEmpty) view.Viewbox=new Rect(region.X,region.Y,region.Width,region.Height);
            }
        }

        internal void Draw(DrawingContext drawing,Rect target,ViewerCursor cursor)
        {
            var bitmap=view.ImageSource as BitmapSource;
            var pixels=Pixels;
            if(bitmap==null || pixels.IsEmpty || target.IsEmpty) return;
            drawing.DrawRectangle(view,null,target);
            if(cursor==null) return;
            double sx=target.Width/pixels.Width, sy=target.Height/pixels.Height;
            drawing.PushClip(new RectangleGeometry(target));
            cursor.DrawOverlay(drawing,new Rect(target.X-pixels.X*sx,target.Y-pixels.Y*sy,bitmap.PixelWidth*sx,bitmap.PixelHeight*sy),pixels);
            drawing.Pop();
        }
    }

    internal sealed class DisplaySlice : FrameworkElement
    {
        private readonly DisplayRegion region=new DisplayRegion();
        private ViewerCursor cursor;
        private bool fill;

        internal void Set(BitmapSource source,ViewerCursor overlay,Int32Rect pixels,bool stretch)
        {
            region.Set(source,pixels); cursor=overlay; fill=stretch; InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            var pixels=region.Pixels;
            region.Draw(drawing,ViewerCursor.ContentRect(ActualWidth,ActualHeight,pixels.Width,pixels.Height,fill),cursor);
        }
    }

    internal sealed partial class ViewerWindow
    {
        private readonly Button splitDisplays=Ui.Button("双窗口");
        private readonly DisplaySlice firstSlice=new DisplaySlice(), secondSlice=new DisplaySlice();
        private Window secondDisplayWindow;
        private Border secondDisplaySurface;
        private Grid desktopVisual;
        private ComboBox secondSelector;
        private TextBlock secondAccess;
        private Button secondFullscreen;
        private WindowState secondPreviousState;
        private bool secondFull,updatingDisplays;
        private int firstDisplay,secondDisplay,displayAfterClosing;
        private Rectangle displayUnion;
        private System.Drawing.Size projectionSize;
        private DesktopLayout.Projection displayProjection;
        private MonitorChoice[] displayChoices;
        private FittedDisplayOverview fittedOverview;
        private const string PhysicalArrangement="按远端排列";

        private void BuildDisplayUi(Panel toolbar)
        {
            displayChoices=session.Monitors.Select((name,i)=>new MonitorChoice(ScreenCaption(name,i))).ToArray();
            var choices=displayChoices.AsEnumerable();
            if(HasDisplayOverview)
            {
                displayUnion=session.MonitorBounds.Aggregate(Rectangle.Union);
                fittedOverview=new FittedDisplayOverview(session.MonitorBounds);
                choices=choices.Concat(new[]{new MonitorChoice("全部屏幕（"+displayChoices.Length+" 块）")});
            }
            monitors.ItemsSource=choices.ToArray();
            monitors.ItemContainerStyle=(Style)FindResource("MonitorMenuItem");
            monitors.SelectedIndex=0;
            monitors.MinWidth=118; monitors.MaxWidth=218; monitors.Margin=new Thickness(0,1,5,1);
            monitors.MaxDropDownHeight=380;
            AutomationProperties.SetName(monitors,"远端屏幕");
            ToolTipService.SetShowOnDisabled(monitors,true);
            toolbar.Children.Add(monitors);
            AutomationProperties.SetName(splitDisplays,"双窗口显示远端屏幕");
            ToolTipService.SetShowOnDisabled(splitDisplays,true);
            toolbar.Children.Add(splitDisplays);
            monitors.SelectionChanged+=(s,e)=>ChooseMainDisplay();
            splitDisplays.Click+=(s,e)=>{
                if(secondDisplayWindow==null) OpenSecondDisplay();
                else secondDisplayWindow.Close();
            };
            control.Checked+=(s,e)=>SetSecondDisplayCaption();
            control.Unchecked+=(s,e)=>SetSecondDisplayCaption();
            UpdateDisplayControls();
        }

        private sealed class MonitorChoice
        {
            private readonly string title;
            public string Caption { get; private set; }
            internal MonitorChoice(string name)
            {
                var size=Regex.Match(name,@"\s*·\s*(\d{1,5})\s*[×xX]\s*(\d{1,5})\s*$");
                string label=size.Success ? name.Substring(0,size.Index).TrimEnd() : name;
                int separator=label.IndexOf('·');
                title=separator>0 ? label.Substring(0,separator).TrimEnd() : label;
                Caption=size.Success ? label+" · "+size.Groups[1].Value+" × "+size.Groups[2].Value : label;
            }
            public override string ToString() { return title; }
        }

        private static string ScreenCaption(string name,int index)
        {
            if(string.IsNullOrWhiteSpace(name)) return "屏幕 "+(index+1);
            if(name.StartsWith("显示器 ",StringComparison.Ordinal)) return "屏幕 "+name.Substring(4);
            if(name.StartsWith("屏幕 ",StringComparison.Ordinal)) return name;
            return "屏幕 "+(index+1)+" · "+name;
        }

        private bool HasDisplayOverview
        {
            get { return session.Monitors.Length>1 && session.OverviewIndex==session.Monitors.Length &&
                session.MonitorBounds!=null && session.MonitorBounds.Length==session.Monitors.Length; }
        }

        private void ChooseMainDisplay()
        {
            int index=monitors.SelectedIndex;
            if(updatingDisplays || !online || index<0) return;
            if(secondDisplayWindow==null) { RequestDisplay(index); return; }
            if(index==session.OverviewIndex)
            {
                displayAfterClosing=index;
                secondDisplayWindow.Close();
                return;
            }
            ChooseSplitDisplays(index,index==secondDisplay ? firstDisplay : secondDisplay);
        }

        private void RequestDisplay(int index)
        {
            if(!online || closing || selectedMonitor==index) return;
            EndCanvasInput(); selectedMonitor=index; announcedMonitor=-1; screenReady=false;
            image.Visibility=Visibility.Hidden; ResetCursor(); UpdateDisplayFrames(); UpdateDisplayControls();
            session.SelectMonitor(index);
            Say("正在切换到"+CurrentDisplayCaption()+" …");
        }

        private string CurrentDisplayCaption()
        {
            if(secondDisplayWindow!=null) return "双窗口 · "+displayChoices[firstDisplay].Caption+" / "+displayChoices[secondDisplay].Caption;
            return selectedMonitor>=0 && selectedMonitor<displayChoices.Length ? displayChoices[selectedMonitor].Caption : "全部屏幕";
        }

        private void UpdateDisplayControls()
        {
            bool ready=online && screenReady && !closing;
            bool overview=HasDisplayOverview && secondDisplayWindow==null && selectedMonitor==session.OverviewIndex;
            if(overview && !zoom.Items.Contains(PhysicalArrangement)) zoom.Items.Add(PhysicalArrangement);
            else if(!overview && zoom.Items.Contains(PhysicalArrangement))
            {
                if(Equals(zoom.SelectedItem,PhysicalArrangement)) zoom.SelectedIndex=0;
                zoom.Items.Remove(PhysicalArrangement);
            }
            zoom.ToolTip=overview ? "适应窗口会等比平铺各屏。按远端排列可查看 Windows 中的实际位置。" : "画面显示比例";
            monitors.IsEnabled=ready && monitors.Items.Count>1;
            monitors.ToolTip=displayChoices.Length==1 ? displayChoices[0].Caption+"。对方此次只共享了一块屏幕。" :
                secondDisplayWindow==null ? "选择远端屏幕。"+CurrentDisplayCaption() : displayChoices[firstDisplay].Caption+"。选择副窗口的屏幕可交换两个窗口。";
            splitDisplays.IsEnabled=ready && HasDisplayOverview;
            splitDisplays.Content=secondDisplayWindow==null ? "双窗口" : "合并窗口";
            if(secondDisplayWindow!=null) splitDisplays.ToolTip="将两块屏幕合并回一个窗口";
            else if(HasDisplayOverview) splitDisplays.ToolTip="将两块远端屏幕分到可分别拖动、最大化的窗口";
            else if(displayChoices.Length==1) splitDisplays.ToolTip="需要被控端在「高级设置」同时共享至少两块独立屏幕。Windows 复制模式只提供一张桌面。";
            else splitDisplays.ToolTip="可在此切换单块屏幕。全部屏幕与双窗口需要两端均支持远端屏幕布局。";
            if(secondSelector!=null) secondSelector.IsEnabled=ready;
        }

        private void OpenSecondDisplay()
        {
            if(!HasDisplayOverview || !screenReady || !online || closing || secondDisplayWindow!=null) return;
            EndCanvasInput();
            firstDisplay=selectedMonitor>=0 && selectedMonitor<displayChoices.Length ? selectedMonitor : 0;
            secondDisplay=firstDisplay==0 ? 1 : 0;
            displayAfterClosing=firstDisplay;
            var window=new Window { Width=Math.Max(420,ActualWidth*0.83),Height=Math.Max(270,ActualHeight*0.83),
                MinWidth=310,MinHeight=210,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=Left+28,Top=Top+28,ShowInTaskbar=ShowInTaskbar,ShowActivated=IsActive };
            Ui.StyleWindow(window);
            secondDisplayWindow=window;
            var layout=new Grid(); window.Content=layout;
            var bar=new WrapPanel { Margin=new Thickness(9,5,9,5) };
            secondSelector=new ComboBox { ItemsSource=displayChoices,ItemContainerStyle=(Style)FindResource("MonitorMenuItem"),
                SelectedIndex=secondDisplay,MinWidth=126,MaxWidth=260,
                Margin=new Thickness(0,0,6,0),ToolTip="选择副窗口的屏幕" };
            AutomationProperties.SetName(secondSelector,"副窗口远端屏幕"); bar.Children.Add(secondSelector);
            secondFullscreen=Ui.Button("全屏 F11"); bar.Children.Add(secondFullscreen);
            secondFullscreen.Click+=(s,e)=>ToggleSecondDisplayFullscreen();
            var merge=Ui.Button("合并窗口"); bar.Children.Add(merge); merge.Click+=(s,e)=>window.Close();
            secondAccess=new TextBlock { VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(9,0,1,0),
                Foreground=Ui.Brush("MutedBrush") }; bar.Children.Add(secondAccess);
            secondDisplaySurface=new Border { Background=Brushes.Black,Focusable=true,Child=secondSlice };
            AutomationProperties.SetName(secondDisplaySurface,"副窗口远端画面");
            layout.Children.Add(secondDisplaySurface);
            layout.Children.Add(new ViewerToolbar(bar,secondDisplaySurface,()=>secondSelector!=null && secondSelector.IsDropDownOpen));
            InputMethod.SetIsInputMethodEnabled(secondDisplaySurface,false);
            WireSecondDisplayInput(window,secondDisplaySurface);
            secondSelector.DropDownOpened+=(s,e)=>EndCanvasInput();
            secondSelector.SelectionChanged+=(s,e)=>{
                if(updatingDisplays || secondSelector.SelectedIndex<0) return;
                int choice=secondSelector.SelectedIndex;
                ChooseSplitDisplays(choice==firstDisplay ? secondDisplay : firstDisplay,choice);
            };
            window.Closed+=(s,e)=>SecondDisplayClosed();
            if(surface.Child==fittedOverview) fittedOverview.Clear();
            surface.Child=null;
            surface.Child=firstSlice;
            ChooseSplitDisplays(firstDisplay,secondDisplay);
            RequestDisplay(session.OverviewIndex);
            window.Show();
        }

        private void ChooseSplitDisplays(int mainIndex,int otherIndex)
        {
            EndCanvasInput();
            firstDisplay=mainIndex; secondDisplay=otherIndex; displayAfterClosing=firstDisplay;
            updatingDisplays=true;
            try { monitors.SelectedIndex=mainIndex; secondSelector.SelectedIndex=otherIndex; }
            finally { updatingDisplays=false; }
            SetSecondDisplayCaption(); ApplyZoom(); UpdateDisplayFrames(); UpdateDisplayControls(); UpdateDetails();
        }

        private void SetSecondDisplayCaption()
        {
            if(secondDisplayWindow==null) return;
            secondDisplayWindow.Title=displayChoices[secondDisplay].Caption+" · "+session.HostName;
            secondSelector.ToolTip=displayChoices[secondDisplay].Caption+"。选择副窗口的屏幕。";
            secondAccess.Text=session.CanControl && control.IsChecked==true ? "可操作" : "仅观看";
        }

        private void SecondDisplayClosed()
        {
            EndCanvasInput();
            firstSlice.Set(null,null,Int32Rect.Empty,false); secondSlice.Set(null,null,Int32Rect.Empty,false);
            secondDisplaySurface.Child=null;
            secondDisplayWindow=null; secondDisplaySurface=null; secondSelector=null; secondAccess=null; secondFullscreen=null; secondFull=false;
            surface.Child=null;
            surface.Child=desktopVisual;
            updatingDisplays=true;
            try { monitors.SelectedIndex=displayAfterClosing; } finally { updatingDisplays=false; }
            if(online && !closing) RequestDisplay(displayAfterClosing);
            ApplyZoom(); UpdateDisplayControls(); UpdateDetails();
        }

        private void ToggleSecondDisplayFullscreen()
        {
            var window=secondDisplayWindow;
            if(window==null) return;
            EndCanvasInput();
            if(!secondFull)
            {
                secondPreviousState=window.WindowState; window.WindowState=WindowState.Normal;
                window.WindowStyle=WindowStyle.None; window.ResizeMode=ResizeMode.NoResize; window.WindowState=WindowState.Maximized;
            }
            else
            {
                window.WindowState=WindowState.Normal; window.WindowStyle=WindowStyle.SingleBorderWindow;
                window.ResizeMode=ResizeMode.CanResize; window.WindowState=secondPreviousState;
            }
            secondFull=!secondFull;
            secondFullscreen.Content=secondFull ? "退出全屏 F11" : "全屏 F11";
            secondDisplaySurface.Focus(); Post(RefreshKeyboardCapture);
        }

        private DesktopLayout.Projection ProjectionFor(BitmapSource bitmap)
        {
            var size=new System.Drawing.Size(bitmap.PixelWidth,bitmap.PixelHeight);
            if(displayProjection==null || projectionSize!=size)
            {
                displayProjection=new DesktopLayout.Projection(displayUnion,session.MonitorBounds,size);
                projectionSize=size;
            }
            return displayProjection;
        }

        private Int32Rect DisplayPixels(int index,BitmapSource bitmap)
        {
            var area=ProjectionFor(bitmap).Areas[index];
            return area.Width==0 || area.Height==0 ? Int32Rect.Empty : new Int32Rect(area.X,area.Y,area.Width,area.Height);
        }

        private Int32Rect MainDisplayPixels()
        {
            var bitmap=frames.Bitmap;
            if(bitmap==null) return Int32Rect.Empty;
            return secondDisplayWindow!=null && selectedMonitor==session.OverviewIndex && screenReady
                ? DisplayPixels(firstDisplay,bitmap) : new Int32Rect(0,0,bitmap.PixelWidth,bitmap.PixelHeight);
        }

        private bool HasDisplayPixels(Border canvas)
        {
            if(secondDisplayWindow==null) return canvas==surface && (fittedOverview==null || surface.Child!=fittedOverview || fittedOverview.HasPixels);
            if(canvas!=surface && canvas!=secondDisplaySurface) return false;
            var bitmap=frames.Bitmap;
            return screenReady && bitmap!=null && selectedMonitor==session.OverviewIndex && announcedMonitor==selectedMonitor &&
                !DisplayPixels(canvas==surface ? firstDisplay : secondDisplay,bitmap).IsEmpty;
        }

        private void UpdateDisplayFrames()
        {
            var bitmap=frames.Bitmap;
            bool ready=online && !closing && bitmap!=null && screenReady && selectedMonitor==session.OverviewIndex && announcedMonitor==selectedMonitor;
            if(secondDisplayWindow==null)
            {
                bool fit=ready && fittedOverview!=null && zoom.SelectedIndex==0;
                if(fit) fittedOverview.Set(bitmap,pointerLayer,ProjectionFor(bitmap));
                else if(fittedOverview!=null && surface.Child==fittedOverview) fittedOverview.Clear();
                var content=fit ? (UIElement)fittedOverview : desktopVisual;
                if(surface.Child!=content) surface.Child=content;
                return;
            }
            if(!ready)
            {
                firstSlice.Set(null,null,Int32Rect.Empty,false); secondSlice.Set(null,null,Int32Rect.Empty,false); return;
            }
            firstSlice.Set(bitmap,pointerLayer,DisplayPixels(firstDisplay,bitmap),zoom.SelectedIndex==1);
            secondSlice.Set(bitmap,pointerLayer,DisplayPixels(secondDisplay,bitmap),false);
        }

        private bool MapDisplayPoint(Border canvas,Point point,bool clamp,out ushort x,out ushort y)
        {
            x=y=0; var bitmap=frames.Bitmap;
            if(bitmap==null || canvas==null) return false;
            bool isMain=canvas==surface;
            if(!isMain && canvas!=secondDisplaySurface) return false;
            bool original=isMain && zoom.SelectedIndex==1;
            int index;
            ushort localX,localY;
            if(secondDisplayWindow==null)
            {
                if(fittedOverview==null || surface.Child!=fittedOverview)
                    return MapPoint(point,canvas.ActualWidth,canvas.ActualHeight,bitmap.PixelWidth,bitmap.PixelHeight,clamp,out x,out y,original);
                if(!fittedOverview.TryMap(point,clamp,out index,out localX,out localY)) return false;
            }
            else
            {
                if(!screenReady || selectedMonitor!=session.OverviewIndex || announcedMonitor!=selectedMonitor) return false;
                index=isMain ? firstDisplay : secondDisplay;
                var pixels=DisplayPixels(index,bitmap);
                if(!MapPoint(point,canvas.ActualWidth,canvas.ActualHeight,pixels.Width,pixels.Height,clamp,out localX,out localY,original)) return false;
            }
            var area=session.MonitorBounds[index];
            x=MapDisplayAxis(localX,area.Left-displayUnion.Left,area.Width,displayUnion.Width);
            y=MapDisplayAxis(localY,area.Top-displayUnion.Top,area.Height,displayUnion.Height);
            return true;
        }

        private static ushort MapDisplayAxis(ushort local,int offset,int extent,int total)
        { return total<=1 ? (ushort)0 : (ushort)Math.Round((offset*65535.0+local*(extent-1.0))/(total-1.0)); }
    }
}
