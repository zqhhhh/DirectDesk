using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DirectDesk
{
    [Flags]
    internal enum AudioMedia : byte { None=0, System=1, Microphone=2 }

    internal static class AudioMediaRules
    {
        internal const int StereoBytes=3840, MonoBytes=1920; // 20 ms at 48 kHz, signed 16-bit PCM.
        internal static bool SessionModeAllowed(SessionMode mode)
        { return mode==SessionMode.Desktop || mode==SessionMode.Watch || mode==SessionMode.Collaborate; }
        internal static bool Valid(AudioMedia flags) { return (flags & ~(AudioMedia.System|AudioMedia.Microphone))==0; }
        internal static byte[] Status(AudioMedia flags,string message)
        {
            string text=message ?? "";
            if(text.Length>240) text=text.Substring(0,240);
            return Packet.Make(w=>{ w.Write((byte)flags); w.Write(text); });
        }
        internal static AudioMedia ReadStatus(byte[] data,out string message)
        {
            using(var r=Packet.Reader(data))
            {
                var flags=(AudioMedia)r.ReadByte(); message=r.ReadString();
                Packet.Check(Valid(flags) && message.Length<=240 && r.BaseStream.Position==data.Length);
                return flags;
            }
        }
        internal static void Close(TcpClient socket)
        {
            if(socket==null) return;
            try { var handle=socket.Client; if(handle!=null) handle.LingerState=new LingerOption(true,0); } catch(ObjectDisposedException) {} catch(SocketException) {}
            socket.Close();
        }
    }
    internal interface IAudioOutput : IDisposable { int Volume {get;set;} void Write(byte[] pcm); }

    internal class SessionAudioDevices
    {
        private sealed class Sink : IAudioOutput
        {
            private readonly WindowsAudioPlayback playback;
            internal Sink(WindowsAudioPlayback player) { playback=player; }
            public int Volume {get {return playback.Volume;} set {playback.Volume=value;} }
            public void Write(byte[] pcm) { playback.Write(pcm); }
            public void Dispose() { playback.Dispose(); }
        }
        internal virtual IDisposable Capture(WindowsAudioSource source,string device,Action<byte[]> frames,Action<string> failed)
        { return WindowsAudio.Capture(source,device,frames,failed); }
        internal virtual IAudioOutput Speaker(string id,Action<string> failed) { return new Sink(WindowsAudio.Play(2,id,false,failed)); }
        internal virtual string Bridge() { return WindowsAudio.MicrophoneBridge(); }
        internal virtual IAudioOutput Mapped(string id,Action<string> failed) { return new Sink(WindowsAudio.PlayMappedMicrophone(id,failed)); }
    }

    // All authorized listeners share one loopback capture. Its last subscription owns its lifetime.
    internal sealed class SharedSystemAudio
    {
        private sealed class Subscription : IDisposable
        {
            internal SharedSystemAudio Owner;
            internal Action<byte[]> Push;
            internal Action<string> Failed;
            public void Dispose() { var o=Interlocked.Exchange(ref Owner,null); if(o!=null) o.Remove(this); }
        }
        private readonly SessionAudioDevices devices;
        private readonly object gate=new object();
        private readonly List<Subscription> listeners=new List<Subscription>();
        private IDisposable capture;
        private int generation;
        internal SharedSystemAudio(SessionAudioDevices provider) { devices=provider; }
        internal IDisposable Subscribe(Action<byte[]> push,Action<string> failed)
        {
            var item=new Subscription {Owner=this,Push=push,Failed=failed};
            lock(gate)
            {
                listeners.Add(item);
                if(capture!=null) return item;
                int current=++generation;
                try { capture=devices.Capture(WindowsAudioSource.System,null,pcm=>FanOut(current,pcm),reason=>ReportFailure(current,reason)); }
                catch { listeners.Remove(item); throw; }
                return item;
            }
        }
        private void FanOut(int current,byte[] pcm)
        {
            Subscription[] copy;
            lock(gate) { if(current!=generation) return; copy=listeners.ToArray(); }
            foreach(var item in copy) item.Push(pcm);
        }
        private void ReportFailure(int current,string reason)
        {
            Subscription[] copy;
            lock(gate) { if(current!=generation) return; copy=listeners.ToArray(); }
            foreach(var item in copy) item.Failed(reason);
        }
        private void Remove(Subscription item)
        {
            IDisposable last=null;
            lock(gate)
            {
                listeners.Remove(item);
                if(listeners.Count==0) { generation++; last=capture; capture=null; }
            }
            if(last!=null) last.Dispose();
        }
    }

    // A separate pinned TLS connection keeps display frames and file transfers out of the audio queue.
    // Capture never blocks on the network. On congestion, retain two recent packets and expire stale ones.
    internal sealed class AudioSender : IDisposable
    {
        private sealed class Frame { internal byte[] Pcm; internal long Time; }
        private readonly object gate=new object();
        private readonly Queue<Frame> queue=new Queue<Frame>();
        private readonly Action<int,byte[]> write;
        private readonly Action failed;
        private readonly Func<bool> current;
        private readonly int size;
        private int sent, acknowledged;
        private bool stopped;
        internal AudioSender(int frameBytes,Func<bool> allowed,Action<int,byte[]> output,Action onFailure)
        {
            size=frameBytes; current=allowed; write=output; failed=onFailure;
            HostService.StartThread(Run,"DirectDesk audio output");
        }
        internal void Push(byte[] pcm)
        {
            if(pcm==null || pcm.Length!=size || !current()) return;
            lock(gate)
            {
                if(stopped) return;
                if(queue.Count==2) queue.Dequeue();
                queue.Enqueue(new Frame{Pcm=pcm,Time=Stopwatch.GetTimestamp()}); Monitor.Pulse(gate);
            }
        }
        internal void Acknowledge(int sequence)
        {
            lock(gate)
            {
                Packet.Check(sequence==acknowledged+1 && sequence<=sent);
                acknowledged=sequence; Monitor.Pulse(gate);
            }
        }
        private void Run()
        {
            try
            {
                while(true)
                {
                    Frame f; int sequence;
                    lock(gate)
                    {
                        while(!stopped && (queue.Count==0 || sent-acknowledged>=6)) Monitor.Wait(gate);
                        if(stopped) return;
                        f=queue.Dequeue();
                        if(Stopwatch.GetTimestamp()-f.Time>Stopwatch.Frequency/10 || !current()) continue;
                        sequence=++sent;
                    }
                    write(sequence,f.Pcm);
                }
            }
            catch { failed(); }
        }
        public void Dispose() { lock(gate) { stopped=true; queue.Clear(); Monitor.PulseAll(gate); } }
    }

    internal sealed class AudioStream : IDisposable
    {
        private readonly Wire wire;
        private readonly TcpClient socket;
        private readonly Func<bool> current;
        private readonly int receiveBytes;
        private int received,disposed;
        private readonly AudioSender sender;
        internal AudioStream(TcpClient channel,Wire transport,bool host,Func<bool> allowed)
        {
            socket=channel; wire=transport; current=allowed;
            receiveBytes=host ? AudioMediaRules.MonoBytes : AudioMediaRules.StereoBytes;
            sender=new AudioSender(host ? AudioMediaRules.StereoBytes : AudioMediaRules.MonoBytes,allowed,
                (seq,pcm)=>wire.Send(Kind.AudioPcm,Packet.Make(w=>{w.Write(seq);w.Write(pcm);})),Dispose);
        }
        internal void Push(byte[] pcm) { sender.Push(pcm); }
        internal void Read(Action<byte[]> play,Action<AudioMedia,string> stopped)
        {
            while(Volatile.Read(ref disposed)==0)
            {
                var p=wire.Read(AudioMediaRules.StereoBytes+4);
                if(p.Type==Kind.AudioPcm)
                {
                    Packet.Check(play!=null && p.Data.Length==receiveBytes+4 && BitConverter.ToInt32(p.Data,0)==++received);
                    if(current())
                    {
                        var pcm=new byte[receiveBytes]; Buffer.BlockCopy(p.Data,4,pcm,0,pcm.Length); play(pcm);
                    }
                    wire.Send(Kind.AudioAck,BitConverter.GetBytes(received));
                }
                else if(p.Type==Kind.AudioAck) { Packet.Check(p.Data.Length==4); sender.Acknowledge(BitConverter.ToInt32(p.Data,0)); }
                else if(p.Type==Kind.AudioStopped)
                {
                    string reason; var direction=AudioMediaRules.ReadStatus(p.Data,out reason);
                    Packet.Check(direction==AudioMedia.System || direction==AudioMedia.Microphone); stopped(direction,reason);
                }
                else throw new InvalidDataException("音频通道收到不支持的数据。");
            }
        }
        internal void NotifyFailure(AudioMedia direction,string reason)
        {
            try { wire.Send(Kind.AudioStopped,AudioMediaRules.Status(direction,reason)); } catch { Dispose(); }
        }
        public void Dispose()
        {
            if(Interlocked.Exchange(ref disposed,1)!=0) return;
            AudioMediaRules.Close(socket); sender.Dispose();
        }
    }
}
