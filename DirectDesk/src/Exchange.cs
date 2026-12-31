using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DirectDesk
{
    internal static class Transport
    {
        internal static SslStream Connect(TcpClient client, Link invite)
        {
            return ConnectTls(client, invite.Address, invite.Port, pin => Link.Matches(invite.Fingerprint, pin));
        }
        internal static SslStream ConnectTls(TcpClient client, System.Net.IPAddress address, int port, Func<byte[],bool> acceptCertificate)
        {
            var attempt = client.BeginConnect(address, port, null, null);
            using (var wait = attempt.AsyncWaitHandle)
            {
                if (!wait.WaitOne(6500)) throw new TimeoutException("未连到目标电脑，请核对共享网卡、VPN 和入站防火墙。");
                client.EndConnect(attempt);
            }
            client.NoDelay = true; client.ReceiveTimeout = client.SendTimeout = 8000;
            bool mismatch = false;
            var ssl = new SslStream(client.GetStream(), false, (sender, cert, chain, errors) => {
                mismatch = cert == null || !acceptCertificate(Link.Hash(cert.GetRawCertData()));
                return !mismatch;
            });
            try { ssl.AuthenticateAsClient("DirectDesk", null, SslProtocols.Tls12, false); return ssl; }
            catch
            {
                ssl.Dispose();
                if (mismatch) throw new AuthenticationException("远端身份与连接码不符。请从目标电脑取得最新连接码。");
                throw;
            }
        }
        internal static Packet Expect(Wire channel, Kind expected, int limit)
        {
            var p = channel.Read(limit);
            if (p.Type == Kind.Error) throw new InvalidOperationException(Encoding.UTF8.GetString(p.Data));
            Packet.Check(p.Type == expected); return p;
        }
    }
    internal sealed class ExchangeOptions
    {
        internal string Directory;
        internal string HostAlias;
        internal PasswordSetting PasswordSetting;
        internal bool AllowCollaboration;
        internal bool AllowSystemAudio, AllowMicrophoneMapping;
        internal SessionAudioDevices AudioDevices { get; set; }
        internal Func<bool> DesktopUnlocked;
        internal Func<string> ReadClipboard;
        internal RemoteTextCopy CopiedText;
        internal Action<string> WriteClipboard;
        internal Func<string,uint> WritePaste;
        internal Func<IntPtr> PasteTarget;
        internal Action<string> Activity;
        internal void Notify(string message) { var callback = Activity; if (callback != null) callback(message); }
    }
    internal sealed class SharedFile
    {
        internal readonly string Name;
        internal readonly long Length;
        internal SharedFile(string name, long length) { Name = name; Length = length; }
        public override string ToString() { return Name + "    ·    " + FileExchange.Size(Length); }
    }
    internal static class FileExchange
    {
        private const int MaxNameLength = 220;
        private static readonly Encoding FileNameEncoding = new UTF8Encoding(false, true);
        internal static readonly string DefaultDirectory = Path.Combine(Vault.DirectoryPath, "收发文件");
        internal static string Size(long bytes)
        {
            if (bytes >= 1073741824) return (bytes / 1073741824.0).ToString("0.##") + " GiB";
            if (bytes >= 1048576) return (bytes / 1048576.0).ToString("0.##") + " MiB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("0.#") + " KiB";
            return bytes + " B";
        }
        internal static string CleanName(string name,int maxLength = MaxNameLength)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > maxLength || name[0] == '.' ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != Path.GetFileName(name) ||
                name.TrimEnd(' ', '.') != name || Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || name.Any(c => char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format))
                throw new InvalidDataException("文件名不适用于 Windows 收发文件夹。");
            try { FileNameEncoding.GetByteCount(name); }
            catch (EncoderFallbackException) { throw new InvalidDataException("文件名包含无效的 Unicode 字符。"); }
            return name;
        }
        internal static string ReadName(BinaryReader reader, int maxLength = MaxNameLength)
        {
            // BinaryWriter prefixes a UTF-8 string with a 7-bit byte count. Bound it before allocating.
            int size = reader.ReadByte();
            if ((size & 128) != 0)
            {
                int high = reader.ReadByte(); Packet.Check(high > 0 && high < 128);
                size = (size & 127) | (high << 7);
            }
            Packet.Check(size > 0 && size <= 3 * maxLength);
            return CleanName(FileNameEncoding.GetString(Packet.Exact(reader.BaseStream, size)), maxLength);
        }
        internal static bool Listed(FileInfo file)
        {
            if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0) return false;
            try { CleanName(file.Name); return true; } catch (InvalidDataException) { return false; }
        }
        internal static void SendStream(Wire wire, Stream file, long length, Action<long,long> progress)
        {
            var buffer = new byte[65536];
            long total = 0;
            using (var hash = SHA256.Create())
            {
                while (total < length)
                {
                    int n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, length - total));
                    if (n == 0) throw new EndOfStreamException("源文件长度已改变。");
                    byte[] block = buffer;
                    if (n != buffer.Length) { block = new byte[n]; Buffer.BlockCopy(buffer, 0, block, 0, n); }
                    wire.Send(Kind.FileChunk, block);
                    hash.TransformBlock(block, 0, n, block, 0); total += n;
                    if (progress != null) progress(total, length);
                }
                hash.TransformFinalBlock(new byte[0], 0, 0); wire.Send(Kind.FileEnd, hash.Hash);
            }
        }
        internal static void ReceiveStream(Wire wire, Stream file, long length, Action<long,long> progress)
        {
            Packet.Check(length >= 0);
            long total = 0;
            using (var hash = SHA256.Create())
            {
                while (total < length)
                {
                    byte[] block = Transport.Expect(wire, Kind.FileChunk, 65536).Data;
                    Packet.Check(block.Length > 0 && block.Length <= length - total);
                    file.Write(block, 0, block.Length); hash.TransformBlock(block, 0, block.Length, block, 0);
                    total += block.Length; if (progress != null) progress(total, length);
                }
                byte[] digest = Transport.Expect(wire, Kind.FileEnd, 128).Data;
                hash.TransformFinalBlock(new byte[0], 0, 0);
                if (!Link.Matches(digest, hash.Hash)) throw new InvalidDataException("文件校验失败，已取消保存。");
            }
        }
        internal static string CollisionName(string name, int copy, int maxLength)
        {
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            string suffix = " (" + copy + ")";
            int room = maxLength - suffix.Length - ext.Length;
            return room > 0 ? Prefix(stem,room) + suffix + ext : Prefix(name,maxLength - suffix.Length) + suffix;
        }
        internal static string Place(string temp, string directory, string name, int maxLength = MaxNameLength)
        {
            CleanName(name, maxLength);
            for (int copy = 0; copy < 10000; copy++)
            {
                string candidate = copy == 0 ? name : CollisionName(name, copy, maxLength);
                string target = PathForIo(Path.Combine(directory, candidate));
                try { File.Move(temp, target); return candidate; }
                catch (IOException) { if (!File.Exists(target) && !Directory.Exists(target)) throw; }
            }
            throw new IOException("同名文件过多，请更换文件名。");
        }
        private static string Prefix(string text,int limit)
        {
            if (text.Length <= limit) return text;
            if (char.IsHighSurrogate(text[limit-1])) limit--;
            return text.Substring(0,limit);
        }
        internal static string PathForIo(string path)
        {
            if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            string full = Path.GetFullPath(path);
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }
        internal static string TempFile(string folder) { return PathForIo(Path.Combine(folder, ".directdesk-" + Guid.NewGuid().ToString("N") + ".part")); }
        private static Action<long,long> HostProgress(ExchangeOptions options, string label)
        {
            if (options.Activity == null) return null;
            var clock = Stopwatch.StartNew(); long last = -400;
            return (done,total) => {
                long now = clock.ElapsedMilliseconds;
                if (now - last < 400 && done != total) return;
                last = now; options.Notify(label + "  ·  " + Size(done) + " / " + Size(total));
            };
        }
        private static void SendFile(Wire wire, FileStream file, string name, ExchangeOptions options, Action<string> started)
        {
            long length = file.Length;
            string label = "正在发送 " + name;
            started(label); options.Notify(label + " · " + Size(length));
            wire.Send(Kind.FileInfo, BitConverter.GetBytes(length));
            SendStream(wire, file, length, HostProgress(options, label));
            Transport.Expect(wire, Kind.FileDone, 128);
            options.Notify("已发送 " + name + " · " + Size(length));
        }
        internal static void Serve(Wire wire, ExchangeOptions options, Action<string> started, Func<string,string,string,string> commit,
            HostClipboardFiles clipboardFiles = null)
        {
            try
            {
                wire.Send(Kind.FileReady, new byte[0]);
                var command = wire.Read(2048);
                if (command.Type == Kind.ClipboardFileDownload)
                {
                    if (clipboardFiles == null) throw new InvalidDataException("本次会话没有可粘贴的文件。");
                    Packet.Check(command.Data.Length == 20);
                    using (var r = Packet.Reader(command.Data))
                    {
                        var id = new Guid(r.ReadBytes(16)); int index = r.ReadInt32(); string name;
                        using (var file = clipboardFiles.Open(id, index, out name)) SendFile(wire, file, name, options, started);
                    }
                    return;
                }
                var dir = Directory.CreateDirectory(options.Directory);
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("收发文件夹不能是重定向链接。");
                if (command.Type == Kind.FileList)
                {
                    var files = dir.EnumerateFiles().Where(Listed).OrderByDescending(f => f.LastWriteTimeUtc).Take(200).ToArray();
                    wire.Send(Kind.FileList, Packet.Make(w => {
                        w.Write((ushort)files.Length); foreach (var f in files) { w.Write(f.Name); w.Write(f.Length); }
                    }));
                    return;
                }
                using (var r = Packet.Reader(command.Data))
                {
                    string name = ReadName(r);
                    if (command.Type == Kind.FileUpload)
                    {
                        long length = r.ReadInt64(); Packet.Check(length >= 0);
                        started("正在接收 " + name);
                        string temp = TempFile(dir.FullName);
                        try
                        {
                            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                options.Notify("正在接收 " + name + " · " + Size(length));
                                wire.Send(Kind.FileReady, new byte[0]); ReceiveStream(wire, file, length, HostProgress(options, "正在接收 " + name));
                            }
                            string actual = commit(temp, dir.FullName, name);
                            options.Notify("已收到 " + actual + " · " + Size(length));
                            wire.Send(Kind.FileDone, Encoding.UTF8.GetBytes(actual));
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    }
                    else if (command.Type == Kind.FileDownload)
                    {
                        var info = new FileInfo(Path.Combine(dir.FullName, name));
                        if (!info.Exists || !Listed(info)) throw new IOException("远端文件已移除，或不可共享。");
                        using (var file = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                            SendFile(wire, file, name, options, started);
                    }
                    else throw new InvalidDataException("未知文件请求。");
                }
            }
            catch (Exception e) { try { wire.Error(e.Message); } catch { } }
        }
    }
    internal sealed class FileClient : IDisposable
    {
        private readonly TcpClient client = new TcpClient(AddressFamily.InterNetwork);
        private readonly Link invite;
        private readonly byte[] ticket;
        private SslStream ssl;
        internal bool WaitingForUploadReceipt { get; private set; }
        internal FileClient(Link link, byte[] sessionTicket) { invite = link; ticket = sessionTicket; }
        private Wire Open()
        {
            ssl = Transport.Connect(client, invite); var wire = new Wire(ssl);
            wire.Send(Kind.FileHello, ticket); Transport.Expect(wire, Kind.FileReady, 2048);
            client.ReceiveTimeout = client.SendTimeout = 30000; return wire;
        }
        internal List<SharedFile> List()
        {
            var wire = Open(); wire.Send(Kind.FileList, new byte[0]);
            using (var r = Packet.Reader(Transport.Expect(wire, Kind.FileList, Packet.TextMax).Data))
            {
                var result = new List<SharedFile>(); int count = r.ReadUInt16(); Packet.Check(count <= 200);
                for (int i = 0; i < count; i++)
                {
                    string name = FileExchange.ReadName(r); long length = r.ReadInt64();
                    Packet.Check(length >= 0); result.Add(new SharedFile(name, length));
                }
                return result;
            }
        }
        internal string Upload(string path, Action<long,long> progress)
        {
            string name = FileExchange.CleanName(Path.GetFileName(path));
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var wire = Open(); long size = file.Length;
                if (progress != null) progress(0,size);
                wire.Send(Kind.FileUpload, Packet.Make(w => { w.Write(name); w.Write(size); }));
                Transport.Expect(wire, Kind.FileReady, 2048); FileExchange.SendStream(wire, file, size, progress);
                WaitingForUploadReceipt = true;
                // Older peers can append a collision suffix to a full-length name.
                string saved = FileExchange.CleanName(Encoding.UTF8.GetString(Transport.Expect(wire,Kind.FileDone,2048).Data),255);
                WaitingForUploadReceipt = false; return saved;
            }
        }
        internal void Download(string name,string target,Action<long,long> progress,bool replaceExisting = false,CancellationToken cancel = default(CancellationToken))
        {
            string path = Path.GetFullPath(target);
            string safe = FileExchange.CleanName(name);
            ReceiveFile(Kind.FileDownload, Packet.Make(w => w.Write(safe)), Path.GetDirectoryName(path),progress,cancel,temp => {
                if (replaceExisting && File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
                return path;
            });
        }
        internal string DownloadToDirectory(string name,string directory,Action<long,long> progress,CancellationToken cancel)
        {
            string safe = FileExchange.CleanName(name);
            return ReceiveFile(Kind.FileDownload, Packet.Make(w => w.Write(safe)), directory,progress,cancel,
                temp => Path.Combine(directory,FileExchange.Place(temp,directory,safe)));
        }
        internal string DownloadClipboardFile(ClipboardFileOffer offer, int index, string directory,
            Action<long,long> progress, CancellationToken cancel)
        {
            Packet.Check(offer != null && index >= 0 && index < offer.Files.Length);
            var entry = offer.Files[index];
            string name = FileExchange.CleanName(entry.Name, ClipboardFileOffer.MaxNameLength);
            string folder = Path.GetFullPath(directory);
            byte[] command = Packet.Make(w => { w.Write(offer.Id.ToByteArray()); w.Write(index); });
            using (cancel.Register(Abort))
            {
                try
                {
                    return ReceiveFile(Kind.ClipboardFileDownload, command, folder, progress, cancel,
                        temp => FileExchange.PathForIo(Path.Combine(folder,FileExchange.Place(temp,folder,name,ClipboardFileOffer.MaxNameLength))), entry.Length);
                }
                catch { cancel.ThrowIfCancellationRequested(); throw; }
            }
        }
        private string ReceiveFile(Kind kind, byte[] command, string directory,Action<long,long> progress,CancellationToken cancel,
            Func<string,string> publish, long? expectedLength = null)
        {
            cancel.ThrowIfCancellationRequested();
            var wire = Open(); wire.Send(kind,command);
            var info = Transport.Expect(wire, Kind.FileInfo, 2048); Packet.Check(info.Data.Length == 8);
            long length = BitConverter.ToInt64(info.Data, 0);
            Packet.Check(length >= 0 && (!expectedLength.HasValue || length == expectedLength.Value));
            if (progress != null) progress(0,length);
            string temp = FileExchange.TempFile(directory);
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    FileExchange.ReceiveStream(wire, file, length, progress);
                cancel.ThrowIfCancellationRequested();
                string saved = publish(temp);
                // The verified local file is final even if the connection drops before its receipt arrives.
                try { wire.Send(Kind.FileDone,new byte[0]); }
                catch (IOException) { } catch (SocketException) { } catch (ObjectDisposedException) { }
                return saved;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal void Abort() { client.Close(); }
        public void Dispose() { client.Close(); if (ssl != null) ssl.Dispose(); }
    }
}
