using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal sealed partial class MainController
    {
        private bool refreshingHostAudio;
        private byte savedHostAudio;

        private void BindHostAudio()
        {
            Safe(ReadHostAudioPreferences);
            foreach (var name in new[] { "AllowSystemAudio","AllowMicrophoneMapping" })
            {
                var option = T<CheckBox>(name);
                option.Checked += (s,e) => Safe(ChangeHostAudio);
                option.Unchecked += (s,e) => Safe(ChangeHostAudio);
            }
            On("CheckAudioCable",CheckAudioCable);
            On("AudioCableGuide",() => Ui.Open("https://vb-audio.com/Cable/"));
        }

        private async void CheckAudioCable()
        {
            var button=T<Button>("CheckAudioCable");
            var message=T<TextBlock>("AudioCableStatus");
            button.IsEnabled=false; message.Visibility=Visibility.Visible; message.Text="正在检查虚拟音频设备…";
            string result;
            try
            {
                string id=await Task.Run(new Func<string>(WindowsAudio.MicrophoneBridge)).ConfigureAwait(false);
                result=id==null ? "未识别到可用的 VB-CABLE 设备配对。请从官网安装驱动，再按安装提示重启后检查。" :
                    "已识别 VB-CABLE。在本机会议或录音应用中选择 CABLE Output 作为麦克风。";
            }
            catch (Exception ex) { result="虚拟输入检查失败。"+Ui.Error(ex); }
            Post(()=>{message.Text=result; button.IsEnabled=true;});
        }

        private void ReadHostAudioPreferences()
        {
            byte[] record = Vault.Read(Path.Combine(userDirectory,"host-audio.bin"));
            if (record == null) return;
            Packet.Check(record.Length == 2 && record[0] == 1 && record[1] <= 3);
            savedHostAudio = record[1];
            T<CheckBox>("AllowSystemAudio").IsChecked = (savedHostAudio & 1) != 0;
            T<CheckBox>("AllowMicrophoneMapping").IsChecked = (savedHostAudio & 2) != 0;
        }

        private void SaveHostAudioPreferences()
        {
            byte options = (byte)((T<CheckBox>("AllowSystemAudio").IsChecked == true ? 1 : 0) |
                (T<CheckBox>("AllowMicrophoneMapping").IsChecked == true ? 2 : 0));
            if (options == savedHostAudio) return;
            Vault.Write(Path.Combine(userDirectory,"host-audio.bin"),new byte[] { 1,options });
            savedHostAudio = options;
        }

        private void ApplyHostAudioOptions(ExchangeOptions options)
        {
            options.AllowSystemAudio = T<CheckBox>("AllowSystemAudio").IsChecked == true;
            options.AllowMicrophoneMapping = T<CheckBox>("AllowMicrophoneMapping").IsChecked == true;
        }

        private void ChangeHostAudio()
        {
            if (host == null || refreshingHostAudio) return;
            bool system = T<CheckBox>("AllowSystemAudio").IsChecked == true;
            bool mapping = T<CheckBox>("AllowMicrophoneMapping").IsChecked == true;
            if (system == host.AllowSystemAudio && mapping == host.AllowMicrophoneMapping) return;
            bool expanded = (system && !host.AllowSystemAudio) || (mapping && !host.AllowMicrophoneMapping);
            try { host.SetAudioPolicy(system,mapping); }
            finally { RefreshHostAudio(); }
            string message = expanded ? "音频权限已更新。现有成员需要重新连接以申请新增权限。" : "已停止本次共享中被关闭的音频通道。";
            try { SaveHostAudioPreferences(); }
            catch (Exception ex) { Feedback(message + " 下次共享的偏好保存失败。" + Ui.Error(ex)); return; }
            Feedback(message);
        }

        private void RefreshHostAudio()
        {
            var system = T<CheckBox>("AllowSystemAudio");
            var mapping = T<CheckBox>("AllowMicrophoneMapping");
            system.IsEnabled = mapping.IsEnabled = !loadingShare;
            if (host == null) return;
            refreshingHostAudio = true;
            try { system.IsChecked = host.AllowSystemAudio; mapping.IsChecked = host.AllowMicrophoneMapping; }
            finally { refreshingHostAudio = false; }
        }
    }
}
