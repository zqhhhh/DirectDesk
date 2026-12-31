using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("直连桌面 · DirectDesk")]
[assembly: AssemblyDescription("个人 Windows 远程桌面与文件收发")]
[assembly: AssemblyProduct("DirectDesk")]
#if DIRECTDESK_NATIVE_ENGINE
[assembly: AssemblyVersion("1.12.8.0")]
[assembly: AssemblyFileVersion("1.12.8.0")]
#else
[assembly: AssemblyVersion("1.11.8.0")]
[assembly: AssemblyFileVersion("1.11.8.0")]
#endif
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace DirectDesk
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool handoff=args.Length==1 && (args[0]=="--finish-update" || args[0]=="--finish-update-sharing");
            bool share=args.Length==1 && (args[0]=="--start-sharing" || args[0]=="--finish-update-sharing");
            var updates=ApplicationUpdate.ForUser();
            string updateNotice=null;
            if(!handoff)
            {
                try
                {
                    string newer=updates.NewerInstalled(ApplicationUpdate.RunningVersion);
                    if(newer!=null) { ApplicationUpdate.Launch(newer,share,false); return; }
                }
                catch(Exception) { updateNotice="本机更新版本无法使用，已打开随包版本。"; }
            }
            using (var mutex = new Mutex(false, @"Local\DirectDesk.UI." + WindowsIdentity.GetCurrent().User.Value))
            {
                bool acquired;
                try { acquired=mutex.WaitOne(handoff ? 20000 : 0); } catch(AbandonedMutexException) { acquired=true; }
                if (!acquired) { MessageBox.Show("直连桌面已在本次 Windows 会话中运行，可从任务栏打开。", "直连桌面"); return; }
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    var main = new MainController(null,null,updates);
                    if(handoff || share || updateNotice!=null)
                    {
                        EventHandler start=null;
                        start=(s,e)=>{
                            main.Window.ContentRendered-=start;
                            if(handoff)
                            {
                                try { updates.ActivateRunning(typeof(Program).Assembly.Location,ApplicationUpdate.RunningVersion); }
                                catch(Exception error) { updateNotice="新版已打开，保存启动版本失败。" + Ui.Error(error); }
                            }
                            if(share) main.StartHost();
                            if(updateNotice!=null) main.Feedback(updateNotice);
                        };
                        main.Window.ContentRendered+=start;
                    }
                    app.Run(main.Window);
                }
                catch (Exception e) { MessageBox.Show(Ui.Error(e), "直连桌面", MessageBoxButton.OK, MessageBoxImage.Error); }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }
    internal static class Ui
    {
        internal static SolidColorBrush Brush(string key) { return (SolidColorBrush)Application.Current.FindResource(key); }
        internal static void InstallTheme()
        {
            if (Application.Current.TryFindResource("CanvasBrush") != null) return;
            AppDomain.CurrentDomain.AssemblyResolve += (s,e) => {
                if (new AssemblyName(e.Name).Name != "QRCoder") return null;
                using (var stream = typeof(Ui).Assembly.GetManifestResourceStream("DirectDesk.QRCoder.dll"))
                    return Assembly.Load(Packet.Exact(stream,checked((int)stream.Length)));
            };
            using (var xml = Assembly.GetExecutingAssembly().GetManifestResourceStream("DirectDesk.Theme.xaml"))
                Application.Current.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(xml));
        }
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        internal static void StyleWindow(Window window)
        {
            window.FontFamily = (FontFamily)Application.Current.FindResource("InterfaceFont");
            window.Foreground = Brush("TextBrush"); window.Background = Brush("CanvasBrush");
            window.SourceInitialized += (s,e) => {
                IntPtr handle = new WindowInteropHelper(window).Handle; int enabled = 1;
                if (DwmSetWindowAttribute(handle,20,ref enabled,4) != 0) DwmSetWindowAttribute(handle,19,ref enabled,4);
            };
        }
        internal static string Error(Exception exception)
        {
            var e = exception.GetBaseException();
            if (e.HResult == ClipboardBusy) return "剪贴板正被其他程序占用，请稍后再试。";
            var socket = e as SocketException;
            if (socket != null)
            {
                if (socket.SocketErrorCode == SocketError.AddressAlreadyInUse) return "所选地址的 TCP 43852 端口正被占用。";
                if (socket.SocketErrorCode == SocketError.ConnectionRefused) return "目标电脑未接收连接，请确认它已开启共享，并核对所选网卡。";
                if (socket.SocketErrorCode == SocketError.TimedOut || socket.SocketErrorCode == SocketError.HostUnreachable ||
                    socket.SocketErrorCode == SocketError.NetworkUnreachable) return "目标地址未响应，请检查局域网或 VPN、电脑电源与入站防火墙。";
                if (socket.SocketErrorCode == SocketError.ConnectionReset || socket.SocketErrorCode == SocketError.ConnectionAborted)
                    return "远端已停止共享，或网络连接已中断。";
            }
            return e.Message;
        }
        internal static string ReadClipboard()
        {
            string text = Clipboard.GetText(TextDataFormat.UnicodeText);
            if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("剪贴板里没有文本。");
            if (Encoding.UTF8.GetByteCount(text) > Packet.TextMax) throw new InvalidOperationException("文本超过 256 KiB，请改用文件收发。");
            return text;
        }
        private const int ClipboardBusy = unchecked((int)0x800401D0);
        internal static async Task<T> WithClipboardRetry<T>(Func<T> operation)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return operation(); }
                catch (Exception e) { if (!(e.GetBaseException() is ExternalException) || e.GetBaseException().HResult != ClipboardBusy || attempt >= 4) throw; }
                await Task.Delay(50 * attempt);
            }
        }
        internal static void Open(string destination) { Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true }); }
        internal static void MarkPrivate(IDataObject data)
        {
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[1]), false);
        }
        internal static Button Button(string text)
        {
            return new Button { Content = text, Padding = new Thickness(10,5,10,5), MinHeight = 30, Margin = new Thickness(0,2,6,2) };
        }
    }
    internal sealed partial class MainController
    {
        internal readonly Window Window;
        private readonly string userDirectory;
        private readonly Action<string> writePrivateClipboard;
        private readonly Func<List<Adapter>> readAdapters;
        private DesktopClipboardListener clipboardListener;
        private readonly SavedDevices devices;
        private readonly TrustedDevices trusted;
        private HostService host;
        private ViewerConnection pending;
        private ViewerWindow viewer;
        private bool closing, loadingShare, keepingAwake;
        private static readonly string[] Pages = { "Connect", "Share", "Login", "Guide", "Devices", "Files", "Wall" };
        private static readonly string[] Titles = { "远程控制", "高级设置", "系统与投影", "使用指南", "设备列表", "文件中心", "屏幕墙" };
        private static readonly string[] Intros = {
            "局域网和异地连接都在这里。", "选择接入网络、允许的操作和已信任的设备。", "使用 Windows 投影、显示器和远程桌面。", "局域网、异地连接与会话操作。", "管理收藏、最近连接，以及获准连接本机的设备。", "管理收发文件，也可直接连接远端文件夹。", "同时查看多台已授权电脑，点击卡片上的断开即可停止。" };
        internal MainController(string directory = null,Action<string> copyPrivate=null,ApplicationUpdate updates=null,
            Func<List<Adapter>> listAdapters=null)
        {
            userDirectory = directory ?? Vault.DirectoryPath;
            applicationUpdate=updates ?? ApplicationUpdate.ForUser();
            writePrivateClipboard=copyPrivate ?? WorkbenchDialogs.CopyPrivate;
            readAdapters=listAdapters ?? Adapter.List;
            devices = new SavedDevices(userDirectory); trusted = new TrustedDevices(userDirectory);
            recentConnections = new RecentConnections(userDirectory);
            Ui.InstallTheme();
            using (var xml = Assembly.GetExecutingAssembly().GetManifestResourceStream("DirectDesk.Main.xaml"))
                Window = (Window)XamlReader.Load(xml);
            Ui.StyleWindow(Window);
            T<TextBlock>("Machine").Text = Environment.MachineName;
            T<TextBlock>("AppVersion").Text = "v" + ApplicationUpdate.RunningVersion;
            T<TextBlock>("Account").Text = Environment.UserName;
            for (int i = 0; i < Pages.Length; i++) { int index = i; On("Nav" + Pages[i], () => Page(index)); }
            var quality = T<ComboBox>("ConnectQuality"); quality.ItemsSource = Quality.All; quality.SelectedIndex = 0;
            var rates = T<ComboBox>("ConnectFps"); rates.ItemsSource = Quality.FrameRates;
            On("Paste", PasteTarget);
            BindWorkbench();
            On("AppUpdate",UpdateClicked);
            BindUpdateSource();
            BindRecentConnections();
            BindHostMembers();
            BindHostAudio();
            DataObject.AddCopyingHandler(T<TextBox>("Invite"), (s,e) => Ui.MarkPrivate(e.DataObject));
            On("Connect", () => Connect(T<TextBox>("Invite").Text));
            T<TextBox>("Invite").PreviewKeyDown += (s,e) => {
                if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; Connect(T<TextBox>("Invite").Text); }
            };
            On("OpenSaved", () => OpenSaved(SessionMode.Desktop));
            T<ListBox>("Saved").MouseDoubleClick += (s,e) => OpenSaved(SessionMode.Desktop);
            On("Forget", () => {
                var item = T<ListBox>("Saved").SelectedItem as SavedDevice;
                if (item != null) { devices.Forget(item); UpdateSaved(); Feedback("已从常用电脑移除。"); }
            });
            On("Refresh", Refresh);
            On("Share", () => { if (host == null) StartHost(); else StopHost(); });
            On("Rotate", Rotate);
            On("Copy", () => {
                var link = host == null ? null : host.Invitation;
                if (link != null) CopyLocal(link.Encode(),"已复制连接码。",() => host != null && host.Invitation == link);
            });
            On("RevokeTrust", RevokeTrust);
            T<ListBox>("TrustedList").SelectionChanged += (s,e) => ShowTrustDetails();
            T<RadioButton>("FavoritesTab").Checked += (s,e) => Safe(RefreshDevicePage);
            T<RadioButton>("TrustedTab").Checked += (s,e) => Safe(RefreshDevicePage);
            On("ManageTrust",() => { T<RadioButton>("TrustedTab").IsChecked = true; Page(4); });
            On("OpenFolder", () => { Directory.CreateDirectory(ExchangeDirectory); Ui.Open(ExchangeDirectory); });
            T<CheckBox>("AllowControl").Checked += (s,e) => HostState();
            T<CheckBox>("AllowControl").Unchecked += (s,e) => HostState();
            T<CheckBox>("AllowCollab").Checked += (s,e) => Safe(ChangeCollaboration);
            T<CheckBox>("AllowCollab").Unchecked += (s,e) => Safe(ChangeCollaboration);
            On("RdpOpen", OpenRdp); On("RdpSettings", () => Ui.Open("ms-settings:remotedesktop"));
            On("VpnGuide", () => Ui.Open("https://tailscale.com/docs/how-to/connect-to-devices"));
            T<TextBox>("RdpAddress").KeyDown += (s,e) => { if (e.Key == System.Windows.Input.Key.Enter) Safe(OpenRdp); };
            Window.Closing += OnClosing;
            Window.Deactivated += (s,e) => HidePassword();
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
            Page(0);
            try { devices.Load(); } catch (Exception e) { Feedback("常用电脑读取失败。" + Ui.Error(e)); }
            Safe(()=>passwordSetting=PasswordSetting.Read(userDirectory));
            UpdateSaved(); Safe(Refresh); HostState();
            Safe(ReadPreferences);
            BindHostDisplays();
            rates.SelectedItem = Quality.All[quality.SelectedIndex].DefaultFps;
            Safe(ReadVideoPreferences);
            quality.SelectionChanged += (s,e) => Safe(SaveVideoPreferences);
            rates.SelectionChanged += (s,e) => Safe(SaveVideoPreferences);
        }
        private TElement T<TElement>(string name) where TElement:class { return (TElement)Window.FindName(name); }
        private void On(string name, Action handler) { T<Button>(name).Click += (s,e) => Safe(handler); }
        private void Safe(Action action) { try { action(); } catch (Exception e) { Feedback(Ui.Error(e)); } }
        internal void Feedback(string text) { T<TextBlock>("Feedback").Text = text; }
        private void Post(Action action)
        {
            if (!Window.Dispatcher.HasShutdownStarted) Window.Dispatcher.BeginInvoke(new Action(() => { if (!closing) action(); }));
        }
        private void Page(int index)
        {
            if (index != 0) { HidePassword(); HideRustPassword(); }
            for (int i=0; i<Pages.Length; i++)
            {
                T<StackPanel>("Page" + Pages[i]).Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
                var nav = T<Button>("Nav" + Pages[i]);
                nav.Background = i == index ? Ui.Brush("SilverBrush") : Brushes.Transparent;
                nav.Foreground = Ui.Brush(i == index ? "InkBrush" : "MutedBrush");
            }
            T<TextBlock>("PageTitle").Text = Titles[index]; T<TextBlock>("PageIntro").Text = Intros[index];
            T<ScrollViewer>("Scroll").ScrollToTop(); Feedback("");
            if (index == 1 && host == null && !loadingShare) Safe(Refresh);
            if (Pages[index] == "Files") Safe(UpdateLocalFiles);
            if (Pages[index] == "Devices") RefreshDevicePage();
        }
        private void RefreshDevicePage()
        {
            bool showTrust = T<RadioButton>("TrustedTab").IsChecked == true;
            bool showRecent = T<RadioButton>("RecentTab").IsChecked == true;
            T<Border>("FavoritePanel").Visibility = showTrust || showRecent ? Visibility.Collapsed : Visibility.Visible;
            T<Border>("RecentPanel").Visibility = showRecent ? Visibility.Visible : Visibility.Collapsed;
            T<Border>("TrustPanel").Visibility = showTrust ? Visibility.Visible : Visibility.Collapsed;
            if (T<StackPanel>("PageDevices").Visibility != Visibility.Visible) return;
            if (showTrust)
            {
                UpdateTrust();
                var list = T<ListBox>("TrustedList");
                if (list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
            }
            else if (showRecent) UpdateRecent();
            else { devices.Load(); UpdateSaved(); }
        }
        private void UpdateTrust()
        {
            var items = trusted.List(); var list = T<ListBox>("TrustedList");
            var selected = list.SelectedItem as TrustedDevice;
            list.ItemsSource = items;
            if (selected != null) list.SelectedItem = items.Find(d => d.Id == selected.Id);
            list.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            T<TextBlock>("TrustEmpty").Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowTrustDetails();
        }
        private void ShowTrustDetails()
        {
            var device = T<ListBox>("TrustedList").SelectedItem as TrustedDevice;
            T<StackPanel>("TrustDetails").Visibility = device == null ? Visibility.Collapsed : Visibility.Visible;
            T<Button>("RevokeTrust").IsEnabled = device != null;
            T<TextBlock>("TrustPermissions").Text = device == null ? "" : TrustedDevice.Describe(device.Access);
            T<TextBlock>("TrustFingerprint").Text = device == null ? "" :
                string.Join(" ",Enumerable.Range(0,8).Select(i => device.Id.Substring(8*i,8)));
        }
        private void RevokeTrust()
        {
            var device = T<ListBox>("TrustedList").SelectedItem as TrustedDevice;
            if (device == null) return;
            if (host != null) host.Revoke(device); else trusted.Forget(device);
            UpdateTrust(); Feedback("已撤销 " + device.Name + " 的信任。下次连接须重新确认。");
        }
        private void ConfirmConnection(ConnectionRequest request)
        {
            Post(() => {
                if (request.Decision.IsCompleted) return;
                if (host == null || !Native.InteractiveDesktop()) { request.Reply(AccessDecision.Deny); return; }
                try
                {
                    var prompt = new ApprovalWindow(request);
                    if (Window.WindowState == WindowState.Minimized) prompt.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    else prompt.Owner = Window;
                    prompt.Show();
                }
                catch (Exception e) { request.Reply(AccessDecision.Deny); Feedback(Ui.Error(e)); }
            });
        }
        private void UpdateSaved(SavedDevice preferred = null)
        {
            string filter = T<TextBox>("DeviceSearch").Text.Trim();
            var rows = devices.Items.Where(d => d.Caption.IndexOf(filter,StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            bool any = rows.Count > 0;
            var list = T<ListBox>("Saved");
            var selected = preferred ?? list.SelectedItem as SavedDevice;
            list.ItemsSource = rows;
            list.SelectedItem = (selected == null ? null : rows.Find(d => d.Code == selected.Code || selected.SamePin(d))) ?? rows.FirstOrDefault();
            list.Visibility = T<WrapPanel>("SavedActions").Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            T<Border>("NoSaved").Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            T<TextBlock>("SavedEmptyText").Text = devices.Items.Count == 0 ?
                "还没有收藏。在首页输入设备代码后，点输入框右侧的星标即可收藏。" : "没有匹配的设备，请换个名称或地址搜索。";
            RefreshFavoriteStar();
        }
        private void OpenSaved(SessionMode mode)
        {
            var item = T<ListBox>("Saved").SelectedItem as SavedDevice;
            if (item == null) return;
            recentTarget = null;
            HomeMode(mode); T<TextBox>("Invite").Text = item.Code;
            if (item.NeedsPassword)
            {
                var password = T<PasswordBox>("RemotePassword"); password.Clear(); password.Focus();
                Feedback("输入这台设备当前的连接密码，再点「连接」。"); return;
            }
            Connect(item.Code);
        }
        private void Connect(string text) { ConnectTarget(text, retryMode ?? SelectedMode(), recentTarget); }
        private async void ConnectTarget(string text, SessionMode mode,RecentConnection fromHistory = null)
        {
            if (pending != null) return;
            bool mirror = mode == SessionMode.Watch && mirrorNext;
            text = (text ?? "").Trim();
            string numeric;
            if (RustDeskClient.TryReadId(text,out numeric)) { LaunchRust(numeric,mode); return; }
            System.Net.IPEndPoint address;
            QuickPassword quick=null;
            bool byAddress = Pairing.Address(text,out address) || QuickPassword.SplitInvite(text,out address,out quick);
            QuickPassword standalone;
            if(!byAddress && DeviceCode.IsCompleteCandidate(text)) { Feedback("设备代码有误，请核对后重新输入。"); return; }
            if(!byAddress && QuickPassword.TryParseEntered(text,out standalone)) { FillShortPassword(standalone); return; }
            if (mode == SessionMode.Desktop || mode == SessionMode.Watch || mode == SessionMode.Collaborate)
                if (viewer != null && viewer.IsVisible) { viewer.Activate(); Feedback("请先断开当前桌面，或使用屏幕墙同时观看多台电脑。"); return; }
            Link link = null;
            try { if (!byAddress) { link = Link.Parse(text); address = new System.Net.IPEndPoint(link.Address,link.Port); } }
            catch (Exception) { Feedback("请输入设备代码、RustDesk 数字设备码，或粘贴连接邀请。"); return; }
            if (host != null && address.Address.Equals(host.Invitation.Address) && address.Port == host.Invitation.Port)
            { Feedback("这是正在共享的本机，请在另一台电脑连接。"); return; }
            if (mode == SessionMode.Wall && !CanAddTile(address)) return;
            string startingTarget=T<TextBox>("Invite").Text;
            string startingPassword=T<PasswordBox>("RemotePassword").Password;
            var connection = new ViewerConnection(userDirectory); pending = connection;
            connection.Identified = id => Post(() => {
                if (pending == connection) Feedback("正在验证设备身份。本机设备指纹  " + id + "。");
            });
            int quality = T<ComboBox>("ConnectQuality").SelectedIndex;
            int fps = (int)T<ComboBox>("ConnectFps").SelectedItem;
            ShareAccess team=ShareAccess.View;
            if(mode==SessionMode.Collaborate)
            {
                if(T<CheckBox>("TeamFileRequest").IsChecked==true) team|=ShareAccess.Files;
                if(T<CheckBox>("TeamClipRequest").IsChecked==true) team|=ShareAccess.Clipboard;
            }
            var bookmark=fromHistory==null ? null : fromHistory.Bookmark;
            byte[] expectedPin=bookmark!=null ? bookmark.Fingerprint : retryPin;
            T<Button>("Connect").IsEnabled = T<Button>("OpenSaved").IsEnabled = false;
            Feedback("正在连接 " + DirectEntryText(text,address) + " …");
            try
            {
                if (byAddress)
                {
                    string password = quick==null ? startingPassword : quick.Code;
                    bool shortInvite=quick!=null || pastedShortInvite;
                    passwordBeforeAddress=false;
                    if(bookmark!=null && fromHistory.WasPaired && quick==null && retryMode==null && string.IsNullOrEmpty(password) &&
                        bookmark.Address.Equals(address.Address) && bookmark.Port==address.Port)
                        link=bookmark;
                    if(fromHistory==null && quick==null && expectedPin==null && retryMode==null && string.IsNullOrEmpty(password))
                    {
                        var matches=recentConnections.List().Where(item=>item.Bookmark!=null && item.Bookmark.Address.Equals(address.Address) && item.Bookmark.Port==address.Port).ToList();
                        if(matches.Count==1 && matches[0].WasPaired) link=matches[0].Bookmark;
                    }
                    if(link==null && string.IsNullOrEmpty(password)) throw new PasswordInputException("请输入对方当前的临时口令或自定义口令。");
                    if(link==null) using (var bootstrap = new TcpClient(AddressFamily.InterNetwork))
                    {
                        pairingSocket = bootstrap;
                        try { link = await Task.Run(() => Pairing.Resolve(address,password,bootstrap,expectedPin,shortInvite)); }
                        finally { pairingSocket = null; }
                    }
                }
                if (closing) { connection.Dispose(); return; }
                await Task.Run(() => connection.OpenVideo(link, quality, mode, fps,team));
                if (closing) { connection.Dispose(); return; }
                retryPin=null; retryMode=null;
                if(T<TextBox>("Invite").Text==startingTarget && T<PasswordBox>("RemotePassword").Password==startingPassword) T<PasswordBox>("RemotePassword").Clear();
                string status = "已连接 " + connection.HostName + " · " + link.Address;
                if ((mode == SessionMode.Desktop || mode == SessionMode.Collaborate) && !connection.CanControl) status += " · 仅观看";
                if((team & ShareAccess.Files)!=0 && !connection.CanFiles) status+=" · 对端未开放协作文件收发";
                if((team & ShareAccess.Clipboard)!=0 && !connection.CanClipboard) status+=" · 对端未开放协作剪贴板";
                try
                {
                    if (devices.UpdateConnected(connection.HostName, connection.Paired || link.OneUse ? link.Bookmark() : link)) UpdateSaved();
                }
                catch (Exception e) { status += "。常用电脑更新失败。" + Ui.Error(e); }
                if (mode == SessionMode.Wall) AddTile(connection,link);
                else if (mode == SessionMode.Files) OpenFilesOnly(connection,link);
                else
                {
                    var remote = new ViewerWindow(connection,link,quality,() => {
                        if(link.OneUse && !connection.Paired) PromptPassword(link,mode,"请输入对方当前的连接密码。");
                        else ConnectTarget((connection.Paired ? link.Bookmark() : link).Encode(),mode);
                    });
                    remote.QualitySelected += index => T<ComboBox>("ConnectQuality").SelectedIndex = index;
                    remote.FrameRateSelected += rate => T<ComboBox>("ConnectFps").SelectedItem = rate;
                    viewer = remote;
                    if (!connection.IndependentFrameRate) status += "。此被控端按画质固定帧率，当前为 " + connection.TargetFps + " 帧/秒。";
                    if (mode == SessionMode.Collaborate) remote.Title = connection.HostName + " · 多人协作";
                    if (mirror) { remote.StartMirrored(); ResetMirror(); }
                    remote.Closed += (s,e) => { if (viewer == remote) viewer = null; };
                    remote.Show();
                }
                if (mode != SessionMode.Wall)
                {
                    try { RecordRecent(link,connection,mode); }
                    catch (Exception e) { status += "。最近连接保存失败。" + Ui.Error(e); }
                }
                Feedback(status);
            }
            catch (Exception e)
            {
                connection.Dispose();
                if (!closing)
                {
                    string reason = Ui.Error(e);
                    bool sameEntry=T<TextBox>("Invite").Text==startingTarget && T<PasswordBox>("RemotePassword").Password==startingPassword;
                    if(e is PasswordInputException && sameEntry)
                    { PromptPassword(address,expectedPin,mode,reason); return; }
                    if(sameEntry && (e is PasswordRequiredException || (link!=null && reason.StartsWith("连接码已失效",StringComparison.Ordinal))))
                    { PromptPassword(address,link==null ? expectedPin : link.Fingerprint,mode,e is PasswordRequiredException ? reason : "连接码已失效，请输入对方当前的连接密码重新配对。"); return; }
                    if (!byAddress && fromHistory != null && recentTarget == fromHistory)
                        reason += " 如需重新配对，请输入对方当前密码，或粘贴最新连接码。";
                    if (e is SocketException || e is TimeoutException)
                        reason += " 异地连接请使用跨网数字设备码，或让两台电脑通过 VPN 互通。";
                    Feedback(reason);
                }
            }
            finally { pending = null; if (!closing) T<Button>("Connect").IsEnabled = T<Button>("OpenSaved").IsEnabled = true; }
        }
        private void PromptPassword(Link target,SessionMode mode,string message)
        { PromptPassword(new System.Net.IPEndPoint(target.Address,target.Port),target.Fingerprint,mode,message); }
        private void PromptPassword(System.Net.IPEndPoint address,byte[] pin,SessionMode mode,string message)
        {
            bool mirror=mirrorNext;
            HomeMode(mode);
            var field=T<TextBox>("Invite");
            field.Text=DirectEntryText(field.Text,address);
            retryPin=pin; retryMode=mode;
            if(mirror && mode==SessionMode.Watch) { mirrorNext=true; T<Button>("Connect").Content="全屏镜像"; }
            T<PasswordBox>("RemotePassword").Clear(); T<PasswordBox>("RemotePassword").Focus(); Feedback(message);
        }
        private void Refresh()
        {
            SetNetworkChoices(readAdapters());
            RefreshDisplayChoices();
            HostState();
        }
        internal async void StartHost()
        {
            if (loadingShare || host != null) return;
            if (T<CheckBox>("RdpOnly").IsChecked == true) { Page(2); Feedback("已选择仅使用 Windows 账户登录。请在目标电脑启用系统远程桌面。"); return; }
            SetNetworkChoices(readAdapters());
            var adapter = T<ComboBox>("Adapters").SelectedItem as Adapter;
            var selected = T<ComboBox>("Displays").SelectedItem as Display;
            if (adapter == null) { Feedback("当前网络不可用。请检查网络，或点设备代码下方的选网菜单。"); return; }
            if (selected == null) { Feedback("请选择有效的显示器，然后开启共享。"); return; }
            var monitors=BuildSharedDisplays(HostSource.From(selected),T<CheckBox>("SwitchDisplay").IsChecked==true);
            bool control = T<CheckBox>("AllowControl").IsChecked == true;
            var options = new ExchangeOptions();
            ApplyHostAudioOptions(options);
            if (T<CheckBox>("AllowFiles").IsChecked == true) options.Directory = ExchangeDirectory;
            options.AllowCollaboration = T<CheckBox>("AllowCollab").IsChecked == true;
            options.DesktopUnlocked = Native.InteractiveDesktop;
            options.HostAlias = localAlias;
            if (control && T<CheckBox>("AllowClipboard").IsChecked == true)
            {
                options.ReadClipboard = () => Window.Dispatcher.Invoke(new Func<string>(() => {
                    if (!Native.InteractiveDesktop()) throw new InvalidOperationException("远端已锁屏。"); return DesktopClipboardListener.TransferableText();
                }));
                options.PasteTarget=DesktopClipboardListener.GetForegroundWindow;
                options.WritePaste = s => Window.Dispatcher.Invoke(new Func<uint>(() => {
                    if (!Native.InteractiveDesktop()) throw new InvalidOperationException("远端已锁屏。");
                    return DesktopClipboardListener.WritePaste(s);
                }));
                options.WriteClipboard = s => Window.Dispatcher.Invoke(new Action(() => {
                    if (!Native.InteractiveDesktop()) throw new InvalidOperationException("远端已锁屏。");
                    if (s.Length > 0) Clipboard.SetText(s);
                }));
            }
            options.Activity = message => Post(() => Feedback(message));
            try { SavePreferences(); } catch (Exception e) { Feedback("共享偏好保存失败。" + Ui.Error(e)); return; }
            loadingShare = true; HostState(); Feedback("正在准备加密连接 …");
            try
            {
                options.PasswordSetting=passwordSetting=PasswordSetting.Read(userDirectory);
                var key = await Task.Run(() => Vault.GetIdentity(userDirectory, false));
                if (closing) { key.Dispose(); return; }
                if(options.ReadClipboard!=null)
                {
                    var copy=new RemoteTextCopy(files=>Window.Dispatcher.Invoke(new Func<CopiedContent>(()=>
                        Native.InteractiveDesktop() ? DesktopClipboardListener.ReadSelection(Clipboard.GetDataObject(),files) : null)),
                        DesktopClipboardListener.GetClipboardSequenceNumber);
                    clipboardListener=DesktopClipboardListener.Attach(Window,copy);
                    if(clipboardListener!=null) options.CopiedText=copy;
                }
                AttachHost(new HostService(key, adapter.Address, Link.DefaultPort, monitors, control, options,
                    T<CheckBox>("Temporary").IsChecked == true, trusted, ConfirmConnection));
                bool requested = T<CheckBox>("StayAwake").IsChecked == true;
                keepingAwake = requested && Native.SetThreadExecutionState(0x80000001) != 0;
                Feedback(requested && !keepingAwake ? "共享已开启，Windows 未接受保持唤醒请求。" : "共享已开启，可复制连接码。");
            }
            catch (Exception e) { if (!closing) Feedback("开启共享失败。" + Ui.Error(e)); }
            finally { if(host==null) StopClipboardListener(); loadingShare = false; if (!closing) HostState(); }
        }
        internal void AttachHost(HostService service)
        {
            host = service;
            service.Changed += () => Post(() => {
                if (host != service) return;
                HostState();
                if (T<StackPanel>("PageDevices").Visibility == Visibility.Visible && T<RadioButton>("TrustedTab").IsChecked == true) Safe(UpdateTrust);
            });
            HostState();
        }
        private void StopHost()
        {
            var old = host; host = null; StopClipboardListener(); if (old != null) old.Dispose(); RestoreSleep(); HostState(); Feedback("已停止共享。");
        }
        private void StopClipboardListener() { if(clipboardListener!=null) { clipboardListener.Dispose(); clipboardListener=null; } }
        private void RestoreSleep()
        {
            if (keepingAwake) { Native.SetThreadExecutionState(0x80000000); keepingAwake = false; }
        }
        private void ChangeCollaboration()
        {
            bool allow = T<CheckBox>("AllowCollab").IsChecked == true;
            if (host == null || host.AllowCollaboration == allow) return;
            try { host.SetCollaboration(allow); }
            finally { HostState(); }
            string state = allow ? "已允许多人加入，最多 4 个连接。" : "已关闭多人加入，在线成员可继续使用。";
            try { SavePreferences(); }
            catch (Exception ex) { Feedback(state + " 下次共享的偏好保存失败。" + Ui.Error(ex)); return; }
            Feedback(state);
        }
        private void HostState()
        {
            bool sharing = host != null, edit = !sharing && !loadingShare;
            RefreshHostAudio();
            var members = sharing ? host.OnlineMembers() : new HostMember[0];
            ShowHostMembers(members,sharing);
            foreach (string name in new[] { "Adapters", "Displays", "Refresh", "AutoNetwork", "AllowControl", "Rotate", "Temporary", "StayAwake", "RdpOnly", "EditAlias" })
                T<Control>(name).IsEnabled = edit;
            RefreshHostDisplays();
            bool control = T<CheckBox>("AllowControl").IsChecked == true;
            T<Control>("AllowClipboard").IsEnabled = edit && control;
            var collaboration = T<CheckBox>("AllowCollab");
            if (sharing) collaboration.IsChecked = host.AllowCollaboration;
            collaboration.IsEnabled = !loadingShare;
            T<CheckBox>("AllowCollabHome").IsEnabled = sharing && !loadingShare;
            T<Control>("AllowFiles").IsEnabled = edit;
            T<Button>("Share").IsEnabled = !loadingShare;
            T<Button>("Share").Content = sharing ? "停止共享" : (T<CheckBox>("RdpOnly").IsChecked == true ? "系统登录设置" : "开启共享");
            var share = T<Button>("Share");
            share.Background = Ui.Brush(sharing ? "RaisedBrush" : "SilverBrush");
            share.Foreground = Ui.Brush(sharing ? "DangerBrush" : "InkBrush");
            share.BorderBrush = Ui.Brush(sharing ? "LineBrush" : "SilverBrush");
            T<Button>("Copy").IsEnabled = sharing;
            T<TextBlock>("ShareTitle").Text = (string.IsNullOrEmpty(localAlias) ? Environment.MachineName : localAlias) + "   ·   " +
                (!sharing ? (T<CheckBox>("RdpOnly").IsChecked == true ? "仅 Windows 账户登录" : "共享已关闭") : (members.Length == 0 ? "正在等待连接" : "已连接 " + members.Length + " 人"));
            T<TextBlock>("ShareInfo").Text = sharing ? "监听 " + host.Invitation.Address + "  ·  TCP " + host.Invitation.Port +
                (control ? "  ·  可远程操作" : "  ·  仅观看") + (T<CheckBox>("Temporary").IsChecked == true ? "  ·  临时连接码" : "  ·  固定连接码") :
                "首次连接须由本机确认。可以只允许本次，也可以信任指定设备。";
            T<TextBlock>("LocalState").Text = !sharing ? "本机未共享" : (members.Length == 0 ? "本机正在共享" : "远端已连接 · " + members.Length + " 人");
            T<TextBlock>("LocalState").Foreground = Ui.Brush(sharing ? "TextBrush" : "DimBrush");
            T<System.Windows.Shapes.Ellipse>("StatusDot").Fill = Ui.Brush(sharing ? "AmberBrush" : "DimBrush");
            T<Border>("SharingCard").BorderBrush = Ui.Brush(sharing ? "AmberBrush" : "SoftLineBrush");
            CredentialsState();
        }
        private async void Rotate()
        {
            if (loadingShare || host != null) return;
            if (MessageBox.Show(Window, "重置会使这台电脑以前发出的连接码全部失效。继续重置？", "重置连接密钥",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            loadingShare = true; HostState();
            try { await Task.Run(() => { using (Vault.GetIdentity(userDirectory, true)) { } }); Feedback("密钥已重置，下次开启共享后请复制新码。"); }
            catch (Exception e) { Feedback(Ui.Error(e)); }
            finally { loadingShare = false; if (!closing) HostState(); }
        }
        private void OpenRdp()
        {
            string target = T<TextBox>("RdpAddress").Text.Trim();
            UriHostNameType kind = Uri.CheckHostName(target);
            if ((kind != UriHostNameType.Dns && kind != UriHostNameType.IPv4) || target.StartsWith("-") || target.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '.')))
                throw new FormatException("请输入有效的 IPv4 地址或电脑名称。");
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe"), "/v:" + target) { UseShellExecute = false });
        }
        private void OnClosing(object sender, CancelEventArgs e)
        {
            if ((host != null || RustReceiverActive) && MessageBox.Show(Window, "本机正在接收远程连接。退出后，本次共享和异地接收会关闭。", "停止共享并退出？",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) { e.Cancel = true; return; }
            closing = true; Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            StopRustReceiver();
            StopNativeRustAccount();
            StopClipboardListener();
            if(updateCancellation!=null) updateCancellation.Cancel();
            if (pending != null) pending.Dispose(); if (host != null) host.Dispose(); if (viewer != null) viewer.Close();
            if(nativeRustViewer!=null) nativeRustViewer.Close();
            CloseWorkbench();
            RestoreSleep();
        }
        private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason != Microsoft.Win32.SessionSwitchReason.SessionLock && e.Reason != Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect &&
                e.Reason != Microsoft.Win32.SessionSwitchReason.RemoteDisconnect && e.Reason != Microsoft.Win32.SessionSwitchReason.SessionLogoff) return;
            Post(() => {
                HidePassword(); HideRustPassword();
                if(nativeRustHost!=null) StopNativeRustHost("Windows 会话锁定，异地接收已关闭。");
                if(nativeRustViewer!=null)nativeRustViewer.ReleaseForegroundInput();
            });
            var sharing = host; if (sharing != null) sharing.DisconnectOnLock();
        }
    }
}
