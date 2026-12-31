using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void SendFixtureCopy(ViewerWindow viewer)
        {
            viewer.ForwardKey(0xA2,true,false,ModifierKeys.Control,false);
            viewer.ForwardKey(0x43,true,false,ModifierKeys.Control,false);
            viewer.ForwardKey(0x43,false,false,ModifierKeys.Control,false);
            viewer.ForwardKey(0xA2,false,false,ModifierKeys.None,false);
        }
        // Only the isolated window-station fixture supplies the native Shell consumer.
        internal static void FileClipboardShellEndToEnd(string root,Action<string> paste)
        {
            var application=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
            try { Ui.InstallTheme(); FileClipboardWindowCheck(root,paste); }
            finally { application.Shutdown(); }
        }
        private static void FileClipboardWindowCheck(string root,Action<string> paste=null)
        {
            string home=Path.Combine(root,"clipboard-file-host"),profile=Path.Combine(root,"clipboard-file-viewer");
            string remote=Path.Combine(home,"fixture desktop"),local=Path.Combine(root,"local desktop"),inbox=Path.Combine(home,"shared");
            Directory.CreateDirectory(remote); Directory.CreateDirectory(local); Directory.CreateDirectory(profile);
            ClipboardMediaSamples(remote);
            File.WriteAllBytes(Path.Combine(remote,"001_批量传输.bin"),new byte[4*1024*1024]);
            File.WriteAllBytes(Path.Combine(remote,"002_空文件.txt"),new byte[0]);
            string[] selected=Directory.GetFiles(remote).OrderBy(f=>f,StringComparer.Ordinal).ToArray();
            var source=TestSource(); var input=new CopyFixtureInput(); source[0].Input=()=>input;
            var shell=new Window(); ShowForCheck(shell);
            var before=SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(shell.Dispatcher));
                var copied=new RemoteTextCopy(files=>shell.Dispatcher.Invoke(new Func<CopiedContent>(()=>{
                    var data=paste==null ? new DataObject(DataFormats.FileDrop,selected) : Clipboard.GetDataObject();
                    return DesktopClipboardListener.ReadSelection(data,files);
                })),paste==null ? null : (Func<uint>)DesktopClipboardListener.GetClipboardSequenceNumber);
                var options=new ExchangeOptions {Directory=inbox,AllowCollaboration=true,ReadClipboard=()=>"fixture",WriteClipboard=t=>{},CopiedText=copied,DesktopUnlocked=()=>true};
                var trust=new TrustedDevices(home); int approvals=0;
                using(var listener=DesktopClipboardListener.Attach(shell,copied))
                using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,source,true,options,true,trust,r=>{
                    Interlocked.Increment(ref approvals); r.Reply(AccessDecision.TrustDevice);
                }))
                {
                    var link=host.Invitation; TrustedDevice device;
                    DeviceProof.Create(profile,link.Fingerprint,Random(32),out device);
                    trust.Remember(device,ShareAccess.Control|ShareAccess.Files|ShareAccess.Clipboard);
                    var hwnd=new WindowInteropHelper(shell).Handle;
                    input.Copy=()=>{
                        if(paste==null) PostMessage(hwnd,0x031D,IntPtr.Zero,IntPtr.Zero);
                        else shell.Dispatcher.BeginInvoke(new Action(()=>Clipboard.SetDataObject(new DataObject(DataFormats.FileDrop,selected),false)));
                    };
                    foreach(var mode in new[]{SessionMode.Desktop,SessionMode.Collaborate})
                    using(var peer=new ViewerConnection(profile))
                    {
                        peer.OpenMode(link,0,mode);
                        Require(trust.Find(device).Covers(ShareAccess.FileClipboard|ShareAccess.Collaborate) && approvals==1,
                            "new file clipboard scope bypassed the host grant");
                        ClipboardFileOffer offer=null; Func<int,Task<string>> pull=null; uint sequence=5; int revoked=0;
                        var receipt=new LocalTextCopy(()=>sequence,t=>{sequence++;});
                        var viewer=new ViewerWindow(peer,link,0,()=>{},receipt,(list,get)=>{
                            if(paste!=null) ShellFileClipboard.Publish(list,get);
                            offer=list; pull=get; sequence++;
                        },list=>{
                            if(paste!=null) ShellFileClipboard.Revoke(list);
                            revoked++;
                        });
                        try
                        {
                            ShowForCheck(viewer); PumpUntil(()=>peer.ClipboardFilesReady && Interlocked.Read(ref peer.Frames)>0,"file clipboard not negotiated");
                            Require(offer==null && !receipt.ReceiveFiles(receipt.Begin(false),()=>{throw new InvalidOperationException();},()=>true).Result,
                                "file clipboard was accessible without a file-copy gesture");
                            SendFixtureCopy(viewer); peer.Queue(Kind.Release,new byte[0]);
                            PumpUntil(()=>offer!=null,"selecting files and pressing Ctrl+C did not publish a file offer");
                            Require(offer.Files.Select(f=>f.Name).SequenceEqual(selected.Select(Path.GetFileName)),"clipboard returned paths, lost names, or reordered the selection");
                            using(var file=new FileClient(link,peer.Ticket)) Require(file.List().Count==0,"desktop files leaked into the shared directory");
                            Require(!TransferCards().Any(),"Ctrl+C without a paste showed a file progress notification");
                            if(mode==SessionMode.Desktop)
                            {
                                Require(!Directory.Exists(Path.Combine(profile,"ClipboardCache")),"copied file bytes before a paste");
                                if(paste!=null) paste(local);
                                for(int i=0;i<offer.Files.Length;i++)
                                {
                                    string dest=Path.Combine(local,offer.Files[i].Name);
                                    if(paste==null)
                                    {
                                        var task=pull(i); Require(object.ReferenceEquals(task,pull(i)),"repeat paste downloaded a file twice");
                                        int requested=i;
                                        PumpUntil(()=>task.IsCompleted && TransferCards().Length==1 &&
                                            CardText(TransferCards()[0],"Index")==((requested+1)+" / "+offer.Files.Length),
                                            "missing per-file clipboard progress");
                                        Require(CardText(TransferCards()[0],"FileName")==offer.Files[i].Name,"wrong current copied file");
                                        File.Copy(task.GetAwaiter().GetResult(),dest);
                                    }
                                    Require(new FileInfo(dest).Length==offer.Files[i].Length && ClipboardSampleDigest(selected[i]).SequenceEqual(ClipboardSampleDigest(dest)),
                                        "clipboard paste changed bytes for "+offer.Files[i].Name);
                                }
                                PumpUntil(()=>TransferCards().Length==1 && CardText(TransferCards()[0],"Percent")=="100%","verified file paste was not confirmed");
                                Require(CardText(TransferCards()[0],"Amount")==FileExchange.Size(offer.Files.Sum(f=>f.Length))+" / "+
                                    FileExchange.Size(offer.Files.Sum(f=>f.Length)),"batch bytes double counted or missing");
                                if(paste==null)
                                {
                                    // Hold a real file request open, cancel via its popup and re-copy on the same session.
                                    var previous=offer;
                                    SendFixtureCopy(viewer); peer.Queue(Kind.Release,new byte[0]);
                                    PumpUntil(()=>offer!=previous,"could not start a second clipboard selection");
                                    using(var started=new ManualResetEventSlim(false))
                                    using(var release=new ManualResetEventSlim(false))
                                    {
                                        options.Activity=message=>{
                                            if(message.StartsWith("正在发送 ") && message.Contains(" / ")) {started.Set(); release.Wait(5000);}
                                        };
                                        try
                                        {
                                            var first=pull(0); var queued=pull(1);
                                            PumpUntil(()=>started.IsSet && TransferCards().Any(c=>CardText(c,"Heading")=="正在接收文件"),
                                                "no progress popup on held file request");
                                            var running=TransferCards().Single(c=>CardText(c,"Heading")=="正在接收文件");
                                            var bar=(System.Windows.Controls.ProgressBar)running.FindName("Total");
                                            PumpUntil(()=>bar.Value>0 && bar.Value<100,"a real partially received file did not move the bar");
                                            Require(CardText(running,"Amount").Contains("64 KiB") && CardText(running,"FileName")==offer.Files[0].Name,
                                                "partial clipboard file progress did not match bytes actually received");
                                            ClickCard(running,"Cancel");
                                            PumpUntil(()=>first.IsCompleted && queued.IsCompleted && revoked==1,"clipboard cancel did not stop the queue");
                                            PumpUntil(()=>Directory.GetFiles(Path.Combine(profile,"ClipboardCache"),"*.part",SearchOption.AllDirectories).Length==0,
                                                "clipboard cancel left partial data");
                                            Require(first.IsCanceled && queued.IsCanceled && peer.CanFiles &&
                                                CardText(running,"Heading")=="已取消传输","clipboard cancel affected session or reported success");
                                        }
                                        finally { options.Activity=null; release.Set(); }
                                    }
                                    previous=offer;
                                    SendFixtureCopy(viewer); peer.Queue(Kind.Release,new byte[0]);
                                    PumpUntil(()=>offer!=previous,"could not recopy after cancel");
                                    var fresh=pull(0);
                                    PumpUntil(()=>fresh.IsCompleted,"new clipboard selection stalled after cancel");
                                    Require(File.Exists(fresh.GetAwaiter().GetResult()),"clipboard cancellation disabled the new selection");
                                    PumpUntil(()=>TransferCards().Length==0,"partial Shell request left a permanent progress window");
                                }
                            }
                            else
                            {
                                using(var other=new ViewerConnection(Path.Combine(root,"clipboard-other")))
                                {
                                    other.OpenMode(link,0,SessionMode.Collaborate);
                                    using(var otherFile=new FileClient(link,other.Ticket))
                                        Reject(()=>otherFile.DownloadClipboardFile(offer,0,local,null,CancellationToken.None));
                                }
                                PumpUntil(()=>host.OnlineMembers().Length==1,"second collaborator did not leave");
                                using(var started=new ManualResetEventSlim(false))
                                using(var release=new ManualResetEventSlim(false))
                                {
                                    options.Activity=message=>{
                                        if(message.StartsWith("正在发送 ")) { started.Set(); release.Wait(5000); }
                                    };
                                    try
                                    {
                                        var transfer=pull(0);
                                        PumpUntil(()=>started.IsSet && TransferCards().Length==1,"file permission test did not start");
                                        Require(host.StopMemberFiles(host.OnlineMembers()[0].SessionId),"host could not stop clipboard file transfer");
                                        PumpUntil(()=>revoked==1 && !peer.CanFiles && transfer.IsCompleted,"file clipboard remained active after revocation");
                                        var failed=TransferCards().Single();
                                        Require(CardText(failed,"Status")==SessionFilePermission.StopMessage && CardText(failed,"Percent")!="100%",
                                            "revoked file transfer did not explain the interruption");
                                        Reject(()=>transfer.GetAwaiter().GetResult());
                                        Reject(()=>pull(0).GetAwaiter().GetResult());
                                        ClickCard(failed,"Fold");
                                    }
                                    finally {options.Activity=null; release.Set();}
                                }
                            }
                        } finally {viewer.Close();}
                        PumpUntil(()=>host.OnlineMembers().Length==0,"file-copy viewer did not disconnect");
                    }
                }
            } finally {shell.Close();SynchronizationContext.SetSynchronizationContext(before);}
        }
    }
}
