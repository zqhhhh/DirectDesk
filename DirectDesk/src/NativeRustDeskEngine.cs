using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DirectDesk
{
    internal sealed class NativeRustDeskFrame : IDisposable
    {
        internal readonly int Width, Height, Stride;
        internal readonly byte[] Pixels;
        private NativeRustDeskFramePool owner;

        internal NativeRustDeskFrame(NativeRustDeskFramePool owner,int width,int height,int stride,byte[] pixels)
        { this.owner=owner; Width=width; Height=height; Stride=stride; Pixels=pixels; }

        public void Dispose()
        {
            var pool=Interlocked.Exchange(ref owner,null);
            if(pool!=null) pool.Return(Pixels);
        }
    }

    internal sealed class NativeRustDeskFramePool
    {
        private readonly object gate=new object();
        private byte[] spare;
        private bool stopped;

        internal NativeRustDeskFrame Rent(int width,int height,int stride)
        {
            int size=checked(stride*height);
            byte[] buffer;
            lock(gate)
            {
                buffer=spare;
                spare=null;
            }
            if(buffer==null || buffer.Length!=size) buffer=new byte[size];
            return new NativeRustDeskFrame(this,width,height,stride,buffer);
        }

        internal void Return(byte[] buffer)
        {
            lock(gate)
            {
                if(!stopped && spare==null) spare=buffer;
            }
        }

        internal void Stop()
        {
            lock(gate)
            {
                stopped=true;
                spare=null;
            }
        }
    }

    internal interface INativeViewerChannel : IDisposable
    {
        event Action<string,IDictionary<string,object>> Message;
        event Action<NativeRustDeskFrame> Frame;
        event Action<string> Closed;
        void Send(string command,params object[] fields);
        bool SendPointerMove(int x,int y);
        void CloseGracefully();
    }

    internal sealed class NativeRustDeskEngine : INativeViewerChannel
    {
        private const int FrameLimit=64*1024*1024, ControlLimit=64*1024;
        private static readonly Encoding Utf8=new UTF8Encoding(false,true);
        private readonly Process process;
        private readonly RustDeskProcess owner;
        private readonly NativeRustDeskCommandQueue pending=new NativeRustDeskCommandQueue();
        private readonly NativeRustDeskFramePool framePool=new NativeRustDeskFramePool();
        private readonly TaskCompletionSource<bool> finished=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string mode;
        private int started, stopped, closed, closing, hello;
        public event Action<string,IDictionary<string,object>> Message;
        public event Action<NativeRustDeskFrame> Frame;
        public event Action<string> Closed;
        internal Task Completion { get { return finished.Task; } }

        internal static bool IsBundled
        {
            get { return typeof(NativeRustDeskEngine).Assembly.GetManifestResourceInfo("DirectDesk.NativeEngineDigest")!=null; }
        }

        internal static NativeRustDeskEngine Start(string mode,string accountSystemProxy=null)
        {
            if(mode!="controller" && mode!="receiver" && mode!="account" && mode!="probe") throw new ArgumentException("Engine mode.");
            string path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"RustDesk","DirectDeskEngine.exe");
            using(var expected=typeof(NativeRustDeskEngine).Assembly.GetManifestResourceStream("DirectDesk.NativeEngineDigest"))
            {
                if(expected==null || !File.Exists(path)) throw new FileNotFoundException("此安装包缺少 DirectDesk 原生跨网引擎。");
                using(var reader=new StreamReader(expected,Utf8))
                using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                using(var sha=SHA256.Create())
                {
                    if(!string.Equals(BitConverter.ToString(sha.ComputeHash(file)).Replace("-",""),
                        reader.ReadToEnd().Trim(),StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("原生跨网引擎校验失败。");
                    return new NativeRustDeskEngine(path,mode,accountSystemProxy);
                }
            }
        }

        private NativeRustDeskEngine(string path,string mode,string accountSystemProxy)
        {
            this.mode=mode;
            var start=new ProcessStartInfo(path,mode) {
                CreateNoWindow=true, UseShellExecute=false, WorkingDirectory=Path.GetDirectoryName(path),
                RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true
            };
            string profile=mode=="account" ? "controller" : mode;
            start.EnvironmentVariables["DIRECTDESK_RUST_PROFILE"]=Path.Combine(Vault.DirectoryPath,"RustEngine",profile,"config");
            start.EnvironmentVariables.Remove("DIRECTDESK_ACCOUNT_SYSTEM_PROXY");
            if(mode=="account" && !string.IsNullOrEmpty(accountSystemProxy))
                start.EnvironmentVariables["DIRECTDESK_ACCOUNT_SYSTEM_PROXY"]=accountSystemProxy;
            process=Process.Start(start);
            if(process==null) throw new InvalidOperationException("无法启动原生跨网引擎。");
            try { owner=RustDeskProcess.OwnRunning(process); }
            catch
            {
                try { if(!process.HasExited) process.Kill(); }
                finally { process.Dispose(); }
                throw;
            }
        }

        // Register handlers before starting the streams. The child remains inert until this handshake.
        internal void Begin()
        {
            if(Volatile.Read(ref stopped)!=0) return;
            if(Interlocked.Exchange(ref started,1)!=0) return;
            var input=process.StandardInput.BaseStream;
            var output=process.StandardOutput.BaseStream;
            var errors=process.StandardError.BaseStream;
            Task.Run(()=>{ try { errors.CopyTo(Stream.Null); } catch (IOException) { } catch (ObjectDisposedException) { } });
            Task.Run(()=>Read(output));
            Task.Run(()=>Write(input));
            Task.Delay(5000).ContinueWith(task=>{
                if(Volatile.Read(ref stopped)==0 && Volatile.Read(ref hello)==0)
                    Finish("原生跨网引擎启动超时。");
            },TaskScheduler.Default);
        }

        public void Send(string command,params object[] fields)
        {
            if(Volatile.Read(ref stopped)!=0) return;
            var values=new Dictionary<string,object> {{"command",command}};
            if(fields.Length%2!=0) throw new ArgumentException("Engine command fields.");
            for(int i=0;i<fields.Length;i+=2) values.Add((string)fields[i],fields[i+1]);
            string line=new JavaScriptSerializer { MaxJsonLength=ControlLimit,RecursionLimit=8 }.Serialize(values);
            if(!pending.TryAdd(line) && Volatile.Read(ref stopped)==0)
                Finish("跨网引擎指令队列已满。请重新连接。");
        }

        public bool SendPointerMove(int x,int y)
        {
            return Volatile.Read(ref stopped)==0 && pending.TryMove(x,y);
        }

        private void Write(Stream input)
        {
            try
            {
                using(var writer=new StreamWriter(input,Utf8) { AutoFlush=true,NewLine="\n" })
                {
                    writer.WriteLine("DIRECTDESK/1");
                    string line;
                    while((line=pending.Take())!=null) writer.WriteLine(line);
                }
            }
            catch (Exception) { if(Volatile.Read(ref stopped)==0) Finish("向跨网引擎发送指令失败。"); }
        }

        private void Read(Stream output)
        {
            bool ready=false;
            try
            {
                var json=new JavaScriptSerializer { MaxJsonLength=ControlLimit,RecursionLimit=12 };
                var length=new byte[4];
                var dimensions=new byte[12];
                while(Volatile.Read(ref stopped)==0)
                {
                    Exact(output,length);
                    int count=BitConverter.ToInt32(length,0), kind=output.ReadByte();
                    if(count<=1 || kind<0) throw new InvalidDataException();
                    if(kind==0 && count<=ControlLimit+1)
                    {
                        var data=json.DeserializeObject(Utf8.GetString(Exact(output,count-1))) as IDictionary<string,object>;
                        object name, protocol, engineMode;
                        if(data==null || !data.TryGetValue("event",out name) || !(name is string)) throw new InvalidDataException();
                        if(!ready)
                        {
                            ready=Equals(name,"hello") && data.TryGetValue("protocol",out protocol) && Equals(protocol,1)
                                && data.TryGetValue("mode",out engineMode) && Equals(engineMode,mode);
                            if(!ready) throw new InvalidDataException();
                            Volatile.Write(ref hello,1);
                            continue;
                        }
                        var handler=Message; if(handler!=null) handler((string)name,data);
                    }
                    else if(ready && mode=="controller" && kind==1 && count>13 && count<=FrameLimit+13)
                    {
                        Exact(output,dimensions);
                        int width=BitConverter.ToInt32(dimensions,0), height=BitConverter.ToInt32(dimensions,4),
                            stride=BitConverter.ToInt32(dimensions,8);
                        if(width<1 || width>8192 || height<1 || height>8192 || stride<width*4 || stride>width*4+4096 ||
                            (long)stride*height!=count-13) throw new InvalidDataException();
                        var frame=framePool.Rent(width,height,stride);
                        try
                        {
                            Exact(output,frame.Pixels);
                            var handler=Frame;
                            if(handler!=null)
                            {
                                // The single viewer owns the lease through display or discard.
                                handler(frame);
                                frame=null;
                            }
                        }
                        finally { if(frame!=null) frame.Dispose(); }
                    }
                    else throw new InvalidDataException();
                }
            }
            catch (Exception e)
            {
                if(Volatile.Read(ref stopped)==0)
                    Finish(e is EndOfStreamException ? "跨网引擎已退出。" : "跨网引擎连接失效。");
            }
        }

        private static byte[] Exact(Stream stream,int size)
        {
            var bytes=new byte[size];
            Exact(stream,bytes);
            return bytes;
        }

        private static void Exact(Stream stream,byte[] bytes)
        {
            for(int read=0;read<bytes.Length;)
            {
                int next=stream.Read(bytes,read,bytes.Length-read);
                if(next==0) throw new EndOfStreamException();
                read+=next;
            }
        }

        private void Finish(string reason)
        {
            if(Interlocked.Exchange(ref closed,1)!=0) return;
            Dispose();
            var handler=Closed; if(handler!=null) handler(reason);
        }

        public void CloseGracefully()
        {
            if(Volatile.Read(ref stopped)!=0 || Interlocked.Exchange(ref closing,1)!=0) return;
            Send("close");
            Task.Run(() => {
                try { process.WaitForExit(600); }
                catch(InvalidOperationException) { }
                finally { Dispose(); }
            });
        }

        public void Dispose()
        {
            if(Interlocked.Exchange(ref stopped,1)!=0) return;
            pending.CompleteAdding();
            framePool.Stop();
            owner.Dispose();
            try { process.WaitForExit(300); }
            catch(InvalidOperationException) { }
            finally { process.Dispose(); finished.TrySetResult(true); }
        }
    }
}
