using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;

namespace DirectDesk
{
    internal sealed partial class HostService
    {
        private readonly SessionAudioDevices audioDevices;
        private readonly SharedSystemAudio systemOutput;
        private sealed class AudioPeer
        {
            internal readonly byte[] Ticket=Pairing.RandomBytes(32);
            internal volatile TcpClient Socket;
            internal volatile AudioMedia Active;
            internal int Generation;
            internal void Stop()
            {
                var old=Socket; Socket=null; Active=AudioMedia.None;
                AudioMediaRules.Close(old);
            }
        }
        internal bool AllowSystemAudio { get { lock(gate) return exchange.AllowSystemAudio; } }
        internal bool AllowMicrophoneMapping { get { lock(gate) return exchange.AllowMicrophoneMapping; } }
        internal void SetAudioPolicy(bool system,bool map)
        {
            lock(gate)
            {
                if(stopped || (system==exchange.AllowSystemAudio && map==exchange.AllowMicrophoneMapping)) return;
                exchange.AllowSystemAudio=system; exchange.AllowMicrophoneMapping=map;
                foreach(var peer in active)
                {
                    if(peer.Audio==null) continue;
                    if(!system) peer.Access&=~ShareAccess.SystemAudio;
                    if(!map) peer.Access&=~ShareAccess.MicrophoneMapping;
                    if((peer.Audio.Active & ~GetAudioPolicy(peer))!=0) peer.Audio.Stop();
                }
            }
            Signal();
        }
        private AudioMedia GetAudioPolicy(PeerSession peer)
        {
            lock(gate)
            {
                if(stopped || peer.Closing || peer.Audio==null) return AudioMedia.None;
                AudioMedia result=AudioMedia.None;
                if(exchange.AllowSystemAudio && (peer.Access & ShareAccess.SystemAudio)!=0) result|=AudioMedia.System;
                if(exchange.AllowMicrophoneMapping && (peer.Access & ShareAccess.MicrophoneMapping)!=0) result|=AudioMedia.Microphone;
                return result;
            }
        }
        private string MemberAudioStatus(PeerSession peer)
        {
            if(peer.Audio==null) return "";
            AudioMedia activeAudio=peer.Audio.Active;
            AudioMedia allowed=GetAudioPolicy(peer);
            var status=new System.Collections.Generic.List<string>();
            if((activeAudio&AudioMedia.System)!=0) status.Add("正在听系统声音");
            else if((allowed&AudioMedia.System)!=0) status.Add("可听系统声音");
            if((activeAudio&AudioMedia.Microphone)!=0) status.Add("正在映射麦克风");
            else if((allowed&AudioMedia.Microphone)!=0) status.Add("可映射麦克风");
            return string.Join(" · ",status);
        }
        private void ServeAudio(TcpClient socket,Wire wire,byte[] request)
        {
            Packet.Check(request.Length==37);
            var key=new byte[32]; Buffer.BlockCopy(request,0,key,0,key.Length);
            int generation=BitConverter.ToInt32(request,32);
            var desired=(AudioMedia)request[36]; Packet.Check(generation>0 && desired!=AudioMedia.None && AudioMediaRules.Valid(desired));
            PeerSession peer; AudioMedia agreed;
            string reason="";
            lock(gate)
            {
                peer=active.FirstOrDefault(p=>p.Audio!=null && !p.Closing && Link.Matches(p.Audio.Ticket,key));
                if(stopped || peer==null || generation<=peer.Audio.Generation || (exchange.DesktopUnlocked!=null && !exchange.DesktopUnlocked()))
                { wire.Error("音频连接已结束，请重新连接。"); return; }
                agreed=desired & GetAudioPolicy(peer);
                if(agreed!=desired) reason="被控端未授予本次音频权限。";
                if((agreed & AudioMedia.Microphone)!=0 && active.Any(p=>p!=peer && p.Audio!=null && (p.Audio.Active & AudioMedia.Microphone)!=0))
                { agreed&=~AudioMedia.Microphone; reason="远端应用的麦克风输入正由另一位成员占用。"; }
                peer.Audio.Stop(); peer.Audio.Generation=generation;
                peer.Audio.Socket=socket; peer.Audio.Active=agreed;
            }
            var state=peer.Audio;
            Func<bool> current=()=>state.Socket==socket && (exchange.DesktopUnlocked==null || exchange.DesktopUnlocked());
            IAudioOutput mapped=null; IDisposable source=null; AudioStream media=null;
            try
            {
                string bridge=null;
                if((agreed&AudioMedia.Microphone)!=0)
                {
                    try { bridge=audioDevices.Bridge(); } catch(Exception error) { reason=Ui.Error(error); }
                    if(string.IsNullOrEmpty(bridge))
                    {
                        agreed&=~AudioMedia.Microphone;
                        if(reason.Length==0) reason="被控端没有已就绪的 VB-CABLE 虚拟输入。安装后，在远端应用选择 CABLE Output。";
                    }
                }
                lock(gate)
                {
                    if(state.Socket!=socket) return;
                    agreed&=GetAudioPolicy(peer); state.Active=agreed;
                }
                socket.NoDelay=true; socket.SendBufferSize=8192; socket.ReceiveBufferSize=8192;
                socket.SendTimeout=3500; socket.ReceiveTimeout=0;
                wire.Send(Kind.AudioReady,AudioMediaRules.Status(agreed,reason));
                Signal();
                if(agreed==AudioMedia.None) return;
                media=new AudioStream(socket,wire,true,current);
                Action<AudioMedia,string> stopDirection=(direction,why)=>{
                    lock(gate) { if(state.Socket!=socket || (state.Active&direction)==0) return; state.Active&=~direction; }
                    media.NotifyFailure(direction,why); Signal();
                };
                if((agreed&AudioMedia.Microphone)!=0)
                {
                    try { mapped=audioDevices.Mapped(bridge,why=>stopDirection(AudioMedia.Microphone,why)); }
                    catch(Exception error) { stopDirection(AudioMedia.Microphone,Ui.Error(error)); }
                }
                if((agreed&AudioMedia.System)!=0)
                {
                    try { source=systemOutput.Subscribe(pcm=>{ if((state.Active&AudioMedia.System)!=0) media.Push(pcm); },
                        why=>stopDirection(AudioMedia.System,why)); }
                    catch(Exception error) { stopDirection(AudioMedia.System,Ui.Error(error)); }
                }
                media.Read(pcm=>{
                    Packet.Check((agreed&AudioMedia.Microphone)!=0);
                    if(mapped!=null && (state.Active&AudioMedia.Microphone)!=0 && current()) mapped.Write(pcm);
                }, (direction,why)=>{
                    lock(gate) { if(state.Socket!=socket) return; state.Active&=~direction; }
                    if(direction==AudioMedia.System && source!=null) { source.Dispose(); source=null; }
                    if(direction==AudioMedia.Microphone && mapped!=null) { mapped.Dispose(); mapped=null; }
                    Signal();
                });
            }
            finally
            {
                lock(gate) { if(state.Socket==socket) state.Stop(); }
                if(media!=null) media.Dispose();
                if(source!=null) source.Dispose();
                if(mapped!=null) mapped.Dispose();
                Signal();
            }
        }
    }
}
