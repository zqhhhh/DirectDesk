using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DirectDesk
{
    [Flags]
    internal enum ShareAccess : ushort { View = 0, Control = 1, Clipboard = 2, Files = 4, OtherDisplays = 8, FilesOnly = 16, Collaborate = 32, FileClipboard = 64, SystemAudio = 128, MicrophoneMapping = 256 }

    internal sealed class TrustedDevice
    {
        internal readonly string Id;
        public string Name { get; private set; }
        internal readonly byte[] PublicKey;
        internal readonly ShareAccess Access;
        internal TrustedDevice(byte[] publicKey, string name, ShareAccess access = ShareAccess.View)
        {
            Packet.Check(name.Length > 0 && name.Length <= 63 && name.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '.' || c == '_'));
            Packet.Check(publicKey.Length == 72);
            Packet.Check(((int)access & ~511) == 0);
            PublicKey = publicKey; Id = BitConverter.ToString(Link.Hash(publicKey)).Replace("-", ""); Name = name; Access = access;
        }
        public string ShortId { get { return Id.Substring(0, 4) + " " + Id.Substring(4, 4) + " " + Id.Substring(8, 4) + " " + Id.Substring(12, 4); } }
        internal static string Describe(ShareAccess access)
        {
            if ((access & ShareAccess.FilesOnly) != 0) return "仅收发指定文件夹内的文件";
            var parts = new List<string> { (access & ShareAccess.Control) != 0 ? "查看画面、操作键鼠" : "查看画面" };
            if ((access & ShareAccess.Clipboard) != 0) parts.Add("交换文本");
            if ((access & ShareAccess.Files) != 0) parts.Add("收发文件");
            if ((access & ShareAccess.FileClipboard) != 0) parts.Add("复制远端选中的文件到本机");
            if ((access & ShareAccess.OtherDisplays) != 0) parts.Add("查看和切换其他已共享屏幕");
            if ((access & ShareAccess.Collaborate) != 0) parts.Add("与其他成员共同操作");
            if ((access & ShareAccess.SystemAudio) != 0) parts.Add("听本机播放的声音");
            if ((access & ShareAccess.MicrophoneMapping) != 0) parts.Add("将对方麦克风输入本机应用");
            return string.Join("、", parts);
        }
        internal bool Covers(ShareAccess request)
        {
            if ((request & ShareAccess.FilesOnly) != 0) return (Access & ShareAccess.Files) != 0;
            return (Access & ShareAccess.FilesOnly) == 0 && (request & ~Access) == 0;
        }
    }

    internal static class DeviceProof
    {
        private static readonly object keyGate = new object();
        private static CngKey LoadKey(string directory)
        {
            string file = Path.Combine(directory, "controller-key.bin");
            lock (keyGate)
            {
                var saved = Vault.Read(file);
                if (saved == null)
                {
                    using (var generated = CngKey.Create(CngAlgorithm.ECDsaP256, null,
                        new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.AllowPlaintextExport }))
                    {
                        var secret = generated.Export(CngKeyBlobFormat.EccPrivateBlob);
                        try { Vault.Write(file, secret, false); }
                        catch (IOException) { if (!File.Exists(file)) throw; }
                        finally { Array.Clear(secret, 0, secret.Length); }
                    }
                    saved = Vault.Read(file);
                }
                if (saved == null) throw new IOException("无法读取控制端的设备密钥。");
                try { return CngKey.Import(saved, CngKeyBlobFormat.EccPrivateBlob); }
                finally { Array.Clear(saved, 0, saved.Length); }
            }
        }
        private static byte[] Digest(byte[] hostPin, byte[] challenge, byte[] key, string name)
        {
            Packet.Check(hostPin.Length == 32 && challenge.Length == 32);
            return Link.Hash(Packet.Make(w => {
                w.Write("DirectDesk controller proof v2"); w.Write(hostPin); w.Write(challenge); w.Write(key); w.Write(name);
            }));
        }
        internal static byte[] Create(string directory, byte[] hostPin, byte[] challenge, out TrustedDevice device)
        {
            using (var key = LoadKey(directory))
            using (var signer = new ECDsaCng(key))
            {
                byte[] publicKey = key.Export(CngKeyBlobFormat.EccPublicBlob);
                device = new TrustedDevice(publicKey, Environment.MachineName);
                string name = device.Name;
                byte[] signature = signer.SignHash(Digest(hostPin, challenge, publicKey, name));
                return Packet.Make(w => { w.Write(publicKey); w.Write(name); w.Write(signature); });
            }
        }
        internal static TrustedDevice Verify(byte[] hostPin, byte[] challenge, byte[] packet)
        {
            using (var reader = Packet.Reader(packet))
            {
                byte[] publicKey = reader.ReadBytes(72);
                string name = reader.ReadString(); byte[] signature = reader.ReadBytes(64);
                Packet.Check(publicKey.Length == 72 && signature.Length == 64 && reader.BaseStream.Position == packet.Length);
                var device = new TrustedDevice(publicKey, name);
                using (var key = CngKey.Import(publicKey, CngKeyBlobFormat.EccPublicBlob))
                using (var verifier = new ECDsaCng(key))
                {
                    Packet.Check(key.Algorithm == CngAlgorithm.ECDsaP256 && verifier.VerifyHash(Digest(hostPin, challenge, publicKey, name), signature));
                }
                return device;
            }
        }
    }

    internal sealed class TrustedDevices
    {
        private readonly string directory;
        internal TrustedDevices(string userDirectory) { directory = Path.Combine(userDirectory, "trusted"); }
        private string FileName(TrustedDevice device) { return Path.Combine(directory, device.Id + ".bin"); }
        private static TrustedDevice Read(string path)
        {
            byte[] data = Vault.Read(path);
            if (data == null) return null;
            using (var reader = Packet.Reader(data))
            {
                byte[] publicKey = reader.ReadBytes(72); string name = reader.ReadString();
                long remaining = data.Length - reader.BaseStream.Position;
                Packet.Check(remaining == 1 || remaining == 2);
                var device = new TrustedDevice(publicKey, name, (ShareAccess)(remaining == 1 ? reader.ReadByte() : reader.ReadUInt16()));
                Packet.Check(publicKey.Length == 72 && reader.BaseStream.Position == data.Length &&
                    string.Equals(Path.GetFileNameWithoutExtension(path), device.Id, StringComparison.OrdinalIgnoreCase));
                return device;
            }
        }
        internal TrustedDevice Find(TrustedDevice device) { return device == null ? null : Read(FileName(device)); }
        internal void Remember(TrustedDevice device, ShareAccess access)
        {
            var prior = Find(device);
            if (prior != null)
            {
                bool onlyFiles = (prior.Access & ShareAccess.FilesOnly) != 0 && (access & ShareAccess.FilesOnly) != 0;
                access = (prior.Access | access) & ~ShareAccess.FilesOnly;
                if (onlyFiles) access |= ShareAccess.FilesOnly;
            }
            Vault.Write(FileName(device), Packet.Make(w => {
                w.Write(device.PublicKey); w.Write(device.Name);
                if ((int)access <= 127) w.Write((byte)access); else w.Write((ushort)access);
            }));
        }
        internal void Forget(TrustedDevice device) { File.Delete(FileName(device)); }
        internal List<TrustedDevice> List()
        {
            if (!Directory.Exists(directory)) return new List<TrustedDevice>();
            return Directory.GetFiles(directory, "*.bin").Select(Read).Where(d => d != null).OrderBy(d => d.Name).ThenBy(d => d.Id,StringComparer.Ordinal).ToList();
        }
    }
}
