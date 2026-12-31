using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DirectDesk
{
    internal static class RustDeskClient
    {
        internal const string Version = "1.5.3";
        internal const string FileName = "rustdesk-1.5.3-x86_64.exe";
        internal const string Digest = "523BA0EFBF62A21739961B62C7DAAFFB44D3DA86139C546B364FD4E1333ED249";
        internal static string Normalize(string input)
        {
            var id = new StringBuilder();
            foreach (char digit in (input ?? "").Trim())
            {
                if (digit == ' ' || digit == '\t' || digit == '\u00A0' || digit == '\u202F' || digit == '\u3000')
                    continue;
                id.Append(digit >= '０' && digit <= '９' ? (char)('0' + digit - '０') : digit);
            }
            return id.ToString();
        }
        internal static bool ValidId(string id) { return id != null && id.Length >= 6 && id.Length <= 16 && id.All(c => c >= '0' && c <= '9'); }
        internal static bool TryReadId(string input, out string id)
        {
            id = Normalize(input);
            return ValidId(id);
        }
        internal static bool SupportsIdMode(SessionMode mode) { return mode == SessionMode.Desktop || mode == SessionMode.Files; }
        internal static string Arguments(string id, SessionMode mode, bool relay = false)
        {
            if (id == null && !relay) return "";
            if (!ValidId(id)) throw new FormatException("请输入 RustDesk 数字设备码。");
            if (!SupportsIdMode(mode))
                throw new InvalidOperationException("数字设备码支持远程控制和文件传输。仅观看、多人协作与屏幕墙请使用直连地址或 DD1 连接码。");
            string action = mode == SessionMode.Files ? "--file-transfer " : "--connect ";
            return action + id + " --no-server" + (relay ? " --relay" : "");
        }
        internal static ProcessStartInfo VerifiedStart(string folder,string id,SessionMode mode,bool relay = false)
        {
            string args = Arguments(id,mode,relay);
            string file = Path.Combine(folder,"RustDesk",FileName);
            if (!File.Exists(file)) throw new FileNotFoundException("缺少跨网连接组件。请重新安装 DirectDesk，或完整解压免安装包。");
            using (var source = File.OpenRead(file))
            using (var sha = SHA256.Create())
                if (BitConverter.ToString(sha.ComputeHash(source)).Replace("-","") != Digest)
                    throw new InvalidDataException("跨网连接组件校验失败，请重新安装 DirectDesk，或重新解压免安装包。");
            return new ProcessStartInfo(file,args) { WorkingDirectory = Path.GetDirectoryName(file), UseShellExecute = false };
        }

        internal static ProcessStartInfo ReceiverStart(string folder)
        {
            var start=VerifiedStart(folder,null,SessionMode.Desktop);
            start.Arguments="--server";
            return start;
        }
    }

    internal static class WorkbenchDialogs
    {
        internal static Window Sheet(Window owner,string title,StackPanel panel)
        {
            var w = new Window { Owner = owner, Title = title, Width = 426, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
            Ui.StyleWindow(w); panel.Margin = new Thickness(22); w.Content = panel; return w;
        }
        internal static TextBlock Label(string text)
        { return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Brush("MutedBrush"), Margin = new Thickness(0,4,0,8) }; }
        internal static string Ask(Window owner,string title,string prompt,string value,int max)
        {
            var panel = new StackPanel(); var window = Sheet(owner,title,panel); panel.Children.Add(Label(prompt));
            var box = new TextBox { Text = value ?? "", MaxLength = max }; panel.Children.Add(box);
            var ok = Ui.Button("确定"); ok.IsDefault = true; ok.Margin = new Thickness(0,12,0,0);
            ok.HorizontalAlignment = HorizontalAlignment.Right; panel.Children.Add(ok);
            ok.Click += (s,e) => { if (box.Text.Trim().Length > 0) window.DialogResult = true; };
            window.Loaded += (s,e) => { box.Focus(); box.SelectAll(); };
            return window.ShowDialog() == true ? box.Text.Trim() : null;
        }
        internal static byte[] QrBytes(string value)
        {
            return QRCoder.PngByteQRCodeHelper.GetQRCode(value,QRCoder.QRCodeGenerator.ECCLevel.M,5);
        }
        internal static void ShowQr(Window owner, Link link)
        {
            var panel = new StackPanel(); var window = Sheet(owner,"连接二维码",panel);
            var image = new BitmapImage();
            using (var bytes = new MemoryStream(QrBytes(link.Encode())))
            {
                image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = bytes; image.EndInit(); image.Freeze();
            }
            var code = new Image { Source = image, Width = image.PixelWidth, Height = image.PixelHeight, Stretch = Stretch.None };
            panel.Children.Add(code); panel.Children.Add(Label("扫码可取得完整 DD1 连接码。请仅向要授权的设备展示。"));
            var close = Ui.Button("关闭"); close.IsCancel = true; close.HorizontalAlignment = HorizontalAlignment.Right; panel.Children.Add(close);
            window.ShowDialog();
        }
        internal static void CopyPrivate(string text)
        {
            var data = new DataObject(); data.SetText(text); Ui.MarkPrivate(data); Clipboard.SetDataObject(data,true);
        }
    }

    internal sealed partial class MainController
    {
        private TcpClient pairingSocket;
        private bool launchingRust, mirrorNext;
        private string localAlias = "";
        private string networkId = "", networkAddress = "";
        private bool restoringNetwork;
        private Link revealedInvitation;
        private QuickPassword revealedQuick;
        private PasswordSetting passwordSetting;
        private byte[] retryPin;
        private SessionMode? retryMode;
        private bool passwordBeforeAddress, pastedShortInvite;
        private readonly System.Windows.Threading.DispatcherTimer passwordTimer=new System.Windows.Threading.DispatcherTimer();
        private static readonly string[] PreferenceFlags = { "AllowControl","AllowClipboard","AllowFiles","Temporary","SwitchDisplay","StayAwake","AllowCollab","RdpOnly" };
        private readonly Dictionary<IPEndPoint,ViewerConnection> wall = new Dictionary<IPEndPoint,ViewerConnection>();
        private readonly List<Window> fileWindows = new List<Window>();
        private string ExchangeDirectory { get { return Path.Combine(userDirectory,"收发文件"); } }
        private void BindWorkbench()
        {
            On("CopyAddress",() => {
                var address=T<TextBlock>("LocalAddress").Text;
                IPAddress parsed;
                if (IPAddress.TryParse(address,out parsed))
                    CopyLocal(address,"已复制设备地址。",() => address == T<TextBlock>("LocalAddress").Text);
            });
            On("CopyDeviceCode",() => {
                var code=T<TextBlock>("LocalDeviceCode").Text;
                IPEndPoint parsed;
                if (DeviceCode.TryParse(code,out parsed))
                    CopyLocal(code,"已复制设备代码。对方可在远程控制首页粘贴。",() => code == T<TextBlock>("LocalDeviceCode").Text);
            });
            BindFavoriteStar();
            BindPasswords();
            On("EditAlias",() => {
                string name = WorkbenchDialogs.Ask(Window,"本机别名","连接后，对方会同时看到别名与 Windows 计算机名。",string.IsNullOrEmpty(localAlias) ? Environment.MachineName : localAlias,48);
                if (name != null) { localAlias = name; HostState(); SavePreferences(); }
            });
            On("SaveSettings",() => { SavePreferences(); Feedback("共享偏好已保存。"); });
            On("BackHome",() => Page(0));
            T<CheckBox>("RdpOnly").Click += (s,e) => Safe(() => {
                if (T<CheckBox>("RdpOnly").IsChecked==true) StopRustReceiver();
                SavePreferences(); HostState();
            });
            On("HostSettings",() => Page(1)); On("QuickFiles",() => Page(5)); On("QuickWall",() => Page(6)); On("QuickProjection",() => Page(2));
            BindNetworkPicker();
            On("AutoNetwork",() => ApplyHostNetwork(null));
            On("ShowPassword",() => {
                var link = host == null ? null : host.Invitation;
                if(link==null || host.HasManualPassword) return;
                if(revealedInvitation==link) { HidePassword(); return; }
                revealedQuick=host.Quick(true); revealedInvitation=link; passwordTimer.Start();
                CredentialsState();
            });
            On("CopyPassword",CopyCurrentPassword);
            On("CopyVisiblePassword",CopyCurrentPassword);
            On("ShowQr",() => { if (host != null) WorkbenchDialogs.ShowQr(Window,host.Invitation); });
            On("Renew",RefreshTemporaryPassword);
            T<ComboBox>("Adapters").SelectionChanged += (s,e) => {
                if (restoringNetwork) return;
                var adapter = T<ComboBox>("Adapters").SelectedItem as Adapter;
                if (adapter != null) { networkId = adapter.Id ?? ""; networkAddress = adapter.Address.ToString(); }
                CredentialsState();
            };
            T<CheckBox>("Temporary").Click += (s,e) => CredentialsState();
            T<TextBox>("Invite").TextChanged += (s,e) => { IPEndPoint target;
                retryPin=null; retryMode=null;
                string value=T<TextBox>("Invite").Text;
                string numericId;
                if (RustDeskClient.TryReadId(value,out numericId) ||
                    (passwordBeforeAddress && !DeviceCode.IsEntering(value) &&
                    !value.All(c => char.IsDigit(c) || char.IsWhiteSpace(c) || ".:：．。".IndexOf(c)>=0)))
                    passwordBeforeAddress=false;
                T<StackPanel>("PairInput").Visibility = passwordBeforeAddress || Pairing.Address(value,out target) ? Visibility.Visible : Visibility.Collapsed;
                if(!passwordBeforeAddress) T<PasswordBox>("RemotePassword").Clear();
                RefreshFavoriteStar();
                UpdateModeHelp();
            };
            On("PastePassword",PasteConnectionPassword);
            T<PasswordBox>("RemotePassword").PasswordChanged+=(s,e)=>pastedShortInvite=false;
            DataObject.AddPastingHandler(T<TextBox>("Invite"),(s,e)=>{
                if(!e.DataObject.GetDataPresent(DataFormats.UnicodeText)) return;
                string pasted=e.DataObject.GetData(DataFormats.UnicodeText) as string;
                if(ApplyPastedTarget(pasted)) e.CancelCommand();
            });
            DataObject.AddPastingHandler(T<PasswordBox>("RemotePassword"),(s,e)=>{
                if(e.DataObject.GetDataPresent(DataFormats.UnicodeText) && PasteInviteIntoPassword(e.DataObject.GetData(DataFormats.UnicodeText) as string))
                    e.CancelCommand();
            });
            T<PasswordBox>("RemotePassword").KeyDown += (s,e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; Connect(T<TextBox>("Invite").Text); } };
            T<TextBox>("DeviceSearch").TextChanged += (s,e) => UpdateSaved();
            On("WatchSaved",() => OpenSaved(SessionMode.Watch)); On("FileSaved",() => OpenSaved(SessionMode.Files));
            On("RenameSaved",() => {
                var item = T<ListBox>("Saved").SelectedItem as SavedDevice; if (item == null) return;
                string name = WorkbenchDialogs.Ask(Window,"设备备注","为这台电脑起一个容易辨认的名称。",item.Alias ?? item.Name,64);
                if (name != null) { devices.Rename(item,name); UpdateSaved(); }
            });
            On("ConnectFiles",() => HomeMode(SessionMode.Files)); On("ImportFile",AddLocalFiles); On("RefreshFiles",UpdateLocalFiles);
            On("ProjectConnect",() => { Ui.Open("ms-settings:display"); Feedback("在 Windows「多个显示器」中选择连接无线显示器。"); });
            On("ProjectReceive",() => Ui.Open("ms-settings:project"));
            On("MirrorLan",() => { HomeMode(SessionMode.Watch); mirrorNext = true; T<Button>("Connect").Content = "全屏镜像"; });
            foreach (string name in new[] { "ModeDesktop","ModeWatch","ModeFiles","ModeCollab" })
                T<RadioButton>(name).Checked += (s,e) => { retryMode=null; ResetMirror(); UpdateModeHelp(); };
            UpdateModeHelp();
            On("ProjectClone",() => Project("/clone")); On("ProjectExtend",() => Project("/extend"));
            BindRustReceiver();
            On("RustOpen",() => LaunchRust(null,SessionMode.Desktop));
            On("RustGuide",() => Ui.Open("https://rustdesk.com/docs/en/self-host/rustdesk-server-oss/"));
            On("RustRetryRelay",() => {
                string id;
                if (RustDeskClient.TryReadId(T<TextBox>("Invite").Text,out id))
                    LaunchRust(id,SelectedMode(),true);
            });
            On("WallAdd",ChooseWallTarget);
        }
        private async void PasteTarget()
        {
            var input = T<TextBox>("Invite"); string before = input.Text;
            try
            {
                string value = (await Ui.WithClipboardRetry(Ui.ReadClipboard)).Trim();
                if (closing || input.Text != before) return;
                if (value.Length == 0 || value.Length > input.MaxLength)
                    throw new FormatException("请复制设备代码、连接邀请或跨网数字设备码。");
                if(ApplyPastedTarget(value)) return;
                input.Text = value; input.Focus(); input.CaretIndex = value.Length; Feedback("");
            }
            catch (Exception e) { if (!closing && input.Text == before) Feedback(Ui.Error(e)); }
        }
        private bool ApplyPastedTarget(string value)
        {
            string text=(value ?? "").Trim();
            IPEndPoint target; QuickPassword code;
            var input=T<TextBox>("Invite");
            if(QuickPassword.SplitInvite(text,out target,out code))
            {
                input.Text=DirectEntryText(text,target);
                FillShortPassword(code); pastedShortInvite=true; return true;
            }
            string id;
            bool numeric=RustDeskClient.TryReadId(text,out id);
            bool direct=Pairing.Address(text,out target);
            bool invalidDeviceCode=!direct && DeviceCode.IsCompleteCandidate(text);
            if(!numeric && !direct && !invalidDeviceCode && QuickPassword.TryParseEntered(text,out code))
            { FillShortPassword(code); return true; }
            if(!numeric && !direct && !invalidDeviceCode && !text.StartsWith("DD1-",StringComparison.Ordinal)) return false;
            input.Text=numeric ? id : direct ? DirectEntryText(text,target) : text;
            input.Focus(); input.CaretIndex=input.Text.Length; Feedback(""); return true;
        }
        private static string DirectEntryText(string input,IPEndPoint endpoint)
        {
            int separator=input.IndexOfAny(new[]{'/','／'});
            string code=separator < 0 ? input : input.Substring(0,separator);
            IPEndPoint decoded;
            return DeviceCode.TryParse(code,out decoded) && decoded.Equals(endpoint) ? DeviceCode.Encode(endpoint.Address) :
                SavedDevice.AddressText(endpoint);
        }
        private bool PasteInviteIntoPassword(string value)
        {
            IPEndPoint supplied,current; QuickPassword code;
            if(!QuickPassword.SplitInvite(value,out supplied,out code)) return false;
            if(!Pairing.Address(T<TextBox>("Invite").Text,out current) || !current.Equals(supplied))
                Feedback("这条邀请的地址与当前设备不同。要连接邀请中的设备，请把整条邀请粘贴到地址框。");
            else { FillShortPassword(code); pastedShortInvite=true; }
            return true;
        }
        private void FillShortPassword(QuickPassword entered)
        {
            var address=T<TextBox>("Invite"); IPEndPoint endpoint; QuickPassword previous;
            if(QuickPassword.SplitInvite(address.Text,out endpoint,out previous)) address.Text=DirectEntryText(address.Text,endpoint);
            if(address.Text.Trim().StartsWith("DD1-",StringComparison.OrdinalIgnoreCase))
            {
                try {
                    var link=Link.Parse(address.Text.Trim()); address.Text=SavedDevice.AddressText(new IPEndPoint(link.Address,link.Port)); retryPin=link.Fingerprint;
                } catch(FormatException) { }
            }
            bool known=Pairing.Address(address.Text,out endpoint);
            if(!known) address.Clear();
            passwordBeforeAddress=!known; T<StackPanel>("PairInput").Visibility=Visibility.Visible;
            var box=T<PasswordBox>("RemotePassword"); box.Password=entered.Code;
            if(known) box.Focus(); else address.Focus();
            Feedback(known ? "已填入口令，点「连接」或按回车。" : "已填入口令，再输入对方的设备代码或地址。");
        }
        private async void PasteConnectionPassword()
        {
            var input=T<TextBox>("Invite"); var box=T<PasswordBox>("RemotePassword"); string target=input.Text,previous=box.Password;
            try
            {
                string value=await Ui.WithClipboardRetry(Ui.ReadClipboard);
                if(closing || input.Text!=target || box.Password!=previous) return;
                if(PasteInviteIntoPassword(value)) return;
                QuickPassword entered;
                if(value.Any(char.IsControl) && QuickPassword.TryParseEntered(value,out entered)) value=entered.Code;
                if(value.Length>box.MaxLength || value.Any(char.IsControl)) throw new FormatException("请复制单独的连接口令。");
                box.Password=value; box.Focus(); Feedback("已填入口令，点「连接」或按回车。");
            } catch(Exception error) { if(!closing) Feedback(Ui.Error(error)); }
        }
        private async void CopyLocal(string text,string message,Func<bool> current)
        {
            try
            {
                bool copied = await Ui.WithClipboardRetry(() => {
                    if (closing || !current()) return false;
                    writePrivateClipboard(text); return true;
                });
                if (copied && !closing) Feedback(message);
            }
            catch (Exception e) { if (!closing && current()) Feedback(Ui.Error(e)); }
        }
        private void BindFavoriteStar()
        {
            var button = T<Button>("ChooseFavorite");
            var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("ToolMenu"), PlacementTarget = button,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            button.ContextMenu = menu;
            menu.Opened += (s,e) => {
                menu.Items.Clear();
                var itemStyle = (Style)Application.Current.FindResource("ToolMenuItem");
                foreach (var device in devices.Items)
                {
                    var choice = new MenuItem { Header = device.Caption, Style = itemStyle };
                    choice.Click += (sender,args) => {
                        var input = T<TextBox>("Invite"); input.Text = device.Code; input.Focus(); input.CaretIndex = 0;
                    };
                    menu.Items.Add(choice);
                }
                if (devices.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "暂无常用设备", Style = itemStyle, IsEnabled = false });
                var manage = new MenuItem { Header = "打开设备列表", Style = itemStyle };
                manage.Click += (sender,args) => { T<RadioButton>("FavoritesTab").IsChecked = true; Page(4); }; menu.Items.Add(manage);
            };
            On("ChooseFavorite",() => {
                string input = T<TextBox>("Invite").Text.Trim();
                if (input.Length == 0) { menu.IsOpen = true; return; }
                var target = SavedDevice.Parse(input);
                if (target == null) { Feedback("请输入设备代码、地址或完整连接码后再收藏。"); return; }
                var saved = devices.Find(target);
                if (saved != null) { devices.Forget(saved); UpdateSaved(); Feedback("已移除收藏。"); return; }
                AddFavorite(target); Feedback("已加入「设备列表 → 我的收藏」。");
            });
        }
        private void AddFavorite(SavedDevice target)
        {
            var added = devices.Add(target);
            T<RadioButton>("FavoritesTab").IsChecked = true;
            var search = T<TextBox>("DeviceSearch");
            if (added.Caption.IndexOf(search.Text.Trim(),StringComparison.OrdinalIgnoreCase) < 0) search.Clear();
            UpdateSaved(added);
        }
        private void RefreshFavoriteStar()
        {
            string input = T<TextBox>("Invite").Text.Trim();
            var target = SavedDevice.Parse(input);
            bool marked = devices.Find(target) != null;
            var star = T<System.Windows.Shapes.Path>("FavoriteStar");
            star.Stroke = Ui.Brush(marked ? "AmberBrush" : "MutedBrush");
            star.Fill = marked ? star.Stroke : Brushes.Transparent;
            string action = input.Length == 0 ? "选择常用设备" : marked ? "移除收藏" : "收藏这台设备";
            var button = T<Button>("ChooseFavorite"); AutomationProperties.SetName(button,action);
            button.ToolTip = input.Length == 0 ? action : action + " · 右键选择常用设备";
        }
        private void HomeMode(SessionMode mode)
        {
            Page(0); SelectHomeMode(mode); T<TextBox>("Invite").Focus();
        }
        private void SelectHomeMode(SessionMode mode)
        {
            ResetMirror();
            string name = mode == SessionMode.Files ? "ModeFiles" : mode == SessionMode.Watch ? "ModeWatch" :
                mode == SessionMode.Collaborate ? "ModeCollab" : "ModeDesktop";
            T<RadioButton>(name).IsChecked = true;
        }
        private void ResetMirror() { mirrorNext = false; T<Button>("Connect").Content = "连接  →"; }
        private void UpdateModeHelp()
        {
            var mode = SelectedMode();
            string input = T<TextBox>("Invite").Text.Trim(), id;
            bool numeric = RustDeskClient.TryReadId(input,out id), supported = RustDeskClient.SupportsIdMode(mode);
            var help = T<TextBlock>("ModeHelp"); string message = "";
            if (numeric)
            {
                if(NativeRustDeskEngine.IsBundled)
                {
                    supported=mode==SessionMode.Desktop;
                    message=supported ? "已识别跨网数字码。请在直连桌面会话中验证。" :
                        "已识别跨网数字码。请选择远程控制。";
                }
                else message=supported ? "已识别跨网数字设备码。密码在 RustDesk 窗口中输入。" :
                    "已识别跨网数字设备码。请选择远程控制或文件传输。";
            }
            else if (mode == SessionMode.Files) message = "只打开对方授权的收发文件夹。";
            else if (mode == SessionMode.Watch) message = "仅接收画面，键鼠由对方操作。";
            else if (mode == SessionMode.Collaborate) message = "对方开启「允许多人加入」后，可与远程控制成员共用桌面。每台设备按获准权限使用。";
            else if (mode == SessionMode.Desktop) message = "对方开启「允许多人加入」后，可直接加入已有桌面会话。";
            IPEndPoint address;
            QuickPassword quick;
            if (!numeric && (Pairing.Address(input,out address) || QuickPassword.SplitInvite(input,out address,out quick) ||
                input.StartsWith("DD1-",StringComparison.OrdinalIgnoreCase))) message = "直连 · " + message;
            help.Text = message; help.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            T<WrapPanel>("RustConnectionActions").Visibility = numeric && supported ? Visibility.Visible : Visibility.Collapsed;
            T<Expander>("RustTroubleshoot").Visibility = numeric ? Visibility.Visible : Visibility.Collapsed;
            T<Button>("RustRetryRelay").IsEnabled = !launchingRust;
            var requestFiles = T<CheckBox>("TeamFileRequest");
            requestFiles.Visibility = T<CheckBox>("TeamClipRequest").Visibility = mode == SessionMode.Collaborate && !numeric ? Visibility.Visible : Visibility.Collapsed;
            var quality=T<ComboBox>("ConnectQuality");
            bool native=numeric && NativeRustDeskEngine.IsBundled;
            // The cross-network encoder uses quality levels, not the LAN pixel-size presets.
            System.Collections.IEnumerable choices=native ? (System.Collections.IEnumerable)Quality.NetworkNames : Quality.All;
            if(quality.ItemsSource!=choices)
            {
                int selection=quality.SelectedIndex;
                quality.ItemsSource=choices; quality.SelectedIndex=Math.Max(0,selection);
            }
            quality.IsEnabled=T<ComboBox>("ConnectFps").IsEnabled=numeric ? native && supported : Quality.AdjustableIn(mode);
        }
        private SessionMode SelectedMode()
        {
            if (T<RadioButton>("ModeFiles").IsChecked == true) return SessionMode.Files;
            if (T<RadioButton>("ModeWatch").IsChecked == true) return SessionMode.Watch;
            if (T<RadioButton>("ModeCollab").IsChecked == true) return SessionMode.Collaborate;
            return SessionMode.Desktop;
        }
        private bool AutomaticNetwork { get { return networkId.Length == 0 && networkAddress.Length == 0; } }

        private void BindNetworkPicker()
        {
            var button = T<Button>("ChooseNetwork");
            var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("NetworkMenu"), PlacementTarget = button,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            button.ContextMenu = menu;
            menu.Opened += (s,e) => Safe(() => {
                bool canChange = host == null && !loadingShare;
                if (canChange) SetNetworkChoices(readAdapters());
                var combo = T<ComboBox>("Adapters");
                var entries = combo.Items.Cast<Adapter>().ToList();
                var selected = combo.SelectedItem as Adapter;
                var suggested = entries.FirstOrDefault();
                menu.Items.Clear();
                menu.Items.Add(NetworkMenuItem(suggested == null ? "自动选择" : "自动选择 · " + suggested,
                    "auto",AutomaticNetwork,canChange,null));
                foreach (var adapter in entries)
                    menu.Items.Add(NetworkMenuItem(adapter.ToString(),adapter,!AutomaticNetwork && adapter == selected,canChange,adapter));
                if (!canChange)
                    menu.Items.Add(NetworkMenuItem("停止共享后可更换网络",null,false,false,null));
            });
            On("ChooseNetwork",() => menu.IsOpen = true);
        }

        private MenuItem NetworkMenuItem(string caption,object tag,bool selected,bool canChange,Adapter choice)
        {
            var item = new MenuItem { Header = (selected ? "✓  " : "    ") + caption, Tag = tag, IsChecked = selected, IsEnabled = canChange,
                Style = (Style)Application.Current.FindResource("ToolMenuItem"),
                Foreground = Ui.Brush(!canChange ? "MutedBrush" : selected ? "SilverBrush" : "TextBrush"),
                ToolTip = choice == null ? null : choice.AddressHint };
            if (canChange) item.Click += (s,e) => Safe(() => ApplyHostNetwork(choice));
            return item;
        }

        private void ApplyHostNetwork(Adapter choice)
        {
            if (host != null || loadingShare) return;
            var combo = T<ComboBox>("Adapters");
            if (choice != null && !combo.Items.Contains(choice)) return;
            networkId = choice == null ? "" : choice.Id ?? "";
            networkAddress = choice == null ? "" : choice.Address.ToString();
            if (choice == null) SetNetworkChoices(readAdapters());
            else
            {
                combo.SelectedItem = choice;
                CredentialsState();
            }
            SavePreferences();
            Feedback(choice == null ? "已设为自动选网。" : "已选择 " + choice.Name + " 用于接收直连。");
        }

        private void CredentialsState()
        {
            var link = host == null ? null : host.Invitation;
            bool sharing = link != null;
            var setting=CurrentPasswordSetting;
            bool manual=setting!=null && setting.UseCustom;
            bool visible = sharing && revealedInvitation == link && revealedQuick!=null && host.Quick(false)==revealedQuick;
            if (!visible) { revealedInvitation=null; revealedQuick=null; passwordTimer.Stop(); }
            var adapter = T<ComboBox>("Adapters").SelectedItem as Adapter;
            IPAddress local=sharing ? link.Address : adapter == null ? null : adapter.Address;
            T<TextBlock>("LocalAddress").Text = local == null ? "网络不可用" : local.ToString();
            string deviceCode = sharing && link.Port != Link.DefaultPort ? null : DeviceCode.Encode(local);
            T<TextBlock>("LocalDeviceCode").Text = deviceCode ?? "暂不可用";
            T<Button>("CopyDeviceCode").IsEnabled = deviceCode != null && !loadingShare;
            string network = AutomaticNetwork ? "自动选网" : adapter == null ? "重新选网" : adapter.Name;
            T<TextBlock>("LocalNetworkName").Text = network;
            string hint = adapter == null ? (AutomaticNetwork ? "未找到可用网络，请检查网线或 Wi-Fi。" : "上次指定的网卡当前不可用。可重新选择网卡，或点击「自动选择」。") : adapter.AddressHint;
            T<TextBlock>("NetworkHint").Text = hint;
            T<TextBlock>("NetworkHint").Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            T<Button>("ChooseNetwork").ToolTip = sharing || loadingShare ? "共享期间可查看当前网络，停止共享后可切换。" :
                hint.Length > 0 ? hint : "当前网络 · " + adapter.Name + "。点击切换接收连接的网络。";
            var modes=T<ComboBox>("PasswordMode");
            updatingPasswordMode=true;
            try { modes.SelectedIndex=manual ? 1 : 0; } finally { updatingPasswordMode=false; }
            modes.IsEnabled=!loadingShare;
            T<TextBlock>("PasswordMask").Text = manual ? "已设置" : sharing ? "••••  ••••" : "共享后可用";
            T<TextBlock>("PasswordMask").Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
            T<TextBlock>("PasswordValue").Text = visible ? revealedQuick.Code : "";
            T<Button>("CopyVisiblePassword").Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            var copy = T<Button>("CopyPassword");
            string copyLabel = manual ? "复制自定义口令" : "复制临时口令";
            copy.ToolTip = copyLabel; AutomationProperties.SetName(copy,copyLabel);
            copy.IsEnabled = !loadingShare && (manual || sharing);
            string action = visible ? "隐藏密码" : "显示密码";
            var eye = T<Button>("ShowPassword"); eye.Content=visible; eye.ToolTip = action; AutomationProperties.SetName(eye,action);
            T<Button>("Renew").IsEnabled = sharing && !manual;
            T<Button>("Renew").Visibility=manual ? Visibility.Collapsed : Visibility.Visible;
            eye.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
            T<Button>("SetPassword").Visibility=manual ? Visibility.Visible : Visibility.Collapsed;
            T<Button>("SetPassword").IsEnabled=!loadingShare;
            T<Button>("CopyQuick").Content=manual ? "复制连接地址" : "复制连接邀请";
            T<Button>("CopyQuick").ToolTip=manual ? "把地址发给对方，再由对方输入自定义口令" : "复制地址及 8 位临时口令，口令区分大小写";
            T<Button>("CopyQuick").IsEnabled=T<Button>("ShowQr").IsEnabled=sharing;
            eye.IsEnabled=sharing && !manual;
            T<Button>("CopyAddress").Visibility=manual ? Visibility.Collapsed : Visibility.Visible;
            T<Button>("CopyAddress").IsEnabled = local != null;
            T<TextBlock>("AliasCaption").Text = string.IsNullOrEmpty(localAlias) ? Environment.MachineName : localAlias;
        }
        private void HidePassword()
        {
            if (revealedInvitation == null) return;
            revealedInvitation = null; revealedQuick=null; passwordTimer.Stop(); CredentialsState();
        }
        private void SavePreferences()
        {
            var display = T<ComboBox>("Displays").SelectedItem as Display;
            Vault.Write(Path.Combine(userDirectory,"preferences-v3.bin"),Packet.Make(w => {
                w.Write((byte)3); w.Write(localAlias); w.Write(networkAddress); w.Write(display == null ? "" : display.Device);
                w.Write((byte)T<ComboBox>("ConnectQuality").SelectedIndex);
                foreach (string flag in PreferenceFlags) w.Write(T<CheckBox>(flag).IsChecked == true);
                w.Write(networkId);
            }));
            SaveHostAudioPreferences();
        }
        private void SetNetworkChoices(List<Adapter> choices)
        {
            var combo = T<ComboBox>("Adapters"); var selected = Adapter.Preferred(choices,networkId,networkAddress);
            restoringNetwork = true;
            try { combo.ItemsSource = choices; combo.SelectedItem = selected; }
            finally { restoringNetwork = false; }
            if (networkAddress.Length > 0 && selected != null) { networkId = selected.Id ?? ""; networkAddress = selected.Address.ToString(); }
            CredentialsState();
        }
        private void SaveVideoPreferences()
        {
            int profile = T<ComboBox>("ConnectQuality").SelectedIndex;
            var rate = T<ComboBox>("ConnectFps").SelectedItem;
            if (profile >= 0 && rate is int)
                Vault.Write(Path.Combine(userDirectory,"video.bin"),new byte[] { 1,(byte)Quality.Valid(profile),(byte)Quality.ValidFrameRate((int)rate) });
        }
        private void ReadVideoPreferences()
        {
            byte[] settings = Vault.Read(Path.Combine(userDirectory,"video.bin"));
            if (settings == null) return;
            Packet.Check(settings.Length == 3 && settings[0] == 1);
            int profile = Quality.Valid(settings[1]), fps = Quality.ValidFrameRate(settings[2]);
            T<ComboBox>("ConnectQuality").SelectedIndex = profile; T<ComboBox>("ConnectFps").SelectedItem = fps;
        }
        private void ReadPreferences()
        {
            var data = Vault.Read(Path.Combine(userDirectory,"preferences-v3.bin")) ?? Vault.Read(Path.Combine(userDirectory,"preferences-v2.bin")) ?? Vault.Read(Path.Combine(userDirectory,"preferences.bin"));
            if (data == null) return;
            using (var r = Packet.Reader(data))
            {
                int version = r.ReadByte(); Packet.Check(version>=1 && version<=3);
                string alias = r.ReadString(), address = r.ReadString(), monitor = r.ReadString();
                int quality = Quality.Valid(r.ReadByte()); var flags = PreferenceFlags.Select(f => r.ReadBoolean()).ToArray();
                string id = version >= 2 ? r.ReadString() : "";
                Packet.Check(alias.Length <= 48 && address.Length <= 15 && id.Length <= 512 && r.BaseStream.Position == data.Length);
                localAlias = alias; networkId = id; networkAddress = address;
                SetNetworkChoices(T<ComboBox>("Adapters").Items.Cast<Adapter>().ToList());
                var screens = T<ComboBox>("Displays"); var display = screens.Items.Cast<Display>().FirstOrDefault(d => d.Device == monitor);
                if (display != null) screens.SelectedItem = display;
                T<ComboBox>("ConnectQuality").SelectedIndex = quality;
                bool newDefaults=version<3 && flags[0] && !flags[1] && !flags[2] && !flags[7];
                if(newDefaults) flags[1]=flags[2]=true;
                for (int i=0;i<flags.Length;i++) T<CheckBox>(PreferenceFlags[i]).IsChecked = flags[i];
                if(version<3) SavePreferences();
                HostState();
                if(newDefaults) Feedback("剪贴板和文件收发已按新版默认开启，可在「高级设置」分别关闭。");
            }
        }
        private void Project(string mode)
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"DisplaySwitch.exe"),mode) { UseShellExecute = false });
            Feedback("已向 Windows 请求" + (mode == "/clone" ? "复制画面。" : "扩展桌面。"));
        }
        private async void LaunchRust(string id,SessionMode mode,bool relay = false)
        {
            if(NativeRustDeskEngine.IsBundled)
            {
                Safe(()=>OpenNativeRustViewer(id,mode,relay));
                return;
            }
            if (launchingRust || (id != null && pending != null)) return;
            launchingRust = true;
            T<Button>("RustOpen").IsEnabled = T<Button>("RustRetryRelay").IsEnabled = false;
            try
            {
                var start = await Task.Run(() => RustDeskClient.VerifiedStart(AppDomain.CurrentDomain.BaseDirectory,id,mode,relay));
                if (closing) return;
                // The optional settings window must not start a second receiver.
                if (id == null) start.Arguments="--no-server";
                using (var process = Process.Start(start))
                    if (process == null) throw new InvalidOperationException("无法打开 RustDesk。");
                Feedback(id == null ? "已打开跨网组件的高级设置。" :
                    (relay ? "已通过 RustDesk 发起中继连接。" : "已通过 RustDesk 发起跨网连接。") + "请在 RustDesk 窗口查看进度和验证密码。");
            }
            catch (Exception ex) { if (!closing) Feedback(Ui.Error(ex)); }
            finally
            {
                launchingRust = false;
                if (!closing)
                {
                    T<Button>("RustOpen").IsEnabled = true;
                    UpdateModeHelp();
                }
            }
        }
        private sealed class LocalFile
        {
            internal FileInfo Info;
            public string Caption { get { return Info.Name + "     ·     " + FileExchange.Size(Info.Length) + "     ·     " + Info.LastWriteTime.ToString("MM-dd HH:mm"); } }
        }
        private void UpdateLocalFiles()
        {
            var dir = new DirectoryInfo(ExchangeDirectory);
            var rows = dir.Exists ? dir.EnumerateFiles().Where(FileExchange.Listed).OrderByDescending(f => f.LastWriteTimeUtc).Take(200)
                .Select(f => new LocalFile { Info = f }).ToList() : new List<LocalFile>();
            var list = T<ListBox>("LocalFiles"); list.ItemsSource = rows; list.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            T<TextBlock>("FileStatus").Text = rows.Count == 0 ? "收发文件夹为空。添加的文件可供已获文件权限的设备下载。" : "最近的 " + rows.Count + " 个文件";
        }
        private System.Threading.CancellationTokenSource importWork;
        private TransferNotice importNotice;
        private void AddLocalFiles()
        {
            var pick = new OpenFileDialog { Title = "添加到本机收发文件夹", Multiselect = true, CheckFileExists = true };
            if (pick.ShowDialog(Window) == true) ImportLocalFiles(pick.FileNames);
        }
        internal async void ImportLocalFiles(string[] files)
        {
            if (closing || importWork != null) return;
            var add = T<Button>("ImportFile"); add.IsEnabled = false;
            if(importNotice!=null) importNotice.Dismiss();
            var work = importWork = new System.Threading.CancellationTokenSource();
            var notice = importNotice = new TransferNotice(Window,TransferKind.Import,()=>{
                if (work == importWork) work.Cancel();
            });
            try
            {
                int count=await Task.Run(()=>LocalFileImport.Copy(files,ExchangeDirectory,work.Token,
                    p=>Post(()=>{ if(work==importWork && !work.IsCancellationRequested) notice.Update(p); })));
                if (!closing)
                {
                    notice.Complete(); UpdateLocalFiles();
                    Feedback(count==0 ? "所选文件已在收发文件夹中。" : "文件已加入收发文件夹。");
                }
            }
            catch (Exception ex)
            {
                if (!closing)
                {
                    string message=work.IsCancellationRequested ? "已取消添加，已完成的文件会保留。" : Ui.Error(ex);
                    notice.Stopped(work.IsCancellationRequested,message); Feedback(message);
                    try { UpdateLocalFiles(); } catch(IOException) { } catch(UnauthorizedAccessException) { }
                }
            }
            finally { importWork=null; work.Dispose(); if (!closing) add.IsEnabled = true; }
        }
        private void OpenFilesOnly(ViewerConnection connection,Link link)
        {
            var files = new ExchangeWindow(link,connection.Ticket) { Owner = Window }; fileWindows.Add(files);
            connection.FileAccessStopped = () => Post(() => { if (files.IsVisible) files.Interrupt(SessionFilePermission.StopMessage); Feedback(SessionFilePermission.StopMessage); });
            files.Closed += (s,e) => { fileWindows.Remove(files); connection.Dispose(); };
            files.Show();
            Task.Run(() => {
                try { connection.Receive(bytes => { throw new InvalidDataException("文件模式不接收屏幕画面。"); }); }
                catch (Exception) { }
                finally { Post(() => { if (files.IsVisible) { files.Interrupt("文件专用连接已结束。"); Feedback("文件专用连接已结束。"); } }); }
            });
        }
        private bool CanAddTile(IPEndPoint target)
        {
            if (!wall.ContainsKey(target)) return true; Feedback("这台电脑已经在屏幕墙中。"); return false;
        }
        private void ChooseWallTarget()
        {
            var panel = new StackPanel(); var dialog = WorkbenchDialogs.Sheet(Window,"添加观看设备",panel);
            panel.Children.Add(WorkbenchDialogs.Label("选择收藏的直连设备，或输入连接码 / 设备地址。"));
            var saved = new ComboBox { DisplayMemberPath = "Caption", ItemsSource = devices.Items.Where(d => !RustDeskClient.ValidId(d.Code)).ToArray() };
            if (saved.Items.Count > 0) panel.Children.Add(saved);
            var target = new TextBox { MaxLength = 180, Margin = new Thickness(0,8,0,4) }; panel.Children.Add(target);
            var pass = new PasswordBox { MaxLength = 128, Padding = new Thickness(7), Visibility = Visibility.Collapsed };
            var passLabel = WorkbenchDialogs.Label("被控端连接密码"); passLabel.Visibility = Visibility.Collapsed;
            panel.Children.Add(passLabel); panel.Children.Add(pass);
            saved.SelectionChanged += (s,e) => { var item = saved.SelectedItem as SavedDevice; if (item != null) target.Text = item.Code; };
            target.TextChanged += (s,e) => { IPEndPoint address; pass.Clear(); pass.Visibility = passLabel.Visibility = Pairing.Address(target.Text,out address) ? Visibility.Visible : Visibility.Collapsed; };
            if (saved.Items.Count > 0) saved.SelectedIndex = 0;
            var ok = Ui.Button("只读连接"); ok.IsDefault = true; ok.HorizontalAlignment = HorizontalAlignment.Right; panel.Children.Add(ok);
            ok.Click += (s,e) => { if (target.Text.Trim().Length > 0) dialog.DialogResult = true; };
            if (dialog.ShowDialog() != true) return;
            T<TextBox>("Invite").Text = target.Text; T<PasswordBox>("RemotePassword").Password = pass.Password; ConnectTarget(target.Text,SessionMode.Wall);
        }
        private void AddTile(ViewerConnection session,Link link)
        {
            var endpoint = new IPEndPoint(link.Address,link.Port);
            var group = T<WrapPanel>("WallTiles"); var tile = new Border { Width = 265, Padding = new Thickness(8), Margin = new Thickness(0,0,10,10),
                Background = Ui.Brush("PanelBrush"), BorderBrush = Ui.Brush("LineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
            var panel = new StackPanel(); tile.Child = panel;
            var screen = new Image { Height = 140, Stretch = Stretch.Uniform }; panel.Children.Add(screen);
            var line = new DockPanel { Margin = new Thickness(0,6,0,0) }; panel.Children.Add(line);
            var end = Ui.Button("断开"); DockPanel.SetDock(end,Dock.Right); line.Children.Add(end);
            line.Children.Add(new TextBlock { Text = session.HostName, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = endpoint.ToString() });
            var presenter = new FramePresenter();
            group.Children.Add(tile); wall.Add(endpoint,session); T<TextBlock>("WallEmpty").Visibility = Visibility.Collapsed;
            end.Click += (s,e) => session.Dispose();
            Task.Run(() => {
                try { session.Receive(data => Window.Dispatcher.Invoke(new Action(() => { if (!closing) { presenter.Apply(data,session.EnhancedFrames); screen.Source = presenter.Bitmap; } }))); }
                catch (Exception) { }
                finally { Post(() => { wall.Remove(endpoint); group.Children.Remove(tile); T<TextBlock>("WallEmpty").Visibility = wall.Count == 0 ? Visibility.Visible : Visibility.Collapsed; }); }
            });
        }
        private void CloseWorkbench()
        {
            passwordTimer.Stop();
            if(importNotice!=null) importNotice.Dismiss();
            if(importWork!=null) importWork.Cancel();
            if (pairingSocket != null) pairingSocket.Close();
            foreach (var item in wall.Values) item.Dispose();
            foreach (var files in fileWindows.ToArray()) files.Close();
        }
    }
}
