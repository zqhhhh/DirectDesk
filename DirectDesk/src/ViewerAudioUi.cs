using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DirectDesk
{
    internal sealed partial class ViewerWindow
    {
        private sealed class AudioChoice
        {
            internal readonly string Id;
            private readonly string label;
            internal AudioChoice(string id,string label) { Id=id; this.label=label; }
            public override string ToString() { return label; }
        }

        private readonly Button audioButton = Ui.Button("音频  ▾");
        private readonly Border audioPanel = new Border { Visibility=Visibility.Collapsed };
        private readonly CheckBox listenAudio = new CheckBox { Content="播放远端系统声音" };
        private readonly CheckBox mapAudio = new CheckBox { Content="将本机麦克风映射到远端应用" };
        private readonly ComboBox audioOutput = new ComboBox(), audioInput = new ComboBox();
        private readonly Slider audioVolume = new Slider { Minimum=0,Maximum=100,Value=100,TickFrequency=1,IsSnapToTickEnabled=true,MinWidth=65,
            SmallChange=1,LargeChange=10,VerticalAlignment=VerticalAlignment.Center };
        private readonly TextBlock volumeCaption = new TextBlock { Text="100%",MinWidth=38,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center };
        private readonly TextBlock listeningStatus = new TextBlock(), mappingStatus = new TextBlock(), audioMessage = new TextBlock();
        private readonly ProgressBar remoteLevel=new ProgressBar(), microphoneLevel=new ProgressBar();
        private readonly DispatcherTimer audioMeters=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(140) };
        private readonly Button testAudio = Ui.Button("播放测试音");
        internal Func<WindowsAudioSource,WindowsAudioDevice[]> ListAudioDevices = WindowsAudio.Devices;
        internal Func<string,int,Action<string>,IDisposable> PlayLocalTestTone = WindowsAudio.TestTone;
        private string audioOutputId,audioInputId,localAudioMessage;
        private bool? audioOutputPresent,audioInputPresent;
        private bool drawingAudioUi,endedAudioUi,defaultAudioTried,foregroundAudio;
        private volatile bool audioLocked;
        private int audioDeviceRequest,outputEnumeration,inputEnumeration,audioRefreshQueued,testGeneration;
        private IDisposable testSound;

        private void BuildAudioUi(Panel toolbar,Panel bar)
        {
            AutomationProperties.SetName(audioButton,"会话音频");
            AutomationProperties.SetName(listenAudio,"播放远端系统声音");
            AutomationProperties.SetName(mapAudio,"将本机麦克风映射到远端应用");
            AutomationProperties.SetName(audioOutput,"本机播放设备");
            AutomationProperties.SetName(audioInput,"本机麦克风");
            AutomationProperties.SetName(audioVolume,"会话播放音量");
            AutomationProperties.SetName(testAudio,"播放测试音");
            AutomationProperties.SetName(listeningStatus,"收听状态");
            AutomationProperties.SetName(mappingStatus,"麦克风映射状态");
            var surfaceGrid = new Grid();
            surfaceGrid.ColumnDefinitions.Add(new ColumnDefinition());
            surfaceGrid.ColumnDefinitions.Add(new ColumnDefinition());
            surfaceGrid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            surfaceGrid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            var left = new StackPanel { Margin=new Thickness(0,0,10,0) };
            var right = new StackPanel { Margin=new Thickness(10,0,0,0) };
            surfaceGrid.Children.Add(left); Grid.SetColumn(right,1); surfaceGrid.Children.Add(right);
            left.Children.Add(listenAudio); right.Children.Add(mapAudio);
            AddAudioText(left,listeningStatus); AddAudioText(right,mappingStatus);
            AddAudioMeter(left,remoteLevel,"收到的远端声音"); AddAudioMeter(right,microphoneLevel,"发送的麦克风");
            audioMeters.Tick+=(s,e)=>UpdateAudioLevels();
            AddAudioSelector(left,"本机播放设备",audioOutput); AddAudioSelector(right,"本机麦克风",audioInput);
            var volume = new DockPanel { Margin=new Thickness(0,5,0,0) };
            DockPanel.SetDock(testAudio,Dock.Right); volume.Children.Add(testAudio);
            DockPanel.SetDock(volumeCaption,Dock.Right); volume.Children.Add(volumeCaption);
            var level = new TextBlock { Text="音量",Margin=new Thickness(0,0,7,0),VerticalAlignment=VerticalAlignment.Center };
            DockPanel.SetDock(level,Dock.Left); volume.Children.Add(level); volume.Children.Add(audioVolume); left.Children.Add(volume);
            AddAudioText(right,new TextBlock { Text="在远端会议或录音应用中选择 CABLE Output 作为麦克风。" });
            var footer = new StackPanel(); AddAudioText(footer,audioMessage);
            Grid.SetColumnSpan(footer,2); Grid.SetRow(footer,1); surfaceGrid.Children.Add(footer);
            audioPanel.Child=surfaceGrid; audioPanel.BorderBrush=Ui.Brush("LineBrush"); audioPanel.Background=Ui.Brush("PanelBrush");
            audioPanel.BorderThickness=new Thickness(1); audioPanel.CornerRadius=new CornerRadius(6);
            audioPanel.Margin=new Thickness(0,4,1,3); audioPanel.Padding=new Thickness(12,9,12,7);
            toolbar.Children.Add(audioButton); bar.Children.Add(audioPanel);
            audioButton.Click += (s,e) => {
                bool opening=audioPanel.Visibility!=Visibility.Visible;
                audioPanel.Visibility=opening ? Visibility.Visible : Visibility.Collapsed;
                if (opening)
                {
                    EndCanvasInput(); audioButton.Focus();
                    int request=++audioDeviceRequest;
                    ReadAudioDevices(audioOutput,WindowsAudioSource.System,request);
                    if (session.CanMapMicrophone) ReadAudioDevices(audioInput,WindowsAudioSource.Microphone,request);
                }
                else audioDeviceRequest++;
                DrawAudioUi();
            };
            audioOutput.DropDownOpened += (s,e) => ReadAudioDevices(audioOutput,WindowsAudioSource.System,audioDeviceRequest);
            audioInput.DropDownOpened += (s,e) => ReadAudioDevices(audioInput,WindowsAudioSource.Microphone,audioDeviceRequest);
            audioOutput.SelectionChanged += (s,e) => ChooseAudioDevice(audioOutput,false);
            audioInput.SelectionChanged += (s,e) => ChooseAudioDevice(audioInput,true);
            listenAudio.Checked += (s,e) => SelectAudio(false); listenAudio.Unchecked += (s,e) => SelectAudio(false);
            mapAudio.Checked += (s,e) => SelectAudio(true); mapAudio.Unchecked += (s,e) => SelectAudio(true);
            audioVolume.ValueChanged += (s,e) => {
                int value=(int)Math.Round(e.NewValue); volumeCaption.Text=value+"%";
                RunAudioAction(()=>session.SetAudioVolume(value));
            };
            testAudio.Click += (s,e) => PlayAudioTest();
            SourceInitialized += (s,e) => session.SetAudioWindow(new WindowInteropHelper(this).Handle);
            Activated += (s,e) => DisplayAudioActivation(IsActive);
            Deactivated += (s,e) => DisplayAudioActivation(false);
            StateChanged += (s,e) => DisplayAudioActivation(IsActive);
            IsVisibleChanged += (s,e) => DisplayAudioActivation(IsActive);
            Closing += (s,e) => UpdateAudioForeground(false);
            Closed += (s,e) => CloseAudioUi();
            SystemEvents.SessionSwitch += AudioSessionSwitched;
            session.AudioChanged += RemoteAudioChanged;
            DrawAudioUi();
        }

        private void AddAudioText(Panel panel,TextBlock text)
        {
            text.Foreground=Ui.Brush("MutedBrush"); text.FontSize=12; text.TextWrapping=TextWrapping.Wrap;
            text.Margin=new Thickness(0,3,0,2); panel.Children.Add(text);
        }
        private void AddAudioSelector(Panel panel,string label,ComboBox selector)
        {
            AddAudioText(panel,new TextBlock { Text=label });
            selector.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            selector.Items.Add(new AudioChoice(null,"Windows 默认设备")); selector.SelectedIndex=0;
            panel.Children.Add(selector);
        }
        private void AddAudioMeter(Panel panel,ProgressBar meter,string label)
        {
            var row=new DockPanel { Margin=new Thickness(0,3,0,2) };
            var caption=new TextBlock { Text=label,FontSize=12,Foreground=Ui.Brush("MutedBrush"),Margin=new Thickness(0,0,8,0) };
            DockPanel.SetDock(caption,Dock.Left); row.Children.Add(caption);
            meter.Maximum=100; meter.Height=6; meter.Foreground=Ui.Brush("SilverBrush");
            meter.Background=Ui.Brush("FieldBrush"); meter.VerticalAlignment=VerticalAlignment.Center;
            AutomationProperties.SetName(meter,label); row.Children.Add(meter); panel.Children.Add(row);
        }
        private void UpdateAudioLevels()
        {
            bool visible=foregroundAudio && !endedAudioUi && audioPanel.IsVisible;
            bool receive=visible && session.AudioListening,send=visible && session.LocalMicOn;
            remoteLevel.Value=receive ? Math.Max(0,Math.Min(100,session.RemoteAudioPeak)) : 0;
            microphoneLevel.Value=send ? Math.Max(0,Math.Min(100,session.MicrophonePeak)) : 0;
            if (receive || send) { if (!audioMeters.IsEnabled) audioMeters.Start(); }
            else audioMeters.Stop();
        }
        private async void ReadAudioDevices(ComboBox box,WindowsAudioSource source,int request)
        {
            if (endedAudioUi || audioPanel.Visibility!=Visibility.Visible) return;
            bool microphone=source==WindowsAudioSource.Microphone;
            int enumeration=microphone ? ++inputEnumeration : ++outputEnumeration;
            try
            {
                var devices=await Task.Run(()=>ListAudioDevices(source)).ConfigureAwait(false);
                Post(()=>{
                    if (endedAudioUi || request!=audioDeviceRequest || audioPanel.Visibility!=Visibility.Visible ||
                        enumeration!=(microphone ? inputEnumeration : outputEnumeration)) return;
                    if (microphone) audioInputPresent=devices.Length!=0; else audioOutputPresent=devices.Length!=0;
                    string selected=microphone ? audioInputId : audioOutputId;
                    var list=new List<AudioChoice> { new AudioChoice(null,"Windows 默认设备") };
                    foreach (var device in devices) list.Add(new AudioChoice(device.Id,device.Name+(device.IsDefault ? "（默认）" : "")));
                    var choice=list.FirstOrDefault(d=>d.Id==selected);
                    if (choice==null) { choice=new AudioChoice(selected,"已选设备已断开"); list.Add(choice); }
                    drawingAudioUi=true;
                    try { box.Items.Clear(); foreach(var item in list) box.Items.Add(item); box.SelectedItem=choice; }
                    finally { drawingAudioUi=false; }
                    DrawAudioUi();
                });
            }
            catch (Exception ex)
            {
                Post(()=>{
                    if (endedAudioUi || request!=audioDeviceRequest || enumeration!=(microphone ? inputEnumeration : outputEnumeration)) return;
                    localAudioMessage="读取本机音频设备失败。"+Ui.Error(ex); DrawAudioUi();
                });
            }
        }
        private void ChooseAudioDevice(ComboBox box,bool microphone)
        {
            var choice=box.SelectedItem as AudioChoice;
            if (drawingAudioUi || endedAudioUi || choice==null || choice.Id==(microphone ? audioInputId : audioOutputId)) return;
            if (microphone) { audioInputId=choice.Id; RunAudioAction(()=>session.SetAudioInput(choice.Id)); }
            else { StopAudioTest(); audioOutputId=choice.Id; RunAudioAction(()=>session.SetAudioOutput(choice.Id)); }
        }
        private void SelectAudio(bool microphone)
        {
            if (drawingAudioUi || endedAudioUi) return;
            localAudioMessage=null;
            if (microphone) RunAudioAction(()=>session.SetMicrophone(mapAudio.IsChecked==true));
            else { defaultAudioTried=true; RunAudioAction(()=>session.SetListening(listenAudio.IsChecked==true)); }
        }
        private void RunAudioAction(Action action)
        {
            try { action(); }
            catch (Exception ex) { localAudioMessage=Ui.Error(ex); }
            DrawAudioUi();
        }
        private void PlayAudioTest()
        {
            if (!foregroundAudio || endedAudioUi) return;
            StopAudioTest();
            int generation=testGeneration;
            RunAudioAction(()=>{
                localAudioMessage=null;
                testSound=PlayLocalTestTone(audioOutputId,(int)Math.Round(audioVolume.Value),error=>Post(()=>{
                    if (generation==testGeneration && !endedAudioUi) { localAudioMessage=error; DrawAudioUi(); }
                }));
            });
        }
        private void StopAudioTest()
        {
            testGeneration++;
            var tone=testSound; testSound=null; if(tone!=null) tone.Dispose();
        }
        private void AudioSessionSwitched(object sender,SessionSwitchEventArgs e)
        {
            switch (e.Reason)
            {
                case SessionSwitchReason.SessionLock: case SessionSwitchReason.SessionLogoff:
                case SessionSwitchReason.ConsoleDisconnect: case SessionSwitchReason.RemoteDisconnect:
                    audioLocked=true; session.SetAudioForeground(false); break;
                case SessionSwitchReason.SessionUnlock: case SessionSwitchReason.ConsoleConnect: case SessionSwitchReason.RemoteConnect:
                    audioLocked=false; break;
                default: return;
            }
            Post(()=>UpdateAudioForeground(DisplayWindowActive(this) || DisplayWindowActive(secondDisplayWindow)));
        }
        private static bool DisplayWindowActive(Window window)
        { return window!=null && window.IsVisible && window.IsActive && window.WindowState!=WindowState.Minimized; }
        private void DisplayAudioActivation(bool active)
        {
            if (active || secondDisplayWindow==null) { UpdateAudioForeground(active); return; }
            // WPF deactivates the old display before activating the new one. Each audio sample still checks the native foreground window.
            Post(()=>UpdateAudioForeground(DisplayWindowActive(this) || DisplayWindowActive(secondDisplayWindow)));
        }
        private void BindSecondDisplayAudio(Window window)
        {
            window.SourceInitialized+=(s,e)=>session.SetSecondAudioWindow(new WindowInteropHelper(window).Handle);
            window.Activated+=(s,e)=>DisplayAudioActivation(true);
            window.Deactivated+=(s,e)=>DisplayAudioActivation(false);
            window.IsVisibleChanged+=(s,e)=>DisplayAudioActivation(DisplayWindowActive(window));
            window.StateChanged+=(s,e)=>DisplayAudioActivation(DisplayWindowActive(window));
            window.Closed+=(s,e)=>{
                session.SetSecondAudioWindow(IntPtr.Zero);
                Post(()=>UpdateAudioForeground(DisplayWindowActive(this)));
            };
        }
        private void UpdateAudioForeground(bool active)
        {
            if (endedAudioUi) return;
            bool visible=IsVisible && WindowState!=WindowState.Minimized ||
                secondDisplayWindow!=null && secondDisplayWindow.IsVisible && secondDisplayWindow.WindowState!=WindowState.Minimized;
            bool foreground=active && visible && !audioLocked && online && !closing;
            if (!foreground) StopAudioTest();
            foregroundAudio=foreground;
            session.SetAudioForeground(foreground);
            StartDefaultAudio();
            DrawAudioUi();
        }
        private void StartDefaultAudio()
        {
            if (defaultAudioTried || !foregroundAudio || !session.CanListen || endedAudioUi) return;
            defaultAudioTried=true;
            try { session.SetListening(true); }
            catch (Exception ex) { localAudioMessage=Ui.Error(ex); }
        }
        private void RemoteAudioChanged()
        {
            if (Interlocked.Exchange(ref audioRefreshQueued,1)!=0) return;
            Post(()=>{
                Interlocked.Exchange(ref audioRefreshQueued,0);
                if (!endedAudioUi) { StartDefaultAudio(); DrawAudioUi(); }
            });
        }
        private void DrawAudioUi()
        {
            if (drawingAudioUi) return;
            drawingAudioUi=true;
            try
            {
                bool supported=!endedAudioUi && session.AudioSupported;
                bool listen=session.WantsListening, mic=session.WantsMicrophone;
                listenAudio.IsChecked=listen; mapAudio.IsChecked=mic;
                listenAudio.IsEnabled=supported && session.CanListen && (audioOutputPresent!=false || listen);
                mapAudio.IsEnabled=supported && session.CanMapMicrophone && (audioInputPresent!=false || mic);
                audioOutput.IsEnabled=audioVolume.IsEnabled=!endedAudioUi;
                audioInput.IsEnabled=supported && session.CanMapMicrophone;
                testAudio.IsEnabled=!endedAudioUi && foregroundAudio && audioOutputPresent!=false;
                audioButton.IsEnabled=!endedAudioUi;
                audioButton.Content=(session.LocalMicOn && foregroundAudio ? "音频 · 麦克风映射中" : session.AudioListening && foregroundAudio ? "音频 · 收听中" :
                    (listen || mic) && !foregroundAudio ? "音频 · 已暂停" : "音频")+(audioPanel.Visibility==Visibility.Visible ? "  ▴" : "  ▾");
                string pause="音频已暂停，回到远程窗口后恢复。";
                listeningStatus.Text=!supported ? "对端未提供会话音频。两端需使用 1.10.0 或更新版本。" :
                    !session.CanListen ? "本次连接未获准收听。被控端开启共享系统声音后，重新连接以申请。" :
                    audioOutputPresent==false ? "未找到本机播放设备，可连接耳机或音箱后重新展开音频。" :
                    listen && !foregroundAudio ? pause : session.AudioListening ? "正在播放远端电脑的系统声音。" :
                    listen ? "正在连接音频输出。" : "远端系统声音已关闭。";
                mappingStatus.Text=!supported ? "当前连接不支持麦克风映射。" :
                    !session.CanMapMicrophone ? (session.CanControl ? "本次连接未获准映射。被控端开启映射后，重新连接以申请。" : "麦克风映射需要远程控制或协作，并获准操作键鼠。") :
                    audioInputPresent==false ? "未找到本机麦克风，可连接后重新展开音频。" :
                    mic && !foregroundAudio ? pause : session.LocalMicOn ? "本机麦克风正在作为远端应用的输入。" :
                    mic ? "正在连接远端虚拟输入。" : "本机麦克风已关闭。";
                audioMessage.Text=string.Join("  ",new[]{session.AudioMessage,localAudioMessage}.Where(s=>!string.IsNullOrWhiteSpace(s)).Distinct());
                audioMessage.Visibility=audioMessage.Text.Length==0 ? Visibility.Collapsed : Visibility.Visible;
                UpdateAudioLevels();
            }
            finally { drawingAudioUi=false; }
        }
        private void CloseAudioUi()
        {
            if (endedAudioUi) return;
            endedAudioUi=true; foregroundAudio=false; audioDeviceRequest++;
            session.AudioChanged-=RemoteAudioChanged; SystemEvents.SessionSwitch-=AudioSessionSwitched;
            session.SetAudioForeground(false); StopAudioTest();
            audioMeters.Stop(); remoteLevel.Value=microphoneLevel.Value=0;
            audioPanel.Visibility=Visibility.Collapsed; audioButton.IsEnabled=false;
        }
    }
}
