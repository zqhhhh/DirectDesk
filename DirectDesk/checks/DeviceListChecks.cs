using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void SavedEndpointCheck(string folder)
        {
            var first = new SavedDevices(folder); var other = new SavedDevices(folder);
            var raw = SavedDevice.Parse("192.0.2.19:43852"); first.Add(raw); other.Load();
            first.Rename(raw,"工作电脑");
            other.Add(SavedDevice.Parse("192.0.2.19:45000"));
            var confirmed = new Link(raw.Endpoint.Address,Link.DefaultPort,Random(32),Random(32));
            Require(first.UpdateConnected("WORK-PC",confirmed.Bookmark()),"confirmed address not upgraded");
            other.Load();
            Require(other.Items.Count == 2 && other.Items[0].Alias == "工作电脑" && other.Items[0].Code == confirmed.Bookmark().Encode(),"lost address, alias or independently added port");
            var changedIdentity = new Link(raw.Endpoint.Address,Link.DefaultPort,Random(32),Random(32));
            Require(!first.UpdateConnected("OTHER-PC",changedIdentity),"a reused IP overwrote another host's pinned favorite");
            var newAddress = SavedDevice.Parse("192.0.2.27");
            first.Add(newAddress);
            var moved = new Link(newAddress.Endpoint.Address,Link.DefaultPort,confirmed.Fingerprint,Random(32));
            Require(first.UpdateConnected("WORK-PC",moved.Bookmark()) && first.Items.Count == 2 && first.Items[0].Alias == "工作电脑","moving a pinned host left duplicate favorites or discarded its alias");
            other.Forget(other.Items[0]);
            Require(!first.UpdateConnected("WORK-PC",moved) && first.Items.Count == 1,"a late connection restored a removed favorite");
            var direct = SavedDevice.FromLink(changedIdentity);
            first.Add(direct); first.Add(SavedDevice.FromLink(new Link(changedIdentity.Address,changedIdentity.Port,changedIdentity.Fingerprint,Random(32))));
            Require(first.Items.Count == 2 && first.Find(direct).Code == direct.Code,"duplicate invitation or unsolicited credential replacement");
            using (var start = new ManualResetEventSlim(false))
            {
                var a = Task.Run(() => { start.Wait(); first.Add(SavedDevice.Parse("12345001")); });
                var b = Task.Run(() => { start.Wait(); other.Add(SavedDevice.Parse("12345002")); });
                start.Set(); Task.WaitAll(a,b);
            }
            first.Load();
            Require(first.Items.Count == 4 && first.Items.Any(d => d.Code == "12345001") && first.Items.Any(d => d.Code == "12345002"),"concurrent favorites lost an update");
        }
        private static void TrustDirectoryCheck(string directory,MainController controller,TrustedDevice device)
        {
            var main = controller.Window;
            var trust = new TrustedDevices(directory);
            TrustedDevice second; DeviceProof.Create(Path.Combine(directory,"another-controller"),Random(32),Random(32),out second);
            var rights = ShareAccess.Control | ShareAccess.Files;
            trust.Remember(device,rights); trust.Remember(new TrustedDevice(second.PublicKey,device.Name),ShareAccess.FilesOnly | ShareAccess.Files);
            int prompts = 0;
            using (var host = new HostService(Vault.GetIdentity(Path.Combine(directory,"trust-ui-host"),false),IPAddress.Loopback,0,
                TestSource(),false,new ExchangeOptions(),true,trust,r => { Interlocked.Increment(ref prompts); r.Reply(AccessDecision.Deny); }))
            using (var connection = new ViewerConnection(directory))
            {
                connection.OpenVideo(host.Invitation,0,SessionMode.Watch,30);
                Require(host.Peer != null && connection.Paired && prompts == 0,"pre-existing scoped grant failed");
                var boundHost = typeof(MainController).GetField("host",BindingFlags.Instance | BindingFlags.NonPublic);
                boundHost.SetValue(controller,host);
                try
                {
                    Click(main,"NavDevices"); ((RadioButton)main.FindName("TrustedTab")).IsChecked = true;
                    var list = (ListBox)main.FindName("TrustedList"); var details = (StackPanel)main.FindName("TrustDetails");
                    Require(list.IsVisible && list.Items.Count == 2,"trusted devices tab is empty");
                    list.SelectedItem = list.Items.Cast<TrustedDevice>().Single(d => d.Id == device.Id);
                    Require(details.IsVisible && ((TextBlock)main.FindName("TrustFingerprint")).Text.Replace(" ","") == device.Id &&
                        ((TextBlock)main.FindName("TrustPermissions")).Text == TrustedDevice.Describe(rights),"wrong device fingerprint or permissions");
                    Click(main,"RevokeTrust"); PumpUntil(() => host.Peer == null,"revoking from device list left an active session");
                    Require(list.Items.Count == 1 && trust.Find(device) == null && trust.Find(second) != null && !details.IsVisible,"revocation affected the wrong row");
                    Reject(() => { using (var retry = new ViewerConnection(directory)) retry.OpenVideo(host.Invitation,0,SessionMode.Watch,30); });
                    Require(prompts == 1,"revoked controller did not require a fresh approval");
                    Click(main,"NavShare"); Click(main,"ManageTrust");
                    Require(list.IsVisible && ((TrustedDevice)list.SelectedItem).Id == second.Id &&
                        ((TextBlock)main.FindName("TrustPermissions")).Text == TrustedDevice.Describe(ShareAccess.FilesOnly | ShareAccess.Files),"advanced link or file-only grant details");
                    Click(main,"RevokeTrust");
                    Require(trust.List().Count == 0 && list.Items.Count == 0 && ((TextBlock)main.FindName("TrustEmpty")).IsVisible,"trust empty state");
                }
                finally { boundHost.SetValue(controller,null); }
            }
        }
    }
}
