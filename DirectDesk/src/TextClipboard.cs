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
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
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
        internal static uint WritePaste(string value)
        {
            // Only an explicit, authorized paste may write. Keep this payload out
            // of clipboard history and out of any automatic copy listener.
            WorkbenchDialogs.CopyPrivate(value);
            uint written=GetClipboardSequenceNumber();
            try
            {
                if(written==0 || Clipboard.GetText(TextDataFormat.UnicodeText)!=value ||
                   written!=GetClipboardSequenceNumber()) return 0;
                return written;
            }
            catch(ExternalException) { return 0; } // Never retry a write after it was already committed.
        }
        internal static string TransferableText()
        {
            var text=TextForTransfer(Clipboard.GetDataObject());
            if(text==null) throw new InvalidOperationException("没有可传输的纯文本。已排除私密内容、文件和大于 256 KiB 的文本。");
            return text;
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

    // One Windows clipboard, one outstanding gesture. A result is bound to a session and an
    // intent ID, never to whichever member happened to be the last one to send input.
    internal sealed class RemoteTextCopy
    {
        internal const long Probe=long.MinValue+4, ScopeProbe=long.MinValue+7, PasteProbe=long.MinValue+8;
        private const uint Lifetime=3500;
        private sealed class Request
        {
            internal object Device;
            internal int Id,Start;
            internal bool Key,Notified;
            internal uint InitialClipboard,Snapshot;
            internal Action<int,string> Send;
            internal Action<int,string[]> SendFiles;
            internal Action<string> Notice;
        }
        private readonly Func<bool,CopiedContent> read;
        private readonly Func<uint> clipboardSequence;
        private readonly object gate=new object();
        private Request pending;
        private object lastWriter;
        private uint lastSequence;
        private int scope;
        internal RemoteTextCopy() { } // Legacy manual exchange only, no clipboard listener.
        internal RemoteTextCopy(Func<string> reader) : this(files=>CopiedContent.FromText(reader())) { }
        internal RemoteTextCopy(Func<bool,CopiedContent> reader,Func<uint> sequence=null) { read=reader; clipboardSequence=sequence; }
        internal int Scope { get { lock(gate) return scope; } }
        internal bool Shared { get { return (Scope&1)!=0; } }
        internal void SetShared(bool value)
        {
            lock(gate)
            {
                if(((scope&1)!=0)==value) return;
                scope++;
                if(pending!=null && !pending.Key) pending=null;
            }
        }
        private uint Sequence() { return clipboardSequence==null ? 0 : clipboardSequence(); }
        private static bool Expired(Request item)
        { return unchecked((uint)(Environment.TickCount-item.Start))>Lifetime; }
        internal bool Input(object device,int id,Action<int,string> send,Action<int,string[]> sendFiles=null,
            bool key=true,Action<string> notice=null)
        {
            lock(gate)
            {
                bool shared=(scope&1)!=0;
                // A click has no reliable copy identity when multiple controllers share the desktop.
                if(!key && (shared || id<=0)) return true;
                if(pending!=null && !Expired(pending) && pending.Key)
                {
                    if(!key) return true;
                    if(pending.Device==null || (shared && pending.Device!=device)) return false;
                    if(id<=0 && pending.Device==device) return true; // held Ctrl+C, no second intent
                }
                if(read==null || (id<=0 && !shared)) { pending=null; return true; }
                var item=new Request { Device=device,Id=id,Key=key,Start=Environment.TickCount,Send=send,
                    SendFiles=sendFiles,Notice=notice,InitialClipboard=Sequence() };
                pending=item;
                if(key && id>0 && notice!=null) ExpireLater(item);
                return true;
            }
        }
        private async void ExpireLater(Request item)
        {
            await Task.Delay((int)Lifetime+1).ConfigureAwait(false);
            lock(gate)
            {
                if(pending!=item || item.Notified) return;
                pending=null;
            }
            Feedback(item,"还没收到复制内容，请选中远端文字或文件后再按 Ctrl+C。");
        }
        private static void Feedback(Request item,string message)
        {
            if(!item.Key || item.Notice==null) return;
            try { item.Notice(message); } catch(Exception) { /* The member may have disconnected. */ }
        }
        private object pasteOwner;
        private int pasteTime;
        internal bool BeginPaste(object device)
        {
            lock(gate)
            {
                if(pending!=null && pending.Key && !Expired(pending)) return false;
                // Give the foreground application time to consume the previous chord
                // before a different controller can replace its text.
                if(pasteOwner!=null && pasteOwner!=device && unchecked((uint)(Environment.TickCount-pasteTime))<250) return false;
                pending=null;
                return true;
            }
        }
        internal bool ConfirmPaste(object device,uint sequence)
        {
            lock(gate)
            {
                if(sequence==0 || clipboardSequence==null || Sequence()!=sequence || pending!=null) return false;
                lastWriter=pasteOwner=device; lastSequence=sequence; pasteTime=Environment.TickCount;
                return true;
            }
        }
        internal bool CanPaste(object device)
        {
            lock(gate)
            {
                if((scope&1)==0 || read==null) return true;
                if(pending!=null && !Expired(pending))
                    return pending.Device==device && pending.Notified && Sequence()==pending.Snapshot;
                return lastWriter==device && lastSequence==Sequence();
            }
        }
        internal void Disconnect(object device)
        {
            lock(gate)
            {
                if(lastWriter==device) lastWriter=null;
                if(pasteOwner==device) pasteOwner=null;
                if(pending==null || pending.Device!=device) return;
                // An already-injected key can finish after the socket closes. Keep only a
                // short-lived discard marker. No credentials, callback or clipboard data.
                pending=pending.Key && !pending.Notified && !Expired(pending)
                    ? new Request { Key=true,Start=pending.Start,InitialClipboard=pending.InitialClipboard }
                    : null;
            }
        }
        internal void CancelPointer(object device)
        {
            lock(gate) if(pending!=null && pending.Device==device && !pending.Key) pending=null;
        }
        internal void Cancel(object device=null)
        {
            lock(gate)
            {
                if(device==null || (pending!=null && pending.Device==device)) pending=null;
                if(device==null || lastWriter==device) lastWriter=null;
                if(device==null || pasteOwner==device) pasteOwner=null;
            }
        }
        internal void Changed(int messageTime)
        {
            Request item;
            lock(gate)
            {
                item=pending;
                if(item==null || item.Notified) return;
                int age=unchecked(messageTime-item.Start);
                if(age<0 || age>Lifetime) return;
                uint sequence=Sequence();
                if(clipboardSequence!=null && (sequence==0 || sequence==item.InitialClipboard)) return;
                if(item.Id==0)
                {
                    // A disconnected requester or an input-only member has no return channel.
                    lastWriter=item.Device; lastSequence=sequence; pending=null; return;
                }
                item.Snapshot=sequence; item.Notified=true;
            }
            Task.Run(()=>ReadChange(item));
        }
        private bool Current(Request item)
        { return pending==item && !Expired(item) && item.Snapshot==Sequence(); }
        private async Task ReadChange(Request item)
        {
            CopiedContent content=null;
            try
            {
                content=await Ui.WithClipboardRetry(()=>{
                    lock(gate) if(!Current(item)) return null;
                    // Delayed rendering can block the UI thread. Never hold gate while dispatching.
                    return read(item.SendFiles!=null);
                }).ConfigureAwait(false);
            }
            catch(Exception) { /* A locked desktop or busy clipboard must not interrupt input. */ }
            lock(gate)
            {
                if(pending!=item) return;
                if(!Current(item)) content=null;
                pending=null;
                if(content!=null) { lastWriter=item.Device; lastSequence=item.Snapshot; }
            }
            try
            {
                if(content==null) Feedback(item,"内容已变化、不可共享或格式不支持，请重新复制文字或文件。");
                else if(content.Files!=null && item.SendFiles!=null) item.SendFiles(item.Id,content.Files);
                else if(!string.IsNullOrEmpty(content.Text) && Encoding.UTF8.GetByteCount(content.Text)<=Packet.TextMax)
                    item.Send(item.Id,content.Text);
            }
            catch(Exception) { /* The session may have closed during a delayed clipboard read. */ }
        }
        internal static bool CopyKey(int vk,bool ctrl) { return ctrl && (vk==0x43 || vk==0x58 || vk==0x2D); }
    }

    // Runs on the viewer dispatcher. Preserve a newer local copy if a remote reply or Windows clipboard retry arrives late.
    internal sealed class LocalTextCopy
    {
        private sealed class Request
        {
            internal int Id,Time;
            internal bool Files;
            internal uint LocalSequence;
            internal TaskCompletionSource<bool> Applied;
        }
        private Request keyboardCopy;
        private readonly List<Request> requests=new List<Request>();
        private readonly Func<uint> sequence;
        private readonly Action<string> write;
        internal readonly Func<IDataObject> Read;
        private int next;
        internal Action<string> Skipped;
        internal LocalTextCopy(Func<uint> getSequence,Action<string> writeText,Func<IDataObject> read=null)
        { sequence=getSequence; write=writeText; Read=read ?? Clipboard.GetDataObject; }
        private uint? receivedSequence;
        internal uint Sequence { get { return sequence(); } }
        internal bool FromRemote { get { return receivedSequence.HasValue && receivedSequence.Value==Sequence; } }
        internal Task<bool> PendingKeyboardCopy(uint current)
        {
            if(keyboardCopy==null || keyboardCopy.LocalSequence!=current) return null;
            if(unchecked((uint)(Environment.TickCount-keyboardCopy.Time))>3500) return Task.FromResult(false);
            return keyboardCopy.Applied.Task;
        }
        private void FinishKeyboardCopy(bool accepted)
        {
            if(keyboardCopy!=null) keyboardCopy.Applied.TrySetResult(accepted);
            keyboardCopy=null;
        }
        internal int Begin(bool files=false,bool byKey=false)
        {
            requests.RemoveAll(r=>unchecked((uint)(Environment.TickCount-r.Time))>12000);
            if(requests.Count>=64) requests.RemoveAt(0);
            if(next==int.MaxValue) { next=0; Clear(); }
            var item=new Request {Id=++next,Time=Environment.TickCount,Files=files,LocalSequence=sequence()};
            if(byKey)
            {
                FinishKeyboardCopy(false);
                item.Applied=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                keyboardCopy=item;
            }
            requests.Add(item); return next;
        }
        internal void Clear() { requests.Clear(); receivedSequence=null; FinishKeyboardCopy(false); }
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
                if(!allowed() || !requests.Contains(item)) return false;
                if(unchecked((uint)(Environment.TickCount-item.Time))>12000 || item.LocalSequence!=sequence())
                {
                    requests.RemoveAll(r=>r.Id<=id);
                    if(Skipped!=null) Skipped(item.LocalSequence!=sequence()
                        ? "本机剪贴板已有更新，已保留本机内容。如需远端内容，请重新复制。"
                        : "远端复制响应超时，请重新复制。");
                    return false;
                }
                publish(); uint applied=sequence(); receivedSequence=applied;
                if(keyboardCopy!=null && keyboardCopy.Id<=id) FinishKeyboardCopy(true);
                foreach(var other in requests.Where(r=>r.Id>id && r.LocalSequence==item.LocalSequence)) other.LocalSequence=applied;
                requests.RemoveAll(r=>r.Id<=id); return true;
            });
        }
    }
}
