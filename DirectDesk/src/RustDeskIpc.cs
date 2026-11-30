using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace DirectDesk
{
    // RustDesk 1.5.3's local UI protocol. Only the owned receiver is allowed to answer these requests.
    internal static class RustDeskIpc
    {
        private const string Pipe = @"RustDesk\query";
        private const int Limit = 4096;
        private static readonly Encoding Utf8 = new UTF8Encoding(false,true);

        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern bool WaitNamedPipe(string name,uint timeout);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);

        internal static bool IsOccupied()
        {
            return WaitNamedPipe(@"\\.\pipe\"+Pipe,1) || Marshal.GetLastWin32Error()!=2;
        }

        internal static string ReadStatus(RustDeskProcess receiver,CancellationToken cancel,out bool online)
        {
            using (var pipe=Open(receiver,cancel))
            using (cancel.Register(pipe.Dispose))
            {
                var identity=Reply(pipe,"{\"t\":\"Config\",\"c\":[\"id\",null]}","Config");
                string id=identity.Length==2 && Equals(identity[0],"id") ? identity[1] as string : null;
                var status=Reply(pipe,"{\"t\":\"OnlineStatus\",\"c\":null}","OnlineStatus");
                online=status.Length==2 && status[0] is int && (int)status[0]>0 && Equals(status[1],true);
                return RustDeskClient.ValidId(id) ? id : null;
            }
        }

        internal static string ReadTemporaryPassword(RustDeskProcess receiver,CancellationToken cancel)
        {
            using (var pipe=Open(receiver,cancel))
            using (cancel.Register(pipe.Dispose))
            {
                var value=Reply(pipe,"{\"t\":\"Config\",\"c\":[\"temporary-password\",null]}","Config");
                var password=value.Length==2 && Equals(value[0],"temporary-password") ? value[1] as string : null;
                if (string.IsNullOrWhiteSpace(password) || password.Length>32) return null;
                foreach (char c in password) if (char.IsControl(c)) return null;
                return password;
            }
        }

        private static NamedPipeClientStream Open(RustDeskProcess receiver,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var pipe=new NamedPipeClientStream(".",Pipe,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
            try
            {
                pipe.Connect(400);
                uint pid;
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid) || !receiver.Owns(pid))
                    throw new IOException("当前通道由另一个 RustDesk 实例占用。");
                return pipe;
            }
            catch { pipe.Dispose(); throw; }
        }

        private static object[] Reply(Stream stream,string request,string expected)
        {
            byte[] outgoing=Frame(Utf8.GetBytes(request));
            stream.Write(outgoing,0,outgoing.Length);
            stream.Flush();
            var json=new JavaScriptSerializer { MaxJsonLength=Limit, RecursionLimit=8 };
            var response=json.DeserializeObject(Utf8.GetString(ReadFrame(stream))) as IDictionary<string,object>;
            object type, data;
            if (response==null || !response.TryGetValue("t",out type) || !Equals(type,expected) ||
                !response.TryGetValue("c",out data) || !(data is object[]))
                throw new InvalidDataException("跨网组件返回了无法识别的状态。");
            return (object[])data;
        }

        internal static byte[] Frame(byte[] bytes)
        {
            if (bytes.Length==0 || bytes.Length>Limit) throw new InvalidDataException("无效的跨网组件消息长度。");
            int width=bytes.Length<=63 ? 1 : 2;
            int header=(bytes.Length<<2)|(width-1);
            var result=new byte[width+bytes.Length];
            for (int i=0;i<width;i++) result[i]=(byte)(header>>(i*8));
            Buffer.BlockCopy(bytes,0,result,width,bytes.Length);
            return result;
        }

        internal static byte[] ReadFrame(Stream stream)
        {
            int first=stream.ReadByte();
            if (first<0) throw new EndOfStreamException();
            int width=(first&3)+1;
            uint header=(uint)first;
            for (int i=1;i<width;i++)
            {
                int next=stream.ReadByte();
                if (next<0) throw new EndOfStreamException();
                header|=(uint)next<<(8*i);
            }
            uint length=header>>2;
            if (length==0 || length>Limit) throw new InvalidDataException("无效的跨网组件消息长度。");
            var bytes=new byte[length];
            for (int offset=0;offset<bytes.Length;)
            {
                int read=stream.Read(bytes,offset,bytes.Length-offset);
                if (read==0) throw new EndOfStreamException();
                offset+=read;
            }
            return bytes;
        }
    }
}
