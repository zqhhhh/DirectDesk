using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void WindowsAudioCheck()
        {
            // Pure generated signals: the fixture never opens a microphone or obtains a loopback packet.
            foreach(int rate in new[]{8000,44100,48000,96000,192000})
            {
                var format=new WindowsAudioFormat(rate,2,16,false,3);int frames=rate/5;
                var source=new byte[frames*4];
                for(int i=0;i<frames;i++)
                {
                    short l=(short)(Math.Sin(2*Math.PI*440*i/rate)*14000),r=(short)(-l);
                    source[4*i]=(byte)l;source[4*i+1]=(byte)(l>>8);source[4*i+2]=(byte)r;source[4*i+3]=(byte)(r>>8);
                }
                var whole=new List<byte[]>();var split=new List<byte[]>();
                new WindowsAudioConverter(format,2,whole.Add).Write(source,frames,false);
                var incremental=new WindowsAudioConverter(format,2,split.Add);
                for(int position=0;position<frames;position+=113)
                {
                    int take=Math.Min(113,frames-position);var block=new byte[take*4];
                    Buffer.BlockCopy(source,position*4,block,0,block.Length);incremental.Write(block,take,false);
                }
                Require(whole.Count==10 && whole.All(p=>p.Length==3840) && whole.SelectMany(p=>p).SequenceEqual(split.SelectMany(p=>p)),
                    "sample rate conversion changed at a packet boundary: "+rate);
                if(rate==48000)Require(whole.SelectMany(p=>p).SequenceEqual(source),"native 48k stereo was altered");
                var mono=new List<byte[]>();new WindowsAudioConverter(format,1,mono.Add).Write(source,frames,false);
                Require(mono.Count==10 && mono.All(p=>p.Length==1920 && p.All(b=>b==0)),"stereo to mono was not a stable downmix");
            }
            foreach(int bits in new[]{8,16,24,32})
            {
                var format=new WindowsAudioFormat(48000,1,bits,false,4);
                int step=bits/8;var input=new byte[960*step];
                for(int i=0;i<960;i++)input[(i+1)*step-1]=bits==8?(byte)0xc0:(byte)0x40;
                byte[] packet=null;new WindowsAudioConverter(format,2,p=>packet=p).Write(input,960,false);
                Require(packet!=null && BitConverter.ToInt16(packet,0)==16384 && BitConverter.ToInt16(packet,2)==16384,"PCM width "+bits);
            }
            var six=new WindowsAudioFormat(48000,6,32,true,0x3f);byte[] surround=new byte[960*six.Block];
            for(int i=0;i<960;i++)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(0.75f),0,surround,i*six.Block,4);
                Buffer.BlockCopy(BitConverter.GetBytes(1f),0,surround,i*six.Block+12,4);
            }
            byte[] converted=null;var mixer=new WindowsAudioConverter(six,2,p=>converted=p);
            mixer.Write(surround,960,false);
            Require(BitConverter.ToInt16(converted,0)>8000 && BitConverter.ToInt16(converted,2)==0,"5.1 front left / LFE channel mapping");
            mixer.Write(surround,440,false);mixer.Reset();mixer.Write(null,960,true);
            Require(converted.All(b=>b==0),"silent WASAPI packet or discontinuity reused old samples");
            var malformed=new byte[40];Buffer.BlockCopy(BitConverter.GetBytes((ushort)0xfffe),0,malformed,0,2);
            IntPtr native=Marshal.AllocCoTaskMem(40);
            try { Marshal.Copy(malformed,0,native,40);Reject(()=>WindowsAudioFormat.FromMix(native)); }
            finally {Marshal.FreeCoTaskMem(native);}
            var queue=new WindowsAudioQueue(1);
            for(byte mark=1;mark<=8;mark++){var data=Enumerable.Repeat(mark,1920).ToArray();queue.Put(data);Array.Clear(data,0,data.Length);}
            var read=new byte[1920];Require(queue.Frames==4800 && queue.Take(read,960)==960 && read.All(v=>v==4),"audio latency or ownership bound");
            queue.Clear();Require(queue.Frames==0 && queue.Take(read,960)==0,"audio queue was not flushed");
            Reject(()=>queue.Put(new byte[3]));
            var tone=WindowsAudio.TonePacket(8);Require(tone.Length==3840 && WindowsAudioSamples.LevelAndVolume(tone,tone.Length,100)>10,"generated speaker test signal");
            int quiet=WindowsAudioSamples.LevelAndVolume(tone,tone.Length,50);Require(quiet>=6 && quiet<=9,"output volume scaling");
            Require(WindowsAudioSamples.LevelAndVolume(tone,tone.Length,0)==0 && tone.All(b=>b==0),"zero-volume audio leaked");
            Require(WindowsAudioBridge.StandardDriver("VBAudioVACWDM","VBAudioVACMME","VB-Audio Software") &&
                !WindowsAudioBridge.StandardDriver("VBAudioVACWDM","ordinary-speakers","VB-Audio Software") &&
                !WindowsAudioBridge.StandardDriver("other-virtual-device","VBAudioVACMME","VB-Audio Software") &&
                !WindowsAudioBridge.StandardDriver("VBAudioVACWDM","VBAudioVACMME","unknown") &&
                !WindowsAudioBridge.StandardEndpoint("USB headphones","CABLE Input",WindowsAudioSource.System) &&
                !WindowsAudioBridge.StandardEndpoint("VB-Audio Virtual Cable","CABLE Input",WindowsAudioSource.Microphone),"virtual adapter provenance");
            var renders=new Dictionary<string,string>{{"selected-render","A"}};
            var captures=new Dictionary<string,int>{{"B",1}};
            Require(WindowsAudioBridge.Paired(renders,captures,null)==null,"different physical virtual adapters were paired");
            captures.Add("A",1);Require(WindowsAudioBridge.Paired(renders,captures,null)=="selected-render" &&
                WindowsAudioBridge.Paired(renders,captures,"ordinary-default")==null,"bridge ID pinning");
            captures["A"]=2;Require(WindowsAudioBridge.Paired(renders,captures,null)==null,"ambiguous bridge capture pins");
            Reject(()=>WindowsAudio.PlayMappedMicrophone(null,null));
            Reject(()=>WindowsAudio.Capture((WindowsAudioSource)255,null,p=>{},null));
        }
        // Explicit metadata/format probe. It does not call Start, read a capture buffer or submit audio to a speaker.
        internal static void WindowsAudioEndpointProbe()
        {
            var outputs=WindowsAudio.Devices(WindowsAudioSource.System);
            var mics=WindowsAudio.Devices(WindowsAudioSource.Microphone);
            Require(outputs.Count(d=>d.IsDefault)<=1 && mics.Count(d=>d.IsDefault)<=1,"duplicate default audio roles");
            string bridge=WindowsAudio.MicrophoneBridge();
            Require(bridge==null || outputs.Any(d=>d.Id==bridge),"mapped endpoint was not an active render device");
            var device=outputs.FirstOrDefault(d=>d.IsDefault)??outputs.FirstOrDefault();
            if(device!=null)
            {
                var enumerator=WindowsAudioNative.Enumerator();WindowsAudioNative.IDevice ep=null;
                try
                {
                    ep=WindowsAudioNative.Open(enumerator,WindowsAudioSource.System,device.Id);
                    var client=WindowsAudioNative.Activate(ep);
                    try
                    {
                        IntPtr mix;WindowsAudioNative.Check(client.GetMixFormat(out mix));
                        try
                        {
                            var format=WindowsAudioFormat.FromMix(mix);
                            WindowsAudioNative.Check(client.Initialize(0,WindowsAudioNative.Loopback,600000,0,mix,IntPtr.Zero));
                            var capture=WindowsAudioNative.Service<WindowsAudioNative.IAudioCaptureClient>(client,WindowsAudioNative.CaptureClientId);
                            WindowsAudioNative.Release(capture);Console.WriteLine("PASS  stopped loopback endpoint format "+format.Rate+" Hz / "+format.Channels+" channels");
                        }
                        finally{Marshal.FreeCoTaskMem(mix);}
                    }
                    finally{WindowsAudioNative.Release(client);}
                    foreach(int channels in new[]{1,2})
                    {
                        client=WindowsAudioNative.Activate(ep);IntPtr fmt=WindowsAudioFormat.WireFormat(channels);
                        try
                        {
                            WindowsAudioNative.Check(client.Initialize(0,WindowsAudioNative.AutoConvert|WindowsAudioNative.DefaultSrcQuality,600000,0,fmt,IntPtr.Zero));
                            var renderer=WindowsAudioNative.Service<WindowsAudioNative.IAudioRenderClient>(client,WindowsAudioNative.RenderClientId);
                            WindowsAudioNative.Release(renderer);
                        }
                        finally{Marshal.FreeCoTaskMem(fmt);WindowsAudioNative.Release(client);}
                    }
                }
                finally{WindowsAudioNative.Release(ep);WindowsAudioNative.Release(enumerator);}
            }
            using(var done=new ManualResetEventSlim(false))
            using(var missing=WindowsAudio.PlayMappedMicrophone("DirectDesk-fixture-nonexistent-virtual-endpoint",s=>done.Set()))
            {
                Require(done.Wait(5000) && !missing.Running && !string.IsNullOrWhiteSpace(missing.Error),"missing bridge fell back or ignored the failure");
            }
            Console.WriteLine("PASS  active endpoints: "+outputs.Length+" outputs, "+mics.Length+" microphone inputs; verified VB-CABLE: "+(bridge!=null));
        }
    }
}
