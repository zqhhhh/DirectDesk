using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static HostSource MonitorFixture(string label,int width,ProbeInput input)
        {
            return new HostSource { Name=label, Available=()=>true, Input=()=>input,
                Frames=q=>new FrameEncoder(new Size(width,81),q.Jpeg,dib=>Paint(dib,1)) };
        }

        private static void MonitorAuthorization(string root)
        {
            string hostDir=Path.Combine(root,"host"), watchDir=Path.Combine(root,"watch");
            var left=new ProbeInput(); var right=new ProbeInput();
            var sources=new[]{MonitorFixture("Left",139,left),MonitorFixture("Right",211,right)};
            var store=new TrustedDevices(hostDir);
            TrustedDevice known;
            DeviceProof.Create(watchDir,Random(32),Random(32),out known);
            store.Remember(known,ShareAccess.View);
            int requests=0; string lastScope=null; ShareAccess requested=ShareAccess.View;
            using(var host=new HostService(Vault.GetIdentity(hostDir,false),IPAddress.Loopback,0,sources,true,
                new ExchangeOptions { AllowCollaboration=true },true,store,request=>{
                    lastScope=request.Permissions; requested=request.Access;
                    request.Reply(Interlocked.Increment(ref requests)==1 ? AccessDecision.Deny : AccessDecision.AllowOnce);
                }))
            {
                using(var rejected=new ViewerConnection(watchDir)) Reject(()=>rejected.OpenMode(host.Invitation,0,SessionMode.Watch));
                Require(requests==1 && (requested&ShareAccess.OtherDisplays)!=0 && lastScope.Contains("其他已共享屏幕"),
                    "single-screen trust was silently extended to additional displays");
                using(var watch=new ViewerConnection(watchDir))
                using(var team=new ViewerConnection(Path.Combine(root,"team")))
                {
                    watch.OpenMode(host.Invitation,0,SessionMode.Watch);
                    team.OpenVideo(host.Invitation,0,SessionMode.Collaborate,30,ShareAccess.View);
                    foreach(var member in new[]{watch,team})
                    {
                        Require(member.Monitors.SequenceEqual(new[]{"Left","Right"}) && member.MonitorBounds.Length==0 &&
                            member.OverviewIndex<0,"fixture display labels or missing physical bounds were misrepresented");
                        Reject(()=>member.SelectMonitor(2));
                    }
                    Require(!watch.CanControl && !watch.CanFiles && !watch.CanClipboard && team.CanControl,"monitor access changed input or file privileges");
                    int watchId=-1,teamId=-1;
                    watch.MonitorChanged=i=>Volatile.Write(ref watchId,i);
                    team.MonitorChanged=i=>Volatile.Write(ref teamId,i);
                    using(var a=new Receiver(watch)) using(var b=new Receiver(team))
                    {
                        Until(()=>a.Width==139 && b.Width==139 && watchId==0 && teamId==0,"first synthetic display was missing");
                        watch.SelectMonitor(1);
                        Until(()=>a.Width==211 && watchId==1,"watch member could not switch to the granted second display");
                        Require(b.Width==139 && teamId==0,"one member switched another member's display");
                        watch.Queue(Kind.Text,Encoding.UTF8.GetBytes("ignored read-only input"));
                        watch.SelectMonitor(0);
                        Until(()=>a.Width==139 && watchId==0,"watch member could not return to the first display");
                        Require(left.Calls==0 && right.Calls==0,"watch member obtained input through a display switch");
                        team.SelectMonitor(1);
                        Until(()=>b.Width==211 && teamId==1,"collaborator did not receive the second display");
                        team.Queue(Kind.Text,Encoding.UTF8.GetBytes("second output"));
                        Until(()=>right.Typed=="second output","collaborator input went to the wrong display");
                        Require(left.Calls==0 && a.Width==139 && watchId==0,"collaborator changed the first display or the watcher's selection");
                    }
                }
                ReadV9MonitorWelcome(host.Invitation,Path.Combine(root,"old-viewer"),SessionMode.Watch,new[]{"Left"});
                ReadV9MonitorWelcome(host.Invitation,Path.Combine(root,"old-viewer"),SessionMode.Desktop,new[]{"Left","Right"});
            }
            using(var host=new HostService(Vault.GetIdentity(hostDir,false),IPAddress.Loopback,0,new[]{sources[1]},true,
                new ExchangeOptions(),true,store,AllowOnce))
            using(var viewer=new ViewerConnection(Path.Combine(root,"single")))
            {
                viewer.Open(host.Invitation,0);
                using(var rx=new Receiver(viewer))
                {
                    Until(()=>rx.Width==211,"the explicitly shared single display did not open");
                    Require(viewer.Monitors.SequenceEqual(new[]{"Right"}) && viewer.OverviewIndex<0 && viewer.MonitorBounds.Length==0,
                        "a host sharing only its second display announced another desktop");
                    Reject(()=>viewer.SelectMonitor(-1)); Reject(()=>viewer.SelectMonitor(1));
                    viewer.Queue(Kind.Text,Encoding.UTF8.GetBytes("single output"));
                    Until(()=>right.Typed=="single output","selection validation disrupted authorised control");
                    Require(left.Calls==0 && rx.Width==211,"an unshared display received output or input");
                }
            }
        }

        // Exact v9 payload from the previous release, including its audio ticket but no physical layout.
        private static void ReadV9MonitorWelcome(Link link,string identityDir,SessionMode mode,string[] names)
        {
            using(var socket=new TcpClient(AddressFamily.InterNetwork))
            using(var tls=Transport.Connect(socket,link))
            {
                var wire=new Wire(tls);
                wire.Send(Kind.Hello,Packet.Make(w=>{w.Write((byte)9); w.Write((byte)0); w.Write(link.Token);
                    w.Write((byte)mode); w.Write((byte)30); w.Write((byte)0);}));
                var challenge=Transport.Expect(wire,Kind.DeviceChallenge,256); TrustedDevice local;
                wire.Send(Kind.DeviceSignature,DeviceProof.Create(identityDir,link.Fingerprint,challenge.Data,out local));
                using(var r=Packet.Reader(Transport.Expect(wire,Kind.Welcome,2048).Data))
                {
                    Require(r.ReadBoolean()==(mode==SessionMode.Desktop) && r.ReadString().Length>0,"incorrect v9 display grant");
                    Require(!r.ReadBoolean() && !r.ReadBoolean() && r.ReadBytes(32).Length==32 && r.ReadByte()==names.Length,"v9 display count");
                    foreach(string name in names) Require(r.ReadString()==name,"v9 display name");
                    r.ReadBoolean();
                    Require(r.ReadByte()==(byte)mode && r.ReadByte()==30 && r.ReadByte()==0 && r.ReadBytes(32).Length==32 &&
                        r.BaseStream.Position==r.BaseStream.Length,"new monitor data leaked into the frozen v9 welcome");
                }
                var ready=Transport.Expect(wire,Kind.MonitorReady,1);
                var first=Transport.Expect(wire,Kind.Frame,Packet.FrameMax);
                var frame=new FramePresenter(); frame.Apply(first.Data,false);
                Require(ready.Data.SequenceEqual(new byte[]{0}) && frame.Bitmap.PixelWidth==139,"frozen v9 viewer could not decode the first synthetic frame");
            }
        }

        private static void SendFixtureMonitorFrame(Wire wire,int display,int sequence,int width)
        {
            wire.Send(Kind.MonitorReady,new[]{(byte)display});
            using(var encoder=new FrameEncoder(new Size(width,81),75,dib=>Paint(dib,2)))
                wire.Send(Kind.Frame,encoder.Next(sequence));
        }

        private static void HostPublishesMonitorBounds(string root)
        {
            var bounds=new[]{new Rectangle(-139,0,139,81),new Rectangle(0,-7,211,88)};
            var sources=new[]{MonitorFixture("Left",139,new ProbeInput()),MonitorFixture("Right",211,new ProbeInput())};
            int opened=0;
            for(int i=0;i<sources.Length;i++)
            {
                sources[i].Physical=new Display("synthetic-"+i,bounds[i],i==1,()=>true,()=>{
                    Interlocked.Increment(ref opened);
                    throw new InvalidOperationException("The network fixture only allows synthetic frames.");
                });
            }
            string hostDir=Path.Combine(root,"layout-host");
            using(var host=new HostService(Vault.GetIdentity(hostDir,false),IPAddress.Loopback,0,sources,false,
                new ExchangeOptions(),true,new TrustedDevices(hostDir),AllowOnce))
            using(var viewer=new ViewerConnection(Path.Combine(root,"layout-watch")))
            {
                viewer.OpenMode(host.Invitation,0,SessionMode.Watch);
                Require(viewer.Monitors.SequenceEqual(new[]{"Left","Right"}) && viewer.MonitorBounds.SequenceEqual(bounds) &&
                    viewer.OverviewIndex==2 && !viewer.CanControl,"host advertised the wrong physical displays, layout or view-only grant");
                using(var rx=new Receiver(viewer))
                {
                    Until(()=>rx.Width==139,"physical metadata changed the first synthetic screen");
                    viewer.SelectMonitor(1);
                    Until(()=>rx.Width==211,"physical metadata prevented the second synthetic screen from rendering");
                    Require(Volatile.Read(ref opened)==0,"a display source was opened while only synthetic screens were selected");
                }
            }
        }

        private static void LiveMonitorSharing(string root)
        {
            var left=MonitorFixture("Left",139,new ProbeInput());
            var right=MonitorFixture("Right",211,new ProbeInput());
            var one=new[]{left}; var both=new[]{left,right};
            int picture=0, multiRequests=0, holdNext=0;
            left.Frames=q=>new FrameEncoder(new Size(139,81),q.Jpeg,d=>Paint(d,Volatile.Read(ref picture)));
            string hostDir=Path.Combine(root,"live-host"), watchDir=Path.Combine(root,"live-watch");
            var options=new ExchangeOptions { AllowCollaboration=true,
                Directory=Directory.CreateDirectory(Path.Combine(root,"live-exchange")).FullName };
            var store=new TrustedDevices(hostDir);
            TrustedDevice watchIdentity; DeviceProof.Create(watchDir,Random(32),Random(32),out watchIdentity);
            ConnectionRequest pending=null;
            using(var host=new HostService(Vault.GetIdentity(hostDir,false),IPAddress.Loopback,0,one,true,options,true,store,request=>{
                if((request.Access&ShareAccess.OtherDisplays)!=0)
                {
                    Interlocked.Increment(ref multiRequests);
                    if(Interlocked.Exchange(ref holdNext,0)==1) { Volatile.Write(ref pending,request); return; }
                    request.Reply(AccessDecision.AllowOnce);
                }
                else request.Reply(request.Device.Id==watchIdentity.Id ? AccessDecision.TrustDevice : AccessDecision.AllowOnce);
            }))
            using(var single=new ViewerConnection(watchDir))
            using(var files=new ViewerConnection(Path.Combine(root,"live-files")))
            using(var wall=new ViewerConnection(Path.Combine(root,"live-wall")))
            {
                var invite=host.Invitation;
                single.OpenVideo(invite,0,SessionMode.Watch,30);
                files.OpenMode(invite,0,SessionMode.Files); wall.OpenMode(invite,0,SessionMode.Wall);
                using(var a=new Receiver(single)) using(var f=new Receiver(files)) using(var w=new Receiver(wall))
                {
                    Until(()=>a.Width==139 && w.Width==139 && host.OnlineMembers().Length==3,"initial single-screen, wall, and file sessions");
                    Require(host.SharedDisplayCount==1 && store.Find(watchIdentity).Covers(ShareAccess.View) &&
                        !store.Find(watchIdentity).Covers(ShareAccess.OtherDisplays),"single-screen trust fixture broadened unexpectedly");
                    host.SetSharedDisplays(both);
                    Require(host.SharedDisplayCount==2 && single.Monitors.SequenceEqual(new[]{"Left"}) &&
                        wall.Monitors.SequenceEqual(new[]{"Left"}) && files.Monitors.Length==0,"enabling extra screens widened a running session");
                    Reject(()=>single.SelectMonitor(1));
                    // The same trusted controller opens a new connection; the old session remains on screen one.
                    using(var extra=new ViewerConnection(watchDir))
                    {
                        extra.OpenMode(invite,0,SessionMode.Watch);
                        using(var e=new Receiver(extra))
                        {
                            Require(multiRequests==1 && extra.Monitors.SequenceEqual(new[]{"Left","Right"}),"additional screens did not require a fresh consent");
                            extra.SelectMonitor(1);
                            Until(()=>e.Width==211,"reconnected member did not receive screen two");
                            host.SetSharedDisplays(one);
                            Require(host.SharedDisplayCount==1 && host.OnlineMembers().Length==3,"revoked member stayed eligible after the toggle returned");
                            Until(()=>!e.Thread.IsAlive,
                                "closing extra screens left an active multi-screen member connected");
                        }
                    }
                    long singleFrames=Interlocked.Read(ref single.Frames), wallFrames=Interlocked.Read(ref wall.Frames);
                    Volatile.Write(ref picture,1);
                    Until(()=>Interlocked.Read(ref single.Frames)>singleFrames && Interlocked.Read(ref wall.Frames)>wallFrames,
                        "single-screen or wall stream was disconnected by the host toggle");
                    using(var channel=new FileClient(invite,files.Ticket)) Require(channel.List().Count==0,"file-only session lost its grant when closing displays");

                    host.SetSharedDisplays(both); Volatile.Write(ref holdNext,1);
                    string pendingDir=Path.Combine(root,"live-pending");
                    using(var applicant=new ViewerConnection(pendingDir))
                    {
                        var opening=Task.Run(()=>{
                            try { applicant.OpenMode(invite,0,SessionMode.Watch); return true; }
                            catch(InvalidOperationException) { return false; } catch(IOException) { return false; }
                        });
                        Until(()=>Volatile.Read(ref pending)!=null,"multi-screen request did not reach consent");
                        host.SetSharedDisplays(one); host.SetSharedDisplays(both);
                        pending.Reply(AccessDecision.AllowOnce);
                        Require(opening.Wait(7000) && !opening.Result && host.OnlineMembers().Length==3,
                            "stale consent survived closing and reopening the extra displays");
                    }
                    using(var retry=new ViewerConnection(pendingDir))
                    {
                        retry.OpenMode(invite,0,SessionMode.Watch);
                        using(var r=new Receiver(retry))
                        {
                            Require(multiRequests==3 && retry.Monitors.SequenceEqual(new[]{"Left","Right"}),"reopened display grant did not prompt again");
                            retry.SelectMonitor(1); Until(()=>r.Width==211,"fresh display grant did not restore access");
                        }
                    }
                }
            }
        }

        // Frozen server fixture for the welcome layout and monitor-selection exchange. Its only pixels are generated here.
        private static void MonitorWelcomeFixture(string root,int highest,Rectangle[] bounds,bool valid)
        {
            using(var id=Vault.GetIdentity(Path.Combine(root,"welcome-host"),false))
            {
                var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
                var link=id.Invite(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port);
                int count=bounds==null ? 2 : bounds.Length;
                bool overview=highest==10 && bounds!=null;
                int selected=overview ? count : 1;
                int width=overview ? Rectangle.Union(bounds[0],bounds[count-1]).Width : 211;
                Exception fault=null;
                var server=new Thread(()=>{
                    try
                    {
                        for(int version=10;version>=highest;version--)
                        using(var socket=listener.AcceptTcpClient())
                        using(var tls=new SslStream(socket.GetStream(),false))
                        {
                            socket.ReceiveTimeout=6000; socket.SendTimeout=6000;
                            tls.AuthenticateAsServer(id.Certificate,false,SslProtocols.Tls12,false);
                            var wire=new Wire(tls); var hello=Transport.Expect(wire,Kind.Hello,64);
                            Require(hello.Data.Length==37 && hello.Data[0]==version && hello.Data[34]==(byte)SessionMode.Desktop,
                                "unexpected monitor-version negotiation");
                            if(version>highest) continue;
                            var challenge=Random(32); wire.Send(Kind.DeviceChallenge,challenge);
                            DeviceProof.Verify(link.Fingerprint,challenge,Transport.Expect(wire,Kind.DeviceSignature,512).Data);
                            wire.Send(Kind.Welcome,Packet.Make(w=>{
                                w.Write(true); w.Write("Synthetic host"); w.Write(false); w.Write(false); w.Write(new byte[32]);
                                w.Write((byte)count); for(int i=0;i<count;i++) w.Write("Monitor "+(i+1));
                                w.Write(false); w.Write((byte)SessionMode.Desktop); w.Write((byte)30);
                                w.Write((byte)0); w.Write(Random(32));
                                if(version<10) return;
                                w.Write(bounds!=null);
                                if(bounds!=null) foreach(var rect in bounds)
                                { w.Write(rect.X); w.Write(rect.Y); w.Write(rect.Width); w.Write(rect.Height); }
                            }));
                            if(!valid) continue;
                            SendFixtureMonitorFrame(wire,0,1,139);
                            while(true)
                            {
                                var packet=wire.Read(256);
                                if(packet.Type==Kind.Monitor)
                                {
                                    Require(packet.Data.SequenceEqual(new[]{(byte)selected}),"incorrect wire index for chosen display");
                                    SendFixtureMonitorFrame(wire,selected,2,width);
                                }
                                if(packet.Type==Kind.Ack && BitConverter.ToInt32(packet.Data,0)==2) break;
                            }
                        }
                    }
                    catch(Exception error) { fault=error; }
                    finally { listener.Stop(); }
                }) { IsBackground=true };
                server.Start();
                try
                {
                    using(var viewer=new ViewerConnection(Path.Combine(root,"welcome-viewer")))
                    {
                        if(!valid)
                        {
                            bool rejected=false;
                            try { viewer.OpenVideo(link,0,SessionMode.Desktop,30); } catch(InvalidDataException) { rejected=true; }
                            Require(rejected,"inconsistent monitor rectangles were accepted");
                        }
                        else
                        {
                            viewer.OpenVideo(link,0,SessionMode.Desktop,30);
                            Require(viewer.Monitors.Length==count && viewer.OverviewIndex==(overview ? count : -1) &&
                                viewer.MonitorBounds.SequenceEqual(bounds??new Rectangle[0]),"legacy or signed desktop coordinates changed");
                            int active=-1; viewer.MonitorChanged=i=>Volatile.Write(ref active,i);
                            using(var rx=new Receiver(viewer))
                            {
                                Until(()=>rx.Width==139 && active==0,"frozen peer's first monitor did not render");
                                viewer.SelectMonitor(selected);
                                Until(()=>rx.Width==width && active==selected,"selected synthetic overview or second monitor did not render");
                                Require(server.Join(6000),"fixture did not receive the second frame acknowledgment");
                            }
                        }
                    }
                }
                finally { listener.Stop(); Require(server.Join(7000),"monitor welcome fixture did not stop"); }
                if(fault!=null) throw fault;
            }
        }

        private static void MonitorProtocolCheck(string directory)
        {
            string root=Path.Combine(directory,"monitor-tls");
            MonitorAuthorization(root);
            HostPublishesMonitorBounds(root);
            LiveMonitorSharing(root);
            MonitorWelcomeFixture(root,9,null,true);
            MonitorWelcomeFixture(root,10,new[]{new Rectangle(-139,0,139,81),new Rectangle(0,-7,211,88)},true);
            MonitorWelcomeFixture(root,10,new[]{new Rectangle(0,0,139,81),new Rectangle(100,0,211,81)},false);
            MonitorWelcomeFixture(root,10,new[]{new Rectangle(0,0,139,81),new Rectangle(139,0,0,81)},false);
            MonitorWelcomeFixture(root,10,new[]{new Rectangle(0,0,139,81),new Rectangle(70000,0,211,81)},false);
            MonitorWelcomeFixture(root,10,new[]{new Rectangle(0,0,139,81)},false);
        }
    }
}
