using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DirectDesk
{
    internal sealed class Link
    {
        internal const int DefaultPort = 43852;
        internal const int EncodedLength = 98;
        internal readonly IPAddress Address;
        internal readonly int Port;
        internal readonly byte[] Fingerprint, Token;
        internal readonly bool OneUse;
        internal Link(IPAddress address, int port, byte[] fingerprint, byte[] token,bool oneUse=false)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork || port < 1 || port > 65535 ||
                fingerprint.Length != 32 || token.Length != 32) throw new FormatException("连接码格式有误。");
            Address = address; Port = port; Fingerprint = fingerprint; Token = token; OneUse=oneUse;
        }
        internal string Encode()
        {
            byte[] data = Packet.Make(w => {
                w.Write(Address.GetAddressBytes()); w.Write((ushort)Port); w.Write(Fingerprint); w.Write(Token);
            });
            return "DD1-" + Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        internal Link Bookmark() { return new Link(Address, Port, Fingerprint, new byte[32]); }
        internal static Link Parse(string text)
        {
            string value = (text ?? "").Trim();
            if (!value.StartsWith("DD1-", StringComparison.Ordinal) || value.Length != EncodedLength)
                throw new FormatException("请粘贴完整的 DD1- 连接码，可在目标电脑的「共享本机」中复制。");
            byte[] data = Convert.FromBase64String(value.Substring(4).Replace('-', '+').Replace('_', '/') + "==");
            if (data.Length != 70) throw new FormatException("连接码格式有误。");
            using (var r = Packet.Reader(data))
                return new Link(new IPAddress(r.ReadBytes(4)), r.ReadUInt16(), r.ReadBytes(32), r.ReadBytes(32));
        }
        internal static bool Matches(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int diff = 0;
            for (int i = 0; i < left.Length; i++) diff |= left[i] ^ right[i];
            return diff == 0;
        }
        internal static byte[] Hash(byte[] data) { using (var h = SHA256.Create()) return h.ComputeHash(data); }
    }

    internal sealed class Identity : IDisposable
    {
        internal readonly X509Certificate2 Certificate;
        internal readonly byte[] Token;
        private Identity(X509Certificate2 certificate, byte[] token) { Certificate = certificate; Token = token; }
        internal static Identity Generate()
        {
            // Schannel on .NET Framework needs an accessible Windows key container.
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=DirectDesk", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                var now = DateTimeOffset.UtcNow;
                using (var temporary = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10)))
                {
                    var token = new byte[32];
                    using (var random = RandomNumberGenerator.Create()) random.GetBytes(token);
                    return new Identity(Import(temporary.Export(X509ContentType.Pfx, "")), token);
                }
            }
        }
        private static X509Certificate2 Import(byte[] bytes)
        {
            return new X509Certificate2(bytes, "", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        }
        internal byte[] Export()
        {
            return Packet.Make(w => { w.Write(Token); w.Write(Certificate.Export(X509ContentType.Pfx, "")); });
        }
        internal static Identity Restore(byte[] bytes)
        {
            if (bytes.Length < 33 || bytes.Length > 65536) throw new InvalidDataException("本机身份文件损坏。");
            using (var r = Packet.Reader(bytes))
            {
                byte[] token = r.ReadBytes(32);
                return new Identity(Import(r.ReadBytes(bytes.Length - 32)), token);
            }
        }
        internal Link Invite(IPAddress address, int port) { return new Link(address, port, Link.Hash(Certificate.RawData), Token); }
        public void Dispose() { Certificate.Dispose(); }
    }

    internal static class Vault
    {
        internal static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DirectDesk");
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DirectDesk.UserStorage.v1");
        internal static byte[] Read(string file)
        {
            try { return ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        internal static void Write(string file, byte[] data, bool replace = true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser));
                if (replace && File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        internal static FileStream OpenForUpdate(string file,string busyMessage)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            for (int attempt = 1; ; attempt++)
            {
                try { return new FileStream(file + ".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None); }
                catch (IOException e)
                {
                    int error = e.HResult & 0xffff;
                    if (error != 32 && error != 33) throw;
                    if (attempt == 6) throw new IOException(busyMessage);
                }
                System.Threading.Thread.Sleep(12 * attempt);
            }
        }
        internal static Identity GetIdentity(string directory, bool replace)
        {
            string file = Path.Combine(directory, "host.bin");
            byte[] existing = replace ? null : Read(file);
            if (existing != null) return Identity.Restore(existing);
            var identity = Identity.Generate();
            try { Write(file, identity.Export()); return identity; }
            catch { identity.Dispose(); throw; }
        }
    }

    internal enum SessionMode : byte { Desktop, Files, Watch, Collaborate, Wall }

    internal enum Kind : byte
    {
        Hello = 1, Welcome, Error, Frame, Ack, Pointer, Key, Release, Profile, Ping, Pong, Text,
        ClipGet, ClipPut, ClipData, Notice, Monitor, MonitorReady,
        FileHello, FileList, FileUpload, FileDownload, FileInfo, FileReady, FileChunk, FileEnd, FileDone,
        DeviceChallenge, DeviceSignature, ConnectionInfo, PairStart, PairChallenge, PairProof, PairToken, Participants, FrameRate, FilesStopped,
        CursorState, TrackedPointer, QuickPairStart, PasswordParameters, PasswordProof, PasswordAccepted,
        ClipboardCopyReady, ClipboardCopyIntent, ClipboardCopyResult, ClipboardFilesReady, ClipboardFileOffer, ClipboardFileDownload,
        AudioHello, AudioReady, AudioPcm, AudioAck, AudioStopped, AudioPolicy, ClipboardScope, PasteReady, PasteText
    }
    internal static class DesktopFormat
    {
        // 1.1 peers echo eight-byte pings. Measured RTT timestamps are always nonnegative.
        internal const long FeatureProbe = long.MinValue + 1;
        internal const byte Version = 1;
        internal const int CopyRect = -1, Lossless = -2;
    }
    internal sealed class Packet
    {
        internal const int FrameMax = 40 * 1024 * 1024;
        internal const int TextMax = 256 * 1024;
        internal readonly Kind Type;
        internal readonly byte[] Data;
        internal Packet(Kind type, byte[] data) { Type = type; Data = data; }
        internal static byte[] Make(Action<BinaryWriter> build)
        {
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8, true)) build(w);
                return ms.ToArray();
            }
        }
        internal static BinaryReader Reader(byte[] data) { return new BinaryReader(new MemoryStream(data, false), Encoding.UTF8); }
        internal static void Check(bool condition) { if (!condition) throw new InvalidDataException("收到无效的会话数据。"); }
        internal static byte[] Exact(Stream stream, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n == 0) throw new EndOfStreamException("连接已经关闭。");
                read += n;
            }
            return buffer;
        }
        internal static Packet Read(Stream stream, int limit)
        {
            byte[] header = Exact(stream, 5);
            int size = BitConverter.ToInt32(header, 1);
            var kind = (Kind)header[0];
            int maximum = kind == Kind.Frame ? FrameMax : kind==Kind.ClipboardCopyResult ? TextMax+4 :
                (kind == Kind.PasteText || kind == Kind.ClipPut || kind == Kind.ClipData || kind == Kind.FileList || kind == Kind.FileChunk || kind==Kind.ClipboardFileOffer ? TextMax : 16384);
            Check(size >= 0 && size <= limit && size <= maximum);
            return new Packet(kind, Exact(stream, size));
        }
    }

    internal sealed class Wire
    {
        private readonly Stream stream;
        private readonly object writing = new object();
        internal Wire(Stream value) { stream = value; }
        internal Packet Read(int limit) { return Packet.Read(stream, limit); }
        internal void Send(Kind kind, byte[] data)
        {
            byte[] header = { (byte)kind, 0, 0, 0, 0 };
            Buffer.BlockCopy(BitConverter.GetBytes(data.Length), 0, header, 1, 4);
            lock (writing)
            {
                if (data.Length <= 256)
                {
                    byte[] combined = new byte[5 + data.Length];
                    Buffer.BlockCopy(header, 0, combined, 0, 5);
                    Buffer.BlockCopy(data, 0, combined, 5, data.Length);
                    stream.Write(combined, 0, combined.Length);
                }
                else
                {
                    stream.Write(header, 0, header.Length);
                    stream.Write(data, 0, data.Length);
                }
            }
        }
        internal void Error(string message) { Send(Kind.Error, Encoding.UTF8.GetBytes(message)); }
    }
    internal sealed class Quality
    {
        internal readonly string Name;
        internal readonly int LongEdge, DefaultFps, Jpeg, MaxPendingFrames;
        private Quality(string name, int edge, int fps, int jpeg, int maxPendingFrames)
        { Name = name; LongEdge = edge; DefaultFps = fps; Jpeg = jpeg; MaxPendingFrames = maxPendingFrames; }
        public override string ToString() { return Name; }
        internal static readonly Quality[] All = {
            new Quality("流畅 · 1280", 1280, 60, 64, 6), new Quality("均衡 · 1920", 1920, 30, 81, 3),
            new Quality("局域网高清 · 最高 4K", 4096, 60, 91, 3)
        };
        internal static readonly string[] NetworkNames = { "流畅", "均衡", "清晰" };
        internal static readonly int[] FrameRates = { 30, 60 };
        internal static int ValidFrameRate(int fps) { Packet.Check(fps == 30 || fps == 60); return fps; }
        internal static bool AdjustableIn(SessionMode mode)
        { return mode == SessionMode.Desktop || mode == SessionMode.Watch || mode == SessionMode.Collaborate; }
        internal static readonly Quality Thumbnail = new Quality("屏幕墙预览", 640, 4, 62, 2);
        internal static int Valid(int index) { Packet.Check(index >= 0 && index < All.Length); return index; }
        internal System.Drawing.Size SizeFor(System.Drawing.Size native)
        {
            double scale = Math.Min(1.0, Math.Min((double)LongEdge / Math.Max(native.Width, native.Height),
                Math.Sqrt(8388608.0 / ((double)native.Width * native.Height))));
            return new System.Drawing.Size(Math.Max(1, (int)(native.Width * scale)), Math.Max(1, (int)(native.Height * scale)));
        }
    }
    internal sealed class Adapter
    {
        internal IPAddress Address;
        internal string Name, Id;
        internal NetworkInterfaceType Type;
        internal bool HasGateway, IsVirtual;
        public override string ToString() { return Name + "   ·   " + Address; }
        private bool Benchmark { get { var b = Address.GetAddressBytes(); return b[0] == 198 && (b[1] == 18 || b[1] == 19); } }
        private bool LinkLocal { get { var b = Address.GetAddressBytes(); return b[0] == 169 && b[1] == 254; } }
        internal string AddressHint
        {
            get
            {
                if (Benchmark) return "这是基准测试网段。局域网连接通常应选择实际使用的以太网或 Wi-Fi 网卡。";
                if (LinkLocal) return "这是链路本地地址，适用于同一链路上的设备。";
                return "";
            }
        }
        private int Priority
        {
            get
            {
                if (LinkLocal) return 7;
                if (Benchmark) return 6;
                if (IsVirtual || Type == NetworkInterfaceType.Tunnel || Type == NetworkInterfaceType.Ppp) return 5;
                bool lan = Type == NetworkInterfaceType.Ethernet || Type == NetworkInterfaceType.Wireless80211 ||
                    Type == NetworkInterfaceType.GigabitEthernet || Type == NetworkInterfaceType.FastEthernetFx || Type == NetworkInterfaceType.FastEthernetT;
                var b = Address.GetAddressBytes();
                bool privateAddress = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                if (lan && (privateAddress || HasGateway)) return 0;
                if (privateAddress) return 1;
                return HasGateway ? 2 : 3;
            }
        }
        internal static List<Adapter> Ordered(IEnumerable<Adapter> candidates)
        {
            return candidates.OrderBy(a => a.Priority).ThenByDescending(a => a.HasGateway)
                .ThenBy(a => a.Name,StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Address.ToString(),StringComparer.Ordinal).ToList();
        }
        internal static Adapter Preferred(IList<Adapter> candidates,string id,string address)
        {
            if (!string.IsNullOrEmpty(id))
            {
                var same = candidates.Where(a => string.Equals(a.Id,id,StringComparison.OrdinalIgnoreCase));
                return same.FirstOrDefault(a => a.Address.ToString() == address) ?? same.FirstOrDefault();
            }
            if (!string.IsNullOrEmpty(address)) return candidates.FirstOrDefault(a => a.Address.ToString() == address);
            return candidates.FirstOrDefault();
        }
        internal static List<Adapter> List()
        {
            var result = new List<Adapter>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var properties = nic.GetIPProperties();
                    bool gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    string description = nic.Name + " " + nic.Description;
                    bool virtualInterface = VirtualNames.Any(n => description.IndexOf(n,StringComparison.OrdinalIgnoreCase) >= 0);
                    foreach (var ua in properties.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                        byte first = ua.Address.GetAddressBytes()[0];
                        if (first == 0 || first >= 224) continue;
                        result.Add(new Adapter { Id = nic.Id, Address = ua.Address, Name = nic.Name, Type = nic.NetworkInterfaceType,
                            HasGateway = gateway, IsVirtual = virtualInterface });
                    }
                }
                catch (NetworkInformationException) { /* An interface may disappear while Windows refreshes the list. */ }
            }
            return Ordered(result);
        }
        private static readonly string[] VirtualNames = { "vEthernet","Hyper-V Virtual","VMware Virtual","VirtualBox","Wintun","WireGuard","TAP-Windows","Tailscale","ZeroTier" };
    }
}
