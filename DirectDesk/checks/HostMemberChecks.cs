using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void HostMemberCheck(string root)
        {
            string dir=Path.Combine(root,"online-members"), shared=Path.Combine(dir,"exchange");
            Directory.CreateDirectory(shared);
            var main=new MainController(Path.Combine(dir,"host-ui"));
            var window=main.Window;
            var list=(ListBox)window.FindName("HostMemberList");
            var stopFiles=(Button)window.FindName("StopMemberFiles");
            var remove=(Button)window.FindName("DisconnectMember");
            var count=(TextBlock)window.FindName("MemberCount");
            ((RadioButton)window.FindName("ModeCollab")).IsChecked=true;
            var requestFiles=(CheckBox)window.FindName("TeamFileRequest");
            Require(requestFiles.Visibility==Visibility.Visible && requestFiles.IsChecked==true &&
                ((CheckBox)window.FindName("TeamClipRequest")).IsChecked==true,"collaboration exchanges not enabled by default");
            requestFiles.IsChecked=false; ((RadioButton)window.FindName("ModeDesktop")).IsChecked=true;
            Require(requestFiles.Visibility==Visibility.Collapsed,"collaboration control visible in desktop mode");
            ((RadioButton)window.FindName("ModeCollab")).IsChecked=true;
            Require(requestFiles.IsChecked==false,"explicit collaboration opt-out was lost");
            var source=TestSource()[0]; var keys=new ProbeInput(); source.Input=()=>keys;
            var options=new ExchangeOptions { Directory=shared,AllowCollaboration=true };
            var trusted=new TrustedDevices(dir);
            string firstDir=Path.Combine(dir,"peer-0");
            TrustedDevice firstDevice; DeviceProof.Create(firstDir,Random(32),Random(32),out firstDevice);
            trusted.Remember(firstDevice,ShareAccess.Collaborate | ShareAccess.Control);
            var clients=new ViewerConnection[5]; var receivers=new Receiver[5];
            int filePrompts=0;
            using (var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,new[] {source},true,options,true,trusted,request=>{
                if (request.Permissions.Contains("收发文件")) Interlocked.Increment(ref filePrompts);
                request.Reply(request.Device.Id==firstDevice.Id ? AccessDecision.TrustDevice : AccessDecision.AllowOnce);
            }))
            {
                main.AttachHost(host); ShowForCheck(window);
                try
                {
                    var link=host.Invitation;
                    Require(count.Text.Contains("在线 0 人") && !remove.IsEnabled && !stopFiles.IsEnabled,"empty roster actions");
                    for (int i=0;i<4;i++)
                    {
                        clients[i]=new ViewerConnection(Path.Combine(dir,"peer-"+i));
                        clients[i].OpenVideo(link,0,SessionMode.Collaborate,30,i<2);
                        receivers[i]=new Receiver(clients[i]);
                    }
                    PumpUntil(()=>list.Items.Count==4 && clients.Take(4).All(c=>c.Participants!=null && c.Participants.Length==4) &&
                        receivers.Take(4).All(r=>r.Width==127),"four active collaborating views");
                    Require(count.Text=="在线 4 人  ·  可操作 4 人" && filePrompts==2 && !clients[2].CanFiles && !clients[3].CanFiles,
                        "host count or explicit permissions, including previously trusted member");
                    using(var fifth=new ViewerConnection(Path.Combine(dir,"peer-4")))
                    {
                        bool busy=false; try { fifth.OpenMode(link,0,SessionMode.Collaborate); }
                        catch(Exception ex) { busy=ex.GetBaseException().Message.Contains("最多四人"); }
                        Require(busy,"a fifth simultaneous controller was admitted");
                    }
                    var first=(HostMember)list.Items[0]; var second=(HostMember)list.Items[1];
                    Require(first.SessionId!=second.SessionId && first.Name==second.Name && first.Endpoint!=second.Endpoint,"similar devices are ambiguous");
                    list.SelectedIndex=2; Require(remove.IsEnabled && !stopFiles.IsEnabled,"non-file collaborator can be managed incorrectly");
                    list.SelectedIndex=0; Require(stopFiles.IsEnabled,"file control missing for authorized user");
                    string sending=Path.Combine(dir,"paused.bin"); File.WriteAllBytes(sending,new byte[128*1024]);
                    using(var paused=new ManualResetEventSlim(false)) using(var release=new ManualResetEventSlim(false))
                    {
                        options.Activity=s=>{ if(s.StartsWith("正在接收 paused.bin") && s.Contains(" / ")) { paused.Set(); release.Wait(8000); } };
                        var upload=Task.Run(()=> { try { using(var file=new FileClient(link,clients[0].Ticket)) file.Upload(sending,null); return true; } catch { return false; } });
                        try
                        {
                            PumpUntil(()=>paused.IsSet && list.SelectedItem!=null && ((HostMember)list.SelectedItem).FileStatus.Contains("paused.bin"),"member-specific upload indicator");
                            Click(window,"StopMemberFiles");
                        }
                        finally { release.Set(); options.Activity=null; }
                        Require(upload.Wait(4000) && !upload.Result,"stopped upload completed");
                        PumpUntil(()=>!clients[0].CanFiles && !stopFiles.IsEnabled && Directory.GetFiles(shared,"*.part").Length==0,"remaining upload access or partial file");
                        Require(list.Items.Count==4 && !File.Exists(Path.Combine(shared,"paused.bin")),"stopping files closed a desktop or committed an incomplete file");
                        Reject(()=>{ using(var stale=new FileClient(link,clients[0].Ticket)) stale.List(); });
                    }
                    for(int i=0;i<4;i++) clients[i].Queue(Kind.Key,new byte[]{(byte)(65+i),1,0});
                    Until(()=>Volatile.Read(ref keys.Calls)==4,"a participant lost input after file cancellation");
                    using(var file=new FileClient(link,clients[1].Ticket)) file.Upload(sending,null);
                    Require(File.ReadAllBytes(Path.Combine(shared,"paused.bin")).Length==128*1024,"other participant file ticket stopped");
                    string large=Path.Combine(shared,"out.bin"), local=Path.Combine(dir,"download.bin");
                    using(var stream=File.Create(large)) stream.SetLength(8*1024*1024);
                    using(var paused=new ManualResetEventSlim(false)) using(var release=new ManualResetEventSlim(false))
                    {
                        options.Activity=s=>{ if(s.StartsWith("正在发送 out.bin") && s.Contains(" / ")) { paused.Set(); release.Wait(8000); } };
                        var download=Task.Run(()=>{ try { using(var file=new FileClient(link,clients[1].Ticket)) file.Download("out.bin",local,null); return true; } catch { return false; } });
                        try
                        {
                            PumpUntil(()=>paused.IsSet && list.Items.Cast<HostMember>().Any(m=>m.SessionId==second.SessionId && m.FileStatus.Contains("out.bin")),"member-specific download indicator");
                            list.SelectedItem=list.Items.Cast<HostMember>().Single(m=>m.SessionId==second.SessionId);
                            Click(window,"DisconnectMember");
                        }
                        finally { release.Set(); options.Activity=null; }
                        Require(download.Wait(4000) && !download.Result && !File.Exists(local) && Directory.GetFiles(dir,"*.part").Length==0,"disconnected download was retained");
                    }
                    PumpUntil(()=>list.Items.Count==3 && clients[0].Participants.Length==3,"member disconnect changed the wrong sessions");
                    Require(list.SelectedItem==null && !remove.IsEnabled,"disconnect unexpectedly selected the next participant");
                    clients[4]=new ViewerConnection(Path.Combine(dir,"peer-4")); clients[4].OpenMode(link,0,SessionMode.Collaborate); receivers[4]=new Receiver(clients[4]);
                    PumpUntil(()=>list.Items.Count==4 && receivers[4].Width==127,"vacant seat not available");
                    Require(!host.DisconnectMember(second.SessionId) && !host.StopMemberFiles(second.SessionId),"stale selection acted on another session");
                    Require(trusted.Find(firstDevice).Covers(ShareAccess.Collaborate|ShareAccess.Control|ShareAccess.Files),"session action removed stored trust");
                    for(int i=0;i<5;i++) if(receivers[i]!=null) { receivers[i].Dispose(); receivers[i]=null; }
                    PumpUntil(()=>list.Items.Count==0,"last user left but still counted");
                    using(var only=new ViewerConnection(Path.Combine(dir,"files-only")))
                    {
                        only.OpenMode(link,0,SessionMode.Files);
                        using(var read=new Receiver(only))
                        {
                            PumpUntil(()=>list.Items.Count==1 && count.Text=="在线 1 人  ·  可操作 0 人","file transfer incorrectly counted as desktop control");
                            list.SelectedIndex=0; Click(window,"StopMemberFiles"); PumpUntil(()=>!only.CanFiles,"file-only host stop not delivered");
                        }
                    }
                    PumpUntil(()=>list.Items.Count==0,"file-only member did not leave");
                    using(var watch=new ViewerConnection(Path.Combine(dir,"watch-only")))
                    {
                        watch.OpenMode(link,0,SessionMode.Watch);
                        PumpUntil(()=>list.Items.Count==1,"watch-only member not visible");
                        list.SelectedIndex=0; Require(!stopFiles.IsEnabled && count.Text.Contains("可操作 0 人"),"read-only viewer was counted as a controller");
                    }
                }
                finally
                {
                    for(int i=0;i<5;i++) { if(receivers[i]!=null) receivers[i].Dispose(); else if(clients[i]!=null) clients[i].Dispose(); }
                    Click(window,"Share"); window.Close();
                }
            }
        }
        private static void PreviewHostMembers(MainController main)
        {
            var window=main.Window;
            var rights=ShareAccess.Control | ShareAccess.Collaborate;
            var members=new[] {
                new HostMember(Guid.NewGuid(),"DESIGN-07","192.0.2.42 · A03B 915F",SessionMode.Collaborate,rights|ShareAccess.Files,false,new[] {"正在接收 分镜预览.mp4"}),
                new HostMember(Guid.NewGuid(),"STUDIO-12","192.0.2.63 · C2D4 78E0",SessionMode.Collaborate,rights,false,new string[0])
            };
            ((TextBlock)window.FindName("ShareTitle")).Text="STUDIO-PC   ·   已连接 2 人";
            ((TextBlock)window.FindName("LocalState")).Text="远端已连接 · 2 人";
            ((TextBlock)window.FindName("PasswordMask")).Text="••••  ••••";
            var share=(Button)window.FindName("Share");
            share.Content="停止共享"; share.Background=Ui.Brush("RaisedBrush"); share.Foreground=Ui.Brush("DangerBrush");
            share.BorderBrush=Ui.Brush("LineBrush"); ((Border)window.FindName("SharingCard")).BorderBrush=Ui.Brush("AmberBrush");
            ((System.Windows.Shapes.Ellipse)window.FindName("StatusDot")).Fill=Ui.Brush("AmberBrush");
            ((TextBlock)window.FindName("LocalNetworkName")).Text="以太网";
            foreach(string name in new[] {"Copy","CopyAddress","Renew","ShowQr","ShowPassword"}) ((Button)window.FindName(name)).IsEnabled=true;
            ((TextBox)window.FindName("Invite")).Clear();
            main.ShowHostMembers(members,true); ((ListBox)window.FindName("HostMemberList")).SelectedIndex=0;
        }
    }
}
