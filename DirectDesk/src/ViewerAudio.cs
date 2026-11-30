using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace DirectDesk
{
    internal sealed partial class ViewerConnection
    {
        private sealed class AudioRun
        {
            internal readonly TcpClient Socket=new TcpClient(AddressFamily.InterNetwork);
            internal readonly int Generation;
            internal readonly string OutputId, InputId;
            internal readonly AudioMedia Requested;
            internal volatile AudioMedia Effective;
            internal volatile AudioMedia Active;
            internal volatile bool Cancelled;
            internal volatile int SpeakerLevel,SpeakerTick,MicLevel,MicTick;
            private readonly object devicesGate=new object();
            private IAudioOutput speaker;
            private IDisposable microphone;
            internal AudioRun(int generation,AudioMedia flags,string output,string input)
            { Generation=generation; Requested=Effective=flags; OutputId=output; InputId=input; }
            internal void Own(IAudioOutput output,IDisposable input)
            {
                lock(devicesGate)
                {
                    if(!Cancelled)
                    {
                        if(output!=null && (Effective&AudioMedia.System)!=0) { speaker=output; output=null; }
                        if(input!=null && (Effective&AudioMedia.Microphone)!=0) { microphone=input; input=null; }
                    }
                }
                if(input!=null) input.Dispose();
                if(output!=null) output.Dispose();
            }
            internal void SetVolume(int value) { lock(devicesGate) if(speaker!=null) speaker.Volume=value; }
            internal void Write(byte[] samples) { lock(devicesGate) if(!Cancelled && speaker!=null) speaker.Write(samples); }
            internal void Release(AudioMedia direction)
            {
                IDisposable input=null,output=null;
                lock(devicesGate)
                {
                    if((direction&AudioMedia.Microphone)!=0) { input=microphone; microphone=null; }
                    if((direction&AudioMedia.System)!=0) { output=speaker; speaker=null; }
                }
                if(input!=null) input.Dispose();
                if(output!=null) output.Dispose();
            }
            internal void Stop()
            {
                Cancelled=true; AudioMediaRules.Close(Socket); Release(AudioMedia.System|AudioMedia.Microphone);
            }
        }
        private readonly object audioGate=new object();
        private readonly SessionAudioDevices audioDevices;
        private Link audioInvite;
        private byte[] audioTicket;
        private AudioRun audioRun;
        private AudioMedia audioPolicy,wantedAudio;
        private string audioOutput,audioInput,audioMessage="";
        private int audioVolume=100,audioGeneration,audioRetries;
        private bool audioForeground;
        private IntPtr audioWindow, secondAudioWindow;
        [DllImport("user32.dll",EntryPoint="GetForegroundWindow")] private static extern IntPtr AudioForegroundWindow();
        internal bool AudioSupported { get { lock(audioGate) return audioTicket!=null; } }
        internal bool CanListen { get { lock(audioGate) return (audioPolicy&AudioMedia.System)!=0; } }
        internal bool CanMapMicrophone { get { lock(audioGate) return (audioPolicy&AudioMedia.Microphone)!=0; } }
        internal bool WantsListening { get { lock(audioGate) return (wantedAudio&AudioMedia.System)!=0; } }
        internal bool WantsMicrophone { get { lock(audioGate) return (wantedAudio&AudioMedia.Microphone)!=0; } }
        internal bool AudioListening { get { lock(audioGate) return audioRun!=null && (audioRun.Active&AudioMedia.System)!=0; } }
        internal bool LocalMicOn { get { lock(audioGate) return audioRun!=null && (audioRun.Active&AudioMedia.Microphone)!=0; } }
        internal int RemoteAudioPeak { get { return Peak(AudioMedia.System); } }
        internal int MicrophonePeak { get { return Peak(AudioMedia.Microphone); } }
        private int Peak(AudioMedia direction)
        {
            lock(audioGate)
            {
                var run=audioRun;
                if(run==null || !Current(run) || (run.Active&direction)==0) return 0;
                bool mic=direction==AudioMedia.Microphone;
                return unchecked((uint)(Environment.TickCount-(mic ? run.MicTick : run.SpeakerTick)))<260 ? (mic ? run.MicLevel : run.SpeakerLevel) : 0;
            }
        }
        internal string AudioMessage { get { lock(audioGate) return audioMessage; } }
        internal event Action AudioChanged;
        private void SignalAudio() { var handler=AudioChanged; if(handler!=null) handler(); }
        private void SetAudioWelcome(Link invite,AudioMedia policy,byte[] ticket)
        {
            Packet.Check(ticket.Length==32 && AudioMediaRules.Valid(policy) && (CanControl || (policy&AudioMedia.Microphone)==0));
            lock(audioGate) { audioInvite=invite; audioTicket=ticket; audioPolicy=policy; }
        }
        private void UpdateAudioPolicy(AudioMedia policy)
        {
            Packet.Check(AudioMediaRules.Valid(policy) && (CanControl || (policy&AudioMedia.Microphone)==0));
            lock(audioGate)
            {
                if(audioPolicy==policy) return;
                audioPolicy=policy; wantedAudio&=policy;
                audioMessage="被控端已更新本次连接的音频权限。";
            }
            RefreshAudio();
        }
        internal void SetListening(bool on) { SelectAudio(AudioMedia.System,on); }
        internal void SetMicrophone(bool on) { SelectAudio(AudioMedia.Microphone,on); }
        private void SelectAudio(AudioMedia flag,bool on)
        {
            lock(audioGate)
            {
                if(on && (audioPolicy&flag)==0) return;
                var change=on ? wantedAudio|flag : wantedAudio&~flag;
                if(wantedAudio==change) return;
                wantedAudio=change; audioMessage=""; audioRetries=0;
            }
            RefreshAudio();
        }
        internal void SetAudioWindow(IntPtr window) { Interlocked.Exchange(ref audioWindow,window); }
        internal void SetSecondAudioWindow(IntPtr window) { Interlocked.Exchange(ref secondAudioWindow,window); }
        internal void SetAudioForeground(bool active)
        {
            lock(audioGate) { if(audioForeground==active) return; audioForeground=active; audioRetries=0; }
            RefreshAudio();
        }
        internal void SetAudioInput(string id)
        {
            lock(audioGate) { if(audioInput==id) return; audioInput=id; }
            RefreshAudio();
        }
        internal void SetAudioOutput(string id)
        {
            lock(audioGate) { if(audioOutput==id) return; audioOutput=id; }
            RefreshAudio();
        }
        internal void SetAudioVolume(int percent)
        {
            AudioRun run; int volume=Math.Max(0,Math.Min(100,percent));
            lock(audioGate) { audioVolume=volume; run=audioRun; }
            if(run!=null) run.SetVolume(volume);
        }
        private bool InAudioWindow()
        {
            var main = Interlocked.CompareExchange(ref audioWindow,IntPtr.Zero,IntPtr.Zero);
            var second = Interlocked.CompareExchange(ref secondAudioWindow,IntPtr.Zero,IntPtr.Zero);
            if (main==IntPtr.Zero && second==IntPtr.Zero) return true;
            var foreground=AudioForegroundWindow();
            return foreground!=IntPtr.Zero && (foreground==main || foreground==second);
        }
        private bool Current(AudioRun run)
        { return !run.Cancelled && !closed && InAudioWindow(); }
        private void RefreshAudio()
        {
            AudioRun old,next=null;
            lock(audioGate)
            {
                AudioMedia desired=audioForeground && !closed && audioTicket!=null ? wantedAudio&audioPolicy : AudioMedia.None;
                old=audioRun;
                if(old!=null && !old.Cancelled && desired==old.Effective && old.InputId==audioInput && old.OutputId==audioOutput) return;
                if(old!=null) old.Cancelled=true;
                if(desired!=AudioMedia.None) next=new AudioRun(++audioGeneration,desired,audioOutput,audioInput);
                audioRun=next;
            }
            if(old!=null) old.Stop();
            if(next!=null) HostService.StartThread(()=>RunAudio(next),"DirectDesk session audio");
            SignalAudio();
        }
        private void CloseSessionAudio()
        {
            lock(audioGate) { wantedAudio=AudioMedia.None; audioForeground=false; }
            RefreshAudio();
        }
        private void AudioFailed(AudioRun run,AudioMedia direction,string reason)
        {
            lock(audioGate)
            {
                if(audioRun!=run || run.Cancelled) return;
                run.Active&=~direction; run.Effective&=~direction; wantedAudio&=~direction; audioMessage=reason;
            }
            run.Release(direction);
            if(run.Effective==AudioMedia.None) AudioMediaRules.Close(run.Socket);
            SignalAudio();
        }
        private void RunAudio(AudioRun run)
        {
            AudioStream media=null; int retryDelay=0;
            try
            {
                if(!Current(run)) return;
                var socket=run.Socket;
                socket.NoDelay=true; socket.SendBufferSize=8192; socket.ReceiveBufferSize=8192;
                using(var tls=Transport.Connect(socket,audioInvite))
                {
                    var wire=new Wire(tls);
                    wire.Send(Kind.AudioHello,Packet.Make(w=>{ w.Write(audioTicket); w.Write(run.Generation); w.Write((byte)run.Requested); }));
                    var reply=Transport.Expect(wire,Kind.AudioReady,1024);
                    string message; AudioMedia agreed=AudioMediaRules.ReadStatus(reply.Data,out message);
                    Packet.Check((agreed&~run.Requested)==0);
                    lock(audioGate)
                    {
                        if(audioRun!=run || !Current(run)) return;
                        run.Effective=agreed; wantedAudio&=~(run.Requested&~agreed); audioMessage=message;
                    }
                    if(agreed==AudioMedia.None) { SignalAudio(); return; }
                    socket.SendTimeout=3500; socket.ReceiveTimeout=0;
                    media=new AudioStream(socket,wire,false,()=>Current(run));
                    Action<AudioMedia,string> localFailure=(direction,why)=>{
                        if(run.Cancelled) return;
                        AudioFailed(run,direction,why); media.NotifyFailure(direction,why);
                    };
                    if((agreed&AudioMedia.System)!=0 && Current(run))
                    {
                        try
                        {
                            var speaker=audioDevices.Speaker(run.OutputId,why=>localFailure(AudioMedia.System,why));
                            run.Own(speaker,null); run.SetVolume(Volatile.Read(ref audioVolume));
                        }
                        catch(Exception error) { localFailure(AudioMedia.System,Ui.Error(error)); }
                    }
                    if((agreed&AudioMedia.Microphone)!=0 && Current(run))
                    {
                        try
                        {
                            var mic=audioDevices.Capture(WindowsAudioSource.Microphone,run.InputId,
                                pcm=>{
                                    if((run.Active&AudioMedia.Microphone)==0 || !Current(run)) return;
                                    run.MicLevel=WindowsAudioSamples.LevelAndVolume(pcm,pcm.Length,100); run.MicTick=Environment.TickCount;
                                    media.Push(pcm);
                                },why=>localFailure(AudioMedia.Microphone,why));
                            run.Own(null,mic);
                        }
                        catch(Exception error) { localFailure(AudioMedia.Microphone,Ui.Error(error)); }
                    }
                    lock(audioGate) { if(run.Cancelled) return; run.Active=agreed&wantedAudio; }
                    SignalAudio();
                    if(run.Active==AudioMedia.None) return;
                    media.Read(pcm=>{
                        Packet.Check((agreed&AudioMedia.System)!=0);
                        if((run.Active&AudioMedia.System)!=0 && Current(run))
                        {
                            run.SpeakerLevel=WindowsAudioSamples.LevelAndVolume(pcm,pcm.Length,100); run.SpeakerTick=Environment.TickCount;
                            run.Write(pcm);
                        }
                    },(direction,why)=>AudioFailed(run,direction,why));
                }
            }
            catch(Exception error)
            {
                lock(audioGate)
                {
                    if(!run.Cancelled && audioRun==run && !closed && run.Effective!=AudioMedia.None)
                    {
                        bool temporary=error is IOException || error is SocketException || error is TimeoutException;
                        if(temporary && audioForeground && audioRetries<2)
                        {
                            retryDelay=450*(++audioRetries); audioMessage="音频连接中断，正在重新连接。";
                        }
                        else { wantedAudio&=~run.Effective; audioMessage="音频通道已停止，可在音频面板重新开启。" + Ui.Error(error); }
                    }
                }
            }
            finally
            {
                bool changed;
                lock(audioGate)
                {
                    changed=audioRun==run;
                    if(changed) audioRun=null;
                    run.Active=AudioMedia.None; run.Cancelled=true;
                }
                if(media!=null) media.Dispose(); run.Stop();
                if(changed) SignalAudio();
            }
            if(retryDelay!=0)
            {
                System.Threading.Tasks.Task.Delay(retryDelay).ContinueWith(_=>{
                    lock(audioGate)
                        if(closed || !audioForeground || audioGeneration!=run.Generation || audioRun!=null || wantedAudio==AudioMedia.None) return;
                    RefreshAudio();
                });
            }
        }
    }
}
