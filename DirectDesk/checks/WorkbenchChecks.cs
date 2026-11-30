using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static Link Pair(Link link,string password)
        {
            using (var client = new TcpClient(AddressFamily.InterNetwork)) return Pairing.Resolve(new IPEndPoint(link.Address,link.Port),password,client);
        }
        private static void DeviceCodeCheck()
        {
            foreach (string text in new[] { "1.0.0.0","10.0.0.1","192.0.2.12","100.64.0.128","223.255.255.255" })
            {
                var address = IPAddress.Parse(text);
                string code = DeviceCode.Encode(address);
                IPEndPoint endpoint;
                Require(code.Length == 10 && code[0] == 'L' && code[4] == '-' &&
                    DeviceCode.TryParse(code,out endpoint) && endpoint.Address.Equals(address) &&
                    endpoint.Port == Link.DefaultPort,"short device code did not round trip");
                Require(Pairing.Address(code.Replace("-","").ToLowerInvariant(),out endpoint) &&
                    endpoint.Address.Equals(address),"typed device code did not use the LAN address route");
                string wide = new string(code.Select(c => (char)(c+0xFEE0)).ToArray());
                Require(Pairing.Address(wide,out endpoint) && endpoint.Address.Equals(address),"full-width input was not recognized");
                var favorite = SavedDevice.Parse(code);
                Require(favorite != null && favorite.Code == text && favorite.Endpoint.Equals(endpoint) && favorite.NeedsPassword,
                    "code and raw address did not resolve to the same password-protected favorite");
                var invitation = new Link(address,Link.DefaultPort,new byte[32],new byte[32]);
                Require(SavedDevice.Parse(invitation.Encode()).Invitation != null,"full invitation lost its verified route");
                QuickPassword quick;
                Require(QuickPassword.SplitInvite(code+" / AaBcd234",out endpoint,out quick) &&
                    endpoint.Address.Equals(address) && quick.Code == "AaBcd234","short code with password did not use the pairing route");
                for (int index = 1; index < code.Length; index++)
                {
                    if (code[index] == '-') continue;
                    string typo = code.Substring(0,index)+(code[index] == '0' ? '1' : '0')+code.Substring(index+1);
                    Require(!DeviceCode.TryParse(typo,out endpoint) && !Pairing.Address(typo,out endpoint),
                        "one mistyped symbol silently routed to a different address");
                }
            }
            Require(DeviceCode.Encode(IPAddress.Any) == null && DeviceCode.Encode(IPAddress.IPv6Loopback) == null &&
                DeviceCode.Encode(IPAddress.Parse("224.1.2.3")) == null,"unsupported address received a device code");
        }
        private static void AddressPairingCheck(string folder)
        {
            string dir = Path.Combine(folder,"pairing");
            IPEndPoint endpoint;
            Require(Pairing.Address("192.0.2.12",out endpoint) && endpoint.Port == Link.DefaultPort &&
                Pairing.Address("127.0.0.1:5000",out endpoint) && endpoint.Port == 5000,"address and explicit port");
            foreach (string bad in new[] { "127.1","192.0.2.1:0","127.00.0.1","300.0.0.1","123456789" })
                Require(!Pairing.Address(bad,out endpoint),"invalid address accepted");
            string password; int prompts = 0;
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),true,new ExchangeOptions(),true,new TrustedDevices(dir),
                r => { Interlocked.Increment(ref prompts); r.Reply(AccessDecision.AllowOnce); }))
            {
                var link = host.Invitation; password = Pairing.Password(link);
                Reject(() => Pair(link,new string(password[0] == 'B' ? 'A' : 'B',20)));
                var paired = Pair(link,password.ToLowerInvariant());
                Require(paired.Encode() == link.Encode() && prompts == 0 && host.Peer == null,"pairing granted desktop or failed to pin");
                using (var c = new ViewerConnection(dir)) c.Open(paired,0);
                Until(() => host.Peer == null,"pairing viewer remained connected");
                host.RenewTemporary();
                Reject(() => Pair(link,password));
                Reject(() => { using (var c = new ViewerConnection(dir)) c.Open(paired,0); });
                var rotated = Pair(link,Pairing.Password(host.Invitation));
                Require(!Link.Matches(rotated.Token,link.Token) && Link.Matches(rotated.Fingerprint,link.Fingerprint) && prompts == 1,"rotation and consent");
            }
            string id = RustDeskClient.Normalize("　１２３\t４５６\u00a0７\u202f８９ ");
            Require(id == "123456789" && RustDeskClient.ValidId(id) &&
                SavedDevice.Parse("１２３ ４５６ ７８９").Code == id,"localized numeric device ID is not canonical in favorites");
            Require(!RustDeskClient.ValidId(RustDeskClient.Normalize("123\r\n456")) &&
                !RustDeskClient.ValidId(RustDeskClient.Normalize("192.0.2.12:5000")),"non-ID input reached the RustDesk route");
            Require(RustDeskClient.Arguments(id,SessionMode.Files) == "--file-transfer 123456789 --no-server" &&
                RustDeskClient.Arguments(id,SessionMode.Desktop) == "--connect 123456789 --no-server","upstream routing");
            Require(RustDeskClient.Arguments(id,SessionMode.Desktop,true) == "--connect 123456789 --no-server --relay" &&
                RustDeskClient.Arguments(id,SessionMode.Files,true) == "--file-transfer 123456789 --no-server --relay","relay retry changed the ID or action");
            Reject(() => RustDeskClient.Arguments(id,SessionMode.Watch,true));
            Reject(() => RustDeskClient.Arguments(id,SessionMode.Collaborate));
            Reject(() => RustDeskClient.Arguments(null,SessionMode.Desktop,true));
            Reject(() => RustDeskClient.Arguments("--arg",SessionMode.Desktop));
        }
        private static void ModeCheck(string folder)
        {
            string dir = Path.Combine(folder,"modes"), clientDir = Path.Combine(dir,"client");
            int captures = 0, inputs = 0, prompts = 0; string clip = "";
            var source = TestSource()[0]; var original = source.Frames; var input = new ProbeInput(); int limit = 0;
            source.Frames = q => { Interlocked.Increment(ref captures); Volatile.Write(ref limit,q.DefaultFps); return original(q); };
            source.Input = () => { Interlocked.Increment(ref inputs); return input; };
            var settings = new ExchangeOptions { Directory = Path.Combine(dir,"shared"), AllowCollaboration = true, ReadClipboard = () => clip, WriteClipboard = s => clip = s };
            var store = new TrustedDevices(dir); AccessDecision answer = AccessDecision.TrustDevice;
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,new[] { source },true,settings,true,store,
                r => { Interlocked.Increment(ref prompts); r.Reply(answer); }))
            {
                var link = host.Invitation; byte[] expired;
                using (var files = new ViewerConnection(clientDir))
                {
                    files.OpenMode(link,0,SessionMode.Files); expired = files.Ticket;
                    using (var rx = new Receiver(files))
                    {
                        Until(() => Interlocked.Read(ref files.Latency) >= 0,"file-only heartbeat");
                        Require(files.CanFiles && !files.CanControl && !files.CanClipboard && files.Monitors.Length == 0,"file rights");
                        string sample = Path.Combine(dir,"sample.txt"); File.WriteAllText(sample,"fixture");
                        using (var fc = new FileClient(link,expired)) fc.Upload(sample,null);
                        using (var fc = new FileClient(link,expired)) Require(fc.List().Single().Name == "sample.txt","file-only round trip");
                        Require(captures == 0 && inputs == 0 && files.Frames == 0,"file-only opened a screen or input");
                    }
                }
                Until(() => host.Peer == null,"file session retained");
                Reject(() => { using (var fc = new FileClient(link,expired)) fc.List(); });
                answer = AccessDecision.Deny;
                Reject(() => { using (var c = new ViewerConnection(clientDir)) c.OpenMode(link.Bookmark(),0,SessionMode.Watch); });
                Require(prompts == 2,"file trust inherited screen");
                answer = AccessDecision.AllowOnce;
                foreach (var mode in new[] { SessionMode.Watch, SessionMode.Wall })
                {
                    using (var view = new ViewerConnection(clientDir))
                    {
                        view.OpenMode(link,0,mode);
                        using (var rx = new Receiver(view))
                        {
                            Until(() => rx.Width > 0,"read-only screen");
                            view.Queue(Kind.ClipPut,new byte[] { 65 }); view.Queue(Kind.Key,new byte[] { 65,1,0 });
                            Reject(() => { using (var fc = new FileClient(link,view.Ticket)) fc.List(); });
                            Require(inputs == 0 && clip == "" && !view.CanControl && !view.CanFiles && !view.CanClipboard,"read-only access");
                            Require(mode != SessionMode.Wall || limit == 4,"screen wall preview pacing");
                        }
                    }
                    Until(() => host.Peer == null,"preview slot retained");
                }
                using (var a = new ViewerConnection(clientDir))
                using (var b = new ViewerConnection(Path.Combine(dir,"peer-b")))
                {
                    a.OpenMode(link,0,SessionMode.Collaborate); b.OpenVideo(link,0,SessionMode.Collaborate,30,ShareAccess.View);
                    using (var ar = new Receiver(a)) using (var br = new Receiver(b))
                    {
                        Until(() => ar.Width > 0 && br.Width > 0,"two simultaneous independent previews");
                        Until(() => a.Participants != null && a.Participants.Length == 2 && b.Participants != null && b.Participants.Length == 2,"collaborator roster");
                        a.Queue(Kind.Key,new byte[] { 65,1,0 }); b.Queue(Kind.Key,new byte[] { 66,1,0 });
                        Until(() => Volatile.Read(ref input.Calls) == 2,"independent collaborative inputs");
                        using(var c=new ViewerConnection(dir)) { c.Open(link,0); Require(c.CanControl,"regular remote control could not join the shared desktop"); }
                        Require(a.CanClipboard && a.CanFiles && !b.CanClipboard && !b.CanFiles,"collaboration defaults and explicit opt-out");
                    }
                }
            }
            using (var host = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,new[] { source },false,new ExchangeOptions(),true,store,AllowOnce))
            {
                foreach (var mode in new[] { SessionMode.Files,SessionMode.Collaborate })
                    Reject(() => { using (var c = new ViewerConnection(dir)) c.OpenMode(host.Invitation,0,mode); });
            }
            var device = store.List().Single(); store.Remember(device,ShareAccess.View);
            var combined = store.Find(device);
            Require(combined.Covers(ShareAccess.View) && combined.Covers(ShareAccess.Files | ShareAccess.FilesOnly) && !combined.Covers(ShareAccess.Control),"separately trusted actions retained");
        }
        private static void Click(Window window,string button)
        { ((Button)window.FindName(button)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        private static void SelectWall(Window window,Link target)
        {
            window.Dispatcher.BeginInvoke(new Action(() => {
                var dialog = Application.Current.Windows.OfType<Window>().First(w => w.Title == "添加观看设备");
                var panel = (StackPanel)dialog.Content;
                panel.Children.OfType<TextBox>().Single().Text = target.Encode();
                panel.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            Click(window,"WallAdd");
        }
        private static void WorkbenchWindowCheck(MainController controller,string root)
        {
            var main = controller.Window;
            var originalContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(main.Dispatcher));
            try { ExerciseWorkbench(controller,root); }
            finally { SynchronizationContext.SetSynchronizationContext(originalContext); }
        }
        private static void ExerciseWorkbench(MainController controller,string root)
        {
            var main = controller.Window;
            ShowForCheck(main);
            Console.WriteLine("CHECK  workbench window opened offscreen");
            string dir = Path.Combine(root,"window-host"), remoteFiles = Path.Combine(dir,"exchange");
            Directory.CreateDirectory(remoteFiles); File.WriteAllText(Path.Combine(remoteFiles,"fixture.txt"),"sample");
            var options = new ExchangeOptions { Directory = remoteFiles };
            using (var first = new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),false,options,true,new TrustedDevices(dir),AllowOnce))
            using (var second = new HostService(Vault.GetIdentity(Path.Combine(dir,"second"),false),IPAddress.Loopback,0,TestSource(),false,options,true,new TrustedDevices(dir),AllowOnce))
            {
                Test("inline password reveal, hide, page change and rotation",() => InlinePasswordCheck(controller,first));
                Test("offline favorites appear immediately, synchronize with the star and survive restarting",() => FavoriteStarCheck(main,root));
                Test("clipboard retry and readable busy state using an in-memory substitute",ClipboardRetryCheck);
                Click(main,"QuickFiles"); Click(main,"ConnectFiles");
                Require(((RadioButton)main.FindName("ModeFiles")).IsChecked == true,"file center did not select file-only mode");
                ((TextBox)main.FindName("Invite")).Text = first.Invitation.Address + ":" + first.Invitation.Port;
                Require(((StackPanel)main.FindName("PairInput")).Visibility == Visibility.Visible,"address pairing input hidden");
                ((PasswordBox)main.FindName("RemotePassword")).Password = Pairing.Password(first.Invitation);
                Click(main,"ChooseFavorite"); Click(main,"Connect");
                PumpUntil(() => Application.Current.Windows.OfType<ExchangeWindow>().Any(f => f.IsVisible),"file center did not open its own session");
                var exchange = Application.Current.Windows.OfType<ExchangeWindow>().Single(f => f.IsVisible);
                PumpUntil(() => FindControl<ListBox>(exchange).Items.Count == 1,"file-only WPF window did not list remote folder");
                Require(!Application.Current.Windows.OfType<ViewerWindow>().Any(w => w.IsVisible),"file-only opened viewer");
                exchange.Close(); PumpUntil(() => first.Peer == null,"closing file window retained its ticket");
                Console.WriteLine("CHECK  file-only window closed");
                Click(main,"NavDevices");
                Require(((ListBox)main.FindName("Saved")).Items.Count > 0,"favorite missing after successful connection");
                Require((string)((Button)main.FindName("ChooseFavorite")).GetValue(System.Windows.Automation.AutomationProperties.NameProperty) == "移除收藏","persisted native favorite state");
                ((TextBox)main.FindName("DeviceSearch")).Text = "unmatched-0313";
                Require(((ListBox)main.FindName("Saved")).Items.Count == 0,"device search"); ((TextBox)main.FindName("DeviceSearch")).Clear();
                Click(main,"NavWall"); var tiles = (WrapPanel)main.FindName("WallTiles");
                SelectWall(main,first.Invitation);
                PumpUntil(() => tiles.Children.Count == 1 && FindControl<Image>(tiles.Children[0]).Source != null,"first wall tile did not render");
                Console.WriteLine("CHECK  first wall tile rendered");
                SelectWall(main,second.Invitation);
                PumpUntil(() => tiles.Children.Count == 2 && FindControl<Image>(tiles.Children[1]).Source != null,"second wall tile did not render");
                FindControl<Button>(tiles.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => tiles.Children.Count == 1 && first.Peer == null,"disconnecting one wall tile");
                Require(second.Peer != null,"disconnect affected a different wall tile");
                FindControl<Button>(tiles.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => tiles.Children.Count == 0,"wall did not stop");
                Console.WriteLine("CHECK  wall tiles disconnected");
                Click(main,"NavShare"); ((CheckBox)main.FindName("RdpOnly")).IsChecked = true; Click(main,"SaveSettings");
                var prefs = new MainController(root); Require(((CheckBox)prefs.Window.FindName("RdpOnly")).IsChecked == true,"Windows login policy did not persist");
                Click(prefs.Window,"Share"); Require(((StackPanel)prefs.Window.FindName("PageLogin")).Visibility == Visibility.Visible &&
                    !((Button)prefs.Window.FindName("Copy")).IsEnabled,"Windows-only policy started custom sharing");
                prefs.Window.Close(); ((CheckBox)main.FindName("RdpOnly")).IsChecked = false; Click(main,"SaveSettings");
                Click(main,"NavLogin"); Click(main,"MirrorLan");
                Require(((RadioButton)main.FindName("ModeWatch")).IsChecked == true && ((Button)main.FindName("Connect")).Content.ToString() == "全屏镜像","mirror entry did not require a view-only session");
                Console.WriteLine("CHECK  preferences restored");
                byte[] png = WorkbenchDialogs.QrBytes(first.Invitation.Encode());
                Require(png.Length > 200 && png[0] == 137 && png[1] == 80,"QR PNG encoding");
                string folder = AppDomain.CurrentDomain.BaseDirectory;
                var launch = RustDeskClient.VerifiedStart(folder,"123456789",SessionMode.Files);
                Require(Path.GetFileName(launch.FileName) == RustDeskClient.FileName && launch.Arguments.StartsWith("--file-transfer "),"signed upstream integration");
                var receiver = RustDeskClient.ReceiverStart(folder);
                Require(receiver.FileName == launch.FileName && receiver.Arguments == "--server" && !receiver.UseShellExecute,
                    "background receiver did not use the verified portable executable and receiver-only mode");
                Reject(() => RustDeskClient.ReceiverStart(Path.Combine(root,"missing-receiver")));
            }
        }
    }
}
