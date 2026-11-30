using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private sealed class ProbeCapture : IDisposable
        {
            internal readonly WindowsAudioSource Source;
            internal readonly string DeviceId;
            internal readonly Action<byte[]> Send;
            internal volatile bool Closed;
            internal ProbeCapture(WindowsAudioSource source,string id,Action<byte[]> send) { Source=source; DeviceId=id; Send=send; }
            public void Dispose() { Closed=true; }
        }

        private sealed class ProbeAudioOutput : IAudioOutput
        {
            internal readonly bool Mapped;
            internal readonly string DeviceId;
            internal volatile bool Closed;
            private readonly Action<byte[]> write;
            internal ProbeAudioOutput(bool mapped,string id,Action<byte[]> output) { Mapped=mapped; DeviceId=id; write=output; }
            public int Volume { get; set; }
            public void Write(byte[] pcm) { write(pcm); }
            public void Dispose() { Closed=true; }
        }

        private sealed class AudioArrival
        {
            internal bool Mapped;
            internal byte[] Pcm;
            internal long Time;
        }

        private sealed class ProbeAudioDevices : SessionAudioDevices
        {
            private readonly ConcurrentQueue<ProbeCapture> captures=new ConcurrentQueue<ProbeCapture>();
            private readonly ConcurrentQueue<ProbeAudioOutput> outputs=new ConcurrentQueue<ProbeAudioOutput>();
            private readonly ConcurrentQueue<AudioArrival> arrivals=new ConcurrentQueue<AudioArrival>();
            internal string BridgeId="fixture-virtual-input";
            internal int BridgeChecks;

            internal override IDisposable Capture(WindowsAudioSource source,string id,Action<byte[]> frames,Action<string> failed)
            {
                var capture=new ProbeCapture(source,id,frames); captures.Enqueue(capture); return capture;
            }
            internal override IAudioOutput Speaker(string id,Action<string> failed) { return Output(false,id); }
            internal override IAudioOutput Mapped(string id,Action<string> failed)
            {
                if(id==null || id!=BridgeId) throw new InvalidOperationException("Unexpected virtual microphone endpoint.");
                return Output(true,id);
            }
            internal override string Bridge() { Interlocked.Increment(ref BridgeChecks); return BridgeId; }
            private ProbeAudioOutput Output(bool mapped,string id)
            {
                var output=new ProbeAudioOutput(mapped,id,pcm=>arrivals.Enqueue(new AudioArrival {
                    Time=Stopwatch.GetTimestamp(),Mapped=mapped,Pcm=(byte[])pcm.Clone() }));
                outputs.Enqueue(output); return output;
            }
            internal int ActiveCaptures(WindowsAudioSource source) { return captures.Count(c=>!c.Closed && c.Source==source); }
            internal int ActiveOutputs(bool mapped) { return outputs.Count(o=>!o.Closed && o.Mapped==mapped); }
            internal int TotalCaptures(WindowsAudioSource source) { return captures.Count(c=>c.Source==source); }
            internal ProbeCapture Active(WindowsAudioSource source) { return captures.Single(c=>!c.Closed && c.Source==source); }
            internal ProbeAudioOutput ActiveOutput(bool mapped) { return outputs.Single(o=>!o.Closed && o.Mapped==mapped); }
            internal long Arrival(bool mapped,byte[] expected)
            {
                var found=arrivals.FirstOrDefault(f=>f.Mapped==mapped && f.Pcm.SequenceEqual(expected));
                return found==null ? 0 : found.Time;
            }
        }

        private static byte[] TestAudioPcm(int channels,int marker)
        {
            // One 20 ms block at 48 kHz. Stereo has different tones on the two channels.
            var pcm=new byte[960*channels*2];
            for(int sample=0;sample<960;sample++)
            {
                for(int ch=0;ch<channels;ch++)
                {
                    short value=(short)(6000*Math.Sin(marker*0.17+2*Math.PI*(ch==0 ? 440 : 660)*sample/48000));
                    int pos=(sample*channels+ch)*2;
                    pcm[pos]=(byte)value; pcm[pos+1]=(byte)(value>>8);
                }
            }
            return pcm;
        }

        private static void DeliverTestPcm(ProbeAudioDevices from,ProbeAudioDevices to,bool microphone,int marker)
        {
            var pcm=TestAudioPcm(microphone ? 1 : 2,marker);
            from.Active(microphone ? WindowsAudioSource.Microphone : WindowsAudioSource.System).Send(pcm);
            Until(()=>to.Arrival(microphone,pcm)!=0,microphone ? "mapped mono PCM did not reach the remote input" : "stereo PCM did not reach the viewer");
        }

        private static void MeasureAudioLoopback(ProbeAudioDevices host,ProbeAudioDevices viewer)
        {
            const int count=16; var delay=new List<double>();
            var capture=host.Active(WindowsAudioSource.System);
            for(int i=0;i<count;i++)
            {
                byte[] pcm=TestAudioPcm(2,160+i);
                long start=Stopwatch.GetTimestamp(); capture.Send(pcm);
                if(SpinWait.SpinUntil(()=>viewer.Arrival(false,pcm)!=0,500))
                    delay.Add((viewer.Arrival(false,pcm)-start)*1000.0/Stopwatch.Frequency);
                Thread.Sleep(20);
            }
            Require(delay.Count>=count-2,"too many isolated loopback PCM blocks were lost");
            delay.Sort();
            Console.WriteLine("MEASURE  Synthetic 20 ms PCM, capture callback to playback callback over loopback TLS: {0}/{1} delivered, median {2:F2} ms, p95 {3:F2} ms (excludes both audio devices)",
                delay.Count,count,delay[(delay.Count-1)/2],delay[(int)Math.Ceiling(delay.Count*.95)-1]);
        }

        private static void AudioSenderCongestion()
        {
            // Holding ACKs reproduces a listener that stops consuming the stream.
            var writes=new ConcurrentQueue<int>();
            int failed=0;
            using(var sender=new AudioSender(sizeof(int),()=>true,
                (sequence,pcm)=>writes.Enqueue(BitConverter.ToInt32(pcm,0)),()=>Interlocked.Increment(ref failed)))
            {
                for(int i=1;i<=6;i++)
                {
                    sender.Push(BitConverter.GetBytes(i));
                    Until(()=>writes.Count==i,"audio sender could not fill its six outstanding slots");
                }
                var capture=new Thread(()=>{
                    for(int i=7;i<=512;i++) sender.Push(BitConverter.GetBytes(i));
                }) { IsBackground=true };
                capture.Start();
                Require(capture.Join(2000),"a listener withholding ACKs blocked the capture callback");
                Require(writes.Count==6,"sender exceeded six outstanding packets");
                // Refresh the final two tags immediately before releasing capacity.
                sender.Push(BitConverter.GetBytes(513)); sender.Push(BitConverter.GetBytes(514));
                sender.Acknowledge(1); sender.Acknowledge(2);
                Until(()=>writes.Count==8,"sender failed to release its two newest queued blocks");
                Require(writes.ToArray().SequenceEqual(new[]{1,2,3,4,5,6,513,514}),"sender emitted older backlog instead of the two newest blocks");
                // Six unacknowledged again. Expire these two before draining.
                sender.Push(BitConverter.GetBytes(515)); sender.Push(BitConverter.GetBytes(516));
                Thread.Sleep(170);
                sender.Acknowledge(3); sender.Acknowledge(4);
                sender.Push(BitConverter.GetBytes(517));
                Until(()=>writes.Contains(517),"fresh audio failed to resume after an overdue backlog");
                Require(writes.ToArray().SequenceEqual(new[]{1,2,3,4,5,6,513,514,517}) && Volatile.Read(ref failed)==0,
                    "an expired packet was replayed or congestion terminated the sender");
            }
        }

        private static HostService AudioTestHost(string directory,ProbeAudioDevices devices,Action<ConnectionRequest> approve)
        {
            var options=new ExchangeOptions { AudioDevices=devices,AllowSystemAudio=true,AllowMicrophoneMapping=true,AllowCollaboration=true };
            return new HostService(Vault.GetIdentity(directory,false),IPAddress.Loopback,0,TestSource(),true,options,true,new TrustedDevices(directory),approve);
        }

        private static bool AudioPathsReady(ProbeAudioDevices host,ProbeAudioDevices viewer)
        {
            return host.ActiveCaptures(WindowsAudioSource.System)==1 && host.ActiveOutputs(true)==1 &&
                viewer.ActiveOutputs(false)==1 && viewer.ActiveCaptures(WindowsAudioSource.Microphone)==1;
        }
        private static bool AudioPathsClosed(ProbeAudioDevices host,ProbeAudioDevices viewer)
        {
            return host.ActiveCaptures(WindowsAudioSource.System)==0 && host.ActiveOutputs(true)==0 &&
                viewer.ActiveOutputs(false)==0 && viewer.ActiveCaptures(WindowsAudioSource.Microphone)==0;
        }

        private static void AudioFocusAndPolicy(string root)
        {
            var server=new ProbeAudioDevices(); var client=new ProbeAudioDevices();
            using(var host=AudioTestHost(Path.Combine(root,"foreground-host"),server,AllowOnce))
            using(var viewer=new ViewerConnection(Path.Combine(root,"foreground-viewer"),client))
            {
                viewer.Open(host.Invitation,0);
                using(var receiver=new Receiver(viewer))
                {
                    Until(()=>receiver.Width==127 && viewer.AudioSupported && viewer.CanListen && viewer.CanMapMicrophone,"v9 audio grant or first desktop frame missing");
                    viewer.SetAudioInput("fixture-headset-mic"); viewer.SetAudioOutput("fixture-headphones");
                    viewer.SetAudioForeground(false); viewer.SetListening(true); viewer.SetMicrophone(true);
                    Require(AudioPathsClosed(server,client),"background window opened an audio endpoint");
                    viewer.SetAudioForeground(true);
                    Until(()=>viewer.AudioListening && viewer.LocalMicOn && AudioPathsReady(server,client),"foreground audio did not open both paths");
                    Require(client.Active(WindowsAudioSource.Microphone).DeviceId=="fixture-headset-mic" &&
                        client.ActiveOutput(false).DeviceId=="fixture-headphones","the selected local devices were ignored");
                    viewer.SetAudioVolume(37);
                    Require(client.ActiveOutput(false).Volume==37,"live playback volume did not reach the selected endpoint");
                    DeliverTestPcm(server,client,false,1); DeliverTestPcm(client,server,true,2);
                    MeasureAudioLoopback(server,client);

                    var priorCapture=server.Active(WindowsAudioSource.System);
                    var priorMic=client.Active(WindowsAudioSource.Microphone);
                    viewer.SetAudioForeground(false);
                    Until(()=>!viewer.AudioListening && !viewer.LocalMicOn && AudioPathsClosed(server,client),"background window retained a live endpoint");
                    Require(viewer.WantsListening && viewer.WantsMicrophone,"focus loss erased the audio selections");
                    var staleStereo=TestAudioPcm(2,3); var staleMono=TestAudioPcm(1,4);
                    priorCapture.Send(staleStereo); priorMic.Send(staleMono);
                    viewer.SetAudioForeground(true);
                    Until(()=>viewer.AudioListening && viewer.LocalMicOn && AudioPathsReady(server,client),"returning foreground did not resume both paths");
                    priorCapture.Send(staleStereo); priorMic.Send(staleMono);
                    DeliverTestPcm(server,client,false,5); DeliverTestPcm(client,server,true,6);
                    Require(client.Arrival(false,staleStereo)==0 && server.Arrival(true,staleMono)==0,"an old audio callback crossed a focus change");
                    viewer.SetListening(false);
                    Until(()=>viewer.LocalMicOn && !viewer.AudioListening && client.ActiveOutputs(false)==0 &&
                        server.ActiveCaptures(WindowsAudioSource.System)==0 && server.ActiveOutputs(true)==1,"muting system sound closed the mapped input");
                    DeliverTestPcm(client,server,true,8);
                    viewer.SetListening(true);
                    Until(()=>viewer.AudioListening && viewer.LocalMicOn && AudioPathsReady(server,client),"unmuting failed to restore system sound");

                    host.SetAudioPolicy(true,false);
                    Until(()=>!viewer.CanMapMicrophone && !viewer.LocalMicOn && server.ActiveOutputs(true)==0 &&
                        client.ActiveCaptures(WindowsAudioSource.Microphone)==0 && viewer.AudioListening,"revoking mapped input disrupted listen or left microphone open");
                    DeliverTestPcm(server,client,false,7);
                    host.SetAudioPolicy(false,false);
                    Until(()=>!viewer.CanListen && AudioPathsClosed(server,client),"live system-sound revocation left endpoints open");
                    host.SetAudioPolicy(true,true);
                    Require(host.OnlineMembers().Single().AudioStatus=="" && !viewer.CanListen && !viewer.CanMapMicrophone,
                        "an active session silently acquired restored grants");
                }
            }
        }

        private static void AudioMemberOwnership(string root)
        {
            var server=new ProbeAudioDevices(); var first=new ProbeAudioDevices(); var second=new ProbeAudioDevices();
            using(var host=AudioTestHost(Path.Combine(root,"members-host"),server,AllowOnce))
            using(var a=new ViewerConnection(Path.Combine(root,"member-a"),first))
            using(var b=new ViewerConnection(Path.Combine(root,"member-b"),second))
            {
                a.Open(host.Invitation,0); b.Open(host.Invitation,0);
                using(var ar=new Receiver(a)) using(var br=new Receiver(b))
                {
                    a.SetAudioForeground(true); b.SetAudioForeground(true);
                    a.SetListening(true); b.SetListening(true);
                    Until(()=>a.AudioListening && b.AudioListening && first.ActiveOutputs(false)==1 && second.ActiveOutputs(false)==1,"both members could not listen");
                    Require(server.ActiveCaptures(WindowsAudioSource.System)==1 && server.TotalCaptures(WindowsAudioSource.System)==1,"listeners did not share the same system capture");
                    byte[] shared=TestAudioPcm(2,30); server.Active(WindowsAudioSource.System).Send(shared);
                    Until(()=>first.Arrival(false,shared)!=0 && second.Arrival(false,shared)!=0,"one listener missed the shared system sound");

                    a.SetMicrophone(true);
                    Until(()=>a.LocalMicOn && first.ActiveCaptures(WindowsAudioSource.Microphone)==1 && server.ActiveOutputs(true)==1,"first member failed to acquire the mapped microphone");
                    b.SetMicrophone(true);
                    Until(()=>!b.LocalMicOn && !b.WantsMicrophone && (b.AudioMessage??"").Contains("另一位成员"),"second member never received the busy result");
                    DeliverTestPcm(first,server,true,31); DeliverTestPcm(server,second,false,32);
                    Require(a.LocalMicOn && server.ActiveOutputs(true)==1,"a competing request stole the active microphone");
                    a.SetAudioForeground(false);
                    Until(()=>server.ActiveOutputs(true)==0 && !a.LocalMicOn && a.WantsMicrophone,"leaving foreground retained the mapped microphone");
                    b.SetMicrophone(false); b.SetMicrophone(true);
                    Until(()=>b.LocalMicOn && second.ActiveCaptures(WindowsAudioSource.Microphone)==1 && server.ActiveOutputs(true)==1,"member could not acquire a released microphone");
                    DeliverTestPcm(second,server,true,33);
                }
            }
        }

        private static void AudioCompatibilityAndBridge(string root)
        {
            string hostDir=Path.Combine(root,"compat-host"), viewerDir=Path.Combine(root,"compat-viewer");
            var hostDevices=new ProbeAudioDevices {BridgeId=null}; var client=new ProbeAudioDevices();
            TrustedDevice existing;
            DeviceProof.Create(viewerDir,Random(32),Random(32),out existing);
            new TrustedDevices(hostDir).Remember(existing,ShareAccess.Control|ShareAccess.Collaborate);
            int prompts=0; AccessDecision decision=AccessDecision.Deny;
            using(var host=AudioTestHost(hostDir,hostDevices,r=>{Interlocked.Increment(ref prompts); r.Reply(decision);}))
            {
                using(var legacy=new ViewerConnection(viewerDir,client))
                {
                    legacy.OpenVideo(host.Invitation,0,SessionMode.Desktop,30,false);
                    using(var read=new Receiver(legacy))
                    {
                        Until(()=>read.Width==127,"legacy control lost its desktop stream");
                        Require(legacy.Paired && !legacy.AudioSupported && !legacy.CanListen && !legacy.CanMapMicrophone && prompts==0,"legacy trusted control was granted audio");
                    }
                }
                Until(()=>host.Peer==null,"legacy connection failed to close");
                using(var denied=new ViewerConnection(viewerDir,client)) Reject(()=>denied.Open(host.Invitation,0));
                Require(prompts==1 && AudioPathsClosed(hostDevices,client),"old trust granted new audio without explicit approval");
                decision=AccessDecision.AllowOnce;
                using(var viewer=new ViewerConnection(viewerDir,client))
                {
                    viewer.Open(host.Invitation,0);
                    using(var read=new Receiver(viewer))
                    {
                        viewer.SetAudioForeground(true); viewer.SetListening(true);
                        Until(()=>viewer.AudioListening && client.ActiveOutputs(false)==1,"a missing bridge disabled system audio");
                        viewer.SetMicrophone(true);
                        Until(()=>Volatile.Read(ref hostDevices.BridgeChecks)>0 && !viewer.LocalMicOn && !viewer.WantsMicrophone &&
                            (viewer.AudioMessage??"").Contains("VB-CABLE"),"missing virtual driver did not explain how to enable mapping");
                        DeliverTestPcm(hostDevices,client,false,40);
                        Require(hostDevices.ActiveOutputs(true)==0 && hostDevices.ActiveOutputs(false)==0,"missing bridge sent microphone data to a speaker");
                        hostDevices.BridgeId="fixture-virtual-input-now-ready";
                        viewer.SetMicrophone(true);
                        Until(()=>viewer.LocalMicOn && AudioPathsReady(hostDevices,client),"mapping could not retry after a virtual input became available");
                        DeliverTestPcm(client,hostDevices,true,42);
                        Require(prompts==2,"explicit audio retry did not request a new decision");
                    }
                }
                Until(()=>host.Peer==null,"previous desktop did not close");
                using(var watch=new ViewerConnection(viewerDir,client))
                {
                    watch.OpenMode(host.Invitation,0,SessionMode.Watch);
                    using(var read=new Receiver(watch))
                    {
                        Until(()=>read.Width==127 && watch.AudioSupported && watch.CanListen,"watch session lost its listening grant");
                        watch.SetAudioForeground(true); watch.SetMicrophone(true); watch.SetListening(true);
                        Until(()=>watch.AudioListening && client.ActiveOutputs(false)==1,"watch session could not listen");
                        Require(!watch.CanMapMicrophone && !watch.WantsMicrophone && client.ActiveCaptures(WindowsAudioSource.Microphone)==0,
                            "watch-only mode opened or requested a microphone");
                        DeliverTestPcm(hostDevices,client,false,41);
                    }
                }
                Until(()=>host.Peer==null,"watch session did not close");
                int beforeTrust=Volatile.Read(ref prompts);
                decision=AccessDecision.TrustDevice;
                using(var grant=new ViewerConnection(viewerDir,client)) grant.Open(host.Invitation,0);
                Until(()=>host.Peer==null,"trusted session did not close");
                var saved=new TrustedDevices(hostDir).Find(existing);
                Require(saved!=null && saved.Covers(ShareAccess.SystemAudio|ShareAccess.MicrophoneMapping),"persistent trust lost an audio scope");
                decision=AccessDecision.Deny;
                using(var trusted=new ViewerConnection(viewerDir,client))
                {
                    trusted.Open(host.Invitation,0);
                    Require(trusted.Paired && trusted.CanListen && trusted.CanMapMicrophone && prompts==beforeTrust+1,
                        "an explicitly trusted audio device required another approval");
                }
            }
        }

        private static void AudioSessionCheck(string directory)
        {
            string root=Path.Combine(directory,"audio-tls-fixtures");
            AudioSenderCongestion();
            AudioFocusAndPolicy(root);
            AudioMemberOwnership(root);
            AudioCompatibilityAndBridge(root);
        }
    }
}
