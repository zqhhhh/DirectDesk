using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class TestToneHandle : IDisposable
        {
            internal bool Closed;
            public void Dispose() { Closed=true; }
        }
        private static T AudioControl<T>(DependencyObject parent,string name) where T : FrameworkElement
        {
            var control=parent as T;
            if(control!=null && AutomationProperties.GetName(control)==name) return control;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            {
                var found=AudioControl<T>(VisualTreeHelper.GetChild(parent,i),name);
                if(found!=null) return found;
            }
            return null;
        }

        internal static void AudioWindowControlsCheck(string root)
        {
            var profile=Path.Combine(root,"audio-ui-preferences");
            var main=new MainController(profile);
            var window=main.Window;
            var hostProbe=new ProbeAudioDevices(); var local=new ProbeAudioDevices();
            var opts=new ExchangeOptions { AudioDevices=hostProbe };
            bool attached=false;
            using(var server=new HostService(Vault.GetIdentity(profile,false),IPAddress.Loopback,0,TestSource(),true,opts,true,
                new TrustedDevices(profile),request=>request.Reply(AccessDecision.AllowOnce)))
            {
                try
                {
                    ShowForCheck(window); main.AttachHost(server); attached=true; Click(window,"HostSettings");
                    var system=(CheckBox)window.FindName("AllowSystemAudio");
                    var mapping=(CheckBox)window.FindName("AllowMicrophoneMapping");
                    Require(system.IsChecked==false && mapping.IsChecked==false,"fresh audio policy must be opt-in");
                    ToggleCollaborationOption(system); ToggleCollaborationOption(mapping);
                    Require(server.AllowMicrophoneMapping && server.AllowSystemAudio,"live host audio policy not applied");
                    var restored=new MainController(profile);
                    try { Require(((CheckBox)restored.Window.FindName("AllowSystemAudio")).IsChecked==true &&
                        ((CheckBox)restored.Window.FindName("AllowMicrophoneMapping")).IsChecked==true,"separate host permissions not saved"); }
                    finally { restored.Window.Close(); }
                    using(var client=new ViewerConnection(Path.Combine(root,"audio-ui-viewer"),local))
                    {
                        client.Open(server.Invitation,0);
                        var grant=server.OnlineMembers()[0].AudioStatus;
                        Require(grant.Contains("可听系统声音") && grant.Contains("可映射麦克风"),"host roster did not distinguish inactive granted channels");
                        var viewer=new ViewerWindow(client,server.Invitation,0,()=>{});
                        ExerciseAudioPanel(viewer,client,local,hostProbe);
                    }
                    PumpUntil(()=>server.OnlineMembers().Length==0,"audio viewer still occupies host");
                    using(var legacy=new ViewerConnection(Path.Combine(root,"ui-old-protocol"),new ProbeAudioDevices()))
                    {
                        legacy.OpenVideo(server.Invitation,0,SessionMode.Desktop,30,false);
                        var viewer=new ViewerWindow(legacy,server.Invitation,0,()=>{});
                        viewer.ListAudioDevices=source=>new WindowsAudioDevice[0];
                        try
                        {
                            ShowForCheck(viewer);
                            DisplayToolbar(viewer);
                            AudioControl<Button>(viewer,"会话音频").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Require(!legacy.AudioSupported && !AudioControl<CheckBox>(viewer,"播放远端系统声音").IsEnabled &&
                                !AudioControl<CheckBox>(viewer,"将本机麦克风映射到远端应用").IsEnabled &&
                                AudioControl<TextBlock>(viewer,"收听状态").Text.Contains("1.10.0"),"older counterpart had actionable capture or lacked its version hint");
                        }
                        finally { viewer.Close(); }
                    }
                }
                finally { if(attached) Click(window,"Share"); window.Close(); }
            }
        }
        private static void ExerciseAudioPanel(ViewerWindow viewer,ViewerConnection client,ProbeAudioDevices local,ProbeAudioDevices host)
        {
            int choices=0,tones=0; string testedId=null; int testedVolume=0; var tone=new TestToneHandle();
            viewer.ListAudioDevices=source=>{
                Interlocked.Increment(ref choices);
                return new[]{new WindowsAudioDevice(source==WindowsAudioSource.System?"fixture-headphones":"fixture-mic","合成设备",true)};
            };
            viewer.PlayLocalTestTone=(id,volume,failed)=>{tones++;testedId=id;testedVolume=volume;return tone;};
            try
            {
                ShowForCheck(viewer);
                DisplayToolbar(viewer);
                // This window remains off-screen. Only the probe audio backend receives synthetic foreground changes.
                client.SetAudioWindow(IntPtr.Zero);
                var flags=BindingFlags.Instance|BindingFlags.NonPublic;
                var setForeground=typeof(ViewerWindow).GetMethod("UpdateAudioForeground",flags);
                var loseFocus=typeof(Window).GetMethod("OnDeactivated",flags);
                var sessionSwitch=typeof(ViewerWindow).GetMethod("AudioSessionSwitched",flags);
                PumpUntil(()=>Interlocked.Read(ref client.Frames)>0 && client.CanListen && client.CanMapMicrophone,"audio UI fixture not connected");
                var trigger=AudioControl<Button>(viewer,"会话音频");
                Require(trigger!=null && choices==0 && tones==0 && !client.WantsMicrophone,"device access before opening audio controls");
                trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var outputs=AudioControl<ComboBox>(viewer,"本机播放设备"); var inputs=AudioControl<ComboBox>(viewer,"本机麦克风");
                var volume=AudioControl<Slider>(viewer,"会话播放音量"); var test=AudioControl<Button>(viewer,"播放测试音");
                var microphone=AudioControl<CheckBox>(viewer,"将本机麦克风映射到远端应用");
                PumpUntil(()=>outputs.Items.Count==2 && inputs.Items.Count==2,"available audio endpoint choices not shown");
                outputs.SelectedIndex=1; inputs.SelectedIndex=1; volume.Value=37;
                setForeground.Invoke(viewer,new object[]{true});
                PumpUntil(()=>client.AudioListening && !client.LocalMicOn && local.ActiveOutputs(false)==1,"approved foreground playback or microphone default");
                ToggleCollaborationOption(microphone);
                PumpUntil(()=>client.LocalMicOn && host.ActiveOutputs(true)==1,"microphone checkbox did not reach the mapped input");
                var received=AudioControl<ProgressBar>(viewer,"收到的远端声音");
                var sent=AudioControl<ProgressBar>(viewer,"发送的麦克风");
                var pulse=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(35) };
                pulse.Tick+=(s,e)=>{
                    host.Active(WindowsAudioSource.System).Send(TestAudioPcm(2,71));
                    local.Active(WindowsAudioSource.Microphone).Send(TestAudioPcm(1,93));
                };
                pulse.Start();
                try { PumpUntil(()=>received.Value>0 && sent.Value>0,"separate live PCM meters did not update"); }
                finally { pulse.Stop(); }
                trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(received.Value==0 && sent.Value==0 && client.LocalMicOn && client.AudioListening,"collapsing meters disturbed audio");
                trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(tones==0 && client.WantsListening && client.WantsMicrophone,"opening controls or choosing endpoints played test sound");
                test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(tones==1 && testedVolume==37 && testedId=="fixture-headphones","test tone used wrong output or volume");
                loseFocus.Invoke(viewer,new object[]{EventArgs.Empty});
                PumpUntil(()=>!client.LocalMicOn && !client.AudioListening && local.ActiveCaptures(WindowsAudioSource.Microphone)==0 &&
                    local.ActiveOutputs(false)==0 && tone.Closed,"deactivating viewer retained local audio");
                Require(client.WantsMicrophone && client.WantsListening && trigger.Content.ToString().Contains("已暂停") &&
                    received.Value==0 && sent.Value==0,"background pause lost choices, status or zeroed meters");
                setForeground.Invoke(viewer,new object[]{true});
                PumpUntil(()=>client.LocalMicOn && client.AudioListening,"returning to session lost selected channels");
                viewer.WindowState=WindowState.Minimized;
                PumpUntil(()=>!client.LocalMicOn && !client.AudioListening,"minimized session retained audio");
                viewer.WindowState=WindowState.Normal; setForeground.Invoke(viewer,new object[]{true});
                PumpUntil(()=>client.LocalMicOn && client.AudioListening,"restoring viewer did not resume selected channels");
                sessionSwitch.Invoke(viewer,new object[]{null,new SessionSwitchEventArgs(SessionSwitchReason.SessionLock)});
                PumpUntil(()=>!client.LocalMicOn && !client.AudioListening,"locking session retained audio");
                sessionSwitch.Invoke(viewer,new object[]{null,new SessionSwitchEventArgs(SessionSwitchReason.SessionUnlock)});
                PumpUntil(()=>true,"drain the unlock notification on the off-screen dispatcher");
                setForeground.Invoke(viewer,new object[]{true});
                PumpUntil(()=>client.LocalMicOn && client.AudioListening,"unlock/foreground did not restore chosen channels");
                viewer.ListAudioDevices=source=>new WindowsAudioDevice[0];
                trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(()=>AudioControl<TextBlock>(viewer,"收听状态").Text.Contains("未找到本机播放设备") &&
                    AudioControl<TextBlock>(viewer,"麦克风映射状态").Text.Contains("未找到本机麦克风") && !test.IsEnabled,
                    "missing output or microphone lacked a reason");
            }
            finally { viewer.Close(); }
            PumpUntil(()=>local.ActiveCaptures(WindowsAudioSource.Microphone)==0 && local.ActiveOutputs(false)==0 && host.ActiveOutputs(true)==0,
                "closing viewer retained audio devices");
        }
    }
}
