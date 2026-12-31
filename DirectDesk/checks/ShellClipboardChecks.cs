using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using OleData = System.Runtime.InteropServices.ComTypes.IDataObject;
using StreamStat = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace DirectDesk
{
    internal static partial class Checks
    {
        // Run only in a fresh --shell-clipboard-only process, before any WPF window is created.
        internal static void ShellClipboardIsolatedCheck(string directory) { ShellClipboardFixture.Run(directory); }
    }

    internal static class ShellClipboardFixture
    {
        private const string prefix = "DirectDeskClipTest-";
        private const string reportVariable = "DIRECTDESK_SHELL_CLIP_FIXTURE_LOG";
        private const string targetVariable = "DIRECTDESK_SHELL_CLIP_FIXTURE_DESTINATION";
        private const string rootVariable = "DIRECTDESK_SHELL_CLIP_FIXTURE_ROOT";
        private static string logPath;
        private static string fixtureRoot;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Startup
        {
            public int size; public string reserved, desktop, title;
            public int x,y,width,height,charsX,charsY,fill,flags;
            public short show,bytes; public IntPtr data,stdin,stdout,stderr;
        }
        [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr process, thread; public uint id,tid; }
        [DllImport("user32.dll", CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr CreateWindowStation(string name,uint flags,uint access,IntPtr security);
        [DllImport("user32.dll", CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,uint flags,uint access,IntPtr security);
        [DllImport("user32.dll", SetLastError=true)] private static extern bool SetProcessWindowStation(IntPtr station);
        [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
        [DllImport("user32.dll")] private static extern bool CloseWindowStation(IntPtr station);
        [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool GetUserObjectInformation(IntPtr handle,int index,StringBuilder name,int bytes,out int required);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern bool CreateProcess(string file,StringBuilder args,IntPtr processSecurity,IntPtr threadSecurity,bool inherit,uint flags,IntPtr environment,string cwd,ref Startup start,out ProcessInfo info);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);
        [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process,out int exit);
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process,int exit);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll",SetLastError=true)] private static extern bool DeviceIoControl(SafeFileHandle file,uint code,IntPtr input,int inputSize,IntPtr output,int outputSize,out int returned,IntPtr overlapped);
        [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr unused);
        [DllImport("ole32.dll")] private static extern void OleUninitialize();
        [DllImport("ole32.dll")] private static extern int OleGetClipboard(out OleData data);
        [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
        [DllImport("ole32.dll")] private static extern int CreateStreamOnHGlobal(IntPtr memory,[MarshalAs(UnmanagedType.Bool)] bool free,out IntPtr stream);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
        [DllImport("shell32.dll", CharSet=CharSet.Unicode, PreserveSig=false)]
        private static extern void SHCreateItemFromParsingName(string path,IntPtr context,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
        private interface IShellItem
        {
            void BindToHandler(IntPtr context,ref Guid handler,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out object result);
        }
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Ansi)]
        private struct InvokeInfo
        {
            internal int size,mask; internal IntPtr hwnd;
            internal string verb,parameters,directory; internal int show,hotKey; internal IntPtr icon;
        }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E4-0000-0000-C000-000000000046")]
        private interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr menu,uint index,uint first,uint last,uint flags);
            void InvokeCommand(ref InvokeInfo command);
        }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
        private interface IFileOperation
        {
            void Advise(); void Unadvise(); void SetOperationFlags(uint flags);
            void SetProgressMessage(); void SetProgressDialog(); void SetProperties(); void SetOwnerWindow();
            void ApplyPropertiesToItem(); void ApplyPropertiesToItems(); void RenameItem(); void RenameItems();
            void MoveItem(); void MoveItems(); void CopyItem();
            void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object data,IShellItem folder);
            void DeleteItem(); void DeleteItems(); void NewItem(); void PerformOperations();
            void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { internal int left,top,right,bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct FolderSettings { internal uint mode,flags; }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("DFD3B6B5-C10C-4BE9-85F6-A66969F402F6")]
        private interface IExplorerBrowser
        {
            void Initialize(IntPtr parent,ref Rect bounds,ref FolderSettings settings); void Destroy();
            void SetRect(); void SetPropertyBag([MarshalAs(UnmanagedType.LPWStr)] string bag); void SetEmptyText(); void SetFolderSettings();
            void Advise(); void Unadvise(); void SetOptions(uint options); void GetOptions(); void BrowseToIDList();
            void BrowseToObject([MarshalAs(UnmanagedType.IUnknown)] object item,uint flags);
            void FillFromObject(); void RemoveAll();
            [PreserveSig] int GetCurrentView(ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellView view);
        }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E3-0000-0000-C000-000000000046")]
        private interface IShellView
        {
            void GetWindow(out IntPtr window); void ContextSensitiveHelp(); void TranslateAccelerator(); void EnableModeless(); void UIActivate();
            void Refresh(); void CreateViewWindow(); void DestroyViewWindow(); void GetCurrentInfo(); void AddPropertySheetPages(); void SaveViewState();
            void SelectItem(); void GetItemObject(uint item,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IContextMenu menu);
        }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
        private interface IFolderView
        {
            void GetCurrentViewMode(); void SetCurrentViewMode();
            void GetFolder(ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IPersistFolder2 folder);
        }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1AC3D9F0-175C-11D1-95BE-00609797EA4F")]
        private interface IPersistFolder2
        {
            void GetClassID(); void Initialize(); void GetCurFolder(out IntPtr pidl);
        }
        [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern bool SHGetPathFromIDList(IntPtr pidl,StringBuilder path);
        [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern uint DragQueryFile(IntPtr drop,uint index,StringBuilder path,uint capacity);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadNative(IntPtr self,IntPtr data,uint bytes,out uint read);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SeekNative(IntPtr self,long offset,uint origin,out long position);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StatNative(IntPtr self,out StreamStat stat,uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CopyNative(IntPtr self,IntPtr destination,ulong length,out ulong read,out ulong written);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CloneNative(IntPtr self,out IntPtr clone);
        private static T Slot<T>(IntPtr instance,int index) where T : class
        {
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance),index*IntPtr.Size),typeof(T));
        }
        private static void Assert(bool pass,string description)
        { if (!pass) throw new InvalidOperationException(description); }
        private static void Win32(bool pass)
        { if (!pass) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
        private static void Stage(string text)
        { File.AppendAllText(logPath,text + Environment.NewLine); }
        private static string Station()
        {
            var buf = new StringBuilder(260); int used;
            Win32(GetUserObjectInformation(GetProcessWindowStation(),2,buf,buf.Capacity*2,out used));
            return buf.ToString();
        }

        internal static void Run(string directory)
        {
            string currentStation = Station();
            if (currentStation.StartsWith(prefix,StringComparison.Ordinal) &&
                GuidIsValid(currentStation.Substring(prefix.Length)))
            {
                logPath = Environment.GetEnvironmentVariable(reportVariable);
                Assert(!string.IsNullOrEmpty(logPath) && Path.IsPathRooted(logPath),"isolated fixture log missing");
                try
                {
                    Marshal.ThrowExceptionForHR(OleInitialize(IntPtr.Zero));
                    try
                    {
                        string target = Environment.GetEnvironmentVariable(targetVariable);
                        if (target == null)
                        {
                            fixtureRoot = directory;
                            string preview=Environment.GetEnvironmentVariable("DIRECTDESK_TEST_INTERACTION_WINDOWS");
                            if(!string.IsNullOrEmpty(preview))
                            {
                                Checks.InteractionWindowChecks(directory,preview);
                                Stage("verified nonactivating file progress, compact view, ETA, cancellation and completion, local text paste, legacy acknowledgements, two-member direct paste into a Windows edit control, recent popup at 720 and 960, inactive WPF mouse movement through TLS, dual-window focus and two controllers using the private station clipboard");
                                return;
                            }
                            Verify(directory);
                            Checks.FileClipboardShellEndToEnd(directory,PasteFromSeparateExplorer);
                        }
                        else
                        {
                            fixtureRoot = Environment.GetEnvironmentVariable(rootVariable);
                            CheckTarget(target);
                            Stage("separate Shell consumer " + Station());
                            ShellPaste(target);
                        }
                    }
                    finally { OleUninitialize(); }
                }
                catch (Exception ex) { Stage(ex.ToString()); throw; }
                return;
            }
            string stationName = prefix + Guid.NewGuid().ToString("N");
            IntPtr station = CreateWindowStation(stationName,0,0x000F037F,IntPtr.Zero);
            Win32(station != IntPtr.Zero);
            IntPtr previous = GetProcessWindowStation(), desktop = IntPtr.Zero;
            try
            {
                Win32(SetProcessWindowStation(station));
                try { desktop = CreateDesktop("Default",IntPtr.Zero,IntPtr.Zero,0,0x000F01FF,IntPtr.Zero); Win32(desktop != IntPtr.Zero); }
                finally { Win32(SetProcessWindowStation(previous)); }
                var start = new Startup { size = Marshal.SizeOf(typeof(Startup)), desktop = stationName + "\\Default" };
                string log = Path.Combine(directory,"shell-fixture.log");
                var file = Assembly.GetEntryAssembly().Location;
                var line = new StringBuilder("\"" + file + "\" --shell-clipboard-only");
                ProcessInfo info;
                string priorLog = Environment.GetEnvironmentVariable(reportVariable);
                Environment.SetEnvironmentVariable(reportVariable,log);
                try { Win32(CreateProcess(file,line,IntPtr.Zero,IntPtr.Zero,false,0x08000000,IntPtr.Zero,null,ref start,out info)); }
                finally { Environment.SetEnvironmentVariable(reportVariable,priorLog); }
                try
                {
                    if (WaitForSingleObject(info.process,180000) != 0)
                    { TerminateProcess(info.process,100); throw new TimeoutException("Isolated Shell fixture timed out. " + (File.Exists(log) ? File.ReadAllText(log) : "")); }
                    int code; Win32(GetExitCodeProcess(info.process,out code));
                    string details = File.Exists(log) ? File.ReadAllText(log) : "";
                    Assert(code == 0 && details.Contains("verified"),"Isolated Shell fixture failed (" + code + "). " + details);
                    Console.Write(details);
                }
                finally { CloseHandle(info.process); CloseHandle(info.thread); }
            }
            finally { if (desktop != IntPtr.Zero) CloseDesktop(desktop); CloseWindowStation(station); }
        }
        private static bool GuidIsValid(string text)
        { Guid id; return Guid.TryParseExact(text,"N",out id); }
        private static void CheckTarget(string target)
        {
            string root=Path.GetFullPath(fixtureRoot).TrimEnd('\\');
            Assert(string.Equals(Path.GetDirectoryName(root),Path.GetTempPath().TrimEnd('\\'),StringComparison.OrdinalIgnoreCase) &&
                (Path.GetFileName(root).StartsWith("DirectDesk-Checks-",StringComparison.Ordinal) ||
                 Path.GetFileName(root).StartsWith("DirectDesk-Shell-Data-",StringComparison.Ordinal)) &&
                Path.GetFullPath(target).StartsWith(root+"\\",StringComparison.OrdinalIgnoreCase) && Directory.Exists(target),
                "Shell fixture destination must be inside the dedicated temporary directory");
        }

        private static FORMATETC Request(string name,int index,TYMED medium)
        { return new FORMATETC { cfFormat = unchecked((short)RegisterClipboardFormat(name)), dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = medium }; }
        private static byte[] Metadata(OleData data,string name,int size)
        {
            var format = Request(name,-1,TYMED.TYMED_HGLOBAL);
            STGMEDIUM storage; data.GetData(ref format,out storage);
            try
            {
                Assert(storage.tymed == TYMED.TYMED_HGLOBAL,"expected HGLOBAL metadata");
                var pointer = GlobalLock(storage.unionmember); Assert(pointer != IntPtr.Zero,"global lock failed");
                try { var result = new byte[size]; Marshal.Copy(pointer,result,0,result.Length); return result; }
                finally { GlobalUnlock(storage.unionmember); }
            }
            finally { ReleaseStgMedium(ref storage); }
        }
        private static OleData Clipboard()
        { OleData data; Marshal.ThrowExceptionForHR(OleGetClipboard(out data)); return data; }
        private static SharedFile[] OfferedFiles()
        {
            var data=Clipboard();
            int count=BitConverter.ToInt32(Metadata(data,"FileGroupDescriptorW",4),0);
            Assert(count>0 && count<=ClipboardFileOffer.MaxFiles,"Shell clipboard descriptor count");
            byte[] bytes=Metadata(data,"FileGroupDescriptorW",checked(4+count*592));
            var result=new SharedFile[count];
            for(int i=0;i<count;i++)
            {
                int offset=4+i*592;
                string name=Encoding.Unicode.GetString(bytes,offset+72,520).TrimEnd('\0');
                long length=((long)BitConverter.ToUInt32(bytes,offset+64)<<32) | BitConverter.ToUInt32(bytes,offset+68);
                result[i]=new SharedFile(FileExchange.CleanName(name,ClipboardFileOffer.MaxNameLength),length);
            }
            return result;
        }
        private static bool CompletedFiles(string directory,SharedFile[] files)
        {
            return files.All(f => {
                var actual=new FileInfo(FileExchange.PathForIo(Path.Combine(directory,f.Name))); return actual.Exists && actual.Length==f.Length;
            });
        }
        private static void ShellPaste(string target)
        {
            var expected=OfferedFiles();
            var iid = typeof(IShellItem).GUID; IShellItem folder;
            SHCreateItemFromParsingName(target,IntPtr.Zero,ref iid,out folder);
            using (var host = new System.Windows.Forms.Form { Width=500,Height=320,ShowInTaskbar=false,Text="DirectDesk isolated Shell test" })
            {
                host.Show();
                var browser = (IExplorerBrowser)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("71F96385-DDD6-48D3-A0C1-AE06E8B055FB")));
                var bounds = new Rect { right=400,bottom=240 }; var settings = new FolderSettings { mode=4 };
                browser.Initialize(host.Handle,ref bounds,ref settings);
                try
                {
                    browser.SetOptions(0x80); // EBO_NOPERSISTVIEWSTATE
                    browser.BrowseToObject(folder,0);
                    var viewId = typeof(IShellView).GUID; IShellView view=null;
                    var timer = Stopwatch.StartNew();
                    while (timer.ElapsedMilliseconds<6000)
                    {
                        System.Windows.Forms.Application.DoEvents();
                        if (browser.GetCurrentView(ref viewId,out view)>=0 && view!=null) break;
                        Thread.Sleep(20);
                    }
                    Assert(view!=null,"test folder view not initialized");
                    var persistId=typeof(IPersistFolder2).GUID; IPersistFolder2 location;
                    ((IFolderView)view).GetFolder(ref persistId,out location); IntPtr pidl; location.GetCurFolder(out pidl);
                    var path=new StringBuilder(260);
                    try { Assert(SHGetPathFromIDList(pidl,path) && string.Equals(path.ToString(),target,StringComparison.OrdinalIgnoreCase),"unexpected Shell view folder"); }
                    finally { Marshal.FreeCoTaskMem(pidl); Marshal.ReleaseComObject(location); }
                    var menuId=typeof(IContextMenu).GUID; IContextMenu menu; view.GetItemObject(0,ref menuId,out menu);
                    IntPtr viewWindow; view.GetWindow(out viewWindow);
                    IntPtr popup=CreatePopupMenu();
                    try
                    {
                        Marshal.ThrowExceptionForHR(menu.QueryContextMenu(popup,0,1,0x7fff,0));
                        var command = new InvokeInfo { size=Marshal.SizeOf(typeof(InvokeInfo)),mask=0x500,hwnd=viewWindow,verb="paste",show=1 };
                        menu.InvokeCommand(ref command);
                        timer.Restart();
                        while (!CompletedFiles(target,expected) && timer.ElapsedMilliseconds<55000)
                        { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
                        Assert(CompletedFiles(target,expected),"Explorer folder Paste did not create the offered files");
                        int sample=Array.FindIndex(expected,f=>f.Length>2 && f.Length<=65536);
                        if (sample>=0) CheckStreamCopy(Clipboard(),sample,FileExchange.PathForIo(Path.Combine(target,expected[sample].Name)));
                    }
                    finally { DestroyMenu(popup); Marshal.ReleaseComObject(menu); Marshal.ReleaseComObject(view); }
                }
                finally { browser.Destroy(); Marshal.ReleaseComObject(browser); Marshal.ReleaseComObject(folder); }
            }
        }
        private static string Hash(string file)
        {
            using (var input = File.OpenRead(file))
            using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(input));
        }
        private static void PasteFromSeparateExplorer(string target)
        {
            string station=Station();
            Assert(station.StartsWith(prefix,StringComparison.Ordinal) && GuidIsValid(station.Substring(prefix.Length)),
                "Explorer fixture requires an isolated window station");
            CheckTarget(target);
            var start = new Startup { size=Marshal.SizeOf(typeof(Startup)),desktop=station+"\\Default" };
            string file=Assembly.GetEntryAssembly().Location;
            var line=new StringBuilder("\""+file+"\" --shell-clipboard-only"); ProcessInfo info;
            Environment.SetEnvironmentVariable(targetVariable,target);
            Environment.SetEnvironmentVariable(rootVariable,fixtureRoot);
            try
            {
                Win32(CreateProcess(file,line,IntPtr.Zero,IntPtr.Zero,false,0x08000000,IntPtr.Zero,null,ref start,out info));
            }
            finally { Environment.SetEnvironmentVariable(targetVariable,null); Environment.SetEnvironmentVariable(rootVariable,null); }
            try
            {
                var clock=Stopwatch.StartNew(); int ticks=0;
                while (WaitForSingleObject(info.process,0)==258 && clock.ElapsedMilliseconds<80000)
                { System.Windows.Forms.Application.DoEvents(); ticks++; Thread.Sleep(15); }
                int code; Win32(GetExitCodeProcess(info.process,out code));
                if (code==259) { TerminateProcess(info.process,101); throw new TimeoutException("isolated Explorer consumer"); }
                Assert(code==0,"isolated Explorer consumer failed");
                Stage("publisher STA stayed responsive throughout paste ("+ticks+" message-loop iterations)");
            }
            finally { CloseHandle(info.process); CloseHandle(info.thread); }
        }
        private static void ShellCopyItems(OleData data,string target)
        {
            var iid = typeof(IShellItem).GUID; IShellItem folder;
            SHCreateItemFromParsingName(target,IntPtr.Zero,ref iid,out folder);
            var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09")));
            try
            {
                operation.SetOperationFlags(0x614);
                operation.CopyItems(data,folder); operation.PerformOperations();
                bool aborted; operation.GetAnyOperationsAborted(out aborted); Assert(!aborted,"Windows Shell copy aborted");
            }
            finally { Marshal.ReleaseComObject(operation); Marshal.ReleaseComObject(folder); }
        }
        private static void Verify(string directory)
        {
            Stage("private station " + Station());
            var cache = Directory.CreateDirectory(Path.Combine(directory,"cache"));
            var target = Directory.CreateDirectory(Path.Combine(directory,"paste"));
            string[] paths = { Path.Combine(cache.FullName,"海报.psd"), Path.Combine(cache.FullName,"片段.mp4") };
            var block = new byte[65536]; new Random(6183).NextBytes(block);
            using (var f = File.Create(paths[0])) { for (int i=0;i<512;i++) f.Write(block,0,block.Length); f.WriteByte(19); }
            File.WriteAllBytes(paths[1], new byte[] { 0,255,3,19,0,128,127,201 });
            var entries = new[] { new SharedFile("海报.psd",new FileInfo(paths[0]).Length), new SharedFile("片段.mp4",new FileInfo(paths[1]).Length) };
            var offer = new ClipboardFileOffer(1,Guid.NewGuid(),entries);
            int[] loads = new int[entries.Length];
            bool slow = Environment.GetEnvironmentVariable("DIRECTDESK_SHELL_CLIP_FIXTURE_SLOW") == "1";
            var ready = new Lazy<Task>(()=>Task.Delay(slow ? 35000 : 800));
            uint before = GetClipboardSequenceNumber();
            ShellFileClipboard.Publish(offer,async i => { Interlocked.Increment(ref loads[i]); await ready.Value.ConfigureAwait(false); return paths[i]; });
            Stage("published deferred file list");
            Assert(GetClipboardSequenceNumber()!=before && loads.All(n => n==0),"clipboard metadata did not publish before loading files");
            var data = Clipboard();
            var descriptors = Metadata(data,"FileGroupDescriptorW",4+entries.Length*592);
            Assert(BitConverter.ToInt32(descriptors,0)==2,"file descriptor count");
            for (int i=0;i<entries.Length;i++)
            {
                int offset = 4+i*592;
                Assert(Encoding.Unicode.GetString(descriptors,offset+72,520).TrimEnd('\0') == entries[i].Name,"leaf-only Unicode name");
                Assert(BitConverter.ToUInt32(descriptors,offset+68) == entries[i].Length,"file descriptor length");
            }
            Assert(BitConverter.ToInt32(Metadata(data,"Preferred DropEffect",4),0)==1 &&
                Metadata(data,ShellFileClipboard.PrivateFormat,1).Length==1,"copy or private marker");
            var formats = data.EnumFormatEtc(DATADIR.DATADIR_GET);
            var item = new FORMATETC[1]; int[] found = new int[1]; bool hasContent = false;
            while (formats.Next(1,item,found)==0) if (item[0].cfFormat==Request("FileContents",0,TYMED.TYMED_ISTREAM).cfFormat) hasContent = true;
            Assert(hasContent,"missing enumerated FileContents");
            Assert(loads.All(n=>n==0),"enumerating the offer started downloads");
            Stage("invoking Shell folder Paste once, while content is pending" + (slow ? " for 35 seconds" : ""));
            PasteFromSeparateExplorer(target.FullName);
            var wait = Stopwatch.StartNew();
            while (!entries.All(e => {
                var f = new FileInfo(Path.Combine(target.FullName,e.Name)); return f.Exists && f.Length==e.Length;
            }) && wait.ElapsedMilliseconds < (slow ? 55000 : 15000))
            { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(15); }
            Stage("downloads " + string.Join(",",loads.Select(n=>n.ToString())) + " files " + string.Join(",",Directory.GetFiles(target.FullName).Select(Path.GetFileName)));
            foreach (var pair in entries.Select((entry,index) => new { entry,index }))
                Assert(Hash(Path.Combine(target.FullName,pair.entry.Name))==Hash(paths[pair.index]),"pasted bytes changed");
            Assert(loads.All(n=>n==1),"duplicate or missing fetch");
            Stage("native Shell pasted two original binaries including a 32 MiB PSD");
            var repeat=Directory.CreateDirectory(Path.Combine(directory,"copy-engine"));
            ShellCopyItems(data,repeat.FullName);
            for(int i=0;i<entries.Length;i++) Assert(Hash(Path.Combine(repeat.FullName,entries[i].Name))==Hash(paths[i]),"IFileOperation copy differs");
            Assert(loads.All(n=>n==1),"second Shell request repeated a file download");
            CheckStreamCopy(data,1,paths[1]);
            long largeSize = (1L<<32)+8195;
            string sparse = Path.Combine(cache.FullName,"大文件.mov");
            using (var file = File.Create(sparse))
            {
                int unused; Win32(DeviceIoControl(file.SafeFileHandle,0x900c4,IntPtr.Zero,0,IntPtr.Zero,0,out unused,IntPtr.Zero));
                file.SetLength(largeSize); file.Position=largeSize-3; file.Write(new byte[]{ 0xea,0x00,0x82 },0,3);
            }
            var large = new ClipboardFileOffer(2,Guid.NewGuid(),new[]{ new SharedFile("大文件.mov",largeSize) });
            ShellFileClipboard.Publish(large,i => Task.FromResult(sparse));
            ShellFileClipboard.Revoke(offer);
            var snapshot = Clipboard();
            byte[] group = Metadata(snapshot,"FileGroupDescriptorW",596);
            Assert(BitConverter.ToUInt32(group,68)==1 && BitConverter.ToUInt32(group,72)==8195,"64-bit file descriptor");
            var request = Request("FileContents",0,TYMED.TYMED_ISTREAM); STGMEDIUM content;
            snapshot.GetData(ref request,out content);
            try
            {
                var stream = content.unionmember; StreamStat info; long pos;
                Marshal.ThrowExceptionForHR(Slot<StatNative>(stream,12)(stream,out info,1));
                Assert(info.cbSize==largeSize && info.type==2,"64-bit IStream.Stat");
                Marshal.ThrowExceptionForHR(Slot<SeekNative>(stream,5)(stream,-3,2,out pos)); Assert(pos==largeSize-3,"64-bit Seek");
                var bytes = Marshal.AllocCoTaskMem(4);
                try
                {
                    uint n; int hr=Slot<ReadNative>(stream,3)(stream,bytes,4,out n);
                    Assert(hr==1 && n==3 && Marshal.ReadByte(bytes)==0xea && Marshal.ReadByte(bytes,1)==0 && Marshal.ReadByte(bytes,2)==0x82,"native IStream short read above 4 GiB");
                }
                finally { Marshal.FreeCoTaskMem(bytes); }
            }
            finally { ReleaseStgMedium(ref content); }
            ShellFileClipboard.Revoke(large);
            Assert(!HasDescriptors(),"revoked descriptor remains on isolated clipboard");
            CheckEmptyAndReplacement(cache.FullName);
            CheckExtendedPathAndRetry(cache.FullName);
            Stage("verified 64-bit stream size, seek, short read and scoped revocation");
        }
        private static void CheckExtendedPathAndRetry(string cache)
        {
            string name=new string('x',190)+".bin", path=Path.Combine(cache,name);
            Assert(path.Length>=260,"long-path fixture is too short");
            string extended=FileExchange.PathForIo(path);
            File.WriteAllBytes(extended,new byte[]{0,255}); int loads=0; bool available=false;
            var offer=new ClipboardFileOffer(5,Guid.NewGuid(),new[]{new SharedFile(name,2)});
            try
            {
                ShellFileClipboard.Publish(offer,i=>{
                    Interlocked.Increment(ref loads);
                    return Volatile.Read(ref available) ? Task.FromResult(extended) :
                        Task.FromException<string>(new IOException("fixture connection interrupted"));
                });
                var format=new FORMATETC { cfFormat=15,dwAspect=DVASPECT.DVASPECT_CONTENT,lindex=-1,tymed=TYMED.TYMED_HGLOBAL };
                var data=Clipboard(); STGMEDIUM storage; bool failed=false;
                try { data.GetData(ref format,out storage); ReleaseStgMedium(ref storage); }
                catch(Exception) { failed=true; }
                Assert(failed,"incomplete local selection was exposed as CF_HDROP");
                Volatile.Write(ref available,true);
                data.GetData(ref format,out storage);
                try
                {
                    var value=new StringBuilder(path.Length+1);
                    Assert(DragQueryFile(storage.unionmember,0,value,(uint)value.Capacity)==path.Length &&
                        value.ToString()==path && loads>=2,"long CF_HDROP must contain only the completed standard local path");
                }
                finally { ReleaseStgMedium(ref storage); }
            }
            finally { ShellFileClipboard.Revoke(offer); File.Delete(extended); }
        }
        private static void CheckStreamCopy(OleData data,int index,string path)
        {
            var request=Request("FileContents",index,TYMED.TYMED_ISTREAM); STGMEDIUM medium;
            data.GetData(ref request,out medium); IntPtr destination=IntPtr.Zero,clone=IntPtr.Zero;
            try
            {
                var source=medium.unionmember; long offset;
                Marshal.ThrowExceptionForHR(Slot<SeekNative>(source,5)(source,2,0,out offset));
                Marshal.ThrowExceptionForHR(Slot<CloneNative>(source,13)(source,out clone));
                Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(IntPtr.Zero,true,out destination));
                ulong read,written; int hr=Slot<CopyNative>(clone,7)(clone,destination,ulong.MaxValue,out read,out written);
                byte[] expected=File.ReadAllBytes(path).Skip(2).ToArray();
                Assert(hr==1 && read==(ulong)expected.Length && written==read,"IStream.CopyTo count");
                Marshal.ThrowExceptionForHR(Slot<SeekNative>(source,5)(source,0,1,out offset)); Assert(offset==2,"independent stream clone");
                Marshal.ThrowExceptionForHR(Slot<SeekNative>(destination,5)(destination,0,0,out offset));
                IntPtr buffer=Marshal.AllocCoTaskMem(expected.Length);
                try
                {
                    uint n; Marshal.ThrowExceptionForHR(Slot<ReadNative>(destination,3)(destination,buffer,(uint)expected.Length,out n));
                    byte[] actual=new byte[n]; Marshal.Copy(buffer,actual,0,actual.Length);
                    Assert(actual.SequenceEqual(expected),"IStream.CopyTo binary mismatch");
                }
                finally { Marshal.FreeCoTaskMem(buffer); }
            }
            finally
            {
                if(clone!=IntPtr.Zero) Marshal.Release(clone);
                if(destination!=IntPtr.Zero) Marshal.Release(destination);
                ReleaseStgMedium(ref medium);
            }
        }
        private static void CheckEmptyAndReplacement(string cache)
        {
            string path=Path.Combine(cache,"empty.bin"); File.WriteAllBytes(path,new byte[0]);
            var empty=new ClipboardFileOffer(3,Guid.NewGuid(),new[]{new SharedFile("empty.bin",0)});
            int verified=0;
            ShellFileClipboard.Publish(empty,i=>{ Interlocked.Increment(ref verified); return Task.FromResult(path); });
            var format=Request("FileContents",0,TYMED.TYMED_ISTREAM); STGMEDIUM result;
            Clipboard().GetData(ref format,out result);
            try
            {
                uint n; int hr=Slot<ReadNative>(result.unionmember,3)(result.unionmember,IntPtr.Zero,0,out n);
                Assert(hr==0 && n==0 && verified==1,"empty file must still verify");
            }
            finally { ReleaseStgMedium(ref result); }
            var denied=new ClipboardFileOffer(4,Guid.NewGuid(),empty.Files);
            ShellFileClipboard.Publish(denied,i=>Task.FromException<string>(new IOException("fixture authorization expired")));
            Clipboard().GetData(ref format,out result);
            IntPtr destination=IntPtr.Zero;
            try
            {
                Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(IntPtr.Zero,true,out destination));
                ulong n,w; int hr=Slot<CopyNative>(result.unionmember,7)(result.unionmember,destination,0,out n,out w);
                Assert(hr<0 && n==0 && w==0,"unauthorized empty CopyTo succeeded");
            }
            finally { if(destination!=IntPtr.Zero) Marshal.Release(destination); ReleaseStgMedium(ref result); }
            System.Windows.Forms.Clipboard.SetText("isolated local copy");
            ShellFileClipboard.Revoke(denied);
            Assert(System.Windows.Forms.Clipboard.GetText()=="isolated local copy","revoke erased a newer local copy");
        }
        private static bool HasDescriptors()
        {
            var data = Clipboard();
            if (data == null) return false;
            var format = Request("FileGroupDescriptorW",-1,TYMED.TYMED_HGLOBAL);
            return data.QueryGetData(ref format)==0;
        }
    }
}
