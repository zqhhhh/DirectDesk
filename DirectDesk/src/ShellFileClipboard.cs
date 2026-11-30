using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using OleData = System.Runtime.InteropServices.ComTypes.IDataObject;
using StreamStat = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace DirectDesk
{
    [ComVisible(true), Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellClipboardAsync
    {
        [PreserveSig] int SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool asynchronous);
        [PreserveSig] int GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool asynchronous);
        [PreserveSig] int StartOperation(IntPtr bindContext);
        [PreserveSig] int InOperation([MarshalAs(UnmanagedType.Bool)] out bool active);
        [PreserveSig] int EndOperation(int result, IntPtr bindContext, uint effects);
    }

    // Native pointer signatures preserve IStream's S_FALSE on short reads and allow bounded copying.
    [ComVisible(true), Guid("0000000C-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IClipboardFileStream
    {
        [PreserveSig] int Read(IntPtr buffer, uint count, IntPtr read);
        [PreserveSig] int Write(IntPtr buffer, uint count, IntPtr written);
        [PreserveSig] int Seek(long offset, uint origin, IntPtr position);
        [PreserveSig] int SetSize(ulong length);
        [PreserveSig] int CopyTo([MarshalAs(UnmanagedType.Interface)] IStream destination, ulong count, IntPtr read, IntPtr written);
        [PreserveSig] int Commit(uint flags);
        [PreserveSig] int Revert();
        [PreserveSig] int LockRegion(ulong offset, ulong length, uint flags);
        [PreserveSig] int UnlockRegion(ulong offset, ulong length, uint flags);
        [PreserveSig] int Stat(out StreamStat stat, uint flags);
        [PreserveSig] int Clone([MarshalAs(UnmanagedType.Interface)] out IClipboardFileStream clone);
    }

    internal static class ShellFileClipboard
    {
        private const int S_OK = 0, S_FALSE = 1, BadFormat = unchecked((int)0x80040064),
            BadIndex = unchecked((int)0x80040068), BadMedium = unchecked((int)0x80040069),
            BadAspect = unchecked((int)0x8004006b), NoAdvise = unchecked((int)0x80040003),
            NotImplemented = unchecked((int)0x80004001), AccessDenied = unchecked((int)0x80030005),
            InvalidSeek = unchecked((int)0x80030001), ReadFault = unchecked((int)0x8003001e),
            WriteFault = unchecked((int)0x8003001d), Reverted = unchecked((int)0x80030102),
            CantOpen = unchecked((int)0x800401d0);
        internal const string PrivateFormat = "ExcludeClipboardContentFromMonitorProcessing";
        private static readonly Lazy<Dispatcher> clipboardThread = new Lazy<Dispatcher>(StartOwner);
        private static FileData current;

        [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
        [DllImport("ole32.dll")] private static extern void OleUninitialize();
        [DllImport("ole32.dll")] private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] OleData data);
        [DllImport("ole32.dll")] private static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] OleData data);
        [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
        [DllImport("ole32.dll")] private static extern int CoWaitForMultipleHandles(uint flags,uint timeout,uint count,IntPtr[] handles,out uint signaled);
        [DllImport("shell32.dll", ExactSpelling = true)] private static extern int SHCreateStdEnumFmtEtc(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);

        private static Dispatcher StartOwner()
        {
            var ready = new TaskCompletionSource<Dispatcher>();
            var thread = new Thread(() => {
                int hr = OleInitialize(IntPtr.Zero);
                try
                {
                    Marshal.ThrowExceptionForHR(hr);
                    ready.SetResult(Dispatcher.CurrentDispatcher);
                    Dispatcher.Run();
                }
                catch (Exception ex) { if (!ready.TrySetException(ex)) throw; }
                finally { if (hr >= 0) OleUninitialize(); }
            }) { IsBackground = true, Name = "DirectDesk OLE clipboard" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task.GetAwaiter().GetResult();
        }

        internal static void Publish(ClipboardFileOffer offer, Func<int,Task<string>> getVerifiedLocalFile)
        {
            if (offer == null || getVerifiedLocalFile == null) throw new ArgumentNullException();
            var data = new FileData(offer, getVerifiedLocalFile);
            clipboardThread.Value.Invoke(new Action(() => {
                int hr = OleSetClipboard(data);
                for (int retry = 0; hr == CantOpen && retry < 4; retry++) { Thread.Sleep(12); hr = OleSetClipboard(data); }
                Marshal.ThrowExceptionForHR(hr);
                data.Owner = GetClipboardOwner();
                Volatile.Write(ref current,data);
            }));
        }

        internal static void Revoke(ClipboardFileOffer offer)
        {
            if (offer == null || !clipboardThread.IsValueCreated) return;
            var data = Volatile.Read(ref current);
            if (data == null || !object.ReferenceEquals(data.Offer, offer) ||
                Interlocked.CompareExchange(ref current,null,data) != data) return;
            data.Revoke();
            clipboardThread.Value.Invoke(new Action(() => {
                if (data.Owner == IntPtr.Zero || GetWindowThreadProcessId(data.Owner,IntPtr.Zero) != GetCurrentThreadId() ||
                    OleIsCurrentClipboard(data) != S_OK || !OpenClipboard(IntPtr.Zero)) return;
                try
                {
                    // An unrelated copy between the OLE ownership check and OpenClipboard wins.
                    if (GetClipboardOwner() == data.Owner) EmptyClipboard();
                }
                finally { CloseClipboard(); }
            }));
        }

        private static short Format(string name)
        {
            uint value = RegisterClipboardFormat(name);
            if (value == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return unchecked((short)value);
        }

        private static FORMATETC FormatInfo(short id, TYMED medium, int index = -1)
        {
            return new FORMATETC { cfFormat = id, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = medium };
        }

        private static STGMEDIUM GlobalData(byte[] bytes)
        {
            IntPtr block = GlobalAlloc(0x42, new UIntPtr((uint)bytes.Length));
            if (block == IntPtr.Zero) throw new OutOfMemoryException();
            IntPtr target = GlobalLock(block);
            if (target == IntPtr.Zero) { GlobalFree(block); throw new OutOfMemoryException(); }
            try
            {
                try { Marshal.Copy(bytes,0,target,bytes.Length); }
                finally { GlobalUnlock(block); }
            }
            catch { GlobalFree(block); throw; }
            return new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = block };
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class FileData : OleData, IShellClipboardAsync
        {
            internal readonly ClipboardFileOffer Offer;
            internal IntPtr Owner;
            internal volatile bool Revoked;
            private readonly TaskCompletionSource<bool> revoked = new TaskCompletionSource<bool>();
            private readonly object dropLock = new object();
            private Task<byte[]> localDrop;
            private readonly short descriptor = Format("FileGroupDescriptorW"), contents = Format("FileContents"),
                preferred = Format("Preferred DropEffect"), privateMarker = Format(PrivateFormat),
                performed = Format("Performed DropEffect"), logicalPerformed = Format("Logical Performed DropEffect"),
                pasteSucceeded = Format("Paste Succeeded");
            private readonly byte[] descriptors;
            private readonly FileSource[] files;
            private volatile bool asyncMode = true;
            private int operations;

            internal FileData(ClipboardFileOffer offer, Func<int,Task<string>> load)
            {
                Offer = offer;
                if (offer.Files == null || offer.Files.Length == 0) throw new InvalidDataException("剪贴板文件清单为空。");
                files = new FileSource[offer.Files.Length];
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // FILEGROUPDESCRIPTORW starts with a DWORD, even on x64. FILEDESCRIPTORW is 592 bytes.
                using (var memory = new MemoryStream(checked(4 + 592 * files.Length)))
                using (var writer = new BinaryWriter(memory))
                {
                    writer.Write(files.Length);
                    for (int i = 0; i < files.Length; i++)
                    {
                        var item = offer.Files[i];
                        string name = FileExchange.CleanName(item.Name, 259);
                        if (item.Length < 0 || !names.Add(name)) throw new InvalidDataException("剪贴板文件清单无效。");
                        int index = i;
                        files[i] = new FileSource(this,name,item.Length,() => load(index));
                        writer.Write(0x80004044u); // FD_UNICODE | FD_PROGRESSUI | FD_FILESIZE | FD_ATTRIBUTES
                        writer.Write(new byte[32]);
                        writer.Write((uint)FileAttributes.Normal);
                        writer.Write(new byte[24]);
                        writer.Write((uint)(item.Length >> 32)); writer.Write((uint)item.Length);
                        byte[] leaf = Encoding.Unicode.GetBytes(name);
                        writer.Write(leaf); writer.Write(new byte[520-leaf.Length]);
                    }
                    descriptors = memory.ToArray();
                }
            }

            internal void Revoke() { Revoked = true; revoked.TrySetResult(true); }
            internal T AwaitVerified<T>(Task<T> transfer)
            {
                var finished = Task.WhenAny(transfer,revoked.Task);
                if (!finished.IsCompleted && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                {
                    // Keep COM and window messages flowing while an Explorer paste awaits its disk files.
                    var signal = ((IAsyncResult)finished).AsyncWaitHandle;
                    uint signaled;
                    int hr = CoWaitForMultipleHandles(0x18,uint.MaxValue,1,new[]{signal.SafeWaitHandle.DangerousGetHandle()},out signaled);
                    GC.KeepAlive(signal);
                    Marshal.ThrowExceptionForHR(hr);
                }
                finished.GetAwaiter().GetResult();
                if (Revoked) throw new COMException(null,Reverted);
                return transfer.GetAwaiter().GetResult();
            }
            private async Task<byte[]> PrepareLocalDrop()
            {
                var paths = new string[files.Length];
                for (int i = 0; i < files.Length; i++)
                {
                    if (Revoked) throw new COMException(null,Reverted);
                    paths[i] = await files[i].VerifiedPath.ConfigureAwait(false);
                }
                // DROPFILES contains only completed, verified paths on the receiving computer.
                var names = Encoding.Unicode.GetBytes(string.Join("\0",paths) + "\0\0");
                var result = new byte[checked(20+names.Length)];
                result[0] = 20; result[16] = 1;
                Buffer.BlockCopy(names,0,result,20,names.Length);
                return result;
            }
            private Task<byte[]> LocalDrop()
            {
                lock (dropLock)
                {
                    if (localDrop == null || localDrop.IsFaulted || localDrop.IsCanceled)
                        localDrop = PrepareLocalDrop();
                    return localDrop;
                }
            }

            public int QueryGetData(ref FORMATETC f)
            {
                if (Revoked) return Reverted;
                if (f.dwAspect != DVASPECT.DVASPECT_CONTENT) return BadAspect;
                if (f.cfFormat == contents)
                {
                    if (f.lindex < -1 || f.lindex >= files.Length) return BadIndex;
                    return (f.tymed & TYMED.TYMED_ISTREAM) != 0 ? S_OK : BadMedium;
                }
                if (f.cfFormat != 15 && f.cfFormat != descriptor && f.cfFormat != preferred && f.cfFormat != privateMarker) return BadFormat;
                if (f.lindex != -1) return BadIndex;
                return (f.tymed & TYMED.TYMED_HGLOBAL) != 0 ? S_OK : BadMedium;
            }
            public void GetData(ref FORMATETC f, out STGMEDIUM medium)
            {
                medium = new STGMEDIUM();
                Marshal.ThrowExceptionForHR(QueryGetData(ref f));
                if (f.cfFormat == contents)
                {
                    if (f.lindex < 0 && files.Length != 1) throw new COMException("需要文件索引。", BadIndex);
                    var stream = new DiskStream(files[Math.Max(f.lindex,0)],0);
                    medium.unionmember = Marshal.GetComInterfaceForObject(stream,typeof(IClipboardFileStream));
                    medium.tymed = TYMED.TYMED_ISTREAM;
                }
                else if (f.cfFormat == 15) medium = GlobalData(AwaitVerified(LocalDrop()));
                else medium = GlobalData(f.cfFormat == descriptor ? descriptors : f.cfFormat == preferred ? BitConverter.GetBytes(1) : new byte[1]);
            }
            public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
            {
                if (direction != DATADIR.DATADIR_GET) throw new COMException(null,NotImplemented);
                var formats = new[] { FormatInfo(15,TYMED.TYMED_HGLOBAL), FormatInfo(descriptor,TYMED.TYMED_HGLOBAL), FormatInfo(contents,TYMED.TYMED_ISTREAM),
                    FormatInfo(preferred,TYMED.TYMED_HGLOBAL), FormatInfo(privateMarker,TYMED.TYMED_HGLOBAL) };
                IEnumFORMATETC result;
                Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)formats.Length,formats,out result));
                return result;
            }
            public void SetData(ref FORMATETC f, ref STGMEDIUM medium, bool release)
            {
                if (f.cfFormat != performed && f.cfFormat != logicalPerformed && f.cfFormat != pasteSucceeded)
                    throw new COMException(null,BadFormat);
                if (release) ReleaseStgMedium(ref medium);
            }
            public void GetDataHere(ref FORMATETC f,ref STGMEDIUM medium) { throw new COMException(null,BadMedium); }
            public int GetCanonicalFormatEtc(ref FORMATETC f,out FORMATETC result) { result = f; result.ptd = IntPtr.Zero; return 0x40130; }
            public int DAdvise(ref FORMATETC f,ADVF flags,IAdviseSink sink,out int id) { id = 0; return NoAdvise; }
            public void DUnadvise(int id) { throw new COMException(null,NoAdvise); }
            public int EnumDAdvise(out IEnumSTATDATA result) { result = null; return NoAdvise; }
            public int SetAsyncMode(bool enabled) { asyncMode = enabled; return S_OK; }
            public int GetAsyncMode(out bool enabled) { enabled = asyncMode; return S_OK; }
            public int StartOperation(IntPtr context) { Interlocked.Increment(ref operations); return S_OK; }
            public int InOperation(out bool active) { active = Volatile.Read(ref operations) > 0; return S_OK; }
            public int EndOperation(int result,IntPtr context,uint effects) { Interlocked.Decrement(ref operations); return S_OK; }
        }

        private sealed class FileSource
        {
            internal readonly FileData Data;
            internal readonly string Name;
            internal readonly long Length;
            private readonly object gate = new object();
            private readonly Func<Task<string>> load;
            private Task<string> verifiedPath;
            internal FileSource(FileData data,string name,long length,Func<Task<string>> load)
            {
                Data = data; Name = name; Length = length; this.load = load;
            }
            internal Task<string> VerifiedPath
            {
                get
                {
                    lock (gate)
                    {
                        if (verifiedPath == null || verifiedPath.IsFaulted || verifiedPath.IsCanceled)
                            verifiedPath = Task.Run(new Func<Task<string>>(LoadVerifiedPath));
                        return verifiedPath;
                    }
                }
            }
            private async Task<string> LoadVerifiedPath()
            {
                string path = await load().ConfigureAwait(false);
                // Explorer takes a normal local path, even when .NET needed the extended form for I/O.
                if (path != null && path.StartsWith(@"\\?\",StringComparison.Ordinal)) path = path.Substring(4);
                if (!string.Equals(ClipboardLocalFile.CheckPath(path),Name,StringComparison.Ordinal) ||
                    new FileInfo(FileExchange.PathForIo(path)).Length != Length) throw new InvalidDataException("暂存文件与剪贴板清单不符。");
                return path;
            }
            internal FileStream Open()
            {
                if (Data.Revoked) throw new COMException(null,Reverted);
                var path = Data.AwaitVerified(VerifiedPath);
                if (Data.Revoked) throw new COMException(null,Reverted);
                var stream = new FileStream(FileExchange.PathForIo(path),FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
                if (stream.Length == Length) return stream;
                stream.Dispose();
                throw new InvalidDataException("暂存文件长度与清单不符。");
            }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class DiskStream : IClipboardFileStream
        {
            private const int BlockSize = 64 * 1024;
            private readonly FileSource source;
            private readonly object gate = new object();
            private FileStream disk;
            private byte[] buffer;
            private long position;
            private bool checkedEmpty;
            internal DiskStream(FileSource source,long position) { this.source = source; this.position = position; }
            private static void Count(IntPtr pointer,long value) { if (pointer != IntPtr.Zero) Marshal.WriteInt64(pointer,value); }
            private void CloseFile() { if (disk != null) { disk.Dispose(); disk = null; } }
            private void CheckEmpty()
            {
                if (source.Data.Revoked) throw new COMException(null,Reverted);
                if (source.Length == 0 && !checkedEmpty)
                {
                    using (source.Open()) { }
                    checkedEmpty = true;
                }
            }
            private int ReadChunk(byte[] buffer,int count)
            {
                if (source.Data.Revoked) throw new COMException(null,Reverted);
                if (position >= source.Length || count == 0) return 0;
                if (disk == null) disk = source.Open();
                if (disk.Position != position) disk.Position = position;
                int n = disk.Read(buffer,0,(int)Math.Min(count,source.Length-position));
                if (n == 0) throw new EndOfStreamException();
                position += n;
                if (position == source.Length) CloseFile();
                return n;
            }
            public int Read(IntPtr buffer,uint count,IntPtr read)
            {
                uint total = 0;
                try
                {
                    if (count > 0 && buffer == IntPtr.Zero) return unchecked((int)0x80030009);
                    lock (gate)
                    {
                        CheckEmpty();
                        while (total < count)
                        {
                            if (this.buffer == null) this.buffer = new byte[BlockSize];
                            int n = ReadChunk(this.buffer,(int)Math.Min((uint)BlockSize,count-total));
                            if (n == 0) break;
                            Marshal.Copy(this.buffer,0,new IntPtr(buffer.ToInt64()+total),n); total += (uint)n;
                        }
                    }
                    return total == count ? S_OK : S_FALSE;
                }
                catch (Exception ex) { return ex is COMException ? ex.HResult : ReadFault; }
                finally { if (read != IntPtr.Zero) Marshal.WriteInt32(read,unchecked((int)total)); }
            }
            public int Seek(long offset,uint origin,IntPtr newPosition)
            {
                lock (gate)
                {
                    if (origin > 2) return InvalidSeek;
                    long update;
                    try { update = checked((origin == 0 ? 0 : origin == 1 ? position : source.Length) + offset); }
                    catch (OverflowException) { return InvalidSeek; }
                    if (update < 0) return InvalidSeek;
                    position = update; Count(newPosition,position); return S_OK;
                }
            }
            public int CopyTo(IStream destination,ulong count,IntPtr read,IntPtr written)
            {
                long total = 0, sent = 0;
                IntPtr output = Marshal.AllocCoTaskMem(4);
                try
                {
                    lock (gate)
                    {
                        CheckEmpty();
                        while ((ulong)total < count)
                        {
                            if (buffer == null) buffer = new byte[BlockSize];
                            int n = ReadChunk(buffer,(int)Math.Min((ulong)BlockSize,count-(ulong)total));
                            if (n == 0) break;
                            total += n;
                            Marshal.WriteInt32(output,0); destination.Write(buffer,n,output);
                            int accepted = Marshal.ReadInt32(output);
                            if (accepted >= 0 && accepted <= n) sent += accepted;
                            if (accepted != n) return WriteFault;
                        }
                    }
                    return (ulong)total == count ? S_OK : S_FALSE;
                }
                catch (Exception ex) { return ex is COMException ? ex.HResult : ReadFault; }
                finally { Marshal.FreeCoTaskMem(output); Count(read,total); Count(written,sent); }
            }
            public int Stat(out StreamStat stat,uint flags)
            {
                stat = new StreamStat { type = 2, cbSize = source.Length, pwcsName = (flags & 1) == 0 ? source.Name : null };
                return source.Data.Revoked ? Reverted : S_OK;
            }
            public int Clone(out IClipboardFileStream clone) { lock (gate) clone = new DiskStream(source,position); return S_OK; }
            public int Write(IntPtr data,uint count,IntPtr written) { if (written != IntPtr.Zero) Marshal.WriteInt32(written,0); return AccessDenied; }
            public int SetSize(ulong length) { return AccessDenied; }
            public int Commit(uint flags) { return S_OK; }
            public int Revert() { return InvalidSeek; }
            public int LockRegion(ulong offset,ulong length,uint flags) { return InvalidSeek; }
            public int UnlockRegion(ulong offset,ulong length,uint flags) { return InvalidSeek; }
        }
    }
}
