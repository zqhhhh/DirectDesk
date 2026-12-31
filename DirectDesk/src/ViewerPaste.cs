using System;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace DirectDesk
{
    internal sealed partial class ViewerWindow
    {
        private int pasteGeneration;
        private void CancelPaste() { unchecked { pasteGeneration++; } }
        private void ClosePasteMenus()
        {
            // Keyboard and accessibility invocations can leave a toolbar popup open.
            // Restore focus before the write starts so closing the menu cannot cancel it.
            actions.IsOpen=false;
            keyboardMenu.IsOpen=false;
            if(InputAllowed && IsActive && IsEnabled) surface.Focus();
        }
        private void PasteLocalText()
        {
            ClosePasteMenus();
            PasteText(ModifierKeys.Control,true);
        }
        private void RequestPaste(ModifierKeys chord) { PasteText(chord,false); }
        private bool SamePasteTarget(int gesture)
        {
            return pasteGeneration==gesture && InputAllowed && session.CanClipboard;
        }
        internal static string ReadPasteText(IDataObject data)
        {
            var text=DesktopClipboardListener.TextForTransfer(data);
            if(text==null) throw new InvalidOperationException("本机没有可粘贴的普通文字。已排除私密内容、文件和超过 256 KiB 的文字。");
            IPEndPoint endpoint; QuickPassword password;
            if((text.TrimStart().StartsWith("DD1-",StringComparison.OrdinalIgnoreCase) && text.Trim().Length==Link.EncodedLength)
                || QuickPassword.SplitInvite(text,out endpoint,out password))
                throw new InvalidOperationException("已阻止粘贴连接邀请，请重新复制要发送的普通文字。");
            if(text.IndexOf('\0')>=0) throw new InvalidOperationException("本机文字含有空字符，请重新复制。");
            return text;
        }
        private async void PasteText(ModifierKeys chord,bool forceLocal)
        {
            if(!InputAllowed) return;
            if(!session.CanClipboard)
            {
                // No clipboard permission means no local read, even for a keyboard user.
                if(!forceLocal) keyboard.Paste(chord);
                Say("本次连接未获准交换剪贴板，只能在远端内部粘贴。"); return;
            }
            CancelPaste();
            int gesture=pasteGeneration;
            try
            {
                uint sequence=localCopy.Sequence;
                // A remote Ctrl+C may still be in flight, and a completed remote copy
                // can represent files or rich data that should stay in its native format.
                if(!forceLocal)
                {
                    var copy=localCopy.PendingKeyboardCopy(sequence);
                    if(copy!=null)
                    {
                        var completed=await Task.WhenAny(copy,Task.Delay(1500));
                        if(!SamePasteTarget(gesture)) return;
                        if(completed!=copy || !copy.Result || !localCopy.FromRemote)
                        {
                            Say("还未收到远端复制的内容，已停止粘贴。请重新复制，或在「快捷键」里选择仅粘贴远端已有内容。");
                            return;
                        }
                    }
                    if(localCopy.FromRemote) { keyboard.Paste(chord); return; }
                }
                string text=await Ui.WithClipboardRetry(()=>{
                    if(!SamePasteTarget(gesture)) return null;
                    if(sequence!=localCopy.Sequence) throw new InvalidOperationException("本机剪贴板已变化，请重新粘贴。");
                    return ReadPasteText(localCopy.Read());
                });
                if(text==null || !SamePasteTarget(gesture)) return;
                if(sequence!=localCopy.Sequence) { Say("本机剪贴板已变化，请重新粘贴。"); return; }
                var bytes=new UTF8Encoding(false,true).GetBytes(text);
                if(session.CanPasteText)
                {
                    if(!keyboard.Paste(chord,()=>session.Queue(Kind.PasteText,bytes))) Say("请松开其他按键后再粘贴。");
                    return;
                }
                if(SharedClipboard || session.ClipboardScope<0)
                {
                    // Old shared hosts reject ClipPut. Never turn a pasted newline into
                    // a real Enter or a tab into a focus change in an arbitrary program.
                    if(text.Length>2048 || Array.Exists(text.ToCharArray(),char.IsControl))
                    {
                        Say("此共享端暂不支持直接粘贴多行或长文本。请更新共享端，或用「会话工具」预览后发送。");
                        return;
                    }
                    if(!keyboard.PlainText(()=>session.Queue(Kind.Text,bytes))) Say("请松开其他按键后再粘贴。");
                    else Say("已将本机文字发送到远端输入位置。");
                    return;
                }
                // 1.12.5 has a reliable write acknowledgement but no combined paste
                // command. Require positive confirmation, including after a busy retry.
                bool written=await session.WriteForPaste(bytes);
                if(!SamePasteTarget(gesture)) return;
                if(!written || SharedClipboard || localCopy.Sequence!=sequence)
                {
                    Say("未能确认远端剪贴板的内容，已停止粘贴。请重新复制后重试。"); return;
                }
                if(keyboard.Paste(chord)) Say("已向远端发送粘贴快捷键。");
                else Say("请松开其他按键后再粘贴。");
            }
            catch(Exception error) { if(SamePasteTarget(gesture)) Say(Ui.Error(error)); }
        }
    }

    internal sealed partial class ViewerConnection
    {
        // 1.12.5 acknowledges ClipPut via Notice, without an ID. Bracket the one
        // outstanding write with two echoed pings on the same ordered TLS stream.
        private const long BeginWrite=long.MinValue+9, EndWrite=long.MinValue+10;
        private const string WrittenNotice="已写入远端剪贴板，可在远端按 Ctrl+V 粘贴。";
        private TaskCompletionSource<bool> pendingWrite;
        private bool inWrite,confirmedWrite;
        internal volatile bool CanPasteText;
        internal async Task<bool> WriteForPaste(byte[] text)
        {
            var reply=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock(gate)
            {
                if(closed || !CanControl || !CanClipboard || ClipboardScope!=0 || outgoing.Count>509) return false;
                if(pendingWrite!=null) throw new InvalidOperationException("上一次粘贴还在等待远端确认，请稍后再试。");
                pendingWrite=reply;
                Queue(Kind.Ping,BitConverter.GetBytes(BeginWrite));
                Queue(Kind.ClipPut,text);
                Queue(Kind.Ping,BitConverter.GetBytes(EndWrite));
            }
            // Keep the request reserved until EndWrite or disconnect even after timeout;
            // a late response must never be attributed to a later gesture.
            return await Task.WhenAny(reply.Task,Task.Delay(3500)).ConfigureAwait(false)==reply.Task && reply.Task.Result;
        }
        private void PasteReply(long stamp)
        {
            if(stamp!=BeginWrite && stamp!=EndWrite) return;
            lock(gate)
            {
                if(pendingWrite==null) return;
                if(stamp==BeginWrite) { inWrite=true; confirmedWrite=false; return; }
                pendingWrite.TrySetResult(inWrite && confirmedWrite && ClipboardScope==0);
                pendingWrite=null; inWrite=confirmedWrite=false;
            }
        }
        private bool PasteNotice(string notice)
        {
            if(!inWrite || notice!=WrittenNotice) return false;
            confirmedWrite=true; return true;
        }
    }
}
