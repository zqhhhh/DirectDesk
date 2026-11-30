using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace DirectDesk
{
    internal sealed class PasswordProfile
    {
        internal readonly bool Manual;
        internal readonly byte[] Salt;
        internal readonly BigInteger Verifier;
        internal PasswordProfile(bool manual,byte[] salt,BigInteger verifier)
        { Manual=manual; Salt=salt; Verifier=verifier; }
        internal static string ManualText(string value)
        {
            string text=(value ?? "").Normalize(NormalizationForm.FormC);
            if(text.Length>128 || text.Length==0 || text.Any(char.IsControl)) throw new FormatException("连接密码需为 1–128 个可显示字符。");
            return text;
        }
        internal static void ValidateNew(string value)
        {
            string text=ManualText(value);
            if(text.Length<12 || !text.All(c=>(c>='A' && c<='Z') || (c>='a' && c<='z') || (c>='0' && c<='9')) ||
                text.Distinct().Count()<4 || text.All(char.IsDigit) ||
                Enumerable.Range(1,System.Math.Max(0,System.Math.Min(6,text.Length/2))).Any(n=>
                    text.Skip(n).Select((c,i)=>c==text[i % n]).All(same=>same)))
                throw new FormatException("请用 12–128 位英文字母和数字，避开纯数字和重复片段。");
        }
        internal static byte[] Material(string text,bool manual,byte[] salt)
        {
            if (!manual)
            {
                QuickPassword shortCode;
                if(!QuickPassword.TryParse(text,out shortCode)) throw new FormatException("请输入被控端显示的 8 位临时口令，大小写须一致。");
                return Encoding.ASCII.GetBytes(shortCode.Code);
            }
            byte[] input=Encoding.UTF8.GetBytes(ManualText(text));
            try { using(var derive=new Rfc2898DeriveBytes(input,salt,210000,HashAlgorithmName.SHA256)) return derive.GetBytes(32); }
            finally { Array.Clear(input,0,input.Length); }
        }
        internal static byte[] Identity(bool manual) { return Encoding.ASCII.GetBytes(manual ? "DirectDesk manual v1" : "DirectDesk short v1"); }
        internal static PasswordProfile Create(string text,bool manual)
        {
            if(manual) ValidateNew(text);
            byte[] salt=Pairing.RandomBytes(16);
            return new PasswordProfile(manual,salt,MakeVerifier(text,manual,salt));
        }
        internal bool MatchesCustomPassword(string value)
        {
            return Manual && MakeVerifier(value,true,Salt).Equals(Verifier);
        }
        private static BigInteger MakeVerifier(string text,bool manual,byte[] salt)
        {
            byte[] material=Material(text,manual,salt);
            try {
                var group=Srp6StandardGroups.rfc5054_3072; var generator=new Srp6VerifierGenerator();
                generator.Init(group,new Sha256Digest());
                return generator.GenerateVerifier(salt,Identity(manual),material);
            } finally { Array.Clear(material,0,material.Length); }
        }
    }

    // Only the local copy button opens this DPAPI record. Authentication continues to use the SRP verifier.
    internal static class LocalPasswordCopy
    {
        private static string FilePath(string directory) { return Path.Combine(directory,"local-password-copy.bin"); }
        private static byte[] ProfileId(PasswordProfile profile) { return Link.Hash(PasswordPairing.Pad(profile.Verifier,384)); }
        internal static void Save(string directory,PasswordProfile profile,string value)
        {
            byte[] password=Encoding.UTF8.GetBytes(PasswordProfile.ManualText(value));
            byte[] record=new byte[32+password.Length];
            try
            {
                Buffer.BlockCopy(ProfileId(profile),0,record,0,32);
                Buffer.BlockCopy(password,0,record,32,password.Length);
                Vault.Write(FilePath(directory),record);
            }
            finally { Array.Clear(password,0,password.Length); Array.Clear(record,0,record.Length); }
        }
        internal static string Read(string directory,PasswordProfile profile)
        {
            byte[] record;
            try { record=Vault.Read(FilePath(directory)); } catch(CryptographicException) { return null; }
            if(record==null) return null;
            try
            {
                if(record.Length<=32 || record.Length>32+512 || !Link.Matches(ProfileId(profile),record.Take(32).ToArray())) return null;
                return Encoding.UTF8.GetString(record,32,record.Length-32);
            }
            finally { Array.Clear(record,0,record.Length); }
        }
        internal static void Clear(string directory)
        {
            string file=FilePath(directory); if(File.Exists(file)) File.Delete(file);
        }
    }

    // A protected reset marker also rotates fixed invitations across restarts.
    internal sealed class PasswordSetting
    {
        internal readonly byte[] Epoch;
        internal readonly PasswordProfile CustomProfile;
        internal readonly bool UseCustom;
        internal PasswordSetting(PasswordProfile profile) : this(Pairing.RandomBytes(32),profile,profile!=null) { }
        private PasswordSetting(byte[] epoch,PasswordProfile profile,bool useCustom) { Epoch=epoch; CustomProfile=profile; UseCustom=useCustom; }
        internal PasswordSetting WithMode(bool custom)
        {
            if(custom && CustomProfile==null) throw new InvalidOperationException("请先设置自定义口令。");
            return custom==UseCustom ? this : new PasswordSetting(Pairing.RandomBytes(32),CustomProfile,custom);
        }
        internal void Save(string directory)
        {
            Vault.Write(Path.Combine(directory,"connection-password.bin"),Packet.Make(w=>{
                byte state=(byte)(UseCustom ? 1 : CustomProfile==null ? 0 : 2);
                // The two original states retain their on-disk encoding. A suspended verifier must never look active to 1.6.0.
                w.Write((byte)(state==2 ? 2 : 1)); w.Write(Epoch); w.Write(state);
                if(CustomProfile!=null) { w.Write(CustomProfile.Salt); w.Write(PasswordPairing.Pad(CustomProfile.Verifier,384)); }
            }));
        }
        internal static PasswordSetting Read(string directory)
        {
            byte[] data=Vault.Read(Path.Combine(directory,"connection-password.bin"));
            if(data==null) return null;
            try {
                Packet.Check(data.Length==34 || data.Length==434);
                using(var r=Packet.Reader(data))
                {
                    byte version=r.ReadByte(); byte[] epoch=r.ReadBytes(32); byte state=r.ReadByte();
                    Packet.Check((version==1 && state<=1) || (version==2 && state==2));
                    Packet.Check(data.Length==(state==0 ? 34 : 434));
                    if(state==0) return new PasswordSetting(epoch,null,false);
                    byte[] salt=r.ReadBytes(16); var verifier=new BigInteger(1,r.ReadBytes(384));
                    Packet.Check(verifier.CompareTo(BigInteger.One)>0 && verifier.CompareTo(Srp6StandardGroups.rfc5054_3072.N)<0);
                    return new PasswordSetting(epoch,new PasswordProfile(true,salt,verifier),state==1);
                }
            } catch(InvalidDataException) { throw new InvalidDataException("无法读取口令设置。请在本机重新设置自定义口令后开启共享。"); }
        }
    }

    internal static class PasswordPairing
    {
        internal const string Required="此设备要求手动连接密码。请用 1.6 或更新版本输入密码后连接。";
        internal const string Invalid="密码有误或已更新，请向被控端核对。";
        internal static byte[] Pad(BigInteger value,int length)
        {
            var input=value.ToByteArrayUnsigned(); Packet.Check(input.Length<=length);
            byte[] data=new byte[length]; Buffer.BlockCopy(input,0,data,length-input.Length,input.Length); return data;
        }
        private static byte[] Binding(BigInteger secret,bool server,byte[] pin,byte[] clientNonce,byte[] serverNonce,byte[] ticket)
        {
            byte[] key=Link.Hash(Pad(secret,384));
            try {
                using(var h=new HMACSHA256(key))
                    return h.ComputeHash(Packet.Make(w=>{ w.Write("DirectDesk TLS SRP binding v1"); w.Write(server); w.Write(pin); w.Write(clientNonce); w.Write(serverNonce); w.Write(ticket); }));
            } finally { Array.Clear(key,0,key.Length); }
        }
        internal static void Serve(Wire wire,PasswordProfile profile,byte[] pin,byte[] clientNonce,Func<byte[]> authorize)
        {
            Packet.Check(clientNonce.Length==32);
            var server=new Srp6Server(); server.Init(Srp6StandardGroups.rfc5054_3072,profile.Verifier,new Sha256Digest(),new SecureRandom());
            byte[] nonce=Pairing.RandomBytes(32), b=Pad(server.GenerateServerCredentials(),384);
            wire.Send(Kind.PasswordParameters,Packet.Make(w=>{ w.Write(profile.Manual); w.Write(profile.Salt); w.Write(nonce); w.Write(b); }));
            byte[] proof=Transport.Expect(wire,Kind.PasswordProof,448).Data; Packet.Check(proof.Length==448);
            using(var r=Packet.Reader(proof))
            {
                var a=new BigInteger(1,r.ReadBytes(384)); var m1=new BigInteger(1,r.ReadBytes(32)); var binding=r.ReadBytes(32);
                var shared=server.CalculateSecret(a);
                if(!server.VerifyClientEvidenceMessage(m1) || !Link.Matches(binding,Binding(shared,false,pin,clientNonce,nonce,new byte[0])))
                { wire.Error(Invalid); return; }
                byte[] ticket=authorize();
                if(ticket==null) { wire.Error("口令已到期或已更换，请取得当前口令。"); return; }
                byte[] m2=Pad(server.CalculateServerEvidenceMessage(),32);
                wire.Send(Kind.PasswordAccepted,Packet.Make(w=>{ w.Write(m2); w.Write(Binding(shared,true,pin,clientNonce,nonce,ticket)); w.Write(ticket); }));
            }
        }
        internal static Link Resolve(Wire wire,byte[] parameters,IPEndPoint endpoint,byte[] pin,byte[] clientNonce,string password)
        {
            Packet.Check(parameters.Length==433 && parameters[0]<=1);
            using(var r=Packet.Reader(parameters))
            {
                bool manual=r.ReadBoolean(); byte[] salt=r.ReadBytes(16),nonce=r.ReadBytes(32);
                var b=new BigInteger(1,r.ReadBytes(384)); var client=new Srp6Client();
                client.Init(Srp6StandardGroups.rfc5054_3072,new Sha256Digest(),new SecureRandom());
                if(!manual)
                {
                    QuickPassword entered;
                    if(!QuickPassword.TryParseEntered(password,out entered)) throw new PasswordInputException("请输入被控端当前的临时口令，8 位英文字母和数字须区分大小写。");
                    password=entered.Code;
                }
                byte[] material=PasswordProfile.Material(password,manual,salt); BigInteger a;
                try { a=client.GenerateClientCredentials(salt,PasswordProfile.Identity(manual),material); }
                finally { Array.Clear(material,0,material.Length); }
                var shared=client.CalculateSecret(b); byte[] m1=Pad(client.CalculateClientEvidenceMessage(),32);
                wire.Send(Kind.PasswordProof,Packet.Make(w=>{ w.Write(Pad(a,384)); w.Write(m1); w.Write(Binding(shared,false,pin,clientNonce,nonce,new byte[0])); }));
                var answer=wire.Read(512);
                if(answer.Type==Kind.Error) throw PasswordInputException.Server(Encoding.UTF8.GetString(answer.Data));
                var final=answer.Data; Packet.Check(answer.Type==Kind.PasswordAccepted && final.Length==96);
                using(var reply=Packet.Reader(final))
                {
                    var m2=new BigInteger(1,reply.ReadBytes(32)); byte[] binding=reply.ReadBytes(32),ticket=reply.ReadBytes(32);
                    if(!client.VerifyServerEvidenceMessage(m2) || !Link.Matches(binding,Binding(shared,true,pin,clientNonce,nonce,ticket)))
                        throw new InvalidDataException("远端密码验证失败，请核对设备。");
                    return new Link(endpoint.Address,endpoint.Port,pin,ticket,true);
                }
            }
        }
    }

    // All operations run under the HostService admission lock, except SRP arithmetic and network I/O.
    internal sealed class PairingAuthority
    {
        private sealed class Attempt { internal string Address; internal DateTime Until; }
        private sealed class Grant { internal string Address; internal byte[] Ticket; internal DateTime Until; }
        private readonly List<Attempt> attempts=new List<Attempt>();
        private readonly List<Grant> grants=new List<Grant>();
        private readonly Func<DateTime> clock;
        internal PasswordSetting Setting { get; private set; }
        private QuickPassword quick; private PasswordProfile quickProfile;
        private DateTime expires; private int uses;
        internal PairingAuthority(PasswordSetting setting,Func<DateTime> clock=null)
        { Setting=setting; this.clock=clock ?? (()=>DateTime.UtcNow); }
        internal bool Manual { get { return Setting!=null && Setting.UseCustom; } }
        internal QuickPassword Current { get { return quick!=null && uses<4 && clock()<expires ? quick : null; } }
        internal DateTime? QuickExpiry { get { return Current==null ? (DateTime?)null : expires; } }
        internal QuickPassword Reveal()
        {
            if(Manual) return null;
            if(Current==null)
            {
                var next=QuickPassword.Generate();
                quickProfile=PasswordProfile.Create(next.Code,false); quick=next; expires=clock().AddMinutes(10); uses=0;
            }
            return quick;
        }
        internal PasswordProfile Profile { get { return Manual ? Setting.CustomProfile : Current==null ? null : quickProfile; } }
        internal void Reset(PasswordSetting setting) { Setting=setting; quick=null; quickProfile=null; grants.Clear(); }
        internal Action BeginAttempt(string address)
        {
            var now=clock(); attempts.RemoveAll(a=>a.Until<=now);
            if(address==null || attempts.Count>=20 || attempts.Count(a=>a.Address==address)>=5) return null;
            var attempt=new Attempt { Address=address, Until=now.AddMinutes(1) }; attempts.Add(attempt);
            return ()=>attempts.Remove(attempt);
        }
        internal byte[] Issue(PasswordProfile verified,string address)
        {
            if(verified==null || Profile!=verified) return null;
            var now=clock(); grants.RemoveAll(g=>g.Until<=now);
            if(grants.Count>=32) return null;
            if(!Manual) uses++;
            var ticket=Pairing.RandomBytes(32); grants.Add(new Grant { Address=address,Ticket=ticket,Until=now.AddSeconds(60) });
            return ticket;
        }
        internal bool Consume(byte[] ticket,string address)
        {
            var now=clock(); grants.RemoveAll(g=>g.Until<=now);
            var grant=grants.Find(g=>g.Address==address && Link.Matches(g.Ticket,ticket));
            return grant!=null && grants.Remove(grant);
        }
    }
    internal sealed class PasswordInputException : InvalidOperationException
    {
        internal PasswordInputException(string message) : base(message) {}
        internal static InvalidOperationException Server(string message)
        {
            if(message==PasswordPairing.Invalid || message.StartsWith("简便口令已到期",StringComparison.Ordinal) || message.StartsWith("口令已到期或已更换",StringComparison.Ordinal))
                return new PasswordInputException(message);
            return new InvalidOperationException(message);
        }
    }
    internal sealed class PasswordRequiredException : InvalidOperationException
    { internal PasswordRequiredException() : base("此设备启用了自定义口令。请输入口令后连接。") {} }
}
