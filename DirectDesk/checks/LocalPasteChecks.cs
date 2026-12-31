using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class PasteInput : IRemoteInput
        {
            internal string Remote="模拟远端旧内容", Result;
            internal int Count, Typed, Writes, Ctrl, Shift, Releases, UnwantedKeys;
            internal Action Paste,Copy;
            internal bool CtrlShiftPaste, InsertPaste;
            public bool Pointer(PointerAction a,ushort x,ushort y,int delta) { return true; }
            public void Key(byte k,bool down,bool extended)
            {
                if(k==0xa2 || k==0xa3 || k==0x11) Volatile.Write(ref Ctrl,down ? 1 : 0);
                if(k==0xa0 || k==0xa1 || k==0x10) Volatile.Write(ref Shift,down ? 1 : 0);
                if(down && k==0x43 && Ctrl==1 && Copy!=null) Copy();
                if(down && (k==13 || k==9)) Interlocked.Increment(ref UnwantedKeys);
                if(!down && (k==0xa2 || k==0xa3 || k==0xa0)) Interlocked.Increment(ref Releases);
                if(down && ((k==0x56 && Ctrl==1) || (k==0x2d && Shift==1)))
                {
                    CtrlShiftPaste=Ctrl==1 && Shift==1; InsertPaste=k==0x2d;
                    if(Paste!=null) Paste(); else Result=Volatile.Read(ref Remote);
                    Interlocked.Increment(ref Count);
                }
            }
            public void Text(string value) { Result=value; Interlocked.Increment(ref Typed); }
            public void Release() { Ctrl=Shift=0; }
        }
        private static void PasteBoundaryCheck()
        {
            string sample="本机粘贴\r\n第二行\t🙂";
            var data=new DataObject(); data.SetText(sample); data.SetData(DataFormats.Html,"<b>HTML</b>");
            Require(ViewerWindow.ReadPasteText(data)==sample,"ordinary plain text paste changed");
            Ui.MarkPrivate(data); Reject(()=>ViewerWindow.ReadPasteText(data));
            var invite=new DataObject(); invite.SetText(new Link(IPAddress.Loopback,Link.DefaultPort,Random(32),Random(32)).Encode());
            Reject(()=>ViewerWindow.ReadPasteText(invite));
            invite.SetText("192.0.2.8 / "+QuickPassword.Generate().Code); Reject(()=>ViewerWindow.ReadPasteText(invite));
            var file=new DataObject(); file.SetText("image.psd"); file.SetData(DataFormats.FileDrop,new[]{"image.psd"});
            Reject(()=>ViewerWindow.ReadPasteText(file));
            int pastes=0,transmits=0;
            var keys=new ViewerKeyboard((k,d,x)=>transmits++,_=>{},mods=>pastes++);
            keys.RemoteShortcuts=false;
            Require(!keys.Physical(0xa2,true,false,ModifierKeys.Control,false) && !keys.Physical(0x56,true,false,ModifierKeys.Control,false)
                && !keys.Physical(0x56,false,false,ModifierKeys.Control,false) && pastes==0 && transmits==0,"local shortcut exposed clipboard");
            keys.RemoteShortcuts=true;
            Require(!keys.Physical(0x56,true,false,ModifierKeys.Control,false) && pastes==0,"Ctrl from original window triggered clipboard");
            keys.Physical(0xa2,true,false,ModifierKeys.Control,false);
            keys.Physical(0x56,true,false,ModifierKeys.Control,false);
            keys.Physical(0x56,true,false,ModifierKeys.Control,true);
            keys.Physical(0xa2,false,false,ModifierKeys.None,false);
            Require(keys.Physical(0x56,false,false,ModifierKeys.None,false) && pastes==1 && transmits==2,"raw V leaked on repeat or reverse key-up order");
            keys.Reset();
            keys.Physical(0xa2,true,false,ModifierKeys.Control,false);
            keys.Physical(0xa4,true,false,ModifierKeys.Control|ModifierKeys.Alt,false);
            keys.Physical(0x56,true,false,ModifierKeys.Control|ModifierKeys.Alt,false);
            Require(pastes==1 && transmits==5,"Ctrl+Alt+V stopped being an application shortcut");
            var ms=new MemoryStream();
            new Wire(ms).Send(Kind.PasteText,new byte[Packet.TextMax+1]); ms.Position=0;
            Reject(()=>Packet.Read(ms,Packet.FrameMax));
            ms.Dispose();
            uint version=11;
            var local=new LocalTextCopy(()=>version,t=>version++);
            int id=local.Begin(false,true); var waiting=local.PendingKeyboardCopy(version);
            Require(waiting!=null && !waiting.IsCompleted,"remote copy was not tracked");
            Require(local.Receive(id,"远端",()=>true).Result && waiting.Result && local.FromRemote,"remote origin not retained");
            version++; Require(!local.FromRemote,"fresh local copy lost to prior remote origin");
            local.Begin(false,true); var pending=local.PendingKeyboardCopy(version);
            local.Clear(); Require(!pending.Result && !local.FromRemote,"canceled copy survived");
        }
        private static void SendFixturePaste(ViewerWindow viewer)
        {
            viewer.ForwardKey(0xa2,true,false,ModifierKeys.Control,false);
            viewer.ForwardKey(0x56,true,false,ModifierKeys.Control,false);
            viewer.ForwardKey(0x56,false,false,ModifierKeys.Control,false);
            viewer.ForwardKey(0xa2,false,false,ModifierKeys.None,false);
        }
        private static TextBlock PasteFeedback(ViewerWindow viewer)
        {
            return (TextBlock)typeof(ViewerWindow).GetField("notice",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(viewer);
        }
        private static void ClickLocalPaste(ViewerWindow viewer,bool shortcuts=false)
        {
            DisplayFocusWindow.RequirePrivateStation();
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var toolbar=(ViewerToolbar)typeof(ViewerWindow).GetField("toolbar",flags).GetValue(viewer);
            var surface=(Border)typeof(ViewerWindow).GetField("surface",flags).GetValue(viewer);
            viewer.Left=35; viewer.Top=22; viewer.Width=940; viewer.Height=640;
            toolbar.ShowCommands(); viewer.UpdateLayout();
            var tools=DisplayToolbar(viewer).Children.OfType<Button>().Single(b=>b.Content.ToString().StartsWith(shortcuts ? "快捷键" : "会话工具"));
            DisplayFocusWindow.Focus(viewer,tools);
            tools.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var menu=tools.ContextMenu;
            PumpUntil(()=>menu.IsOpen && menu.ActualHeight>40,"paste menu did not open");
            var paste=menu.Items.OfType<MenuItem>().Single(m=>System.Windows.Automation.AutomationProperties.GetName(m).StartsWith("粘贴本机文字到远端")
                || m.Header.ToString().StartsWith("粘贴本机文字到远端"));
            Require(paste.IsEnabled && paste.IsVisible,"paste command hidden");
            paste.Focus(); Keyboard.Focus(paste);
            var source=PresentationSource.FromVisual(paste);
            var key=new KeyEventArgs(Keyboard.PrimaryDevice,source,Environment.TickCount,Key.Enter) { RoutedEvent=Keyboard.KeyDownEvent };
            paste.RaiseEvent(key);
            PumpUntil(()=>!menu.IsOpen && surface.IsKeyboardFocused,"paste menu did not close and return focus to the display");
        }
        private sealed class PasteSource
        {
            internal uint Version=1;
            internal int Reads,Returned,Busy;
            internal string Value;
            internal bool Private;
            internal void Set(string value,bool restricted=false) { Version++; Value=value; Private=restricted; }
            internal IDataObject Read()
            {
                Reads++;
                if(Busy>0) { Busy--; throw new COMException("test clipboard busy",unchecked((int)0x800401D0)); }
                var data=new DataObject(); data.SetText(Value);
                if(Private) Ui.MarkPrivate(data);
                return data;
            }
            internal LocalTextCopy Copy()
            {
                return new LocalTextCopy(()=>Version,text=>{ Returned++; Set(text,true); },Read);
            }
        }
        private static void NegotiatedPasteWindowCheck(string root)
        {
            DisplayFocusWindow.RequirePrivateStation();
            string dir=Path.Combine(root,"paste-station");
            var shell=new Window(); var ui=shell.Dispatcher;
            var prior=SynchronizationContext.Current;
            try
            {
                ShowForCheck(shell);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
                var sink=new PasteInput(); var sources=TestSource(); sources[0].Input=()=>sink;
                int writes=0,foreground=1;
                var router=new RemoteTextCopy(files=>ui.Invoke(new Func<CopiedContent>(()=>
                    DesktopClipboardListener.ReadSelection(Clipboard.GetDataObject(),files))),DesktopClipboardListener.GetClipboardSequenceNumber);
                var exchange=new ExchangeOptions {
                    AllowCollaboration=true,DesktopUnlocked=()=>true,CopiedText=router,
                    PasteTarget=()=>new IntPtr(Volatile.Read(ref foreground)),
                    ReadClipboard=()=>{throw new Exception("unexpected old read");}, WriteClipboard=_=>{throw new Exception("unexpected old write");},
                    WritePaste=text=>ui.Invoke(new Func<uint>(()=>{
                        if(text=="主机写入失败") throw new InvalidOperationException("test clipboard rejected");
                        var number=DesktopClipboardListener.WritePaste(text);
                        Interlocked.Increment(ref writes);
                        if(text=="剪贴板同时变化") Clipboard.SetText("临时来自别的应用");
                        if(text=="切换了前台窗口") Interlocked.Increment(ref foreground);
                        return number;
                    }))
                };
                using(var target=new System.Windows.Forms.TextBox { Multiline=true, WordWrap=false, AcceptsTab=true, MaxLength=400000 })
                using(var listener=DesktopClipboardListener.Attach(shell,router))
                using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,sources,true,exchange,true,new TrustedDevices(dir),AllowOnce))
                using(var a=new ViewerConnection(Path.Combine(dir,"sender-a")))
                using(var b=new ViewerConnection(Path.Combine(dir,"sender-b")))
                {
                    Require(listener!=null,"Windows clipboard listener missing");
                    target.CreateControl();
                    sink.Paste=()=>ui.Invoke(new Action(()=>{
                        target.SelectAll(); target.Paste(); sink.Result=target.Text;
                    }));
                    sink.Copy=()=>ui.Invoke(new Action(()=>Clipboard.SetText("远端自己选择的内容")));
                    Clipboard.SetText("旧文字不能出现在目标框中");
                    a.OpenMode(host.Invitation,0,SessionMode.Desktop);
                    var first=new PasteSource(); var second=new PasteSource();
                    first.Set("刚复制的中文和表情 🙂\r\n下一行\t尾部"); second.Set("另一位不会自动发送");
                    var va=new ViewerWindow(a,host.Invitation,0,()=>{},first.Copy());
                    try
                    {
                        ShowForCheck(va);
                        PumpUntil(()=>a.CanPasteText && a.AutomaticCopy && a.Frames>0 && a.ClipboardScope==0,"negotiated paste missing");
                        var notice=PasteFeedback(va);
                        Require(first.Reads==0 && writes==0,"local paste read or sent before a user gesture");
                        va.ForwardPointer(PointerAction.LeftDown,200,200,0); va.ForwardPointer(PointerAction.LeftUp,200,200,0);
                        SendFixturePaste(va);
                        PumpUntil(()=>Volatile.Read(ref sink.Count)==1 && sink.Ctrl==0,"native paste missing");
                        Require(target.Text==first.Value && first.Reads==1 && writes==1 && sink.Typed==0 && sink.UnwantedKeys==0,
                            "native edit control received stale text, synthetic enter or lost Unicode");
                        Require(DesktopClipboardListener.TextForTransfer(Clipboard.GetDataObject())==null && first.Returned==0,
                            "pasted text not marked private or echoed to controller");
                        int before=first.Reads;
                        first.Busy=1; first.Set("Shift+Insert 重试");
                        va.ForwardKey(0xa0,true,false,ModifierKeys.Shift,false);
                        va.ForwardKey(0x2d,true,true,ModifierKeys.Shift,false);
                        va.ForwardKey(0x2d,true,true,ModifierKeys.Shift,true);
                        va.ForwardKey(0x2d,false,true,ModifierKeys.Shift,false);
                        va.ForwardKey(0xa0,false,false,ModifierKeys.None,false);
                        PumpUntil(()=>Volatile.Read(ref sink.Count)==2 && sink.Shift==0,"Shift+Insert after clipboard retry");
                        Require(target.Text==first.Value && sink.InsertPaste && first.Reads==before+2,"Shift+Insert duplicate, missing retry or wrong key");
                        first.Set("按下 Ctrl+Shift+V 后只粘贴一次");
                        va.ForwardKey(0xa3,true,true,ModifierKeys.Control,false);
                        va.ForwardKey(0xa0,true,false,ModifierKeys.Control|ModifierKeys.Shift,false);
                        va.ForwardKey(0x56,true,false,ModifierKeys.Control|ModifierKeys.Shift,false);
                        va.ForwardKey(0x56,true,false,ModifierKeys.Control|ModifierKeys.Shift,true);
                        va.ForwardKey(0x56,false,false,ModifierKeys.Control|ModifierKeys.Shift,false);
                        va.ForwardKey(0xa0,false,false,ModifierKeys.Control,false);
                        va.ForwardKey(0xa3,false,true,ModifierKeys.None,false);
                        PumpUntil(()=>Volatile.Read(ref sink.Count)==3 && sink.Ctrl==0 && sink.Shift==0,"Ctrl+Shift+V release");
                        Require(sink.CtrlShiftPaste && target.Text==first.Value && writes==3,"Ctrl+Shift+V route");
                        first.Set("隐私标记",true); SendFixturePaste(va);
                        Require(notice.Text.Contains("私密"),"missing private clipboard feedback");
                        first.Set("192.0.2.1 / "+QuickPassword.Generate().Code); SendFixturePaste(va);
                        Require(notice.Text.Contains("邀请"),"plain invitation was sent");
                        first.Set("主机写入失败"); SendFixturePaste(va);
                        PumpUntil(()=>notice.Text.Contains("未能粘贴"),"host write refusal invisible");
                        first.Set("剪贴板同时变化"); SendFixturePaste(va);
                        PumpUntil(()=>notice.Text.Contains("已停止粘贴"),"host clipboard race not blocked");
                        Require(sink.Count==3 && sink.Typed==0 && writes==4 && target.Text=="按下 Ctrl+Shift+V 后只粘贴一次","failed paste leaked stale data");
                        first.Set("本机旧内容"); first.Busy=1; SendFixturePaste(va); first.Set("后来在本机复制");
                        PumpUntil(()=>notice.Text.Contains("本机剪贴板已变化"),"paste retry replaced a new copy");
                        Require(sink.Count==3 && writes==4,"delayed paste sent a newer local clipboard");
                        before=first.Reads; SendFixtureCopy(va); SendFixturePaste(va);
                        PumpUntil(()=>first.Returned==1,"remote copy not received");
                        PumpUntil(()=>Volatile.Read(ref sink.Count)==4,"remote internal paste blocked");
                        Require(target.Text=="远端自己选择的内容" && writes==4 && first.Reads==before,"remote copy lost native clipboard format");
                        first.Set("复制远端内容之后，本机新复制的文字优先");
                        SendFixturePaste(va);
                        PumpUntil(()=>Volatile.Read(ref sink.Count)==5 && sink.Ctrl==0,"new local copy did not win");
                        Require(target.Text==first.Value && writes==5 && first.Returned==1,"new local copy replaced with older remote copy");
                        b.OpenMode(host.Invitation,0,SessionMode.Collaborate);
                        var vb=new ViewerWindow(b,host.Invitation,0,()=>{},second.Copy());
                        try
                        {
                            ShowForCheck(vb);
                            PumpUntil(()=>b.Frames>0 && b.CanPasteText && a.ClipboardScope==1 && b.ClipboardScope==1,"shared target paste not negotiated");
                            Require(second.Reads==0 && second.Returned==0,"another viewer accessed A's clipboard");
                            first.Set("甲第一行\r\n甲第二行 🙂");
                            ClickLocalPaste(va,true);
                            PumpUntil(()=>Volatile.Read(ref sink.Count)==6 && sink.Ctrl==0,"shared menu paste missed");
                            Require(target.Text==first.Value && writes==6 && second.Returned==0,"shared data went to another viewer");
                            int released=Volatile.Read(ref sink.Releases);
                            CopyChord(b,0,0x56);
                            PumpUntil(()=>Volatile.Read(ref sink.Releases)>released,"foreign paste was not released");
                            Require(sink.Count==6,"another controller pasted A's clipboard through an unscoped shortcut");
                            int start=Environment.TickCount;
                            PumpUntil(()=>unchecked((uint)(Environment.TickCount-start))>300,"ownership guard timeout");
                            second.Set("乙的表格\t第二列\r\n新行 👋");
                            SendFixturePaste(vb);
                            PumpUntil(()=>Volatile.Read(ref sink.Count)==7 && sink.Ctrl==0,"second member paste missed");
                            Require(target.Text==second.Value && first.Returned==1 && second.Returned==0 && writes==7 && sink.Typed==0,
                                "two users' text was crossed or echoed");
                            string maximum=new string('x',Packet.TextMax);
                            second.Set(maximum); SendFixturePaste(vb);
                            PumpUntil(()=>Volatile.Read(ref sink.Count)==8 && sink.Ctrl==0,"inclusive 256 KiB paste");
                            Require(target.Text==maximum && writes==8,"long clipboard payload was truncated");
                            second.Set(maximum+"a"); SendFixturePaste(vb);
                            Require(PasteFeedback(vb).Text.Contains("256 KiB") && writes==8,"oversize paste transmitted");
                            second.Set("切换了前台窗口"); SendFixturePaste(vb);
                            PumpUntil(()=>writes==9 && PasteFeedback(vb).Text.Contains("已停止粘贴"),"host window change not refused");
                            Require(sink.Count==8 && target.Text==maximum,"pasted into a different foreground window");
                            var control=DisplayToolbar(vb).Children.OfType<CheckBox>().Single();
                            control.IsChecked=false; before=second.Reads;
                            SendFixturePaste(vb);
                            Require(before==second.Reads && writes==9,"disabled input clipboard read");
                        }
                        finally {vb.Close();}
                        using(var keyboardOnly=new ViewerConnection(Path.Combine(dir,"input-only")))
                        {
                            keyboardOnly.OpenVideo(host.Invitation,0,SessionMode.Collaborate,30,ShareAccess.View);
                            var blocked=new PasteSource(); blocked.Set("not shared");
                            var vc=new ViewerWindow(keyboardOnly,host.Invitation,0,()=>{},blocked.Copy());
                            try
                            {
                                ShowForCheck(vc);
                                PumpUntil(()=>keyboardOnly.Frames>0 && keyboardOnly.Latency>=0,"keyboard-only session");
                                Require(keyboardOnly.CanControl && !keyboardOnly.CanClipboard && !keyboardOnly.CanPasteText,"paste negotiated without permission");
                                int releases=Volatile.Read(ref sink.Releases);
                                keyboardOnly.Queue(Kind.Ping,BitConverter.GetBytes(RemoteTextCopy.PasteProbe));
                                keyboardOnly.Queue(Kind.PasteText,new byte[]{65});
                                SendFixturePaste(vc);
                                PumpUntil(()=>Volatile.Read(ref sink.Releases)>releases,"keyboard-only input not released");
                                Require(blocked.Reads==0 && writes==9 && sink.Typed==0 && sink.Count==8,"unauthorized paste read or wrote text");
                            }
                            finally {vc.Close();}
                        }
                    }
                    finally {va.Close();}
                }
            }
            finally {shell.Close(); SynchronizationContext.SetSynchronizationContext(prior);}
        }
        private static void LocalPasteWindowCheck(string root)
        {
            DisplayFocusWindow.RequirePrivateStation();
            var prior=SynchronizationContext.Current;
            string dir=Path.Combine(root,"local-paste");
            var sink=new PasteInput(); var sources=TestSource(); sources[0].Input=()=>sink;
            var exchange=new ExchangeOptions { AllowCollaboration=true, DesktopUnlocked=()=>true,
                CopiedText=new RemoteTextCopy(()=>sink.Remote),
                ReadClipboard=()=>sink.Remote,WriteClipboard=text=>{
                    if(text=="写入失败") throw new InvalidOperationException("test failure");
                    if(text=="迟到的写入") Thread.Sleep(150);
                    Volatile.Write(ref sink.Remote,text); Interlocked.Increment(ref sink.Writes);
                }};
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                using(var host=new HostService(Vault.GetIdentity(dir,false),IPAddress.Loopback,0,sources,true,exchange,true,new TrustedDevices(dir),AllowOnce))
                using(var viewer=new ViewerConnection(Path.Combine(dir,"sender")))
                {
                    viewer.Open(host.Invitation,0);
                    var window=new ViewerWindow(viewer,host.Invitation,0,()=>{});
                    try
                    {
                        ShowForCheck(window);
                        PumpUntil(()=>viewer.Frames>0 && viewer.AutomaticCopy && viewer.ClipboardScope==0,"clipboard permissions did not arrive");
                        string sample="本机网页文字 Ctrl+V，保持中文与🙂\r\n第二行\t尾部";
                        var web=new DataObject(); web.SetText(sample); web.SetData(DataFormats.Html,"<p>different</p>");
                        Clipboard.SetDataObject(web,true);
                        SendFixturePaste(window);
                        PumpUntil(()=>Volatile.Read(ref sink.Count)>0 || Volatile.Read(ref sink.Typed)>0,"no paste received");
                        Require(sink.Result==sample && sink.Count==1 && sink.Typed==0,"Ctrl+V pasted the old remote clipboard instead of local Unicode text");
                        Require(!viewer.CanPasteText && sink.Writes==1,"did not exercise 1.12.5 acknowledgement path");
                        PumpUntil(()=>sink.Ctrl==0 && sink.Shift==0,"legacy modifiers held after paste");
                        var notice=PasteFeedback(window);
                        Clipboard.SetText("写入失败"); SendFixturePaste(window);
                        PumpUntil(()=>notice.Text.Contains("已停止粘贴"),"failed legacy write produced no notice");
                        Require(sink.Count==1 && sink.Writes==1,"failed legacy write pasted stale clipboard");
                        Clipboard.SetText("迟到的写入"); SendFixturePaste(window);
                        var control=DisplayToolbar(window).Children.OfType<CheckBox>().Single();
                        control.IsChecked=false; control.IsChecked=true;
                        window.ForwardPointer(PointerAction.LeftDown,100,100,0); window.ForwardPointer(PointerAction.LeftUp,100,100,0);
                        int barrier=0; viewer.ClipboardReceived=_=>Interlocked.Increment(ref barrier);
                        viewer.Queue(Kind.ClipGet,new byte[0]);
                        PumpUntil(()=>Volatile.Read(ref sink.Writes)==2 && Volatile.Read(ref barrier)>0,"delayed legacy write missing");
                        Clipboard.SetText("菜单粘贴"); ClickLocalPaste(window);
                        PumpUntil(()=>Volatile.Read(ref sink.Count)==2 && sink.Result=="菜单粘贴","legacy paste menu did not reach the intended target");
                        Require(sink.Writes==3 && sink.Typed==0,"legacy paste replayed after a new focus");
                        using(var b=new ViewerConnection(Path.Combine(dir,"other")))
                        {
                            b.OpenMode(host.Invitation,0,SessionMode.Desktop);
                            using(var receiver=new Receiver(b))
                            {
                                PumpUntil(()=>viewer.ClipboardScope==1 && receiver.Width>0,"older shared host negotiation");
                                Clipboard.SetText("旧版多人文字输入 🙂"); SendFixturePaste(window);
                                PumpUntil(()=>Volatile.Read(ref sink.Typed)==1 && sink.Ctrl==0,"older shared host did not receive safe single-line text");
                                Require(sink.Result=="旧版多人文字输入 🙂" && sink.Writes==3 && sink.Count==2,"multi-user compatibility paste changed host clipboard");
                                Clipboard.SetText(sample); SendFixturePaste(window);
                                PumpUntil(()=>notice.Text.Contains("请更新共享端"),"unsafe multiline paste not declined for shared legacy host");
                                Require(sink.Typed==1 && sink.Count==2 && sink.UnwantedKeys==0,"legacy shared paste sent Enter or stale text");
                            }
                        }
                    }
                    finally {window.Close();}
                }
            }
            finally {SynchronizationContext.SetSynchronizationContext(prior);}
        }
    }
}
