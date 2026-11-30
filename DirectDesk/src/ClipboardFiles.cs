using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DirectDesk
{
    internal sealed class ClipboardFileOffer
    {
        internal const long Probe = long.MinValue + 5;
        internal const int MaxFiles = 200;
        internal const int MaxNameLength = 255;
        internal readonly int RequestId;
        internal readonly Guid Id;
        internal readonly SharedFile[] Files;

        internal ClipboardFileOffer(int requestId, Guid id, SharedFile[] files)
        {
            Packet.Check(requestId > 0 && id != Guid.Empty && files != null && files.Length > 0 && files.Length <= MaxFiles);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                Packet.Check(file != null && file.Length >= 0);
                Packet.Check(names.Add(FileExchange.CleanName(file.Name, MaxNameLength)));
            }
            RequestId = requestId; Id = id; Files = (SharedFile[])files.Clone();
        }
        internal byte[] Encode()
        {
            return Packet.Make(w => {
                w.Write(RequestId); w.Write(Id.ToByteArray()); w.Write((ushort)Files.Length);
                foreach (var file in Files) { w.Write(file.Name); w.Write(file.Length); }
            });
        }
        internal static ClipboardFileOffer Decode(byte[] data)
        {
            Packet.Check(data != null && data.Length <= Packet.TextMax);
            using (var r = Packet.Reader(data))
            {
                int requestId = r.ReadInt32(); var id = new Guid(Packet.Exact(r.BaseStream, 16));
                int count = r.ReadUInt16(); Packet.Check(count > 0 && count <= MaxFiles);
                var files = new SharedFile[count];
                for (int i = 0; i < count; i++)
                    files[i] = new SharedFile(FileExchange.ReadName(r, MaxNameLength), r.ReadInt64());
                Packet.Check(r.BaseStream.Position == r.BaseStream.Length);
                return new ClipboardFileOffer(requestId, id, files);
            }
        }
    }

    // Each control session owns one selection. Only a transfer in progress holds a file open.
    internal sealed class HostClipboardFiles
    {
        private sealed class Entry
        {
            internal string Path, Name;
            internal ClipboardLocalFile.Version Version;
        }
        private sealed class ReadLease : FileStream
        {
            private readonly Action<ReadLease> release;
            internal ReadLease(SafeFileHandle handle, Action<ReadLease> release)
                : base(handle, FileAccess.Read, 65536, false) { this.release = release; }
            protected override void Dispose(bool disposing)
            {
                try { base.Dispose(disposing); }
                finally { if (disposing && release != null) release(this); }
            }
        }
        private readonly object gate = new object();
        private readonly HashSet<ReadLease> readers = new HashSet<ReadLease>();
        private Guid current;
        private Entry[] selected;

        internal ClipboardFileOffer Offer(int requestId, string[] absoluteLocalClipboardPaths)
        {
            Guid id = Guid.NewGuid();
            lock (gate) { current = id; selected = null; }
            Packet.Check(requestId > 0);
            if (absoluteLocalClipboardPaths == null || absoluteLocalClipboardPaths.Length == 0)
                throw new InvalidDataException("请先在远端资源管理器复制文件。");
            if (absoluteLocalClipboardPaths.Length > ClipboardFileOffer.MaxFiles)
                throw new InvalidDataException("一次最多复制 " + ClipboardFileOffer.MaxFiles + " 个文件。");
            var entries = new Entry[absoluteLocalClipboardPaths.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                string path = absoluteLocalClipboardPaths[i];
                string name = ClipboardLocalFile.CheckPath(path);
                ClipboardLocalFile.Version version;
                using (ClipboardLocalFile.Open(path, false, out version)) { }
                entries[i] = new Entry { Path = path, Name = name, Version = version };
            }
            var originals = new HashSet<string>(entries.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (assigned.Add(entry.Name)) continue;
                for (int n = 1; ; n++)
                {
                    string candidate = FileExchange.CollisionName(entry.Name, n, ClipboardFileOffer.MaxNameLength);
                    if (!originals.Contains(candidate) && assigned.Add(candidate)) { entry.Name = candidate; break; }
                }
            }
            var offer = new ClipboardFileOffer(requestId, id, entries.Select(e => new SharedFile(e.Name, e.Version.Size)).ToArray());
            lock (gate) { RequireCurrent(id); selected = entries; }
            return offer;
        }
        internal void ForgetSelection()
        {
            lock (gate) { current = Guid.Empty; selected = null; }
        }
        internal void Clear()
        {
            ReadLease[] old;
            lock (gate) { current = Guid.Empty; selected = null; old = readers.ToArray(); readers.Clear(); }
            foreach (var file in old) file.Dispose();
        }
        private void RequireCurrent(Guid id)
        {
            if (id == Guid.Empty || id != current) throw new InvalidDataException("这次复制已失效，请在远端重新复制。");
        }
        internal FileStream Open(Guid id, int index, out string name)
        {
            Entry entry;
            lock (gate)
            {
                RequireCurrent(id);
                Packet.Check(selected != null && index >= 0 && index < selected.Length);
                entry = selected[index];
            }
            ClipboardLocalFile.Version actual;
            SafeFileHandle handle = ClipboardLocalFile.Open(entry.Path, true, out actual);
            try
            {
                if (!entry.Version.Matches(actual)) throw new IOException("复制后文件已更改，请在远端重新复制。");
                lock (gate)
                {
                    RequireCurrent(id);
                    var file = new ReadLease(handle, lease => { lock (gate) readers.Remove(lease); });
                    handle = null; readers.Add(file); name = entry.Name; return file;
                }
            }
            finally { if (handle != null) handle.Dispose(); }
        }
    }

    internal static class ClipboardLocalFile
    {
        // LastWriteTime alone can be restored when applications replace or save a PSD.
        internal sealed class Version
        {
            internal ulong Volume, FileIdLow, FileIdHigh;
            internal long Size, WriteTime, ChangeTime;
            internal bool Matches(Version other)
            {
                return Volume == other.Volume && FileIdLow == other.FileIdLow && FileIdHigh == other.FileIdHigh &&
                    Size == other.Size && WriteTime == other.WriteTime && ChangeTime == other.ChangeTime;
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInfo
        {
            internal FileAttributes Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            internal uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo { internal long Created, Accessed, Written, Changed; internal uint Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct IdInfo { internal ulong Volume, Low, High; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string root);
        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(SafeFileHandle handle);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool ReadBasicInfo(SafeFileHandle handle, int type, out BasicInfo info, uint size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool ReadFileId(SafeFileHandle handle, int type, out IdInfo info, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

        internal static string CheckPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 || path.Length > 32760 ||
                !((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) ||
                path[1] != ':' || path[2] != '\\')
                throw new InvalidDataException("请选择本机磁盘上的普通文件。");
            string[] parts = path.Substring(3).Split('\\');
            foreach (var part in parts)
            {
                if (part.Length == 0 || part.Length > 255 || part.EndsWith(".",StringComparison.Ordinal) ||
                    part.EndsWith(" ",StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("所选文件包含无效路径。");
            }
            return FileExchange.CleanName(parts[parts.Length - 1], ClipboardFileOffer.MaxNameLength);
        }
        private static SafeFileHandle OpenHandle(string path, bool directory, bool forContent)
        {
            const uint readAttributes = 0x80, genericRead = 0x80000000, openExisting = 3;
            const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
            // Hold ancestor directories without write/delete sharing until the selected file is open.
            FileShare sharing = directory || forContent ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete;
            SafeFileHandle handle = CreateFileW(@"\\?\" + path, forContent ? genericRead : readAttributes, sharing,
                IntPtr.Zero, openExisting, openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int error = Marshal.GetLastWin32Error(); handle.Dispose();
            if (error == 32 || error == 33) throw new IOException("所选文件或目录正在被写入，请保存后重新复制。");
            throw new IOException("无法打开所选文件，请确认文件存在且允许读取。");
        }
        private static string FinalPath(SafeFileHandle handle, uint flags)
        {
            var buffer = new StringBuilder(512);
            uint size = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, flags);
            if (size >= buffer.Capacity && size < 32768)
            {
                buffer = new StringBuilder((int)size + 1);
                size = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, flags);
            }
            return size != 0 && size < buffer.Capacity ? buffer.ToString() : string.Empty;
        }
        internal static SafeFileHandle Open(string path, bool forContent, out Version version)
        {
            string root = path.Substring(0, 3);
            uint drive = GetDriveTypeW(root);
            if (drive != 2 && drive != 3 && drive != 5 && drive != 6)
                throw new IOException("只支持本机磁盘上的普通文件。");
            var directories = new List<SafeFileHandle>();
            SafeFileHandle file = null;
            try
            {
                string directory = root;
                int offset = 3;
                for (;;)
                {
                    var guard = OpenHandle(directory, true, false); directories.Add(guard);
                    HandleInfo dirInfo;
                    if (!GetFileInformationByHandle(guard, out dirInfo) ||
                        (dirInfo.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
                        throw new IOException("无法从重定向目录复制文件。");
                    int separator = path.IndexOf('\\', offset);
                    if (separator < 0) break;
                    directory = path.Substring(0, separator); offset = separator + 1;
                }
                file = OpenHandle(path, false, forContent);
                HandleInfo info; BasicInfo basic;
                if (GetFileType(file) != 1 || !GetFileInformationByHandle(file, out info) ||
                    (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !string.Equals(FinalPath(file, 0), @"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
                    !FinalPath(file, 1).StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
                    !ReadBasicInfo(file, 0, out basic, (uint)Marshal.SizeOf(typeof(BasicInfo))))
                    throw new IOException("所选项目必须是可验证的本机普通文件。");
                IdInfo id;
                if (!ReadFileId(file, 18, out id, (uint)Marshal.SizeOf(typeof(IdInfo))))
                {
                    id = new IdInfo { Volume = info.Serial, Low = ((ulong)info.IndexHigh << 32) | info.IndexLow };
                }
                if ((id.Low == 0 && id.High == 0) || basic.Changed == 0 || info.SizeHigh > int.MaxValue)
                    throw new IOException("文件系统无法验证所选文件的版本。");
                version = new Version { Volume = id.Volume, FileIdLow = id.Low, FileIdHigh = id.High,
                    Size = ((long)info.SizeHigh << 32) | info.SizeLow, WriteTime = basic.Written, ChangeTime = basic.Changed };
                var result = file; file = null; return result;
            }
            finally
            {
                if (file != null) file.Dispose();
                for (int i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
            }
        }
    }
}
