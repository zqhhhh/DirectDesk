using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DirectDesk
{
    internal enum TransferKind { Clipboard, Upload, Download, Import }

    // One non-modal stack per UI thread. It must remain visible when Explorer is in
    // the foreground and the viewer has been minimized for a desktop paste.
    internal sealed class TransferPopup : Window
    {
        [ThreadStatic] private static TransferPopup current;
        private readonly StackPanel stack = new StackPanel();
        private readonly Forms.Screen monitor;
        private readonly bool offscreen;
        private bool placing;

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int cx,int cy,uint flags);

        private TransferPopup(Window origin)
        {
            Ui.StyleWindow(this);
            Title="DirectDesk · 文件传输";
            WindowStyle=WindowStyle.None; ResizeMode=ResizeMode.NoResize;
            AllowsTransparency=true; Background=Brushes.Transparent;
            SizeToContent=SizeToContent.Height; Width=408; FontSize=14;
            ShowActivated=false; ShowInTaskbar=false; Topmost=true;
            WindowStartupLocation=WindowStartupLocation.Manual;
            offscreen=!origin.ShowInTaskbar && origin.WindowState!=WindowState.Minimized &&
                origin.Left+origin.ActualWidth<SystemParameters.VirtualScreenLeft;
            IntPtr foreground=GetForegroundWindow();
            monitor=Forms.Screen.FromHandle(foreground!=IntPtr.Zero ? foreground : new WindowInteropHelper(origin).Handle);
            Left=offscreen ? origin.Left : SystemParameters.WorkArea.Right-Width-18;
            Top=offscreen ? origin.Top : SystemParameters.WorkArea.Bottom-218;
            Content=new ScrollViewer { Content=stack, HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Focusable=false };
            SizeChanged+=(s,e)=>Place();
            Loaded+=(s,e)=>Place();
            Closed+=(s,e)=>{ if(current==this) current=null; };
        }
        private void Place()
        {
            if(placing || offscreen || ActualWidth<=0 || ActualHeight<=0) return;
            var source=PresentationSource.FromVisual(this);
            if(source==null || source.CompositionTarget==null) return;
            placing=true;
            try
            {
                var dpi=source.CompositionTarget.TransformToDevice;
                var area=monitor.WorkingArea;
                MaxHeight=Math.Max(90,area.Height/dpi.M22-36);
                MaxWidth=Math.Max(240,area.Width/dpi.M11-36);
                int left=area.Right-(int)Math.Ceiling((ActualWidth+18)*dpi.M11);
                int top=area.Bottom-(int)Math.Ceiling((ActualHeight+18)*dpi.M22);
                // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE, in physical screen pixels.
                SetWindowPos(new WindowInteropHelper(this).Handle,IntPtr.Zero,Math.Max(area.Left,left),Math.Max(area.Top,top),0,0,0x15);
            }
            finally { placing=false; }
        }
        internal static void Add(Window origin,Border card)
        {
            if(current==null) current=new TransferPopup(origin);
            current.stack.Children.Insert(0,card);
            if(!current.IsVisible) current.Show();
            else ((ScrollViewer)current.Content).ScrollToTop();
        }
        internal static void Remove(Border card)
        {
            var parent=card.Parent as StackPanel;
            if(parent==null) return;
            parent.Children.Remove(card);
            if(current!=null && current.stack==parent && parent.Children.Count==0) current.Close();
        }
    }

    // Only accessed on the WPF dispatcher. Each notice is bound to one specific batch.
    internal sealed class TransferNotice
    {
        private readonly Window origin;
        private readonly TransferKind kind;
        private readonly Action stop;
        private readonly DispatcherTimer hide;
        private bool collapsed,finished,canceling;
        private Border card;
        private Button fold,cancel;
        private TextBlock heading,percent,fileName,index,amount,speed,status;
        private ProgressBar bar;
        private Path symbol,chevron;

        internal TransferNotice(Window origin,TransferKind kind,Action stop)
        {
            this.origin=origin; this.kind=kind; this.stop=stop;
            hide=new DispatcherTimer(DispatcherPriority.Background,origin.Dispatcher);
            hide.Tick+=(s,e)=>Dismiss();
        }
        private T Part<T>(string name) where T:FrameworkElement { return (T)card.FindName(name); }
        private void Create()
        {
            using(var xml=typeof(TransferNotice).Assembly.GetManifestResourceStream("DirectDesk.TransferCard.xaml"))
                card=(Border)XamlReader.Load(xml);
            cancel=Part<Button>("Cancel"); fold=Part<Button>("Fold"); bar=Part<ProgressBar>("Total");
            heading=Part<TextBlock>("Heading"); percent=Part<TextBlock>("Percent"); fileName=Part<TextBlock>("FileName");
            index=Part<TextBlock>("Index"); amount=Part<TextBlock>("Amount"); speed=Part<TextBlock>("Speed");
            status=Part<TextBlock>("Status"); symbol=Part<Path>("Symbol"); chevron=Part<Path>("Chevron");
            fold.Click+=(s,e)=>{ if(finished) Dismiss(); else { collapsed=!collapsed; Layout(); } };
            cancel.Click+=(s,e)=>RequestCancel();
        }
        private void Layout()
        {
            Part<FrameworkElement>("Current").Visibility=Part<FrameworkElement>("Details").Visibility=
                collapsed ? Visibility.Collapsed : Visibility.Visible;
            chevron.Data=Geometry.Parse(finished ? "M3,3 L11,11 M11,3 L3,11" :
                (collapsed ? "M2,5 L7,10 L12,5" : "M2,9 L7,4 L12,9"));
            string label=finished ? "关闭提示" : (collapsed ? "展开传输进度" : "收起传输进度");
            fold.ToolTip=label; AutomationProperties.SetName(fold,label);
        }
        private void SetState(string title,string geometry,string color,string background)
        {
            heading.Text=title; symbol.Data=Geometry.Parse(geometry);
            percent.Foreground=bar.Foreground=symbol.Stroke=Ui.Brush(color);
            Part<Border>("Badge").Background=new SolidColorBrush((Color)ColorConverter.ConvertFromString(background));
            cancel.Visibility=finished ? Visibility.Collapsed : Visibility.Visible;
            cancel.IsEnabled=!canceling;
            Layout();
        }
        private void Schedule(int milliseconds)
        {
            hide.Stop(); hide.Interval=TimeSpan.FromMilliseconds(milliseconds); hide.Start();
        }
        private void Message(string value)
        {
            status.Text=value;
            status.ToolTip=value;
        }
        internal static string Estimate(long remaining,long rate)
        {
            if(remaining<=0) return "正在校验文件";
            if(rate<=0) return "正在计算剩余时间…";
            long seconds=(long)Math.Ceiling(remaining/(double)rate);
            if(seconds<60) return "预计还需 "+seconds+" 秒";
            if(seconds<3600) return "预计还需 "+seconds/60+" 分 "+seconds%60+" 秒";
            if(seconds>=86400) return "预计还需 "+seconds/86400+" 天 "+seconds/3600%24+" 小时";
            return "预计还需 "+seconds/3600+" 小时 "+seconds/60%60+" 分";
        }
        private void RequestCancel()
        {
            if(finished || canceling) return;
            canceling=true; cancel.IsEnabled=false; Message("正在取消…");
            stop();
        }
        internal void Update(FileTransferProgress p,bool verified=false)
        {
            if(canceling) return;
            hide.Stop();
            bool show=card==null;
            if(show || finished)
            {
                if(show) Create();
                finished=false;
                string title=kind==TransferKind.Upload ? "正在上传文件" : kind==TransferKind.Download ? "正在下载文件" :
                    kind==TransferKind.Import ? "正在添加文件" : "正在接收文件";
                SetState(title,kind==TransferKind.Upload ? "M9,12 L9,2 M5,6 L9,2 L13,6 M2,12 L2,16 L16,16 L16,12" :
                    "M9,2 L9,12 M5,8 L9,12 L13,8 M2,12 L2,16 L16,16 L16,12","SilverBrush","#253C36");
            }
            fileName.Text=p.Name; fileName.ToolTip=p.Name;
            index.Text=p.Index+" / "+p.Count;
            amount.Text=FileExchange.Size(p.BatchBytes)+" / "+FileExchange.Size(p.BatchSize);
            speed.Text=p.BytesPerSecond>0 ? FileExchange.Size(p.BytesPerSecond)+"/秒" : "";
            double value=verified && p.BatchSize==0 ? 100.0*p.Index/p.Count : p.Percent;
            bar.Value=Math.Min(99,Math.Max(0,value));
            percent.Text=((int)bar.Value)+"%";
            AutomationProperties.SetName(bar,heading.Text+" "+p.Index+" / "+p.Count+"，"+percent.Text);
            if(verified && p.Index==p.Count) Complete();
            else if(verified)
            {
                // Shell consumers may read only a subset, or request the files out of order.
                Message("已校验 "+p.Index+" 个文件");
                Schedule(2500);
            }
            else if(p.FileBytes==p.FileSize) Message(kind==TransferKind.Upload ? "等待远端确认…" :
                kind==TransferKind.Import ? "正在保存文件…" : "正在校验文件…");
            else Message(Estimate(p.BatchSize-p.BatchBytes,p.BytesPerSecond));
            if(show) TransferPopup.Add(origin,card);
        }
        internal void Complete()
        {
            if(card==null) return;
            finished=true;
            bar.Value=100; percent.Text="100%";
            string title=kind==TransferKind.Upload ? "上传完成" : kind==TransferKind.Download ? "下载完成" :
                kind==TransferKind.Import ? "添加完成" : "文件已就绪";
            AutomationProperties.SetName(bar,title+"，100%");
            SetState(title,"M2,9 L7,14 L16,4","SilverBrush","#253C36");
            Message(kind==TransferKind.Clipboard ? "已校验，交由 Windows 粘贴" : kind==TransferKind.Import ? "已添加到本机收发文件夹" : "文件已校验");
            Schedule(2200);
        }
        internal void Interrupt(string reason)
        {
            if(card!=null && !canceling && bar.Value<100) Stopped(false,reason);
        }
        internal void Stopped(bool canceled,string reason)
        {
            if(card==null) return;
            finished=true; collapsed=false; speed.Text="";
            SetState(canceled ? "已取消传输" : "传输未完成",canceled ? "M4,4 L14,14 M14,4 L4,14" :
                "M9,2 L9,10 M9,14 L9,15",canceled ? "MutedBrush" : "DangerBrush",canceled ? "#343538" : "#452E2B");
            AutomationProperties.SetName(bar,heading.Text+"，"+percent.Text);
            Message(reason); Schedule(canceled ? 2400 : 9000);
        }
        internal void Dismiss()
        {
            hide.Stop();
            if(card==null) return;
            TransferPopup.Remove(card);
            card=null;
            fold=cancel=null;
            heading=percent=fileName=index=amount=speed=status=null;
            bar=null; symbol=chevron=null;
        }
    }
}
