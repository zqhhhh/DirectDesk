using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DirectDesk
{
    internal static class WindowsAudio
    {
        internal const int SampleRate=48000, PacketFrames=960, SystemChannels=2, VoiceChannels=1;
        internal static WindowsAudioDevice[] Devices(WindowsAudioSource source) { return WindowsAudioNative.List(source); }
        internal static string MicrophoneBridge()
        {
            try {return WindowsAudioBridge.Find(null);}
            catch(COMException){return null;}
            catch(UnauthorizedAccessException){return null;}
        }
        internal static WindowsAudioCapture Capture(WindowsAudioSource source,string deviceId,Action<byte[]> pcm,Action<string> failed)
        {
            if(pcm==null) throw new ArgumentNullException("pcm");
            WindowsAudioNative.Flow(source);
            return new WindowsAudioCapture(source,deviceId,pcm,failed);
        }
        internal static WindowsAudioPlayback Play(int channels,string deviceId,bool protectSystemLoopback,Action<string> failed)
        {
            if(protectSystemLoopback)
            {
                if(channels!=VoiceChannels) throw new ArgumentException("映射麦克风使用单声道。");
                return PlayMappedMicrophone(deviceId,failed);
            }
            return new WindowsAudioPlayback(channels,deviceId,false,failed);
        }
        internal static WindowsAudioPlayback PlayMappedMicrophone(string verifiedEndpointId,Action<string> failed)
        {
            if(string.IsNullOrWhiteSpace(verifiedEndpointId)) throw new InvalidOperationException("远端没有可用的 VB-CABLE 麦克风输入。");
            return new WindowsAudioPlayback(VoiceChannels,verifiedEndpointId,true,failed);
        }
        internal static IDisposable TestTone(string deviceId,int volume,Action<string> failed)
        {
            var output=Play(2,deviceId,false,failed); output.Volume=volume;
            ThreadPool.QueueUserWorkItem(_ => {
                try
                {
                    for(int wait=0;!output.Running && !output.Finished && !output.Stopping && wait<200;wait++) Thread.Sleep(10);
                    if(!output.Running) return;
                    for(int n=0;n<18 && !output.Stopping;n++) { output.Write(TonePacket(n)); Thread.Sleep(20); }
                    if(!output.Stopping) Thread.Sleep(110);
                }
                finally { output.Dispose(); }
            });
            return output;
        }
        internal static byte[] TonePacket(int packet)
        {
            var data=new byte[PacketFrames*4];
            for(int i=0;i<PacketFrames;i++)
            {
                int frame=packet*PacketFrames+i;
                double envelope=Math.Min(1,Math.Min(frame,18*PacketFrames-1-frame)/720.0);
                int v=(int)(5000*envelope*Math.Sin(2*Math.PI*440*frame/SampleRate));
                int at=i*4; data[at]=data[at+2]=(byte)v; data[at+1]=data[at+3]=(byte)(v>>8);
            }
            return data;
        }
    }

    internal abstract class WindowsAudioStream : IDisposable
    {
        private readonly object life=new object();
        private readonly Action<string> failed;
        private Thread worker;
        private volatile bool stopping,running,finished;
        private volatile int peak,peakTime;
        private volatile string error;
        internal bool Running { get { return running && !stopping; } }
        internal bool Stopping { get { return stopping; } }
        internal bool Finished { get { return finished; } }
        internal string Error { get { return error; } }
        internal int Peak { get { return Running && unchecked((uint)(Environment.TickCount-peakTime))<260 ? peak : 0; } }
        protected WindowsAudioStream(Action<string> fail) { failed=fail; }
        protected void Launch(string name,Action start)
        {
            worker=new Thread(()=> {
                try { if(!Stopping) start(); }
                catch(Exception ex)
                {
                    if(!Stopping)
                    {
                        error=AudioError(ex); running=false;
                        if(failed!=null) try { failed(error); } catch(Exception) { }
                    }
                }
                finally { running=false; finished=true; Pulse(); }
            }) { IsBackground=true,Name=name };
            worker.SetApartmentState(ApartmentState.MTA); worker.Start();
        }
        private static string AudioError(Exception e)
        {
            if(e is InvalidOperationException || e is InvalidDataException) return e.Message;
            switch(unchecked((uint)e.HResult))
            {
                case 0x80070005: return "Windows 拒绝了音频设备访问，请检查设备权限与麦克风隐私设置。";
                case 0x80070490: case 0x88890004: case 0x88890010: return "音频设备已断开或不可用，请重新选择设备。";
                case 0x88890008: return "当前设备无法使用所需的共享模式音频格式。";
                case 0x8889000A: return "音频设备正被其他程序独占。";
                case 0x88890011: return "Windows Audio 服务未运行。";
                default: return "音频设备未能工作（0x"+unchecked((uint)e.HResult).ToString("X8")+"）。";
            }
        }
        protected void Started() { running=true; }
        protected void Level(int value) { peak=value;peakTime=Environment.TickCount; }
        protected void Pulse() { lock(life) Monitor.PulseAll(life); }
        protected void Wait(int milliseconds) { lock(life) if(!stopping) Monitor.Wait(life,milliseconds); }
        public virtual void Dispose()
        {
            lock(life){stopping=true;Monitor.PulseAll(life);}
            if(worker!=null && worker!=Thread.CurrentThread && worker.IsAlive) worker.Join(700);
        }
    }

    internal sealed class WindowsAudioCapture : WindowsAudioStream
    {
        internal WindowsAudioCapture(WindowsAudioSource source,string id,Action<byte[]> publish,Action<string> failed) : base(failed)
        { Launch("DirectDesk "+(source==WindowsAudioSource.System?"system audio":"microphone"),()=>Run(source,id,publish)); }
        private void Run(WindowsAudioSource source,string id,Action<byte[]> publish)
        {
            var enumerator=WindowsAudioNative.Enumerator();
            WindowsAudioNative.IDevice device=null; WindowsAudioNative.IAudioClient client=null;
            WindowsAudioNative.IAudioCaptureClient capture=null;
            bool started=false;
            try
            {
                device=WindowsAudioNative.Open(enumerator,source,id);
                bool loop=source==WindowsAudioSource.System;
                if(loop && WindowsAudioBridge.Adapter(device,source,true)!=null)
                    throw new InvalidOperationException("所选播放设备是映射麦克风的 VB-CABLE 输入，请为系统声音选择实际扬声器或耳机。");
                client=WindowsAudioNative.Activate(device);
                IntPtr mix; WindowsAudioNative.Check(client.GetMixFormat(out mix));
                WindowsAudioFormat format;
                try
                {
                    format=WindowsAudioFormat.FromMix(mix);
                    WindowsAudioNative.Check(client.Initialize(0,loop?WindowsAudioNative.Loopback:0u,600000,0,mix,IntPtr.Zero));
                }
                finally {Marshal.FreeCoTaskMem(mix);}
                uint buffer;WindowsAudioNative.Check(client.GetBufferSize(out buffer));
                if(buffer==0 || buffer>(uint)format.Rate*2)throw new InvalidDataException("音频设备缓冲区大小无效。");
                capture=WindowsAudioNative.Service<WindowsAudioNative.IAudioCaptureClient>(client,WindowsAudioNative.CaptureClientId);
                byte[] raw=new byte[checked((int)buffer*format.Block)];
                var converter=new WindowsAudioConverter(format,loop?2:1,pcm=>{
                    if(Stopping) return;
                    Level(WindowsAudioSamples.LevelAndVolume(pcm,pcm.Length,100)); if(!Stopping) publish(pcm);
                });
                if(Stopping) return;
                WindowsAudioNative.Check(client.Start()); started=true; Started();
                int last=Environment.TickCount;
                while(!Stopping)
                {
                    uint next;WindowsAudioNative.Check(capture.GetNextPacketSize(out next));
                    if(next==0){Wait(7);continue;}
                    uint frames,flags;IntPtr ptr;
                    WindowsAudioNative.Check(capture.GetBuffer(out ptr,out frames,out flags,IntPtr.Zero,IntPtr.Zero));
                    bool silent=(flags&WindowsAudioNative.Silent)!=0;
                    try
                    {
                        if(frames>buffer) throw new InvalidDataException("音频设备返回的数据超出缓冲区。");
                        if(!silent && frames>0)
                        {
                            if(ptr==IntPtr.Zero)throw new InvalidDataException("音频设备数据指针无效。");
                            Marshal.Copy(ptr,raw,0,checked((int)frames*format.Block));
                        }
                    }
                    finally {WindowsAudioNative.Check(capture.ReleaseBuffer(frames));}
                    int now=Environment.TickCount;
                    if((flags&WindowsAudioNative.Discontinuity)!=0 || unchecked((uint)(now-last))>200) converter.Reset();
                    last=now;
                    if(!Stopping) converter.Write(raw,(int)frames,silent);
                }
            }
            finally
            {
                if(started) client.Stop();
                WindowsAudioNative.Release(capture);WindowsAudioNative.Release(client);
                WindowsAudioNative.Release(device);WindowsAudioNative.Release(enumerator);
            }
        }
    }

    // A full software queue always drops its oldest complete frames. A quiet or delayed peer cannot build up seconds of audio.
    internal sealed class WindowsAudioQueue
    {
        private readonly byte[] ring;
        private readonly int block;
        private int start,count;
        internal WindowsAudioQueue(int channels) { block=channels*2;ring=new byte[WindowsAudio.PacketFrames*block*5]; }
        internal int Frames { get { lock(ring) return count/block; } }
        internal void Clear() { lock(ring) { Array.Clear(ring,0,ring.Length);count=start=0; } }
        internal void Put(byte[] source)
        {
            if(source==null || source.Length%block!=0)throw new InvalidDataException("收到的音频长度与声道数不符。");
            int bytes=Math.Min(source.Length,ring.Length),from=source.Length-bytes;
            lock(ring)
            {
                int drop=Math.Max(0,bytes+count-ring.Length); start=(start+drop)%ring.Length; count-=drop;
                int end=(start+count)%ring.Length,take=Math.Min(bytes,ring.Length-end);
                Buffer.BlockCopy(source,from,ring,end,take);Buffer.BlockCopy(source,from+take,ring,0,bytes-take);count+=bytes;
            }
        }
        internal int Take(byte[] destination,int frames)
        {
            lock(ring)
            {
                int bytes=Math.Min(count,frames*block),take=Math.Min(bytes,ring.Length-start);
                Buffer.BlockCopy(ring,start,destination,0,take);Buffer.BlockCopy(ring,0,destination,take,bytes-take);
                start=(start+bytes)%ring.Length;count-=bytes;return bytes/block;
            }
        }
    }
    internal sealed class WindowsAudioPlayback : WindowsAudioStream
    {
        private readonly WindowsAudioQueue queue;
        private volatile int volume=100;
        internal int Volume { get {return volume;} set {volume=Math.Max(0,Math.Min(100,value));} }
        internal WindowsAudioPlayback(int channels,string deviceId,bool mapped,Action<string> failed) : base(failed)
        {
            if(channels!=1 && channels!=2)throw new ArgumentOutOfRangeException("channels");
            queue=new WindowsAudioQueue(channels);Launch("DirectDesk audio output",()=>Run(channels,deviceId,mapped));
        }
        internal void Write(byte[] pcm) { if(!Stopping && !Finished) {queue.Put(pcm);Pulse();} }
        public override void Dispose() { base.Dispose();queue.Clear(); }
        private void Run(int channels,string deviceId,bool mapped)
        {
            var devices=WindowsAudioNative.Enumerator();
            WindowsAudioNative.IDevice device=null; WindowsAudioNative.IAudioClient client=null; WindowsAudioNative.IAudioRenderClient output=null;
            bool started=false;
            try
            {
                if(mapped && (string.IsNullOrEmpty(deviceId) || WindowsAudioBridge.Find(deviceId)==null))
                    throw new InvalidOperationException("远端 VB-CABLE 麦克风配对已失效，请检查驱动和 CABLE Output。");
                device=WindowsAudioNative.Open(devices,WindowsAudioSource.System,deviceId);
                if(mapped && (WindowsAudioBridge.Adapter(device,WindowsAudioSource.System)==null ||
                    !string.Equals(WindowsAudioNative.Id(device),deviceId,StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("远端虚拟麦克风设备已改变，请重新连接。");
                client=WindowsAudioNative.Activate(device);
                IntPtr format=WindowsAudioFormat.WireFormat(channels);
                try { WindowsAudioNative.Check(client.Initialize(0,WindowsAudioNative.AutoConvert|WindowsAudioNative.DefaultSrcQuality,600000,0,format,IntPtr.Zero)); }
                finally {Marshal.FreeCoTaskMem(format);}
                uint capacity;WindowsAudioNative.Check(client.GetBufferSize(out capacity));
                if(capacity==0 || capacity>WindowsAudio.SampleRate*2)throw new InvalidDataException("播放设备缓冲区无效。");
                output=WindowsAudioNative.Service<WindowsAudioNative.IAudioRenderClient>(client,WindowsAudioNative.RenderClientId);
                int target=(int)Math.Min(capacity,(uint)(2*WindowsAudio.PacketFrames)); var samples=new byte[target*channels*2];
                if(Stopping) return;
                IntPtr data;uint prime=(uint)Math.Min(WindowsAudio.PacketFrames,target);
                WindowsAudioNative.Check(output.GetBuffer(prime,out data));WindowsAudioNative.Check(output.ReleaseBuffer(prime,WindowsAudioNative.Silent));
                WindowsAudioNative.Check(client.Start()); started=true; Started();
                while(!Stopping)
                {
                    uint pad;WindowsAudioNative.Check(client.GetCurrentPadding(out pad));
                    int space=target-(int)pad;
                    if(space<=0 || queue.Frames==0){Wait(7);continue;}
                    int frames=queue.Take(samples,space);if(frames==0)continue;
                    int size=frames*channels*2;Level(WindowsAudioSamples.LevelAndVolume(samples,size,volume));
                    WindowsAudioNative.Check(output.GetBuffer((uint)frames,out data));
                    uint flags=WindowsAudioNative.Silent;
                    try
                    {
                        if(!Stopping && volume!=0){Marshal.Copy(samples,0,data,size);flags=0;}
                    }
                    finally {WindowsAudioNative.Check(output.ReleaseBuffer((uint)frames,flags));}
                }
            }
            finally
            {
                if(started){client.Stop(); client.Reset();}
                queue.Clear();WindowsAudioNative.Release(output);WindowsAudioNative.Release(client);
                WindowsAudioNative.Release(device);WindowsAudioNative.Release(devices);
            }
        }
    }
}
