using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DirectDesk
{
    internal sealed class FramePresenter
    {
        internal WriteableBitmap Bitmap { get; private set; }
        private byte[] pixels = new byte[0];
        internal void Apply(byte[] data, bool enhanced = false)
        {
            using (var r = Packet.Reader(data))
            {
                r.ReadInt32(); int width = r.ReadUInt16(), height = r.ReadUInt16(), count = r.ReadUInt16();
                Packet.Check(width > 0 && height > 0 && width <= 4096 && height <= 4096 && (long)width * height <= 8388608 && count > 0 && count <= 24);
                bool reset = Bitmap == null || Bitmap.PixelWidth != width || Bitmap.PixelHeight != height;
                if (reset) Bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                for (int i=0; i<count; i++)
                {
                    int x = r.ReadUInt16(), y = r.ReadUInt16(), w = r.ReadUInt16(), h = r.ReadUInt16();
                    int format = r.ReadInt32();
                    Packet.Check(w > 0 && h > 0 && x + w <= width && y + h <= height);
                    Packet.Check(!reset || (count == 1 && x == 0 && y == 0 && w == width && h == height));
                    int stride = w * 4, bytes = stride * h;
                    if (pixels.Length < bytes) pixels = new byte[bytes];
                    if (enhanced && format == DesktopFormat.CopyRect)
                    {
                        int sx = r.ReadUInt16(), sy = r.ReadUInt16();
                        Packet.Check(!reset && i == 0 && sx + w <= width && sy + h <= height);
                        Bitmap.CopyPixels(new Int32Rect(sx,sy,w,h), pixels, stride, 0);
                    }
                    else
                    {
                        bool lossless = enhanced && format == DesktopFormat.Lossless;
                        int length = lossless ? r.ReadInt32() : format, offset = (int)r.BaseStream.Position;
                        Packet.Check(length > 0 && length <= data.Length - offset && (lossless || length >= 4));
                        using (var encoded = new MemoryStream(data, offset, length, false))
                        {
                            if (lossless)
                            {
                                using (var inflater = new DeflateStream(encoded, CompressionMode.Decompress))
                                {
                                    int done = 0;
                                    while (done < bytes)
                                    {
                                        int n = inflater.Read(pixels,done,bytes-done); Packet.Check(n > 0); done += n;
                                    }
                                    Packet.Check(inflater.ReadByte() == -1);
                                }
                            }
                            else
                            {
                                var jpeg = new JpegBitmapDecoder(encoded, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
                                var source = jpeg.Frames[0]; Packet.Check(source.PixelWidth == w && source.PixelHeight == h);
                                new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0).CopyPixels(pixels, stride, 0);
                            }
                        }
                        r.BaseStream.Position += length;
                    }
                    Bitmap.WritePixels(new Int32Rect(x,y,w,h), pixels,stride,0);
                }
                Packet.Check(r.BaseStream.Position == data.Length);
            }
        }
    }
    internal sealed partial class ViewerWindow : Window
    {
        private readonly ViewerConnection session;
        private readonly Link invite;
        private readonly Action reconnect;
        private readonly FramePresenter frames = new FramePresenter();
        private readonly ViewerCursor pointerLayer;
        private CursorState cursorState=new CursorState { Role=CursorState.InFrame };
        private int lastPointer;
        private readonly Image image = new Image { Stretch = Stretch.Uniform, IsHitTestVisible = false };
        private readonly Border surface = new Border { Background = Brushes.Black, Focusable = true };
        private readonly ViewerToolbar toolbar;
        private readonly TextBlock stats = new TextBlock(), notice = new TextBlock(), details = new TextBlock();
        private readonly Border footer=new Border { VerticalAlignment=VerticalAlignment.Bottom };
        private readonly ComboBox monitors = new ComboBox(), profiles = new ComboBox(), rates = new ComboBox(), zoom = new ComboBox();
        internal event Action<int> QualitySelected, FrameRateSelected;
        private readonly ScrollViewer viewport = new ScrollViewer {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Background = Brushes.Black, Focusable = false
        };
        private readonly CheckBox control = new CheckBox { Content = "操作键鼠", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5,0,9,0) };
        private readonly Button fullscreen = Ui.Button("全屏 F11"), again = Ui.Button("重新连接"), end=Ui.Button("断开");
        private readonly ContextMenu actions = new ContextMenu();
        private readonly Button tools = Ui.Button("会话工具  ▾");
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.1) };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private ExchangeWindow files;
        private WindowState previousState;
        private bool full, closing, online = true, screenReady;
        private readonly LocalTextCopy localCopy;
        private readonly Action<ClipboardFileOffer,Func<int,Task<string>>> publishFiles;
        private readonly Action<ClipboardFileOffer> revokeFiles;
        private readonly Dictionary<ClipboardDownloads,TransferNotice> clipboardTransfers=new Dictionary<ClipboardDownloads,TransferNotice>();
        private ClipboardDownloads fileCopy;
        private int manualCopy;
        private int selectedMonitor, announcedMonitor = -1, pressed;
        private long oldFrames, oldBytes, oldTime;
        internal ViewerWindow(ViewerConnection connection, Link link, int quality, Action onReconnect,LocalTextCopy localClipboard=null,
            Action<ClipboardFileOffer,Func<int,Task<string>>> filePublisher=null,Action<ClipboardFileOffer> fileRevoker=null)
        {
            session = connection; invite = link; reconnect = onReconnect;
            localCopy=localClipboard ?? new LocalTextCopy(DesktopClipboardListener.GetClipboardSequenceNumber,WorkbenchDialogs.CopyPrivate);
            localCopy.Skipped=Say;
            publishFiles=filePublisher ?? ShellFileClipboard.Publish;
            revokeFiles=fileRevoker ?? ShellFileClipboard.Revoke;
            Ui.StyleWindow(this); Title = session.HostName + " · 直连桌面"; FontSize = 13;
            Width = Math.Min(1160,SystemParameters.WorkArea.Width); Height = Math.Min(790,SystemParameters.WorkArea.Height);
            MinWidth = 620; MinHeight = 360; WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var root=new Grid(); Content=root;
            root.RowDefinitions.Add(new RowDefinition()); root.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            var workspace=new Grid(); root.Children.Add(workspace);
            var bar = new StackPanel { Margin = new Thickness(7,4,5,4) };
            var first = new WrapPanel(); bar.Children.Add(first);
            profiles.ItemsSource = Quality.All; profiles.SelectedIndex = quality; profiles.MinWidth = 155;
            profiles.VerticalAlignment = VerticalAlignment.Center; profiles.Margin = new Thickness(0,1,6,1); profiles.ToolTip = "画质";
            System.Windows.Automation.AutomationProperties.SetName(profiles,"会话画质");
            first.Children.Add(profiles);
            rates.ItemsSource = Quality.FrameRates; rates.SelectedItem = session.TargetFps; rates.MinWidth = 100;
            rates.ItemTemplate = (DataTemplate)FindResource("FrameRateOption"); rates.Margin = new Thickness(0,1,6,1);
            System.Windows.Automation.AutomationProperties.SetName(rates,"会话目标帧率");
            rates.IsEnabled = session.IndependentFrameRate;
            rates.ToolTip = rates.IsEnabled ? "目标帧率" : "当前被控端按画质固定帧率，升级到 1.3.1 或更新版本可单独调整。";
            ToolTipService.SetShowOnDisabled(rates,true); first.Children.Add(rates);
            zoom.Items.Add("适应窗口"); zoom.Items.Add("原始像素 1:1"); zoom.SelectedIndex = 0;
            System.Windows.Automation.AutomationProperties.SetName(zoom,"画面缩放");
            zoom.MinWidth = 124; zoom.ToolTip = "画面显示比例"; zoom.Margin = new Thickness(0,1,6,1); first.Children.Add(zoom);
            BuildDisplayUi(first);
            control.IsEnabled = session.CanControl; control.IsChecked = session.CanControl;
            if(session.CanControl) control.ToolTip="移入画面即可移动鼠标。点击画面后，键盘才会发送到远端。";
            if (!session.CanControl) control.Content = "仅观看";
            first.Children.Add(control); BuildKeyboardMenu(first); BuildAudioUi(first,bar); first.Children.Add(tools); first.Children.Add(fullscreen); first.Children.Add(again);
            again.Visibility = Visibility.Collapsed; again.Click += (s,e) => { Close(); reconnect(); };
            first.Children.Add(end); end.Click += (s,e) => Close();
            fullscreen.Click += (s,e) => ToggleFullscreen();
            if (session.CanControl && session.CanClipboard)
            {
                var selection=Add("复制远端所选到本机    Ctrl+C",CopyRemoteSelection);
                selection.ToolTip="选中远端文字或文件后使用。多人控制时，只回传到发起复制的电脑。";
                var paste=Add("粘贴本机文字到远端    Ctrl+V",PasteLocalText);
                paste.ToolTip="点进远端输入框后，点击此处或按 Ctrl+V。多人控制时，所有人都能看到输入的内容。";
                var put=Add("仅写入远端剪贴板",SendClipboard);
                put.ToolTip="把本机文字放入远端剪贴板，不在当前输入框粘贴。";
                var get=Add("读取远端剪贴板文字",()=>{
                    if(SharedClipboard) { CopyRemoteSelection(); return; }
                    manualCopy=localCopy.Begin(); session.Queue(Kind.ClipGet,new byte[0]); Say("正在读取远端文本 …");
                });
                get.ToolTip="仅单人控制时可读取远端剪贴板的普通文本。";
                var send=Add("将本机文字输入远端…",PreviewLocalText);
                send.ToolTip="先预览再输入到远端光标处，不覆盖其他成员的剪贴板。";
                actions.Opened+=(s,e)=>{
                    selection.Visibility=session.AutomaticCopy ? Visibility.Visible : Visibility.Collapsed;
                    selection.IsEnabled=paste.IsEnabled=InputAllowed;
                    get.Visibility=put.Visibility=SharedClipboard ? Visibility.Collapsed : Visibility.Visible;
                    get.IsEnabled=put.IsEnabled=InputAllowed;
                    send.Visibility=SharedClipboard ? Visibility.Visible : Visibility.Collapsed;
                    send.IsEnabled=InputAllowed;
                };
            }
            if (session.CanControl)
            {
                Add("输入文字…", TypeText);
            }
            if (session.CanFiles)
            {
                var fileMenu = Add("文件收发…", OpenFiles);
                fileMenu.ToolTip="两端使用 1.8.0 或更高版本并获准文件剪贴板时，也可以从远端桌面直接复制文件到本机。";
                session.FileAccessStopped = () => Post(() => {
                    fileMenu.IsEnabled = false;
                    StopFileCopies(SessionFilePermission.StopMessage);
                    if (files != null) files.Interrupt(SessionFilePermission.StopMessage);
                    Say(SessionFilePermission.StopMessage);
                });
            }
            Add("连接信息", () => {
                details.Visibility = details.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                UpdateFooter(); UpdateDetails();
            });
            actions.Style = (Style)FindResource("ToolMenu");
            tools.ContextMenu = actions;
            tools.Visibility = actions.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            tools.Click += (s,e) => { actions.PlacementTarget = tools; actions.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; actions.IsOpen = true; };
            var bottom=new StackPanel { Margin=new Thickness(12,5,12,5) }; footer.Child=bottom; Grid.SetRow(footer,1); root.Children.Add(footer);
            System.Windows.Automation.AutomationProperties.SetName(footer,"会话状态栏");
            System.Windows.Automation.AutomationProperties.SetName(stats,"画面与网络状态");
            stats.FontFamily = (FontFamily)FindResource("DataFont"); stats.Foreground = Ui.Brush("MutedBrush");
            stats.Text = "正在接收画面 …"; stats.TextWrapping = TextWrapping.Wrap; bottom.Children.Add(stats);
            notice.Foreground = Ui.Brush("TextBrush"); notice.TextWrapping = TextWrapping.Wrap; notice.Visibility = Visibility.Collapsed; bottom.Children.Add(notice);
            details.Foreground = Ui.Brush("MutedBrush"); details.TextWrapping = TextWrapping.Wrap;
            details.Margin = new Thickness(0,4,0,2); details.Visibility = Visibility.Collapsed; bottom.Children.Add(details);
            pointerLayer=new ViewerCursor(frames);
            desktopVisual=new Grid { ClipToBounds=true }; desktopVisual.Children.Add(image); desktopVisual.Children.Add(pointerLayer);
            surface.Child = desktopVisual; var stage = new Grid(); stage.Children.Add(surface); viewport.Content = stage;
            workspace.Children.Add(viewport);
            toolbar=new ViewerToolbar(bar,surface,()=>profiles.IsDropDownOpen || rates.IsDropDownOpen || zoom.IsDropDownOpen ||
                monitors.IsDropDownOpen || audioOutput.IsDropDownOpen || audioInput.IsDropDownOpen || actions.IsOpen || keyboardMenu.IsOpen);
            workspace.Children.Add(toolbar); InputMethod.SetIsInputMethodEnabled(surface,false);
            audioPanel.IsVisibleChanged+=(s,e)=>UpdateAudioLevels();
            zoom.SelectionChanged += (s,e) => { ReleaseAll(); ApplyZoom(); RefreshCursor(); };
            DpiChanged += (s,e) => Post(ApplyZoom);
            RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.LowQuality);
            profiles.SelectionChanged += (s,e) => {
                if (!online || profiles.SelectedIndex < 0) return;
                session.SetQuality(profiles.SelectedIndex);
                if (!session.IndependentFrameRate) rates.SelectedItem = session.TargetFps;
                if (QualitySelected != null) QualitySelected(profiles.SelectedIndex);
            };
            rates.SelectionChanged += (s,e) => {
                if (!online || !session.IndependentFrameRate || !(rates.SelectedItem is int)) return;
                int rate = (int)rates.SelectedItem; session.SetFrameRate(rate);
                if (FrameRateSelected != null) FrameRateSelected(rate);
            };
            control.Unchecked += (s,e) => { localCopy.Clear(); StopFileCopies("键鼠操作已关闭，文件复制已停止。"); EndCanvasInput(); RefreshCursor(); };
            control.Checked += (s,e) => { ReleaseAll(); RefreshKeyboardCapture(); RefreshCursor(); };
            WireInput();
            session.MonitorChanged = m => Dispatcher.Invoke(new Action(() => { announcedMonitor = m; ResetCursor(); }));
            session.CursorChanged = cursor => Dispatcher.Invoke(new Action(() => {
                if(!closing && selectedMonitor==announcedMonitor) { cursorState=cursor; RefreshCursor(); }
            }));
            session.Notice = text => Post(() => Say(text));
            session.ClipboardReceived = text => Post(() => { int id=manualCopy; manualCopy=0; ReceiveCopiedText(id,text,false); });
            if(session.CanClipboard && session.CanControl)
            {
                session.CopiedTextReceived=(id,text)=>Post(()=>ReceiveCopiedText(id,text,true));
                if(session.CanFiles) session.CopiedFilesReceived=offer=>Post(()=>ReceiveCopiedFiles(offer));
            }
            timer.Tick += (s,e) => UpdateStats();
            Loaded += (s,e) => { surface.Focus(); timer.Start(); Listen(); };
            Closing += (s,e) => { ReleaseAll(); systemKeys.Disable(); };
            Closed += (s,e) => { closing = true; if(secondDisplayWindow!=null) secondDisplayWindow.Close(); systemKeys.Dispose(); timer.Stop(); localCopy.Clear(); StopFileCopies(); pointerLayer.Dispose(); if (files != null) files.Close(); session.Dispose(); };
            Deactivated += (s,e) => { systemKeys.Disable(); ReleaseAll(); };
            Activated += (s,e) => Post(RefreshKeyboardCapture);
        }
        private MenuItem Add(string text, Action action)
        {
            var item = new MenuItem { Header = text, Style = (Style)FindResource("ToolMenuItem") }; actions.Items.Add(item);
            item.Click += (s,e) => { try { action(); } catch (Exception ex) { Say(Ui.Error(ex)); } };
            return item;
        }
        internal void StartMirrored()
        {
            Title = session.HostName + " · 只读镜像";
            Loaded += (s,e) => { if (!full) ToggleFullscreen(); };
        }
        private void Post(Action action)
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => { if (!closing) action(); }));
        }
        private async void Listen()
        {
            string reason = "连接已结束。";
            try
            {
                await Task.Run(() => session.Receive(data => Dispatcher.Invoke(new Action(() => {
                    if (closing) return;
                    frames.Apply(data, session.EnhancedFrames);
                    if (!ReferenceEquals(image.Source, frames.Bitmap)) { image.Source = frames.Bitmap; ApplyZoom(); }
                    if (!screenReady && selectedMonitor == announcedMonitor) { screenReady = true; image.Visibility=Visibility.Visible; ApplyZoom(); UpdateDisplayControls(); Say(""); RefreshKeyboardCapture(); }
                    UpdateDisplayFrames();
                    RefreshCursor();
                }))));
            }
            catch (Exception e) { reason = Ui.Error(e); }
            if (closing) return;
            CloseAudioUi();
            systemKeys.Disable(); ReleaseAll(); online = false; localCopy.Clear(); timer.Stop();
            StopFileCopies("连接已断开，请重新连接后复制。");
            if (files != null) files.Interrupt("连接已断开，请重新连接后传输。");
            image.Source = null; ResetCursor();
            if(secondDisplayWindow!=null) secondDisplayWindow.Close(); UpdateDisplayFrames(); UpdateDisplayControls();
            details.Visibility = Visibility.Collapsed; actions.IsOpen = false;
            keyboardMenu.IsOpen = false;
            shortcutTarget.IsEnabled = tools.IsEnabled = profiles.IsEnabled = rates.IsEnabled = monitors.IsEnabled = control.IsEnabled = zoom.IsEnabled = false;
            again.Visibility = Visibility.Visible; end.Content="关闭窗口"; toolbar.ShowCommands(); stats.Text = "连接已断开  ·  " + invite.Address; Say(reason);
        }
        private void UpdateStats()
        {
            long now = clock.ElapsedMilliseconds, elapsed = Math.Max(1, now-oldTime);
            long bytes = Interlocked.Read(ref session.InboundBytes), count = Interlocked.Read(ref session.Frames), ping = Interlocked.Read(ref session.Latency);
            string resolution = !screenReady || frames.Bitmap==null ? "" : frames.Bitmap.PixelWidth + " × " + frames.Bitmap.PixelHeight+"    ·    ";
            string cadence=!screenReady ? "等待首帧" : count==oldFrames ? "本周期无画面更新" :
                "实际 "+((count-oldFrames)*1000.0/elapsed).ToString("0.#")+" 帧/秒";
            string latency=ping<0 ? "测量中" : ping==0 ? "小于 1 ms" : ping+" ms";
            stats.Text = string.Format("{0}目标 {1} 帧/秒    ·    {2}    ·    {3:0.00} Mbps    ·    往返 {4}    ·    {5}",
                resolution,session.TargetFps,cadence,(bytes-oldBytes)*0.008/elapsed,latency,invite.Address);
            oldTime = now; oldBytes = bytes; oldFrames = count;
            var participants = session.Participants;
            const string cadenceHint="实际帧率按收到的画面更新计算。静止时按需传输。";
            stats.ToolTip=cadenceHint;
            if (participants != null && participants.Length > 1) { stats.Text += "    ·    在线 " + participants.Length + " 人"; stats.ToolTip=cadenceHint+"\n"+string.Join("\n",participants); }
            if(SharedClipboard) stats.Text+=session.ClipboardScope<0 ? "    ·    建议更新共享端以区分复制" :
                !session.AutomaticCopy ? "    ·    自动复制不可用" :
                control.IsChecked==true ? "    ·    Ctrl+C 复制到本机  ·  Ctrl+V 粘贴到远端" : "    ·    键鼠操作已暂停";
            UpdateDetails();
        }
        private void UpdateDetails()
        {
            if (details.Visibility != Visibility.Visible) return;
            string user = session.RemoteUser;
            details.Text = string.Format("远端电脑  {0}    ·    Windows 用户  {1}    ·    {2}\n本机  {3}    ·    {4}:{5}    ·    TCP 直连 / TLS 1.2    ·    {6}",
                session.HostName, string.IsNullOrEmpty(user) ? "未提供" : user, CurrentDisplayCaption(),
                Environment.MachineName, invite.Address, invite.Port, session.Paired ? "已信任设备" : "本次授权");
            var participants = session.Participants;
            if (participants != null && participants.Length > 1) details.Text += "\n在线成员  " + string.Join("、",participants) + "  ·  共用远端桌面焦点";
            if(SharedClipboard && session.ClipboardScope==1 && session.AutomaticCopy) details.Text+="\n多人复制  选中远端文字或文件后按 Ctrl+C，回本机按 Ctrl+V。右键复制不会自动回传。";
            if(session.CanControl && session.CanClipboard) details.Text+="\n文字粘贴  在本机复制，点进远端输入框按 Ctrl+V。可从「快捷键」选择只粘贴远端已有内容。";
            if(session.CanControl) details.Text+="\n文件剪贴板  "+(session.ClipboardFilesReady && session.CanFiles ? "可从远端复制文件到本机" : "本次连接未启用");
        }
        private void ApplyZoom()
        {
            var pixels=MainDisplayPixels();
            bool original = zoom.SelectedIndex == 1 && !pixels.IsEmpty;
            var dpi = VisualTreeHelper.GetDpi(this);
            viewport.HorizontalScrollBarVisibility = viewport.VerticalScrollBarVisibility = original ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            surface.HorizontalAlignment = original ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            surface.VerticalAlignment = original ? VerticalAlignment.Center : VerticalAlignment.Stretch;
            surface.Width = original ? pixels.Width / dpi.DpiScaleX : double.NaN;
            surface.Height = original ? pixels.Height / dpi.DpiScaleY : double.NaN;
            image.Stretch = secondDisplayWindow!=null || original ? Stretch.Fill : Stretch.Uniform;
            if (!original) { viewport.ScrollToHorizontalOffset(0); viewport.ScrollToVerticalOffset(0); }
            UpdateDisplayFrames();
        }
        private void Say(string text)
        {
            notice.Text=text; notice.Visibility=string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible; UpdateFooter();
        }
        private void UpdateFooter()
        {
            bool showStats=!full || !online || details.Visibility==Visibility.Visible;
            stats.Visibility=showStats ? Visibility.Visible : Visibility.Collapsed;
            footer.Visibility=showStats || notice.Visibility==Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        }
        private void ToggleFullscreen()
        {
            EndCanvasInput();
            if (!full)
            {
                previousState = WindowState; WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
            }
            else { WindowState = WindowState.Normal; WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanResize; WindowState = previousState; }
            full=!full;
            Grid.SetRow(footer,full ? 0 : 1);
            footer.HorizontalAlignment=full ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            footer.Background=full ? Ui.Brush("PanelBrush") : null;
            footer.IsHitTestVisible=!full; UpdateFooter();
            fullscreen.Content=full ? "退出全屏 F11" : "全屏 F11"; surface.Focus(); Post(RefreshKeyboardCapture);
        }
        private bool SharedClipboard
        {
            get
            {
                var participants=session.Participants;
                return session.CanClipboard && (session.ClipboardScope==1 ||
                    (session.ClipboardScope<0 && participants!=null && participants.Length>1));
            }
        }
        internal void CopyRemoteSelection()
        {
            if(!session.AutomaticCopy || !InputAllowed) { Say("请先开启键鼠操作和剪贴板共享。"); return; }
            ReleaseAll(); keyboard.Explicit(new byte[]{0xA2,0x43});
            Say("正在复制远端所选内容到本机…");
        }
        private void ArmRemoteCopy(bool files=false,bool byKey=false)
        {
            if(session.AutomaticCopy && InputAllowed)
                session.Queue(Kind.ClipboardCopyIntent,BitConverter.GetBytes(localCopy.Begin(files && session.ClipboardFilesReady && session.CanFiles,byKey)));
        }
        private async void ReceiveCopiedText(int id,string text,bool automatic)
        {
            try
            {
                if(await localCopy.Receive(id,text,()=>!closing && online && session.CanClipboard && (!automatic || control.IsChecked==true)))
                {
                    RetireCurrentFileCopy();
                    Say("已复制远端文字，可切回本机按 Ctrl+V 粘贴。");
                }
            }
            catch(Exception e) { if(!closing && online) Say(Ui.Error(e)); }
        }
        private async void ReceiveCopiedFiles(ClipboardFileOffer offer)
        {
            ClipboardDownloads next=null;
            try
            {
                var notice=new TransferNotice(this,TransferKind.Clipboard,()=>CancelFileCopy(next));
                next=new ClipboardDownloads(offer,invite,session.Ticket,session.StorageDirectory,
                    (p,verified)=>Post(()=>{
                        if(!online || !clipboardTransfers.ContainsKey(next)) return;
                        notice.Update(p,verified);
                        if(verified) Say("已校验 "+p.Name+"，交由 Windows 粘贴。");
                        else Say("正在接收 "+p.Name+" · "+FileExchange.Size(p.BatchBytes)+" / "+FileExchange.Size(p.BatchSize));
                    }),
                    message=>Post(()=>{
                        if(!online || !clipboardTransfers.ContainsKey(next)) return;
                        notice.Stopped(false,message); Say(message);
                    }));
                bool applied=await localCopy.ReceiveFiles(offer.RequestId,()=>{
                    publishFiles(offer,next.GetFile);
                    RetireCurrentFileCopy();
                    fileCopy=next; clipboardTransfers.Add(next,notice);
                },()=>!closing && online && session.CanFiles && session.CanClipboard && control.IsChecked==true);
                if(applied)
                {
                    string label=offer.Files.Length==1 ? offer.Files[0].Name : offer.Files.Length+" 个文件";
                    Say("已复制 "+label+"，在本机桌面或文件夹按 Ctrl+V 即可粘贴。");
                }
                else RetireBatch(next,true);
            }
            catch(Exception e) { if(next!=null && fileCopy!=next) RetireBatch(next,true); if(!closing && online) Say(Ui.Error(e)); }
        }
        private void RetireCurrentFileCopy()
        {
            var old=fileCopy; fileCopy=null;
            if(old!=null) RetireBatch(old,false);
        }
        private void CancelFileCopy(ClipboardDownloads batch)
        {
            TransferNotice notice;
            if(!clipboardTransfers.TryGetValue(batch,out notice)) return;
            // A newer Ctrl+C may already own the clipboard. Only revoke this exact offer.
            bool current=fileCopy==batch;
            if(current) fileCopy=null;
            clipboardTransfers.Remove(batch);
            RetireBatch(batch,true);
            if(current) RevokeOffer(batch);
            notice.Stopped(true,"需要重试时，请重新复制文件。");
            Say("已取消本次文件接收。");
        }
        private async void RetireBatch(ClipboardDownloads batch,bool abort,string reason=null)
        {
            TransferNotice notice;
            if(abort && clipboardTransfers.TryGetValue(batch,out notice))
            {
                clipboardTransfers.Remove(batch);
                if(reason==null) notice.Dismiss(); else notice.Interrupt(reason);
            }
            try { await batch.Retire(abort); } finally { clipboardTransfers.Remove(batch); }
        }
        private void RevokeOffer(ClipboardDownloads batch)
        {
            try { revokeFiles(batch.Offer); } catch(Exception) { /* Another application may be using the clipboard. */ }
        }
        private void StopFileCopies(string reason=null)
        {
            var old=fileCopy; fileCopy=null;
            foreach(var batch in new List<ClipboardDownloads>(clipboardTransfers.Keys)) RetireBatch(batch,true,reason);
            if(old!=null) RevokeOffer(old);
        }
        private async void SendClipboard()
        {
            try {
                var text=await Ui.WithClipboardRetry(()=>ReadPasteText(localCopy.Read()));
                if(closing || !online || !InputAllowed) return;
                if(SharedClipboard) { Say("多人控制时，请在目标输入框按 Ctrl+V。"); return; }
                session.Queue(Kind.ClipPut,Encoding.UTF8.GetBytes(text)); Say("正在发送本机文本 …");
            } catch(Exception e) { if(!closing && online) Say(Ui.Error(e)); }
        }
        private async void PreviewLocalText()
        {
            try {
                var value=await Ui.WithClipboardRetry(()=>ReadPasteText(localCopy.Read()));
                if(InputAllowed) TypeText(value);
            } catch(Exception ex) { if(!closing && online) Say(Ui.Error(ex)); }
        }
        private void TypeText() { TypeText(""); }
        private void TypeText(string initial)
        {
            if(initial.Length>2048) { Say("本次最多输入 2048 个字符，请分段发送或使用文件收发。"); return; }
            if (!InputAllowed) { Say("请先勾选「操作键鼠」并等待远端画面。"); return; }
            var dialog = new Window { Owner = this, Title = "输入到远端当前光标处", SizeToContent = SizeToContent.Height,
                Width = 410, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
            Ui.StyleWindow(dialog);
            var panel = new StackPanel { Margin = new Thickness(16) }; dialog.Content = panel;
            var text = new TextBox { Text=initial, MaxLength = 2048, Height = 105, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var ok = Ui.Button("发送文字"); ok.HorizontalAlignment = HorizontalAlignment.Right;
            panel.Children.Add(new TextBlock { Text="发送到远端当前输入位置。换行会按下回车，请先确认焦点和内容。", TextWrapping=TextWrapping.Wrap, Foreground=Ui.Brush("MutedBrush"), Margin=new Thickness(0,0,0,9) });
            panel.Children.Add(text); panel.Children.Add(ok); ok.Click += (s,e) => dialog.DialogResult = true;
            dialog.Loaded += (s,e) => text.Focus();
            if (dialog.ShowDialog() == true && InputAllowed && text.Text.Length > 0) { session.Queue(Kind.Text,Encoding.UTF8.GetBytes(text.Text)); surface.Focus(); }
        }
        private void OpenFiles()
        {
            if (!session.CanFiles) { Say(SessionFilePermission.StopMessage); return; }
            if (files != null) { files.Activate(); return; }
            files = new ExchangeWindow(invite, session.Ticket) { Owner = this };
            files.Closed += (s,e) => files = null; files.Show();
        }
        private bool InputAllowed { get { return online && !closing && !sessionLocked && screenReady && session.CanControl && control.IsChecked == true; } }
        private void ResetCursor()
        { lastPointer=0; cursorState=new CursorState { Role=CursorState.InFrame }; RefreshCursor(); }
        private void RefreshCursor()
        {
            ushort x=0,y=0;
            var bitmap=frames.Bitmap;
            bool fill=zoom.SelectedIndex==1;
            bool ready=online && screenReady && !closing && bitmap!=null;
            var canvas=secondDisplaySurface!=null && (secondDisplaySurface.IsMouseCaptured || (!surface.IsMouseCaptured && secondDisplaySurface.IsMouseOver)) ? secondDisplaySurface : surface;
            bool over=ready && (canvas.IsMouseOver || canvas.IsMouseCaptured) &&
                MapDisplayPoint(canvas,Mouse.GetPosition(canvas),canvas.IsMouseCaptured,out x,out y);
            bool visible=ready && cursorState.Separate && cursorState.Role!=CursorState.Hidden;
            bool local=visible && over && InputAllowed && ViewerCursor.PreferLocal(cursorState,lastPointer,x,y);
            Cursor pointer=over ? ViewerCursor.HoverPointer(cursorState,InputAllowed,local) : null;
            surface.Cursor=canvas==surface ? pointer : null;
            if(secondDisplaySurface!=null) secondDisplaySurface.Cursor=canvas==secondDisplaySurface ? pointer : null;
            if(!pointerLayer.Set(cursorState,visible && !local,secondDisplayWindow!=null || fill)) return;
            if(secondDisplayWindow!=null) { firstSlice.InvalidateVisual(); secondSlice.InvalidateVisual(); }
            else if(fittedOverview!=null && surface.Child==fittedOverview) fittedOverview.InvalidateVisual();
        }
        internal static bool MapPoint(Point p, double areaW, double areaH, int w, int h, bool clamp, out ushort x, out ushort y, bool fill = false)
        {
            x = y = 0;
            if (areaW <= 0 || areaH <= 0 || w <= 0 || h <= 0) return false;
            var rect=ViewerCursor.ContentRect(areaW,areaH,w,h,fill);
            double sw=rect.Width,sh=rect.Height,sx=sw/w,sy=sh/h;
            double px=p.X-rect.X,py=p.Y-rect.Y;
            if (!clamp && (px < 0 || py < 0 || px >= sw || py >= sh)) return false;
            if (w > 1) x = (ushort)Math.Round(65535 * Math.Min(1,Math.Max(0,px/(sw-sx))));
            if (h > 1) y = (ushort)Math.Round(65535 * Math.Min(1,Math.Max(0,py/(sh-sy))));
            return true;
        }
        private bool Pointer(Border canvas, PointerAction action, Point p, int wheel)
        {
            if (!InputAllowed || frames.Bitmap == null) return false;
            var window = Window.GetWindow(canvas);
            if (window == null || !window.IsEnabled || (!window.IsActive && action!=PointerAction.Move)) return false;
            ushort x,y;
            if (!MapDisplayPoint(canvas,p,canvas.IsMouseCaptured,out x,out y)) return false;
            ForwardPointer(action,x,y,wheel); return true;
        }
        internal void ForwardPointer(PointerAction action,ushort x,ushort y,int wheel)
        {
            if(!InputAllowed) return;
            if(action!=PointerAction.Move) CancelPaste();
            if((action==PointerAction.LeftDown || action==PointerAction.LeftUp) && !SharedClipboard) ArmRemoteCopy();
            lastPointer=session.SendPointer(action,x,y,wheel);
        }
        private void ReleaseAll()
        {
            CancelPaste(); keyboard.Reset();
            pressed = 0;
            lastPointer=0;
            if (surface.IsMouseCaptured) surface.ReleaseMouseCapture();
            if (secondDisplaySurface != null && secondDisplaySurface.IsMouseCaptured) secondDisplaySurface.ReleaseMouseCapture();
            if (online && session.CanControl) session.Queue(Kind.Release,new byte[0]);
        }
        private void WireInput()
        {
            WireDisplayCanvas(surface);
        }
        private void WireDisplayCanvas(Border canvas)
        {
            canvas.PreviewMouseMove += (s,e) => {
                if (ViewerCursor.CanHover(canvas,e)) Pointer(canvas,PointerAction.Move,e.GetPosition(canvas),0);
                RefreshCursor();
            };
            canvas.MouseEnter += (s,e) => RefreshCursor();
            canvas.MouseLeave += (s,e) => RefreshCursor();
            canvas.SizeChanged += (s,e) => RefreshCursor();
            canvas.PreviewMouseWheel += (s,e) => { if (Pointer(canvas,PointerAction.Wheel,e.GetPosition(canvas),e.Delta)) e.Handled = true; };
            canvas.PreviewMouseDown += (s,e) => MouseButtonEvent(canvas,e,true);
            canvas.PreviewMouseUp += (s,e) => MouseButtonEvent(canvas,e,false);
            canvas.LostMouseCapture += (s,e) => { if (pressed != 0) ReleaseAll(); };
            canvas.GotKeyboardFocus += (s,e) => RefreshKeyboardCapture();
            canvas.LostKeyboardFocus += (s,e) => EndCanvasInput();
            canvas.PreviewKeyDown += (s,e) => CanvasKey(canvas,e,true);
            canvas.PreviewKeyUp += (s,e) => CanvasKey(canvas,e,false);
        }
        private void WireSecondDisplayInput(Window window, Border canvas)
        {
            InputMethod.SetIsInputMethodEnabled(canvas,false);
            WireDisplayCanvas(canvas);
            window.Loaded += (s,e) => { if (window.IsActive) canvas.Focus(); };
            window.Activated += (s,e) => Post(RefreshKeyboardCapture);
            window.Deactivated += (s,e) => EndCanvasInput();
            BindSecondDisplayAudio(window);
        }
        private void MouseButtonEvent(Border canvas, MouseButtonEventArgs e, bool down)
        {
            if (!InputAllowed) return;
            PointerAction action; int mask;
            switch (e.ChangedButton)
            {
                case MouseButton.Left: action = PointerAction.LeftDown; mask = 1; break;
                case MouseButton.Right: action = PointerAction.RightDown; mask = 2; break;
                case MouseButton.Middle: action = PointerAction.MiddleDown; mask = 4; break;
                default: return;
            }
            if (!down) action = (PointerAction)((int)action + 1);
            if (down) canvas.Focus();
            if (!Pointer(canvas,action,e.GetPosition(canvas),0))
            {
                if (!down && (pressed & mask) != 0) { ReleaseAll(); e.Handled=true; }
                return;
            }
            e.Handled = true;
            if (down) { RefreshKeyboardCapture(); pressed |= mask; canvas.CaptureMouse(); }
            else { pressed &= ~mask; if (pressed == 0) canvas.ReleaseMouseCapture(); }
        }
        internal bool ForwardKey(byte vk,bool down,bool extended,ModifierKeys modifiers,bool repeat)
        {
            if(down && !repeat) CancelPaste();
            return InputAllowed && keyboard.Physical(vk,down,extended,modifiers,repeat);
        }
    }
}
