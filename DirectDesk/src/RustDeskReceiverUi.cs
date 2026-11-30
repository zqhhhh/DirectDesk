using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private RustDeskProcess rustReceiver;
        private bool startingRustReceiver, readingRustState, readingRustPassword;
        private string rustReceiverId;
        private int passwordReveal;
        private readonly DispatcherTimer rustStateTimer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(3) };
        private readonly DispatcherTimer rustPasswordTimer=new DispatcherTimer { Interval=TimeSpan.FromSeconds(20) };
        private readonly Stopwatch rustStartup=new Stopwatch();
        private bool RustReceiverActive { get { return startingRustReceiver || rustReceiver!=null || nativeRustHost!=null; } }

        private void BindRustReceiver()
        {
            if(NativeRustDeskEngine.IsBundled) { BindNativeRustHost(); return; }
            On("RustToggle",ToggleRustReceiver);
            On("RustCopyId",() => {
                string id=rustReceiverId;
                if (id!=null) CopyLocal(id,"已复制本机跨网数字设备码。",() => rustReceiver!=null && rustReceiverId==id);
            });
            On("RustShowPassword",ToggleRustPassword);
            On("RustCopyPassword",() => {
                string password=T<TextBlock>("RustPassword").Text;
                int reveal=passwordReveal;
                if (password.Length>0) CopyLocal(password,"已复制跨网临时口令。",() =>
                    rustReceiver!=null && passwordReveal==reveal && T<TextBlock>("RustPassword").Text==password);
            });
            T<Expander>("RustReceive").Collapsed+=(s,e)=>HideRustPassword();
            Window.Deactivated+=(s,e)=>HideRustPassword();
            rustStateTimer.Tick+=(s,e)=>ReadRustReceiverState();
            rustPasswordTimer.Tick+=(s,e)=>HideRustPassword();
        }

        private async void ToggleRustReceiver()
        {
            if (startingRustReceiver) return;
            if (rustReceiver!=null) { StopRustReceiver(); return; }
            if (T<CheckBox>("RdpOnly").IsChecked==true)
            { Feedback("请先在高级设置关闭「仅接受 Windows 账户登录」。"); return; }
            startingRustReceiver=true;
            SetRustReceiverState("正在启动异地接收…");
            try
            {
                var start=await Task.Run(()=>RustDeskClient.ReceiverStart(AppDomain.CurrentDomain.BaseDirectory));
                if (closing || T<CheckBox>("RdpOnly").IsChecked==true) return;
                if (RustDeskIpc.IsOccupied())
                {
                    SetRustReceiverState("另一个 RustDesk 正在运行。退出它的托盘程序后，可在这里开启接收。");
                    return;
                }
                rustReceiver=RustDeskProcess.Start(start.FileName,start.Arguments);
                rustStartup.Restart();
                rustStateTimer.Start();
                ReadRustReceiverState();
            }
            catch (Exception error) { if (!closing) SetRustReceiverState(Ui.Error(error)); }
            finally
            {
                startingRustReceiver=false;
                if (!closing) UpdateRustReceiverButtons();
            }
        }

        private async void ReadRustReceiverState()
        {
            var receiver=rustReceiver;
            if (receiver==null || readingRustState) return;
            if (!receiver.IsRunning)
            {
                StopRustReceiver();
                SetRustReceiverState("跨网组件已退出，可重新开启。");
                return;
            }
            readingRustState=true;
            try
            {
                bool online=false;
                string id;
                using (var limit=new CancellationTokenSource(2000))
                    id=await Task.Run(()=>RustDeskIpc.ReadStatus(receiver,limit.Token,out online));
                if (receiver!=rustReceiver || closing) return;
                rustReceiverId=id;
                SetRustReceiverState(online && id!=null ? "网络已就绪 · 按原有安全设置验证连接" : "正在连接跨网服务器…");
            }
            catch
            {
                if (receiver==rustReceiver && !closing && rustStartup.ElapsedMilliseconds>8000)
                    SetRustReceiverState("暂未读到跨网状态，可打开高级设置检查网络。");
            }
            finally { readingRustState=false; }
        }

        private async void ToggleRustPassword()
        {
            var receiver=rustReceiver;
            if (receiver==null || readingRustPassword) return;
            if (T<TextBlock>("RustPassword").Text.Length>0) { HideRustPassword(); return; }
            int reveal=++passwordReveal;
            readingRustPassword=true;
            UpdateRustReceiverButtons();
            try
            {
                string password;
                using (var limit=new CancellationTokenSource(2000))
                    password=await Task.Run(()=>RustDeskIpc.ReadTemporaryPassword(receiver,limit.Token));
                if (receiver!=rustReceiver || closing || reveal!=passwordReveal) return;
                if (password==null) { Feedback("当前接入方式没有临时口令。可在跨网高级设置核对验证方式。"); return; }
                T<TextBlock>("RustPassword").Text=password;
                T<StackPanel>("RustPasswordRow").Visibility=Visibility.Visible;
                rustPasswordTimer.Start();
            }
            catch { if (receiver==rustReceiver && !closing && reveal==passwordReveal) Feedback("读取跨网临时口令失败，请重试。"); }
            finally
            {
                readingRustPassword=false;
                if (!closing) UpdateRustReceiverButtons();
            }
        }

        private void HideRustPassword()
        {
            if(NativeRustDeskEngine.IsBundled) { HideNativeRustPassword(); return; }
            passwordReveal++;
            rustPasswordTimer.Stop();
            T<TextBlock>("RustPassword").Text="";
            T<StackPanel>("RustPasswordRow").Visibility=Visibility.Collapsed;
            UpdateRustReceiverButtons();
        }

        private void StopRustReceiver()
        {
            if(NativeRustDeskEngine.IsBundled) { StopNativeRustHost(); return; }
            rustStateTimer.Stop();
            rustStartup.Reset();
            var receiver=rustReceiver;
            rustReceiver=null;
            rustReceiverId=null;
            HideRustPassword();
            if (receiver!=null) receiver.Dispose();
            SetRustReceiverState("异地接收已关闭");
        }

        private void SetRustReceiverState(string status)
        {
            T<TextBlock>("RustReceiveState").Text=status;
            UpdateRustReceiverButtons();
        }

        private void UpdateRustReceiverButtons()
        {
            bool active=rustReceiver!=null, hasId=active && rustReceiverId!=null;
            var toggle=T<Button>("RustToggle");
            toggle.Content=active ? "关闭异地接收" : "开启异地接收";
            toggle.IsEnabled=!startingRustReceiver;
            T<TextBlock>("RustDeviceId").Text=hasId ? rustReceiverId : "—";
            T<Button>("RustCopyId").IsEnabled=hasId;
            var show=T<Button>("RustShowPassword");
            show.IsEnabled=hasId && !readingRustPassword;
            show.Content=T<TextBlock>("RustPassword").Text.Length>0 ? "隐藏临时口令" : "显示临时口令";
        }
    }
}
