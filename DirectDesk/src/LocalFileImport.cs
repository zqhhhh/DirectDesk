using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DirectDesk
{
    internal static class LocalFileImport
    {
        private delegate uint CopyProgress(long total,long done,long streamSize,long streamDone,
            uint stream,uint reason,IntPtr source,IntPtr target,IntPtr state);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        private static extern bool CopyFileExW(string source,string target,CopyProgress report,IntPtr state,IntPtr cancel,uint flags);

        // Use the Windows copy engine so the source file's attributes and alternate streams
        // are preserved. Only a completed temporary file is offered in the shared folder.
        internal static int Copy(string[] paths,string folder,CancellationToken token,Action<FileTransferProgress> report)
        {
            var dest=Directory.CreateDirectory(folder);
            if((dest.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("收发文件夹不能是重定向链接。");
            var files=paths.Select(f=>new FileInfo(f)).Where(f=>!string.Equals(f.DirectoryName,dest.FullName,StringComparison.OrdinalIgnoreCase)).ToArray();
            long batchSize=files.Sum(f=>f.Length), saved=0;
            var timer=Stopwatch.StartNew();
            for(int i=0;i<files.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                var item=files[i];
                if(!FileExchange.Listed(item)) throw new IOException("文件无法加入收发文件夹。");
                FileExchange.CleanName(item.Name);
                long size=item.Length,last=-160;
                Action<long> notify=done=>{
                    long now=timer.ElapsedMilliseconds;
                    long rate=now==0 ? 0 : (long)((saved+done)*1000.0/now);
                    report(new FileTransferProgress(item.Name,i+1,files.Length,done,size,saved+done,batchSize,rate));
                };
                notify(0);
                token.ThrowIfCancellationRequested();
                Exception callbackError=null;
                bool created=false;
                CopyProgress progress=(total,done,streamSize,streamDone,stream,reason,source,target,state)=>{
                    try
                    {
                        created=true;
                        if(token.IsCancellationRequested) return 1; // PROGRESS_CANCEL
                        if(total!=size) { batchSize=checked(batchSize-size+total); size=total; }
                        long now=timer.ElapsedMilliseconds;
                        if(done>0 && now-last>=160) { last=now; notify(Math.Min(done,size)); }
                        return token.IsCancellationRequested ? 1u : 0u;
                    }
                    catch(Exception e) { callbackError=e; return 1; }
                };
                string temp=FileExchange.TempFile(dest.FullName);
                try
                {
                    if(!CopyFileExW(item.FullName,temp,progress,IntPtr.Zero,IntPtr.Zero,1)) // COPY_FILE_FAIL_IF_EXISTS
                    {
                        int error=Marshal.GetLastWin32Error();
                        if(callbackError!=null) throw callbackError;
                        token.ThrowIfCancellationRequested();
                        throw new Win32Exception(error);
                    }
                    created=true;
                    token.ThrowIfCancellationRequested();
                    FileExchange.Place(temp,dest.FullName,item.Name);
                }
                finally
                {
                    if(created && File.Exists(temp))
                    {
                        var attributes=File.GetAttributes(temp);
                        if((attributes & (FileAttributes.ReparsePoint|FileAttributes.ReadOnly))==FileAttributes.ReadOnly)
                            File.SetAttributes(temp,attributes & ~FileAttributes.ReadOnly);
                        File.Delete(temp);
                    }
                }
                notify(size);
                saved=checked(saved+size);
            }
            return files.Length;
        }
    }
}
