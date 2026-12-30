using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DirectDesk
{
    internal sealed class NativeRustDeskViewer : Window
    {
        private const long MaxFrameBytes = 64L * 1024 * 1024;
        private readonly INativeViewerChannel engine;
        private readonly Border canvas = new Border { Background = Brushes.Black, Focusable = true, ClipToBounds = true };
        private readonly Image image = new Image { Stretch = Stretch.Uniform, IsHitTestVisible = false };
        private readonly CheckBox input = new CheckBox { Content = "操作键鼠", IsChecked = true, IsEnabled = false };
        private readonly Button disconnect = Ui.Button("断开");
        private readonly Button accountLogin = Ui.Button("GitHub 登录");
        private readonly Action accountRequired, signIn;
        private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock streamInfo = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right };
        private readonly ComboBox quality = new ComboBox { Width = 85, MinHeight = 29, IsEnabled = false };
        private readonly ComboBox frameRate = new ComboBox { Width = 94, MinHeight = 29, IsEnabled = false };
        private readonly TextBlock authenticationTitle = new TextBlock { FontSize = 19, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock passwordPrompt = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly RevealablePasswordField password = new RevealablePasswordField("NetworkPassword","被控端连接口令",256);
        private readonly Border authentication = new Border { Visibility = Visibility.Collapsed };
        private readonly HashSet<int> keys = new HashSet<int>();
        private readonly HashSet<int> buttons = new HashSet<int>();
        private readonly DispatcherTimer pointerCadence = new DispatcherTimer(DispatcherPriority.Input)
            { Interval = TimeSpan.FromSeconds(1.0 / 120.0) };
        private readonly object frameGate = new object();
        private NativeRustDeskFrame nextFrame;
        private bool frameScheduled, renderingStopped;
        private WriteableBitmap bitmap;
        private bool keyboardAllowed, mouseAllowed, ended, started, engineDisposed, twoFactorRequired;
        private int mouseX = -1, mouseY = -1;
        private int nextMouseX, nextMouseY;
        private bool pointerMovePending;
        internal event Action FirstFrame;
        internal event Action<int> QualitySelected,FrameRateSelected;
        private int requestedFps;
        private int fpsLimit = 60;
        private bool applyingRoute;
        private string route;
        private double? rtt, receiveFps, rateKbps;

        internal NativeRustDeskViewer(INativeViewerChannel engine, string deviceId, bool relay,
            Action accountRequired = null, Action signIn = null, int initialQuality=0, int initialFps=30)
        {
            if (engine == null) throw new ArgumentNullException("engine");
            this.engine = engine;
            this.accountRequired = accountRequired;
            this.signIn = signIn;
            Ui.StyleWindow(this);
            Title = "异地连接 " + deviceId + " · 直连桌面";
            FontSize = 13;
            Width = Math.Min(1160, SystemParameters.WorkArea.Width);
            Height = Math.Min(790, SystemParameters.WorkArea.Height);
            MinWidth = 500;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            quality.ItemsSource = Quality.NetworkNames;
            quality.SelectedIndex = Quality.Valid(initialQuality);
            requestedFps=Quality.ValidFrameRate(initialFps);
            frameRate.ItemsSource = Quality.FrameRates;
            frameRate.SelectedItem = requestedFps;
            frameRate.ItemTemplate = (DataTemplate)FindResource("FrameRateOption");
            quality.ToolTip = "远端画质";
            frameRate.ToolTip = "目标帧率，实际帧率随网络和设备变化";
            AutomationProperties.SetName(quality,"异地会话画质");
            AutomationProperties.SetName(frameRate,"异地会话帧率");
            quality.SelectionChanged += (s,e) => {
                if(ApplyVideoSettings() && QualitySelected!=null) QualitySelected(quality.SelectedIndex);
            };
            frameRate.SelectionChanged += (s,e) => {
                if(applyingRoute || fpsLimit<=30 || !(frameRate.SelectedItem is int)) return;
                requestedFps=(int)frameRate.SelectedItem;
                if(ApplyVideoSettings() && FrameRateSelected!=null) FrameRateSelected(requestedFps);
            };
            Content = BuildLayout(deviceId);
            SetStatus(relay ? "正在通过中继连接…" : "正在连接异地设备…");
            BindInput();

            engine.Message += OnMessage;
            engine.Frame += OnFrame;
            engine.Closed += OnEngineClosed;
            Loaded += (s, e) => {
                if (started || ended) return;
                started = true;
                Send("connect", "id", deviceId, "relay", relay, "quality", quality.SelectedIndex, "fps", requestedFps);
            };
            Deactivated += (s, e) => { password.Conceal(); ReleaseInput(); };
            Closed += OnWindowClosed;
        }

        private DockPanel BuildLayout(string deviceId)
        {
            var root = new DockPanel();
            var toolbar = new DockPanel { Margin = new Thickness(13, 5, 7, 5) };
            DockPanel.SetDock(toolbar, Dock.Top);
            root.Children.Add(toolbar);
            DockPanel.SetDock(disconnect, Dock.Right);
            disconnect.MinHeight = 29;
            disconnect.Click += (s, e) => Close();
            toolbar.Children.Add(disconnect);
            accountLogin.Visibility = Visibility.Collapsed;
            accountLogin.Margin = new Thickness(0,0,6,0);
            accountLogin.Style = (Style)FindResource("Primary");
            accountLogin.Click += (s,e) => { Close(); if (signIn != null) signIn(); };
            DockPanel.SetDock(accountLogin,Dock.Right);
            toolbar.Children.Add(accountLogin);
            DockPanel.SetDock(input, Dock.Right);
            input.Margin = new Thickness(0, 0, 12, 0);
            input.VerticalAlignment = VerticalAlignment.Center;
            input.ToolTip = "移入画面即可移动鼠标，点击后可使用键盘。";
            input.Unchecked += (s, e) => ReleaseInput();
            toolbar.Children.Add(input);
            DockPanel.SetDock(frameRate, Dock.Right);
            frameRate.Margin = new Thickness(0, 0, 8, 0);
            toolbar.Children.Add(frameRate);
            DockPanel.SetDock(quality, Dock.Right);
            quality.Margin = new Thickness(0, 0, 8, 0);
            toolbar.Children.Add(quality);
            toolbar.Children.Add(new TextBlock { Text = "异地设备 " + deviceId, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Ui.Brush("MutedBrush"), TextTrimming = TextTrimming.CharacterEllipsis });

            var footer = new DockPanel { Margin = new Thickness(13, 6, 13, 7) };
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            streamInfo.Foreground = Ui.Brush("MutedBrush");
            streamInfo.FontSize = 12;
            streamInfo.MaxWidth = 285;
            streamInfo.Margin = new Thickness(12, 0, 0, 0);
            streamInfo.Visibility = Visibility.Collapsed;
            DockPanel.SetDock(streamInfo, Dock.Right);
            footer.Children.Add(streamInfo);
            status.Foreground = Ui.Brush("MutedBrush");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            footer.Children.Add(status);

            var stage = new Grid { ClipToBounds = true };
            root.Children.Add(stage);
            canvas.Child = image;
            AutomationProperties.SetName(canvas, "异地设备画面");
            InputMethod.SetIsInputMethodEnabled(canvas, false);
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality);
            stage.Children.Add(canvas);

            authentication.Margin = new Thickness(20);
            authentication.Padding = new Thickness(21);
            authentication.MinWidth = 280;
            authentication.MaxWidth = 382;
            authentication.HorizontalAlignment = HorizontalAlignment.Center;
            authentication.VerticalAlignment = VerticalAlignment.Center;
            authentication.CornerRadius = new CornerRadius(10);
            authentication.Background = Ui.Brush("PanelBrush");
            authentication.BorderBrush = Ui.Brush("SoftLineBrush");
            authentication.BorderThickness = new Thickness(1);
            var form = new StackPanel();
            authentication.Child = form;
            form.Children.Add(authenticationTitle);
            passwordPrompt.Foreground = Ui.Brush("MutedBrush");
            passwordPrompt.Margin = new Thickness(0, 8, 0, 12);
            form.Children.Add(passwordPrompt);
            form.Children.Add(password);
            var submit = Ui.Button("验证");
            submit.Style = (Style)FindResource("Primary");
            submit.HorizontalAlignment = HorizontalAlignment.Right;
            submit.Margin = new Thickness(0, 12, 0, 0);
            submit.Click += (s, e) => SubmitAuthentication();
            password.KeyDown += (s, e) => {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                SubmitAuthentication();
            };
            form.Children.Add(submit);
            stage.Children.Add(authentication);
            return root;
        }

        private void SetStatus(string text) { status.Text = text; }

        private void Post(Action action)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => {
                if (!ended) action();
            }));
        }

        private void OnMessage(string name, IDictionary<string, object> values)
        {
            string text = ReadText(values);
            switch (name)
            {
                case "status":
                    if (!string.IsNullOrWhiteSpace(text)) Post(() => SetStatus(text));
                    break;
                case "password-required":
                    PostAuthentication(text, false);
                    break;
                case "two-factor-required":
                    PostAuthentication(text, true);
                    break;
                case "account-required":
                    Post(() => {
                        EndSession("RustDesk 公共服务需要先用 GitHub 登录。登录后将重新连接这个设备。");
                        if (accountRequired != null) accountRequired();
                        if (signIn != null) accountLogin.Visibility = Visibility.Visible;
                    });
                    break;
                case "permissions":
                    bool keyboard = ReadFlag(values, "keyboard");
                    bool mouse = ReadFlag(values, "mouse");
                    Post(() => SetPermissions(keyboard, mouse));
                    break;
                case "connection-metrics":
                    object direct;
                    if(values.TryGetValue("direct",out direct) && direct is bool)
                    {
                        var limit=Metric(values,"fpsLimit",60);
                        Post(()=>UpdateRoute((bool)direct,limit==30 ? 30 : 60));
                    }
                    break;
                case "stream-metrics":
                    var delay=Metric(values,"rtt",60000);
                    var fps=Metric(values,"fps",240);
                    var rate=Metric(values,"kbps",10000000);
                    Post(()=> {
                        rtt=delay ?? rtt;
                        receiveFps=fps ?? receiveFps;
                        rateKbps=rate ?? rateKbps;
                        RefreshStreamInfo();
                    });
                    break;
                case "closed":
                    OnEngineClosed(text);
                    break;
            }
        }

        private static string ReadText(IDictionary<string, object> values)
        {
            object value;
            string text = values != null && values.TryGetValue("text", out value) ? value as string : null;
            return text != null && text.Length > 400 ? text.Substring(0, 399) + "…" : text;
        }

        private static bool ReadFlag(IDictionary<string, object> values, string name)
        {
            object value;
            return values != null && values.TryGetValue(name, out value) && value is bool && (bool)value;
        }

        private static double? Metric(IDictionary<string,object> values,string name,double maximum)
        {
            object value;
            if(!values.TryGetValue(name,out value) ||
                !(value is int || value is long || value is double || value is decimal)) return null;
            double metric=Convert.ToDouble(value,CultureInfo.InvariantCulture);
            return metric>=0 && metric<=maximum ? (double?)metric : null;
        }

        private void UpdateRoute(bool direct,int limit)
        {
            route=direct ? "直连" : "中继";
            if(fpsLimit!=limit)
            {
                applyingRoute=true;
                try
                {
                    fpsLimit=limit;
                    frameRate.ItemsSource=limit==30 ? new[]{30} : Quality.FrameRates;
                    frameRate.SelectedItem=Math.Min(requestedFps,limit);
                    frameRate.ToolTip=limit==30 ? "公共中继最高 30 帧/秒" : "目标帧率，实际帧率随网络和设备变化";
                }
                finally { applyingRoute=false; }
            }
            RefreshInput();
            RefreshStreamInfo();
        }

        private bool ApplyVideoSettings()
        {
            if(applyingRoute || !started || bitmap==null || quality.SelectedIndex<0 || !(frameRate.SelectedItem is int)) return false;
            // The engine clamps to the negotiated route cap. Keep the preference for a later direct route.
            return Send("video-settings","quality",quality.SelectedIndex,"fps",requestedFps);
        }

        private void RefreshStreamInfo()
        {
            var parts=new List<string>(5);
            if(route!=null) parts.Add(route);
            if(rtt.HasValue) parts.Add(rtt.Value.ToString("0")+" ms");
            if(receiveFps.HasValue) parts.Add("接收 "+receiveFps.Value.ToString("0.#")+" 帧/秒");
            if(rateKbps.HasValue) parts.Add(rateKbps.Value>=1000 ?
                (rateKbps.Value/1000).ToString("0.0")+" Mbps" : rateKbps.Value.ToString("0")+" kbps");
            if(fpsLimit==30) parts.Add("上限 30 帧");
            streamInfo.Text=string.Join("  ·  ",parts);
            streamInfo.Visibility=parts.Count==0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetPermissions(bool keyboard, bool mouse)
        {
            if (keyboardAllowed && !keyboard) ReleaseKeys();
            if (mouseAllowed && !mouse) ReleaseButtons();
            keyboardAllowed = keyboard;
            mouseAllowed = mouse;
            RefreshInput();
        }

        private void RefreshInput()
        {
            input.IsEnabled = bitmap != null && authentication.Visibility != Visibility.Visible && (keyboardAllowed || mouseAllowed);
            quality.IsEnabled = !ended && bitmap!=null && authentication.Visibility!=Visibility.Visible;
            frameRate.IsEnabled = quality.IsEnabled && fpsLimit>30;
        }

        private void PostAuthentication(string text, bool twoFactor)
        {
            // A challenge supersedes any older frame still waiting for the UI dispatcher.
            lock (frameGate) ClearPendingFrame();
            Post(() => RequestAuthentication(text, twoFactor));
        }

        private void RequestAuthentication(string text, bool twoFactor)
        {
            ReleaseInput();
            if (ended) return;
            keyboardAllowed = mouseAllowed = false;
            image.Source = null;
            bitmap = null;
            mouseX = mouseY = -1;
            password.Clear();
            twoFactorRequired = twoFactor;
            authenticationTitle.Text = twoFactor ? "两步验证" : "验证连接口令";
            password.SetLabel(twoFactor ? "两步验证码" : "被控端连接口令");
            passwordPrompt.Text = string.IsNullOrWhiteSpace(text)
                ? (twoFactor ? "输入身份验证器显示的验证码。" : "输入被控设备的连接口令。") : text;
            authentication.Visibility = Visibility.Visible;
            SetStatus(twoFactor ? "等待输入两步验证码。" : "等待验证连接口令。");
            RefreshInput();
            password.FocusInput();
        }

        private void SubmitAuthentication()
        {
            if (authentication.Visibility != Visibility.Visible) return;
            bool twoFactor = twoFactorRequired;
            string value = password.Password;
            if (twoFactor) value = value.Trim();
            if (value.Length == 0) return;
            DismissAuthentication();
            if (twoFactor)
            {
                SetStatus("正在核对两步验证码…");
                Send("two-factor", "code", value);
            }
            else
            {
                SetStatus("正在验证连接口令…");
                Send("password", "password", value);
            }
        }

        private void DismissAuthentication()
        {
            bool restoreFocus = authentication.IsKeyboardFocusWithin;
            password.Clear();
            twoFactorRequired = false;
            authentication.Visibility = Visibility.Collapsed;
            if (restoreFocus && IsActive) canvas.Focus();
        }

        private void OnFrame(NativeRustDeskFrame frame)
        {
            if (ReferenceEquals(frame, null) || frame.Width < 1 || frame.Height < 1 || frame.Width > 8192 || frame.Height > 8192 ||
                frame.Stride < frame.Width * 4 || (long)frame.Stride * frame.Height > MaxFrameBytes ||
                frame.Pixels == null || frame.Pixels.Length != (long)frame.Stride * frame.Height)
            {
                if(frame!=null) frame.Dispose();
                OnEngineClosed("异地连接组件提供的画面格式无效。");
                return;
            }
            lock (frameGate)
            {
                if (renderingStopped || Dispatcher.HasShutdownStarted) { frame.Dispose(); return; }
                ClearPendingFrame();
                nextFrame = frame;
                if (frameScheduled) return;
                frameScheduled = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PresentNextFrame));
            }
        }

        private void PresentNextFrame()
        {
            NativeRustDeskFrame frame;
            lock (frameGate)
            {
                frame = nextFrame;
                nextFrame = default(NativeRustDeskFrame);
                frameScheduled = false;
                if (frame==null) return;
            }
            bool first = bitmap == null;
            try
            {
                if(renderingStopped) return;
                if (first || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
                {
                    ReleaseButtons();
                    if (ended) return;
                    bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null);
                    image.Source = bitmap;
                    mouseX = mouseY = -1;
                }
                bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Stride, 0);
                if (first)
                {
                    // The native engine only publishes frames after authenticating the peer.
                    DismissAuthentication();
                    SetStatus("异地连接已建立。");
                    RefreshInput();
                    var connected=FirstFrame; FirstFrame=null;
                    if(connected!=null) connected();
                }
            }
            catch (ArgumentException) { EndSession("无法显示异地设备的画面。"); }
            finally { frame.Dispose(); }
        }

        private bool Send(string command, params object[] fields)
        {
            if (ended) return false;
            try { engine.Send(command, fields); return true; }
            catch (Exception error) { EndSession(Ui.Error(error)); return false; }
        }

        private bool CanUseInput
        {
            get { return !ended && input.IsEnabled && input.IsChecked == true && IsActive && canvas.IsKeyboardFocused; }
        }
        private bool CanMovePointer
        {
            get { return !ended && IsEnabled && input.IsEnabled && input.IsChecked == true && mouseAllowed &&
                authentication.Visibility != Visibility.Visible && (canvas.IsMouseOver || canvas.IsMouseCaptured); }
        }

        private void BindInput()
        {
            pointerCadence.Tick += (s,e) => FlushPointerMove();
            canvas.PreviewMouseDown += (s, e) => ForwardButton(e, true);
            canvas.PreviewMouseUp += (s, e) => ForwardButton(e, false);
            canvas.PreviewMouseMove += (s, e) => {
                if (!CanMovePointer || !ViewerCursor.CanHover(canvas,e)) return;
                int x, y;
                if (!MapPointer(e.GetPosition(canvas), canvas.IsMouseCaptured, out x, out y)) return;
                if(pointerMovePending || x!=mouseX || y!=mouseY) QueuePointerMove(x,y);
            };
            canvas.PreviewMouseWheel += (s, e) => {
                int x, y;
                if (!CanUseInput || !mouseAllowed || e.Delta == 0 ||
                    !MapPointer(e.GetPosition(canvas), canvas.IsMouseCaptured, out x, out y)) return;
                ClearPointerMove();
                e.Handled = SendMouse(x, y, e.Delta > 0 ? 4 : 5, false, e.Delta);
            };
            canvas.PreviewKeyDown += (s, e) => ForwardKey(e, true);
            canvas.PreviewKeyUp += (s, e) => ForwardKey(e, false);
            canvas.LostKeyboardFocus += (s, e) => ReleaseInput();
            canvas.LostMouseCapture += (s, e) => ReleaseButtons();
            canvas.MouseLeave += (s, e) => {
                if (!canvas.IsMouseCaptured) { ReleaseButtons(); mouseX=mouseY=-1; }
            };
        }

        private void QueuePointerMove(int x,int y)
        {
            if(!pointerCadence.IsEnabled)
            {
                if(SendMouse(x,y,0,false,0)) pointerCadence.Start();
                return;
            }
            nextMouseX=x;
            nextMouseY=y;
            pointerMovePending=true;
        }

        private void FlushPointerMove()
        {
            if(!pointerMovePending || !CanMovePointer)
            {
                ClearPointerMove();
                return;
            }
            pointerMovePending=false;
            if(nextMouseX!=mouseX || nextMouseY!=mouseY) SendMouse(nextMouseX,nextMouseY,0,false,0);
        }

        private void ClearPointerMove()
        {
            pointerMovePending=false;
            pointerCadence.Stop();
        }

        private void ForwardButton(MouseButtonEventArgs e, bool down)
        {
            if (down && (keyboardAllowed || mouseAllowed) && authentication.Visibility != Visibility.Visible)
                canvas.Focus();
            if (!CanUseInput || !mouseAllowed) return;
            int button;
            switch (e.ChangedButton)
            {
                case MouseButton.Left: button = 1; break;
                case MouseButton.Right: button = 2; break;
                case MouseButton.Middle: button = 3; break;
                default: return;
            }
            int x, y;
            if (!MapPointer(e.GetPosition(canvas), canvas.IsMouseCaptured, out x, out y)) return;
            if (down ? !buttons.Add(button) : !buttons.Remove(button)) return;
            ClearPointerMove();
            e.Handled = SendMouse(x, y, button, down, 0);
            if (down && e.Handled && !canvas.IsMouseCaptured)
                canvas.CaptureMouse();
            else if (buttons.Count == 0 && canvas.IsMouseCaptured)
                canvas.ReleaseMouseCapture();
        }

        private bool SendMouse(int x, int y, int button, bool down, int delta)
        {
            bool sent=button==0 && delta==0 ? !ended && engine.SendPointerMove(x,y) :
                Send("mouse", "x", x, "y", y, "button", button, "down", down, "delta", delta);
            if(!sent) return false;
            mouseX = x;
            mouseY = y;
            return true;
        }

        private bool MapPointer(Point point, bool clamp, out int x, out int y)
        {
            x = y = 0;
            if (bitmap == null || canvas.ActualWidth <= 0 || canvas.ActualHeight <= 0) return false;
            Rect fitted = ViewerCursor.ContentRect(canvas.ActualWidth, canvas.ActualHeight, bitmap.PixelWidth, bitmap.PixelHeight, false);
            double dx = (point.X - fitted.X) / fitted.Width;
            double dy = (point.Y - fitted.Y) / fitted.Height;
            if (!clamp && (dx < 0 || dx >= 1 || dy < 0 || dy >= 1)) return false;
            x = Math.Min(bitmap.PixelWidth - 1, (int)(Math.Max(0, Math.Min(1, dx)) * bitmap.PixelWidth));
            y = Math.Min(bitmap.PixelHeight - 1, (int)(Math.Max(0, Math.Min(1, dy)) * bitmap.PixelHeight));
            return true;
        }

        private void ForwardKey(KeyEventArgs e, bool down)
        {
            if (!CanUseInput || !keyboardAllowed) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            int code = KeyInterop.VirtualKeyFromKey(key);
            if (code <= 0 || code > byte.MaxValue) return;
            if (down) keys.Add(code);
            else if (!keys.Remove(code)) return;
            if(pointerMovePending) FlushPointerMove();
            e.Handled = Send("key", "vk", code, "down", down);
        }

        private void ReleaseInput()
        {
            ReleaseKeys();
            ReleaseButtons();
        }

        private void ReleaseKeys()
        {
            var held = new int[keys.Count];
            keys.CopyTo(held);
            keys.Clear();
            foreach (int key in held) Send("key", "vk", key, "down", false);
        }

        private void ReleaseButtons()
        {
            ClearPointerMove();
            var held = new int[buttons.Count];
            buttons.CopyTo(held);
            buttons.Clear();
            if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
            foreach (int button in held) SendMouse(mouseX, mouseY, button, false, 0);
        }

        private void StopRendering()
        {
            lock (frameGate)
            {
                renderingStopped = true;
                ClearPendingFrame();
            }
        }

        private void ClearPendingFrame()
        {
            if(nextFrame!=null) nextFrame.Dispose();
            nextFrame=null;
        }

        private void OnEngineClosed(string text) { Post(() => EndSession(text)); }
        internal void ReleaseForegroundInput() { ReleaseInput(); }

        private void EndSession(string text)
        {
            if (ended) return;
            ended = true;
            StopRendering();
            ReleaseInput();
            password.Clear();
            authentication.Visibility = Visibility.Collapsed;
            image.Source = null;
            bitmap = null;
            input.IsEnabled = false;
            quality.IsEnabled = frameRate.IsEnabled = false;
            disconnect.Content = "关闭";
            SetStatus(string.IsNullOrWhiteSpace(text) ? "异地连接已结束。" : text);
            DisposeEngine();
        }

        private void DisposeEngine(bool graceful=false)
        {
            if (engineDisposed) return;
            engineDisposed = true;
            engine.Message -= OnMessage;
            engine.Frame -= OnFrame;
            engine.Closed -= OnEngineClosed;
            if(graceful) engine.CloseGracefully();
            else engine.Dispose();
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            bool graceful=!ended;
            try
            {
                if (graceful) ReleaseInput();
            }
            finally
            {
                ended = true;
                StopRendering();
                password.Clear();
                DisposeEngine(graceful);
            }
        }
    }
}
