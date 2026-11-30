using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static string UpdateHash(byte[] bytes)
        { using(var hash=SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-",""); }
        private static readonly Version BeforeUpdater=new Version(1,6,2);
        private static string WriteTestFeed(string feed,RSA key,Version target,bool badEntry=false)
        {
            Directory.CreateDirectory(feed);
            var files=new Dictionary<string,byte[]>();
            files["DirectDesk.exe"]=File.ReadAllBytes(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"DirectDesk.exe"));
            foreach(string name in new[] { "BouncyCastle.Cryptography.dll","使用说明.md","许可证/BouncyCastle.md","许可证/QRCoder-MIT.txt","RustDesk/LICENSE.txt","RustDesk/rustdesk-1.5.3-x86_64.exe" })
                files.Add(name,Encoding.UTF8.GetBytes("DirectDesk update fixture "+name));
            string packageName="DirectDesk-"+target+"-Windows-x64.zip";
            string zipPath=Path.Combine(feed,packageName);
            using(var output=File.Create(zipPath)) using(var zip=new ZipArchive(output,ZipArchiveMode.Create))
            {
                foreach(var f in files)
                    using(var stream=zip.CreateEntry(badEntry && f.Key=="使用说明.md" ? "../unexpected.txt" : f.Key).Open())
                        stream.Write(f.Value,0,f.Value.Length);
            }
            byte[] package=File.ReadAllBytes(zipPath);
            var lines=new List<string> { "DirectDesk/Windows-x64/1",target.ToString(3),packageName+"|"+package.Length+"|"+UpdateHash(package) };
            lines.AddRange(files.Select(f=>f.Key+"|"+f.Value.Length+"|"+UpdateHash(f.Value)));
            byte[] body=Encoding.UTF8.GetBytes(string.Join("\n",lines)+"\n");
            var sig=key.SignData(body,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            File.WriteAllBytes(Path.Combine(feed,ApplicationUpdate.ManifestName),Encoding.ASCII.GetBytes(Convert.ToBase64String(sig)+"\n").Concat(body).ToArray());
            return zipPath;
        }
        private static void SignedUpdateCheck(string directory)
        {
            Require(ApplicationUpdate.ProxyAddress(IPAddress.Parse("198.18.0.1")) &&
                ApplicationUpdate.ProxyAddress(IPAddress.Parse("198.19.255.255")) &&
                !ApplicationUpdate.ProxyAddress(IPAddress.Parse("198.20.0.1")) && !ApplicationUpdate.ProxyAddress(IPAddress.IPv6Loopback),
                "proxy subnet detection");
            var server=IPAddress.Parse("192.168.32.20");
            Require(ApplicationUpdate.CompanySubnet(IPAddress.Parse("192.168.32.95"),IPAddress.Parse("255.255.252.0"),server) &&
                !ApplicationUpdate.CompanySubnet(IPAddress.Parse("192.168.120.7"),IPAddress.Parse("255.255.255.0"),server) &&
                !ApplicationUpdate.CompanySubnet(IPAddress.Parse("192.168.0.7"),IPAddress.Parse("255.0.0.0"),server),
                "on-link company update address");
            string feed=Path.Combine(directory,"update-feed"),cache=Path.Combine(directory,"update-cache");
            using(var signer=new RSACryptoServiceProvider(2048) { PersistKeyInCsp=false })
            {
                Version current=ApplicationUpdate.RunningVersion;
                var updates=new ApplicationUpdate(feed,cache,signer.ToXmlString(false));
                string zip=WriteTestFeed(feed,signer,current);
                string manifest=Path.Combine(feed,ApplicationUpdate.ManifestName);
                byte[] saved=File.ReadAllBytes(manifest); var altered=(byte[])saved.Clone(); altered[altered.Length-2]^=1;
                File.WriteAllBytes(manifest,altered); Reject(()=>updates.Check()); File.WriteAllBytes(manifest,saved);
                var release=updates.Check(); Require(release.Version==current,"release version comparison");
                Reject(()=>updates.Prepare(release,current,CancellationToken.None,null));
                Reject(()=>updates.Prepare(release,new Version(99,0,0),CancellationToken.None,null));
                byte[] archive=File.ReadAllBytes(zip); archive[25]^=1; File.WriteAllBytes(zip,archive);
                Reject(()=>updates.Prepare(release,BeforeUpdater,CancellationToken.None,null));
                Require(!Directory.Exists(Path.Combine(cache,current.ToString())) && updates.NewerInstalled(BeforeUpdater)==null,"corrupt release activated");
                archive[25]^=1; File.WriteAllBytes(zip,archive);
                using(var cancel=new CancellationTokenSource())
                    Reject(()=>updates.Prepare(release,BeforeUpdater,cancel.Token,p=>cancel.Cancel()));
                Require(!Directory.GetDirectories(cache,"stage-*").Any(),"canceled download left staged files");
                WriteTestFeed(feed,signer,current,true);
                Reject(()=>updates.Prepare(updates.Check(),BeforeUpdater,CancellationToken.None,null));
                Require(!File.Exists(Path.Combine(cache,"unexpected.txt")),"archive escaped its staging directory");
                File.WriteAllBytes(manifest,saved); File.WriteAllBytes(zip,archive);
                updates.HttpsFeed="https://updates.example.test/";
                int progress=0; string executable=updates.Prepare(release,BeforeUpdater,CancellationToken.None,p=>progress=p);
                Require(progress==100 && updates.NewerInstalled(BeforeUpdater)==null,"release was not staged from its verified source");
                updates.HttpsFeed=null;
                updates.ActivateRunning(executable,current);
                Require(updates.NewerInstalled(BeforeUpdater)==executable && updates.NewerInstalled(current)==null,"portable relaunch selected the wrong version");
                string dependency=Path.Combine(Path.GetDirectoryName(executable),"BouncyCastle.Cryptography.dll");
                File.AppendAllText(dependency,"tampered"); Reject(()=>updates.NewerInstalled(BeforeUpdater));
                Require(updates.Prepare(release,BeforeUpdater,CancellationToken.None,null)==executable && updates.NewerInstalled(BeforeUpdater)==executable,"could not repair damaged cached files");
                File.WriteAllBytes(Path.Combine(cache,"active.ddm"),new byte[]{0,1,2});
                updates.ActivateRunning(executable,current); Require(updates.NewerInstalled(BeforeUpdater)==executable,"could not recover the active pointer");
                if(ApplicationUpdate.Elevated)
                {
                    var admin=new ApplicationUpdate(feed,Path.Combine(directory,"protected-update-store"),signer.ToXmlString(false),true);
                    string protectedExe=admin.Prepare(release,BeforeUpdater,CancellationToken.None,null);
                    admin.ActivateRunning(protectedExe,current);
                    Require(admin.NewerInstalled(BeforeUpdater)==protectedExe,"protected administrator launch selector");
                    var acl=File.GetAccessControl(protectedExe);
                    acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"),System.Security.AccessControl.FileSystemRights.Write,
                        System.Security.AccessControl.AccessControlType.Allow));
                    File.SetAccessControl(protectedExe,acl);
                    Reject(()=>admin.NewerInstalled(BeforeUpdater));
                }
            }
        }
        private static void InternetUpdateCheck(string directory)
        {
            Require(ApplicationUpdate.NormalizeHttpsFeed(" https://updates.example.test/releases ")==
                "https://updates.example.test/releases/" && ApplicationUpdate.NormalizeHttpsFeed(" ")==null,"HTTPS source normalization");
            foreach(string invalid in new[]{"http://updates.example.test/","https://user@updates.example.test/",
                "https://updates.example.test/?secret=1","https://updates.example.test/#page","\\\\server\\updates"})
                Reject(()=>ApplicationUpdate.NormalizeHttpsFeed(invalid));

            const string name="latest.ddm", repo="/example/directdesk";
            var latest=new Uri("https://github.com"+repo+"/releases/latest/download/");
            var request=new Uri(latest,name);
            Uri next,pinned,unchanged;
            Require(ApplicationUpdate.TryGithubRedirect(repo,latest,request,
                repo+"/releases/download/v1.12.0/"+name,name,out next,out pinned) &&
                pinned.AbsolutePath==repo+"/releases/download/v1.12.0/","GitHub manifest did not pin its release tag");
            Require(ApplicationUpdate.TryGithubRedirect(repo,pinned,new Uri(pinned,name),
                "https://release-assets.githubusercontent.com/example?temporary=1",name,out next,out unchanged) &&
                unchanged==pinned,"GitHub CDN changed the pinned release tag");
            foreach(string invalid in new[]{"/other/directdesk/releases/download/v1.12.0/"+name,
                repo+"/releases/download/v1.12.0/unexpected.ddm","http://release-assets.githubusercontent.com/item",
                "https://release-assets.githubusercontent.com.example.test/item","https://release-assets.githubusercontent.com:444/item"})
                Require(!ApplicationUpdate.TryGithubRedirect(repo,latest,request,invalid,name,out next,out unchanged),"unsafe update redirect accepted");

            using(var signer=new RSACryptoServiceProvider(2048) { PersistKeyInCsp=false })
            {
                string feed=Path.Combine(directory,"https-manifest-fixture");
                WriteTestFeed(feed,signer,ApplicationUpdate.RunningVersion);
                using(var stream=File.OpenRead(Path.Combine(feed,name)))
                {
                    var signed=UpdateRelease.Read(stream,-1,signer.ToXmlString(false),pinned.AbsoluteUri,CancellationToken.None);
                    Require(signed.SourceBase==pinned.AbsoluteUri,"signed HTTPS manifest lost its source");
                }
                using(var stream=new MemoryStream(new byte[16385]))
                    Reject(()=>UpdateRelease.Read(stream,-1,signer.ToXmlString(false),pinned.AbsoluteUri,CancellationToken.None));
            }
        }
        private static void CompanyUpdateCheck(string directory)
        {
            string key;
            using(var reader=new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("DirectDesk.UpdatePublisher"))) key=reader.ReadToEnd();
            var company=CompanyUpdateSettings.Load();
            Require(company!=null,"this build has no private company update source");
            var updates=new ApplicationUpdate(null,Path.Combine(directory,"company-update"),key,false,null,company);
            var release=updates.Check(); Require(release.Version==ApplicationUpdate.RunningVersion,"unexpected published version");
            string exe=updates.Prepare(release,BeforeUpdater,CancellationToken.None,null);
            updates.ActivateRunning(exe,release.Version);
            Require(updates.NewerInstalled(BeforeUpdater)==exe && updates.NewerInstalled(release.Version)==null,"public package could not activate");
        }
        private static void UpdateHeaderLayoutCheck(Window window)
        {
            var header=(FrameworkElement)window.FindName("PageHeader");
            var button=(Button)window.FindName("AppUpdate");
            var version=(TextBlock)window.FindName("AppVersion");
            var title=(TextBlock)window.FindName("PageTitle");
            var bounds=button.TransformToAncestor(header).TransformBounds(new Rect(button.RenderSize));
            var versionBounds=version.TransformToAncestor(header).TransformBounds(new Rect(version.RenderSize));
            var titleBounds=title.TransformToAncestor(header).TransformBounds(new Rect(title.RenderSize));
            Require(bounds.Height>=34 && Math.Abs(bounds.Right-header.ActualWidth)<2 &&
                titleBounds.Right<=versionBounds.Left && versionBounds.Right<bounds.Left && version.Text=="v"+ApplicationUpdate.RunningVersion,
                "check for updates overlaps the heading or is outside the top-right header");
        }

        private static void UpdateWindowCheck(string root)
        {
            string feed=Path.Combine(root,"ui-update-feed"),home=Path.Combine(root,"ui-update-home");
            using(var key=new RSACryptoServiceProvider(2048) { PersistKeyInCsp=false })
            {
                var updates=new ApplicationUpdate(feed,Path.Combine(home,"Updates"),key.ToXmlString(false));
                var main=new MainController(home,null,updates); var window=main.Window;
                var previous=SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
                    ShowForCheck(window);
                    var button=(Button)window.FindName("AppUpdate"); var note=(TextBlock)window.FindName("UpdateStatus");
                    Require(note.Visibility==Visibility.Collapsed,"empty update status took up header space");
                    Click(window,"AppUpdate"); PumpUntil(()=>button.IsEnabled && note.Text.Contains("更新"),"offline update button did not recover");
                    WriteTestFeed(feed,key,ApplicationUpdate.RunningVersion);
                    Click(window,"AppUpdate"); PumpUntil(()=>button.IsEnabled && note.Text.Contains("已是最新"),"current version not reported");
                    WriteTestFeed(feed,key,new Version(8,0,0));
                    Click(window,"AppUpdate"); PumpUntil(()=>button.IsEnabled && object.Equals(button.Content,"立即更新"),"new release was not actionable");
                    Require(note.Visibility==Visibility.Visible && note.Text.Contains("v8.0.0") &&
                        Equals(button.Background,Ui.Brush("SilverBrush")),"available update was not highlighted next to its version");
                    using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,TestSource(),false,new ExchangeOptions(),true,new TrustedDevices(home),r=>r.Reply(AccessDecision.AllowOnce)))
                    {
                        main.AttachHost(host);
                        using(var peer=new ViewerConnection(Path.Combine(root,"updating-peer")))
                        {
                            peer.Open(host.Invitation,0);
                            Require(!host.TryStopForUpdate(),"active host was stopped for update");
                            Click(window,"AppUpdate");
                            Require(note.Text.Contains("结束后") && host.OnlineMembers().Length==1,"update interrupted an established session");
                        }
                        Until(()=>host.OnlineMembers().Length==0,"peer did not leave");
                        Click(window,"Share");
                    }
                } finally { window.Close(); SynchronizationContext.SetSynchronizationContext(previous); }
            }
        }
    }
}
