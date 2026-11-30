using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DirectDesk
{
    internal static class Pairing
    {
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        internal static string Password(Link invite)
        {
            byte[] bits;
            using (var h = new HMACSHA256(invite.Token)) bits = h.ComputeHash(Encoding.ASCII.GetBytes("DirectDesk pairing code v1"));
            var text = new StringBuilder();
            for (int i = 0; i < 20; i++)
            {
                int offset = i * 5, word = (bits[offset / 8] << 8) | bits[offset / 8 + 1];
                if (i > 0 && i % 5 == 0) text.Append('-');
                text.Append(Alphabet[(word >> (11 - offset % 8)) & 31]);
            }
            return text.ToString();
        }
        private static string Normalize(string text)
        {
            string code = (text ?? "").Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant().Replace('O','0').Replace('I','1').Replace('L','1');
            if (code.Length != 20 || code.Any(c => Alphabet.IndexOf(c) < 0)) throw new FormatException("请输入被控端显示的 20 位连接密码，可保留分组横线。");
            return code;
        }
        internal static bool Address(string input, out IPEndPoint target)
        {
            if (DeviceCode.TryParse(input,out target)) return true;
            target=null;
            string cleaned=new string((input ?? "").Trim().Select(c=>c>='０' && c<='９' ? (char)('0'+c-'０') : c).ToArray());
            string[] parts=cleaned.Replace('：',':').Replace('．','.').Replace('。','.').Split(':').Select(part=>part.Trim()).ToArray();
            int port=Link.DefaultPort;
            if (parts.Length > 2 || (parts.Length == 2 && (!int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out port) || port < 1 || port > 65535))) return false;
            IPAddress ip;
            if (parts[0].Split('.').Length != 4 || !IPAddress.TryParse(parts[0],out ip) ||
                ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != parts[0]) return false;
            target = new IPEndPoint(ip,port); return true;
        }
        internal static byte[] RandomBytes(int size)
        {
            var data = new byte[size]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(data); return data;
        }
        private static byte[] Proof(string password, string role, byte[] pin, byte[] client, byte[] server)
        {
            using (var h = new HMACSHA256(Encoding.ASCII.GetBytes(password)))
                return h.ComputeHash(Packet.Make(w => { w.Write("DirectDesk LAN pairing v1"); w.Write(role); w.Write(pin); w.Write(client); w.Write(server); }));
        }
        internal static bool Serve(Wire wire, byte[] clientNonce, Link snapshot, Func<bool> stillValid)
        {
            Packet.Check(clientNonce.Length == 32);
            byte[] serverNonce = RandomBytes(32); string key = Normalize(Password(snapshot));
            wire.Send(Kind.PairChallenge, Packet.Make(w => { w.Write(serverNonce); w.Write(Proof(key,"host",snapshot.Fingerprint,clientNonce,serverNonce)); }));
            var response = Transport.Expect(wire,Kind.PairProof,32);
            if (!Link.Matches(Proof(key,"viewer",snapshot.Fingerprint,clientNonce,serverNonce),response.Data) || !stillValid())
            { wire.Error("连接密码已更新或输入错误。"); return false; }
            wire.Send(Kind.PairToken,snapshot.Token); return true;
        }
        internal static Link Resolve(IPEndPoint address, string password, TcpClient client, byte[] expectedFingerprint = null,bool shortInvite=false)
        {
            if(string.IsNullOrWhiteSpace(password) || password.Length>128) throw new PasswordInputException("请输入被控端当前的连接口令。");
            string key=null;
            try { key=Normalize(password); } catch(FormatException) { }
            byte[] pin = null;
            // Before verifying the certificate-bound proof, the only application data sent is a fresh public nonce.
            using (var ssl = Transport.ConnectTls(client,address.Address,address.Port,cert => { pin = cert; return true; }))
            {
                if (expectedFingerprint != null && !Link.Matches(expectedFingerprint,pin))
                    throw new InvalidDataException("该地址的设备指纹与历史记录不同。请向对方核对设备，并使用新的完整连接码。");
                var wire = new Wire(ssl); byte[] nonce = RandomBytes(32); wire.Send(key!=null ? Kind.PairStart : Kind.QuickPairStart,nonce);
                Packet first;
                try { first=wire.Read(1024); }
                catch(EndOfStreamException) { throw new IOException("对方未完成口令配对。8 位临时口令需要双方使用 1.6.1 或更高版本。"); }
                if(first.Type==Kind.Error) throw PasswordInputException.Server(Encoding.UTF8.GetString(first.Data));
                if(first.Type==Kind.PasswordParameters) {
                    if(shortInvite && first.Data.Length==433 && first.Data[0]==1) throw new PasswordRequiredException();
                    return PasswordPairing.Resolve(wire,first.Data,address,pin,nonce,password);
                }
                Packet.Check(first.Type==Kind.PairChallenge && key!=null && first.Data.Length==64);
                var response = first.Data;
                byte[] server = response.Take(32).ToArray();
                if (!Link.Matches(Proof(key,"host",pin,nonce,server),response.Skip(32).ToArray()))
                    throw new PasswordInputException("连接密码与这台电脑不匹配，请核对设备地址和最新密码。");
                wire.Send(Kind.PairProof,Proof(key,"viewer",pin,nonce,server));
                var token = Transport.Expect(wire,Kind.PairToken,32).Data; return new Link(address.Address,address.Port,pin,token);
            }
        }
    }
}
