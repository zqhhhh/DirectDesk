using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace DirectDesk
{
    internal sealed class FileTransferProgress
    {
        internal readonly string Name;
        internal readonly int Index, Count;
        internal readonly long FileBytes, FileSize, BatchBytes, BatchSize, BytesPerSecond;
        internal FileTransferProgress(string name,int index,int count,long fileBytes,long fileSize,long batchBytes,long batchSize,long bytesPerSecond)
        {
            Name = name; Index = index; Count = count; FileBytes = fileBytes; FileSize = fileSize;
            BatchBytes = batchBytes; BatchSize = batchSize; BytesPerSecond = bytesPerSecond;
        }
        internal double Percent
        { get { return BatchSize > 0 ? BatchBytes * 100.0 / BatchSize : (Index - 1) * 100.0 / Count; } }
    }

    internal sealed class FileBatch
    {
        private sealed class Entry
        {
            internal string Name, Source;
            internal long Size;
        }
        private readonly Entry[] entries;
        private readonly string directory, saveAs;
        private readonly bool overwrite;
        private long expectedBytes;
        internal int Completed { get; private set; }
        internal long VerifiedBytes { get; private set; }
        internal long BytesPerSecond { get; private set; }
        internal string LastSaved { get; private set; }
        internal bool UnconfirmedUpload { get; private set; }
        internal int Count { get { return entries.Length; } }
        internal double VerifiedPercent
        { get { return expectedBytes > 0 ? VerifiedBytes * 100.0 / expectedBytes : Completed * 100.0 / Count; } }
        internal string CurrentName { get { return Completed < Count ? entries[Completed].Name : ""; } }
        internal bool Uploading { get { return entries[0].Source != null; } }

        private FileBatch(Entry[] files,string folder,string singlePath,bool replace)
        {
            if (files.Length == 0) throw new ArgumentException("请至少选择一个文件。");
            entries = files; directory = folder; saveAs = singlePath; overwrite = replace;
            expectedBytes = entries.Sum(f => f.Size);
        }
        internal static FileBatch Uploads(string[] paths)
        {
            var files = paths.Select(path => {
                var info = new FileInfo(path);
                if (!info.Exists) throw new IOException("文件无法读取，请检查 " + info.Name + "。");
                return new Entry { Source = info.FullName, Name = FileExchange.CleanName(info.Name), Size = info.Length };
            }).ToArray();
            return new FileBatch(files,null,null,false);
        }
        private static Entry FromRemote(SharedFile file)
        {
            if (file.Length < 0) throw new InvalidDataException("远端文件长度无效。");
            return new Entry { Name = FileExchange.CleanName(file.Name), Size = file.Length };
        }
        internal static FileBatch Downloads(SharedFile[] files,string directory)
        {
            string folder = Path.GetFullPath(directory);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("本机保存文件夹已移除。");
            return new FileBatch(files.Select(FromRemote).ToArray(),folder,null,false);
        }
        internal static FileBatch SaveAs(SharedFile file,string path,bool replace)
        { return new FileBatch(new[] { FromRemote(file) },null,Path.GetFullPath(path),replace); }

        internal void Transfer(Link invite,byte[] ticket,CancellationToken cancel,Action<FileTransferProgress> report)
        {
            var clock = Stopwatch.StartNew();
            long startingBytes = VerifiedBytes, lastReport = -180;
            while (Completed < Count)
            {
                cancel.ThrowIfCancellationRequested();
                var item = entries[Completed];
                UnconfirmedUpload = false;
                using (var file = new FileClient(invite,ticket))
                using (cancel.Register(file.Abort))
                {
                    bool announced = false;
                    Action<long,long> progress = (done,length) => {
                        cancel.ThrowIfCancellationRequested();
                        // The file may have changed size since the user selected it.
                        expectedBytes = checked(expectedBytes - item.Size + length); item.Size = length;
                        long now = clock.ElapsedMilliseconds;
                        if (report == null || (announced && now - lastReport < 160 && done != length)) return;
                        lastReport = now; announced = true;
                        long batchBytes = checked(VerifiedBytes + done);
                        BytesPerSecond = Rate(batchBytes - startingBytes,now);
                        report(new FileTransferProgress(item.Name,Completed+1,Count,done,length,batchBytes,expectedBytes,BytesPerSecond));
                    };
                    progress(0,item.Size);
                    cancel.ThrowIfCancellationRequested();
                    if (Uploading)
                    {
                        try { LastSaved = file.Upload(item.Source,progress); }
                        finally { UnconfirmedUpload = file.WaitingForUploadReceipt; }
                    }
                    else if (saveAs == null) LastSaved = file.DownloadToDirectory(item.Name,directory,progress,cancel);
                    else { file.Download(item.Name,saveAs,progress,overwrite,cancel); LastSaved = saveAs; }
                }
                VerifiedBytes = checked(VerifiedBytes + item.Size); Completed++;
                BytesPerSecond = Rate(VerifiedBytes - startingBytes,clock.ElapsedMilliseconds);
            }
        }
        private static long Rate(long bytes,long milliseconds)
        { return milliseconds == 0 ? 0 : (long)(bytes * 1000.0 / milliseconds); }
    }
}
