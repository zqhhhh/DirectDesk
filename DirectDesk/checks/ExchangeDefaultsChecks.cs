using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void ExchangePrefsCheck(string root)
        {
            for(int variant=0;variant<4;variant++)
            {
                string dir=Path.Combine(root,"exchange-prefs-"+variant);
                bool clip=variant==1,files=variant==2,rdp=variant==3;
                Vault.Write(Path.Combine(dir,"preferences-v2.bin"),Packet.Make(w=>{
                    w.Write((byte)2); w.Write(""); w.Write(""); w.Write(""); w.Write((byte)0);
                    foreach(bool flag in new[] {true,clip,files,true,false,false,false,rdp}) w.Write(flag);
                    w.Write("");
                }));
                var main=new MainController(dir).Window;
                var c=(CheckBox)main.FindName("AllowClipboard"); var f=(CheckBox)main.FindName("AllowFiles");
                Require(c.IsChecked==(clip || variant==0) && f.IsChecked==(files || variant==0),"saved exchange migration");
                c.IsChecked=f.IsChecked=false; Click(main,"SaveSettings"); main.Close();
                var restored=new MainController(dir).Window;
                Require(((CheckBox)restored.FindName("AllowClipboard")).IsChecked==false && ((CheckBox)restored.FindName("AllowFiles")).IsChecked==false,"saved opt-out overridden");
                restored.Close();
            }
        }
        private static void TeamExchangeCheck(string root)
        {
            string dir=Path.Combine(root,"exchange-defaults");
            foreach(ShareAccess scope in new[] {ShareAccess.Files,ShareAccess.Clipboard,ShareAccess.Files|ShareAccess.Clipboard,ShareAccess.View})
            {
                bool clip=(scope & ShareAccess.Clipboard)!=0,files=(scope & ShareAccess.Files)!=0; int reads=0,writes=0;
                string received=null,clipText="fixture";
                var opts=new ExchangeOptions { AllowCollaboration=true, Directory=files ? Path.Combine(dir,"files") : null };
                if(clip)
                {
                    opts.ReadClipboard=()=>{ Interlocked.Increment(ref reads); return clipText; };
                    opts.WriteClipboard=s=>{ clipText=s; Interlocked.Increment(ref writes); };
                }
                using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,TestSource(),true,opts,true,new TrustedDevices(dir),
                    r=>r.Reply(AccessDecision.AllowOnce)))
                using(var viewer=new ViewerConnection(Path.Combine(dir,"peer")))
                {
                    viewer.ClipboardReceived=s=>Volatile.Write(ref received,s);
                    viewer.OpenMode(host.Invitation,0,SessionMode.Collaborate);
                    using(var rx=new Receiver(viewer))
                    {
                        Until(()=>rx.Width>0,"collaboration screen");
                        Require(viewer.CanFiles==files && viewer.CanClipboard==clip && reads==0 && writes==0,"capability intersection or unsolicited clipboard read");
                        if(clip)
                        {
                            viewer.Queue(Kind.ClipPut,Encoding.UTF8.GetBytes("sample-text")); viewer.Queue(Kind.ClipGet,new byte[0]);
                            Until(()=>Volatile.Read(ref received)=="sample-text","manual clipboard exchange failed");
                            Require(reads==1 && writes==1,"unexpected clipboard access count");
                        }
                        using(var channel=new FileClient(host.Invitation,viewer.Ticket))
                        { if(files) Require(channel.List().Count==0,"shared fixture directory"); else Reject(()=>channel.List()); }
                    }
                }
            }
        }
        private static void OldCollaborationCheck(string root)
        {
            string dir=Path.Combine(root,"old-collaboration");
            // A frozen v4/v5 handshake fixture checks the released 1.5 contract. No screen or input is attached.
            foreach(string scenario in new[] {"files","files-closed","v4","denied"})
            using(var identity=Vault.GetIdentity(dir,false))
            {
                var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
                var link=identity.Invite(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port);
                int[] versions=scenario=="files" || scenario=="denied" ? new[] {10,9,8,7,6,5} : new[] {10,9,8,7,6,5,4};
                Exception fault=null; int proofs=0;
                var worker=new Thread(()=>{
                    try
                    {
                        foreach(int version in versions)
                        using(var socket=listener.AcceptTcpClient())
                        using(var tls=new SslStream(socket.GetStream(),false))
                        {
                            tls.AuthenticateAsServer(identity.Certificate,false,SslProtocols.Tls12,false);
                            var wire=new Wire(tls); var hello=wire.Read(64);
                            Require(hello.Type==Kind.Hello && hello.Data[0]==version,"old-host version fallback order");
                            if(version>=6 || (version==5 && scenario=="v4")) continue;
                            var challenge=Random(32); wire.Send(Kind.DeviceChallenge,challenge);
                            var signature=Transport.Expect(wire,Kind.DeviceSignature,512);
                            DeviceProof.Verify(link.Fingerprint,challenge,signature.Data); proofs++;
                            if(scenario=="denied") { wire.Error("被控端拒绝了连接，或未在 30 秒内确认。"); continue; }
                            if(version==5 && scenario=="files-closed") { wire.Error("被控端未开放文件收发。可取消「申请收发文件」再加入协作。"); continue; }
                            wire.Send(Kind.Welcome,Packet.Make(w=>{
                                w.Write(true); w.Write("Fixture"); w.Write(false); w.Write(version==5); w.Write(new byte[32]);
                                w.Write((byte)1); w.Write("Fixture"); w.Write(false); w.Write((byte)SessionMode.Collaborate); w.Write((byte)30);
                            }));
                        }
                    }
                    catch(Exception e) { fault=e; }
                    finally { listener.Stop(); }
                }) {IsBackground=true};
                worker.Start();
                try
                {
                    using(var viewer=new ViewerConnection(dir))
                    {
                        if(scenario=="denied") {
                            bool denied=false; try { viewer.OpenVideo(link,0,SessionMode.Collaborate,30); } catch(InvalidOperationException e) { denied=e.Message.Contains("拒绝"); }
                            Require(denied,"old-host denial was retried");
                        }
                        else { viewer.OpenVideo(link,0,SessionMode.Collaborate,30); Require(!viewer.CanClipboard && viewer.CanFiles==(scenario=="files"),"old-host grant changed"); }
                    }
                }
                finally { listener.Stop(); Require(worker.Join(5000),"legacy handshake did not finish"); }
                if(fault!=null) throw fault;
                Require(proofs==(scenario=="files-closed" ? 2 : 1),"unexpected extra authentication attempt");
            }
        }
    }
}
