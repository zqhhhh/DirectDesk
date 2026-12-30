using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void RecentConnectionsStoreCheck(string directory)
        {
            string folder = Path.Combine(directory,"recent-store"); var book = new RecentConnections(folder);
            var first = new Link(IPAddress.Parse("192.0.2.21"),Link.DefaultPort,Random(32),Random(32));
            book.Record(first,"Fixture A",SessionMode.Wall,false);
            Require(book.List().Count == 0,"screen-wall preview entered recent connections");
            book.Record(first,"Fixture A",SessionMode.Files,false);
            string file = Path.Combine(folder,"recent-connections.bin");
            byte[] decrypted = Vault.Read(file);
            Require(!File.ReadAllBytes(file).SequenceEqual(decrypted),"history was not protected by Windows");
            using (var r = Packet.Reader(decrypted))
            {
                Require(r.ReadByte() == 1 && r.ReadByte() == 1 && new IPAddress(r.ReadBytes(4)).Equals(first.Address) &&
                    r.ReadUInt16() == first.Port && Link.Matches(r.ReadBytes(32),first.Fingerprint) &&
                    r.ReadByte() == (byte)SessionMode.Files && !r.ReadBoolean() && r.ReadInt64() > 0 && r.ReadString() == "Fixture A" &&
                    r.BaseStream.Position == r.BaseStream.Length,"history contained fields beyond identity, endpoint, mode, grant hint and time");
            }
            var moved = new Link(IPAddress.Parse("192.0.2.45"),first.Port,first.Fingerprint,Random(32));
            book.Record(moved,"Renamed",SessionMode.Watch,true);
            var saved = new RecentConnections(folder).List().Single();
            Require(saved.Name == "Renamed" && saved.AddressText == "192.0.2.45" && saved.Mode == SessionMode.Watch && saved.WasPaired &&
                saved.Bookmark.Token.All(b => b == 0) && saved.SeenUtc.Kind == DateTimeKind.Utc,"updated history identity, mode or timestamp");
            var replacement = new Link(moved.Address,moved.Port,Random(32),Random(32));
            var secondPort = new Link(moved.Address,moved.Port+1,moved.Fingerprint,Random(32));
            Task.WaitAll(Task.Run(() => book.Record(replacement,"New identity",SessionMode.Desktop,false)),
                Task.Run(() => new RecentConnections(folder).Record(secondPort,"Other port",SessionMode.Collaborate,false)));
            Require(book.List().Count == 3,"history merged distinct ports or identities");
            book.Forget(saved);
            Require(book.List().Count == 2 && !book.List().Any(saved.SameDevice),"removed wrong recent device");
            for (int i=0;i<=RecentConnections.Limit;i++)
                book.Record(new Link(first.Address,5000+i,first.Fingerprint,Random(32)),"Entry "+i,SessionMode.Watch,false);
            var rows = book.List();
            Require(rows.Count == RecentConnections.Limit && rows[0].Bookmark.Port == 5000+RecentConnections.Limit &&
                rows.Last().Bookmark.Port == 5001,"history retention or order");
            book.RecordNumeric("１２３ ４５６ ７８９"); book.RecordNumeric("123456789");
            book.RecordNumeric("DD1-invalid"); book.RecordNumeric("123456789 password");
            rows=new RecentConnections(folder).List();
            Require(rows.Count==RecentConnections.Limit && rows[0].NumericId=="123456789" && rows[0].Bookmark==null &&
                rows[0].AddressText=="123456789" && rows[0].Mode==SessionMode.Desktop && !rows[0].WasPaired &&
                rows.Count(item=>item.NumericId!=null)==1 && rows.Last().Bookmark.Port==5002,"direct/numeric retention, deduplication, ID whitelist");
            string numeric=Path.Combine(folder,"recent-numeric.bin");
            Require(!File.ReadAllBytes(numeric).SequenceEqual(Vault.Read(numeric)),"numeric id stored outside protected storage");
            book.Forget(rows[0]); Require(book.List().Count==19 && book.List().All(row=>row.NumericId==null),"removing a numeric ID removed a direct bookmark");
            book.RecordNumeric("000123456");
            book.Clear(); Require(new RecentConnections(folder).List().Count == 0,"cleared history returned after restart");
            book.RecordNumeric("001122"); Require(book.List().Single().NumericId=="001122","numeric only history lost leading zeroes");
            book.Clear();
        }
        private static ContextMenu RecentPicker(MainController controller)
        {
            var main=controller.Window;
            var button=(Button)main.FindName("ChooseRecent");
            var menu=button.ContextMenu;
            Require(menu!=null && menu.PlacementTarget==main.FindName("Invite") && menu.Placement==System.Windows.Controls.Primitives.PlacementMode.Bottom,
                "recent picker placement");
            // Do not show a popup on the user's desktop during unattended regressions.
            typeof(MainController).GetMethod("FillRecentMenu",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)
                .Invoke(controller,new object[]{menu});
            return menu;
        }
        private static void PickRecentItem(ContextMenu menu,int index)
        {
            ((MenuItem)menu.Items[index]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        // Run inside the same private window station used for the Shell clipboard fixture.
        private static void RealRecentPopupCheck(string directory,string output)
        {
            var store=new RecentConnections(directory);
            store.Record(new Link(IPAddress.Parse("192.0.2.15"),Link.DefaultPort,Random(32),Random(32)),"设计工作站",SessionMode.Collaborate,false);
            store.RecordNumeric("123456789");
            store.Record(new Link(IPAddress.Parse("192.0.2.8"),Link.DefaultPort,Random(32),Random(32)),"家里的电脑",SessionMode.Desktop,true);
            var controller=new MainController(directory); var window=controller.Window;
            var input=(TextBox)window.FindName("Invite");
            var row=(Grid)((Grid)input.Parent).Parent;
            var menu=((Button)window.FindName("ChooseRecent")).ContextMenu;
            try
            {
                window.ShowInTaskbar=false; window.WindowStartupLocation=WindowStartupLocation.Manual;
                window.Left=20; window.Top=20; window.Height=680; window.Show();
                foreach(int width in new[]{960,720})
                {
                    window.Width=width; input.Clear(); input.BringIntoView(); window.UpdateLayout();
                    Click(window,"ChooseRecent");
                    PumpUntil(()=>menu.IsOpen && menu.ActualHeight>30,"recent popup did not open");
                    menu.UpdateLayout();
                    Require(menu.Items.Count==4 && Math.Abs(menu.ActualWidth-Math.Max(265,input.ActualWidth))<2 &&
                        ((MenuItem)menu.Items[0]).ActualHeight>34,"recent picker overlapped rows or used wrong width");
                    var visual=new DrawingVisual();
                    int w=(int)Math.Ceiling(row.ActualWidth)+40,h=(int)Math.Ceiling(row.ActualHeight+menu.ActualHeight)+76;
                    using(var g=visual.RenderOpen())
                    {
                        g.DrawRectangle(Ui.Brush("PanelBrush"),null,new Rect(0,0,w,h));
                        var title=(TextBlock)((StackPanel)row.Parent).Children[0];
                        g.DrawRectangle(new VisualBrush(title) { ViewboxUnits=BrushMappingMode.Absolute,Viewbox=new Rect(0,0,title.ActualWidth,title.ActualHeight) },null,new Rect(20,16,title.ActualWidth,title.ActualHeight));
                        g.DrawRectangle(new VisualBrush(row),null,new Rect(20,48,row.ActualWidth,row.ActualHeight));
                        g.DrawRectangle(new VisualBrush(menu),null,new Rect(20,51+row.ActualHeight,menu.ActualWidth,menu.ActualHeight));
                    }
                    int scale=width==960 ? 1 : 2;
                    var bitmap=new RenderTargetBitmap(w*scale,h*scale,96*scale,96*scale,PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    var png=new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                    using(var file=File.Create(Path.Combine(output,"recent-"+width+".png"))) png.Save(file);
                    var item=(MenuItem)menu.Items[0];
                    var invoke=typeof(MenuItem).GetMethod("OnCreateAutomationPeer",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(item,null);
                    invoke.GetType().GetInterface("System.Windows.Automation.Provider.IInvokeProvider").GetMethod("Invoke").Invoke(invoke,null);
                    try { PumpUntil(()=>!menu.IsOpen && input.Text=="192.0.2.8","real recent picker did not select and close"); }
                    catch { throw new Exception("real recent selection failed, menu open="+menu.IsOpen+" target="+input.Text+" status="+((TextBlock)window.FindName("Feedback")).Text); }
                    Require(((Button)window.FindName("Connect")).IsEnabled,"picker dialed without an explicit connect");
                }
            }
            finally { menu.IsOpen=false; window.Close(); }
        }
        private static void ShowRecentTab(Window main)
        {
            Click(main,"NavDevices"); ((RadioButton)main.FindName("RecentTab")).IsChecked = true;
        }
        private static void FinishRecentFileSession(Window main,HostService host)
        {
            Func<ExchangeWindow> find = () => Application.Current.Windows.OfType<ExchangeWindow>().FirstOrDefault(w => w.Owner == main && w.IsVisible);
            PumpUntil(() => find() != null,"history test file session did not open");
            find().Close(); PumpUntil(() => host.Peer == null,"history test file session did not close");
        }
        private static void RecentConnectionsWindowCheck(string directory)
        {
            string viewerDir = Path.Combine(directory,"recent-viewer"), hostDir = Path.Combine(directory,"recent-host");
            string secondDir = Path.Combine(directory,"recent-replacement");
            var controller = new MainController(viewerDir); var main = controller.Window;
            var originalContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
            var store = new RecentConnections(viewerDir);
            var list = (ListBox)main.FindName("RecentList"); var input = (TextBox)main.FindName("Invite");
            var password = (PasswordBox)main.FindName("RemotePassword"); var connect = (Button)main.FindName("Connect");
            var feedback = (TextBlock)main.FindName("Feedback");
            var remoteTrust = new TrustedDevices(hostDir);
            int attempts = 0, port = 0; AccessDecision response = AccessDecision.Deny;
            var options = new ExchangeOptions { Directory = Path.Combine(hostDir,"shared") };
            try
            {
                ShowForCheck(main);
                var picker=RecentPicker(controller);
                Require(picker.Items.Count==2 && !((MenuItem)picker.Items[0]).IsEnabled,"empty recent picker lacked placeholder");
                store.RecordNumeric("123 456 789");
                input.Text="192.0.2.1"; password.Password="fixture";
                picker=RecentPicker(controller); PickRecentItem(picker,0);
                Require(input.Text=="123456789" && password.Password.Length==0 && ((RadioButton)main.FindName("ModeDesktop")).IsChecked==true && connect.IsEnabled,
                    "numeric picker triggered connection or retained another device's password");
                store.Clear(); PickRecentItem(RecentPicker(controller),1);
                Require(((TextBlock)main.FindName("RecentEmpty")).IsVisible && !((Button)main.FindName("ClearRecent")).IsEnabled,"empty recent tab");
                new SavedDevices(viewerDir).Add(SavedDevice.Parse("123456789"));
                using (var host = new HostService(Vault.GetIdentity(hostDir,false),IPAddress.Loopback,0,TestSource(),false,options,true,remoteTrust,
                    r => { Interlocked.Increment(ref attempts); r.Reply(response); }))
                {
                    port = host.Invitation.Port; Click(main,"NavConnect"); ((RadioButton)main.FindName("ModeFiles")).IsChecked = true;
                    input.Text = host.Invitation.Encode(); Click(main,"Connect");
                    PumpUntil(() => connect.IsEnabled && attempts == 1,"denied history test attempt did not finish");
                    Require(store.List().Count == 0,"denied attempt was recorded");
                    response = AccessDecision.AllowOnce; Click(main,"Connect"); FinishRecentFileSession(main,host);
                    picker=RecentPicker(controller);
                    var header=((MenuItem)picker.Items[0]).Header as RecentConnection;
                    Require(header!=null && !header.AddressText.Contains("DD1-") && header.Mode==SessionMode.Files &&
                        ((MenuItem)picker.Items[0]).HeaderTemplate!=null,"missing recent row or a raw invitation appeared");
                    PickRecentItem(picker,0);
                    Require(input.Text==header.AddressText && password.Password.Length==0 && connect.IsEnabled && attempts==2,
                        "selecting a recent device dialed it automatically");
                    password.Password="stale"; PickRecentItem(RecentPicker(controller),0);
                    Require(password.Password.Length==0,"same address retained a stale password");
                    ShowRecentTab(main);
                    Require(list.IsVisible && list.Items.Count == 1 && !((RecentConnection)list.SelectedItem).WasPaired,"authorized session did not populate recent tab");
                    Click(main,"OpenRecent");
                    Require(((RadioButton)main.FindName("ModeFiles")).IsChecked == true && input.Text == new IPEndPoint(IPAddress.Loopback,port).ToString() &&
                        connect.IsEnabled && password.Password.Length == 0 && attempts == 2,"one-time history entry connected without a fresh password");
                    response = AccessDecision.TrustDevice; password.Password = Pairing.Password(host.Invitation);
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    Require(store.List().Single().WasPaired && attempts == 3,"granted trust not reflected after successful session");
                    host.RenewTemporary(); response = AccessDecision.Deny;
                    var last=store.List().Single().SeenUtc;
                    PickRecentItem(RecentPicker(controller),0);
                    Require(host.Peer==null && store.List().Single().SeenUtc==last && connect.IsEnabled,"trusted picker connected before confirmation");
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    Require(attempts==3,"trusted picker required a new approval");
                    ShowRecentTab(main); Click(main,"OpenRecent"); FinishRecentFileSession(main,host);
                    Require(attempts == 3,"trusted history used an expired token or asked for an unnecessary approval");
                    input.Text=""; input.Text=new IPEndPoint(IPAddress.Loopback,port).ToString();
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    Require(attempts==3,"trusted direct address required another password or local approval");
                    host.Revoke(remoteTrust.List().Single()); var prior = store.List().Single().SeenUtc;
                    ShowRecentTab(main); Click(main,"OpenRecent");
                    PumpUntil(() => connect.IsEnabled && feedback.Text.Contains("重新配对"),"revoked history did not provide the current-password route");
                    Require(store.List().Single().SeenUtc == prior && attempts == 3,"revoked bookmark opened a session or replaced history");
                    response = AccessDecision.AllowOnce; password.Password = Pairing.Password(host.Invitation);
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    Require(!store.List().Single().WasPaired && attempts == 4,"explicit pairing after revocation did not require fresh approval");
                }
                int replacementApprovals = 0;
                using (var replacement = new HostService(Vault.GetIdentity(secondDir,false),IPAddress.Loopback,port,TestSource(),false,options,true,
                    new TrustedDevices(secondDir),r => { Interlocked.Increment(ref replacementApprovals); r.Reply(AccessDecision.AllowOnce); }))
                {
                    ShowRecentTab(main); Click(main,"OpenRecent");
                    password.Password = Pairing.Password(replacement.Invitation); Click(main,"Connect");
                    PumpUntil(() => connect.IsEnabled && feedback.Text.Contains("指纹"),"reassigned address did not report changed device");
                    Require(replacementApprovals == 0 && store.List().Count == 1,"history followed a changed certificate");
                    input.Text = replacement.Invitation.Encode(); Click(main,"Connect"); FinishRecentFileSession(main,replacement);
                    ShowRecentTab(main); Require(list.Items.Count == 2 && replacementApprovals == 1,"new explicit invitation was not handled as another device");
                    Click(main,"ForgetRecent"); Require(list.Items.Count == 1 && store.List().Count == 1,"remove history did not refresh");
                    Click(main,"ClearRecent"); Require(((TextBlock)main.FindName("RecentEmpty")).IsVisible && store.List().Count == 0,"clear history did not refresh");
                    ((RadioButton)main.FindName("FavoritesTab")).IsChecked = true;
                    Require(((ListBox)main.FindName("Saved")).Items.Count == 1,"clearing history changed favorites");
                }
            }
            finally
            {
                main.Close();
                SynchronizationContext.SetSynchronizationContext(originalContext);
            }
        }
    }
}
