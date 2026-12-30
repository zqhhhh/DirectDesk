using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;

namespace DirectDesk
{
    internal sealed class RecentConnection
    {
        internal readonly Link Bookmark;
        internal readonly string NumericId;
        internal readonly SessionMode Mode;
        internal readonly DateTime SeenUtc;
        internal readonly bool WasPaired;
        public string Name { get; private set; }
        internal string Alias;
        public string DisplayName { get { return string.IsNullOrWhiteSpace(Alias) ? Name : Alias; } }

        internal RecentConnection(Link link,string name,SessionMode mode,bool paired,DateTime seenUtc)
        {
            Bookmark = link.Bookmark();
            // Host names are untrusted display text. Never persist line breaks or an oversized row.
            string displayName=new string((name ?? "").Where(c=>!char.IsControl(c) && char.GetUnicodeCategory(c)!=UnicodeCategory.Format &&
                c!='\u2028' && c!='\u2029').Take(255).ToArray()).Trim();
            Name=displayName.Length==0 ? link.Address.ToString() : displayName;
            Mode = mode; WasPaired = paired; SeenUtc = seenUtc;
        }
        internal RecentConnection(string id, DateTime seenUtc)
        {
            Packet.Check(RustDeskClient.ValidId(id));
            NumericId=id; Name="跨网设备"; Mode=SessionMode.Desktop; SeenUtc=seenUtc;
        }
        internal bool SameDevice(RecentConnection other)
        {
            if (other==null) return false;
            if (NumericId!=null || other.NumericId!=null) return NumericId==other.NumericId;
            return Bookmark.Port == other.Bookmark.Port && Link.Matches(Bookmark.Fingerprint,other.Bookmark.Fingerprint);
        }
        public string AddressText
        {
            get { return NumericId ?? SavedDevice.AddressText(new IPEndPoint(Bookmark.Address,Bookmark.Port)); }
        }
        public string ModeText
        {
            get
            {
                switch (Mode)
                {
                    case SessionMode.Watch: return "仅观看";
                    case SessionMode.Files: return "文件传输";
                    case SessionMode.Collaborate: return "多人协作";
                    default: return "远程控制";
                }
            }
        }
        public string LastSeenText { get { return SeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm",CultureInfo.CurrentCulture); } }
    }

    internal sealed class RecentConnections
    {
        internal const int Limit = 20;
        private readonly string file, numericFile;
        internal RecentConnections(string directory)
        {
            file = Path.Combine(directory,"recent-connections.bin");
            // Keep the direct bookmark file readable by prior versions. Both files share a lock and a retention limit.
            numericFile = Path.Combine(directory,"recent-numeric.bin");
        }
        private static bool IsRecordedMode(SessionMode mode)
        {
            return mode == SessionMode.Desktop || mode == SessionMode.Watch || mode == SessionMode.Files || mode == SessionMode.Collaborate;
        }
        internal List<RecentConnection> List()
        {
            if (!File.Exists(file) && !File.Exists(numericFile)) return new List<RecentConnection>();
            using (Vault.OpenForUpdate(file,"另一窗口正在更新最近连接，请稍后重试。")) return ReadLatest().Take(Limit).ToList();
        }
        private List<RecentConnection> ReadLatest()
        {
            var rows=ReadDirect();
            byte[] data=Vault.Read(numericFile);
            if (data==null) return rows;
            using (var r=Packet.Reader(data))
            {
                Packet.Check(r.ReadByte()==1);
                int count=r.ReadByte(); Packet.Check(count<=Limit);
                for(int i=0;i<count;i++)
                    rows.Add(new RecentConnection(r.ReadString(),new DateTime(r.ReadInt64(),DateTimeKind.Utc)));
                Packet.Check(r.BaseStream.Position==r.BaseStream.Length);
            }
            return rows.OrderByDescending(row=>row.SeenUtc).ToList();
        }
        private List<RecentConnection> ReadDirect()
        {
            var rows = new List<RecentConnection>(); byte[] contents = Vault.Read(file);
            if (contents == null) return rows;
            using (var reader = Packet.Reader(contents))
            {
                Packet.Check(reader.ReadByte() == 1);
                int count = reader.ReadByte(); Packet.Check(count <= Limit);
                for (int i=0; i<count; i++)
                {
                    var address = new IPAddress(reader.ReadBytes(4)); int port = reader.ReadUInt16();
                    var fingerprint = reader.ReadBytes(32); var mode = (SessionMode)reader.ReadByte();
                    bool paired = reader.ReadBoolean(); long ticks = reader.ReadInt64(); string name = reader.ReadString();
                    Packet.Check(IsRecordedMode(mode) && ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks &&
                        name.Length > 0 && name.Length <= 255);
                    var link = new Link(address,port,fingerprint,new byte[32]);
                    rows.Add(new RecentConnection(link,name,mode,paired,new DateTime(ticks,DateTimeKind.Utc)));
                }
                Packet.Check(reader.BaseStream.Position == reader.BaseStream.Length);
            }
            return rows;
        }
        private void Edit(Func<List<RecentConnection>,bool> edit)
        {
            using (Vault.OpenForUpdate(file,"另一窗口正在更新最近连接，请稍后重试。"))
            {
                var before = ReadLatest();
                var rows = before.ToList();
                if (!edit(rows)) return;
                if (rows.Count>Limit) rows.RemoveRange(Limit,rows.Count-Limit);
                var numeric=rows.Where(row=>row.NumericId!=null).ToList();
                if(!numeric.SequenceEqual(before.Where(row=>row.NumericId!=null)))
                    Vault.Write(numericFile,Packet.Make(w=>{
                        w.Write((byte)1); w.Write((byte)numeric.Count);
                        foreach(var row in numeric) { w.Write(row.NumericId); w.Write(row.SeenUtc.Ticks); }
                    }));
                var direct=rows.Where(row=>row.Bookmark!=null).ToList();
                if(direct.SequenceEqual(before.Where(row=>row.Bookmark!=null))) return;
                Vault.Write(file,Packet.Make(writer => {
                    writer.Write((byte)1); writer.Write((byte)direct.Count);
                    foreach (var row in direct)
                    {
                        writer.Write(row.Bookmark.Address.GetAddressBytes()); writer.Write((ushort)row.Bookmark.Port);
                        writer.Write(row.Bookmark.Fingerprint); writer.Write((byte)row.Mode);
                        writer.Write(row.WasPaired); writer.Write(row.SeenUtc.Ticks); writer.Write(row.Name);
                    }
                }));
            }
        }
        internal void Record(Link verified,string name,SessionMode mode,bool paired)
        {
            if (!IsRecordedMode(mode)) return;
            Add(()=>new RecentConnection(verified,name,mode,paired,DateTime.UtcNow));
        }
        internal void RecordNumeric(string id)
        {
            string normalized;
            if (RustDeskClient.TryReadId(id,out normalized)) Add(()=>new RecentConnection(normalized,DateTime.UtcNow));
        }
        private void Add(Func<RecentConnection> create)
        {
            Edit(rows => {
                var row=create();
                rows.RemoveAll(row.SameDevice); rows.Insert(0,row);
                return true;
            });
        }
        internal void Forget(RecentConnection selected) { Edit(rows => rows.RemoveAll(selected.SameDevice) != 0); }
        internal void Clear() { Edit(rows => { if (rows.Count == 0) return false; rows.Clear(); return true; }); }
    }
}
