using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void TextCopyGuardsCheck()
        {
            var web=new DataObject(); web.SetText("网页段落\r\n第二行 🙂"); web.SetData(DataFormats.Html,"<p>网页段落</p>");
            Require(DesktopClipboardListener.TextForTransfer(web)=="网页段落\r\n第二行 🙂","web clipboard did not preserve Unicode plain text");
            Ui.MarkPrivate(web); Require(DesktopClipboardListener.TextForTransfer(web)==null,"private Windows format was transferred");
            var files=new DataObject(); files.SetData(DataFormats.FileDrop,new[]{"fixture.txt"}); files.SetText("fixture.txt");
            Require(DesktopClipboardListener.TextForTransfer(files)==null,"copied file silently turned into a path");
            var large=new DataObject(); large.SetText(new string('文',100000)); Require(DesktopClipboardListener.TextForTransfer(large)==null,"oversize text accepted");
            var imageOnly=new DataObject(DataFormats.Bitmap,new System.Windows.Media.Imaging.WriteableBitmap(1,1,96,96,System.Windows.Media.PixelFormats.Bgra32,null));
            Require(DesktopClipboardListener.TextForTransfer(imageOnly)==null,"image-only clipboard was treated as text");
            string exact=new string('a',Packet.TextMax); var limit=new DataObject(); limit.SetText(exact);
            Require(DesktopClipboardListener.TextForTransfer(limit)==exact,"inclusive text size limit");
            uint version=2; string applied=null; var receipt=new LocalTextCopy(()=>version,t=>{applied=t;version++;});
            int early=receipt.Begin(),later=receipt.Begin();
            Require(receipt.Receive(early,"first",()=>true).Result && receipt.Receive(later,"second",()=>true).Result && applied=="second","successive copies did not preserve order");
            string skipped=null; receipt.Skipped=message=>skipped=message;
            int stale=receipt.Begin(); version++; Require(!receipt.Receive(stale,"stale",()=>true).Result && applied=="second" &&
                skipped!=null && skipped.Contains("保留本机"),"new local copy overwritten or missing feedback");
            skipped=null;
            Require(!receipt.Receive(stale,"duplicate",()=>true).Result && skipped==null,"duplicate reply produced stale notifications");
            int canceled=receipt.Begin(); receipt.Clear(); Require(!receipt.Receive(canceled,"closed",()=>true).Result,"closed viewer accepted clipboard data");
            using(var received=new ManualResetEventSlim())
            {
                uint clipboard=7; int reads=0;
                var watch=new RemoteTextCopy(allow=>{Interlocked.Increment(ref reads); return CopiedContent.FromText("changed");},()=>clipboard);
                watch.Input(new object(),1,(id,s)=>received.Set());
                watch.Changed(Environment.TickCount);
                Require(!received.Wait(100) && reads==0,"a queued clipboard event read the selection from before Ctrl+C");
                clipboard++; watch.Changed(Environment.TickCount);
                Require(received.Wait(3000) && reads==1,"a fresh clipboard update was discarded");
            }
            using(var started=new ManualResetEventSlim()) using(var resume=new ManualResetEventSlim())
            using(var done=new ManualResetEventSlim())
            {
                int a=0,b=0,reads=0; object first=new object(),second=new object();
                var watch=new RemoteTextCopy(()=>{Interlocked.Increment(ref reads); started.Set(); resume.Wait(3000); return "fixture";});
                watch.Changed(Environment.TickCount); Require(reads==0,"read on connection or without a gesture");
                watch.Input(first,1,(id,s)=>Interlocked.Increment(ref a)); watch.Changed(Environment.TickCount);
                Require(started.Wait(2000),"clipboard worker never read the requested fixture");
                watch.Input(second,2,(id,s)=>{Interlocked.Increment(ref b);done.Set();}); watch.Changed(Environment.TickCount); resume.Set();
                Require(done.Wait(3000) && a==0 && b==1,"collaboration clipboard delivered to the wrong controller");
                watch.Cancel(); watch.Changed(Environment.TickCount);
            }
        }
        private static void DelayedClipboardCheck()
        {
            object a=new object(),b=new object(); int reads=0,calls=0,ignored=0;
            uint version=10;
            using(var started=new ManualResetEventSlim())
            using(var resume=new ManualResetEventSlim())
            {
                var copy=new RemoteTextCopy(files=>{
                    Interlocked.Increment(ref reads); started.Set(); resume.Wait(3000);
                    return CopiedContent.FromText("should not escape");
                },()=>Volatile.Read(ref version));
                Action<int,string> deliver=(id,text)=>Interlocked.Increment(ref calls);
                copy.Input(a,1,deliver,null,false);
                copy.SetShared(true);
                version++; copy.Changed(Environment.TickCount);
                Require(!started.Wait(80) && reads==0,"a click armed before collaboration forwarded a later clipboard");
                Require(copy.Input(a,2,deliver),"initial keyboard gesture was busy");
                copy.Disconnect(a); copy.SetShared(false);
                Require(!copy.Input(b,1,deliver),"another connection inherited an unfinished copy after disconnect");
                version++; copy.Changed(Environment.TickCount);
                Require(!started.Wait(80) && reads==0 && calls==0,"abandoned clipboard was read or forwarded");
                copy.SetShared(true);
                Require(copy.Input(a,0,null),"input-only gesture");
                version++; copy.Changed(Environment.TickCount);
                Require(copy.CanPaste(a) && !copy.CanPaste(b) && reads==0,"input-only clipboard was read or paste ownership changed");
                Require(copy.Input(b,2,deliver,null,true,msg=>Interlocked.Increment(ref ignored)),"discard marker blocked a fresh gesture");
                copy.Input(b,0,null);
                version++; copy.Changed(Environment.TickCount);
                Require(started.Wait(2500),"repeat key canceled a real copy");
                version++; copy.Changed(Environment.TickCount);
                resume.Set(); Until(()=>Volatile.Read(ref ignored)>0,"stale clipboard was not rejected");
                Require(calls==0 && reads==1 && !copy.CanPaste(b),"read completed against another clipboard sequence");
                copy.Cancel();
            }
        }
        [DllImport("user32.dll",SetLastError=true)] private static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr wparam,IntPtr lparam);
        private sealed class CopyFixtureInput : IRemoteInput
        {
            internal Action Copy; internal bool Enabled=true;
            public void Key(byte key,bool down,bool extended) { if(Enabled && down && (key==0x43 || key==0x2D)) Copy(); }
            public bool Pointer(PointerAction action,ushort x,ushort y,int wheel) { if(Enabled && action==PointerAction.LeftUp) Copy(); return true; }
            public void Text(string text) { }
            public void Release() { }
        }
        private static void TextCopyWindowCheck(string root)
        {
            string home=Path.Combine(root,"copy-window"); var source=TestSource(); var input=new CopyFixtureInput(); source[0].Input=()=>input;
            string remote="older remote text",target="older local text",sample="从网页复制\r\n保留大小写 AbC9 和表情 🙂"; uint localVersion=1;
            var copy=new RemoteTextCopy(()=>Volatile.Read(ref remote));
            var options=new ExchangeOptions { ReadClipboard=()=>Volatile.Read(ref remote),WriteClipboard=t=>Volatile.Write(ref remote,t),CopiedText=copy,DesktopUnlocked=()=>true };
            var shell=new Window(); ShowForCheck(shell);
            var before=SynchronizationContext.Current;
            try {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(shell.Dispatcher));
                using(var listener=DesktopClipboardListener.Attach(shell,copy))
                using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,source,true,options,true,new TrustedDevices(home),AllowOnce))
                using(var peer=new ViewerConnection(Path.Combine(home,"viewer")))
                {
                    var hwnd=new WindowInteropHelper(shell).Handle; Require(listener!=null,"fixture notification window unavailable");
                    input.Copy=()=>{Volatile.Write(ref remote,Volatile.Read(ref sample)); PostMessage(hwnd,0x031D,IntPtr.Zero,IntPtr.Zero);};
                    peer.Open(host.Invitation,0);
                    int writes=0;
                    var receipt=new LocalTextCopy(()=>localVersion,t=>{
                        if(++writes==1) throw new COMException("fixture clipboard busy",unchecked((int)0x800401D0));
                        target=t;localVersion++;
                    });
                    var viewer=new ViewerWindow(peer,host.Invitation,0,()=>{},receipt);
                    try {
                        ShowForCheck(viewer); PumpUntil(()=>peer.AutomaticCopy && Interlocked.Read(ref peer.Frames)>0,"copy feature or first frame was not negotiated");
                        Require(target=="older local text","old remote clipboard copied on connection");
                        viewer.ForwardKey(0xA2,true,false,ModifierKeys.Control,false); viewer.ForwardKey(0x43,true,false,ModifierKeys.Control,false);
                        viewer.ForwardKey(0x43,false,false,ModifierKeys.Control,false); viewer.ForwardKey(0xA2,false,false,ModifierKeys.None,false);
                        peer.Queue(Kind.Release,new byte[0]); // switching back to the local app immediately after copying
                        PumpUntil(()=>target==sample,"Ctrl+C did not reach local paste after a busy clipboard and focus loss");
                        sample="聊天中的第二段"; viewer.ForwardPointer(PointerAction.RightDown,100,100,0); viewer.ForwardPointer(PointerAction.RightUp,100,100,0);
                        viewer.ForwardPointer(PointerAction.LeftDown,150,200,0); viewer.ForwardPointer(PointerAction.LeftUp,150,200,0);
                        PumpUntil(()=>target==sample,"remote context-menu copy did not reach local paste");
                        sample="文档中的文字"; viewer.ForwardKey(0xA2,true,false,ModifierKeys.Control,false); viewer.ForwardKey(0x2D,true,true,ModifierKeys.Control,false);
                        PumpUntil(()=>target==sample,"Ctrl+Insert did not transfer");
                    } finally {viewer.Close();}
                }
            } finally {shell.Close(); SynchronizationContext.SetSynchronizationContext(before);}
        }
    }
}
