using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal sealed class HostMember
    {
        internal readonly Guid SessionId;
        internal readonly bool CanControl, CanStopFiles;
        public string Name { get; private set; }
        public string Endpoint { get; private set; }
        public string ModeText { get; private set; }
        public string FileStatus { get; private set; }
        public string AudioStatus { get; private set; }

        internal HostMember(Guid id, string name, string endpoint, SessionMode mode, ShareAccess access, bool blocked, string[] transfers,string audioStatus="")
        {
            SessionId = id; Name = name; Endpoint = endpoint; AudioStatus=audioStatus;
            CanControl = (access & ShareAccess.Control) != 0;
            bool granted = (access & ShareAccess.Files) != 0;
            CanStopFiles = granted && !blocked;
            switch (mode)
            {
                case SessionMode.Collaborate: ModeText = CanControl ? "多人协作" : "多人协作 · 仅观看"; break;
                case SessionMode.Files: ModeText = "文件传输"; break;
                case SessionMode.Wall: ModeText = "屏幕墙观看"; break;
                default: ModeText = CanControl ? "远程控制" : "仅观看"; break;
            }
            FileStatus = blocked ? "本次文件收发已停止" : !granted ? "未开放文件收发" :
                transfers.Length == 0 ? "可收发文件" : transfers.Length == 1 ? transfers[0] : transfers.Length + " 项文件传输中";
        }
    }

    internal sealed class SessionFilePermission
    {
        // Old peers echo unknown ping values. Only a peer that sends this marker understands FilesStopped.
        internal const long CapabilityProbe = long.MinValue + 2;
        internal const string StopMessage = "被控端已停止本次连接的文件收发。";
        internal volatile bool Blocked;
        private bool negotiated, notified;

        // Only the session's input thread calls this method.
        internal void OnPing(Wire wire, long stamp)
        {
            if (stamp == CapabilityProbe) negotiated = true;
            if (notified || !Blocked || stamp < 0 && !negotiated) return;
            if (negotiated) wire.Send(Kind.FilesStopped, new byte[0]);
            else wire.Send(Kind.Notice, Encoding.UTF8.GetBytes(StopMessage));
            notified = true;
        }
    }

    internal sealed partial class HostService
    {
        internal HostMember[] OnlineMembers()
        {
            lock (gate)
            {
                return active.Where(p => !p.Closing).Select(p => new HostMember(p.Id,
                    p.Device == null ? "未署名设备" : p.Device.Name,
                    p.Device == null ? p.Address : p.Address + " · " + p.Device.ShortId,
                    p.Mode, p.Access, p.FilePermission.Blocked, p.Transfers.Values.Where(s => s != null).ToArray(), MemberAudioStatus(p))).ToArray();
            }
        }
        internal bool DisconnectMember(Guid id)
        {
            lock (gate)
            {
                var member = active.Find(p => p.Id == id && !p.Closing);
                if (member == null) return false;
                CloseMember(member);
            }
            Signal(); return true;
        }
        private static void CloseMember(PeerSession member)
        {
            member.Closing = true; member.FileTicket = null; member.Socket.Close();
            if(member.Audio!=null) member.Audio.Stop();
            if(member.ClipboardFiles!=null) member.ClipboardFiles.Clear();
            foreach (var channel in member.Transfers.Keys) channel.Close();
        }
        internal bool StopMemberFiles(Guid id)
        {
            lock (gate)
            {
                var member = active.Find(p => p.Id == id && !p.Closing);
                if (member == null || member.FileTicket == null) return false;
                member.FileTicket = null; member.FilePermission.Blocked = true;
                if(member.ClipboardFiles!=null) member.ClipboardFiles.Clear();
                foreach (var channel in member.Transfers.Keys) channel.Close();
            }
            Signal(); return true;
        }
        private void TransferStarted(PeerSession owner, TcpClient client, string description)
        {
            lock (gate)
            {
                VerifyFileChannel(owner,client);
                owner.Transfers[client] = description;
            }
            Signal();
        }
        private string CommitUpload(PeerSession owner, TcpClient client, string temp, string directory, string name)
        {
            lock (gate)
            {
                VerifyFileChannel(owner,client);
                return FileExchange.Place(temp,directory,name);
            }
        }
        private void VerifyFileChannel(PeerSession owner, TcpClient client)
        {
            if (stopped || owner.FileTicket == null || !active.Contains(owner) || !owner.Transfers.ContainsKey(client))
                throw new IOException(SessionFilePermission.StopMessage);
        }
    }

    internal sealed partial class MainController
    {
        private void BindHostMembers()
        {
            T<ListBox>("HostMemberList").SelectionChanged += (s,e) => UpdateMemberButtons();
            On("DisconnectMember",() => ManageMember(false));
            On("StopMemberFiles",() => ManageMember(true));
        }
        private void ManageMember(bool filesOnly)
        {
            var selected = T<ListBox>("HostMemberList").SelectedItem as HostMember;
            if (selected == null || host == null) return;
            bool changed = filesOnly ? host.StopMemberFiles(selected.SessionId) : host.DisconnectMember(selected.SessionId);
            HostState();
            if (changed) Feedback(filesOnly ? "已停止 " + selected.Name + " 本次连接的文件收发。" : "已断开 " + selected.Name + " 的本次连接。");
        }
        private void UpdateMemberButtons()
        {
            var selected = T<ListBox>("HostMemberList").SelectedItem as HostMember;
            T<Button>("DisconnectMember").IsEnabled = selected != null;
            T<Button>("StopMemberFiles").IsEnabled = selected != null && selected.CanStopFiles;
        }
        internal void ShowHostMembers(HostMember[] members, bool sharing)
        {
            var list = T<ListBox>("HostMemberList");
            var selected = list.SelectedItem as HostMember;
            T<StackPanel>("HostMembersPanel").Visibility = sharing ? Visibility.Visible : Visibility.Collapsed;
            T<TextBlock>("MemberCount").Text = "在线 " + members.Length + " 人  ·  可操作 " + members.Count(m => m.CanControl) + " 人";
            list.ItemsSource = members;
            if (selected != null) list.SelectedItem = members.FirstOrDefault(m => m.SessionId == selected.SessionId);
            list.Visibility = T<WrapPanel>("HostMemberActions").Visibility = members.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateMemberButtons();
        }
    }
}
