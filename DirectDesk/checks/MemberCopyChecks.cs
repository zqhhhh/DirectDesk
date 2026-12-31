using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class MemberCopyInput : IRemoteInput
        {
            internal int Copies,Clicks,Released,Pastes;
            public bool Pointer(PointerAction a,ushort x,ushort y,int wheel)
            { if(a==PointerAction.LeftUp) Interlocked.Increment(ref Clicks); return true; }
            public void Key(byte k,bool d,bool ex)
            {
                if(d && k==0x43) Interlocked.Increment(ref Copies);
                if(d && k==0x56) Interlocked.Increment(ref Pastes);
                if(!d && k==0xa2) Interlocked.Increment(ref Released);
            }
            public void Text(string s) { }
            public void Release() { }
        }
        private static void CopyChord(ViewerConnection connection,int id,byte key=0x43)
        {
            connection.Queue(Kind.Key,new byte[]{0xa2,1,0});
            if(id>0) connection.Queue(Kind.ClipboardCopyIntent,BitConverter.GetBytes(id));
            connection.Queue(Kind.Key,new byte[]{key,1,0});
            connection.Queue(Kind.Key,new byte[]{key,0,0});
            connection.Queue(Kind.Key,new byte[]{0xa2,0,0});
        }
        private static void MemberClipboardWindowCheck(string root)
        {
            // Only write to a dedicated, noninteractive window station. Each controller's
            // simulated local clipboard stays separate from that station's real Win32 clipboard.
            DisplayFocusWindow.RequirePrivateStation();
            string dir=Path.Combine(root,"private-member-copy"); var shell=new Window();
            var source=TestSource(); var input=new MemberCopyInput(); source[0].Input=()=>input;
            var prior=SynchronizationContext.Current;
            try
            {
                ShowForCheck(shell);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(shell.Dispatcher));
                var router=new RemoteTextCopy(files=>shell.Dispatcher.Invoke(new Func<CopiedContent>(()=>
                    DesktopClipboardListener.ReadSelection(Clipboard.GetDataObject(),files))),DesktopClipboardListener.GetClipboardSequenceNumber);
                var exchange=new ExchangeOptions { AllowCollaboration=true, CopiedText=router, DesktopUnlocked=()=>true,
                    ReadClipboard=()=>{throw new Exception("unexpected global read");},WriteClipboard=text=>{throw new Exception("unexpected global write");} };
                using(var listener=DesktopClipboardListener.Attach(shell,router))
                using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,source,true,exchange,true,new TrustedDevices(dir),AllowOnce))
                using(var a=new ViewerConnection(Path.Combine(dir,"a")))
                using(var b=new ViewerConnection(Path.Combine(dir,"b")))
                {
                    Require(listener!=null,"cannot attach private clipboard listener");
                    a.OpenMode(host.Invitation,0,SessionMode.Desktop);
                    b.OpenMode(host.Invitation,0,SessionMode.Collaborate);
                    uint seqA=0,seqB=0; string textA=null,textB=null;
                    var va=new ViewerWindow(a,host.Invitation,0,()=>{},new LocalTextCopy(()=>seqA,text=>{textA=text;seqA++;}));
                    var vb=new ViewerWindow(b,host.Invitation,0,()=>{},new LocalTextCopy(()=>seqB,text=>{textB=text;seqB++;}));
                    try
                    {
                        ShowForCheck(va); ShowForCheck(vb);
                        PumpUntil(()=>a.AutomaticCopy && b.AutomaticCopy && a.Frames>0 && b.Frames>0 && a.ClipboardScope==1 && b.ClipboardScope==1,
                            "two viewer windows were not ready for copying");
                        var actions=(ContextMenu)typeof(ViewerWindow).GetField("actions",System.Reflection.BindingFlags.Instance|
                            System.Reflection.BindingFlags.NonPublic).GetValue(va);
                        actions.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
                        var selected=(MenuItem)actions.Items[0];
                        Require(selected.IsEnabled && selected.Visibility==Visibility.Visible &&
                            ((MenuItem)actions.Items[1]).Visibility==Visibility.Visible && ((MenuItem)actions.Items[1]).Header.ToString().Contains("Ctrl+V") &&
                            ((MenuItem)actions.Items[2]).Visibility==Visibility.Collapsed && ((MenuItem)actions.Items[3]).Visibility==Visibility.Collapsed,
                            "multi-controller session offered a global clipboard action");
                        selected.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        PumpUntil(()=>Volatile.Read(ref input.Released)==1,"session menu did not inject Ctrl+C");
                        vb.ForwardPointer(PointerAction.LeftDown,200,200,0); vb.ForwardPointer(PointerAction.LeftUp,200,200,0);
                        PumpUntil(()=>Volatile.Read(ref input.Clicks)==1,"second controller click never arrived");
                        Clipboard.SetText("来自甲的网页内容");
                        PumpUntil(()=>textA!=null || textB!=null,"clipboard listener did not deliver A");
                        Require(textA=="来自甲的网页内容" && textB==null && seqA==1,"Windows pasted A's content into another viewer");
                        SendFixtureCopy(vb);
                        PumpUntil(()=>Volatile.Read(ref input.Released)==2,"B's physical keyboard copy never arrived");
                        Clipboard.SetText("来自乙的文档内容");
                        PumpUntil(()=>textB=="来自乙的文档内容","Windows did not deliver B's own text");
                        Require(seqA==1 && seqB==1,"Windows clipboard was broadcast");
                        SendFixtureCopy(va);
                        PumpUntil(()=>Volatile.Read(ref input.Released)==3,"private format test did not start");
                        var privateItem=new DataObject(); privateItem.SetText("fixture-private"); Ui.MarkPrivate(privateItem);
                        Clipboard.SetDataObject(privateItem,true);
                        var notice=(TextBlock)typeof(ViewerWindow).GetField("notice",System.Reflection.BindingFlags.Instance|
                            System.Reflection.BindingFlags.NonPublic).GetValue(va);
                        PumpUntil(()=>notice.Text.Contains("不可共享"),"private clipboard was not declined");
                        Require(seqA==1 && seqB==1,"private data escaped");
                    }
                    finally { va.Close(); vb.Close(); }
                }
            }
            finally { shell.Close(); SynchronizationContext.SetSynchronizationContext(prior); }
        }
        private static void MemberCopyCheck(string root)
        {
            string dir=Path.Combine(root,"member-copy");
            var source=TestSource(); var input=new MemberCopyInput(); source[0].Input=()=>input;
            int sequence=7,reads=0,writes=0,notices=0;
            string current="older",resultA=null,resultB=null;
            string pathA=Path.Combine(dir,"A.psd"),pathB=Path.Combine(dir,"B.mp4");
            string dest=Directory.CreateDirectory(Path.Combine(dir,"downloads")).FullName;
            byte[] dataA=Random(8193),dataB=Random(4097);
            File.WriteAllBytes(pathA,dataA); File.WriteAllBytes(pathB,dataB);
            ClipboardFileOffer fileA=null,fileB=null;
            var copy=new RemoteTextCopy(files=>{
                string value=Volatile.Read(ref current);
                return value==pathA || value==pathB ? (files ? new CopiedContent { Files=new[]{value} } : null) : CopiedContent.FromText(value);
            },()=> (uint)Volatile.Read(ref sequence));
            Action<string> change=value=>{
                Volatile.Write(ref current,value); Interlocked.Increment(ref sequence); copy.Changed(Environment.TickCount);
            };
            var exchange=new ExchangeOptions { AllowCollaboration=true, Directory=Path.Combine(dir,"inbox"), ReadClipboard=()=>{ Interlocked.Increment(ref reads); return current; },
                WriteClipboard=s=>{ Interlocked.Increment(ref writes); change(s); }, CopiedText=copy, DesktopUnlocked=()=>true };
            using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,source,true,exchange,true,new TrustedDevices(dir),AllowOnce))
            using(var a=new ViewerConnection(Path.Combine(dir,"a")))
            using(var b=new ViewerConnection(Path.Combine(dir,"b")))
            {
                a.CopiedTextReceived=(id,s)=>Volatile.Write(ref resultA,id+" "+s);
                b.CopiedTextReceived=(id,s)=>Volatile.Write(ref resultB,id+" "+s);
                a.CopiedFilesReceived=offer=>Volatile.Write(ref fileA,offer);
                b.CopiedFilesReceived=offer=>Volatile.Write(ref fileB,offer);
                b.Notice=s=>Interlocked.Increment(ref notices);
                a.OpenMode(host.Invitation,0,SessionMode.Desktop);
                b.OpenMode(host.Invitation,0,SessionMode.Collaborate);
                using(var first=new Receiver(a))
                using(var second=new Receiver(b))
                {
                    Until(()=>a.AutomaticCopy && b.AutomaticCopy && first.Width>0 && second.Width>0 &&
                        a.ClipboardFilesReady && b.ClipboardFilesReady && a.ClipboardScope==1 && b.ClipboardScope==1,"member clipboard negotiation");
                    CopyChord(a,1);
                    Until(()=>Volatile.Read(ref input.Released)==1,"first member key release");
                    b.Queue(Kind.ClipboardCopyIntent,BitConverter.GetBytes(1));
                    b.SendPointer(PointerAction.LeftDown,500,500,0);
                    b.Queue(Kind.ClipboardCopyIntent,BitConverter.GetBytes(2));
                    b.SendPointer(PointerAction.LeftUp,500,500,0);
                    Until(()=>Volatile.Read(ref input.Clicks)==1,"second member ordinary click");
                    change("A");
                    Until(()=>Volatile.Read(ref resultA)!=null || Volatile.Read(ref resultB)!=null,"first copy dropped");
                    Require(resultA=="1 A" && resultB==null,"A's delayed clipboard change was delivered to B's click");

                    CopyChord(b,3);
                    Until(()=>Volatile.Read(ref input.Released)==2,"second chord");
                    change("B");
                    Until(()=>Volatile.Read(ref resultB)=="3 B","B did not get B's copy");
                    Require(resultA=="1 A","B's copy replaced A's result");
                    CopyChord(a,2); Until(()=>Volatile.Read(ref input.Released)==3,"retry A");
                    int prior=Volatile.Read(ref notices);
                    CopyChord(b,4); Until(()=>Volatile.Read(ref input.Released)==4,"competing chord did not release");
                    Require(input.Copies==3,"competing copy reached the shared OS clipboard");
                    Until(()=>Volatile.Read(ref notices)>prior,"missing busy feedback");
                    change("again");
                    Until(()=>Volatile.Read(ref resultA)=="2 again","competing chord stole the first copy");
                    Require(resultB=="3 B","B received A's retry");
                    prior=Volatile.Read(ref notices);
                    b.Queue(Kind.ClipGet,new byte[0]); b.Queue(Kind.ClipPut,Encoding.UTF8.GetBytes("other"));
                    Until(()=>Volatile.Read(ref notices)>=prior+2 || Volatile.Read(ref writes)!=0,"missing shared clipboard notices");
                    Require(reads==0 && writes==0,"multi-user manual clipboard crossed device boundaries");
                    CopyChord(b,0,0x56);
                    Until(()=>Volatile.Read(ref input.Released)==5,"B paste key release");
                    Require(input.Pastes==0,"B pasted A's most recent clipboard into a remote application");
                    CopyChord(a,0,0x56);
                    Until(()=>Volatile.Read(ref input.Released)==6,"A paste key release");
                    Require(input.Pastes==1,"A could not use A's own remote clipboard");
                    CopyChord(a,7); Until(()=>Volatile.Read(ref input.Released)==7,"A file copy");
                    change(pathA); Until(()=>Volatile.Read(ref fileA)!=null,"A file offer");
                    Require(fileB==null && fileA.RequestId==7 && fileA.Files[0].Name=="A.psd","A file broadcast or wrong selection");
                    // Identical request IDs on different TLS sessions must still be isolated.
                    CopyChord(b,7); Until(()=>Volatile.Read(ref input.Released)==8,"B file copy");
                    change(pathB); Until(()=>Volatile.Read(ref fileB)!=null,"B file offer");
                    Require(fileB.RequestId==7 && fileB.Files[0].Name=="B.mp4" && fileA.Files[0].Name=="A.psd","crossed file offer");
                    using(var client=new FileClient(host.Invitation,b.Ticket))
                        Reject(()=>client.DownloadClipboardFile(fileA,0,dest,null,CancellationToken.None));
                    using(var client=new FileClient(host.Invitation,a.Ticket))
                        Reject(()=>client.DownloadClipboardFile(fileB,0,dest,null,CancellationToken.None));
                    Require(Directory.GetFiles(dest).Length==0,"rejected cross-download created files");
                    using(var client=new FileClient(host.Invitation,a.Ticket))
                        Require(System.Linq.Enumerable.SequenceEqual(dataA,File.ReadAllBytes(client.DownloadClipboardFile(fileA,0,dest,null,CancellationToken.None))),
                            "B overwrote A's pending PSD paste");
                    using(var client=new FileClient(host.Invitation,b.Ticket))
                        Require(System.Linq.Enumerable.SequenceEqual(dataB,File.ReadAllBytes(client.DownloadClipboardFile(fileB,0,dest,null,CancellationToken.None))),
                            "B's pending MP4 changed");
                    using(var watcher=new ViewerConnection(Path.Combine(dir,"watcher")))
                    {
                        watcher.OpenMode(host.Invitation,0,SessionMode.Watch);
                        using(var watch=new Receiver(watcher))
                        {
                            Until(()=>watch.Width>0,"read-only observer");
                            b.Dispose();
                            Until(()=>a.ClipboardScope==0 && host.OnlineMembers().Length==2,"watch-only member suppressed single-controller exchange");
                            a.Queue(Kind.ClipPut,Encoding.UTF8.GetBytes("solo"));
                            a.Queue(Kind.ClipGet,new byte[0]);
                            Until(()=>Volatile.Read(ref writes)==1 && Volatile.Read(ref reads)==1,"last controller did not regain manual clipboard exchange");
                        }
                    }
                }
            }
        }
    }
}
