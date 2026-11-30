using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace DirectDesk
{
    internal sealed class DesktopClipboardListener : IDisposable
    {
        [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int GetMessageTime();
        private readonly HwndSource source;
        private readonly RemoteTextCopy copy;
        private DesktopClipboardListener(HwndSource window,RemoteTextCopy transfer) { source=window; copy=transfer; }
        internal static DesktopClipboardListener Attach(Window window,RemoteTextCopy copy)
        {
            var source=HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            if(source==null || !AddClipboardFormatListener(source.Handle)) return null;
            var listener=new DesktopClipboardListener(source,copy); source.AddHook(listener.OnMessage); return listener;
        }
        private IntPtr OnMessage(IntPtr hwnd,int message,IntPtr wparam,IntPtr lparam,ref bool handled)
        {
            if(message==0x031D) copy.Changed(GetMessageTime()); // WM_CLIPBOARDUPDATE, including delayed-rendered clipboard formats.
            return IntPtr.Zero;
        }
        public void Dispose()
        {
            copy.Cancel(); source.RemoveHook(OnMessage); RemoveClipboardFormatListener(source.Handle);
        }
        internal static string TextForTransfer(IDataObject data)
        {
            if(data==null || data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing",false) || data.GetDataPresent(DataFormats.FileDrop,false)) return null;
            string text=data.GetData(DataFormats.UnicodeText,true) as string ?? data.GetData(DataFormats.Text,true) as string;
            return !string.IsNullOrEmpty(text) && Encoding.UTF8.GetByteCount(text)<=Packet.TextMax ? text : null;
        }
        internal static CopiedContent ReadSelection(IDataObject data,bool files)
        {
            if(data==null || data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing",false)) return null;
            if(!data.GetDataPresent(DataFormats.FileDrop,false)) return CopiedContent.FromText(TextForTransfer(data));
            if(!files) return null;
            var paths=data.GetData(DataFormats.FileDrop,false) as string[];
            return paths==null || paths.Length==0 ? null : new CopiedContent { Files=paths };
        }
    }

    internal sealed class CopiedContent
    {
        internal string Text;
        internal string[] Files;
        internal static CopiedContent FromText(string text)
        { return string.IsNullOrEmpty(text) ? null : new CopiedContent { Text=text }; }
    }

    // Arm only for input from an authorized controller. A second controller's input invalidates the first one's outstanding read.
    internal sealed class RemoteTextCopy
    {
        internal const long Probe=long.MinValue+4;
        private sealed class Request
        {
            internal int Id,Start,Generation;
            internal uint InitialClipboard;
            internal Action<int,string> Send;
            internal Action<int,string[]> SendFiles;
        }
        private readonly Func<bool,CopiedContent> read;
        private readonly Func<uint> clipboardSequence;
        private readonly object gate=new object();
        private Request pending,ready;
        private object owner;
        private int generation;
        private bool reading;
        internal RemoteTextCopy(Func<string> reader) : this(files=>CopiedContent.FromText(reader())) { }
        internal RemoteTextCopy(Func<bool,CopiedContent> reader,Func<uint> sequence=null) { read=reader; clipboardSequence=sequence; }
        internal void Input(object device,int id=0,Action<int,string> send=null,Action<int,string[]> sendFiles=null)
        {
            lock(gate)
            {
                if(owner!=device) { generation++; pending=ready=null; owner=device; }
                if(id>0)
                {
                    ready=null;
                    pending=new Request {Id=id,Start=Environment.TickCount,Generation=++generation,Send=send,SendFiles=sendFiles,
                        InitialClipboard=clipboardSequence==null ? 0 : clipboardSequence()};
                }
            }
        }
        internal void Cancel(object device=null)
        {
            lock(gate) if(device==null || owner==device) { generation++; owner=null; pending=ready=null; }
        }
        internal void Changed(int messageTime)
        {
            lock(gate)
            {
                if(pending==null) return;
                int age=unchecked(messageTime-pending.Start);
                if(age<0) return;
                if(age>3500) { pending=null; return; }
                if(clipboardSequence!=null && pending.InitialClipboard==clipboardSequence()) return;
                ready=pending;
                if(reading) return;
                reading=true;
            }
            Task.Run((Func<Task>)ReadChanges);
        }
        private bool Current(Request item)
        { lock(gate) return item.Generation==generation && unchecked((uint)(Environment.TickCount-item.Start))<=4500; }
        private async Task ReadChanges()
        {
            while(true)
            {
                Request item;
                lock(gate) { item=ready; ready=null; if(item==null) { reading=false; return; } }
                try
                {
                    var content=await Ui.WithClipboardRetry(()=>Current(item) ? read(item.SendFiles!=null) : null);
                    if(content==null || !Current(item)) continue;
                    lock(gate) { if(pending==item) pending=null; if(ready==item) ready=null; }
                    if(content.Files!=null && item.SendFiles!=null) item.SendFiles(item.Id,content.Files);
                    else if(!string.IsNullOrEmpty(content.Text) && Encoding.UTF8.GetByteCount(content.Text)<=Packet.TextMax) item.Send(item.Id,content.Text);
                }
                catch(Exception) { /* A busy clipboard, a locked desktop or a disconnected peer must not interrupt screen input. */ }
            }
        }
        internal static bool CopyKey(int vk,bool ctrl) { return ctrl && (vk==0x43 || vk==0x58 || vk==0x2D); }
    }

    // Runs on the viewer dispatcher. Preserve a newer local copy if a remote reply or Windows clipboard retry arrives late.
    internal sealed class LocalTextCopy
    {
        private sealed class Request { internal int Id,Time; internal bool Files; internal uint LocalSequence; }
        private readonly List<Request> requests=new List<Request>();
        private readonly Func<uint> sequence;
        private readonly Action<string> write;
        private int next;
        internal LocalTextCopy(Func<uint> getSequence,Action<string> writeText) { sequence=getSequence; write=writeText; }
        internal int Begin(bool files=false)
        {
            requests.RemoveAll(r=>unchecked((uint)(Environment.TickCount-r.Time))>12000);
            if(requests.Count>=64) requests.RemoveAt(0);
            if(next==int.MaxValue) { next=0; requests.Clear(); }
            requests.Add(new Request {Id=++next,Time=Environment.TickCount,Files=files,LocalSequence=sequence()}); return next;
        }
        internal void Clear() { requests.Clear(); }
        internal Task<bool> Receive(int id,string text,Func<bool> allowed)
        {
            if(string.IsNullOrEmpty(text)) return Task.FromResult(false);
            return Apply(id,false,()=>write(text),allowed);
        }
        internal Task<bool> ReceiveFiles(int id,Action publish,Func<bool> allowed)
        { return Apply(id,true,publish,allowed); }
        private async Task<bool> Apply(int id,bool files,Action publish,Func<bool> allowed)
        {
            var item=requests.Find(r=>r.Id==id && (!files || r.Files));
            if(item==null) return false;
            return await Ui.WithClipboardRetry(()=>{
                if(!allowed() || !requests.Contains(item) || unchecked((uint)(Environment.TickCount-item.Time))>12000 || item.LocalSequence!=sequence()) return false;
                publish(); uint applied=sequence();
                foreach(var other in requests.Where(r=>r.Id>id && r.LocalSequence==item.LocalSequence)) other.LocalSequence=applied;
                requests.RemoveAll(r=>r.Id<=id); return true;
            });
        }
    }
}
