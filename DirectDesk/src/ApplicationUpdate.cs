using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DirectDesk
{
    internal sealed class UpdateFile
    {
        internal readonly string Name, Hash;
        internal readonly long Size;
        internal UpdateFile(string name,long size,string hash) { Name=name; Size=size; Hash=hash; }
    }

    internal sealed class UpdateRelease
    {
        internal const long Limit=256L*1024*1024;
        private const int ManifestLimit=16384;
        internal readonly Version Version;
        internal readonly UpdateFile Package;
        internal readonly UpdateFile[] Files;
        internal readonly byte[] Signed;
        internal readonly string SourceBase;
        private static readonly string[] Required={ "DirectDesk.exe","BouncyCastle.Cryptography.dll","使用说明.md","许可证/BouncyCastle.md","许可证/QRCoder-MIT.txt","RustDesk/LICENSE.txt" };
        private UpdateRelease(Version version,UpdateFile package,UpdateFile[] files,byte[] signed,string sourceBase)
        { Version=version; Package=package; Files=files; Signed=signed; SourceBase=sourceBase; }
        internal static void Require(bool condition)
        { if(!condition) throw new InvalidDataException("更新文件校验失败，请稍后重新检查更新。"); }
        private static UpdateFile FileRow(string row)
        {
            var parts=row.Split('|'); long size;
            Require(parts.Length==3);
            Require(long.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out size) && size>0 && size<=Limit);
            Require(Regex.IsMatch(parts[2],@"\A[0-9A-F]{64}\z"));
            return new UpdateFile(parts[0],size,parts[2]);
        }
        internal static UpdateRelease Read(string path,string publicKey)
        {
            using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
                return Read(f,f.Length,publicKey,null,CancellationToken.None);
        }
        internal static UpdateRelease Read(Stream stream,long length,string publicKey,string sourceBase,CancellationToken cancel)
        {
            Require(length!=0 && length<=ManifestLimit);
            var buffer=new byte[ManifestLimit+1];
            int received=0;
            while(received<buffer.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int count=stream.Read(buffer,received,buffer.Length-received);
                if(count==0) break;
                received+=count;
            }
            Require(received>0 && received<=ManifestLimit && (length<0 || received==length));
            var signed=new byte[received];
            Buffer.BlockCopy(buffer,0,signed,0,received);
            int split=Array.IndexOf(signed,(byte)'\n'); Require(split>0 && split<800);
            byte[] signature;
            try { signature=Convert.FromBase64String(Encoding.ASCII.GetString(signed,0,split)); }
            catch(FormatException) { throw new InvalidDataException("更新清单签名无效。"); }
            using(var key=RSA.Create())
            {
                key.FromXmlString(publicKey);
                Require(key.VerifyData(signed,split+1,signed.Length-split-1,signature,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
            }
            var lines=new UTF8Encoding(false,true).GetString(signed,split+1,signed.Length-split-1).Split('\n');
            Require(lines.Length==11 && lines[0]=="DirectDesk/Windows-x64/1" && lines[10]=="");
            Version v; Require(Version.TryParse(lines[1],out v) && v.Build>=0 && v.Revision<0 && v.ToString(3)==lines[1]);
            var package=FileRow(lines[2]); Require(package.Name=="DirectDesk-"+v+"-Windows-x64.zip");
            var files=lines.Skip(3).Take(7).Select(FileRow).ToArray();
            var names=files.Select(f=>f.Name).ToArray();
            Require(Required.All(n=>names.Contains(n,StringComparer.Ordinal)) &&
                names.Count(n=>n=="RustDesk/DirectDeskEngine.exe" || Regex.IsMatch(n,@"\ARustDesk/rustdesk-[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}-x86_64\.exe\z"))==1 &&
                files.Sum(f=>f.Size)<=Limit);
            return new UpdateRelease(v,package,files,signed,sourceBase);
        }
    }

    internal sealed class ApplicationUpdate
    {
        internal const string ManifestName="latest.ddm";
        private const string Receipt="release.ddm";
        private const string GithubHost="github.com", GithubAssetHost="release-assets.githubusercontent.com";
        private const int MaxGithubRedirects=4;
        private readonly string feed,cache,key;
        private readonly bool machineStore;
        private readonly CompanyUpdateSettings company;
        private string httpsFeed;
        internal ApplicationUpdate(string feedPath,string cachePath,string publisherKey,bool protectedMachineStore=false,
            string httpsFeed=null,CompanyUpdateSettings company=null)
        {
            feed=feedPath; cache=Path.GetFullPath(cachePath); key=publisherKey; machineStore=protectedMachineStore; this.company=company;
            HttpsFeed=httpsFeed;
        }
        internal string HttpsFeed
        {
            get { return Volatile.Read(ref httpsFeed); }
            set { Volatile.Write(ref httpsFeed,NormalizeHttpsFeed(value)); }
        }
        internal static string NormalizeHttpsFeed(string address)
        {
            if(string.IsNullOrWhiteSpace(address)) return null;
            address=address.Trim();
            Uri uri;
            if(address.Length>2048 || address.IndexOf('\\')>=0 || address.Any(char.IsControl) ||
                !Uri.TryCreate(address,UriKind.Absolute,out uri) || uri.Scheme!=Uri.UriSchemeHttps ||
                string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0)
                throw new ArgumentException("请输入不含账号、查询参数或页面锚点的 HTTPS 更新目录地址。","address");
            string directory=uri.AbsoluteUri;
            return directory.EndsWith("/",StringComparison.Ordinal) ? directory : directory+"/";
        }
        internal static ApplicationUpdate ForUser()
        {
            bool elevated=Elevated;
            string location=elevated ? MachineUpdateStore.Folder : Path.Combine(Vault.DirectoryPath,"Updates");
            using(var reader=new StreamReader(typeof(ApplicationUpdate).Assembly.GetManifestResourceStream("DirectDesk.UpdatePublisher")))
                return new ApplicationUpdate(null,location,reader.ReadToEnd(),elevated,UpdateFeedSettings.Load(),CompanyUpdateSettings.Load());
        }
        internal static Version RunningVersion { get { return new Version(typeof(Program).Assembly.GetName().Version.ToString(3)); } }
        internal static bool Elevated { get { using(var id=WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); } }
        // A proxy can answer the company name with a synthetic 198.18/15 address.
        // Select the known LAN share only on a domain-joined PC with an on-link company interface.
        internal static bool ProxyAddress(IPAddress address)
        {
            if(address.AddressFamily!=AddressFamily.InterNetwork) return false;
            var bytes=address.GetAddressBytes(); return bytes[0]==198 && (bytes[1]&254)==18;
        }
        internal static bool CompanySubnet(IPAddress address,IPAddress mask,IPAddress companyAddress)
        {
            if(address==null || address.AddressFamily!=AddressFamily.InterNetwork || mask==null || mask.AddressFamily!=AddressFamily.InterNetwork ||
                companyAddress==null || companyAddress.AddressFamily!=AddressFamily.InterNetwork) return false;
            var local=address.GetAddressBytes(); var netmask=mask.GetAddressBytes(); var server=companyAddress.GetAddressBytes();
            if(netmask[0]!=255 || netmask[1]!=255) return false;
            for(int i=0;i<4;i++) if((local[i]&netmask[i])!=(server[i]&netmask[i])) return false;
            return true;
        }
        private string CompanySourceDirectory()
        {
            if(company==null)
            {
                if(string.IsNullOrWhiteSpace(feed)) throw new IOException("请先在更新设置中填写 HTTPS 更新源地址。");
                return Path.GetFullPath(feed);
            }
            var resolved=Dns.GetHostAddresses(company.Host);
            if(resolved.Length>0 && resolved.All(ProxyAddress))
            {
                bool corporate=string.Equals(IPGlobalProperties.GetIPGlobalProperties().DomainName,company.Domain,StringComparison.OrdinalIgnoreCase);
                if(corporate && NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up &&
                    (n.NetworkInterfaceType==NetworkInterfaceType.Ethernet || n.NetworkInterfaceType==NetworkInterfaceType.Wireless80211))
                    .Any(n=>n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.AddressFamily==AddressFamily.InterNetwork && CompanySubnet(a.Address,a.IPv4Mask,company.Address))))
                    return company.LanPath;
                throw new IOException("公司更新域名被代理解析。请连接公司内网，或配置 HTTPS 更新源后重试。");
            }
            return company.NamedPath;
        }
        private static string GithubRepository(Uri directory)
        {
            if(directory.Host!=GithubHost || !directory.IsDefaultPort) return null;
            var match=Regex.Match(directory.AbsolutePath,
                @"\A(/[a-zA-Z0-9-]+/[a-zA-Z0-9_.-]+)/releases/(?:latest/download|download/[a-zA-Z0-9_.-]+)/\z");
            return match.Success ? match.Groups[1].Value : null;
        }
        private static bool IsRedirect(HttpStatusCode status)
        {
            int code=(int)status;
            return code==301 || code==302 || code==303 || code==307 || code==308;
        }
        internal static bool TryGithubRedirect(string repository,Uri directory,Uri address,string location,string name,
            out Uri next,out Uri resolvedDirectory)
        {
            resolvedDirectory=directory; next=null;
            if(repository==null || address.Host!=GithubHost || string.IsNullOrWhiteSpace(location) ||
                !Uri.TryCreate(address,location,out next) || next.Scheme!=Uri.UriSchemeHttps || !next.IsDefaultPort ||
                next.UserInfo.Length!=0 || next.Fragment.Length!=0 || next.Equals(address)) return false;
            if(next.Host==GithubAssetHost) return true;
            if(next.Host!=GithubHost || next.Query.Length!=0 || !next.AbsolutePath.EndsWith("/"+name,StringComparison.Ordinal)) return false;
            var pinned=new Uri(next,".");
            if(!string.Equals(GithubRepository(pinned),repository,StringComparison.OrdinalIgnoreCase) ||
                !pinned.AbsolutePath.StartsWith(repository+"/releases/download/",StringComparison.OrdinalIgnoreCase) ||
                !directory.AbsolutePath.EndsWith("/releases/latest/download/",StringComparison.Ordinal)) return false;
            resolvedDirectory=pinned;
            return true;
        }
        private static void ReadSource(string sourceBase,string name,CancellationToken cancel,Action<Stream,long,string> read)
        {
            cancel.ThrowIfCancellationRequested();
            if(!sourceBase.StartsWith("https://",StringComparison.OrdinalIgnoreCase))
            {
                using(var stream=new FileStream(Path.Combine(sourceBase,name),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
                    read(stream,stream.Length,sourceBase);
                return;
            }
            var directory=new Uri(sourceBase,UriKind.Absolute);
            string repository=GithubRepository(directory);
            Uri address=new Uri(directory,name);
            for(int redirects=0; ; redirects++)
            {
                cancel.ThrowIfCancellationRequested();
                var request=(HttpWebRequest)WebRequest.Create(address);
                request.AllowAutoRedirect=false;
                request.UseDefaultCredentials=false;
                request.PreAuthenticate=false;
                request.Timeout=8000;
                request.ReadWriteTimeout=8000;
                if(name==ManifestName) request.CachePolicy=new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
                try
                {
                    using(cancel.Register(request.Abort))
                    using(var response=(HttpWebResponse)request.GetResponse())
                    {
                        if(IsRedirect(response.StatusCode))
                        {
                            Uri next,pinned;
                            if(redirects>=MaxGithubRedirects || !TryGithubRedirect(repository,directory,address,
                                response.Headers[HttpResponseHeader.Location],name,out next,out pinned))
                                throw new IOException("HTTPS 更新源返回了不受支持的重定向。");
                            address=next; directory=pinned; continue;
                        }
                        if(response.StatusCode!=HttpStatusCode.OK) throw new IOException("HTTPS 更新源没有返回请求的文件。");
                        using(var stream=response.GetResponseStream()) read(stream,response.ContentLength,directory.AbsoluteUri);
                        return;
                    }
                }
                catch(WebException error)
                {
                    if(error.Response!=null) error.Response.Close();
                    cancel.ThrowIfCancellationRequested();
                    throw new IOException("无法从 HTTPS 更新源读取文件。");
                }
                catch(IOException) { cancel.ThrowIfCancellationRequested(); throw; }
            }
        }
        internal UpdateRelease Check(CancellationToken cancel=default(CancellationToken))
        {
            cancel.ThrowIfCancellationRequested();
            string sourceBase=HttpsFeed ?? CompanySourceDirectory();
            UpdateRelease release=null;
            ReadSource(sourceBase,ManifestName,cancel,(stream,length,origin)=>release=UpdateRelease.Read(stream,length,key,origin,cancel));
            return release;
        }
        private string VersionFolder(UpdateRelease release) { return Path.Combine(cache,release.Version.ToString(3)); }
        private static void Regular(string path)
        { UpdateRelease.Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0); }
        private void CheckCache()
        {
            if(machineStore) MachineUpdateStore.EnsureRoot(cache); else Directory.CreateDirectory(cache);
            Regular(Path.GetDirectoryName(cache)); Regular(cache);
        }
        private static void Transfer(Stream source,Stream destination,UpdateFile expected,CancellationToken cancel,Action<int> progress=null)
        {
            long received=0; int last=-1; var buffer=new byte[81920];
            using(var hash=SHA256.Create())
            {
                int count;
                while((count=source.Read(buffer,0,buffer.Length))!=0)
                {
                    cancel.ThrowIfCancellationRequested(); received+=count; UpdateRelease.Require(received<=expected.Size);
                    hash.TransformBlock(buffer,0,count,buffer,0);
                    if(destination!=null) destination.Write(buffer,0,count);
                    int percent=(int)(received*100/expected.Size);
                    if(progress!=null && last!=percent) { last=percent; progress(percent); }
                }
                hash.TransformFinalBlock(new byte[0],0,0);
                UpdateRelease.Require(received==expected.Size && BitConverter.ToString(hash.Hash).Replace("-","")==expected.Hash);
            }
        }
        private void CheckItem(string path,bool directory)
        { if(machineStore) MachineUpdateStore.Check(path,directory); else Regular(path); }
        private void VerifyTree(string root,UpdateRelease release)
        {
            CheckItem(root,true); CheckItem(Path.Combine(root,Receipt),false);
            var allowed=new HashSet<string>(release.Files.Select(f=>f.Name),StringComparer.Ordinal);
            allowed.Add(Receipt);
            foreach(var dir in Directory.GetDirectories(root))
            {
                CheckItem(dir,true); string name=Path.GetFileName(dir);
                UpdateRelease.Require((name=="RustDesk" || name=="许可证") && Directory.GetDirectories(dir).Length==0);
                foreach(var f in Directory.GetFiles(dir)) UpdateRelease.Require(allowed.Contains(name+"/"+Path.GetFileName(f)));
            }
            foreach(var f in Directory.GetFiles(root)) UpdateRelease.Require(allowed.Contains(Path.GetFileName(f)));
            foreach(var spec in release.Files)
            {
                string path=Path.Combine(root,spec.Name); CheckItem(path,false);
                using(var f=File.OpenRead(path)) { UpdateRelease.Require(f.Length==spec.Size); Transfer(f,null,spec,CancellationToken.None); }
            }
            var executable=AssemblyName.GetAssemblyName(Path.Combine(root,"DirectDesk.exe"));
            UpdateRelease.Require(executable.Name=="DirectDesk" && executable.Version==new Version(release.Version.ToString(3)+".0"));
        }
        internal string Prepare(UpdateRelease release,Version current,CancellationToken cancel,Action<int> progress)
        {
            UpdateRelease.Require(release.Version>current && !string.IsNullOrEmpty(release.SourceBase));
            cancel.ThrowIfCancellationRequested(); CheckCache();
            using(Vault.OpenForUpdate(Path.Combine(cache,"install"),"另一窗口正在更新，请稍后重试。"))
            {
                string final=VersionFolder(release);
                if(Directory.Exists(final))
                {
                    Regular(final);
                    try
                    {
                        VerifyTree(final,release);
                        UpdateRelease.Require(UpdateRelease.Read(Path.Combine(final,Receipt),key).Signed.SequenceEqual(release.Signed));
                        return Path.Combine(final,"DirectDesk.exe");
                    }
                    catch(InvalidDataException) { }
                    catch(FileNotFoundException) { }
                    catch(DirectoryNotFoundException) { }
                    catch(BadImageFormatException) { }
                }
                string stage=Path.Combine(cache,"stage-"+Guid.NewGuid().ToString("N"));
                string archive=stage+".zip";
                Directory.CreateDirectory(stage);
                try
                {
                    using(var local=new FileStream(archive,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,FileOptions.DeleteOnClose))
                    {
                        ReadSource(release.SourceBase,release.Package.Name,cancel,(remote,length,origin)=>{
                            UpdateRelease.Require(length<0 || length==release.Package.Size);
                            Transfer(remote,local,release.Package,cancel,progress);
                        });
                        local.Position=0;
                        using(var zip=new ZipArchive(local,ZipArchiveMode.Read,true))
                        {
                            UpdateRelease.Require(zip.Entries.Count==release.Files.Length);
                            foreach(var spec in release.Files)
                            {
                                var entry=zip.GetEntry(spec.Name); UpdateRelease.Require(entry!=null && entry.Length==spec.Size);
                                string dest=Path.Combine(stage,spec.Name); Directory.CreateDirectory(Path.GetDirectoryName(dest));
                                using(var input=entry.Open()) using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                                    Transfer(input,output,spec,cancel);
                            }
                        }
                    }
                    File.WriteAllBytes(Path.Combine(stage,Receipt),release.Signed);
                    if(machineStore)
                    {
                        MachineUpdateStore.OwnNewDirectory(stage);
                        foreach(var dir in Directory.GetDirectories(stage)) MachineUpdateStore.OwnNewDirectory(dir);
                        foreach(var f in release.Files) MachineUpdateStore.OwnNewFile(Path.Combine(stage,f.Name));
                        MachineUpdateStore.OwnNewFile(Path.Combine(stage,Receipt));
                    }
                    VerifyTree(stage,release); cancel.ThrowIfCancellationRequested();
                    string replaced=null;
                    if(Directory.Exists(final)) { replaced=stage+".previous"; Directory.Move(final,replaced); }
                    try { Directory.Move(stage,final); }
                    catch { if(replaced!=null && !Directory.Exists(final)) Directory.Move(replaced,final); throw; }
                    return Path.Combine(final,"DirectDesk.exe");
                }
                finally
                {
                    // Remove only files from this unique staging directory, including partially written entries.
                    if(Directory.Exists(stage))
                    {
                        foreach(var f in release.Files) { string path=Path.Combine(stage,f.Name); if(File.Exists(path)) File.Delete(path); }
                        string marker=Path.Combine(stage,Receipt); if(File.Exists(marker)) File.Delete(marker);
                        foreach(var dir in Directory.GetDirectories(stage)) Directory.Delete(dir,false);
                        Directory.Delete(stage,false);
                    }
                }
            }
        }
        private string Pointer { get { return Path.Combine(cache,"active.ddm"); } }
        internal void ActivateRunning(string executable,Version current)
        {
            CheckCache();
            using(Vault.OpenForUpdate(Path.Combine(cache,"install"),"另一窗口正在更新，请稍后重试。"))
            {
                string root=Path.GetDirectoryName(executable);
                UpdateRelease.Require(string.Equals(root,Path.Combine(cache,current.ToString(3)),StringComparison.OrdinalIgnoreCase));
                var release=UpdateRelease.Read(Path.Combine(root,Receipt),key);
                UpdateRelease.Require(release.Version==current); VerifyTree(root,release);
                if(File.Exists(Pointer))
                {
                    CheckItem(Pointer,false);
                    try { if(UpdateRelease.Read(Pointer,key).Version>current) return; }
                    catch(InvalidDataException) { } // A complete verified release can repair a damaged local pointer.
                }
                string temp=Path.Combine(cache,"active-"+Guid.NewGuid().ToString("N")+".tmp");
                try
                {
                    File.WriteAllBytes(temp,release.Signed);
                    if(machineStore) MachineUpdateStore.OwnNewFile(temp);
                    if(File.Exists(Pointer)) File.Replace(temp,Pointer,null); else File.Move(temp,Pointer);
                }
                finally { if(File.Exists(temp)) File.Delete(temp); }
            }
        }
        internal string NewerInstalled(Version current)
        {
            if(!File.Exists(Pointer)) return null;
            Regular(Path.GetDirectoryName(cache)); CheckItem(cache,true); CheckItem(Pointer,false);
            var release=UpdateRelease.Read(Pointer,key); if(release.Version<=current) return null;
            string root=VersionFolder(release); VerifyTree(root,release); return Path.Combine(root,"DirectDesk.exe");
        }
        internal static void Launch(string verifiedExe,bool share,bool handoff)
        {
            string args=handoff ? (share ? "--finish-update-sharing" : "--finish-update") : (share ? "--start-sharing" : "");
            using(var process=Process.Start(new ProcessStartInfo(verifiedExe,args) { WorkingDirectory=Path.GetDirectoryName(verifiedExe),UseShellExecute=false }))
                if(process==null) throw new IOException("无法启动新版直连桌面。");
        }
    }
}
