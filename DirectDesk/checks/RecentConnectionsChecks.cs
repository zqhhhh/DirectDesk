using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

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
            book.Clear(); Require(new RecentConnections(folder).List().Count == 0,"cleared history returned after restart");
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
                ShowForCheck(main); ShowRecentTab(main);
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
                    ShowRecentTab(main);
                    Require(list.IsVisible && list.Items.Count == 1 && !((RecentConnection)list.SelectedItem).WasPaired,"authorized session did not populate recent tab");
                    Click(main,"OpenRecent");
                    Require(((RadioButton)main.FindName("ModeFiles")).IsChecked == true && input.Text == new IPEndPoint(IPAddress.Loopback,port).ToString() &&
                        connect.IsEnabled && password.Password.Length == 0 && attempts == 2,"one-time history entry connected without a fresh password");
                    response = AccessDecision.TrustDevice; password.Password = Pairing.Password(host.Invitation);
                    Click(main,"Connect"); FinishRecentFileSession(main,host);
                    Require(store.List().Single().WasPaired && attempts == 3,"granted trust not reflected after successful session");
                    host.RenewTemporary(); response = AccessDecision.Deny; ShowRecentTab(main); Click(main,"OpenRecent"); FinishRecentFileSession(main,host);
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
