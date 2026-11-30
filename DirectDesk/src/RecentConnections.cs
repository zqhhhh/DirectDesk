using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;

namespace DirectDesk
{
    internal sealed class RecentConnection
    {
        internal readonly Link Bookmark;
        internal readonly SessionMode Mode;
        internal readonly DateTime SeenUtc;
        internal readonly bool WasPaired;
        public string Name { get; private set; }

        internal RecentConnection(Link link,string name,SessionMode mode,bool paired,DateTime seenUtc)
        {
            Bookmark = link.Bookmark();
            Name = string.IsNullOrWhiteSpace(name) ? link.Address.ToString() : name.Trim();
            Mode = mode; WasPaired = paired; SeenUtc = seenUtc;
        }
        internal bool SameDevice(RecentConnection other)
        {
            return Bookmark.Port == other.Bookmark.Port && Link.Matches(Bookmark.Fingerprint,other.Bookmark.Fingerprint);
        }
        public string AddressText
        {
            get { return Bookmark.Port == Link.DefaultPort ? Bookmark.Address.ToString() : new IPEndPoint(Bookmark.Address,Bookmark.Port).ToString(); }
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
        private readonly string file;
        internal RecentConnections(string directory) { file = Path.Combine(directory,"recent-connections.bin"); }
        private static bool IsRecordedMode(SessionMode mode)
        {
            return mode == SessionMode.Desktop || mode == SessionMode.Watch || mode == SessionMode.Files || mode == SessionMode.Collaborate;
        }
        internal List<RecentConnection> List()
        {
            if (!File.Exists(file)) return new List<RecentConnection>();
            using (Vault.OpenForUpdate(file,"另一窗口正在更新最近连接，请稍后重试。")) return ReadLatest();
        }
        private List<RecentConnection> ReadLatest()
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
                var rows = ReadLatest();
                if (!edit(rows)) return;
                Vault.Write(file,Packet.Make(writer => {
                    writer.Write((byte)1); writer.Write((byte)rows.Count);
                    foreach (var row in rows)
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
            Edit(rows => {
                var row = new RecentConnection(verified,name,mode,paired,DateTime.UtcNow);
                rows.RemoveAll(row.SameDevice); rows.Insert(0,row);
                if (rows.Count > Limit) rows.RemoveAt(Limit);
                return true;
            });
        }
        internal void Forget(RecentConnection selected) { Edit(rows => rows.RemoveAll(selected.SameDevice) != 0); }
        internal void Clear() { Edit(rows => { if (rows.Count == 0) return false; rows.Clear(); return true; }); }
    }
}
