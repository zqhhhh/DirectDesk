using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;

namespace DirectDesk
{
    internal sealed class SavedDevice
    {
        internal readonly string Code;
        internal readonly IPEndPoint Endpoint;
        internal readonly Link Invitation;
        internal string Name, Alias;
        private SavedDevice(string code, IPEndPoint endpoint, Link invitation, string name)
        { Code = code; Endpoint = endpoint; Invitation = invitation; Name = name; }
        internal bool NeedsPassword { get { return Endpoint != null && Invitation == null; } }
        internal static string AddressText(IPEndPoint endpoint)
        { return endpoint.Port == Link.DefaultPort ? endpoint.Address.ToString() : endpoint.ToString(); }
        public string Caption
        {
            get { return (string.IsNullOrEmpty(Alias) ? Name : Alias) + "     ·     " +
                (Endpoint == null ? "RustDesk " + Code : AddressText(Endpoint)); }
        }
        internal static SavedDevice FromLink(Link invitation)
        {
            return new SavedDevice(invitation.Encode(),new IPEndPoint(invitation.Address,invitation.Port),invitation,"直连设备");
        }
        internal static SavedDevice Parse(string input)
        {
            string text = (input ?? "").Trim(), id;
            if (RustDeskClient.TryReadId(text,out id)) return new SavedDevice(id,null,null,"RustDesk 设备");
            IPEndPoint endpoint;
            QuickPassword shortPassword;
            if (Pairing.Address(text,out endpoint) || QuickPassword.SplitInvite(text,out endpoint,out shortPassword))
                return new SavedDevice(AddressText(endpoint),endpoint,null,"直连设备");
            if (text.Length == Link.EncodedLength && text.StartsWith("DD1-",StringComparison.Ordinal))
            {
                try { return FromLink(Link.Parse(text)); } catch (FormatException) { }
            }
            return null;
        }
        internal bool SamePin(SavedDevice other)
        {
            return Invitation != null && other.Invitation != null && Endpoint.Port == other.Endpoint.Port &&
                Link.Matches(Invitation.Fingerprint,other.Invitation.Fingerprint);
        }
    }

    internal sealed class SavedDevices
    {
        private const int Limit = 60;
        private readonly string file, legacyFile;
        internal List<SavedDevice> Items { get; private set; }
        internal SavedDevices(string directory)
        {
            file = Path.Combine(directory,"devices-v2.bin"); legacyFile = Path.Combine(directory,"devices.bin");
            Items = new List<SavedDevice>();
        }
        private List<SavedDevice> ReadLatest()
        {
            var rows = new List<SavedDevice>();
            byte[] bytes = Vault.Read(file) ?? Vault.Read(legacyFile);
            if (bytes == null) return rows;
            using (var reader = Packet.Reader(bytes))
            {
                int count = reader.ReadInt32(); Packet.Check(count >= 0 && count <= Limit);
                for (int i = 0; i < count; i++)
                {
                    string name = reader.ReadString();
                    var row = SavedDevice.Parse(reader.ReadString()); Packet.Check(row != null);
                    row.Name = name; rows.Add(row);
                }
                if (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    Packet.Check(reader.ReadByte() == 1);
                    foreach (var row in rows) { row.Alias = reader.ReadString(); Packet.Check(row.Alias.Length <= 64); }
                }
                Packet.Check(reader.BaseStream.Position == reader.BaseStream.Length);
            }
            return rows;
        }
        internal void Load() { Items = ReadLatest(); }
        private bool Change(Func<List<SavedDevice>,bool> edit)
        {
            using (Vault.OpenForUpdate(file,"另一窗口正在保存收藏，请稍后重试。"))
            {
                var rows = ReadLatest(); bool changed = edit(rows);
                if (changed) Vault.Write(file,Packet.Make(w => {
                    w.Write(rows.Count); foreach (var row in rows) { w.Write(row.Name); w.Write(row.Code); }
                    w.Write((byte)1); foreach (var row in rows) w.Write(row.Alias ?? "");
                }));
                Items = rows; return changed;
            }
        }
        private static SavedDevice Find(List<SavedDevice> rows,SavedDevice target)
        {
            if (target == null) return null;
            if (target.Endpoint == null) return rows.Find(d => d.Code == target.Code);
            var plain = rows.Find(d => d.NeedsPassword && target.Endpoint.Equals(d.Endpoint));
            if (target.Invitation != null) return rows.Find(target.SamePin) ?? plain;
            if (plain != null) return plain;
            var matches = rows.Where(d => target.Endpoint.Equals(d.Endpoint)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        internal SavedDevice Find(SavedDevice target) { return Find(Items,target); }
        internal SavedDevice Add(SavedDevice target)
        {
            if (target == null) throw new ArgumentNullException("target");
            SavedDevice result = null;
            Change(rows => {
                result = Find(rows,target); if (result != null) return false;
                if (rows.Count == Limit) rows.RemoveAt(rows.Count - 1);
                rows.Insert(0,target); result = target; return true;
            });
            return result;
        }
        internal bool UpdateConnected(string name,Link verified)
        {
            if (!File.Exists(file) && !File.Exists(legacyFile)) return false;
            var target = SavedDevice.FromLink(verified);
            return Change(rows => {
                // An address-only favorite can acquire a pin after authentication. An existing pin always identifies its own host.
                var pinned = rows.Find(target.SamePin);
                var plain = rows.Find(d => d.NeedsPassword && target.Endpoint.Equals(d.Endpoint));
                if (pinned == null && plain == null) return false;
                if (plain == null && pinned.Code == target.Code && pinned.Name == name) return false;
                target.Name = name;
                if (pinned != null) target.Alias = pinned.Alias;
                if (string.IsNullOrEmpty(target.Alias) && plain != null) target.Alias = plain.Alias;
                rows.Remove(pinned); rows.Remove(plain); rows.Insert(0,target); return true;
            });
        }
        internal void Rename(SavedDevice selected,string alias)
        {
            Change(rows => {
                var row = rows.Find(d => d.Code == selected.Code || selected.SamePin(d));
                if (row == null) return false;
                row.Alias = alias; return true;
            });
        }
        internal void Forget(SavedDevice selected)
        { Change(rows => rows.RemoveAll(d => d.Code == selected.Code || selected.SamePin(d)) != 0); }
    }
}
