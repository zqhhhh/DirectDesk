using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private sealed class RustMember
        {
            internal int Id;
            internal string Name, Peer;
            internal bool Pending;
            public string Caption { get { return Name+"   ·   "+Peer+"   ·   "+(Pending?"等待本机批准":"接入中"); } }
        }

        private NativeRustDeskEngine nativeRustHost;
        private NativeRustDeskViewer nativeRustViewer;
        private Task nativeHostShutdown=Task.FromResult(true), nativeViewerShutdown=Task.FromResult(true);
        private readonly Dictionary<int,RustMember> nativeMembers=new Dictionary<int,RustMember>();
        private readonly DispatcherTimer nativeRustStatusTimer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(3) };
        private readonly DispatcherTimer nativeRustSecretTimer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(20) };
        private string nativeRustId;
        private bool nativeSecretRequested;
        private string nativeRustStatus="异地接收已关闭";

        private void BindNativeRustHost()
        {
            T<Button>("RustOpen").Visibility=Visibility.Collapsed;
            T<TextBlock>("RustTroubleshootNote").Text="请确认家里的电脑保持开机，且「异地连接本机」显示「网络已就绪」。";
            BindNativeRustAccount();
            On("RustToggle",ToggleNativeRustHost);
            On("RustCopyId",() => {
                string value=nativeRustId;
                if(value!=null) CopyLocal(value,"已复制本机跨网数字设备码。",()=>nativeRustHost!=null && value==nativeRustId);
            });
            On("RustShowPassword",() => {
                if(T<TextBlock>("RustPassword").Text.Length>0) { HideNativeRustPassword(); return; }
                if(nativeRustHost==null) return;
                nativeSecretRequested=true;
                nativeRustHost.Send("receiver-password");
            });
            On("RustCopyPassword",() => {
                string value=T<TextBlock>("RustPassword").Text;
                if(value.Length>0) CopyLocal(value,"已复制跨网临时口令。",()=>nativeRustHost!=null && T<TextBlock>("RustPassword").Text==value);
            });
            On("NativeRustApprove",()=>NativeMemberAction("receiver-approve",true));
            On("NativeRustDeny",()=>NativeMemberAction("receiver-deny",true));
            On("NativeRustDisconnect",()=>NativeMemberAction("receiver-disconnect",false));
            T<ListBox>("NativeRustMembers").SelectionChanged+=(s,e)=>RefreshNativeMemberButtons();
            T<Expander>("RustReceive").Collapsed+=(s,e)=>HideNativeRustPassword();
            Window.Deactivated+=(s,e)=>HideNativeRustPassword();
            Window.IsVisibleChanged+=(s,e)=>SendNativeHostVisibility();
            nativeRustStatusTimer.Tick+=(s,e)=>{ if(nativeRustHost!=null)nativeRustHost.Send("receiver-status"); };
            nativeRustSecretTimer.Tick+=(s,e)=>HideNativeRustPassword();
        }

        private void ToggleNativeRustHost()
        {
            if(nativeRustHost!=null) { StopNativeRustHost(); return; }
            if(!nativeHostShutdown.IsCompleted) return;
            if(T<CheckBox>("RdpOnly").IsChecked==true)
            { Feedback("请先关闭「本机仅接受 Windows 账户登录」。"); return; }
            var engine=NativeRustDeskEngine.Start("receiver");
            nativeRustHost=engine;
            try
            {
                engine.Message+=(name,data)=>Post(()=>{ if(nativeRustHost==engine)NativeRustHostMessage(name,data); });
                engine.Closed+=reason=>Post(()=>{ if(nativeRustHost==engine)StopNativeRustHost(reason); });
                nativeRustStatus="正在启动异地接收…";
                RefreshNativeRustControls();
                engine.Begin();
                SendNativeHostVisibility();
                nativeRustStatusTimer.Start();
            }
            catch { StopNativeRustHost("启动异地接收失败。"); throw; }
        }

        private void SendNativeHostVisibility()
        {
            if(nativeRustHost!=null) nativeRustHost.Send("receiver-window","open",Window.IsVisible && !closing);
        }

        private void NativeRustHostMessage(string name,IDictionary<string,object> data)
        {
            if(name=="closed") { StopNativeRustHost(NativeText(data,"text") ?? "异地接收已结束。"); return; }
            if(name=="receiver-state")
            {
                string id=NativeText(data,"id");
                nativeRustId=RustDeskClient.ValidId(id) ? id : null;
                nativeRustStatus=NativeFlag(data,"online") && nativeRustId!=null ? "网络已就绪" :
                    NativeText(data,"note") ?? "正在连接跨网服务器…";
            }
            else if(name=="receiver-password" && nativeSecretRequested)
            {
                nativeSecretRequested=false;
                string password=NativeText(data,"password");
                if(string.IsNullOrEmpty(password) || password.Length>32 || password.Any(char.IsControl))
                    Feedback("当前跨网接入方式没有可显示的临时口令。");
                else
                {
                    T<TextBlock>("RustPassword").Text=password;
                    T<StackPanel>("RustPasswordRow").Visibility=Visibility.Visible;
                    nativeRustSecretTimer.Stop(); nativeRustSecretTimer.Start();
                }
            }
            else if(name=="member" || name=="member-closed")
            {
                object idValue;
                if(!data.TryGetValue("id",out idValue) || !(idValue is int) || (int)idValue<=0) return;
                int id=(int)idValue;
                if(name=="member-closed") nativeMembers.Remove(id);
                else
                {
                    var member=new RustMember { Id=id, Name=NativeText(data,"name") ?? "远程设备",
                        Peer=NativeText(data,"peerId") ?? "", Pending=NativeFlag(data,"pending") };
                    nativeMembers[id]=member;
                    if(member.Pending)
                    {
                        T<Expander>("RustReceive").IsExpanded=true;
                        Feedback("收到异地连接请求。请在「异地连接本机」中批准或拒绝。");
                    }
                }
                RefreshNativeMembers();
            }
            else if(name=="status") nativeRustStatus=NativeText(data,"text") ?? nativeRustStatus;
            RefreshNativeRustControls();
        }

        private static string NativeText(IDictionary<string,object> data,string name)
        { object value; return data.TryGetValue(name,out value) ? value as string : null; }
        private static bool NativeFlag(IDictionary<string,object> data,string name)
        { object value; return data.TryGetValue(name,out value) && Equals(value,true); }

        private void NativeMemberAction(string command,bool pending)
        {
            var member=T<ListBox>("NativeRustMembers").SelectedItem as RustMember;
            if(nativeRustHost==null || member==null || member.Pending!=pending || !nativeMembers.ContainsKey(member.Id))return;
            nativeRustHost.Send(command,"id",member.Id);
        }

        private void RefreshNativeMembers()
        {
            var list=T<ListBox>("NativeRustMembers");
            var old=list.SelectedItem as RustMember;
            var items=nativeMembers.Values.OrderByDescending(m=>m.Pending).ThenBy(m=>m.Id).ToArray();
            list.ItemsSource=items;
            list.SelectedItem=old==null ? items.FirstOrDefault() : items.FirstOrDefault(m=>m.Id==old.Id) ?? items.FirstOrDefault();
            T<StackPanel>("NativeRustMemberPanel").Visibility=items.Length>0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshNativeMemberButtons();
        }

        private void RefreshNativeMemberButtons()
        {
            var member=T<ListBox>("NativeRustMembers").SelectedItem as RustMember;
            T<Button>("NativeRustApprove").IsEnabled=T<Button>("NativeRustDeny").IsEnabled=member!=null && member.Pending;
            T<Button>("NativeRustDisconnect").IsEnabled=member!=null && !member.Pending;
        }

        private void HideNativeRustPassword()
        {
            nativeSecretRequested=false;
            nativeRustSecretTimer.Stop();
            T<TextBlock>("RustPassword").Text="";
            T<StackPanel>("RustPasswordRow").Visibility=Visibility.Collapsed;
            RefreshNativeRustControls();
        }

        private void StopNativeRustHost(string reason="异地接收已关闭")
        {
            var engine=nativeRustHost;
            nativeRustHost=null;
            if(engine!=null)
            {
                nativeHostShutdown=engine.Completion;
                engine.CloseGracefully();
                nativeHostShutdown.ContinueWith(task=>Post(RefreshNativeRustControls),TaskScheduler.Default);
            }
            nativeRustStatusTimer.Stop();
            nativeRustId=null;
            nativeRustStatus=reason;
            nativeMembers.Clear();
            RefreshNativeMembers();
            HideNativeRustPassword();
        }

        private void RefreshNativeRustControls()
        {
            bool active=nativeRustHost!=null;
            var toggle=T<Button>("RustToggle");
            toggle.Content=active ? "关闭异地接收" : "开启异地接收";
            toggle.IsEnabled=nativeHostShutdown.IsCompleted;
            T<TextBlock>("RustReceiveState").Text=nativeRustStatus;
            T<TextBlock>("RustDeviceId").Text=nativeRustId ?? "—";
            T<Button>("RustCopyId").IsEnabled=T<Button>("RustShowPassword").IsEnabled=active && nativeRustId!=null;
            T<Button>("RustShowPassword").Content=T<TextBlock>("RustPassword").Text.Length==0 ? "显示临时口令" : "隐藏临时口令";
        }

        private void OpenNativeRustViewer(string id,SessionMode mode,bool relay)
        {
            if(id==null) return;
            if(mode!=SessionMode.Desktop)
            { Feedback("原生异地连接当前支持远程控制。可用地址或邀请使用局域网其他模式。"); return; }
            if(nativeRustViewer!=null && nativeRustViewer.IsVisible) { nativeRustViewer.Activate(); return; }
            if(!nativeViewerShutdown.IsCompleted) { Feedback("上一条异地连接正在关闭，请稍后再连接。"); return; }
            if(WaitForNativeRustAccount(id,relay)) return;
            var engine=NativeRustDeskEngine.Start("controller");
            try
            {
                var window=new NativeRustDeskViewer(engine,id,relay,MarkNativeRustAccountRequired,
                    ()=>StartNativeRustAccount("account-start",id,relay),T<ComboBox>("ConnectQuality").SelectedIndex,(int)T<ComboBox>("ConnectFps").SelectedItem);
                window.QualitySelected+=index=>T<ComboBox>("ConnectQuality").SelectedIndex=index;
                window.FrameRateSelected+=rate=>T<ComboBox>("ConnectFps").SelectedItem=rate;
                window.FirstFrame+=()=>Safe(()=>{ recentConnections.RecordNumeric(id); RefreshRecentIfVisible(); });
                nativeRustViewer=window;
                nativeViewerShutdown=engine.Completion;
                window.Closed+=(s,e)=>{ if(nativeRustViewer==window)nativeRustViewer=null; };
                engine.Begin();
                window.Show();
            }
            catch { engine.Dispose(); nativeRustViewer=null; throw; }
        }
    }
}
