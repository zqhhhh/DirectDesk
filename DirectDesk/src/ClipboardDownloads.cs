using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DirectDesk
{
    // Explorer requests a stream for each item it pastes. Each verified download is shared by repeat reads.
    internal sealed class ClipboardDownloads
    {
        private const string LeaseSuffix=".directdesk-clipboard-v1";
        internal readonly ClipboardFileOffer Offer;
        private readonly Link link;
        private readonly byte[] ticket;
        private readonly string cacheRoot;
        private readonly Action<FileTransferProgress,bool> progress;
        private readonly Action<string> failure;
        private readonly long total;
        // Only the current lane holder changes the counters. Cached stream reads do not count twice.
        private int verified;
        private long verifiedBytes, activeMilliseconds;
        private readonly SemaphoreSlim lane=new SemaphoreSlim(1);
        private readonly CancellationTokenSource stop=new CancellationTokenSource();
        private readonly Dictionary<int,Task<string>> downloads=new Dictionary<int,Task<string>>();
        private readonly object gate=new object();
        private string directory;
        private FileStream lease;
        private Task retirement;

        internal ClipboardDownloads(ClipboardFileOffer offer,Link host,byte[] sessionTicket,string profile,
            Action<FileTransferProgress,bool> report,Action<string> failed)
        {
            Offer=offer; link=host; ticket=sessionTicket;
            cacheRoot=Path.Combine(profile,"ClipboardCache");
            total=offer.Files.Sum(f=>f.Length);
            progress=report; failure=failed;
        }
        private void Report(SharedFile item,long done,long elapsed,bool confirmed)
        {
            long bytes=verifiedBytes+done;
            long rate=elapsed>0 ? (long)(bytes*1000.0/elapsed) : 0;
            progress(new FileTransferProgress(item.Name,verified+1,Offer.Files.Length,done,item.Length,bytes,total,rate),confirmed);
        }
        internal Task<string> GetFile(int index)
        {
            lock(gate)
            {
                if(retirement!=null) return Task.FromException<string>(new IOException("这次文件复制已结束，请重新复制。"));
                if(index<0 || index>=Offer.Files.Length) return Task.FromException<string>(new InvalidDataException("无效的文件序号。"));
                Task<string> task;
                if(!downloads.TryGetValue(index,out task) || task.IsFaulted || task.IsCanceled)
                    downloads[index]=task=Fetch(index,stop.Token);
                return task;
            }
        }
        private async Task<string> Fetch(int index,CancellationToken cancel)
        {
            await lane.WaitAsync(cancel).ConfigureAwait(false);
            try { return await Task.Run(()=>Download(index,cancel),cancel).ConfigureAwait(false); }
            finally { lane.Release(); }
        }
        private string Download(int index,CancellationToken cancel)
        {
            var item=Offer.Files[index];
            try
            {
                cancel.ThrowIfCancellationRequested();
                Report(item,0,activeMilliseconds,false);
                if(lease==null) OpenCache();
                var drive=new DriveInfo(Path.GetPathRoot(directory));
                if(drive.AvailableFreeSpace<item.Length) throw new IOException("本机磁盘空间不足，无法暂存 "+item.Name+"。");
                var timer=Stopwatch.StartNew();
                long last=-160;
                using(var file=new FileClient(link,ticket))
                {
                    string path=file.DownloadClipboardFile(Offer,index,directory,(done,total)=>{
                        long now=timer.ElapsedMilliseconds;
                        if(done==0 || (now-last<160 && done!=total)) return;
                        last=now;
                        Report(item,done,activeMilliseconds+now,false);
                    },cancel);
                    activeMilliseconds+=timer.ElapsedMilliseconds;
                    Report(item,item.Length,activeMilliseconds,true);
                    verifiedBytes+=item.Length;
                    verified++;
                    return path;
                }
            }
            catch(Exception e)
            {
                if(!cancel.IsCancellationRequested) failure("文件粘贴失败。"+Ui.Error(e));
                throw;
            }
        }
        private void OpenCache()
        {
            Directory.CreateDirectory(cacheRoot);
            if((File.GetAttributes(cacheRoot)&FileAttributes.ReparsePoint)!=0) throw new IOException("暂存文件夹无法使用。");
            foreach(var old in new DirectoryInfo(cacheRoot).EnumerateDirectories())
            {
                Guid id;
                if(Guid.TryParseExact(old.Name,"N",out id) && old.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-1)) TryRemove(old.FullName);
            }
            directory=Path.Combine(cacheRoot,Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            lease=new FileStream(directory+LeaseSuffix,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        }
        // Retiring a selection lets an already requested paste finish. Ending the session also cancels outstanding reads.
        internal Task Retire(bool abort)
        {
            lock(gate)
            {
                if(abort && !stop.IsCancellationRequested) stop.Cancel();
                if(retirement==null) retirement=CleanAfter(downloads.Values.ToArray());
                return retirement;
            }
        }
        private async Task CleanAfter(Task<string>[] active)
        {
            try { await Task.WhenAll(active).ConfigureAwait(false); }
            catch(Exception) { /* Failed transfers clean up their partial files in FileClient. */ }
            if(active.Length>0 && !stop.IsCancellationRequested)
            {
                // Allow a Shell stream that just received its verified path to open its local handle.
                try { await Task.Delay(TimeSpan.FromMinutes(1),stop.Token).ConfigureAwait(false); }
                catch(OperationCanceledException) { }
            }
            if(lease!=null)
            {
                lease.Dispose();
                TryRemove(directory);
            }
        }
        private static void TryRemove(string path)
        {
            try
            {
                var dir=new DirectoryInfo(path);
                if(!dir.Exists || (dir.Attributes&FileAttributes.ReparsePoint)!=0) return;
                string marker=path+LeaseSuffix;
                if(!File.Exists(marker) || (File.GetAttributes(marker)&FileAttributes.ReparsePoint)!=0) return;
                using(var owned=new FileStream(marker,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                {
                    var entries=dir.GetFileSystemInfos();
                    if(entries.Any(f=>(f.Attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)) return;
                    foreach(var f in entries) File.Delete(FileExchange.PathForIo(f.FullName));
                    Directory.Delete(path,false);
                }
                File.Delete(marker);
            }
            catch(IOException) { }
            catch(UnauthorizedAccessException) { }
        }
    }
}
